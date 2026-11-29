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
