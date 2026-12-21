using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins the shared merge/recovery root rule: configured roots are normalised once, deduplicated
///     by proven root identity, and a filesystem/volume root is always rejected.
/// </summary>
public class ChapterMergeRootRulesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("merge-root-rules-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryNormalizeRoot_RejectsVolumeRootAndAcceptsNormalDirectory()
    {
        string volumeRoot = Path.GetPathRoot(_root)!;
        Assert.False(ChapterMergeRootRules.TryNormalizeRoot(volumeRoot, out _));
        Assert.False(ChapterMergeRootRules.TryNormalizeRoot(Path.Combine(volumeRoot, "."), out _));
        Assert.False(ChapterMergeRootRules.TryNormalizeRoot("   ", out _));

        string directory = Path.Combine(_root, "nested", "series");
        Directory.CreateDirectory(directory);
        Assert.True(ChapterMergeRootRules.TryNormalizeRoot(directory, out string normalized));
        Assert.True(ArchiveFileSafety.PathsAreExactlyEqual(directory, normalized));
        Assert.False(ChapterMergeRootRules.IsVolumeRoot(normalized));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsVolumeRoot_ClassifiesPlatformVolumeRootOnly()
    {
        string volumeRoot = Path.GetPathRoot(_root)!;
        Assert.True(
            PhysicalPathResolver.TryNormalizeFullPath(volumeRoot, out string normalizedVolumeRoot)
        );
        Assert.True(ChapterMergeRootRules.IsVolumeRoot(normalizedVolumeRoot));
        Assert.True(
            PhysicalPathResolver.TryNormalizeFullPath(
                Path.Combine(volumeRoot, "."),
                out string dottedVolumeRoot
            )
        );
        Assert.True(ChapterMergeRootRules.IsVolumeRoot(dottedVolumeRoot));

        string directory = Path.Combine(_root, "series");
        Directory.CreateDirectory(directory);
        Assert.False(
            ChapterMergeRootRules.IsVolumeRoot(PhysicalPathResolver.ResolvePhysicalPath(directory))
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NormalizeRoots_DedupesEquivalentAndSymlinkAliasRoots_AndDropsVolumeRoot()
    {
        string realRoot = Path.Combine(_root, "real-series");
        Directory.CreateDirectory(realRoot);
        string aliasRoot = Path.Combine(_root, "alias-series");
        bool aliasCreated;
        try
        {
            Directory.CreateSymbolicLink(aliasRoot, realRoot);
            aliasCreated = true;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            aliasCreated = false;
        }

        string volumeRoot = Path.GetPathRoot(_root)!;
        List<string> input =
        [
            "",
            volumeRoot,
            realRoot,
            Path.Combine(realRoot, "."),
            .. aliasCreated ? new[] { aliasRoot } : [],
        ];

        List<string> normalized = ChapterMergeRootRules.NormalizeRoots(input);

        string expected = PhysicalPathResolver.ResolvePhysicalPath(realRoot);
        Assert.Single(normalized);
        Assert.True(ArchiveFileSafety.PathsAreExactlyEqual(expected, normalized[0]));
        Assert.DoesNotContain(normalized, root => ChapterMergeRootRules.IsVolumeRoot(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ContainsVolumeRoot_DetectsVolumeRootAmongValidRoots()
    {
        string directory = Path.Combine(_root, "series");
        Directory.CreateDirectory(directory);
        string volumeRoot = Path.GetPathRoot(_root)!;

        Assert.True(ChapterMergeRootRules.ContainsVolumeRoot([directory, volumeRoot]));
        Assert.False(ChapterMergeRootRules.ContainsVolumeRoot([directory, "", "  "]));
        Assert.False(ChapterMergeRootRules.ContainsVolumeRoot(null));
    }
}
