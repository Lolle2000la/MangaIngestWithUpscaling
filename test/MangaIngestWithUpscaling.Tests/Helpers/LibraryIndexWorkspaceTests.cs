using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
/// Pins the <see cref="LibraryIndexWorkspace" /> contract: one validated snapshot per slot reused
/// with zero loader calls while it stays current, fail-closed drop+reload when a stored snapshot is
/// stale, version-changed, uncovered or invalid, O(1) clone isolation so boundary invalidation
/// never poisons the stored snapshot, settlement that accepts only the expected +1 publication and
/// drops on any external version change or delta failure, and a differential comparison of settled
/// delta sequences against a freshly rebuilt index.
/// </summary>
public class LibraryIndexWorkspaceTests
{
    private static string UniqueRoot(string tag) =>
        Path.Combine(
            Path.GetTempPath(),
            $"library-index-workspace-{tag}-" + Guid.NewGuid().ToString("N")
        );

    private static OriginalArchiveIndex VersionedIndex(
        IEnumerable<OriginalArchiveEntry> entries,
        params string?[] roots
    ) => OriginalArchiveIndex.FromEntries(entries, isComplete: true, libraryRoots: roots);

    /// <summary>
    /// Builds a metadata-backed (notRoot + titles) versioned index, the only kind the delta
    /// helpers accept, from a synthetic chapter graph rooted at <paramref name="root" />.
    /// </summary>
    private static OriginalArchiveIndex MetadataBackedIndex(
        string root,
        int chapterId,
        string fileName,
        string relativePath,
        string title = "Series",
        string? upscaledRoot = null
    )
    {
        var library = new Library
        {
            Name = "WorkspaceLib",
            NotUpscaledLibraryPath = root,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga
        {
            Id = chapterId,
            PrimaryTitle = title,
            Library = library,
        };
        var chapter = new Chapter
        {
            Id = chapterId,
            MangaId = chapterId,
            FileName = fileName,
            RelativePath = relativePath,
            Manga = manga,
        };
        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);
        return index;
    }

    private static FreshOriginalArchiveIndexLoader CountingLoader(
        Func<OriginalArchiveIndex> factory,
        out Func<int> callCount
    )
    {
        int calls = 0;
        callCount = () => Volatile.Read(ref calls);
        return _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(factory());
        };
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrLoadAsync_StoredSnapshotValid_ReturnsIsolatedCloneWithoutCallingLoader()
    {
        string root = UniqueRoot("reuse");
        OriginalArchiveIndex stored = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            root
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([root]), stored);
        FreshOriginalArchiveIndexLoader loader = CountingLoader(
            () =>
                VersionedIndex(
                    [new OriginalArchiveEntry(2, Path.Combine(root, "Other.cbz"))],
                    root
                ),
            out Func<int> loaderCalls
        );

