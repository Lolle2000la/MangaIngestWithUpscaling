using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
/// Pins the zero-work composite index returned by <see cref="OriginalArchiveIndex.Combine" />:
/// the deduplicated first-then-second entry union, cross-child evaluation and alias lookup with
/// the exact decisions a rebuilt index produced, fail-closed staleness that never touches the
/// children's stamps, delta refusal without library metadata, O(1) sharing clones, and a
/// randomized differential comparison against the rebuilt-index oracle.
/// </summary>
public class OriginalArchiveIndexCompositeTests
{
    private static string UniqueRoot(string tag) =>
        Path.Combine(
            Path.GetTempPath(),
            $"original-index-composite-{tag}-" + Guid.NewGuid().ToString("N")
        );

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_PerformsZeroPathResolutionsAndZeroEntryIndexBuilding()
    {
        string rootA = UniqueRoot("zero-a");
        string rootB = UniqueRoot("zero-b");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Series", "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        Assert.Equal(1, first.ResolvedEntryPathCallCount);
        Assert.Equal(1, second.ResolvedEntryPathCallCount);

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        Assert.True(combined.IsComplete);
        Assert.Null(combined.FailureReason);
        // The composite builds no index and resolves no path of its own — not even when its
        // entries are materialized, which only concatenates the children's entry lists.
        Assert.Equal(0, combined.ResolvedEntryPathCallCount);
        Assert.Equal(0, combined.IndexedEntryOperationsCount);
        IReadOnlyList<OriginalArchiveEntry> entries = combined.Entries;
        Assert.Equal(2, entries.Count);
        Assert.Same(first.Entries[0], entries[0]);
        Assert.Same(second.Entries[0], entries[1]);
        Assert.Equal(0, combined.ResolvedEntryPathCallCount);
        Assert.Equal(0, combined.IndexedEntryOperationsCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_EntriesAreDeduplicatedUnionPreservingChildOrder()
    {
        string rootA = UniqueRoot("dedup-a");
        string rootB = UniqueRoot("dedup-b");
        string pathA1 = Path.Combine(rootA, "Ch1.cbz");
        string pathA2 = Path.Combine(rootA, "Ch2.cbz");
        string pathB2 = Path.Combine(rootB, "Ch2.cbz");
        string pathB3 = Path.Combine(rootB, "Ch3.cbz");
        var firstEntries = new List<OriginalArchiveEntry>
        {
            new(1, pathA1),
            // An internal duplicate of the first child's entries is kept verbatim, exactly as the
            // rebuilt combined index kept first.Entries whole.
            new(1, pathA1),
            new(2, pathA2),
        };
        var secondEntries = new List<OriginalArchiveEntry>
        {
            // Duplicate (ChapterId, Path) of the first child's entries: skipped.
            new(1, pathA1),
            // Same chapter id but a different path string: kept.
            new(2, pathB2),
            new(3, pathB3),
        };
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            firstEntries,
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            secondEntries,
            libraryRoots: [rootB]
        );

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        IReadOnlyList<OriginalArchiveEntry> entries = combined.Entries;
        Assert.Equal(5, entries.Count);
        Assert.Same(firstEntries[0], entries[0]);
        Assert.Same(firstEntries[1], entries[1]);
        Assert.Same(firstEntries[2], entries[2]);
        Assert.Same(secondEntries[1], entries[3]);
        Assert.Same(secondEntries[2], entries[4]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_NestedCompositesFlattenLeavesInFirstThenSecondOrder()
    {
        string rootA = UniqueRoot("nested-a");
        string rootB = UniqueRoot("nested-b");
        string pathA1 = Path.Combine(rootA, "Ch1.cbz");
        string pathA2 = Path.Combine(rootA, "Ch2.cbz");
        string pathB3 = Path.Combine(rootB, "Ch3.cbz");
        OriginalArchiveIndex leafA = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex leafB = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1), new OriginalArchiveEntry(2, pathA2)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex leafC = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, pathA2), new OriginalArchiveEntry(3, pathB3)],
            libraryRoots: [rootB]
        );

        OriginalArchiveIndex inner = OriginalArchiveIndex.Combine(leafA, leafB);
        Assert.True(inner.IsComplete);
        OriginalArchiveIndex outer = OriginalArchiveIndex.Combine(inner, leafC);

