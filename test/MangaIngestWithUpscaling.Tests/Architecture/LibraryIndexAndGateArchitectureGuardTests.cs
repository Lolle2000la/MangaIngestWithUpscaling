using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Tests.Architecture;

/// <summary>
/// Guards the library-index scan and gate architecture invariants that must not regress:
/// the journal/root scan caches stay probe-free (they read the coordinator's generations
/// instead of re-resolving gate keys), path-resolution memoization stays build-scoped
/// (no static/global <see cref="PathResolutionContext"/> cache), the upscaled chapter helper
/// keeps its clone-swap instead of falling back to full entry rebuilds, the integrity
/// scan keeps one shared per-root <c>LibraryDirectoryIndex</c> instead of duplicate
/// filename-map views, and production <c>WithEntries</c> whole-set rebuilds stay confined
/// to the enumerated structural call sites.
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
    private const string ArchiveInspectorRelativePath =
        "src/MangaIngestWithUpscaling/Services/LibraryIntegrity/LibraryArchiveInspector.cs";
    private const string SplitApplicationRelativePath =
        "src/MangaIngestWithUpscaling/Services/Analysis/SplitApplicationService.cs";
    private const string RepairServiceRelativePath =
        "src/MangaIngestWithUpscaling/Services/RepairServices/RepairService.cs";

    /// <summary>
    ///     Production directories scanned for <c>WithEntries</c> call sites. Tests are not
    ///     production code and keep using the rebuild helper freely.
    /// </summary>
    private static readonly string[] ProductionScanDirectories = ["src", "tools"];

    /// <summary>
    ///     The only production call sites allowed to rebuild a whole <c>OriginalArchiveIndex</c>
    ///     entry set with <c>WithEntries</c>. Every other production flow must drop, fold or
    ///     re-stamp its entries through the delta helpers, a clone/composite or a fail-closed
    ///     drop/reload, because a whole-set rebuild re-resolves and re-indexes the library.
    ///     Adding a call site here is a deliberate architectural decision that must be justified
    ///     in the code comment and in docs/LIBRARY_INDEX_SCAN_AND_GATE_ARCHITECTURE.md.
    /// </summary>
    private static readonly (
        string RelativePath,
        int ExpectedCallSites
    )[] AllowedWithEntriesCallSites =
    [
        (
            // Same-library structural source seed (union of two growing entry lists) and the
            // fresh-snapshot loader (committed post-move entry list replacing the DB-derived set
            // wholesale) — both documented at the call site as intentional whole-set rebuilds.
            "src/MangaIngestWithUpscaling/Services/MangaManagement/MangaMerger.cs",
            2
        ),
        (
            // Structural full re-resolution of the cached baseline's entries under the held
            // epoch load (symlink-alias safety): no per-chapter delta can re-resolve every
            // physical identity, and this runs once per epoch load — not per chapter — with no
            // DB re-query.
            ScanCacheRelativePath,
            1
        ),
    ];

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

    /// <summary>
    ///     Production <c>WithEntries</c> whole-set rebuilds are confined to the enumerated
    ///     structural call sites: every other production flow migrates its entries through the
    ///     delta helpers, a clone/composite or a fail-closed drop/reload. A new call site (or a
    ///     new call inside an allowed file) fails here until it is added to the allowlist with a
    ///     documented rationale, which keeps the library-index consolidation from regressing.
    /// </summary>
    [Fact]
    public void ProductionWithEntriesCallSites_MatchTheAllowedList()
    {
        string repositoryRoot = FindRepositoryRoot();
        var actual = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string scanDirectory in ProductionScanDirectories)
        {
            string fullScanDirectory = Path.Combine(repositoryRoot, scanDirectory);
            if (!Directory.Exists(fullScanDirectory))
            {
                continue;
            }

            foreach (
                string file in Directory.EnumerateFiles(
                    fullScanDirectory,
                    "*.cs",
                    SearchOption.AllDirectories
                )
            )
            {
                int count = CountOccurrences(File.ReadAllText(file), ".WithEntries(");
                if (count > 0)
                {
                    string relativePath = Path.GetRelativePath(repositoryRoot, file)
                        .Replace('\\', '/');
                    actual[relativePath] = count;
                }
            }
        }

        foreach ((string relativePath, int expectedCallSites) in AllowedWithEntriesCallSites)
        {
            Assert.True(
                actual.TryGetValue(relativePath, out int observedCallSites),
                $"allowed WithEntries call site {relativePath} no longer calls WithEntries; "
                    + "remove it from the allowlist"
            );
            Assert.True(
                expectedCallSites == observedCallSites,
                $"WithEntries call sites in {relativePath} changed from {expectedCallSites} to "
                    + $"{observedCallSites}; a new whole-set rebuild must be justified at the call "
                    + "site and added to the allowlist deliberately"
            );
        }

        foreach ((string relativePath, int observedCallSites) in actual)
        {
            Assert.True(
                Array.Exists(AllowedWithEntriesCallSites, allowed =>
                    allowed.RelativePath == relativePath
                ),
                $"{relativePath} calls WithEntries {observedCallSites} time(s) but is not on the "
                    + "allowed whole-set-rebuild list; migrate it to a delta helper, a "
                    + "clone/composite or a fail-closed drop/reload instead of rebuilding the "
                    + "whole entry set"
            );
        }
    }

    /// <summary>
    ///     <see cref="LibraryArchiveInspector" /> must answer its page-set and ComicInfo questions
    ///     through the shared <c>MetadataHandlingService</c> rules (page predicate and ComicInfo
    ///     parse) instead of keeping a private copy: the integrity answer and the metadata readers
    ///     must not drift apart. It also keeps the single-open behavior: one
    ///     <c>ZipFile.OpenReadAsync</c> call per inspection.
    /// </summary>
    [Fact]
    public void LibraryArchiveInspector_UsesSharedMetadataRulesAndSingleOpen()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, ArchiveInspectorRelativePath);

        Assert.Contains(
            "MetadataHandlingService.IsChapterPageEntry(",
            text,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "MetadataHandlingService.ReadComicInfoMetadata(",
            text,
            StringComparison.Ordinal
        );
        Assert.False(
            text.Contains("IsSupportedImageExtension(", StringComparison.Ordinal),
            "LibraryArchiveInspector must classify pages through the shared "
                + "MetadataHandlingService.IsChapterPageEntry helper, not its own extension check."
        );
        Assert.False(
            text.Contains(".Root.Element(", StringComparison.Ordinal),
            "LibraryArchiveInspector must not keep a private ComicInfo XML parse: it must call "
                + "MetadataHandlingService.ReadComicInfoMetadata so its metadata answer cannot drift."
        );
        Assert.Equal(1, CountOccurrences(text, "ZipFile.OpenReadAsync("));
    }

    /// <summary>
    ///     The integrity scan's mutation epoch derives its original-archive view from the scan
    ///     cache's cached baseline instead of building a second full index per library scan. A
    ///     direct <c>OriginalArchiveIndex.FromEntries</c> in the scan cache would reintroduce the
    ///     second build; the behavioral pins live in
    ///     <c>LibraryScanCacheEpochViewTests</c> (one index build per scan, cached baseline kept
    ///     across an epoch load/reload).
    /// </summary>
    [Fact]
    public void LibraryScanCache_EpochIndexDerivesFromTheSharedBaseline()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, ScanCacheRelativePath);

        Assert.Contains("CachedOriginalArchiveIndex", text, StringComparison.Ordinal);
        Assert.False(
            text.Contains("OriginalArchiveIndex.FromEntries(", StringComparison.Ordinal),
            "LibraryScanCache must derive the epoch's original-archive view from the scan-cached "
                + "baseline (one DB build per library scan), not build its own index with FromEntries."
        );
    }

    /// <summary>
    ///     <see cref="SplitApplicationService" /> and <see cref="RepairService" /> stage their
    ///     expensive temp work under the chapter gate only and acquire the library session
    ///     afterwards (lock order library -> chapter -> permit, no chapter gate held while waiting
    ///     for the library gate). Both must fail closed when the source/destination changed between
    ///     staging and publishing.
    /// </summary>
    [Fact]
    public void SplitAndRepair_StageOutsideTheLibraryGateAndFailClosedOnStalePublish()
    {
        string repositoryRoot = FindRepositoryRoot();

        foreach (
            string relativePath in new[] { SplitApplicationRelativePath, RepairServiceRelativePath }
        )
        {
            string text = ReadSource(repositoryRoot, relativePath);

            int stageRepack = text.IndexOf(
                "ZipFile.CreateFromDirectory(",
                StringComparison.Ordinal
            );
            int stagingTemp = text.IndexOf(".TempPath)", StringComparison.Ordinal);
            int sessionAcquire = Math.Max(
                text.IndexOf("LibraryMutationSession.TryAcquireAsync(", StringComparison.Ordinal),
                text.IndexOf("LibraryMutationSession.Acquire(", StringComparison.Ordinal)
            );

            Assert.True(
                stageRepack >= 0,
                $"{relativePath} no longer stages its replacement archive into a sibling temp"
            );
            Assert.True(
                sessionAcquire >= 0,
                $"{relativePath} no longer acquires the library mutation session"
            );
            Assert.True(
                stageRepack < sessionAcquire,
                $"{relativePath} must build its staged temp archive before acquiring the library "
                    + "mutation session (the library gate must not be held while staging)"
            );
            Assert.True(
                stagingTemp > stageRepack,
                $"{relativePath} must stage into a replacement .TempPath"
            );
            Assert.Contains(
                "changed between staging and publishing",
                text,
                StringComparison.Ordinal
            );
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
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
