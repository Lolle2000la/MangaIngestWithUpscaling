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
    private const string IngestProcessorRelativePath =
        "src/MangaIngestWithUpscaling/Services/ChapterManagement/IngestProcessor.cs";
    private const string ChapterPartMergerRelativePath =
        "src/MangaIngestWithUpscaling/Services/ChapterMerging/ChapterPartMerger.cs";
    private const string LibraryIntegrityCheckerRelativePath =
        "src/MangaIngestWithUpscaling/Services/LibraryIntegrity/LibraryIntegrityChecker.cs";
    private const string ChapterRowWriteGuardRelativePath =
        "src/MangaIngestWithUpscaling/Helpers/ChapterRowWriteGuard.cs";
    private const string JournalRecoveryRelativePath =
        "src/MangaIngestWithUpscaling/Services/ChapterMerging/ChapterMergeJournalRecovery.cs";
    private const string StagingDirectoriesRelativePath =
        "src/MangaIngestWithUpscaling/Services/ChapterMerging/ChapterMergeStagingDirectories.cs";
    private const string JournalRelativePath =
        "src/MangaIngestWithUpscaling/Services/ChapterMerging/ChapterMergeJournal.cs";
    private const string CoordinatorRelativePath =
        "src/MangaIngestWithUpscaling/Services/ChapterMerging/ChapterMergeCoordinator.cs";
    private const string CachedOriginalArchiveIndexRelativePath =
        "src/MangaIngestWithUpscaling/Services/LibraryIntegrity/CachedOriginalArchiveIndex.cs";
    private const string OriginalArchiveIndexRelativePath =
        "src/MangaIngestWithUpscaling/Helpers/OriginalArchiveIndex.cs";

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

    /// <summary>
    ///     Ingest source preparation runs its expensive folder/metadata/extension staging under the
    ///     chapter gate/permit only, before the library mutation session is acquired, and refuses
    ///     fail-closed when the archive changed between staging and publishing. All normal and
    ///     upscaled source-preparation call sites route through the staging helper.
    /// </summary>
    [Fact]
    public void IngestSourcePreparation_StagesOutsideTheLibraryGateAndFailsClosed()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, IngestProcessorRelativePath);

        Assert.Contains("BeginAfterStagingHookForTest", text, StringComparison.Ordinal);
        Assert.Contains("TryStageConvertToCbz(", text, StringComparison.Ordinal);
        Assert.Contains("TryStageComicInfoWriteAsync(", text, StringComparison.Ordinal);
        Assert.Contains("TryStageImageExtensionFix(", text, StringComparison.Ordinal);
        Assert.True(
            CountOccurrences(text, "await StageAndPublishIngestSourceAsync(") >= 5,
            "IngestProcessor must route folder conversion, normal/upscaled metadata and "
                + "normal/upscaled extension fixes through StageAndPublishIngestSourceAsync."
        );

        const string startMarker =
            "private async Task<IngestSourceMutationOutcome> StageAndPublishIngestSourceAsync(";
        const string endMarker = "private static bool TryVerifyStagedIngestSource(";
        int start = text.IndexOf(startMarker, StringComparison.Ordinal);
        int end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0, "StageAndPublishIngestSourceAsync is missing");
        Assert.True(end > start, "could not locate the end of StageAndPublishIngestSourceAsync");
        string body = text[start..end];

        int staging = body.IndexOf(
            "staged = await stageAsync(cancellationToken);",
            StringComparison.Ordinal
        );
        int hook = body.IndexOf("AfterStagingHookForTest.Value?.Invoke(", StringComparison.Ordinal);
        int acquire = body.IndexOf("AcquireLibraryMutationSessionAsync(", StringComparison.Ordinal);
        Assert.True(staging >= 0, "source-preparation staging call is missing");
        Assert.True(
            hook > staging,
            "the after-staging hook must observe the completed staging before the library gate"
        );
        Assert.True(
            acquire > hook,
            "source preparation must finish staging before acquiring the library mutation session"
        );
        Assert.Contains("changed between staging and publishing", body, StringComparison.Ordinal);
        Assert.Contains("staged?.Dispose()", body, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Classic chapter-part restore stages every restored part archive under the chapter gate
    ///     only, then reacquires the library session and publishes with under-gate revalidation.
    ///     Both the guarded restore path and the legacy unguarded compatibility path remain, and a
    ///     staged/merged/target swap fails closed on publish.
    /// </summary>
    [Fact]
    public void ClassicChapterPartMerger_RestoreStagesOutsideTheLibraryGateAndFailsClosed()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, ChapterPartMergerRelativePath);

        int stageMethod = text.IndexOf("StageRestorePartsAsync(", StringComparison.Ordinal);
        int publishMethod = text.IndexOf(
            "PublishStagedRestorePartsAsync(",
            StringComparison.Ordinal
        );
        Assert.True(stageMethod >= 0, "StageRestorePartsAsync is missing");
        Assert.True(
            publishMethod > stageMethod,
            "restore staging must appear before publish staging"
        );
        int stageCall = text.IndexOf(
            "staging = await StageRestorePartsAsync(",
            StringComparison.Ordinal
        );
        int librarySession = text.IndexOf(
            "ownedLibrarySession = await LibraryMutationSession.TryAcquireAsync(",
            stageCall,
            StringComparison.Ordinal
        );
        Assert.True(stageCall >= 0, "restore staging call is missing");
        Assert.True(
            librarySession > stageCall,
            "restore staging must run before acquiring the library mutation session"
        );
        Assert.Contains("BeginAfterRestoreStagingHookForTest", text, StringComparison.Ordinal);
        Assert.Contains(
            "AfterRestoreStagingHookForTest.Value?.Invoke(",
            text,
            StringComparison.Ordinal
        );
        Assert.Contains("changed after staging", text, StringComparison.Ordinal);
        Assert.Contains(
            "Refusing to publish restored chapter part",
            text,
            StringComparison.Ordinal
        );
        Assert.Contains("if (restoreGuard is null)", text, StringComparison.Ordinal);
        Assert.Contains("if (heldLibraryBatch is null)", text, StringComparison.Ordinal);
        Assert.True(
            CountOccurrences(text, "PublishStagedRestorePartsAsync(") >= 3,
            "both the legacy and guarded restore publish call paths must remain"
        );
    }

    /// <summary>
    ///     Integrity scan chapter-row persistence is one atomic conditional update whose predicate
    ///     matches every guarded field, so a concurrent change between the scan snapshot and persist
    ///     is refused instead of overwritten by a reload-then-save.
    /// </summary>
    [Fact]
    public void ChapterIntegrityPersistence_UsesAtomicConditionalUpdate()
    {
        string repositoryRoot = FindRepositoryRoot();
        string text = ReadSource(repositoryRoot, LibraryIntegrityCheckerRelativePath);

        const string startMarker = "internal async Task PersistChapterMutationsAsync(";
        const string endMarker =
            "private async Task<InvalidOperationException> RefuseChapterRowWriteAsync(";
        int start = text.IndexOf(startMarker, StringComparison.Ordinal);
        int end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(start >= 0, "PersistChapterMutationsAsync is missing");
        Assert.True(end > start, "could not locate the end of PersistChapterMutationsAsync");
        string body = text[start..end];

        Assert.Contains("ExecuteUpdateAsync(", body, StringComparison.Ordinal);
        Assert.Contains(
            "ChapterRowWriteGuard.BuildGuardedRowQuery(",
            body,
            StringComparison.Ordinal
        );
        string guardText = ReadSource(repositoryRoot, ChapterRowWriteGuardRelativePath);
        int helperStart = guardText.IndexOf(
            "internal static IQueryable<Chapter> BuildGuardedRowQuery(",
            StringComparison.Ordinal
        );
        Assert.True(helperStart >= 0, "BuildGuardedRowQuery is missing");
        int helperEnd = guardText.IndexOf(
            "\n    public static async Task<ChapterMarkUpscaledOutcome> TryMarkUpscaledAsync(",
            helperStart,
            StringComparison.Ordinal
        );
        Assert.True(helperEnd > helperStart, "could not locate the end of BuildGuardedRowQuery");
        string guardBody = guardText[helperStart..helperEnd];
        foreach (
            string guardField in new[]
            {
                "c.Id == guardId",
                "c.MangaId == guardMangaId",
                "c.FileName == guardFileName",
                "c.RelativePath == guardRelativePath",
                "c.IsUpscaled == guardIsUpscaled",
                "c.UpscalerProfileId == guardProfileId",
                "c.UpscalerProfileId == null",
            }
        )
        {
            Assert.Contains(guardField, guardBody, StringComparison.Ordinal);
        }

        Assert.Contains("if (affected != 1)", body, StringComparison.Ordinal);
        Assert.False(
            Regex.IsMatch(
                text,
                @"\brow\.(?:RelativePath|IsUpscaled|UpscalerProfileId)\s*=\s*chapter\."
            ),
            "LibraryIntegrityChecker must not overwrite a reloaded row's guarded fields before "
                + "saving; persistence must be the conditional ExecuteUpdateAsync."
        );
    }

    /// <summary>
    ///     Created-directory cleanup runs on every rollback recovery and pre-publish manual cleanup,
    ///     uses empty-only root/symlink-safe staging helpers, preserves nullable old-journal records
    ///     as a safe no-op, propagates sibling created directories and runs batch-wide cleanup after
    ///     every sibling journal recovers while disposing unpublished staged temps before recovery.
    /// </summary>
    [Fact]
    public void CreatedDirectoryCleanup_CoversAllRollbackPathsAndUnsafeEntries()
    {
        string repositoryRoot = FindRepositoryRoot();
        string recoveryText = ReadSource(repositoryRoot, JournalRecoveryRelativePath);
        Assert.Contains(
            "CleanupRecordedCreatedEmptyDirectories(",
            recoveryText,
            StringComparison.Ordinal
        );
        Assert.False(
            recoveryText.Contains("publishedTargetDeleted", StringComparison.Ordinal),
            "created-directory cleanup must not be gated on this recovery pass deleting the "
                + "published target: pre-publish rollbacks and crash-retry passes still own it."
        );
        int deleteJournal = recoveryText.IndexOf(
            "ChapterMergeJournal.Delete(journalPath);",
            StringComparison.Ordinal
        );
        int cleanupAfterDelete = recoveryText.IndexOf(
            "CleanupRecordedCreatedEmptyDirectories(read.Record, logger);",
            deleteJournal,
            StringComparison.Ordinal
        );
        Assert.True(
            deleteJournal >= 0 && cleanupAfterDelete > deleteJournal,
            "created-directory cleanup must run after the journal is removed on rollback recovery"
        );

        string stagingText = ReadSource(repositoryRoot, StagingDirectoriesRelativePath);
        Assert.Contains("LinkTarget", stagingText, StringComparison.Ordinal);
        Assert.Contains("IsStrictlyUnderDirectoryBothWays", stagingText, StringComparison.Ordinal);
        Assert.Contains("NormalizeAllowedRoots", stagingText, StringComparison.Ordinal);

        string journalText = ReadSource(repositoryRoot, JournalRelativePath);
        Assert.Contains(
            "public List<string>? CreatedDirectories { get; set; }",
            journalText,
            StringComparison.Ordinal
        );

        string coordinatorText = ReadSource(repositoryRoot, CoordinatorRelativePath);
        Assert.Contains("MergeCreatedDirectories(", coordinatorText, StringComparison.Ordinal);
        Assert.True(
            CountOccurrences(coordinatorText, "CleanupRecordedCreatedEmptyDirectories(") >= 3,
            "coordinator must run created-directory cleanup for successful, save-failure and "
                + "batch/offline recovery paths"
        );
        int unpublishedGate = coordinatorText.IndexOf(
            "if (!publishedJournalPaths.Contains(stagedWrite.Staged.JournalPath))",
            StringComparison.Ordinal
        );
        int unpublishedDispose =
            unpublishedGate >= 0
                ? coordinatorText.IndexOf(
                    "stagedWrite.Staged.Dispose();",
                    unpublishedGate,
                    StringComparison.Ordinal
                )
                : -1;
        int rollbackRecovery =
            unpublishedDispose >= 0
                ? coordinatorText.IndexOf(
                    "ChapterMergeJournalRecovery.RecoverAsync(",
                    unpublishedDispose,
                    StringComparison.Ordinal
                )
                : -1;
        Assert.True(
            unpublishedGate >= 0
                && unpublishedDispose > unpublishedGate
                && rollbackRecovery > unpublishedDispose,
            "unpublished staged writes must be disposed before coordinator rollback recovery so "
                + "their temps cannot mask an empty staging-created directory"
        );
    }

    /// <summary>
    ///     Scan index freshness pairs the library graph with a mutation stamp captured before the
    ///     graph query (no recapture after the graph), revalidates the built index's stamp, and
    ///     retries an invalidated/advanced load only a bounded number of times before returning a
    ///     stale-marked index so callers fail closed.
    /// </summary>
    [Fact]
    public void ScanIndexFreshness_StampCaptureIsCoherent()
    {
        string repositoryRoot = FindRepositoryRoot();
        string scanText = ReadSource(repositoryRoot, ScanCacheRelativePath);

        Assert.Contains("GetLibraryGraphWithStampAsync(", scanText, StringComparison.Ordinal);
        Assert.True(
            CountOccurrences(scanText, "RejectBuiltIndexIfMutationAdvanced(") >= 3,
            "LibraryScanCache must reject both the direct and preloaded-graph built indexes when "
                + "their stamp advanced"
        );

        int baselineCapture = scanText.IndexOf(
            "LibraryMutationStamp baselineStamp = CaptureLibraryMutationStamp(library);",
            StringComparison.Ordinal
        );
        int sourceCheck = scanText.IndexOf(
            "HasStaleLibrarySourceCache(library.Id, baselineStamp)",
            StringComparison.Ordinal
        );
        Assert.True(
            baselineCapture >= 0 && sourceCheck > baselineCapture,
            "the baseline mutation stamp must be captured before source-cache freshness is judged"
        );
        int pairedGraph = scanText.IndexOf(
            "(List<Manga> libraryMangas, LibraryMutationStamp graphStamp)",
            StringComparison.Ordinal
        );
        Assert.True(
            pairedGraph > sourceCheck,
            "the library graph must be read together with its pre-query mutation stamp"
        );
        int builtIndex = scanText.IndexOf(
            "OriginalArchiveIndex built = await OriginalArchiveIndex.LoadForLibraryAsync(",
            pairedGraph,
            StringComparison.Ordinal
        );
        Assert.True(
            builtIndex > pairedGraph,
            "the index must be built from the paired graph stamp"
        );
        Assert.True(
            Regex.IsMatch(
                scanText,
                @"OriginalArchiveIndex built = await OriginalArchiveIndex\.LoadForLibraryAsync\(\s*context,\s*library,\s*libraryMangas,\s*graphStamp,\s*cancellationToken\s*\)"
            ),
            "the scan cache must build the index with the supplied graph stamp instead of "
                + "recapturing a stamp after the graph query"
        );

        string originalText = ReadSource(repositoryRoot, OriginalArchiveIndexRelativePath);
        Assert.True(
            Regex.IsMatch(
                originalText,
                @"LoadForLibraryAsync\(\s*ApplicationDbContext dbContext,\s*Library library,\s*IReadOnlyList<Manga> preloadedLibraryMangas,\s*LibraryMutationStamp suppliedMutationStamp,\s*CancellationToken cancellationToken\s*\)",
                RegexOptions.Singleline
            ),
            "OriginalArchiveIndex must accept the preloaded library graph together with the "
                + "mutation stamp captured before that graph was read"
        );

        string cachedText = ReadSource(repositoryRoot, CachedOriginalArchiveIndexRelativePath);
        Assert.Contains(
            "private const int MaxReloadAttempts = 3;",
            cachedText,
            StringComparison.Ordinal
        );
        Assert.Contains("loadedMutationAdvanced", cachedText, StringComparison.Ordinal);
        Assert.Contains("for (int attempt = 0; ; attempt++)", cachedText, StringComparison.Ordinal);
        int invalidate = cachedText.IndexOf("loaded.Invalidate();", StringComparison.Ordinal);
        int bounded = cachedText.IndexOf(
            "if (attempt + 1 >= MaxReloadAttempts)",
            StringComparison.Ordinal
        );
        Assert.True(
            invalidate >= 0 && bounded > invalidate,
            "CachedOriginalArchiveIndex must invalidate and retry an advanced/invalidated load a "
                + "bounded number of times before returning a stale-marked index"
        );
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
