using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using Microsoft.Extensions.Logging.Abstractions;
using TestContext = Xunit.TestContext;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity.Helpers;

public class CachedOriginalArchiveIndexTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_NoInvalidation_LoadsOnceAndReturnsSamePublishedIndex()
    {
        var cached = new LibraryIntegrityChecker.CachedOriginalArchiveIndex();
        OriginalArchiveIndex published = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, "/library/Series/Ch1.cbz"),
        ]);
        int loads = 0;

        OriginalArchiveIndex first = await cached.GetAsync(
            _ =>
            {
                Interlocked.Increment(ref loads);
                return Task.FromResult(published);
            },
            TestContext.Current.CancellationToken
        );
        OriginalArchiveIndex second = await cached.GetAsync(
            _ =>
            {
                Interlocked.Increment(ref loads);
                return Task.FromResult(OriginalArchiveIndex.FromEntries([]));
            },
            TestContext.Current.CancellationToken
        );

        Assert.Same(published, first);
        Assert.Same(published, second);
        Assert.Equal(1, loads);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_InvalidateWhileLoadInFlight_DiscardsLoadedIndexAndReloadsFresh()
    {
        var cached = new LibraryIntegrityChecker.CachedOriginalArchiveIndex();
        var loadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirstLoad = new TaskCompletionSource<OriginalArchiveIndex>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        OriginalArchiveIndex staleLoaded = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, "/library/Series/Ch1.cbz"),
        ]);
        OriginalArchiveIndex freshLoaded = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, "/library/Series/Ch1.cbz"),
            new OriginalArchiveEntry(2, "/library/Series/Ch2-moved.cbz"),
        ]);
        int loads = 0;

        Task<OriginalArchiveIndex> pending = cached.GetAsync(
            async _ =>
            {
                int call = Interlocked.Increment(ref loads);
                if (call == 1)
                {
                    loadStarted.SetResult();
                    return await releaseFirstLoad.Task;
                }

                return freshLoaded;
            },
            TestContext.Current.CancellationToken
        );

        await loadStarted.Task;
        cached.Invalidate();
        releaseFirstLoad.SetResult(staleLoaded);

        OriginalArchiveIndex result = await pending;

        Assert.Equal(2, loads);
        Assert.Same(freshLoaded, result);
        Assert.False(result.IsStale);
        Assert.Contains(result.Entries, entry => entry.Path == "/library/Series/Ch2-moved.cbz");
        Assert.True(staleLoaded.IsStale);

        OriginalArchiveIndex subsequent = await cached.GetAsync(
            _ =>
            {
                Interlocked.Increment(ref loads);
                return Task.FromResult(staleLoaded);
            },
            TestContext.Current.CancellationToken
        );
        Assert.Same(freshLoaded, subsequent);
        Assert.Equal(2, loads);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Invalidate_AfterPublish_MarksPublishedIndexStaleAndNextLoadIsFresh()
    {
        var cached = new LibraryIntegrityChecker.CachedOriginalArchiveIndex();
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, "/library/Series/Ch1.cbz"),
        ]);
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, "/library/Series/Ch1.cbz"),
            new OriginalArchiveEntry(2, "/library/Series/Ch2.cbz"),
        ]);

        OriginalArchiveIndex published = await cached.GetAsync(
            _ => Task.FromResult(first),
            TestContext.Current.CancellationToken
        );
        Assert.Same(first, published);
        Assert.False(first.IsStale);

        cached.Invalidate();
        Assert.True(first.IsStale);
        ArchiveDecision staleDecision = first.Evaluate(
            "/library/other.cbz",
            0,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
        Assert.Contains("stale", staleDecision.Reason, StringComparison.OrdinalIgnoreCase);

        OriginalArchiveIndex reloaded = await cached.GetAsync(
            _ => Task.FromResult(second),
            TestContext.Current.CancellationToken
        );
        Assert.Same(second, reloaded);
        Assert.False(reloaded.IsStale);
        Assert.Equal(2, reloaded.Entries.Count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_ContinuousInvalidation_FailsClosedWithStaleIndexAfterBoundedRetries()
    {
        var cached = new LibraryIntegrityChecker.CachedOriginalArchiveIndex();
        int loads = 0;

        OriginalArchiveIndex result = await cached.GetAsync(
            _ =>
            {
                int call = Interlocked.Increment(ref loads);
                OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([
                    new OriginalArchiveEntry(call, $"/library/Series/Ch{call}.cbz"),
                ]);
                // Every load is invalidated before it can be published, simulating constant
                // concurrent mutations.
                cached.Invalidate();
                return Task.FromResult(index);
            },
            TestContext.Current.CancellationToken
        );

        Assert.Equal(3, loads);
        Assert.True(result.IsStale);
        ArchiveDecision decision = result.Evaluate(
            "/library/other.cbz",
            0,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
    }
}
