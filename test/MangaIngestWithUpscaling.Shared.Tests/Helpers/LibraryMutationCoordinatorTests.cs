using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

/// <summary>
///     Pins the shared mutation-coordinator core: gate keys resolve exactly once per lease/batch/
///     publish/capture/coverage operation, generations stay independent per gate key, the stamp
///     fails closed on empty/unversioned/missing-root input, batches publish exactly once across
///     publish/dispose races, and none of the read paths probe the file system. Probe counts are
///     pinned through scoped async-flow-local probes, so they are exact and isolated from other
///     concurrently running tests.
/// </summary>
public class LibraryMutationCoordinatorTests : IDisposable
{
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("library-mutation-coordinator-tests-")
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
    public void AcquireBatch_ResolvesEachGateKeyOnceAndEveryLaterOperationResolvesNone()
    {
        string root = CreateRoot("resolve");
        try
        {
            AssertProbeCount(
                () =>
                {
                    using LibraryMutationBatch cycle = LibraryArchiveMutationGate.AcquireBatch([
                        root,
                    ]);
                    cycle.Dispose();
                },
                1
            );

            using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
            AssertProbeCount(() => Assert.True(batch.CoversAll([root])), 0);
            AssertProbeCount(() => Assert.True(batch.Covers(root)), 0);
            AssertProbeCount(
                () =>
                    Assert.True(LibraryMutationCoordinator.CaptureStamp(batch.RootSet).IsVersioned),
                0
            );
            AssertProbeCount(batch.MarkMutationStarting, 0);
            AssertProbeCount(batch.PublishMutationVersion, 0);
            AssertProbeCount(batch.Dispose, 0);

            // The acquisition-resolved root set serves every later coverage/subset question
            // without resolving a single key again.
            AssertProbeCount(() => Assert.True(batch.RootSet.Covers(LibraryRootSet.Empty)), 0);
            AssertProbeCount(
                () =>
                {
                    Assert.True(batch.RootSet.TryCreateSubset([root], out LibraryRootSet subset));
                    Assert.True(batch.RootSet.Covers(subset));
                    Assert.True(subset.Covers(LibraryRootSet.Empty));
                },
                0
            );
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_LeaseResolvesEachGateKeyExactlyOnce()
    {
        string root = CreateRoot("lease");
        try
        {
            await AssertProbeCountAsync(
                async () =>
                {
                    await using LibraryArchiveMutationLease lease =
                        await LibraryArchiveMutationGate.AcquireAsync(
                            [root],
                            TestContext.Current.CancellationToken
                        );
                },
                1
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetMutationVersions_ResolvesOncePerDistinctRoot()
    {
        string rootA = CreateRoot("versions-a");
        string rootB = CreateRoot("versions-b");
        try
        {
            IReadOnlyDictionary<string, long> versions = null!;
            AssertProbeCount(
                () =>
                    versions = LibraryArchiveMutationGate.GetMutationVersions([
                        rootA,
                        rootB,
                        rootA,
                        null,
                        "   ",
                    ]),
                2
            );

            IReadOnlyCollection<string> keys = LibraryArchiveMutationGate.GetGateKeysForRoots([
                rootA,
                rootB,
            ]);
            Assert.Equal(keys.Count, versions.Count);
            foreach (string key in keys)
            {
                Assert.True(versions.ContainsKey(key));
            }
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PublishPerRoot_StaleOnlyTheMutatedRootAndVersionsAdvancePerKey()
    {
        string rootA = CreateRoot("gen-a");
        string rootB = CreateRoot("gen-b");
        try
        {
            LibraryRootSet rootSetA = LibraryRootSet.Create([rootA]);
            LibraryRootSet rootSetB = LibraryRootSet.Create([rootB]);
            LibraryMutationStamp stampA = LibraryMutationCoordinator.CaptureStamp(rootSetA);
            LibraryMutationStamp stampB = LibraryMutationCoordinator.CaptureStamp(rootSetB);
            Assert.True(stampA.IsCurrent);
            Assert.True(stampB.IsCurrent);

            IReadOnlyDictionary<string, long> versionsA0 = VersionsOf(rootA);
            IReadOnlyDictionary<string, long> versionsB0 = VersionsOf(rootB);

            LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);

            Assert.False(stampA.IsCurrent);
            Assert.True(stampB.IsCurrent);
            IReadOnlyDictionary<string, long> versionsA1 = VersionsOf(rootA);
            AssertSingleIncrementPerKey(versionsA0, versionsA1);
            Assert.Equal(versionsB0, VersionsOf(rootB));

            LibraryArchiveMutationGate.MarkLibraryMutated([rootB]);

            Assert.False(stampA.IsCurrent);
            Assert.False(stampB.IsCurrent);
            AssertSingleIncrementPerKey(versionsB0, VersionsOf(rootB));
            Assert.Equal(versionsA1, VersionsOf(rootA));

            // A held-gate batch publishing its marked version advances every covered key exactly
            // once. The per-key effect — not the process-global publish counter, which concurrent
            // tests also advance — is the assertion.
            LibraryRootSet bothRoots = LibraryRootSet.Create([rootA, rootB]);
            IReadOnlyDictionary<string, long> bothBefore = VersionsOf(rootA, rootB);
            Assert.Equal(bothRoots.GateKeys.Count, bothBefore.Count);
            PublishBatchVersionOnce([rootA, rootB]);
            IReadOnlyDictionary<string, long> bothAfter = VersionsOf(rootA, rootB);
            Assert.Equal(bothRoots.GateKeys.Count, bothAfter.Count);
            AssertSingleIncrementPerKey(bothBefore, bothAfter);
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RootSetWithSymlinkAlias_ResolvesTwoGateKeysWithOneResolution()
    {
        string realRoot = CreateRoot("alias-real");
        string linkRoot = Path.Combine(_tempRoot, "alias-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            try
            {
                Directory.CreateSymbolicLink(linkRoot, realRoot);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                Assert.Skip("Symbolic links are not supported in this environment.");
            }

            LibraryRootSet linkSet = null!;
            AssertProbeCount(() => linkSet = LibraryRootSet.Create([linkRoot]), 1);
            Assert.Equal(2, linkSet.GateKeys.Count);

            // The alias shares the physical gate key with the real root: publishing through the
            // real spelling invalidates a stamp captured through the alias spelling.
            LibraryMutationStamp stamp = LibraryMutationCoordinator.CaptureStamp(linkSet);
            Assert.True(stamp.IsCurrent);
            LibraryArchiveMutationGate.MarkLibraryMutated([realRoot]);
            Assert.False(stamp.IsCurrent);

            using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([linkRoot]);
            AssertProbeCount(() => Assert.True(batch.Covers(linkRoot)), 0);
        }
        finally
        {
            if (Directory.Exists(linkRoot) || File.Exists(linkRoot))
            {
                Directory.Delete(linkRoot);
            }

            DeleteRoot(realRoot);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EmptyStamp_FailsClosedAndLegacyAdaptersAgreeOnEmptyInput()
    {
        string root = CreateRoot("empty");
        string otherRoot = CreateRoot("empty-other");
        try
        {
            Assert.False(LibraryMutationStamp.Empty.IsVersioned);
            Assert.False(LibraryMutationStamp.Empty.IsCurrent);
            Assert.True(LibraryMutationStamp.Empty.IsEmpty);
            Assert.False(LibraryMutationStamp.Empty.Covers(LibraryRootSet.Empty));
            Assert.False(
                LibraryMutationStamp.Empty.TryValidate(
                    LibraryRootSet.Empty,
                    out string? emptyReason
                )
            );
            Assert.Equal(LibraryMutationStamp.UnversionedSnapshotReason, emptyReason);
            Assert.Equal(
                LibraryMutationStamp.UnversionedSnapshotReason,
                LibraryMutationStamp.Empty.Validate(LibraryRootSet.Empty)
            );
            Assert.False(
                LibraryMutationStamp.Empty.TryValidate(
                    LibraryRootSet.Create([root]),
                    out string? rootReason
                )
            );
            Assert.Equal(LibraryMutationStamp.UnversionedSnapshotReason, rootReason);
            Assert.Same(
                LibraryMutationStamp.Empty,
                LibraryMutationStamp.Create(LibraryRootSet.Empty, new Dictionary<string, long>())
            );

            // A versioned stamp covers the empty root set and its own roots, never a missing one.
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);
            LibraryMutationStamp stamp = LibraryMutationCoordinator.CaptureStamp(rootSet);
            Assert.True(stamp.IsVersioned);
            Assert.True(stamp.IsCurrent);
            Assert.True(stamp.Covers(LibraryRootSet.Empty));
            Assert.True(stamp.Covers(rootSet));
            Assert.True(stamp.TryValidate(rootSet, out string? okReason));
            Assert.Null(okReason);

            LibraryRootSet otherSet = LibraryRootSet.Create([otherRoot]);
            Assert.False(stamp.Covers(otherSet));
            Assert.False(stamp.TryValidate(otherSet, out string? uncoveredReason));
            Assert.Equal(LibraryMutationStamp.UncoveredSnapshotRootReason, uncoveredReason);

            // Generations over a non-empty root set stay unversioned, like the empty stamp.
            LibraryMutationStamp generationless = LibraryMutationStamp.Create(
                rootSet,
                new Dictionary<string, long>()
            );
            Assert.False(generationless.IsVersioned);
            Assert.False(generationless.Covers(rootSet));

            // Legacy adapters fail closed on an empty captured map but accept empty required roots.
            var emptyMap = new Dictionary<string, long>();
            Assert.True(LibraryArchiveMutationGate.HasMutationVersionChanged(emptyMap));
            Assert.True(
                LibraryArchiveMutationGate.MutationVersionsCoverRoots(
                    emptyMap,
                    Array.Empty<string?>()
                )
            );
            Assert.False(LibraryArchiveMutationGate.MutationVersionsCoverRoots(emptyMap, [root]));
        }
        finally
        {
            DeleteRoot(root);
            DeleteRoot(otherRoot);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LegacyGateAdapters_MatchStampAndRootSetSemanticsForVersionedInput()
    {
        string root = CreateRoot("parity");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);
            IReadOnlyDictionary<string, long> versions =
                LibraryArchiveMutationGate.GetMutationVersions([root]);
            LibraryMutationStamp stamp = LibraryMutationCoordinator.CaptureStamp(rootSet);

            Assert.Equal(versions.Count, stamp.Generations.Count);
            foreach (KeyValuePair<string, long> pair in versions)
            {
                Assert.Equal(pair.Value, stamp.Generations[pair.Key]);
            }

            Assert.Equal(
                LibraryArchiveMutationGate.HasMutationVersionChanged(versions),
                !stamp.IsCurrent
            );
            Assert.Equal(
                LibraryArchiveMutationGate.MutationVersionsCoverRoots(versions, [root]),
                stamp.Covers(rootSet)
            );
            Assert.Equal(LibraryArchiveMutationGate.GetGateKeysForRoots([root]), rootSet.GateKeys);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RootSet_SubsetUnionAndContainsRoot_ProbeOnlyUnresolvedRoots()
    {
        string root = CreateRoot("subset");
        string unknown = CreateRoot("subset-unknown");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);

            AssertProbeCount(
                () =>
                {
                    Assert.True(rootSet.TryCreateSubset([root], out LibraryRootSet subset));
                    Assert.True(rootSet.Covers(subset));
                    Assert.True(subset.Covers(LibraryRootSet.Empty));
                    Assert.True(
                        rootSet.TryCreateSubset([root, root], out LibraryRootSet duplicated)
                    );
                    Assert.True(rootSet.Covers(duplicated));
                },
                0
            );

            Assert.False(rootSet.TryCreateSubset([unknown], out LibraryRootSet failed));
            Assert.Same(LibraryRootSet.Empty, failed);

            Assert.True(rootSet.TryCreateSubset([null, "", "   "], out LibraryRootSet blankOnly));
            Assert.True(blankOnly.IsEmpty);
            Assert.True(blankOnly.Covers(LibraryRootSet.Empty));

            Assert.True(rootSet.ContainsRoot(root));
            Assert.True(rootSet.ContainsRoot(root + Path.DirectorySeparatorChar));
            Assert.False(rootSet.ContainsRoot(null));
            Assert.False(rootSet.ContainsRoot("   "));
            Assert.False(rootSet.ContainsRoot(unknown));

            LibraryRootSet other = LibraryRootSet.Create([unknown]);
            AssertProbeCount(
                () =>
                {
                    LibraryRootSet union = LibraryRootSet.Union(rootSet, other);
                    Assert.Equal(2, union.Roots.Count);
                    Assert.Equal(
                        rootSet.GateKeys.Count + other.GateKeys.Count,
                        union.GateKeys.Count
                    );
                    Assert.True(union.Covers(rootSet));
                    Assert.True(union.Covers(other));
                },
                0
            );

            string extra = CreateRoot("subset-extra");
            try
            {
                AssertProbeCount(
                    () =>
                    {
                        LibraryRootSet union = LibraryRootSet.Union(rootSet, other, [extra]);
                        Assert.Equal(3, union.Roots.Count);
                    },
                    1
                );
            }
            finally
            {
                DeleteRoot(extra);
            }
        }
        finally
        {
            DeleteRoot(root);
            DeleteRoot(unknown);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PublishThenDispose_KeepsVersionPublishedExactlyOnce()
    {
        string root = CreateRoot("publish-once");
        try
        {
            IReadOnlyDictionary<string, long> before = VersionsOf(root);
            LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
            batch.MarkMutationStarting();
            batch.PublishMutationVersion();
            batch.Dispose();

            Assert.True(batch.MutationVersionPublished);
            AssertSingleIncrementPerKey(before, VersionsOf(root));

            // An explicit publication followed by disposal must not bump a second time. Assert
            // the isolated per-key effect rather than the process-global publish counter, which
            // concurrently running tests also advance and which would need a state-changing retry.
            IReadOnlyDictionary<string, long> beforeExplicit = VersionsOf(root);
            PublishMarkedVersionOnce(root);
            AssertSingleIncrementPerKey(beforeExplicit, VersionsOf(root));

            // Disposal without a mark publishes nothing.
            IReadOnlyDictionary<string, long> beforeUnmarked = VersionsOf(root);
            using (LibraryMutationBatch unmarked = LibraryArchiveMutationGate.AcquireBatch([root]))
            {
                unmarked.Dispose();
            }

            Assert.Equal(beforeUnmarked, VersionsOf(root));

            // A mutation flow that fails after marking still publishes through disposal.
            IReadOnlyDictionary<string, long> failedBefore = VersionsOf(root);
            using (LibraryMutationBatch failed = LibraryArchiveMutationGate.AcquireBatch([root]))
            {
                failed.MarkMutationStarting();
                try
                {
                    throw new InvalidOperationException("simulated mutation failure");
                }
                catch (InvalidOperationException)
                {
                    // The failure is contained; disposal must still publish the bump.
                }

                failed.Dispose();

                Assert.True(failed.MutationVersionPublished);
            }

            AssertSingleIncrementPerKey(failedBefore, VersionsOf(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DisposeTwice_PublishesOnceOnlyWhenMarkedAndAlwaysReleasesGate()
    {
        string root = CreateRoot("dispose-twice");
        try
        {
            IReadOnlyDictionary<string, long> before = VersionsOf(root);
            LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
            batch.Dispose();
            batch.Dispose();

            Assert.Equal(before, VersionsOf(root));
            Assert.False(batch.MutationVersionPublished);
            Assert.True(batch.IsDisposed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));

            // A marked batch publishes exactly once across a repeated disposal.
            LibraryMutationBatch marked = LibraryArchiveMutationGate.AcquireBatch([root]);
            marked.MarkMutationStarting();
            marked.Dispose();
            marked.Dispose();
            Assert.True(marked.MutationVersionPublished);
            AssertSingleIncrementPerKey(before, VersionsOf(root));
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static void PublishMarkedVersionOnce(string root)
    {
        using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
        batch.MarkMutationStarting();
        batch.PublishMutationVersion();
        batch.Dispose();
    }

    private static void PublishBatchVersionOnce(params string?[] roots)
    {
        using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(roots);
        batch.MarkMutationStarting();
        batch.PublishMutationVersion();
        batch.Dispose();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConcurrentPublishAndDispose_PublishExactlyOncePerIteration()
    {
        string root = CreateRoot("publish-race");
        try
        {
            for (int iteration = 0; iteration < 30; iteration++)
            {
                IReadOnlyDictionary<string, long> before = VersionsOf(root);
                using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);
                batch.MarkMutationStarting();

                var start = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                Task publishTask = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        try
                        {
                            batch.PublishMutationVersion();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Disposal won the race and publishes the version instead.
                        }
                    },
                    TestContext.Current.CancellationToken
                );
                Task disposeTask = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        batch.Dispose();
                    },
                    TestContext.Current.CancellationToken
                );
                start.SetResult();

                await Task.WhenAll(
                    publishTask.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    ),
                    disposeTask.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    )
                );

                Assert.True(batch.MutationVersionPublished);
                AssertSingleIncrementPerKey(before, VersionsOf(root));
                Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MarkVersusDispose_RaceKeepsPublishInvariantPerIteration()
    {
        string root = CreateRoot("mark-race");
        try
        {
            for (int iteration = 0; iteration < 50; iteration++)
            {
                IReadOnlyDictionary<string, long> before = VersionsOf(root);
                using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]);

                var start = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                bool markSucceeded = true;
                Task markTask = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        try
                        {
                            batch.MarkMutationStarting();
                        }
                        catch (ObjectDisposedException)
                        {
                            markSucceeded = false;
                        }
                    },
                    TestContext.Current.CancellationToken
                );
                Task disposeTask = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        batch.Dispose();
                    },
                    TestContext.Current.CancellationToken
                );
                start.SetResult();

                await Task.WhenAll(
                    markTask.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    ),
                    disposeTask.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    )
                );

                IReadOnlyDictionary<string, long> after = VersionsOf(root);
                if (markSucceeded)
                {
                    // The mark landed before disposal observed it, so disposal published it.
                    Assert.True(batch.MutationVersionPublished);
                    AssertSingleIncrementPerKey(before, after);
                }
                else
                {
                    // Disposal won the race, so the mark never landed and nothing published.
                    Assert.False(batch.MutationVersionPublished);
                    Assert.Equal(before, after);
                }

                Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void StampValidationAndCoverage_ProbeNoFileSystem()
    {
        string rootA = CreateRoot("probe-a");
        string rootB = CreateRoot("probe-b");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([rootA, rootB]);
            LibraryMutationStamp stamp = LibraryMutationCoordinator.CaptureStamp(rootSet);
            LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([rootA, rootB]);
            try
            {
                AssertProbeCount(() => Assert.True(stamp.IsCurrent), 0);
                AssertProbeCount(() => Assert.True(stamp.Covers(rootSet)), 0);
                AssertProbeCount(() => Assert.True(stamp.Covers(LibraryRootSet.Empty)), 0);
                AssertProbeCount(() => Assert.True(stamp.TryValidate(rootSet, out string? _)), 0);
                AssertProbeCount(() => Assert.Null(stamp.Validate(rootSet)), 0);
                AssertProbeCount(() => Assert.Null(stamp.GetCurrentRefusal(out bool _)), 0);
                AssertProbeCount(
                    () => Assert.True(LibraryMutationCoordinator.CaptureStamp(rootSet).IsCurrent),
                    0
                );
                AssertProbeCount(() => Assert.True(batch.CoversAll([rootA, rootB])), 0);
                AssertProbeCount(
                    () =>
                    {
                        Assert.True(batch.Covers(rootA));
                        Assert.True(batch.Covers(rootB));
                    },
                    0
                );
            }
            finally
            {
                batch.Dispose();
            }
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    private static IReadOnlyDictionary<string, long> VersionsOf(params string?[] roots) =>
        LibraryArchiveMutationGate.GetMutationVersions(roots);

    private static void AssertSingleIncrementPerKey(
        IReadOnlyDictionary<string, long> before,
        IReadOnlyDictionary<string, long> after
    )
    {
        Assert.Equal(before.Count, after.Count);
        foreach (KeyValuePair<string, long> pair in before)
        {
            Assert.True(after.ContainsKey(pair.Key));
            Assert.Equal(pair.Value + 1, after[pair.Key]);
        }
    }

    /// <summary>
    ///     Runs <paramref name="operation" /> inside a scoped gate-key-resolution probe and pins
    ///     the exact number of resolutions it performed. The scope is async-flow-local, so it is
    ///     isolated from concurrently running tests; counting resolutions process-globally would
    ///     force a delta to retry through pollution windows and re-run state-changing operations.
    /// </summary>
    private static void AssertProbeCount(Action operation, long expectedCount)
    {
        using PhysicalPathResolver.GateKeyResolutionProbeScope scope =
            PhysicalPathResolver.BeginGateKeyResolutionProbe();
        operation();
        Assert.Equal(expectedCount, scope.Count);
    }

    private static async Task AssertProbeCountAsync(Func<Task> operation, long expectedCount)
    {
        using PhysicalPathResolver.GateKeyResolutionProbeScope scope =
            PhysicalPathResolver.BeginGateKeyResolutionProbe();
        await operation();
        Assert.Equal(expectedCount, scope.Count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RootSet_ExposedCollections_AreReadOnlyWrappersNotMutableTypes()
    {
        string root = CreateRoot("immutable");
        string otherRoot = CreateRoot("immutable-other");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);
            AssertReadOnlyView(rootSet.Roots);
            AssertReadOnlyView(rootSet.GateKeys);

            Assert.True(rootSet.TryCreateSubset([root], out LibraryRootSet subset));
            AssertReadOnlyView(subset.Roots);
            AssertReadOnlyView(subset.GateKeys);

            LibraryRootSet other = LibraryRootSet.Create([otherRoot]);
            LibraryRootSet union = LibraryRootSet.Union(rootSet, other);
            AssertReadOnlyView(union.Roots);
            AssertReadOnlyView(union.GateKeys);

            Assert.True(
                rootSet.TryGetGateKeysForKnownRoot(root, out IReadOnlyList<string> knownKeys)
            );
            AssertReadOnlyView(knownKeys);

            AssertReadOnlyView(LibraryRootSet.Empty.Roots);
            AssertReadOnlyView(LibraryRootSet.Empty.GateKeys);
        }
        finally
        {
            DeleteRoot(root);
            DeleteRoot(otherRoot);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NonOriginalOnlyBatch_AdvancesGenerationsWithoutAdvancingOriginalPathGenerations()
    {
        string root = CreateRoot("non-original-scope");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);
            LibraryMutationStamp before = LibraryMutationCoordinator.CaptureStamp(rootSet);
            Assert.True(before.IsCurrent);
            Assert.True(before.IsOriginalPathsCurrent);

            using (
                LibraryMutationBatch nonOriginal = LibraryArchiveMutationGate.AcquireBatch([root])
            )
            {
                nonOriginal.MarkNonOriginalMutationStarting();
            }

            Assert.False(before.IsCurrent);
            Assert.True(before.IsOriginalPathsCurrent);
            Assert.Null(before.GetOriginalPathsCurrentRefusal(out _));
            Assert.Equal(
                LibraryMutationStamp.StaleLibraryMutationReason,
                before.GetCurrentRefusal(out bool changed)
            );
            Assert.True(changed);

            LibraryMutationStamp afterNonOriginal = LibraryMutationCoordinator.CaptureStamp(
                rootSet
            );
            AssertSingleIncrementPerKey(before.Generations, afterNonOriginal.Generations);
            Assert.Equal(before.OriginalPathGenerations, afterNonOriginal.OriginalPathGenerations);

            // A mixed batch (NonOriginalOnly + OriginalArchivePaths) must advance both maps.
            using (LibraryMutationBatch mixed = LibraryArchiveMutationGate.AcquireBatch([root]))
            {
                mixed.MarkNonOriginalMutationStarting();
                mixed.MarkMutationStarting();
            }

            Assert.False(afterNonOriginal.IsCurrent);
            Assert.False(afterNonOriginal.IsOriginalPathsCurrent);
            LibraryMutationStamp afterMixed = LibraryMutationCoordinator.CaptureStamp(rootSet);
            AssertSingleIncrementPerKey(afterNonOriginal.Generations, afterMixed.Generations);
            AssertSingleIncrementPerKey(
                afterNonOriginal.OriginalPathGenerations,
                afterMixed.OriginalPathGenerations
            );

            // Default parameterless MarkMutationStarting still advances both maps.
            using (
                LibraryMutationBatch defaultBatch = LibraryArchiveMutationGate.AcquireBatch([root])
            )
            {
                defaultBatch.MarkMutationStarting();
            }

            Assert.False(afterMixed.IsCurrent);
            Assert.False(afterMixed.IsOriginalPathsCurrent);

            // Explicit PublishMutationVersion on an unmarked batch must remain fail-closed and
            // advance both Generations and OriginalPathGenerations.
            LibraryMutationStamp beforeUnmarked = LibraryMutationCoordinator.CaptureStamp(rootSet);
            using (
                LibraryMutationBatch unmarkedBatch = LibraryArchiveMutationGate.AcquireBatch([root])
            )
            {
                unmarkedBatch.PublishMutationVersion();
            }

            Assert.False(beforeUnmarked.IsCurrent);
            Assert.False(beforeUnmarked.IsOriginalPathsCurrent);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryMerge_NonOriginalDivergenceProducesOriginalPathOnlyStamp_OriginalDivergenceFails()
    {
        string root = CreateRoot("merge-scope");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);
            LibraryMutationStamp first = LibraryMutationCoordinator.CaptureStamp(rootSet);

            using (
                LibraryMutationBatch nonOriginal = LibraryArchiveMutationGate.AcquireBatch([root])
            )
            {
                nonOriginal.MarkNonOriginalMutationStarting();
            }

            LibraryMutationStamp second = LibraryMutationCoordinator.CaptureStamp(rootSet);
            Assert.True(
                LibraryMutationStamp.TryMerge(
                    first,
                    second,
                    rootSet,
                    out LibraryMutationStamp? mergedNonOriginal,
                    out string? nonOriginalFailure
                )
            );
            Assert.Null(nonOriginalFailure);
            Assert.NotNull(mergedNonOriginal);
            Assert.True(mergedNonOriginal!.IsVersioned);
            Assert.True(mergedNonOriginal.IsOriginalPathsCurrent);
            Assert.False(mergedNonOriginal.IsCurrent);
            Assert.Equal(
                LibraryMutationStamp.UnversionedSnapshotReason,
                mergedNonOriginal.GetCurrentRefusal(out _)
            );

            using (LibraryMutationBatch original = LibraryArchiveMutationGate.AcquireBatch([root]))
            {
                original.MarkMutationStarting();
            }

            LibraryMutationStamp third = LibraryMutationCoordinator.CaptureStamp(rootSet);
            Assert.False(
                LibraryMutationStamp.TryMerge(
                    second,
                    third,
                    rootSet,
                    out LibraryMutationStamp? mergedOriginal,
                    out string? originalFailure
                )
            );
            Assert.Null(mergedOriginal);
            Assert.Equal(LibraryMutationStamp.ConflictReason, originalFailure);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryMerge_OriginalPathOnlyWithManualTwoArgStamp_MergesOriginalPathGenerationsAndFailsOnConflict()
    {
        string rootA = CreateRoot("merge-mixed-a");
        string rootB = CreateRoot("merge-mixed-b");
        try
        {
            LibraryRootSet rootSetA = LibraryRootSet.Create([rootA]);
            LibraryRootSet rootSetB = LibraryRootSet.Create([rootB]);
            LibraryRootSet combinedRoots = LibraryRootSet.Union(rootSetA, rootSetB);

            // Disjoint roots: original-path-only + manual 2-arg stamp must preserve both keys and
            // remain original-path-only (Generations empty).
            LibraryMutationStamp baseA = LibraryMutationCoordinator.CaptureStamp(rootSetA);
            LibraryMutationStamp origOnlyA = LibraryMutationStamp.CreateOriginalPathOnly(
                rootSetA,
                baseA.OriginalPathGenerations
            );
            var manualBMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in rootSetB.GateKeys)
            {
                manualBMap[key] = 0;
            }

            LibraryMutationStamp manualB = LibraryMutationStamp.Create(rootSetB, manualBMap);
            Assert.True(
                LibraryMutationStamp.TryMerge(
                    origOnlyA,
                    manualB,
                    combinedRoots,
                    out LibraryMutationStamp? mergedDisjoint,
                    out string? disjointFailure
                )
            );
            Assert.Null(disjointFailure);
            Assert.NotNull(mergedDisjoint);
            Assert.True(mergedDisjoint!.IsVersioned);
            Assert.Empty(mergedDisjoint.Generations);
            Assert.True(mergedDisjoint.Covers(combinedRoots));
            Assert.False(mergedDisjoint.IsCurrent);

            // Conflicting shared key between original-path-only and manual 2-arg stamp must fail
            // closed instead of ignoring empty Generations.
            var conflictingAMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, long> pair in baseA.OriginalPathGenerations)
            {
                conflictingAMap[pair.Key] = pair.Value + 99;
            }

            LibraryMutationStamp manualConflictA = LibraryMutationStamp.Create(
                rootSetA,
                conflictingAMap
            );
            Assert.False(
                LibraryMutationStamp.TryMerge(
                    origOnlyA,
                    manualConflictA,
                    rootSetA,
                    out LibraryMutationStamp? mergedConflict,
                    out string? conflictFailure
                )
            );
            Assert.Null(mergedConflict);
            Assert.Equal(LibraryMutationStamp.ConflictReason, conflictFailure);

            // 3-arg Create rejects mismatched non-empty key sets.
            Assert.Throws<ArgumentException>(() =>
                LibraryMutationStamp.Create(combinedRoots, baseA.Generations, manualBMap)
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
    public void Batch_NonOriginalPublishThenEscalateToOriginal_AdvancesOriginalPathGenerationsOnceWithoutDoubleBumpingGenerations()
    {
        string root = CreateRoot("escalate-after-publish");
        try
        {
            LibraryRootSet rootSet = LibraryRootSet.Create([root]);
            LibraryMutationStamp before = LibraryMutationCoordinator.CaptureStamp(rootSet);

            using (LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([root]))
            {
                batch.MarkNonOriginalMutationStarting();
                batch.PublishMutationVersion();

                LibraryMutationStamp mid = LibraryMutationCoordinator.CaptureStamp(rootSet);
                AssertSingleIncrementPerKey(before.Generations, mid.Generations);
                Assert.Equal(before.OriginalPathGenerations, mid.OriginalPathGenerations);

                // Calling PublishMutationVersion again without escalating is an idempotent no-op.
                batch.PublishMutationVersion();
                LibraryMutationStamp midIdempotent = LibraryMutationCoordinator.CaptureStamp(
                    rootSet
                );
                Assert.Equal(mid.Generations, midIdempotent.Generations);
                Assert.Equal(mid.OriginalPathGenerations, midIdempotent.OriginalPathGenerations);

                // Escalate to OriginalArchivePaths after the NonOriginalOnly publish.
                batch.MarkMutationStarting();
            }

            LibraryMutationStamp after = LibraryMutationCoordinator.CaptureStamp(rootSet);
            AssertSingleIncrementPerKey(before.Generations, after.Generations);
            AssertSingleIncrementPerKey(
                before.OriginalPathGenerations,
                after.OriginalPathGenerations
            );
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    /// <summary>
    ///     The exposed collection must refuse a cast to either mutable storage type: a castable
    ///     <see cref="List{T}" /> or array backing would let a caller mutate the root set through
    ///     the read-only interface it was handed.
    /// </summary>
    private static void AssertReadOnlyView(IReadOnlyList<string> values)
    {
        Assert.IsAssignableFrom<IReadOnlyList<string>>(values);
        Assert.False(values is List<string>);
        Assert.False(values is string[]);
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