        Assert.True(outer.IsComplete);
        IReadOnlyList<OriginalArchiveEntry> entries = outer.Entries;
        Assert.Equal(3, entries.Count);
        Assert.Equal((1, pathA1), (entries[0].ChapterId, entries[0].Path));
        Assert.Equal((2, pathA2), (entries[1].ChapterId, entries[1].Path));
        Assert.Equal((3, pathB3), (entries[2].ChapterId, entries[2].Path));
        Assert.Equal(0, outer.ResolvedEntryPathCallCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_EvaluateWalksChildrenInOrderWithExactConflictStrings()
    {
        string rootA = UniqueRoot("eval-a");
        string rootB = UniqueRoot("eval-b");
        string pathA1 = Path.Combine(rootA, "Series", "Ch1.cbz");
        string pathB2 = Path.Combine(rootB, "Series", "Ch2.cbz");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, pathB2)],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        // A candidate matching the second child's entry refuses with the same string a rebuilt
        // index produced.
        ArchiveDecision conflict = combined.Evaluate(
            pathB2,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, conflict.Action);
        Assert.Equal(
            $"candidate '{pathB2}' is the same as original archive path '{pathB2}' owned by chapter 2; this operation does not target the owner's original archive",
            conflict.Reason
        );

        // An own-target operation on the second child's entry proceeds even though the matching
        // entry lives in the second child.
        ArchiveDecision ownProceed = combined.Evaluate(
            pathB2,
            ownerChapterId: 2,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, ownProceed.Action);
        Assert.Equal(
            $"candidate '{pathB2}' is the original archive owned by chapter 2 and is distinct from every other recorded original archive path",
            ownProceed.Reason
        );

        // An own-target operation that matches no entry of the owner chapter refuses.
        string distinct = Path.Combine(rootA, "New", "Distinct.cbz");
        ArchiveDecision noOwn = combined.Evaluate(
            distinct,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, noOwn.Action);
        Assert.Equal(
            $"candidate '{distinct}' does not match any original archive path owned by chapter 1",
            noOwn.Reason
        );

        // A proven-distinct candidate proceeds and reports the deduplicated union count.
        string distinct2 = Path.Combine(rootB, "New", "Distinct2.cbz");
        ArchiveDecision proceed = combined.Evaluate(
            distinct2,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, proceed.Action);
        Assert.Equal(
            $"candidate '{distinct2}' is proven distinct from all 2 recorded original archive paths",
            proceed.Reason
        );

        // Owned-move evaluation sees across children: the move target matching the second
        // child's entry conflicts, and a move of the first child's own entry proceeds.
        ArchiveDecision moveConflict = combined.EvaluateOwnedMoveTarget(
            pathB2,
            ownerChapterId: 1,
            NullLogger.Instance,
            sourcePath: pathA1
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, moveConflict.Action);
        Assert.Equal(
            $"the move target '{pathB2}' is the same as original archive path '{pathB2}' owned by chapter 2",
            moveConflict.Reason
        );
        ArchiveDecision moveProceed = combined.EvaluateOwnedMoveTarget(
            pathA1,
            ownerChapterId: 1,
            NullLogger.Instance,
            sourcePath: pathB2
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, moveProceed.Action);
        Assert.Equal(
            $"the move target '{pathA1}' matches an original archive path owned by chapter 1 and is proven distinct from every other chapter's original archive path and from the move source",
            moveProceed.Reason
        );

