using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Observable progress information for a running task. This intentionally only implements
/// <see cref="INotifyPropertyChanged"/> instead of deriving from a UI framework type so that it can
/// live in the data layer without pulling in a UI dependency.
/// </summary>
public class ProgressInfo : INotifyPropertyChanged
{
    // Serializes all reads/writes of the runtime cancellation gate below. The progress fields
    // (Current/Total/Phase) stay unsynchronized: they are written by the task thread and read by
    // the UI through the debounced event, exactly as before.
    private readonly object _runtimeLock = new();

    private int _current;
    private int _total;
    private string? _phase;
    private bool _isCancellable = true;
    private bool _cancellationRequested;
    private bool _isFinalizing;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsIndeterminate => Total == 0;

    /// <summary>
    ///     Whether this task still accepts a cooperative cancel request. Set to <c>false</c> by
    ///     <see cref="TryEnterNonCancellablePhase" /> and by <see cref="ResetRuntimeState" />.
    /// </summary>
    public bool IsCancellable
    {
        get
        {
            lock (_runtimeLock)
            {
                return _isCancellable;
            }
        }
    }

    /// <summary>
    ///     Whether a cancel has been requested (and accepted) for this task. Once set it stays set
    ///     until <see cref="ResetRuntimeState" />; repeated requests are idempotent.
    /// </summary>
    public bool CancellationRequested
    {
        get
        {
            lock (_runtimeLock)
            {
                return _cancellationRequested;
            }
        }
    }

    /// <summary>
    ///     Whether the task has entered its non-cancellable phase: it will run to completion
    ///     (or failure) no matter what is requested from the outside.
    /// </summary>
    public bool IsFinalizing
    {
        get
        {
            lock (_runtimeLock)
            {
                return _isFinalizing;
            }
        }
    }

    /// <summary>
    ///     Requests cancellation of the running task. Idempotent: a second request while one is
    ///     already pending still reports <c>true</c>. Returns <c>false</c> when the task is not
    ///     cancellable (task type flag already folded in by the caller's gate, or
    ///     <see cref="ResetRuntimeState" /> disabled it) or already finalizing.
    /// </summary>
    public bool TryRequestCancellation()
    {
        lock (_runtimeLock)
        {
            if (!_isCancellable || _isFinalizing)
            {
                return false;
            }

            if (_cancellationRequested)
            {
                return true;
            }

            _cancellationRequested = true;
        }

        // Outside the lock: a subscriber may re-enter ProgressInfo.
        OnPropertyChanged(nameof(CancellationRequested));
        return true;
    }

    /// <summary>
    ///     Clears an accepted cancel request whose persistence failed, so the UI does not stay
    ///     stuck on "Cancelling" and the cancel can be requested again. Refuses (returns
    ///     <c>false</c>, changes nothing) when the task has entered its non-cancellable phase — a
    ///     finalizing gate must never be reopened — or when no request is pending. The gate's
    ///     cancellable flag is left alone: only <see cref="TryRequestCancellation" /> and
    ///     <see cref="ResetRuntimeState" /> set it, and a failed persistence never touched it.
    /// </summary>
    public bool TryAbortCancellationRequest()
    {
        lock (_runtimeLock)
        {
            if (_isFinalizing || !_cancellationRequested)
            {
                return false;
            }

            _cancellationRequested = false;
        }

        // Outside the lock: a subscriber may re-enter ProgressInfo.
        OnPropertyChanged(nameof(CancellationRequested));
        return true;
    }

    /// <summary>
    ///     Enters the non-cancellable phase. Refuses (returns <c>false</c>, changes nothing) when a
    ///     cancellation was already requested, so a cancel that won the race is never overridden by
    ///     the task quietly deciding to run to completion anyway.
    /// </summary>
    public bool TryEnterNonCancellablePhase()
    {
        lock (_runtimeLock)
        {
            if (_cancellationRequested)
            {
                return false;
            }

            _isFinalizing = true;
            _isCancellable = false;
        }

        // Outside the lock: a subscriber may re-enter ProgressInfo.
        OnPropertyChanged(nameof(IsFinalizing));
        OnPropertyChanged(nameof(IsCancellable));
        return true;
    }

    /// <summary>
    ///     Clears the runtime cancellation gate so the task can run again from a clean slate: a
    ///     retry, a requeue or a replay must not inherit the previous attempt's cancel request or
    ///     non-cancellable phase. <paramref name="canCancelRunning" /> is the task type's static
    ///     rule (<see cref="BaseTask.CanCancelRunning" />).
    /// </summary>
    public void ResetRuntimeState(bool canCancelRunning)
    {
        lock (_runtimeLock)
        {
            _isCancellable = canCancelRunning;
            _cancellationRequested = false;
            _isFinalizing = false;
        }

        // Outside the lock: a subscriber may re-enter ProgressInfo. Raised unconditionally so a
        // UI snapshot taken across a reset cannot keep showing the stale gate.
        OnPropertyChanged(nameof(IsCancellable));
        OnPropertyChanged(nameof(CancellationRequested));
        OnPropertyChanged(nameof(IsFinalizing));
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public int Current
    {
        get => _current;
        set => SetField(ref _current, value);
    }

    public int Total
    {
        get => _total;
        set => SetField(ref _total, value);
    }

    public string? Phase
    {
        get => _phase;
        set => SetField(ref _phase, value);
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
