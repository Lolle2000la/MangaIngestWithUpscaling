using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Pins that <see cref="LibraryArchiveMutationGate" /> acquires multiple roots in one global
///     order, releases partial acquisitions on cancellation and drops entries after their last
///     holder releases them.
/// </summary>
public class LibraryArchiveMutationGateTests : IDisposable
{
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("library-mutation-gate-test-")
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
    public async Task AcquireAsync_WithMultipleRootsInOppositeOrders_AcquiresSortedAndDoesNotDeadlock()
    {
        string rootA = CreateRoot("a");
        string rootB = CreateRoot("b");
        try
        {
            // Hold the later sorted key alone. An acquire that starts with the earlier key reaches
            // it and queues on the held key; an acquire that ignored sorted order would queue on the
            // held key before ever touching the free earlier key.
            using LibraryArchiveMutationLease heldB = await LibraryArchiveMutationGate.AcquireAsync(
                [rootB],
                TestContext.Current.CancellationToken
            );
            Task<LibraryArchiveMutationLease> secondTask = LibraryArchiveMutationGate.AcquireAsync(
                [rootB, rootA],
                TestContext.Current.CancellationToken
            );

            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                rootA,
                expected: 1,
                TestContext.Current.CancellationToken
            );
            // The waiter rents the entry too (holders plus waiters), so the held key shows two
            // references while the second caller is queued on it.
            Assert.False(secondTask.IsCompleted);
            Assert.Equal(2, LibraryArchiveMutationGate.ReferencesFor(rootB));

            heldB.Dispose();

            await using LibraryArchiveMutationLease second = await secondTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootA));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootB));
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_WhenCancelledWhileWaiting_ReleasesAlreadyAcquiredRoots()
    {
        string rootA = CreateRoot("a");
        string rootB = CreateRoot("b");
        try
        {
            using LibraryArchiveMutationLease heldB = await LibraryArchiveMutationGate.AcquireAsync(
                [rootB],
                TestContext.Current.CancellationToken
            );
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            Task<LibraryArchiveMutationLease> blocked = LibraryArchiveMutationGate.AcquireAsync(
                [rootA, rootB],
                cancellation.Token
            );

            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                rootA,
                expected: 1,
                TestContext.Current.CancellationToken
            );
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blocked);

            // The key acquired before cancellation was released; the holder's key stays tracked
            // by the remaining holder only.
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(rootA));
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootB));
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lease_DisposeTwice_ReleasesOnceAndDropsEntries()
    {
        string root = CreateRoot("cleanup");
        try
        {
            LibraryArchiveMutationLease lease = await LibraryArchiveMutationGate.AcquireAsync(
                [root, null, "   ", Path.Combine(root, "missing", "..")],
                TestContext.Current.CancellationToken
            );

            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));

            lease.Dispose();
            // A second dispose must not release the semaphore again or corrupt reference counts.
            lease.Dispose();

            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));

            await using LibraryArchiveMutationLease again =
                await LibraryArchiveMutationGate.AcquireAsync(
                    [root],
                    TestContext.Current.CancellationToken
                );
            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_WithNoValidRoots_CompletesWithoutTrackedEntries()
    {
        string root = CreateRoot("global-free");
        string unrelated = Path.Combine(_tempRoot, "unrelated-never-tracked");
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            await using LibraryArchiveMutationLease lease =
                await LibraryArchiveMutationGate.AcquireAsync(
                    [null, "", "   "],
                    cancellation.Token
                );

            // An empty root set is an empty lease, not a failure and not a global lock.
            Assert.False(cancellation.IsCancellationRequested);
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.False(LibraryArchiveMutationGate.IsTracked(unrelated));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(unrelated));

            // While the empty lease is still held, a real root lease must complete promptly and
            // track only that root: the no-op lease never participates in global serialisation.
            using LibraryArchiveMutationLease validLease = await LibraryArchiveMutationGate
                .AcquireAsync([root], cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
            Assert.False(LibraryArchiveMutationGate.IsTracked(unrelated));
            Assert.False(LibraryArchiveMutationGate.IsTracked(""));

            validLease.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.False(LibraryArchiveMutationGate.IsTracked(unrelated));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_WithSymlinkedRootAlias_SharesTheResolvedGate()
    {
        string realRoot = CreateRoot("real");
        string linkRoot = Path.Combine(
            Path.GetDirectoryName(realRoot)!,
            "link-" + Guid.NewGuid().ToString("N")
        );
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

            using LibraryArchiveMutationLease realLease =
                await LibraryArchiveMutationGate.AcquireAsync(
                    [realRoot],
                    TestContext.Current.CancellationToken
                );
            Task<LibraryArchiveMutationLease> aliasTask = LibraryArchiveMutationGate.AcquireAsync(
                [linkRoot],
                TestContext.Current.CancellationToken
            );

            // The alias maps to the same physical gate key as the real root.
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                realRoot,
                expected: 2,
                TestContext.Current.CancellationToken
            );
            Assert.False(aliasTask.IsCompleted);

            realLease.Dispose();
            await using LibraryArchiveMutationLease aliasLease = await aliasTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );
            Assert.True(LibraryArchiveMutationGate.IsTracked(realRoot));
        }
        finally
        {
            DeleteRoot(realRoot);
            if (Directory.Exists(linkRoot))
            {
                Directory.Delete(linkRoot);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Acquire_BlockingWithMultipleRoots_ReleasesOnDispose()
    {
        string rootA = CreateRoot("sync-a");
        string rootB = CreateRoot("sync-b");
        try
        {
            LibraryArchiveMutationLease lease = LibraryArchiveMutationGate.Acquire([rootB, rootA]);
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));

            lease.Dispose();

            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BlockingBoundaryDelete_RefusesImmediatelyWhileLibraryGateHeldAndSucceedsAfterRelease()
    {
        string root = CreateRoot("blocking-boundary");
        try
        {
            string file = Path.Combine(root, "Series", "Ch1.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "bytes");
            OriginalArchiveIndex emptyIndex = OriginalArchiveIndex.FromEntries(
                [],
                libraryRoots: [root]
            );
            CancellationToken ct = TestContext.Current.CancellationToken;
            var logger = new RecordingLogger();
            using LibraryArchiveMutationLease held = await LibraryArchiveMutationGate.AcquireAsync(
                [root],
                ct
            );
            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));

            var started = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            Task<ArchiveDecision> deleteTask = Task.Run(
                () =>
                {
                    started.SetResult();
                    return ArchiveMutationBoundary.DeleteFile(
                        file,
                        root,
                        logger,
                        emptyIndex,
                        ownerChapterId: 0,
                        operationTargetsOwnOriginal: false,
                        cancellationToken: ct
                    );
                },
                ct
            );

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            ArchiveDecision blockedDecision = await deleteTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                ct
            );
            Assert.True(deleteTask.IsCompleted);
            Assert.Equal(ArchiveMutationDecision.Refuse, blockedDecision.Action);
            Assert.Contains(
                "library-wide mutation is in progress",
                blockedDecision.Reason,
                StringComparison.Ordinal
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "library-wide mutation is in progress",
                    StringComparison.Ordinal
                )
            );
            Assert.True(File.Exists(file));
            Assert.Equal("bytes", File.ReadAllText(file));
            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));

            held.Dispose();

            ArchiveDecision afterRelease = ArchiveMutationBoundary.DeleteFile(
                file,
                root,
                logger,
                emptyIndex,
                ownerChapterId: 0,
                operationTargetsOwnOriginal: false,
                cancellationToken: ct
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, afterRelease.Action);
            Assert.False(File.Exists(file));
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LibraryMutationBatch_MarksAndPublishesVersionAtomicallyBeforeReleasingGate()
    {
        string root = CreateRoot("batch-version");
        try
        {
            long before = MutationGateTestSupport.Version([root]);
            var waiterAcquired = new TaskCompletionSource<long>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [root],
                TestContext.Current.CancellationToken
            );

            batch.MarkMutationStarting();
            batch.MarkMutationStarting();
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version([root]));

            Task waiterTask = Task.Run(
                async () =>
                {
                    await using LibraryMutationBatch waiter =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            [root],
                            TestContext.Current.CancellationToken
                        );
                    waiterAcquired.SetResult(MutationGateTestSupport.Version([root]));
                },
                TestContext.Current.CancellationToken
            );
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(
                    root,
                    expected: 2,
                    TestContext.Current.CancellationToken
                )
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            batch.Dispose();
            batch.Dispose();
            long observedAfterRelease = await waiterAcquired.Task.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );
            await waiterTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );

            Assert.True(batch.MutationVersionPublished);
            Assert.True(observedAfterRelease > before);
            Assert.Equal(observedAfterRelease, MutationGateTestSupport.Version([root]));
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LibraryMutationBatch_PartialFailureAfterMarkStillPublishesVersionAndReleasesGate()
    {
        string root = CreateRoot("batch-partial");
        try
        {
            long before = MutationGateTestSupport.Version([root]);
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [root],
                TestContext.Current.CancellationToken
            );
            batch.MarkMutationStarting();
            try
            {
                // Simulate an operation that threw after starting its mutation.
                throw new IOException("injected failure after mutation start");
            }
            catch (IOException)
            {
                // Expected; cleanup must still publish the version below.
            }
            finally
            {
                batch.Dispose();
            }

            Assert.True(batch.MutationVersionPublished);
            Assert.True(MutationGateTestSupport.Version([root]) > before);
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LibraryMutationBatch_CoversOnlyItsRootsAndTryAcquireBatchFailsWhileHeld()
    {
        string rootA = CreateRoot("batch-a");
        string rootB = CreateRoot("batch-b");
        try
        {
            LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([rootA]);
            Assert.True(batch.Covers(rootA));
            Assert.False(batch.Covers(rootB));
            Assert.False(batch.CoversAll([rootA, rootB]));
            Assert.Null(LibraryArchiveMutationGate.TryAcquireBatch([rootA]));
            Assert.Null(LibraryArchiveMutationGate.TryAcquireBatch([rootB, rootA]));
            batch.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquire_WhenFree_AcquiresAndDisposeUntracks()
    {
        string rootA = CreateRoot("try-free-a");
        string rootB = CreateRoot("try-free-b");
        try
        {
            LibraryArchiveMutationLease? lease = LibraryArchiveMutationGate.TryAcquire([
                rootA,
                rootB,
                null,
                "   ",
            ]);

            Assert.NotNull(lease);
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootA));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootB));

            lease!.Dispose();

            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(rootA));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(rootB));

            await using LibraryArchiveMutationLease again =
                await LibraryArchiveMutationGate.AcquireAsync(
                    [rootA],
                    TestContext.Current.CancellationToken
                );
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquire_WhenLaterRootHeld_ReturnsNullAndReleasesEarlierRoot()
    {
        string rootA = CreateRoot("a-earlier");
        string rootB = CreateRoot("b-later");
        try
        {
            using LibraryArchiveMutationLease heldB = await LibraryArchiveMutationGate.AcquireAsync(
                [rootB],
                TestContext.Current.CancellationToken
            );

            LibraryArchiveMutationLease? blocked = LibraryArchiveMutationGate.TryAcquire([
                rootA,
                rootB,
            ]);

            Assert.Null(blocked);
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(rootA));
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootB));

            heldB.Dispose();

            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
            LibraryArchiveMutationLease? afterRelease = LibraryArchiveMutationGate.TryAcquire([
                rootA,
                rootB,
            ]);
            Assert.NotNull(afterRelease);
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootA));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootB));
            afterRelease!.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
        }
        finally
        {
            DeleteRoot(rootA);
            DeleteRoot(rootB);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryAcquire_WithSymlinkAliasOfHeldRoot_ReturnsNullAndReleasesPartialKey()
    {
        string realRoot = Path.Combine(_tempRoot, "zz-real-" + Guid.NewGuid().ToString("N"));
        string linkRoot = Path.Combine(_tempRoot, "aa-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(realRoot);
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

            using LibraryArchiveMutationLease held = await LibraryArchiveMutationGate.AcquireAsync(
                [realRoot],
                TestContext.Current.CancellationToken
            );

            // The alias resolves to the held real root; TryAcquire must release any partially
            // acquired lexical alias key before returning null.
            LibraryArchiveMutationLease? blocked = LibraryArchiveMutationGate.TryAcquire([
                linkRoot,
            ]);

            Assert.Null(blocked);
            Assert.True(LibraryArchiveMutationGate.IsTracked(realRoot));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(realRoot));

            held.Dispose();

            Assert.False(LibraryArchiveMutationGate.IsTracked(realRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(linkRoot));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(realRoot));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(linkRoot));

            LibraryArchiveMutationLease? afterRelease = LibraryArchiveMutationGate.TryAcquire([
                linkRoot,
            ]);
            Assert.NotNull(afterRelease);
            Assert.True(LibraryArchiveMutationGate.IsTracked(realRoot));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(realRoot));
            afterRelease!.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(realRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(linkRoot));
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
    public async Task TryAcquire_WithNoValidRoots_ReturnsLeaseWithoutGlobalSerialisation()
    {
        string root = CreateRoot("try-global-free");
        string unrelated = Path.Combine(_tempRoot, "try-unrelated-not-tracked");
        try
        {
            LibraryArchiveMutationLease? empty = LibraryArchiveMutationGate.TryAcquire([
                null,
                "",
                "   ",
            ]);
            Assert.NotNull(empty);
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.False(LibraryArchiveMutationGate.IsTracked(unrelated));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(unrelated));

            LibraryArchiveMutationLease? valid = LibraryArchiveMutationGate.TryAcquire([root]);
            Assert.NotNull(valid);
            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
            Assert.False(LibraryArchiveMutationGate.IsTracked(unrelated));

            valid!.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.False(LibraryArchiveMutationGate.IsTracked(unrelated));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));

            empty!.Dispose();
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireReadAsync_ConcurrentReadersShareGateAndBlockWriterUntilAllRelease()
    {
        string root = CreateRoot("readers");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            using LibraryArchiveMutationLease reader1 =
                await LibraryArchiveMutationGate.AcquireReadAsync([root], ct);
            using LibraryArchiveMutationLease reader2 =
                await LibraryArchiveMutationGate.AcquireReadAsync([root], ct);
            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(2, LibraryArchiveMutationGate.ReferencesFor(root));

            Task<LibraryArchiveMutationLease> writerTask = LibraryArchiveMutationGate.AcquireAsync(
                [root],
                ct
            );
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(root, expected: 3, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(writerTask.IsCompleted);

            reader1.Dispose();
            Assert.False(writerTask.IsCompleted);
            Assert.Equal(2, LibraryArchiveMutationGate.ReferencesFor(root));

            reader2.Dispose();
            using LibraryArchiveMutationLease writer = await writerTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                ct
            );
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
            writer.Dispose();
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireReadAsync_QueuedWriterPreventsLaterReadersOvertakingAndGrantsThemAsBatchAfterRelease()
    {
        string root = CreateRoot("writer-fair");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            using LibraryArchiveMutationLease firstReader =
                await LibraryArchiveMutationGate.AcquireReadAsync([root], ct);
            Task<LibraryArchiveMutationLease> writerTask = LibraryArchiveMutationGate.AcquireAsync(
                [root],
                ct
            );
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(root, expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Task<LibraryArchiveMutationLease> laterReader1 =
                LibraryArchiveMutationGate.AcquireReadAsync([root], ct);
            Task<LibraryArchiveMutationLease> laterReader2 =
                LibraryArchiveMutationGate.AcquireReadAsync([root], ct);
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(root, expected: 4, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(writerTask.IsCompleted);
            Assert.False(laterReader1.IsCompleted);
            Assert.False(laterReader2.IsCompleted);

            firstReader.Dispose();
            using LibraryArchiveMutationLease writer = await writerTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                ct
            );
            // The later readers arrived after the writer queued, so they wait behind it.
            Assert.False(laterReader1.IsCompleted);
            Assert.False(laterReader2.IsCompleted);

            writer.Dispose();
            using LibraryArchiveMutationLease readerLease1 = await laterReader1.WaitAsync(
                TimeSpan.FromSeconds(5),
                ct
            );
            using LibraryArchiveMutationLease readerLease2 = await laterReader2.WaitAsync(
                TimeSpan.FromSeconds(5),
                ct
            );
            Assert.Equal(2, LibraryArchiveMutationGate.ReferencesFor(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireReadAsync_WhenCancelledWhileQueuedBehindWriter_RemovesWaiterAndReleasesReference()
    {
        string root = CreateRoot("read-cancel");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            using LibraryArchiveMutationLease writer =
                await LibraryArchiveMutationGate.AcquireAsync([root], ct);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<LibraryArchiveMutationLease> readerTask =
                LibraryArchiveMutationGate.AcquireReadAsync([root], cancellation.Token);
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(root, expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(readerTask.IsCompleted);

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readerTask);
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
            Assert.True(LibraryArchiveMutationGate.IsTracked(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireReadAsync_WhenCancelledAfterBeingGranted_ReleasesReaderSlotAndThrows()
    {
        string root = CreateRoot("read-grant-cancel");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            string gateKey = LibraryMutationCoordinator.ResolveRoots([root]).GateKeys.Single();
            LibraryArchiveMutationLease writer = await LibraryArchiveMutationGate.AcquireAsync(
                [root],
                ct
            );
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<LibraryArchiveMutationLease> readerTask =
                LibraryArchiveMutationGate.AcquireReadAsync([root], cancellation.Token);
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(root, expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(readerTask.IsCompleted);

            try
            {
                // The hook fires on the granted waiter's continuation before its cancellation
                // check, so this deterministically exercises the grant-then-cancel state.
                LibraryMutationCoordinator.WaiterGrantedResumedForTests = grantedKey =>
                {
                    if (string.Equals(grantedKey, gateKey, StringComparison.OrdinalIgnoreCase))
                    {
                        cancellation.Cancel();
                    }
                };
                writer.Dispose();

                OperationCanceledException exception =
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        readerTask.WaitAsync(TimeSpan.FromSeconds(5), ct)
                    );
                Assert.Equal(cancellation.Token, exception.CancellationToken);
            }
            finally
            {
                LibraryMutationCoordinator.WaiterGrantedResumedForTests = null;
                writer.Dispose();
            }

            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));

            await using (
                LibraryArchiveMutationLease readerAgain =
                    await LibraryArchiveMutationGate.AcquireReadAsync([root], ct)
            )
            {
                Assert.True(LibraryArchiveMutationGate.IsTracked(root));
                Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            await using (
                LibraryArchiveMutationLease writerAgain =
                    await LibraryArchiveMutationGate.AcquireAsync([root], ct)
            )
            {
                Assert.True(LibraryArchiveMutationGate.IsTracked(root));
                Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        }
        finally
        {
            LibraryMutationCoordinator.WaiterGrantedResumedForTests = null;
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_WhenWriterCancelledAfterBeingGranted_ReleasesWriterSlotAndThrows()
    {
        string root = CreateRoot("write-grant-cancel");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            string gateKey = LibraryMutationCoordinator.ResolveRoots([root]).GateKeys.Single();
            LibraryArchiveMutationLease reader = await LibraryArchiveMutationGate.AcquireReadAsync(
                [root],
                ct
            );
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<LibraryArchiveMutationLease> writerTask = LibraryArchiveMutationGate.AcquireAsync(
                [root],
                cancellation.Token
            );
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(root, expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(writerTask.IsCompleted);

            try
            {
                LibraryMutationCoordinator.WaiterGrantedResumedForTests = grantedKey =>
                {
                    if (string.Equals(grantedKey, gateKey, StringComparison.OrdinalIgnoreCase))
                    {
                        cancellation.Cancel();
                    }
                };
                reader.Dispose();

                OperationCanceledException exception =
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        writerTask.WaitAsync(TimeSpan.FromSeconds(5), ct)
                    );
                Assert.Equal(cancellation.Token, exception.CancellationToken);
            }
            finally
            {
                LibraryMutationCoordinator.WaiterGrantedResumedForTests = null;
                reader.Dispose();
            }

            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));

            await using (
                LibraryArchiveMutationLease freshWriter =
                    await LibraryArchiveMutationGate.AcquireAsync([root], ct)
            )
            {
                Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            }

            await using (
                LibraryArchiveMutationLease freshReader =
                    await LibraryArchiveMutationGate.AcquireReadAsync([root], ct)
            )
            {
                Assert.True(LibraryArchiveMutationGate.IsTracked(root));
            }

            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        }
        finally
        {
            LibraryMutationCoordinator.WaiterGrantedResumedForTests = null;
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireReadAsync_WhenAlreadyCancelled_AcquiresNothing()
    {
        string root = CreateRoot("read-pre-cancelled");
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                LibraryArchiveMutationGate.AcquireReadAsync([root], cancellation.Token)
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireReadAsync_WithMultipleRoots_AcquiresSortedAndReleasesPartialOnCancellation()
    {
        string rootA = CreateRoot("read-multi-a");
        string rootB = CreateRoot("read-multi-b");
        try
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            using LibraryArchiveMutationLease writer =
                await LibraryArchiveMutationGate.AcquireAsync([rootB], ct);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Sorted gate-key order acquires rootA before it queues on the held rootB.
            Task<LibraryArchiveMutationLease> readTask =
                LibraryArchiveMutationGate.AcquireReadAsync([rootB, rootA], cancellation.Token);
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(rootA, expected: 1, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(rootB, expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(readTask.IsCompleted);

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask);
            Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(rootA));
            Assert.True(LibraryArchiveMutationGate.IsTracked(rootB));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(rootB));
        }
        finally
        {
            DeleteRoot(rootB);
            DeleteRoot(rootA);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireReadAsync_WithNoValidRoots_CompletesWithoutTrackedEntries()
    {
        string root = CreateRoot("read-global-free");
        try
        {
            await using LibraryArchiveMutationLease lease =
                await LibraryArchiveMutationGate.AcquireReadAsync(
                    [null, "", "   "],
                    TestContext.Current.CancellationToken
                );
            Assert.False(LibraryArchiveMutationGate.IsTracked(root));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HasMutationVersionChanged_EmptyCapturedMap_IsTreatedAsChanged()
    {
        var empty = new Dictionary<string, long>();

        Assert.True(LibraryArchiveMutationGate.HasMutationVersionChanged(empty));
        Assert.True(!LibraryArchiveMutationGate.MutationVersionsCoverRoots(empty, [_tempRoot]));
        Assert.True(
            LibraryArchiveMutationGate.MutationVersionsCoverRoots(empty, Array.Empty<string?>())
        );
    }

    private string CreateRoot(string name)
    {
        string root = Path.Combine(_tempRoot, $"{name}-{Guid.NewGuid().ToString("N")}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
