using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Tests.Architecture;

/// <summary>
/// Guards the library-index scan and gate architecture invariants that must not regress:
/// the journal/root scan caches stay probe-free (they read the coordinator's generations
/// instead of re-resolving gate keys), path-resolution memoization stays build-scoped
/// (no static/global <see cref="PathResolutionContext"/> cache), the upscaled chapter helper
/// keeps its clone-swap instead of falling back to full entry rebuilds, and the integrity
/// scan keeps one shared per-root <c>LibraryDirectoryIndex</c> instead of duplicate
/// filename-map views.
/// </summary>
public class LibraryIndexAndGateArchitectureGuardTests
{
    private const string ScanCacheRelativePath =
        "src/MangaIngestWithUpscaling/Services/LibraryIntegrity/LibraryScanCache.cs";
    private const string OrphanScanRelativePath =
        "src/MangaIngestWithUpscaling/Services/LibraryIntegrity/LibraryIntegrityChecker.OrphanScan.cs";
    private const string PathResolverRelativePath =
        "src/MangaIngestWithUpscaling.Shared/Helpers/PhysicalPathResolver.cs";
    private const string UpscaledChapterFileHelperRelativePath =
        "src/MangaIngestWithUpscaling/Services/MetadataHandling/UpscaledChapterFileHelper.cs";

    /// <summary>
    /// The scan-wide journal/root caches resolve each root's gate keys once and then compare
    /// cached generations against the coordinator's in-memory generations. Calling
    /// <c>GetMutationVersions</c> there would re-probe the filesystem (symlink resolution) on
    /// every journal lookup, which is the exact cost the shared cache exists to remove.
    /// </summary>
    [Fact]
    public void JournalScanCaches_NeverResolveGateKeysThroughTheMutationGate()
    {
        string repositoryRoot = FindRepositoryRoot();

        foreach (string relativePath in new[] { ScanCacheRelativePath, OrphanScanRelativePath })
        {
            string text = ReadSource(repositoryRoot, relativePath);
            Assert.False(
                text.Contains("GetMutationVersions(", StringComparison.Ordinal),
                $"{relativePath} must not call GetMutationVersions: the journal/root scan caches "
                    + "read the coordinator's cached generations instead of re-probing gate keys."
            );
        }
    }

