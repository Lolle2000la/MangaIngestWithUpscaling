using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

/// <summary>
///     Pins that the gate serialises writers of one chapter and does not leak an entry per chapter.
/// </summary>
public class ChapterArchiveWriteGateTests
{
    private static readonly string ChapterPath = Path.Combine(
        Path.GetTempPath(),
        "gate_test",
        "Chapter 1.cbz"
    );

    [Fact]
    public async Task AcquireAsync_WhileTheGateIsHeld_KeepsASecondWriterWaiting()
    {
        bool released = false;
        bool secondEnteredBeforeRelease = false;

        IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            ChapterPath,
            TestContext.Current.CancellationToken
        );
        Task second = Task.Run(
            async () =>
            {
                using IDisposable inner = await ChapterArchiveWriteGate.AcquireAsync(
                    ChapterPath,
                    TestContext.Current.CancellationToken
                );
                secondEnteredBeforeRelease = !Volatile.Read(ref released);
            },
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        // Nothing may enter while the first holder is inside the rewrite.
        Assert.False(second.IsCompleted);

        Volatile.Write(ref released, true);
        held.Dispose();
        await second;

        // It entered only after the release: had the gate done nothing, the second writer would have
        // been inside the rewrite at the same time as the first.
        Assert.False(secondEnteredBeforeRelease);
    }