        OriginalArchiveIndex? first = await workspace.GetOrLoadAsync(
            "library",
            LibraryRootSet.Create([root]),
            loader,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(first);
        Assert.Equal(0, loaderCalls());
        Assert.NotSame(stored, first);
        Assert.True(first!.SharesIndexStorageWith(stored));
        Assert.Single(first.Entries);

        // The boundary invalidating the clone it was handed must not poison the stored snapshot:
        // the next acquisition still reuses the stored instance with zero loader calls.
        first.Invalidate();
        OriginalArchiveIndex? second = await workspace.GetOrLoadAsync(
            "library",
            LibraryRootSet.Create([root]),
            loader,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(second);
        Assert.Equal(0, loaderCalls());
        Assert.True(second!.SharesIndexStorageWith(stored));
        Assert.True(workspace.HasSlot("library"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrLoadAsync_LoaderCalledOnceAcrossRepeatedAcquisitionsWithoutPublication()
    {
        string root = UniqueRoot("once");
        OriginalArchiveIndex stored = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Ch1.cbz"))],
            root
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([root]), stored);
        FreshOriginalArchiveIndexLoader loader = CountingLoader(
            () =>
                VersionedIndex([new OriginalArchiveEntry(1, Path.Combine(root, "Ch1.cbz"))], root),
            out Func<int> loaderCalls
        );

        // Simulate an N-chapter loop that acquires the snapshot once per chapter without any
        // publication: the full load happens exactly once, every later chapter reuses the clone.
        for (int chapter = 0; chapter < 8; chapter++)
        {
            OriginalArchiveIndex? index = await workspace.GetOrLoadAsync(
                "library",
                LibraryRootSet.Create([root]),
                loader,
                TestContext.Current.CancellationToken
            );
            Assert.NotNull(index);
        }

        Assert.Equal(0, loaderCalls());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrLoadAsync_ExternalVersionChange_DropsStoredSnapshotAndReloadsFresh()
    {
        string root = UniqueRoot("stale");
        OriginalArchiveIndex stale = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Ch1.cbz"))],
            root
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([root]), stale);

        // A completed library mutation epoch advanced the version after the snapshot was captured.
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        OriginalArchiveIndex fresh = VersionedIndex(
            [
                new OriginalArchiveEntry(1, Path.Combine(root, "Ch1.cbz")),
                new OriginalArchiveEntry(2, Path.Combine(root, "Ch2.cbz")),
            ],
            root
        );
        FreshOriginalArchiveIndexLoader loader = CountingLoader(
            () => fresh,
            out Func<int> loaderCalls
        );

        OriginalArchiveIndex? result = await workspace.GetOrLoadAsync(
            "library",
            LibraryRootSet.Create([root]),
            loader,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(result);
        Assert.Equal(1, loaderCalls());
        Assert.True(result!.SharesIndexStorageWith(fresh));
        Assert.Null(result.GetMutationStaleReason());
        Assert.Equal(2, result.Entries.Count);
        // The stale stored snapshot was dropped, not resurrected: the fresh one is now stored.
        Assert.True(stale.IsStale);

        // The next acquisition reuses the fresh snapshot without another load.
        OriginalArchiveIndex? second = await workspace.GetOrLoadAsync(
            "library",
            LibraryRootSet.Create([root]),
            loader,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(second);
        Assert.Equal(1, loaderCalls());
        Assert.True(second!.SharesIndexStorageWith(fresh));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrLoadAsync_StoredSnapshotNotCoveringRequiredRoots_DropsAndReloads()
    {
        string rootA = UniqueRoot("cover-a");
        string rootB = UniqueRoot("cover-b");
        OriginalArchiveIndex stored = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            rootA
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([rootA]), stored);

        OriginalArchiveIndex fresh = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            rootA,
            rootB
        );
        FreshOriginalArchiveIndexLoader loader = CountingLoader(
            () => fresh,
            out Func<int> loaderCalls
        );

        OriginalArchiveIndex? result = await workspace.GetOrLoadAsync(
            "library",
            LibraryRootSet.Create([rootA, rootB]),
            loader,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(result);
        Assert.Equal(1, loaderCalls());
        Assert.True(result!.SharesIndexStorageWith(fresh));
        Assert.True(stored.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetOrLoadAsync_InvalidOrFailedFreshLoad_LeavesSlotEmptyAndReturnsNull()
    {
        string root = UniqueRoot("fail-closed");
        var workspace = new LibraryIndexWorkspace();
        LibraryRootSet roots = LibraryRootSet.Create([root]);

        // The supplied loader throws.
        FreshOriginalArchiveIndexLoader throwingLoader = _ =>
            throw new InvalidOperationException("database unavailable");
        Assert.Null(
            await workspace.GetOrLoadAsync(
                "library",
                roots,
                throwingLoader,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(workspace.HasSlot("library"));

        // The loader returns an incomplete index.
        Assert.Null(
            await workspace.GetOrLoadAsync(
                "library",
                roots,
                _ =>
                    Task.FromResult(
                        OriginalArchiveIndex.FromEntries(
                            [],
                            isComplete: false,
                            failureReason: "scan failed",
                            libraryRoots: [root]
                        )
                    ),
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(workspace.HasSlot("library"));

        // The loader returns an unversioned index (no library roots captured).
        Assert.Null(
            await workspace.GetOrLoadAsync(
                "library",
                roots,
                _ => Task.FromResult(OriginalArchiveIndex.FromEntries([])),
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(workspace.HasSlot("library"));

        // A stored snapshot poisoned by an external publication is not served when the fresh load
        // also fails closed.
        workspace.Seed("library", roots, VersionedIndex([], root));
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.Null(
            await workspace.GetOrLoadAsync(
                "library",
                roots,
                throwingLoader,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(workspace.HasSlot("library"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SettleAsync_ExpectedPublication_VerifiesRefreshesStampAndAppliesDelta()
    {
        string rootA = UniqueRoot("settle-a");
        string rootB = UniqueRoot("settle-b");
        string movedPath = Path.Combine(rootB, "Series", "Ch1.cbz");
        // The delta helpers require library metadata (notRoot + titles), which only the
        // chapter-graph loader path provides; FromSingleChapter captures the stamp for both
        // configured roots just like LoadForLibraryAsync does.
        OriginalArchiveIndex stored = MetadataBackedIndex(
            rootA,
            chapterId: 1,
            "Ch1.cbz",
            "Ch1.cbz",
            upscaledRoot: rootB
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([rootA, rootB]), stored);

        // The committed boundary mutation published exactly +1 over root A's gate keys.
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
        long versionBeforeSettle = MutationGateTestSupport.Version(rootA, rootB);

        FreshOriginalArchiveIndexLoader loader = CountingLoader(
            () =>
                throw new InvalidOperationException(
                    "settlement must not reload when verification passes"
                ),
            out Func<int> loaderCalls
        );

        bool settled = await workspace.SettleAsync(
            "library",
            LibraryRootSet.Create([rootA]),
            index => index.TryAddChapterPaths(1, [movedPath]),
            heldBatch: null,
            TestContext.Current.CancellationToken
        );

        Assert.True(settled);
        // Settlement never publishes: the version advanced only by the expected publication.
        Assert.Equal(versionBeforeSettle, MutationGateTestSupport.Version(rootA, rootB));

        // The stored snapshot is now current and carries the delta; reuse needs no loader call.
        OriginalArchiveIndex? reused = await workspace.GetOrLoadAsync(
            "library",
            LibraryRootSet.Create([rootA, rootB]),
            loader,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(reused);
        Assert.Equal(0, loaderCalls());
        Assert.Null(reused!.GetMutationStaleReason());
        Assert.Contains(reused.Entries, entry =>
            entry.ChapterId == 1 && string.Equals(entry.Path, movedPath, StringComparison.Ordinal)
        );
        Assert.Contains(reused.Entries, entry =>
            entry.ChapterId == 1
            && string.Equals(entry.Path, Path.Combine(rootA, "Ch1.cbz"), StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SettleAsync_ExternalPublicationBeyondExpected_FailsClosedAndDropsSlot()
    {
        string rootA = UniqueRoot("settle-ext-a");
        string rootB = UniqueRoot("settle-ext-b");
        // Metadata-backed so the delta would succeed if verification passed: the only reason
        // settlement can fail here is the unexpected external publication.
        OriginalArchiveIndex stored = MetadataBackedIndex(
            rootA,
            chapterId: 1,
            "Ch1.cbz",
            "Ch1.cbz",
            upscaledRoot: rootB
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([rootA, rootB]), stored);

        // root A advanced as expected, but root B also advanced: another mutation published too.
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
        LibraryArchiveMutationGate.MarkLibraryMutated([rootB]);

        bool settled = await workspace.SettleAsync(
            "library",
            LibraryRootSet.Create([rootA]),
            index => index.TryAddChapterPaths(1, [Path.Combine(rootB, "X.cbz")]),
            heldBatch: null,
            TestContext.Current.CancellationToken
        );

        Assert.False(settled);
        Assert.False(workspace.HasSlot("library"));
        Assert.True(stored.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SettleAsync_DeltaFailure_DropsSnapshotFailClosed()
    {
        string rootA = UniqueRoot("settle-delta");
        OriginalArchiveIndex stored = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            rootA
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([rootA]), stored);
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);

        bool settled = await workspace.SettleAsync(
            "library",
            LibraryRootSet.Create([rootA]),
            // The delta cannot be applied (e.g. the chapter vanished from the index).
            _ => null,
            heldBatch: null,
            TestContext.Current.CancellationToken
        );

        Assert.False(settled);
        Assert.False(workspace.HasSlot("library"));
        Assert.True(stored.IsStale);

        // Settling an empty slot fails closed instead of fabricating a snapshot.
        Assert.False(
            await workspace.SettleAsync(
                "library",
                null,
                null,
                heldBatch: null,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SettleAsync_HeldBatchMustCoverCapturedRoots_OtherwiseFailClosed()
    {
        string rootA = UniqueRoot("settle-held-a");
        string rootB = UniqueRoot("settle-held-b");
        OriginalArchiveIndex stored = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            rootA,
            rootB
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([rootA, rootB]), stored);
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);

        using LibraryMutationBatch partialBatch =
            await LibraryArchiveMutationGate.AcquireBatchAsync(
                [rootA],
                TestContext.Current.CancellationToken
            );
        bool settled = await workspace.SettleAsync(
            "library",
            LibraryRootSet.Create([rootA]),
            null,
            heldBatch: partialBatch,
            TestContext.Current.CancellationToken
        );

        Assert.False(settled);
        Assert.False(workspace.HasSlot("library"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SettleAsync_NoExpectedPublication_KeepsSnapshotOnlyWhileVersionsUnchanged()
    {
        string rootA = UniqueRoot("settle-keep");
        OriginalArchiveIndex stored = VersionedIndex(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            rootA
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([rootA]), stored);
        FreshOriginalArchiveIndexLoader loader = CountingLoader(
            () => throw new InvalidOperationException("must not reload"),
            out Func<int> loaderCalls
        );

        // Nothing published and no delta: the snapshot stays stored and current.
        Assert.True(
            await workspace.SettleAsync(
                "library",
                null,
                null,
                heldBatch: null,
                TestContext.Current.CancellationToken
            )
        );
        Assert.True(workspace.HasSlot("library"));
        Assert.NotNull(
            await workspace.GetOrLoadAsync(
                "library",
                LibraryRootSet.Create([rootA]),
                loader,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(0, loaderCalls());

        // A publication the caller did not expect fails closed even without a delta.
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
        Assert.False(
            await workspace.SettleAsync(
                "library",
                null,
                null,
                heldBatch: null,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(workspace.HasSlot("library"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SettleAsync_UnderCallerHeldBatch_DoesNotPublishAndSettles()
    {
        string rootA = UniqueRoot("settle-batch");
        OriginalArchiveIndex stored = MetadataBackedIndex(
            rootA,
            chapterId: 1,
            "Ch1.cbz",
            "Ch1.cbz"
        );
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([rootA]), stored);
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);

        using LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [rootA],
            TestContext.Current.CancellationToken
        );
        long versionBefore = MutationGateTestSupport.Version(rootA);
        bool settled = await workspace.SettleAsync(
            "library",
            LibraryRootSet.Create([rootA]),
            index => index.TryAddChapterPaths(1, [Path.Combine(rootA, "Ch2.cbz")]),
            heldBatch: batch,
            TestContext.Current.CancellationToken
        );

        Assert.True(settled);
        // The validation batch was never marked: disposing (below) must not publish anything.
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(rootA));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SettledDeltaSequence_MatchesFreshlyRebuiltIndex()
    {
        string root = UniqueRoot("differential");
        string ch1 = Path.Combine(root, "Series", "Ch1.cbz");
        string ch2 = Path.Combine(root, "Series", "Ch2.cbz");
        string ch1Moved = Path.Combine(root, "Series", "Ch1-renamed.cbz");
        string ch2Added = Path.Combine(root, "Series", "Ch2-extra.cbz");

        // The delta helpers require library metadata, so the baseline comes from the
        // chapter-graph loader path; chapter 2's entry is folded in with a direct delta before
        // the workspace sequence starts (the stamp is still current at that point).
        OriginalArchiveIndex baseline = MetadataBackedIndex(
            root,
            chapterId: 1,
            "Ch1.cbz",
            Path.Combine("Series", "Ch1.cbz")
        );
        OriginalArchiveIndex? withChapter2 = baseline.TryAddChapterPaths(2, [ch2]);
        Assert.NotNull(withChapter2);
        baseline = withChapter2!;
        var workspace = new LibraryIndexWorkspace();
        workspace.Seed("library", LibraryRootSet.Create([root]), baseline);

        // Step 1: the boundary moved chapter 1 and published.
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.True(
            await workspace.SettleAsync(
                "library",
                LibraryRootSet.Create([root]),
                index => index.TryMoveChapterPath(1, ch1, ch1Moved),
                heldBatch: null,
                TestContext.Current.CancellationToken
            )
        );

        // Step 2: the boundary added an original alias for chapter 2 and published again.
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.True(
            await workspace.SettleAsync(
                "library",
                LibraryRootSet.Create([root]),
                index => index.TryAddChapterPaths(2, [ch2Added]),
                heldBatch: null,
                TestContext.Current.CancellationToken
            )
        );

        // Step 3: the boundary removed chapter 2's original path and published again.
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.True(
            await workspace.SettleAsync(
                "library",
                LibraryRootSet.Create([root]),
                index => index.TryRemoveChapterPath(2, ch2),
                heldBatch: null,
                TestContext.Current.CancellationToken
            )
        );

        OriginalArchiveIndex? settled = await workspace.GetOrLoadAsync(
            "library",
            LibraryRootSet.Create([root]),
            _ => throw new InvalidOperationException("the settled snapshot must be reusable"),
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(settled);

        // Oracle: the index a full fresh reload with the resulting database/filesystem state
        // would have produced.
        OriginalArchiveIndex oracle = VersionedIndex(
            [new OriginalArchiveEntry(1, ch1Moved), new OriginalArchiveEntry(2, ch2Added)],
            root
        );

        var settledEntries = settled!
            .Entries.Select(entry => (entry.ChapterId, entry.Path))
            .OrderBy(pair => pair.ChapterId)
            .ThenBy(pair => pair.Path, StringComparer.Ordinal)
            .ToList();
        var oracleEntries = oracle
            .Entries.Select(entry => (entry.ChapterId, entry.Path))
            .OrderBy(pair => pair.ChapterId)
            .ThenBy(pair => pair.Path, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(oracleEntries, settledEntries);

        // Decisions agree on the paths that matter after the delta sequence.
        foreach (
            string path in new[] { ch1Moved, ch2, ch2Added, Path.Combine(root, "Foreign.cbz") }
        )
        {
            ArchiveDecision settledDecision = settled!.Evaluate(
                path,
                ownerChapterId: 2,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            ArchiveDecision oracleDecision = oracle.Evaluate(
                path,
                ownerChapterId: 2,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(oracleDecision.Action, settledDecision.Action);
        }
    }
}