    /// <summary>
    /// Path-resolution memoization must stay build-scoped: a <see cref="PathResolutionContext"/>
    /// is created per operation and never stored in static/global state, so concurrent builds
    /// cannot share (or grow) one unbounded directory cache.
    /// </summary>
    [Fact]
    public void PathResolver_HasNoStaticGlobalResolutionContextCache()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, PathResolverRelativePath);

        // Field/property declarations only: a static method may legitimately take a
        // PathResolutionContext parameter, but the resolver must never hold one (or a directory
        // cache) in static state.
        Assert.False(
            Regex.IsMatch(text, @"\bstatic\s+(?:readonly\s+)?ConcurrentDictionary\b"),
            "PhysicalPathResolver must not declare a static ConcurrentDictionary: directory "
                + "memoization belongs to the per-operation PathResolutionContext, not to global state."
        );
        Assert.False(
            Regex.IsMatch(text, @"\bstatic\s+(?:readonly\s+)?PathResolutionContext\b"),
            "PhysicalPathResolver must not declare a static PathResolutionContext field: contexts "
                + "are build-scoped and must never be shared through global state."
        );
    }

    /// <summary>
    /// Two <see cref="PathResolutionContext"/> instances resolving the same directory memoize
    /// independently: a fresh context records its own directory resolutions instead of inheriting
    /// (or being polluted by) another context's cache, which a static/global memo would do.
    /// </summary>
    [Fact]
    public void PathResolutionContext_Instances_MemoizeDirectoriesIndependently()
    {
        string uniqueDirectory = Path.Combine(
            Path.GetTempPath(),
            "manga-index-guard-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(uniqueDirectory);
        try
        {
            string firstChapterPath = Path.Combine(uniqueDirectory, "chapter-a", "volume.cbz");
            string secondChapterPath = Path.Combine(uniqueDirectory, "chapter-b", "volume.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(firstChapterPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(secondChapterPath)!);
            File.WriteAllBytes(firstChapterPath, [0x50, 0x4B]);
            File.WriteAllBytes(secondChapterPath, [0x50, 0x4B]);

            var first = new PathResolutionContext();
            var second = new PathResolutionContext();

            Assert.True(
                PhysicalPathResolver.TryResolvePhysicalPath(
                    firstChapterPath,
                    first,
                    out string firstResolved
                )
            );
            long firstAfterFirstPath = first.DirectoryResolutionCount;
            Assert.True(
                firstAfterFirstPath >= 1,
                $"expected the first context to memoize at least one directory, got {firstAfterFirstPath}"
            );

            // A second context resolving the same path records the same number of directory
            // resolutions through its own memo: a shared static cache would leave it with 0
            // misses (cache hit without a miss).
            Assert.True(
                PhysicalPathResolver.TryResolvePhysicalPath(
                    firstChapterPath,
                    second,
                    out string secondResolved
                )
            );
            Assert.Equal(firstResolved, secondResolved);
            Assert.Equal(firstAfterFirstPath, second.DirectoryResolutionCount);

            // The second context resolving a different directory grows its own memo while the
            // first context's recorded count stays untouched: a shared static counter or cache
            // would move both handles together.
            Assert.True(
                PhysicalPathResolver.TryResolvePhysicalPath(secondChapterPath, second, out _)
            );
            Assert.True(
                second.DirectoryResolutionCount > firstAfterFirstPath,
                "the second context must memoize the new directory on its own"
            );
            Assert.True(
                first.DirectoryResolutionCount == firstAfterFirstPath,
                $"the first context's counter must not move when another context resolves "
                    + $"(was {firstAfterFirstPath}, now {first.DirectoryResolutionCount})"
            );
        }
        finally
        {
            Directory.Delete(uniqueDirectory, recursive: true);
        }
    }

    /// <summary>
    /// The upscaled chapter helper serves settled snapshots through pre-boundary clone swaps and
    /// delta helpers; a <c>WithEntries</c> rebuild there would re-resolve and re-index the whole
    /// library per chapter, which is the cost the workspace migration removed.
    /// </summary>
    [Fact]
    public void UpscaledChapterFileHelper_HasNoFullEntryRebuilds()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, UpscaledChapterFileHelperRelativePath);

        Assert.False(
            text.Contains(".WithEntries(", StringComparison.Ordinal),
            "UpscaledChapterFileHelper must serve settled snapshots through clone swaps and delta "
                + "helpers; a WithEntries entry rebuild re-indexes the whole library per chapter."
        );
    }

    /// <summary>
    /// The integrity scan keeps exactly one shared per-root filename map
    /// (<c>LibraryDirectoryIndex</c>); the legacy epoch-side duplicate
    /// (<c>EpochRootFilenameState</c>/<c>RootFilenameEntry</c>) must not come back, because two
    /// views of the same root would diverge on moves/deletes and pay two enumerations per root.
    /// </summary>
    [Fact]
    public void LibraryScanCache_KeepsASingleSharedRootDirectoryIndex()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, ScanCacheRelativePath);

        Assert.False(
            text.Contains("EpochRootFilenameState", StringComparison.Ordinal),
            "LibraryScanCache must not grow an epoch-side duplicate root filename state; the "
                + "shared per-root LibraryDirectoryIndex backs both views."
        );
        Assert.False(
            text.Contains("RootFilenameEntry", StringComparison.Ordinal),
            "LibraryScanCache must not grow the legacy per-root RootFilenameEntry map; the "
                + "shared per-root LibraryDirectoryIndex backs both views."
        );

        // Exactly one root filename map, typed as the shared per-root directory index.
        Assert.True(
            Regex.IsMatch(
                text,
                @"private readonly ConcurrentDictionary<string, LibraryDirectoryIndex> _rootFilenameIndexes"
            ),
            "LibraryScanCache must declare its single shared per-root filename map as "
                + "ConcurrentDictionary<string, LibraryDirectoryIndex> _rootFilenameIndexes"
        );
    }

    private static string ReadSource(string repositoryRoot, string relativePath)
    {
        string fullPath = Path.Combine(repositoryRoot, relativePath);
        Assert.True(File.Exists(fullPath), $"Expected source file {relativePath} to exist");
        return File.ReadAllText(fullPath);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "MangaIngestWithUpscaling.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate the repository root (MangaIngestWithUpscaling.sln) from "
                + AppContext.BaseDirectory
        );
    }
}