        // The before-proceed hook receives the composite instance itself.
        List<OriginalArchiveIndex> seen = [];
        combined.BeforeProceedCheck = index => seen.Add(index);
        combined.Evaluate(
            Path.Combine(rootA, "New", "Distinct3.cbz"),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        combined.Evaluate(
            pathA1,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(2, seen.Count);
        Assert.All(seen, index => Assert.Same(combined, index));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_FindSameOrAliasPathReturnsEarliestMatchAcrossChildren()
    {
        string rootA = UniqueRoot("alias-a");
        string rootB = UniqueRoot("alias-b");
        string shared = Path.Combine(rootA, "Shared", "Ch.cbz");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [
                new OriginalArchiveEntry(1, shared),
                new OriginalArchiveEntry(2, Path.Combine(rootA, "Other.cbz")),
            ],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(3, shared)],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        OriginalAliasResult earliest = combined.FindSameOrAliasPath(
            shared,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, earliest.Status);
        Assert.Equal(1, earliest.MatchedEntry!.ChapterId);

        OriginalAliasResult skipFirst = combined.FindSameOrAliasPath(shared, excludedChapterId: 1);
        Assert.Equal(OriginalAliasStatus.Match, skipFirst.Status);
        Assert.Equal(3, skipFirst.MatchedEntry!.ChapterId);

        OriginalAliasResult skipMiddle = combined.FindSameOrAliasPath(shared, excludedChapterId: 2);
        Assert.Equal(OriginalAliasStatus.Match, skipMiddle.Status);
        Assert.Equal(1, skipMiddle.MatchedEntry!.ChapterId);

        OriginalAliasResult skipBoth = combined.FindSameOrAliasPath(shared, excludedChapterId: 3);
        Assert.Equal(OriginalAliasStatus.Match, skipBoth.Status);
        Assert.Equal(1, skipBoth.MatchedEntry!.ChapterId);

        string distinct = Path.Combine(rootB, "New", "Distinct.cbz");
        OriginalAliasResult noMatch = combined.FindSameOrAliasPath(
            distinct,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.NoMatch, noMatch.Status);
        Assert.Null(noMatch.MatchedEntry);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_FallbackEntriesFailClosedInChildOrderWithoutClassification()
    {
        string rootA = UniqueRoot("fallback-a");
        string rootB = UniqueRoot("fallback-b");
        const string whitespace = "   ";
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, whitespace)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        string distinct = Path.Combine(rootB, "New", "Distinct.cbz");
        ArchiveDecision decision = combined.Evaluate(
            distinct,
            ownerChapterId: 99,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains(
            "could not be verified distinct from",
            decision.Reason,
            StringComparison.Ordinal
        );
        Assert.Contains("chapter 1", decision.Reason, StringComparison.Ordinal);
        // The first child's fallback entry refuses before any filesystem classification, exactly
        // like the rebuilt index's earliest-entry fallback semantics.
        Assert.Equal(0, combined.ClassifyPathIdentityCallCount);
        Assert.Equal(1, combined.EvaluationEntriesExaminedCount);

        OriginalAliasResult alias = combined.FindSameOrAliasPath(distinct, excludedChapterId: null);
        Assert.Equal(OriginalAliasStatus.Match, alias.Status);
        Assert.Equal(1, alias.MatchedEntry!.ChapterId);
        Assert.Equal(whitespace, alias.MatchedEntry.Path);

        OriginalAliasResult excluded = combined.FindSameOrAliasPath(distinct, excludedChapterId: 1);
        Assert.Equal(OriginalAliasStatus.NoMatch, excluded.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_StaleInputsFailClosedWithoutTouchingChildrensStamps()
    {
        string rootA = UniqueRoot("stale-a");
        string rootB = UniqueRoot("stale-b");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);

        // The composite's own captured version predates the mutation: fail closed with the
        // canonical reason.
        string? reason = combined.GetMutationStaleReason();
        Assert.Equal(OriginalArchiveIndex.StaleLibraryMutationReason, reason);
        Assert.True(combined.IsStale);
        // The composite's staleness check never consults a child's stamp, so neither child is
        // invalidated as a side effect.
        Assert.False(first.IsStale);
        Assert.False(second.IsStale);

        // A stale composite refuses evaluation.
        ArchiveDecision decision = combined.Evaluate(
            Path.Combine(rootA, "New", "X.cbz"),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Equal(OriginalArchiveIndex.StaleIndexReason, decision.Reason);

        // Invalidating a child makes the composite stale through child propagation without
        // touching the sibling or either child's stamp evaluation.
        OriginalArchiveIndex first2 = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second2 = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined2 = OriginalArchiveIndex.Combine(first2, second2);
        first2.Invalidate();
        Assert.True(combined2.IsStale);
        Assert.Equal(OriginalArchiveIndex.StaleIndexReason, combined2.GetMutationStaleReason());
        Assert.False(second2.IsStale);
        Assert.Null(combined2.RefreshMutationVersionBaseline([rootA, rootB]));

        // Invalidating the composite itself only marks the composite.
        OriginalArchiveIndex first3 = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second3 = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined3 = OriginalArchiveIndex.Combine(first3, second3);
        combined3.Invalidate();
        Assert.True(combined3.IsStale);
        Assert.False(first3.IsStale);
        Assert.False(second3.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_RefreshMutationVersionBaselineProducesCurrentCompositeSharingChildren()
    {
        string rootA = UniqueRoot("refresh-a");
        string rootB = UniqueRoot("refresh-b");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Ch1.cbz"))],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);
        _ = combined.Entries;
        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);

        // The composite's staleness check must never have consulted the children's stamps for the
        // refresh to succeed: a child stamp check would invalidate the child permanently and
        // poison the composite's IsStale propagation.
        OriginalArchiveIndex? refreshed = combined.RefreshMutationVersionBaseline([rootA, rootB]);

        Assert.NotNull(refreshed);
        Assert.False(refreshed!.IsStale);
        Assert.Null(refreshed.GetMutationStaleReason());
        Assert.False(first.IsStale);
        Assert.False(second.IsStale);
        // The refreshed copy keeps its composite nature: same children array, same materialized
        // entry list, zero resolutions of its own.
        Assert.True(refreshed.SharesIndexStorageWith(combined));
        Assert.Same(combined.Entries, refreshed.Entries);
        Assert.Equal(0, refreshed.ResolvedEntryPathCallCount);
        Assert.Equal(0, refreshed.IndexedEntryOperationsCount);
        Assert.Null(refreshed.TryReplaceChapterEntries(1, [Path.Combine(rootA, "Ch1.cbz")]));

        // With the fresh baseline the composite authorizes mutation again.
        ArchiveDecision decision = refreshed.Evaluate(
            Path.Combine(rootA, "New", "X.cbz"),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_DeltaHelpersAndMetadataRefuseWithoutLibraryMetadata()
    {
        string rootA = UniqueRoot("delta-a");
        string rootB = UniqueRoot("delta-b");
        string pathA1 = Path.Combine(rootA, "Ch1.cbz");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        // The composite carries no library root/title metadata, so every delta helper and
        // metadata-backed lookup refuses exactly like the rebuilt combined index did.
        Assert.Null(combined.TryReplaceChapterEntries(1, [pathA1]));
        Assert.Null(combined.TryMoveChapterPath(1, pathA1, pathA1 + ".moved"));
        Assert.Null(combined.TryRemoveChapterPath(1, pathA1));
        Assert.Null(combined.TryAddChapterPaths(1, [pathA1]));
        Assert.Null(combined.GetTitlesForManga(1));
        Assert.False(combined.TryBuildChapterEntryPaths(1, "Old/Ch.cbz", "Ch.cbz", out _));
        Assert.False(combined.IsChapterPathLookupUsable);
        Assert.False(combined.HasChapterPath(1, pathA1));

        // The rebuilt-index oracle refuses the same operations for the same reason.
        OriginalArchiveIndex oracle = first.WithEntries(
            first.Entries.Concat(second.Entries).ToList()
        );
        Assert.Null(oracle.TryReplaceChapterEntries(1, [pathA1]));
        Assert.Null(oracle.TryMoveChapterPath(1, pathA1, pathA1 + ".moved"));
        Assert.Null(oracle.TryRemoveChapterPath(1, pathA1));
        Assert.Null(oracle.TryAddChapterPaths(1, [pathA1]));
        Assert.Null(oracle.GetTitlesForManga(1));
        Assert.False(oracle.IsChapterPathLookupUsable);
        Assert.False(oracle.HasChapterPath(1, pathA1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Clone_SharesStorageCountersAndEntriesWithIndependentStalenessFlags()
    {
        string root = UniqueRoot("clone");
        string pathA1 = Path.Combine(root, "Series", "Ch1.cbz");
        string pathA2 = Path.Combine(root, "Series", "Ch2.cbz");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1), new OriginalArchiveEntry(2, pathA2)],
            libraryRoots: [root]
        );
        _ = index.Entries;
        long resolutionsBefore = index.ResolvedEntryPathCallCount;
        long operationsBefore = index.IndexedEntryOperationsCount;

        OriginalArchiveIndex clone = index.Clone();

        Assert.True(clone.SharesIndexStorageWith(index));
        Assert.Same(index.Entries, clone.Entries);
        Assert.Same(index.LibraryMutationVersions, clone.LibraryMutationVersions);
        Assert.Same(index.CapturedLibraryRoots, clone.CapturedLibraryRoots);
        // Cloning resolves and indexes nothing: the counters are copied, not re-earned.
        Assert.Equal(resolutionsBefore, clone.ResolvedEntryPathCallCount);
        Assert.Equal(operationsBefore, clone.IndexedEntryOperationsCount);
        Assert.Equal(resolutionsBefore, index.ResolvedEntryPathCallCount);

        // Invalidating either instance only ever marks that instance.
        clone.Invalidate();
        Assert.True(clone.IsStale);
        Assert.False(index.IsStale);
        index.Invalidate();
        Assert.True(index.IsStale);

        // A stale source clone stays stale.
        OriginalArchiveIndex staleSource = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(3, pathA2)],
            libraryRoots: [root]
        );
        staleSource.Invalidate();
        OriginalArchiveIndex staleClone = staleSource.Clone();
        Assert.True(staleClone.IsStale);
        Assert.True(staleSource.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Clone_OfCompositeSharesChildrenAndKeepsCompositeNature()
    {
        string rootA = UniqueRoot("clone-comp-a");
        string rootB = UniqueRoot("clone-comp-b");
        string pathA1 = Path.Combine(rootA, "Ch1.cbz");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);
        _ = combined.Entries;

        OriginalArchiveIndex clone = combined.Clone();

        Assert.True(clone.SharesIndexStorageWith(combined));
        Assert.Same(combined.Entries, clone.Entries);
        Assert.Equal(0, clone.ResolvedEntryPathCallCount);
        // The clone is still a composite: metadata-backed operations refuse.
        Assert.False(clone.IsChapterPathLookupUsable);
        Assert.Null(clone.TryReplaceChapterEntries(1, [pathA1]));

        // The clone shares the children array, so invalidating a child staleness-propagates to
        // both the clone and the source composite.
        first.Invalidate();
        Assert.True(clone.IsStale);
        Assert.True(combined.IsStale);

        // Each instance's own invalidation flag stays independent.
        OriginalArchiveIndex first2 = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second2 = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined2 = OriginalArchiveIndex.Combine(first2, second2);
        OriginalArchiveIndex clone2 = combined2.Clone();
        clone2.Invalidate();
        Assert.True(clone2.IsStale);
        Assert.False(combined2.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void WithStamp_OnCompositeProducesCompositeSharingStorage()
    {
        string rootA = UniqueRoot("stamp-a");
        string rootB = UniqueRoot("stamp-b");
        string pathA1 = Path.Combine(rootA, "Ch1.cbz");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, pathA1)],
            libraryRoots: [rootA]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(rootB, "Ch2.cbz"))],
            libraryRoots: [rootB]
        );
        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);
        _ = combined.Entries;

        LibraryMutationStamp freshStamp = LibraryMutationCoordinator.CaptureStamp(
            LibraryRootSet.Create([rootA, rootB])
        );
        OriginalArchiveIndex stamped = combined.WithStamp(freshStamp);

        Assert.True(stamped.SharesIndexStorageWith(combined));
        Assert.Same(combined.Entries, stamped.Entries);
        Assert.Null(stamped.GetMutationStaleReason());
        // Still a composite: zero own work and metadata-backed refusal.
        Assert.Equal(0, stamped.ResolvedEntryPathCallCount);
        Assert.Null(stamped.TryReplaceChapterEntries(1, [pathA1]));
        Assert.False(stamped.IsChapterPathLookupUsable);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CombineRandomized_MatchesRebuiltIndexEntriesAndDecisions()
    {
        string baseDir = Path.Combine(
            Path.GetTempPath(),
            "original-index-composite-diff-" + Guid.NewGuid().ToString("N")
        );
        var random = new Random(20261222);
        for (int iteration = 0; iteration < 100; iteration++)
        {
            string rootA = Path.Combine(baseDir, $"iter{iteration:000}-a");
            string rootB = Path.Combine(baseDir, $"iter{iteration:000}-b");
            var entriesA = new List<OriginalArchiveEntry>();
            var entriesB = new List<OriginalArchiveEntry>();
            int countA = random.Next(0, 8);
            for (int i = 0; i < countA; i++)
            {
                entriesA.Add(RandomEntry(random, rootA));
            }

            int countB = random.Next(0, 8);
            for (int i = 0; i < countB; i++)
            {
                // Sometimes repeat an entry of the first child verbatim to exercise dedup.
                entriesB.Add(
                    entriesA.Count > 0 && random.Next(4) == 0
                        ? entriesA[random.Next(entriesA.Count)]
                        : RandomEntry(random, rootB)
                );
            }

            OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
                entriesA,
                libraryRoots: [rootA]
            );
            OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
                entriesB,
                libraryRoots: [rootB]
            );
            OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);
            Assert.True(combined.IsComplete, combined.FailureReason);

            // The expected union, computed independently of the index internals: the first
            // child's entries verbatim, then later entries whose (ChapterId, Path) was not seen.
            var union = new List<OriginalArchiveEntry>(entriesA);
            var seen = new HashSet<(int ChapterId, string Path)>(
                entriesA.Select(entry => (entry.ChapterId, entry.Path))
            );
            foreach (OriginalArchiveEntry entry in entriesB)
            {
                if (seen.Add((entry.ChapterId, entry.Path)))
                {
                    union.Add(entry);
                }
            }

            // The oracle rebuilds the combined index the old Combine did: re-resolve every entry
            // into one index over the union.
            OriginalArchiveIndex oracle = first.WithEntries(union);

            IReadOnlyList<OriginalArchiveEntry> combinedEntries = combined.Entries;
            Assert.Equal(union.Count, combinedEntries.Count);
            for (int i = 0; i < union.Count; i++)
            {
                Assert.Equal(union[i].ChapterId, combinedEntries[i].ChapterId);
                Assert.Equal(union[i].Path, combinedEntries[i].Path);
            }

            // The composite did zero work; the oracle re-resolved every union entry.
            Assert.Equal(0, combined.ResolvedEntryPathCallCount);
            Assert.Equal(0, combined.IndexedEntryOperationsCount);
            Assert.Equal(union.Count, oracle.ResolvedEntryPathCallCount);

            var candidates = new List<string>();
            foreach (OriginalArchiveEntry entry in union)
            {
                if (!string.IsNullOrWhiteSpace(entry.Path))
                {
                    candidates.Add(entry.Path);
                }
            }

            candidates.Add(Path.Combine(rootA, $"New{iteration}", "Distinct.cbz"));
            candidates.Add(Path.Combine(rootB, "New", "Distinct.cbz"));
            candidates.Add("   ");
            if (candidates.Count > 2)
            {
                candidates.Add(candidates[random.Next(candidates.Count)]);
            }

            foreach (string candidate in candidates)
            {
                int ownerChapterId = random.Next(1, 6);
                string? moveSource =
                    random.Next(3) == 0 && candidates.Count > 1
                        ? candidates[random.Next(candidates.Count)]
                        : null;
                foreach (bool targetsOwn in new[] { false, true })
                {
                    ArchiveDecision combinedDecision = combined.Evaluate(
                        candidate,
                        ownerChapterId,
                        targetsOwn,
                        NullLogger.Instance
                    );
                    ArchiveDecision oracleDecision = oracle.Evaluate(
                        candidate,
                        ownerChapterId,
                        targetsOwn,
                        NullLogger.Instance
                    );
                    Assert.Equal(oracleDecision.Action, combinedDecision.Action);
                    Assert.Equal(oracleDecision.Reason, combinedDecision.Reason);
                }

                ArchiveDecision combinedMove = combined.EvaluateOwnedMoveTarget(
                    candidate,
                    ownerChapterId,
                    NullLogger.Instance,
                    moveSource
                );
                ArchiveDecision oracleMove = oracle.EvaluateOwnedMoveTarget(
                    candidate,
                    ownerChapterId,
                    NullLogger.Instance,
                    moveSource
                );
                Assert.Equal(oracleMove.Action, combinedMove.Action);
                Assert.Equal(oracleMove.Reason, combinedMove.Reason);

                int? excludedChapterId = random.Next(4) == 0 ? random.Next(1, 6) : null;
                OriginalAliasResult combinedAlias = combined.FindSameOrAliasPath(
                    candidate,
                    excludedChapterId
                );
                OriginalAliasResult oracleAlias = oracle.FindSameOrAliasPath(
                    candidate,
                    excludedChapterId
                );
                Assert.Equal(oracleAlias.Status, combinedAlias.Status);
                Assert.Equal(
                    oracleAlias.MatchedEntry?.ChapterId,
                    combinedAlias.MatchedEntry?.ChapterId
                );
                Assert.Equal(oracleAlias.MatchedEntry?.Path, combinedAlias.MatchedEntry?.Path);
            }
        }
    }

    private static OriginalArchiveEntry RandomEntry(Random random, string root)
    {
        // Whitespace paths exercise the fallback-entry semantics; occasionally a redundant "."
        // segment exercises normalization; occasionally a duplicate path string under another
        // chapter id exercises the dedup key.
        return random.Next(10) == 0
            ? new OriginalArchiveEntry(random.Next(1, 6), "   ")
            : new OriginalArchiveEntry(
                random.Next(1, 6),
                random.Next(6) == 0
                    ? Path.Combine(root, ".", $"Series{random.Next(3)}", $"Ch{random.Next(5)}.cbz")
                    : Path.Combine(root, $"Series{random.Next(3)}", $"Ch{random.Next(5)}.cbz")
            );
    }
}
