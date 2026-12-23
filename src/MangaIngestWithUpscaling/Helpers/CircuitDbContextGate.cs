namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Serializes EF Core access to the circuit-scoped <c>ApplicationDbContext</c> across every
/// component, dialog and lifecycle handler on one interactive-server circuit.
/// </summary>
/// <remarks>
/// <para>
/// <c>ServiceRegistration.RegisterAppServices</c> registers one scoped
/// <see cref="CircuitDbContextGate"/> per circuit next to the circuit-scoped
/// <c>ApplicationDbContext</c>. Every component operation that queries or mutates
/// that shared context acquires this gate for the whole operation, so two components cannot start
/// overlapping EF commands ("A second operation was started on this context instance before a
/// previous operation completed").
/// </para>
/// <para>
/// The gate is intentionally <b>not</b> re-entrant. A component must not await a gated helper from
/// inside a gated operation; internal helpers are ungated <c>*Core</c> methods called while the
/// caller already holds the gate. Re-entrant or detached acquisition is rejected with
/// <see cref="InvalidOperationException"/> instead of deadlocking or letting inherited
/// <see cref="AsyncLocal{T}"/> state bypass the semaphore, because async-flow state cannot tell an
/// awaited continuation apart from work spawned by the holder. Because the gated entry points are
/// async methods, a rejected acquisition surfaces as an already-faulted task (the exception is
/// thrown when that task is awaited) rather than a synchronous throw at the callsite; callers that
/// start the returned task without awaiting it must observe faults. Fire-and-forget work must start
/// after the gate has been released.
/// </para>
/// <para>
/// Work that is deliberately detached from a holder's async flow (for example a child component's
/// lifecycle reload triggered by a render inside a parent's gated operation) uses
/// <see cref="RunDetachedAsync(Func{Task})"/>. It drops the inherited owner marker so the call
/// queues on the semaphore instead of being rejected as re-entrant, but it still waits for and
/// acquires the gate — serialization is never bypassed.
/// </para>
/// <para>
/// User-facing waits (confirmation dialogs, file pickers) must happen outside the gate: acquire,
/// materialize the data needed, release, await the user, then re-acquire and revalidate before the
/// mutation. Keep the gate around EF/service work only, and call methods like
/// <c>MudTable.ReloadServerData</c> after releasing it, because they re-enter gated
/// <c>ServerData</c>.
/// </para>
/// <para>
/// The gate is never disposed: a component can be disposed while work it started is queued or
/// running, and disposing the semaphore would strand queued waiters or turn the holder's release
/// into an <see cref="ObjectDisposedException"/>. <see cref="SemaphoreSlim"/> only needs disposal
/// when <see cref="SemaphoreSlim.AvailableWaitHandle"/> is used, which this gate never does.
/// </para>
/// </remarks>
public sealed class CircuitDbContextGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly AsyncLocal<Owner?> _currentOwner = new();

    private sealed class Owner
    {
        public volatile bool Active = true;
    }

    /// <summary>Runs <paramref name="operation"/> once the circuit gate is free.</summary>
    public Task RunAsync(Func<Task> operation) =>
        RunAsync(_ => operation(), CancellationToken.None);

    /// <summary>Runs <paramref name="operation"/> once the circuit gate is free.</summary>
    public Task RunAsync(Func<Task> operation, CancellationToken cancellationToken) =>
        RunAsync(_ => operation(), cancellationToken);

    /// <summary>Runs <paramref name="operation"/> once the circuit gate is free.</summary>
    public Task<T> RunAsync<T>(Func<Task<T>> operation) =>
        RunAsync(_ => operation(), CancellationToken.None);

    /// <summary>Runs <paramref name="operation"/> once the circuit gate is free.</summary>
    public Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken) =>
        RunAsync(_ => operation(), cancellationToken);

    /// <summary>Runs <paramref name="operation"/> once the circuit gate is free.</summary>
    public async Task RunAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        await RunCoreAsync(
            async ct =>
            {
                await operation(ct);
                return true;
            },
            cancellationToken,
            detached: false
        );
    }

    /// <summary>Runs <paramref name="operation"/> once the circuit gate is free.</summary>
    public async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        return await RunCoreAsync(operation, cancellationToken, detached: false);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> once the circuit gate is free, for work deliberately
    /// detached from a holder's async flow (for example a render-triggered child lifecycle reload
    /// while a parent gated operation renders).
    /// </summary>
    /// <remarks>
    /// Clears inherited flow state only so the call queues on the base semaphore instead of being
    /// rejected as re-entrant or parallel. It still waits for and acquires the gate; it does not
    /// bypass serialization.
    /// </remarks>
    public Task RunDetachedAsync(Func<Task> operation) =>
        RunDetachedAsync(_ => operation(), CancellationToken.None);

    /// <summary>
    /// Runs <paramref name="operation"/> once the circuit gate is free, for work deliberately
    /// detached from a holder's async flow (for example a render-triggered child lifecycle reload
    /// while a parent gated operation renders).
    /// </summary>
    /// <remarks>
    /// Clears inherited flow state only so the call queues on the base semaphore instead of being
    /// rejected as re-entrant or parallel. It still waits for and acquires the gate; it does not
    /// bypass serialization.
    /// </remarks>
    public Task RunDetachedAsync(Func<Task> operation, CancellationToken cancellationToken) =>
        RunDetachedAsync(_ => operation(), cancellationToken);

    /// <summary>
    /// Runs <paramref name="operation"/> once the circuit gate is free, for work deliberately
    /// detached from a holder's async flow (for example a render-triggered child lifecycle reload
    /// while a parent gated operation renders).
    /// </summary>
    /// <remarks>
    /// Clears inherited flow state only so the call queues on the base semaphore instead of being
    /// rejected as re-entrant or parallel. It still waits for and acquires the gate; it does not
    /// bypass serialization.
    /// </remarks>
    public Task<T> RunDetachedAsync<T>(Func<Task<T>> operation) =>
        RunDetachedAsync(_ => operation(), CancellationToken.None);

    /// <summary>
    /// Runs <paramref name="operation"/> once the circuit gate is free, for work deliberately
    /// detached from a holder's async flow (for example a render-triggered child lifecycle reload
    /// while a parent gated operation renders).
    /// </summary>
    /// <remarks>
    /// Clears inherited flow state only so the call queues on the base semaphore instead of being
    /// rejected as re-entrant or parallel. It still waits for and acquires the gate; it does not
    /// bypass serialization.
    /// </remarks>
    public Task<T> RunDetachedAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken
    ) => RunDetachedAsync(_ => operation(), cancellationToken);

    /// <summary>
    /// Runs <paramref name="operation"/> once the circuit gate is free, for work deliberately
    /// detached from a holder's async flow (for example a render-triggered child lifecycle reload
    /// while a parent gated operation renders).
    /// </summary>
    /// <remarks>
    /// Clears inherited flow state only so the call queues on the base semaphore instead of being
    /// rejected as re-entrant or parallel. It still waits for and acquires the gate; it does not
    /// bypass serialization.
    /// </remarks>
    public async Task RunDetachedAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        await RunCoreAsync(
            async ct =>
            {
                await operation(ct);
                return true;
            },
            cancellationToken,
            detached: true
        );
    }

    /// <summary>
    /// Runs <paramref name="operation"/> once the circuit gate is free, for work deliberately
    /// detached from a holder's async flow (for example a render-triggered child lifecycle reload
    /// while a parent gated operation renders).
    /// </summary>
    /// <remarks>
    /// Clears inherited flow state only so the call queues on the base semaphore instead of being
    /// rejected as re-entrant or parallel. It still waits for and acquires the gate; it does not
    /// bypass serialization.
    /// </remarks>
    public async Task<T> RunDetachedAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(operation);
        return await RunCoreAsync(operation, cancellationToken, detached: true);
    }

    private async Task<T> RunCoreAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        bool detached
    )
    {
        if (detached)
        {
            // Drop the inherited active or stale owner marker so the call queues on the semaphore
            // instead of being rejected as re-entrant. The semaphore still serializes it.
            _currentOwner.Value = null;
        }
        else
        {
            EnsureNotHeld();
        }

        await _semaphore.WaitAsync(cancellationToken);

        var owner = new Owner();
        _currentOwner.Value = owner;
        try
        {
            return await operation(cancellationToken);
        }
        finally
        {
            owner.Active = false;
            if (ReferenceEquals(_currentOwner.Value, owner))
            {
                _currentOwner.Value = null;
            }
            _semaphore.Release();
        }
    }

    private void EnsureNotHeld()
    {
        Owner? inherited = _currentOwner.Value;
        if (inherited is null)
        {
            return;
        }

        if (inherited.Active)
        {
            throw new InvalidOperationException(
                "Re-entrant or detached acquisition of CircuitDbContextGate detected. "
                    + "Call the current operation's *Core helper instead of another gated entry point, "
                    + "or start detached work after the gate has been released."
            );
        }

        // The holder that flowed into this task already released the gate; drop the stale marker.
        _currentOwner.Value = null;
    }
}
