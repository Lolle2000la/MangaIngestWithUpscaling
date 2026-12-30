using System.Globalization;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     One task's cancellation/lock state as seen through a resource subscription. Every value is
///     copied out of the live task and progress objects at snapshot time: the entry never exposes
///     <see cref="PersistedTask.Data" /> or <see cref="ProgressInfo" />, so subscribers cannot
///     mutate queue state and cannot observe a torn read across a flush boundary.
/// </summary>
/// <param name="TaskId">The task's id.</param>
/// <param name="TaskTypeName">The concrete payload type name, empty when the payload is unreadable.</param>
/// <param name="Status">The row's current status.</param>
/// <param name="RetryCount">How many times the task has failed so far.</param>
/// <param name="RetryFor">The task type's retry budget.</param>
/// <param name="IsLocking">Whether the row currently holds a resource lock (see <see cref="TaskLockingPolicy.IsLocking" />).</param>
/// <param name="LocksResource">Whether the task is locking and declares at least one resource key.</param>
/// <param name="CanCancelPending">The task type's rule for pending cancellation/removal.</param>
/// <param name="CanCancelRunning">The task type's rule for running cancellation.</param>
/// <param name="IsCancellable">The live progress gate's cancellable flag.</param>
/// <param name="CancellationRequested">Whether a cancel has been requested and accepted.</param>
/// <param name="IsFinalizing">Whether the task entered its non-cancellable phase.</param>
/// <param name="ProgressCurrent">Copied progress value at snapshot time.</param>
/// <param name="ProgressTotal">Copied progress value at snapshot time.</param>
/// <param name="ProgressPhase">Copied progress phase at snapshot time.</param>
/// <param name="CreatedAt">The row's creation timestamp.</param>
/// <param name="Order">The row's queue order.</param>
public sealed record TaskResourceEntry(
    int TaskId,
    string TaskTypeName,
    PersistedTaskStatus Status,
    int RetryCount,
    int RetryFor,
    bool IsLocking,
    bool LocksResource,
    bool CanCancelPending,
    bool CanCancelRunning,
    bool IsCancellable,
    bool CancellationRequested,
    bool IsFinalizing,
    int ProgressCurrent,
    int ProgressTotal,
    string? ProgressPhase,
    DateTime CreatedAt,
    int Order
)
{
    internal static TaskResourceEntry FromTask(
        PersistedTask task,
        bool isLocking,
        bool locksResource
    )
    {
        BaseTask? data = task.Data;
        ProgressInfo? progress = data?.Progress;
        return new TaskResourceEntry(
            task.Id,
            data?.GetType().Name ?? string.Empty,
            task.Status,
            task.RetryCount,
            data?.RetryFor ?? 0,
            isLocking,
            locksResource,
            TaskLockingPolicy.CanCancelPending(task),
            TaskLockingPolicy.CanCancelRunning(task),
            progress?.IsCancellable ?? true,
            progress?.CancellationRequested ?? false,
            progress?.IsFinalizing ?? false,
            progress?.Current ?? 0,
            progress?.Total ?? 0,
            progress?.Phase,
            task.CreatedAt,
            task.Order
        );
    }

    /// <summary>
    ///     The entry with the progress fields cleared, used to compare two snapshots on their
    ///     lock/cancellation projection only.
    /// </summary>
    internal TaskResourceEntry WithoutProgress() =>
        this with
        {
            ProgressCurrent = 0,
            ProgressTotal = 0,
            ProgressPhase = null,
        };
}

/// <summary>
///     An immutable, atomically-built view of which tasks lock which resources, for one
///     subscription's key set. Safe to read from any thread; replaced wholesale on every registry
///     flush, never mutated in place.
/// </summary>
public sealed class TaskResourceSnapshot
{
    private readonly IReadOnlyDictionary<TaskResourceKey, IReadOnlyList<TaskResourceEntry>> _byKey;
    private readonly IReadOnlyList<TaskResourceEntry> _entries;
    private readonly IReadOnlySet<int> _mangaMutationLockedMangaIds;

    internal TaskResourceSnapshot(
        IReadOnlyDictionary<TaskResourceKey, IReadOnlyList<TaskResourceEntry>> byKey,
        IReadOnlyList<TaskResourceEntry> entries,
        IReadOnlySet<int> mangaMutationLockedMangaIds
    )
    {
        _byKey = byKey;
        _entries = entries;
        _mangaMutationLockedMangaIds = mangaMutationLockedMangaIds;
    }

    /// <summary>An empty snapshot: nothing locked, nothing listed.</summary>
    public static TaskResourceSnapshot Empty { get; } =
        new(
            new Dictionary<TaskResourceKey, IReadOnlyList<TaskResourceEntry>>(),
            Array.Empty<TaskResourceEntry>(),
            new HashSet<int>()
        );

