using System.Collections;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Testing;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Pins the immutable stamp/index integration: a published generation makes the old snapshot
///     refuse while a structurally-sharing refresh produces a current replacement, concurrent
///     readers never observe the refresh, an independent reference oracle, the legacy adapters and
///     the central validator agree on every snapshot state, and none of the read/validate/refresh
///     paths probe the file system. Probe counts are pinned through scoped async-flow-local probes.
/// </summary>
public class LibraryMutationStampIntegrationTests : IDisposable
{
    // Literal canonical refusal reasons, pinned independently of the production constants so the
    // differential matrix and the constants test cannot drift together.
    private const string MissingSnapshotReasonLiteral =
        "a complete versioned original archive index is required";
    private const string StaleIndexReasonLiteral =
        "the original archive index is stale because the library changed after it was loaded";
    private const string StaleMutationReasonLiteral =
        "the protected original archive index predates a completed library-wide mutation; reload the index before mutating";
    private const string UnversionedReasonLiteral =
        "the original archive index is not versioned for the current library mutation state; load it under the library mutation gate with its library roots";
    private const string UncoveredReasonLiteral =
        "the original archive index does not carry mutation versions for the required library root(s)";
    private const string ConflictReasonLiteral =
        "the combined original archive indexes carry conflicting mutation versions for a shared gate key";

    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("library-mutation-stamp-integration-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RefreshMutationVersionBaseline_PublishedGeneration_ReturnsSharingSnapshotAndKeepsOldImmutable()
    {
        string root = CreateRoot("refresh");
        try
        {
            OriginalArchiveIndex index = VersionedIndex(root);
            OriginalArchiveIndex oldTwin = VersionedIndex(root);
            IReadOnlyList<OriginalArchiveEntry> materialized = index.Entries;
            IReadOnlyDictionary<string, long> oldMap = index.LibraryMutationVersions;
            long[] oldValues = oldMap.Values.ToArray();
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);

            using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
            batch.MarkMutationStarting();
            batch.PublishMutationVersion();

            OriginalArchiveIndex? refreshed = null;

            // One refresh inside a scoped probe: the refresh performs no filesystem probes, and
            // the baseline-operation counter is process-global (concurrently running tests also
            // advance it), so the returned sharing snapshot — not a counter delta — is the
            // assertion.
            AssertProbeCount(
                () => refreshed = index.RefreshMutationVersionBaseline(batch.RootSet),
                0
            );

            Assert.NotNull(refreshed);
            OriginalArchiveIndex snapshot = refreshed!;
            Assert.NotSame(index, snapshot);
            Assert.True(snapshot.SharesIndexStorageWith(index));
            Assert.Same(materialized, snapshot.Entries);
            Assert.Equal(index.ResolvedEntryPathCallCount, snapshot.ResolvedEntryPathCallCount);

            // The superseded snapshot keeps its captured state untouched.
            Assert.Same(oldMap, index.LibraryMutationVersions);
            Assert.Equal(oldValues, index.LibraryMutationVersions.Values.ToArray());
            Assert.Equal([root], index.CapturedLibraryRoots);

            // The old snapshot refuses through its generation mismatch and becomes stale.
            Assert.Equal(
                LibraryMutationStamp.StaleLibraryMutationReason,
                index.GetMutationStaleReason()
            );
            Assert.True(index.IsStale);

            // Central validation accepts the refreshed snapshot and rejects the pre-publish twin
            // with the same canonical reason. (The twin is a second instance because validating
            // the already-refused <paramref name="index" /> would report its manual staleness
            // instead of the generation mismatch.)
            Assert.True(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    snapshot,
                    rootSet,
                    out string? refreshedReason
                )
            );
            Assert.Null(refreshedReason);
            Assert.Null(snapshot.GetMutationStaleReason());
            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    oldTwin,
                    rootSet,
                    out string? twinReason
                )
            );
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, twinReason);
            Assert.Contains("predates a completed", twinReason, StringComparison.Ordinal);
            Assert.True(oldTwin.IsStale);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RefreshMutationVersionBaseline_StaleIncompleteOrEmptyRoots_ReturnNullAndWithStampKeepsInstance()
    {
        string root = CreateRoot("refresh-null");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);
            LibraryMutationStamp stamp = LibraryMutationCoordinator.CaptureStamp(rootSet);

            OriginalArchiveIndex stale = VersionedIndex(root);
            stale.Invalidate();
            Assert.Null(stale.RefreshMutationVersionBaseline(rootSet));
            Assert.Same(stale, stale.WithStamp(stamp));

            OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
                [],
                isComplete: false,
                failureReason: "load failed",
                libraryRoots: [root]
            );
            Assert.Null(incomplete.RefreshMutationVersionBaseline(rootSet));
            Assert.Same(incomplete, incomplete.WithStamp(stamp));

            OriginalArchiveIndex current = VersionedIndex(root);
            Assert.Null(current.RefreshMutationVersionBaseline(LibraryRootSet.Empty));
            Assert.NotNull(current.RefreshMutationVersionBaseline(rootSet));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RefreshMutationVersionBaseline_ConcurrentReadersAlwaysObserveTheOldSnapshot()
    {
        string root = CreateRoot("readers");
        try
        {
            OriginalArchiveIndex old = OriginalArchiveIndex.FromEntries(
                [
                    new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz")),
                    new OriginalArchiveEntry(2, Path.Combine(root, "Series", "Ch2.cbz")),
                ],
                libraryRoots: [root]
            );
            IReadOnlyDictionary<string, long> oldMap = old.LibraryMutationVersions;
            long[] oldValues = oldMap.Values.ToArray();
            string[] oldRoots = old.CapturedLibraryRoots.ToArray();

            const int ReaderCount = 4;
            const int ReadsPerReader = 500;
            var start = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var observations = new System.Collections.Concurrent.ConcurrentQueue<(
                bool SameMap,
                bool SameValues,
                bool SameRoots
            )>();
            var readers = new Task[ReaderCount];
            for (int reader = 0; reader < ReaderCount; reader++)
            {
                readers[reader] = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        for (int read = 0; read < ReadsPerReader; read++)
                        {
                            IReadOnlyDictionary<string, long> map = old.LibraryMutationVersions;
                            IReadOnlyList<string> roots = old.CapturedLibraryRoots;
                            observations.Enqueue(
                                (
                                    ReferenceEquals(map, oldMap),
                                    map.Values.SequenceEqual(oldValues),
                                    roots.SequenceEqual(oldRoots)
                                )
                            );
                        }
                    },
                    TestContext.Current.CancellationToken
                );
            }

            Task refresher = Task.Run(
                async () =>
                {
                    await start.Task;
                    using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([
                        root,
                    ]);
                    batch.MarkMutationStarting();
                    batch.PublishMutationVersion();
                    Assert.NotNull(old.RefreshMutationVersionBaseline(batch.RootSet));
                },
                TestContext.Current.CancellationToken
            );

            start.SetResult();
            await Task.WhenAll(
                readers
                    .Concat([refresher])
                    .Select(task =>
                        task.WaitAsync(
                            TimeSpan.FromSeconds(10),
                            TestContext.Current.CancellationToken
                        )
                    )
            );

            Assert.Equal(ReaderCount * ReadsPerReader, observations.Count);
            Assert.All(observations, observation =>
            {
                Assert.True(observation.SameMap, "the captured map reference changed");
                Assert.True(observation.SameValues, "the captured versions changed");
                Assert.True(observation.SameRoots, "the captured roots changed");
            });

            // The refreshed generation leaves the old snapshot refusing and the new one current.
            Assert.Equal(
                LibraryMutationStamp.StaleLibraryMutationReason,
                old.GetMutationStaleReason()
            );
            Assert.True(old.IsStale);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RefreshMutationVersionBaseline_ConcurrentInvalidateRace_NeverReturnsStaleOrSameInstance()
    {
        string root = CreateRoot("stale-race");
        try
        {
            const int Iterations = 200;
            const int RefreshesPerIteration = 4;
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);

            for (int iteration = 0; iteration < Iterations; iteration++)
            {
                OriginalArchiveIndex old = VersionedIndex(root);
                var start = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                List<OriginalArchiveIndex?> results = new();

                Task invalidator = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        old.Invalidate();
                    },
                    TestContext.Current.CancellationToken
                );

                Task refresher = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        for (int refresh = 0; refresh < RefreshesPerIteration; refresh++)
                        {
                            results.Add(old.RefreshMutationVersionBaseline(rootSet));
                        }
                    },
                    TestContext.Current.CancellationToken
                );

                start.SetResult();
                await Task.WhenAll(
                    invalidator.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    ),
                    refresher.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    )
                );

                Assert.True(old.IsStale);
                foreach (OriginalArchiveIndex? result in results)
                {
                    if (result is null)
                    {
                        continue;
                    }

                    // A refresh must never hand back the invalidated instance or a copy of it:
                    // the returned snapshot is a fresh sharing instance that stays current and
                    // passes central validation.
                    Assert.NotSame(old, result);
                    Assert.False(result.IsStale);
                    Assert.True(result.SharesIndexStorageWith(old));
                    Assert.Null(result.GetMutationStaleReason());
                    Assert.True(
                        LibraryMutationValidation.TryValidateVersionedSnapshot(
                            result,
                            rootSet,
                            out string? resultReason
                        )
                    );
                    Assert.Null(resultReason);
                }

                // The invalidated snapshot still fails central validation with the stale reason.
                Assert.False(
                    LibraryMutationValidation.TryValidateVersionedSnapshot(
                        old,
                        rootSet,
                        out string? staleReason
                    )
                );
                Assert.Equal(OriginalArchiveIndex.StaleIndexReason, staleReason);
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Validation_ReferenceOracleLegacyAdaptersAndCentralValidatorAgreeOnEverySnapshotState()
    {
        string rootA = CreateRoot("diff-a");
        string rootB = CreateRoot("diff-b");
        try
        {
            AssertDifferentialParity(
                "null snapshot",
                () => null,
                () => null,
                [rootA],
                MissingSnapshotReasonLiteral
            );

            AssertDifferentialParity(
                "current complete covering",
                () => VersionedIndex(rootA),
                () => VersionedIndex(rootA),
                [rootA],
                null
            );

            AssertDifferentialParity(
                "stale through explicit invalidation",
                () => InvalidatedIndex(rootA),
                () => InvalidatedIndex(rootA),
                [rootA],
                StaleIndexReasonLiteral
            );

            AssertDifferentialParity(
                "stale after published mutation",
                () => MarkStaleIndex(rootA),
                () => MarkStaleIndex(rootA),
                [rootA],
                StaleMutationReasonLiteral
            );

            AssertDifferentialParity(
                "version changed through a held-gate batch",
                () => BatchStaleIndex(rootA),
                () => BatchStaleIndex(rootA),
                [rootA],
                StaleMutationReasonLiteral
            );

            AssertDifferentialParity(
                "incomplete with roots",
                () => IncompleteIndex(rootA),
                () => IncompleteIndex(rootA),
                [rootA],
                "the original archive index is incomplete (load failed)"
            );

            AssertDifferentialParity(
                "unversioned without roots",
                () => InternalTestSeams.CreateUnversionedOriginalArchiveIndex([UnversionedEntry()]),
                () => InternalTestSeams.CreateUnversionedOriginalArchiveIndex([UnversionedEntry()]),
                [rootA],
                UnversionedReasonLiteral
            );

            AssertDifferentialParity(
                "missing root coverage",
                () => VersionedIndex(rootA),
                () => VersionedIndex(rootA),
                [rootA, rootB],
                UncoveredReasonLiteral
            );

            AssertDifferentialParity(
                "conflicting combine",
                BuildConflictCombine,
                BuildConflictCombine,
                [rootA],
                $"the original archive index is incomplete ({ConflictReasonLiteral})"
            );
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }

        OriginalArchiveEntry UnversionedEntry() => new(1, Path.Combine(rootA, "Series", "Ch1.cbz"));

        OriginalArchiveIndex? BuildConflictCombine()
        {
            OriginalArchiveIndex first = VersionedIndex(rootA);
            LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
            OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(2, Path.Combine(rootA, "Series", "Ch2.cbz"))],
                libraryRoots: [rootA]
            );
            return OriginalArchiveIndex.Combine(first, second);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CanonicalRefusalReasonConstants_MatchLiteralStrings()
    {
        // Pinned once here, independently of the differential matrix, so a constant change
        // cannot silently redefine the expected outcomes: every literal in the matrix above
        // must still equal the production constant it claims to predict.
        Assert.Equal(StaleIndexReasonLiteral, OriginalArchiveIndex.StaleIndexReason);
        Assert.Equal(StaleMutationReasonLiteral, OriginalArchiveIndex.StaleLibraryMutationReason);
        Assert.Equal(StaleMutationReasonLiteral, LibraryMutationStamp.StaleLibraryMutationReason);
        Assert.Equal(UnversionedReasonLiteral, OriginalArchiveIndex.UnversionedSnapshotReason);
        Assert.Equal(UnversionedReasonLiteral, LibraryMutationStamp.UnversionedSnapshotReason);
        Assert.Equal(UncoveredReasonLiteral, OriginalArchiveIndex.UncoveredSnapshotRootReason);
        Assert.Equal(UncoveredReasonLiteral, LibraryMutationStamp.UncoveredSnapshotRootReason);
        Assert.Equal(
            MissingSnapshotReasonLiteral,
            OriginalArchiveIndex.MissingVersionedSnapshotReason
        );
        Assert.Equal(
            MissingSnapshotReasonLiteral,
            LibraryMutationStamp.MissingVersionedSnapshotReason
        );
        Assert.Equal(ConflictReasonLiteral, LibraryMutationStamp.ConflictReason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Validation_FailingSnapshotState_RefusesBeforeEnumeratingRequiredRoots()
    {
        string root = CreateRoot("throwing-roots");
        try
        {
            // Every observation gets its own instance: a version-change refusal invalidates the
            // instance it observes, and all snapshots are built before the batch is acquired so
            // the mutation-marking factory never runs while the gate is held.
            OriginalArchiveIndex stale = VersionedIndex(root);
            stale.Invalidate();

            OriginalArchiveIndex changedFirst = VersionedIndex(root);
            LibraryArchiveMutationGate.MarkLibraryMutated([root]);

            OriginalArchiveIndex changedSecond = VersionedIndex(root);
            LibraryArchiveMutationGate.MarkLibraryMutated([root]);

            using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);

            // A snapshot state that already refuses must not touch the required-roots sequence:
            // the throwing enumerable turns any enumeration into a test failure.
            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    null,
                    new ThrowingRoots(),
                    out string? missingReason
                )
            );
            Assert.Equal(MissingSnapshotReasonLiteral, missingReason);

            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    null,
                    new ThrowingRoots(),
                    batch,
                    out string? missingBatchReason
                )
            );
            Assert.Equal(MissingSnapshotReasonLiteral, missingBatchReason);

            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    stale,
                    new ThrowingRoots(),
                    out string? staleReason
                )
            );
            Assert.Equal(StaleIndexReasonLiteral, staleReason);

            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    stale,
                    new ThrowingRoots(),
                    batch,
                    out string? staleBatchReason
                )
            );
            Assert.Equal(StaleIndexReasonLiteral, staleBatchReason);

            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    changedFirst,
                    new ThrowingRoots(),
                    out string? changedReason
                )
            );
            Assert.Equal(StaleMutationReasonLiteral, changedReason);

            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    changedSecond,
                    new ThrowingRoots(),
                    batch,
                    out string? changedBatchReason
                )
            );
            Assert.Equal(StaleMutationReasonLiteral, changedBatchReason);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CentralValidator_ReportsExactReasonsAndInvalidatesOnlyVersionChanges()
    {
        string rootA = CreateRoot("reasons-a");
        string rootB = CreateRoot("reasons-b");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([rootA]);

            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    null,
                    rootSet,
                    out string? missingReason
                )
            );
            Assert.Equal(OriginalArchiveIndex.MissingVersionedSnapshotReason, missingReason);

            OriginalArchiveIndex unversioned =
                InternalTestSeams.CreateUnversionedOriginalArchiveIndex([
                    new OriginalArchiveEntry(1, Path.Combine(rootA, "Series", "Ch1.cbz")),
                ]);
            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    unversioned,
                    rootSet,
                    out string? unversionedReason
                )
            );
            Assert.Equal(OriginalArchiveIndex.UnversionedSnapshotReason, unversionedReason);
            Assert.False(unversioned.IsStale);

            OriginalArchiveIndex uncovered = VersionedIndex(rootA);
            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    uncovered,
                    LibraryRootSet.Create([rootA, rootB]),
                    out string? uncoveredReason
                )
            );
            Assert.Equal(OriginalArchiveIndex.UncoveredSnapshotRootReason, uncoveredReason);
            Assert.False(uncovered.IsStale);

            OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
                [],
                isComplete: false,
                failureReason: "load failed",
                libraryRoots: [rootA]
            );
            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    incomplete,
                    rootSet,
                    out string? incompleteReason
                )
            );
            Assert.Equal(
                "the original archive index is incomplete (load failed)",
                incompleteReason
            );
            Assert.False(incomplete.IsStale);

            OriginalArchiveIndex versionChanged = VersionedIndex(rootA);
            LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    versionChanged,
                    rootSet,
                    out string? staleReason
                )
            );
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, staleReason);
            Assert.Contains("predates a completed", staleReason, StringComparison.Ordinal);
            Assert.True(versionChanged.IsStale);

            // The instance adapter reports the same canonical reason on its own instance.
            OriginalArchiveIndex adapterInstance = VersionedIndex(rootA);
            LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
            Assert.False(
                adapterInstance.ValidateVersionedForMutation([rootA], out string? adapterReason)
            );
            Assert.Equal(LibraryMutationStamp.StaleLibraryMutationReason, adapterReason);

            // A conflicting combine refuses with the conflict reason and stays uninvalidated.
            OriginalArchiveIndex first = VersionedIndex(rootA);
            LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
            OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(2, Path.Combine(rootA, "Series", "Ch2.cbz"))],
                libraryRoots: [rootA]
            );
            OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);
            Assert.False(combined.IsComplete);
            Assert.Contains(
                "conflicting mutation versions",
                combined.FailureReason,
                StringComparison.Ordinal
            );
            Assert.False(
                LibraryMutationValidation.TryValidateVersionedSnapshot(
                    combined,
                    rootSet,
                    out string? combinedReason
                )
            );
            Assert.Contains(
                "conflicting mutation versions",
                combinedReason!,
                StringComparison.Ordinal
            );
            Assert.False(combined.IsStale);
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ValidationCoverageAndBaselineRefresh_ProbeNoFileSystem()
    {
        string rootA = CreateRoot("probe-a");
        string rootB = CreateRoot("probe-b");
        try
        {
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(1, Path.Combine(rootA, "Series", "Ch1.cbz"))],
                libraryRoots: [rootA, rootB]
            );
            LibraryRootSet rootSet = LibraryRootSet.Create([rootA, rootB]);
            LibraryMutationStamp stamp = index.MutationStamp;
            using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([
                rootA,
                rootB,
            ]);

            AssertProbeCount(() => Assert.Null(index.GetMutationStaleReason()), 0);
            AssertProbeCount(() => Assert.True(stamp.Covers(rootSet)), 0);
            AssertProbeCount(() => Assert.Null(stamp.Validate(rootSet)), 0);
            AssertProbeCount(() => Assert.True(batch.CoversAll([rootA, rootB])), 0);
            AssertProbeCount(() => Assert.True(batch.Covers(rootA)), 0);
            AssertProbeCount(
                () =>
                    Assert.True(
                        LibraryMutationValidation.TryValidateVersionedSnapshot(
                            index,
                            rootSet,
                            out string? _
                        )
                    ),
                0
            );
            AssertProbeCount(
                () =>
                    Assert.True(
                        LibraryMutationValidation.TryValidateVersionedSnapshot(
                            index,
                            [rootA, rootB],
                            batch,
                            out string? _
                        )
                    ),
                0
            );

            // Positive control: without the held batch the same roots resolve through the file
            // system, so the zero-probe assertions above are meaningful.
            AssertProbeCount(
                () =>
                    Assert.True(
                        LibraryMutationValidation.TryValidateVersionedSnapshot(
                            index,
                            [rootA, rootB],
                            out string? _
                        )
                    ),
                2
            );

            AssertProbeCount(
                () => Assert.NotNull(index.RefreshMutationVersionBaseline(batch.RootSet)),
                0
            );
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CachedIndex_RefreshBaselineIfCurrent_SwapsToSharingSnapshotWithoutProbes()
    {
        string root = CreateRoot("cache");
        int[] loadCount = [0];
        Task<OriginalArchiveIndex> Load(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref loadCount[0]);
            return Task.FromResult(VersionedIndex(root));
        }

        try
        {
            CachedOriginalArchiveIndex cached = new();
            OriginalArchiveIndex old = await cached.GetAsync(
                Load,
                TestContext.Current.CancellationToken
            );
            IReadOnlyList<OriginalArchiveEntry> materialized = old.Entries;

            using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
            batch.MarkMutationStarting();
            batch.PublishMutationVersion();

            // One refresh inside a scoped probe: the swap performs no filesystem probes. The
            // process-global baseline-operation counter is deliberately not asserted —
            // concurrently running tests also advance it, and a counter-delta retry would
            // re-run this state-changing swap. The swap's effect is pinned below instead: the
            // cache serves the refreshed sharing snapshot without reloading.
            AssertProbeCount(() => cached.RefreshBaselineIfCurrent(batch.RootSet), 0);

            OriginalArchiveIndex next = await cached.GetAsync(
                Load,
                TestContext.Current.CancellationToken
            );
            Assert.Equal(1, loadCount[0]);
            Assert.NotSame(old, next);
            Assert.True(next.SharesIndexStorageWith(old));
            Assert.Same(materialized, next.Entries);
            Assert.Null(next.GetMutationStaleReason());

            // The superseded snapshot still refuses through its generation mismatch.
            Assert.Equal(
                LibraryMutationStamp.StaleLibraryMutationReason,
                old.GetMutationStaleReason()
            );
            Assert.True(old.IsStale);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static OriginalArchiveIndex VersionedIndex(string root) =>
        OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );

    private static OriginalArchiveIndex MarkStaleIndex(string root)
    {
        OriginalArchiveIndex index = VersionedIndex(root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        return index;
    }

    private static OriginalArchiveIndex InvalidatedIndex(string root)
    {
        OriginalArchiveIndex index = VersionedIndex(root);
        index.Invalidate();
        return index;
    }

    private static OriginalArchiveIndex IncompleteIndex(string root) =>
        OriginalArchiveIndex.FromEntries(
            [],
            isComplete: false,
            failureReason: "load failed",
            libraryRoots: [root]
        );

    private static OriginalArchiveIndex BatchStaleIndex(string root)
    {
        OriginalArchiveIndex index = VersionedIndex(root);
        using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
        batch.MarkMutationStarting();
        batch.PublishMutationVersion();
        return index;
    }

    /// <summary>
    ///     Runs an independent reference oracle, the legacy index adapter and the central validator
    ///     against equivalent snapshots of one case and pins that they agree on the outcome, the
    ///     reason, the resulting staleness and the known-batch reuse path. Each observation gets
    ///     its own factory-built instance because validation can invalidate the instance it
    ///     observes.
    /// </summary>
    private void AssertDifferentialParity(
        string caseName,
        Func<OriginalArchiveIndex?> legacyFactory,
        Func<OriginalArchiveIndex?> freshFactory,
        string?[] requiredRoots,
        string? expectedReason
    )
    {
        // The oracle decides the outcome from the captured version map through the map-based
        // legacy gate APIs, without calling either validator under test.
        OriginalArchiveIndex? oracleSnapshot = legacyFactory();
        (bool oracleOk, string? oracleReason) = ReferenceOracleValidate(
            oracleSnapshot,
            requiredRoots
        );

        OriginalArchiveIndex? legacy = legacyFactory();
        bool legacyOk = OriginalArchiveIndex.TryValidateVersionedSnapshot(
            legacy,
            requiredRoots,
            out string? legacyReason
        );

        OriginalArchiveIndex? fresh = freshFactory();
        bool freshOk = LibraryMutationValidation.TryValidateVersionedSnapshot(
            fresh,
            LibraryRootSet.Create(requiredRoots),
            out string? freshReason
        );

        Assert.Equal(oracleOk, legacyOk);
        Assert.Equal(oracleOk, freshOk);
        Assert.Equal(oracleReason, legacyReason);
        Assert.Equal(oracleReason, freshReason);
        if (expectedReason is not null)
        {
            Assert.Equal(expectedReason, oracleReason);
            Assert.Equal(expectedReason, legacyReason);
            Assert.Equal(expectedReason, freshReason);
        }

        // All three agree on the resulting staleness: the oracle invalidates explicitly on a
        // version change, exactly as the validators' own staleness check does.
        Assert.Equal(oracleSnapshot?.IsStale ?? false, legacy?.IsStale ?? false);
        Assert.Equal(oracleSnapshot?.IsStale ?? false, fresh?.IsStale ?? false);

        Assert.Equal(
            OriginalArchiveIndex.ValidateVersionedSnapshot(legacyFactory(), requiredRoots),
            LibraryMutationValidation.ValidateVersionedSnapshot(
                freshFactory(),
                LibraryRootSet.Create(requiredRoots)
            )
        );

        // Build the known-batch comparison snapshots before acquiring the outer batch: some
        // factories acquire the gate for the same roots themselves, and the gate is not
        // reentrant, so holding the batch across a factory call would deadlock.
        OriginalArchiveIndex? withBatchSnapshot = freshFactory();
        OriginalArchiveIndex? withoutBatchSnapshot = freshFactory();

        using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(requiredRoots);
        bool withBatchOk = LibraryMutationValidation.TryValidateVersionedSnapshot(
            withBatchSnapshot,
            requiredRoots,
            batch,
            out string? withBatchReason
        );
        bool withoutBatchOk = LibraryMutationValidation.TryValidateVersionedSnapshot(
            withoutBatchSnapshot,
            requiredRoots,
            out string? withoutBatchReason
        );
        Assert.Equal(withBatchOk, withoutBatchOk);
        Assert.Equal(withBatchReason, withoutBatchReason);
    }

    /// <summary>
    ///     The independent reference oracle for snapshot validation: decides the outcome from the
    ///     snapshot's captured version map through the map-based legacy gate APIs
    ///     (<see cref="LibraryArchiveMutationGate.HasMutationVersionChanged" /> and
    ///     <see cref="LibraryArchiveMutationGate.MutationVersionsCoverRoots" />) without calling
    ///     either validator under test. A version change explicitly invalidates the snapshot,
    ///     mirroring the validators' own staleness side effect.
    /// </summary>
    private static (bool Ok, string? Reason) ReferenceOracleValidate(
        OriginalArchiveIndex? snapshot,
        string?[] requiredRoots
    )
    {
        if (snapshot is null)
        {
            return (false, MissingSnapshotReasonLiteral);
        }

        if (snapshot.IsStale)
        {
            return (false, StaleIndexReasonLiteral);
        }

        if (!snapshot.IsComplete)
        {
            return (
                false,
                $"the original archive index is incomplete ({snapshot.FailureReason ?? "unknown load failure"})"
            );
        }

        IReadOnlyDictionary<string, long> captured = snapshot.LibraryMutationVersions;
        if (captured.Count == 0)
        {
            return (false, UnversionedReasonLiteral);
        }

        if (LibraryArchiveMutationGate.HasMutationVersionChanged(captured))
        {
            snapshot.Invalidate();
            return (false, StaleMutationReasonLiteral);
        }

        if (!LibraryArchiveMutationGate.MutationVersionsCoverRoots(captured, requiredRoots))
        {
            return (false, UncoveredReasonLiteral);
        }

        return (true, null);
    }

    /// <summary>
    ///     Runs <paramref name="operation" /> inside a scoped gate-key-resolution probe and pins
    ///     the exact number of resolutions it performed. The scope is async-flow-local, so it is
    ///     isolated from concurrently running tests — unlike the process-global
    ///     <see cref="PhysicalPathResolver.GateKeyResolutionCount" />, which a delta would have to
    ///     retry through pollution windows and which would re-run state-changing operations.
    /// </summary>
    private static void AssertProbeCount(Action operation, long expectedCount)
    {
        using PhysicalPathResolver.GateKeyResolutionProbeScope scope =
            PhysicalPathResolver.BeginGateKeyResolutionProbe();
        operation();
        Assert.Equal(expectedCount, scope.Count);
    }

    /// <summary>
    ///     A required-roots sequence that fails the test if enumerated: a snapshot state that
    ///     already refuses must not reach root resolution.
    /// </summary>
    private sealed class ThrowingRoots : IEnumerable<string?>
    {
        public IEnumerator<string?> GetEnumerator() =>
            throw new InvalidOperationException(
                "a failing snapshot state must refuse before required roots are enumerated"
            );

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private string CreateRoot(string name)
    {
        string root = Path.Combine(_tempRoot, $"{name}-{Guid.NewGuid().ToString("N")}");
        Directory.CreateDirectory(root);
        return root;
    }

    private void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