    [Fact]
    public async Task AcquireAsync_WithADifferentChapter_DoesNotWait()
    {
        string otherPath = Path.Combine(Path.GetTempPath(), "gate_test", "Chapter 2.cbz");

        using IDisposable first = await ChapterArchiveWriteGate.AcquireAsync(
            ChapterPath,
            TestContext.Current.CancellationToken
        );
        // Rewrites of different chapters are independent; a global lock would queue the whole
        // library's metadata corrections behind one chapter.
        using IDisposable second = await ChapterArchiveWriteGate
            .AcquireAsync(otherPath, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AcquireAsync_AfterRelease_DropsTheGateEntry()
    {
        string[] paths = Enumerable
            .Range(0, 100)
            .Select(i => Path.Combine(Path.GetTempPath(), "gate_test", $"Chapter {i}.cbz"))
            .ToArray();

        foreach (string path in paths)
        {
            using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                path,
                TestContext.Current.CancellationToken
            );
        }

        // One semaphore per chapter ever rewritten would grow the process for the lifetime of the
        // app; the entry has to disappear when its last holder releases it.
        Assert.All(paths, path => Assert.False(ChapterArchiveWriteGate.IsTracked(path)));
    }

    [Fact]
    public async Task Scope_WhenDisposedTwice_ReleasesTheGateOnlyOnce()
    {
        IDisposable scope = await ChapterArchiveWriteGate.AcquireAsync(
            ChapterPath,
            TestContext.Current.CancellationToken
        );

        scope.Dispose();
        // A double dispose must not release the semaphore twice or corrupt the reference count.
        scope.Dispose();

        Assert.False(ChapterArchiveWriteGate.IsTracked(ChapterPath));
        using IDisposable again = await ChapterArchiveWriteGate
            .AcquireAsync(ChapterPath, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AcquireAsync_WhileAWaiterIsPending_KeepsTheEntryUntilTheLastRelease()
    {
        IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            ChapterPath,
            TestContext.Current.CancellationToken
        );
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWaiter = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task waiter = Task.Run(
            async () =>
            {
                using IDisposable inner = await ChapterArchiveWriteGate.AcquireAsync(
                    ChapterPath,
                    TestContext.Current.CancellationToken
                );
                entered.SetResult();
                await releaseWaiter.Task;
            },
            TestContext.Current.CancellationToken
        );

        // Release only once the second writer is actually queued, so this cannot be explained by
        // "nobody else was waiting".
        await WaitForReferencesAsync(ChapterPath, expected: 2);

        held.Dispose();

        // The waiter is the holder now; dropping the entry here would hand a third writer a fresh
        // semaphore that overlaps the waiter's rewrite.
        Assert.True(ChapterArchiveWriteGate.IsTracked(ChapterPath));
        await entered.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );
        Assert.True(ChapterArchiveWriteGate.IsTracked(ChapterPath));

        releaseWaiter.SetResult();
        await waiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(ChapterArchiveWriteGate.IsTracked(ChapterPath));
    }

    [Fact]
    public async Task AcquireAsync_WithASymlinkedDirectoryAlias_SerialisesOnTheSharedPhysicalGate()
    {
        string root = CreateTempRoot();
        try
        {
            string realDir = Path.Combine(root, "real");
            Directory.CreateDirectory(realDir);
            string realPath = Path.Combine(realDir, "Chapter 1.cbz");
            await File.WriteAllTextAsync(
                realPath,
                "chapter",
                TestContext.Current.CancellationToken
            );
            string linkDir = Path.Combine(root, "link");
            Directory.CreateSymbolicLink(linkDir, realDir);
            string aliasPath = Path.Combine(linkDir, "Chapter 1.cbz");

            string realResolved = PhysicalPathResolver.ResolvePhysicalPath(realPath);
            Assert.Equal(realResolved, PhysicalPathResolver.ResolvePhysicalPath(aliasPath));
            Assert.NotEqual(Path.GetFullPath(realPath), Path.GetFullPath(aliasPath));
            // Both spellings resolve to one shared physical key; without that, acquiring the alias
            // would race the real chapter.
            Assert.Contains(realResolved, PhysicalPathResolver.GetGateKeys(aliasPath));

            bool released = false;
            bool secondEnteredBeforeRelease = false;
            IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
                realPath,
                TestContext.Current.CancellationToken
            );
            Task second = Task.Run(
                async () =>
                {
                    using IDisposable inner = await ChapterArchiveWriteGate.AcquireAsync(
                        aliasPath,
                        TestContext.Current.CancellationToken
                    );
                    secondEnteredBeforeRelease = !Volatile.Read(ref released);
                },
                TestContext.Current.CancellationToken
            );

            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
            Assert.False(second.IsCompleted);

            Volatile.Write(ref released, true);
            held.Dispose();
            await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(secondEnteredBeforeRelease);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_MultiPathInOppositeOrders_DoesNotDeadlock()
    {
        string root = CreateTempRoot();
        try
        {
            string a = Path.Combine(root, "a.cbz");
            string b = Path.Combine(root, "b.cbz");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            for (int iteration = 0; iteration < 20; iteration++)
            {
                var start = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                Task first = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                            [a, b],
                            cts.Token
                        );
                        await Task.Delay(TimeSpan.FromMilliseconds(5), cts.Token);
                    },
                    cts.Token
                );
                Task second = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                            [b, a],
                            cts.Token
                        );
                        await Task.Delay(TimeSpan.FromMilliseconds(5), cts.Token);
                    },
                    cts.Token
                );

                start.SetResult();
                await Task.WhenAll(first, second)
                    .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }

            Assert.False(ChapterArchiveWriteGate.IsTracked(a));
            Assert.False(ChapterArchiveWriteGate.IsTracked(b));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_CancelledMidAcquire_ReleasesPreviouslyAcquiredKeys()
    {
        string root = CreateTempRoot();
        try
        {
            // Sorted ordinal acquisition visits the earlier key first, then blocks on the held key.
            string earlierKey = Path.Combine(root, "a_first.cbz");
            string laterKey = Path.Combine(root, "z_second.cbz");
            using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
                laterKey,
                TestContext.Current.CancellationToken
            );
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            Task<IDisposable> pending = Task.Run(
                () => ChapterArchiveWriteGate.AcquireAsync([earlierKey, laterKey], cts.Token),
                TestContext.Current.CancellationToken
            );

            await WaitForReferencesAsync(laterKey, expected: 2);
            Assert.Equal(1, ChapterArchiveWriteGate.ReferencesFor(earlierKey));
            Assert.True(ChapterArchiveWriteGate.IsTracked(earlierKey));

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

            Assert.False(ChapterArchiveWriteGate.IsTracked(earlierKey));
            Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(earlierKey));
            using IDisposable reacquired = await ChapterArchiveWriteGate
                .AcquireAsync(earlierKey, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_UnderPermitCoveringThePath_ReturnsWithoutBlockingWhileExternalWaits()
    {
        string root = CreateTempRoot();
        try
        {
            string chapter = Path.Combine(root, "permit_chapter.cbz");
            using IDisposable exclusive = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [chapter],
                TestContext.Current.CancellationToken
            );
            bool externalEntered = false;
            Task external = Task.Run(
                async () =>
                {
                    using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                        chapter,
                        TestContext.Current.CancellationToken
                    );
                    Volatile.Write(ref externalEntered, true);
                },
                TestContext.Current.CancellationToken
            );
            await WaitForReferencesAsync(chapter, expected: 2);

            using (ArchiveMutationPermit.CreateScope([chapter]))
            {
                using IDisposable nested = await ChapterArchiveWriteGate
                    .AcquireAsync(chapter, TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                // The covered acquire is a no-op: it must not rent or wait on another entry.
                Assert.Equal(2, ChapterArchiveWriteGate.ReferencesFor(chapter));
                Assert.False(external.IsCompleted);
                nested.Dispose();
            }

            Assert.False(Volatile.Read(ref externalEntered));
            exclusive.Dispose();
            await external.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );
            Assert.True(Volatile.Read(ref externalEntered));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task Permit_AfterDispose_DoesNotBypassTheGate()
    {
        string root = CreateTempRoot();
        try
        {
            string chapter = Path.Combine(root, "disposed_permit_chapter.cbz");
            using IDisposable exclusive = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [chapter],
                TestContext.Current.CancellationToken
            );
            IDisposable permitScope = ArchiveMutationPermit.CreateScope([chapter]);
            ArchiveMutationPermit permit = ArchiveMutationPermit.Current!;
            Assert.True(permit.Active);
            Assert.True(permit.Covers(chapter));
            permitScope.Dispose();
            permitScope.Dispose();

            Assert.False(permit.Active);
            Assert.False(permit.Covers(chapter));

            Task nested = Task.Run(
                async () =>
                {
                    using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                        chapter,
                        TestContext.Current.CancellationToken
                    );
                },
                TestContext.Current.CancellationToken
            );
            await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
            Assert.False(nested.IsCompleted);

            exclusive.Dispose();
            await nested.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_MultiPathAliasRelease_DropsEveryGateEntry()
    {
        string root = CreateTempRoot();
        try
        {
            string realDir = Path.Combine(root, "real");
            Directory.CreateDirectory(realDir);
            string realPath = Path.Combine(realDir, "chapter.cbz");
            await File.WriteAllTextAsync(
                realPath,
                "chapter",
                TestContext.Current.CancellationToken
            );
            string linkDir = Path.Combine(root, "link");
            Directory.CreateSymbolicLink(linkDir, realDir);
            string aliasPath = Path.Combine(linkDir, "chapter.cbz");
            string physicalPath = PhysicalPathResolver.ResolvePhysicalPath(aliasPath);

            IDisposable scope = await ChapterArchiveWriteGate.AcquireAsync(
                [realPath, aliasPath],
                TestContext.Current.CancellationToken
            );
            Assert.True(ChapterArchiveWriteGate.IsTracked(realPath));
            Assert.True(ChapterArchiveWriteGate.IsTracked(aliasPath));
            Assert.True(ChapterArchiveWriteGate.IsTracked(physicalPath));
            Assert.Equal(1, ChapterArchiveWriteGate.ReferencesFor(realPath));

            scope.Dispose();

            Assert.False(ChapterArchiveWriteGate.IsTracked(realPath));
            Assert.False(ChapterArchiveWriteGate.IsTracked(aliasPath));
            Assert.False(ChapterArchiveWriteGate.IsTracked(physicalPath));
            Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(realPath));
            Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(aliasPath));
            scope.Dispose();
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_WithCaseVariantSpelling_SharesOneGateAndReleasesIt()
    {
        string root = CreateTempRoot();
        try
        {
            string lower = Path.Combine(root, "chapter.cbz");
            string upper = Path.Combine(root, "CHAPTER.CBZ");

            bool released = false;
            bool secondEnteredBeforeRelease = false;
            IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
                lower,
                TestContext.Current.CancellationToken
            );
            // The case-variant spelling must observe the same entry: on Windows/macOS it names the
            // same file, and the gate conservatively serialises it on every filesystem.
            Assert.True(ChapterArchiveWriteGate.IsTracked(upper));
            Assert.Equal(1, ChapterArchiveWriteGate.ReferencesFor(upper));

            Task second = Task.Run(
                async () =>
                {
                    using IDisposable inner = await ChapterArchiveWriteGate.AcquireAsync(
                        upper,
                        TestContext.Current.CancellationToken
                    );
                    secondEnteredBeforeRelease = !Volatile.Read(ref released);
                },
                TestContext.Current.CancellationToken
            );

            await WaitForReferencesAsync(upper, expected: 2);
            await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
            Assert.False(second.IsCompleted);

            Volatile.Write(ref released, true);
            held.Dispose();
            await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(secondEnteredBeforeRelease);
            Assert.False(ChapterArchiveWriteGate.IsTracked(lower));
            Assert.False(ChapterArchiveWriteGate.IsTracked(upper));
            Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(upper));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_UnderPermitCoveringCaseVariantSpelling_IsCovered()
    {
        string root = CreateTempRoot();
        try
        {
            string chapter = Path.Combine(root, "permit_chapter.cbz");
            string variant = Path.Combine(root, "PERMIT_CHAPTER.CBZ");
            using IDisposable exclusive = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [chapter],
                TestContext.Current.CancellationToken
            );
            Assert.True(ChapterArchiveWriteGate.IsTracked(variant));

            using (ArchiveMutationPermit.CreateScope([chapter]))
            {
                ArchiveMutationPermit permit = ArchiveMutationPermit.Current!;
                Assert.True(permit.Covers(variant));

                // The held gate is the same gate, so an uncovered variant would block until the
                // timeout cancels it; the permit must make this a no-op that rents nothing.
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                    TestContext.Current.CancellationToken
                );
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                using IDisposable nested = await ChapterArchiveWriteGate.AcquireAsync(
                    variant,
                    cts.Token
                );
                Assert.Equal(1, ChapterArchiveWriteGate.ReferencesFor(chapter));
                Assert.Equal(1, ChapterArchiveWriteGate.ReferencesFor(variant));
            }

            // A permit established from the variant spelling covers the original spelling too.
            using (ArchiveMutationPermit.CreateScope([variant]))
            {
                Assert.True(ArchiveMutationPermit.Current!.Covers(chapter));
            }

            exclusive.Dispose();
            Assert.False(ChapterArchiveWriteGate.IsTracked(chapter));
            Assert.False(ChapterArchiveWriteGate.IsTracked(variant));
            Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(chapter));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_MultiPathWithCaseVariantSpellingsOfOnePath_RentsOneGate()
    {
        string root = CreateTempRoot();
        try
        {
            string lower = Path.Combine(root, "same.cbz");
            string upper = Path.Combine(root, "SAME.CBZ");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            // Without case-insensitive dedupe these two keys would rent the same entry's semaphore
            // twice in one acquire and wait on themselves until the timeout.
            IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                [lower, upper],
                cts.Token
            );
            try
            {
                Assert.True(ChapterArchiveWriteGate.IsTracked(lower));
                Assert.True(ChapterArchiveWriteGate.IsTracked(upper));
                Assert.Equal(1, ChapterArchiveWriteGate.ReferencesFor(lower));
                Assert.Equal(1, ChapterArchiveWriteGate.ReferencesFor(upper));
            }
            finally
            {
                gate.Dispose();
            }

            Assert.False(ChapterArchiveWriteGate.IsTracked(lower));
            Assert.False(ChapterArchiveWriteGate.IsTracked(upper));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task AcquireAsync_MultiPathOppositeOrdersWithMixedCaseVariants_DoesNotDeadlock()
    {
        string root = CreateTempRoot();
        try
        {
            // Mixed casing makes an ordinal sort order the two keys differently for each pair of
            // spellings ("B" < "a" ordinally but "a" < "B" case-insensitively), so only a
            // case-insensitive comparator gives both callers one acquisition order.
            string lowerA = Path.Combine(root, "a.cbz");
            string upperA = Path.Combine(root, "A.CBZ");
            string upperB = Path.Combine(root, "B.CBZ");
            string lowerB = Path.Combine(root, "b.cbz");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                TestContext.Current.CancellationToken
            );
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            for (int iteration = 0; iteration < 20; iteration++)
            {
                var start = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                Task first = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                            [lowerA, upperB],
                            cts.Token
                        );
                        await Task.Delay(TimeSpan.FromMilliseconds(5), cts.Token);
                    },
                    cts.Token
                );
                Task second = Task.Run(
                    async () =>
                    {
                        await start.Task;
                        using IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                            [lowerB, upperA],
                            cts.Token
                        );
                        await Task.Delay(TimeSpan.FromMilliseconds(5), cts.Token);
                    },
                    cts.Token
                );

                start.SetResult();
                await Task.WhenAll(first, second)
                    .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }

            Assert.False(ChapterArchiveWriteGate.IsTracked(lowerA));
            Assert.False(ChapterArchiveWriteGate.IsTracked(upperA));
            Assert.False(ChapterArchiveWriteGate.IsTracked(upperB));
            Assert.False(ChapterArchiveWriteGate.IsTracked(lowerB));
            Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(lowerA));
            Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(upperB));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static string CreateTempRoot()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "gate_alias_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(root);
        return root;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // A leftover temp directory is not worth failing a test over.
        }
    }

    private static async Task WaitForReferencesAsync(string path, int expected)
    {
        for (int attempt = 0; attempt < 500; attempt++)
        {
            if (ChapterArchiveWriteGate.ReferencesFor(path) == expected)
            {
                return;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(expected, ChapterArchiveWriteGate.ReferencesFor(path));
    }
}
