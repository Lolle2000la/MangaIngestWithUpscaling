using MangaIngestWithUpscaling.Helpers;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class CircuitDbContextGateTests
{
    [Fact]
    public async Task RunAsync_SerializesConcurrentOperations()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();
        int active = 0;
        int maxActive = 0;

        async Task Work()
        {
            await gate.RunAsync(
                async () =>
                {
                    int now = Interlocked.Increment(ref active);
                    maxActive = Math.Max(maxActive, now);
                    await Task.Delay(10, ct);
                    Interlocked.Decrement(ref active);
                },
                ct
            );
        }

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Work()));

        Assert.Equal(1, maxActive);
    }

    [Fact]
    public async Task RunAsync_ReleasesGateAfterFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunAsync(() => throw new InvalidOperationException("boom"), ct)
        );

        bool ran = false;
        await gate.RunAsync(
                () =>
                {
                    ran = true;
                    return Task.CompletedTask;
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(ran);
    }

    [Fact]
    public async Task RunAsync_AwaitedNestedAcquisition_ThrowsInsteadOfDeadlocking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();

        await gate.RunAsync(
                async () =>
                {
                    InvalidOperationException ex =
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            gate.RunAsync(() => Task.CompletedTask, ct)
                        );
                    Assert.Contains("Re-entrant", ex.Message, StringComparison.Ordinal);
                    Assert.Contains("Core", ex.Message, StringComparison.Ordinal);
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        bool ran = false;
        await gate.RunAsync(
                () =>
                {
                    ran = true;
                    return Task.CompletedTask;
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(ran);
    }

    [Fact]
    public async Task RunAsync_DetachedTaskInheritingActiveOwner_ThrowsWhileGateHeld_AndStaleMarkerDoesNotBlockLater()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();

        // A child task started by the holder inherits the AsyncLocal owner marker while the
        // holder is still active; it must be rejected instead of bypassing the semaphore.
        var childError = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await gate.RunAsync(
                async () =>
                {
                    Task child = Task.Run(
                        async () =>
                        {
                            try
                            {
                                await gate.RunAsync(() => Task.CompletedTask, ct);
                                childError.TrySetResult(null);
                            }
                            catch (Exception ex)
                            {
                                childError.TrySetResult(ex);
                            }
                        },
                        ct
                    );
                    await child;
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        Exception? inheritedException = await childError.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct
        );
        InvalidOperationException reentrant = Assert.IsType<InvalidOperationException>(
            inheritedException
        );
        Assert.Contains("Re-entrant", reentrant.Message, StringComparison.Ordinal);

        // A child task that captures the owner marker and only calls RunAsync after the holder has
        // released the gate must not be blocked by the now-stale marker.
        var releaseHolder = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var childReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseChild = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var childAcquired = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task? detachedChild = null;

        Task holder = gate.RunAsync(
            async () =>
            {
                detachedChild = Task.Run(
                    async () =>
                    {
                        childReady.TrySetResult();
                        await releaseChild.Task;
                        await gate.RunAsync(
                            () =>
                            {
                                childAcquired.TrySetResult();
                                return Task.CompletedTask;
                            },
                            ct
                        );
                    },
                    ct
                );
                await childReady.Task;
                await releaseHolder.Task;
            },
            ct
        );
        await childReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(childAcquired.Task.IsCompleted);

        releaseHolder.TrySetResult();
        await holder.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(childAcquired.Task.IsCompleted);

        releaseChild.TrySetResult();
        await detachedChild!.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await childAcquired.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task RunDetachedAsync_FromInheritedActiveOwner_QueuesBehindHolderWithoutBypassing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();
        var releaseHolder = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var childQueued = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var childRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        int maxActive = 0;
        int ranCount = 0;
        Exception? childError = null;
        Task? child = null;

        Task holder = gate.RunAsync(
            async () =>
            {
                int holderActive = Interlocked.Increment(ref active);
                maxActive = Math.Max(maxActive, holderActive);
                child = Task.Run(
                    async () =>
                    {
                        try
                        {
                            Task detachedCall = gate.RunDetachedAsync(
                                async () =>
                                {
                                    int now = Interlocked.Increment(ref active);
                                    maxActive = Math.Max(maxActive, now);
                                    try
                                    {
                                        Interlocked.Increment(ref ranCount);
                                        childRan.TrySetResult();
                                        await Task.Yield();
                                    }
                                    finally
                                    {
                                        Interlocked.Decrement(ref active);
                                    }
                                },
                                ct
                            );
                            childQueued.TrySetResult();
                            await detachedCall;
                        }
                        catch (Exception ex)
                        {
                            childError = ex;
                        }
                    },
                    ct
                );
                await childQueued.Task;
                await releaseHolder.Task;
                Interlocked.Decrement(ref active);
            },
            ct
        );

        await childQueued.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(childRan.Task.IsCompleted);
        Assert.False(child!.IsCompleted);

        releaseHolder.TrySetResult();
        await holder.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await childRan.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await child.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Null(childError);
        Assert.Equal(1, ranCount);
        Assert.Equal(1, Volatile.Read(ref maxActive));

        bool subsequentRan = false;
        await gate.RunAsync(
                () =>
                {
                    subsequentRan = true;
                    return Task.CompletedTask;
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(subsequentRan);
    }

    [Fact]
    public async Task RunAsync_QueuedWaiterCancellation_ThrowsWithoutRunningOrLeakingPermit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();
        var releaseHolder = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task holder = gate.RunAsync(
            async () =>
            {
                await releaseHolder.Task;
            },
            ct
        );

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool ran = false;
        Task waiter = gate.RunAsync(
            () =>
            {
                ran = true;
                return Task.CompletedTask;
            },
            cts.Token
        );

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            waiter.WaitAsync(TimeSpan.FromSeconds(5), ct)
        );

        releaseHolder.TrySetResult();
        await holder.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(ran);

        // The canceled waiter must not have consumed or leaked the permit.
        bool nextRan = false;
        await gate.RunAsync(
                () =>
                {
                    nextRan = true;
                    return Task.CompletedTask;
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(nextRan);
    }

    [Fact]
    public async Task RunAsync_CancellationOfRunningOperation_ReleasesGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        Task running = gate.RunAsync(
            async token =>
            {
                started.TrySetResult(token);
                await Task.Delay(Timeout.Infinite, token);
            },
            cts.Token
        );
        CancellationToken operationToken = await started.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct
        );
        Assert.Equal(cts.Token, operationToken);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            running.WaitAsync(TimeSpan.FromSeconds(5), ct)
        );

        bool ran = false;
        await gate.RunAsync(
                () =>
                {
                    ran = true;
                    return Task.CompletedTask;
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(ran);
    }

    [Fact]
    public async Task RunAsync_QueuedWaiterDoesNotStartUntilHolderReleases_AndTokenFlows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();
        var releaseHolder = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task holder = gate.RunAsync(
            async () =>
            {
                await releaseHolder.Task;
            },
            ct
        );

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool waiterStarted = false;
        CancellationToken seenToken = default;
        Task waiter = gate.RunAsync(
            token =>
            {
                waiterStarted = true;
                seenToken = token;
                return Task.CompletedTask;
            },
            cts.Token
        );

        await Task.Yield();
        Assert.False(waiterStarted);
        Assert.False(waiter.IsCompleted);

        releaseHolder.TrySetResult();
        await holder.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await waiter.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(waiterStarted);
        Assert.Equal(cts.Token, seenToken);
    }

    [Fact]
    public async Task RunAsync_WhenOperationThrowsAfterAwait_ReleasesGateAndDoesNotStrandQueuedWaiter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gate = new CircuitDbContextGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task failing = gate.RunAsync(
            async () =>
            {
                started.TrySetResult();
                await release.Task;
                throw new InvalidOperationException("operation failed");
            },
            ct
        );
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        bool waiterRan = false;
        Task waiter = gate.RunAsync(
            () =>
            {
                waiterRan = true;
                return Task.CompletedTask;
            },
            ct
        );
        Assert.False(waiterRan);
        Assert.False(waiter.IsCompleted);

        release.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failing.WaitAsync(TimeSpan.FromSeconds(5), ct)
        );
        await waiter.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(waiterRan);
    }
}
