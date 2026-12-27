using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Direct coverage for the cancellation surface extracted into
///     <see cref="BackgroundTaskProcessorBase" />. The task-processing paths remain covered through
///     the concrete processors' existing tests.
/// </summary>
public class BackgroundTaskProcessorBaseTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void CancelCurrent_CancelsOnlyWhenTheIdMatchesTheCurrentTask()
    {
        var processor = CreateProcessor();
        var current = new PersistedTask { Id = 1 };
        var other = new PersistedTask { Id = 2 };

        var currentToken = processor.BeginCurrentTaskForTest(current, CancellationToken.None);

        processor.CancelCurrent(other);
        Assert.False(currentToken.IsCancellationRequested);

        processor.CancelCurrent(current);
        Assert.True(currentToken.IsCancellationRequested);

        processor.DisposeCurrentTokenForTest(currentToken);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DisposeCurrentStoppingToken_IgnoresATokenThatIsNotCurrent()
    {
        var processor = CreateProcessor();
        var current = new PersistedTask { Id = 1 };

        var currentToken = processor.BeginCurrentTaskForTest(current, CancellationToken.None);
        using var unrelatedToken = new CancellationTokenSource();

        // Disposing a token that is not the current one must leave the real current task in place.
        processor.DisposeCurrentTokenForTest(unrelatedToken);
        processor.CancelCurrent(current);
        Assert.True(currentToken.IsCancellationRequested);

        processor.DisposeCurrentTokenForTest(currentToken);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CancelCurrent_TaskTypeRefusesRunningCancellation_RefusesWithoutCancellingToken()
    {
        var processor = CreateProcessor();
        // DeleteMangaTask sets CanCancelRunning = false: a cancel request must change nothing.
        var current = new PersistedTask { Id = 1, Data = new DeleteMangaTask(1, true, true) };

        var currentToken = processor.BeginCurrentTaskForTest(current, CancellationToken.None);

        Assert.False(processor.CancelCurrent(current));
        Assert.False(currentToken.IsCancellationRequested);

        processor.DisposeCurrentTokenForTest(currentToken);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CancelCurrent_FinalizingTask_RefusesWithoutCancellingToken()
    {
        var processor = CreateProcessor();
        var current = new PersistedTask
        {
            Id = 1,
            Data = new UpscaleTask { ChapterId = 1 },
        };
        Assert.True(current.Data.Progress.TryEnterNonCancellablePhase());

        var currentToken = processor.BeginCurrentTaskForTest(current, CancellationToken.None);

        Assert.False(processor.CancelCurrent(current));
        Assert.False(currentToken.IsCancellationRequested);
        Assert.True(current.Data.Progress.IsFinalizing);

        processor.DisposeCurrentTokenForTest(currentToken);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CancelCurrent_CancellableTask_CancelsTokenAndRepeatRequestStaysAccepted()
    {
        var processor = CreateProcessor();
        var current = new PersistedTask
        {
            Id = 1,
            Data = new UpscaleTask { ChapterId = 1 },
        };

        var currentToken = processor.BeginCurrentTaskForTest(current, CancellationToken.None);

        Assert.True(processor.CancelCurrent(current));
        Assert.True(currentToken.IsCancellationRequested);
        Assert.True(current.Data.Progress.CancellationRequested);

        // A second request while one is already pending is idempotent, not a refusal.
        Assert.True(processor.CancelCurrent(current));

        processor.DisposeCurrentTokenForTest(currentToken);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProgressInfo_CancelWins_TryEnterNonCancellablePhaseRefuses()
    {
        var progress = new ProgressInfo();

        Assert.True(progress.TryRequestCancellation());
        Assert.False(progress.TryEnterNonCancellablePhase());

        Assert.True(progress.CancellationRequested);
        Assert.False(progress.IsFinalizing);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProgressInfo_FinalizeWins_CancellationIsRefused()
    {
        var progress = new ProgressInfo();

        Assert.True(progress.TryEnterNonCancellablePhase());
        Assert.False(progress.TryRequestCancellation());

        Assert.False(progress.CancellationRequested);
        Assert.True(progress.IsFinalizing);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProgressInfo_RepeatedCancellationRequests_AreIdempotentWithSingleEvent()
    {
        var progress = new ProgressInfo();
        int events = 0;
        progress.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ProgressInfo.CancellationRequested))
            {
                Interlocked.Increment(ref events);
            }
        };

        Assert.True(progress.TryRequestCancellation());
        Assert.True(progress.TryRequestCancellation());

        Assert.Equal(1, Volatile.Read(ref events));
        Assert.True(progress.CancellationRequested);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProgressInfo_ResetRuntimeState_ReopensGateAfterFinalizing()
    {
        var progress = new ProgressInfo();
        progress.TryEnterNonCancellablePhase();
        progress.TryRequestCancellation();

        progress.ResetRuntimeState(canCancelRunning: true);

        Assert.True(progress.IsCancellable);
        Assert.False(progress.IsFinalizing);
        Assert.False(progress.CancellationRequested);
        Assert.True(progress.TryRequestCancellation());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessTaskAsync_UnresolvablePayload_FailsOnceWithoutFaultingTheLoop()
    {
        ExposedBaseProcessor processor = CreateProcessor();
        processor.AcquireResult = true;
        // The guarded terminal write must affect a row for the status mirror to be observable:
        // NSubstitute's default 0 would take the "already terminal" early return instead.
        _persistence.FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(1);

        // A row whose payload could not be resolved (unknown discriminator, missing payload) has
        // no gate: the dereference inside the guarded try must surface as a normal task failure
        // instead of faulting the processor loop.
        PersistedTask task = new()
        {
            Id = 1,
            Data = null!,
            Order = 1,
        };
        List<PersistedTaskStatus> statuses = [];
        processor.StatusChanged += t =>
        {
            statuses.Add(t.Status);
            return Task.CompletedTask;
        };

        await processor.ProcessTaskForTest(task, CancellationToken.None);

        await _persistence.Received(1).FailTaskAsync(1, Arg.Any<CancellationToken>());
        await _persistence
            .DidNotReceive()
            .CompleteTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        Assert.Equal(PersistedTaskStatus.Failed, task.Status);
        Assert.Equal(1, task.RetryCount);
        Assert.Equal([PersistedTaskStatus.Processing, PersistedTaskStatus.Failed], statuses);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProgressInfo_AbortRequest_ClearsPendingRequest_KeepsGateOpenAndReRequestable()
    {
        var progress = new ProgressInfo();
        Assert.True(progress.TryRequestCancellation());

        int events = 0;
        progress.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ProgressInfo.CancellationRequested))
            {
                Interlocked.Increment(ref events);
            }
        };

        Assert.True(progress.TryAbortCancellationRequest());

        Assert.False(progress.CancellationRequested);
        // The failed persistence never touched the cancellable flag: it must stay open, and a
        // fresh cancel must be accepted again after the abort.
        Assert.True(progress.IsCancellable);
        Assert.Equal(1, Volatile.Read(ref events));
        Assert.True(progress.TryRequestCancellation());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProgressInfo_AbortRequest_WithoutPendingRequest_ChangesNothing()
    {
        var progress = new ProgressInfo();

        Assert.False(progress.TryAbortCancellationRequest());

        Assert.False(progress.CancellationRequested);
        Assert.True(progress.IsCancellable);
        Assert.False(progress.IsFinalizing);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProgressInfo_AbortRequest_WhileFinalizing_RefusesAndLeavesPhaseUntouched()
    {
        var progress = new ProgressInfo();
        Assert.True(progress.TryEnterNonCancellablePhase());

        // A finalizing gate must never be reopened by an abort, even though no request is pending.
        Assert.False(progress.TryAbortCancellationRequest());

        Assert.True(progress.IsFinalizing);
        Assert.False(progress.IsCancellable);
        Assert.False(progress.CancellationRequested);
    }

    private readonly ITaskPersistenceService _persistence =
        Substitute.For<ITaskPersistenceService>();

    private ExposedBaseProcessor CreateProcessor() =>
        new(
            new TaskQueue(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<TaskQueue>>()
            ),
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger>(),
            _persistence
        );

    private sealed class ExposedBaseProcessor(
        TaskQueue taskQueue,
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        ITaskPersistenceService taskPersistenceService
    ) : BackgroundTaskProcessorBase(taskQueue, scopeFactory, logger, taskPersistenceService)
    {
        /// <summary>What the next <see cref="ProcessTaskAsync" /> acquisition step returns.</summary>
        public bool AcquireResult { get; set; }

        protected override string ProcessingFailedLogMessage => "test failure {TaskId}";

        protected override Task RunAsync(CancellationToken stoppingToken) => Task.CompletedTask;

        protected override Task<bool> TryAcquireTaskAsync(
            PersistedTask task,
            CancellationToken stoppingToken
        ) => Task.FromResult(AcquireResult);

        public Task ProcessTaskForTest(PersistedTask task, CancellationToken stoppingToken) =>
            ProcessTaskAsync(task, stoppingToken);

        public CancellationTokenSource BeginCurrentTaskForTest(
            PersistedTask task,
            CancellationToken stoppingToken
        ) => BeginCurrentTask(task, stoppingToken);

        public void DisposeCurrentTokenForTest(CancellationTokenSource token) =>
            DisposeCurrentStoppingToken(token);
    }
}