    /// <summary>
    ///     Every task touching at least one subscribed resource, ordered by task id. Includes
    ///     non-locking (e.g. terminal) tasks; filter on <see cref="TaskResourceEntry.IsLocking" />
    ///     for the active set.
    /// </summary>
    public IReadOnlyList<TaskResourceEntry> Entries => _entries;

    /// <summary>
    ///     The tasks touching <paramref name="key" />, ordered by task id. Empty when no task
    ///     (locked or not) declares the key within this subscription's scope.
    /// </summary>
    public IReadOnlyList<TaskResourceEntry> EntriesFor(TaskResourceKey key) =>
        _byKey.TryGetValue(key, out IReadOnlyList<TaskResourceEntry>? entries) ? entries : [];

    /// <summary>
    ///     Whether at least one task currently holds a lock on <paramref name="key" />.
    /// </summary>
    public bool HasLock(TaskResourceKey key) => EntriesFor(key).Any(entry => entry.IsLocking);

    /// <summary>
    ///     Whether a manga-mutation task (rename/delete/merge) currently locks <paramref name="mangaId" />.
    ///     Answered from the mutation tasks observed when the snapshot was built, restricted to
    ///     the manga keys the subscription declared: a lock on an unrelated manga is invisible
    ///     here, so it can never notify or change this subscription's view.
    /// </summary>
    public bool HasMangaMutationLock(int mangaId) => _mangaMutationLockedMangaIds.Contains(mangaId);

    internal bool SameAs(TaskResourceSnapshot? other, bool includeProgress)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        if (!SetEquals(_byKey.Keys, other._byKey.Keys))
        {
            return false;
        }

        foreach ((TaskResourceKey key, _) in _byKey)
        {
            if (!EntriesEqual(_byKey[key], other._byKey[key], includeProgress))
            {
                return false;
            }
        }

        if (
            !includeProgress
            && !_entries
                .Select(e => e.WithoutProgress())
                .SequenceEqual(other._entries.Select(e => e.WithoutProgress()))
        )
        {
            return false;
        }

        if (includeProgress && !_entries.SequenceEqual(other._entries))
        {
            return false;
        }

        return _mangaMutationLockedMangaIds.SetEquals(other._mangaMutationLockedMangaIds);
    }

    private static bool SetEquals<T>(IEnumerable<T> a, IEnumerable<T> b) =>
        a.Count() == b.Count() && a.ToHashSet().SetEquals(b);

    private static bool EntriesEqual(
        IReadOnlyList<TaskResourceEntry> a,
        IReadOnlyList<TaskResourceEntry> b,
        bool includeProgress
    ) =>
        includeProgress
            ? a.SequenceEqual(b)
            : a.Select(e => e.WithoutProgress()).SequenceEqual(b.Select(e => e.WithoutProgress()));
}

/// <summary>
///     A live subscription to the registry's resource-lock view for a fixed key set.
///     <see cref="Current" /> is always the latest atomically-built snapshot; the optional
///     change callback runs after each flush that changed the watched projection, outside the
///     registry's lock.
/// </summary>
public interface ITaskResourceSubscription : IDisposable
{
    /// <summary>The most recent snapshot for the subscribed keys.</summary>
    TaskResourceSnapshot Current { get; }
}

/// <summary>
///     Registry-owned subscription handle. Disposal removes it from the registry exactly once;
///     a second Dispose is a no-op.
/// </summary>
internal sealed class ResourceSubscription : ITaskResourceSubscription
{
    private readonly Action<ResourceSubscription> _onDispose;
    private volatile TaskResourceSnapshot _current;
    private int _disposed;

    internal ResourceSubscription(
        IReadOnlySet<TaskResourceKey> keys,
        Action<TaskResourceSnapshot>? onChanged,
        bool includeProgress,
        TaskResourceSnapshot initial,
        Action<ResourceSubscription> onDispose,
        CultureInfo? subscriberCulture = null,
        CultureInfo? subscriberUiCulture = null
    )
    {
        Keys = keys;
        OnChanged = onChanged;
        IncludeProgress = includeProgress;
        _current = initial;
        LastNotified = initial;
        _onDispose = onDispose;
        SubscriberCulture = subscriberCulture;
        SubscriberUICulture = subscriberUiCulture;
    }

    internal IReadOnlySet<TaskResourceKey> Keys { get; }

    internal Action<TaskResourceSnapshot>? OnChanged { get; }

    internal bool IncludeProgress { get; }

    internal CultureInfo? SubscriberCulture { get; }

    internal CultureInfo? SubscriberUICulture { get; }

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>The snapshot the last change notification compared against.</summary>
    internal TaskResourceSnapshot LastNotified { get; set; }

    /// <inheritdoc />
    public TaskResourceSnapshot Current => _current;

    internal void Publish(TaskResourceSnapshot snapshot) => _current = snapshot;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _onDispose(this);
    }
}
