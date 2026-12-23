using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.Analysis;

public class SplitProcessingStateManagerTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;
    private readonly SplitProcessingStateManager _stateManager;

    public SplitProcessingStateManagerTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;
        _stateManager = new SplitProcessingStateManager(
            _testDb.CreateFactory(),
            Substitute.For<ILogger<SplitProcessingStateManager>>()
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
    }

    private static int _nextIsolatedChapterId;

    /// <summary>
    /// The state gates are process-wide and keyed by chapter id, while every test database starts
    /// its chapter ids at 1. A negative id unique to one test keeps its gate-cleanup assertion from
    /// observing a gate another test class is legitimately holding in parallel.
    /// </summary>
    private static int NextIsolatedChapterId() => Interlocked.Decrement(ref _nextIsolatedChapterId);

    /// <summary>
    /// The state row has a foreign key to <see cref="Chapter"/>, so every test needs a real one.
    /// </summary>
    private async Task<int> CreateChapterAsync(int? id = null)
    {
        var library = new Library { Name = "Test Library", NotUpscaledLibraryPath = "/test/path" };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter { FileName = "chapter1.cbz", Manga = manga };
        if (id is not null)
        {
            chapter.Id = id.Value;
        }

        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        return chapter.Id;
    }

    [Fact]
    public async Task SetFailedAsync_WhenCalledTwice_OverwritesVersionAndReason()
    {
        var chapterId = await CreateChapterAsync();

        // The marker is what lets ShouldProcessAsync treat a failure as final, so it has to record the
        // version that actually failed. Without it the row stays at version 0 and the sweep re-arms a
        // new detection task for the same undecodable chapter forever.
        await _stateManager.SetFailedAsync(
            chapterId,
            2,
            "001.jpg: Input buffer is smaller than requested bytes",
            new ChapterFileSignature(120, 638_000_000_000_000_000),
            null,
            TestContext.Current.CancellationToken
        );

        var firstState = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapterId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(SplitProcessingStatus.Failed, firstState.Status);
        Assert.Equal(2, firstState.FailedDetectorVersion);
        Assert.Equal(
            "001.jpg: Input buffer is smaller than requested bytes",
            firstState.FailureMessage
        );
        Assert.Equal(120L, firstState.FailedFileLength);
        Assert.Equal(638_000_000_000_000_000L, firstState.FailedFileLastWriteUtcTicks);

        // A second failure supersedes the first entirely, file signature included: the marker describes one
        // verdict on one file, and a stale signature would compare against the wrong bytes.
        await _stateManager.SetFailedAsync(
            chapterId,
            3,
            "001.jpg: unsupported image format",
            new ChapterFileSignature(240, 638_000_000_000_000_001),
            null,
            TestContext.Current.CancellationToken
        );

        var secondState = await _dbContext
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstAsync(s => s.ChapterId == chapterId, TestContext.Current.CancellationToken);
        Assert.Equal(SplitProcessingStatus.Failed, secondState.Status);
        Assert.Equal(3, secondState.FailedDetectorVersion);
        Assert.Equal("001.jpg: unsupported image format", secondState.FailureMessage);
        Assert.Equal(240L, secondState.FailedFileLength);
        Assert.Equal(638_000_000_000_000_001L, secondState.FailedFileLastWriteUtcTicks);
    }

    [Fact]
    public async Task SetFailedAsync_WhenReasonExceedsTheColumnLimit_TruncatesTheStoredMessage()
    {
        var chapterId = await CreateChapterAsync();

        // Detection reports one error per page, so the joined reason can be arbitrarily long; the column
        // is capped and the write must respect that rather than depending on provider truncation.
        var reason = new string('x', ChapterSplitProcessingState.MaxFailureMessageLength + 250);

        await _stateManager.SetFailedAsync(
            chapterId,
            2,
            reason,
            null,
            null,
            TestContext.Current.CancellationToken
        );

        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapterId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(
            ChapterSplitProcessingState.MaxFailureMessageLength,
            state.FailureMessage!.Length
        );
        Assert.Equal(
            reason[..ChapterSplitProcessingState.MaxFailureMessageLength],
            state.FailureMessage
        );
    }

    [Fact]
    public async Task SetFailedAsync_WhenReasonIsBlank_StoresNoMessageButStillRecordsTheVersion()
    {
        var chapterId = await CreateChapterAsync();

        await _stateManager.SetFailedAsync(
            chapterId,
            2,
            "   ",
            null,
            null,
            TestContext.Current.CancellationToken
        );

        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapterId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, state.FailedDetectorVersion);
        Assert.Null(state.FailureMessage);
    }

    [Fact]
    public async Task SetDetectedAsync_AfterAFailure_ClearsTheFailureMarker()
    {
        var chapterId = await CreateChapterAsync();

        // A manual retry that finally detects something supersedes the recorded failure; leaving the
        // marker behind would let it suppress work that is no longer failing.
        await _stateManager.SetFailedAsync(
            chapterId,
            2,
            "001.jpg: no usable pages",
            new ChapterFileSignature(120, 638_000_000_000_000_000),
            null,
            TestContext.Current.CancellationToken
        );

        await _stateManager.SetDetectedAsync(
            chapterId,
            2,
            null,
            TestContext.Current.CancellationToken
        );

        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapterId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(SplitProcessingStatus.Detected, state.Status);
        Assert.Null(state.FailedDetectorVersion);
        Assert.Null(state.FailureMessage);
        Assert.Null(state.FailedFileLength);
        Assert.Null(state.FailedFileLastWriteUtcTicks);
        Assert.Null(state.FailedFileSignature);
    }

    [Fact]
    public async Task SetAppliedAsync_AfterAFailure_ClearsTheFailureMarker()
    {
        var chapterId = await CreateChapterAsync();

        await _stateManager.SetFailedAsync(
            chapterId,
            2,
            "applying the detected splits failed",
            null,
            null,
            TestContext.Current.CancellationToken
        );

        await _stateManager.SetAppliedAsync(
            chapterId,
            2,
            null,
            TestContext.Current.CancellationToken
        );

        var state = await _dbContext.ChapterSplitProcessingStates.FirstAsync(
            s => s.ChapterId == chapterId,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(SplitProcessingStatus.Applied, state.Status);
        Assert.Equal(2, state.LastAppliedDetectorVersion);
        Assert.Null(state.FailedDetectorVersion);
        Assert.Null(state.FailureMessage);
        Assert.Null(state.FailedFileSignature);
    }

    [Fact]
    public async Task GetOrCreateStateAsync_ConcurrentCallsOnSameChapter_CreateExactlyOneRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chapterId = await CreateChapterAsync(NextIsolatedChapterId());
        var factory = _testDb.CreateFactory();
        var manager = new SplitProcessingStateManager(
            factory,
            Substitute.For<ILogger<SplitProcessingStateManager>>()
        );

        ChapterSplitProcessingState[] states = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(_ => manager.GetOrCreateStateAsync(chapterId, cancellationToken: ct))
        );

        Assert.All(states, state => Assert.Equal(chapterId, state.ChapterId));
        Assert.True(factory.CreatedCount >= 8);
        await using ApplicationDbContext verify = _testDb.CreateContext();
        Assert.Equal(
            1,
            await verify.ChapterSplitProcessingStates.CountAsync(s => s.ChapterId == chapterId, ct)
        );
        Assert.False(SplitProcessingStateManager.IsStateGateTracked(chapterId));
    }

    [Fact]
    public async Task ConcurrentTransitions_OnSameChapter_AreSerializedWithoutLostLatestOutcome()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chapterId = await CreateChapterAsync(NextIsolatedChapterId());
        var manager = new SplitProcessingStateManager(
            _testDb.CreateFactory(),
            Substitute.For<ILogger<SplitProcessingStateManager>>()
        );

        await Task.WhenAll(
            manager.SetDetectedAsync(chapterId, 1, cancellationToken: ct),
            manager.SetNoSplitsFoundAsync(chapterId, 2, cancellationToken: ct)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        ChapterSplitProcessingState state = await verify.ChapterSplitProcessingStates.SingleAsync(
            s => s.ChapterId == chapterId,
            ct
        );
        // Without the per-chapter gate both fresh contexts could read the same row/version and the
        // later writer's outcome would be paired with the earlier writer's version.
        Assert.True(
            (
                state.Status == SplitProcessingStatus.Detected
                && state.LastProcessedDetectorVersion == 1
            )
                || (
                    state.Status == SplitProcessingStatus.NoSplitsFound
                    && state.LastProcessedDetectorVersion == 2
                ),
            $"Unexpected state {state.Status} at version {state.LastProcessedDetectorVersion}."
        );
        Assert.False(SplitProcessingStateManager.IsStateGateTracked(chapterId));
    }

    [Fact]
    public async Task StateManager_UsesFreshFactoryContextOnlyWhenNoContextIsSupplied()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var chapterId = await CreateChapterAsync(NextIsolatedChapterId());
        var factory = _testDb.CreateFactory();
        var manager = new SplitProcessingStateManager(
            factory,
            Substitute.For<ILogger<SplitProcessingStateManager>>()
        );
        await using ApplicationDbContext supplied = _testDb.CreateContext();
        await using ApplicationDbContext observer = _testDb.CreateContext();

        await manager.SetDetectedAsync(chapterId, 4, null, ct);
        int afterFresh = factory.CreatedCount;
        Assert.True(afterFresh >= 1);
        Assert.Empty(observer.ChangeTracker.Entries());

        await manager.SetProcessingAsync(chapterId, 5, supplied, ct);
        Assert.Equal(afterFresh, factory.CreatedCount);
        Assert.False(SplitProcessingStateManager.IsStateGateTracked(chapterId));
    }
}
