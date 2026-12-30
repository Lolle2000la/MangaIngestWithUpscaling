using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for the registry's keyed resource subscriptions: the initial snapshot must be
///     built atomically with registration (no transition may be missed), key projections must
///     follow enqueues/status changes/removals, progress-only changes must stay silent unless the
///     subscription asked for them, and disposal must stop notifications idempotently.
/// </summary>
/// <remarks>
///     The flush loop is deliberately not started: updates are buffered through the internal
///     <c>OnTaskChanged</c>/<c>OnTaskRemoved</c> hooks and applied with explicit
///     <c>FlushPendingUpdates</c> calls, so every notification assertion is deterministic.
/// </remarks>
public class TaskRegistryResourceSubscriptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task SubscribeResources_InitialSnapshotIncludesFlushedTask_AndReflushWithoutChangeStaysSilent()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);
        PersistedTask task = TaskRow(
            1,
            new RenameMangaTask(5, "t", false, "op"),
            PersistedTaskStatus.Pending
        );

        await registry.OnTaskChanged(task);
        registry.FlushPendingUpdates();

        int notifications = 0;
        using ITaskResourceSubscription subscription = registry.SubscribeResources(
            [TaskResourceKey.Manga(5)],
            _ => Interlocked.Increment(ref notifications)
        );

        // The initial snapshot is built under the same lock as the flush path, so it already
        // contains the flushed task — and the next flush must not re-notify an unchanged state.
        TaskResourceEntry entry = Assert.Single(subscription.Current.Entries);
        Assert.Equal(1, entry.TaskId);
        Assert.Equal("RenameMangaTask", entry.TaskTypeName);
        Assert.True(entry.IsLocking);
        Assert.True(subscription.Current.HasLock(TaskResourceKey.Manga(5)));

        await registry.OnTaskChanged(task);
        registry.FlushPendingUpdates();

        Assert.Equal(0, notifications);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SubscribeResources_UpdateBufferedBeforeSubscriptionIsNotMissed()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);
        PersistedTask task = TaskRow(
            2,
            new RenameMangaTask(5, "t", false, "op"),
            PersistedTaskStatus.Pending
        );

        // The update is buffered but not flushed yet when the subscription is created.
        await registry.OnTaskChanged(task);

        int notifications = 0;
        using ITaskResourceSubscription subscription = registry.SubscribeResources(
            [TaskResourceKey.Manga(5)],
            _ => Interlocked.Increment(ref notifications)
        );
        Assert.Empty(subscription.Current.Entries);

        registry.FlushPendingUpdates();

        Assert.Equal(1, notifications);
        TaskResourceEntry entry = Assert.Single(subscription.Current.Entries);
        Assert.Equal(2, entry.TaskId);
        Assert.True(entry.IsLocking);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task KeyTransitions_EnqueueStatusChangeAndRemoval_NotifyPerProjectionChange()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);
        TaskResourceKey mangaKey = TaskResourceKey.Manga(5);

        int notifications = 0;
        using ITaskResourceSubscription subscription = registry.SubscribeResources([mangaKey], _ =>
            Interlocked.Increment(ref notifications)
        );

        // Enqueued externally (queue event) while Pending: locked.
        await registry.OnTaskChanged(
            TaskRow(3, new RenameMangaTask(5, "t", false, "op"), PersistedTaskStatus.Pending)
        );
        registry.FlushPendingUpdates();
        Assert.Equal(1, notifications);
        Assert.True(subscription.Current.HasLock(mangaKey));
        Assert.Equal(
            PersistedTaskStatus.Pending,
            Assert.Single(subscription.Current.Entries).Status
        );

        // Status change while the subscription watches the same key: notified again.
        await registry.OnTaskChanged(
            TaskRow(3, new RenameMangaTask(5, "t", false, "op"), PersistedTaskStatus.Processing)
        );
        registry.FlushPendingUpdates();
        Assert.Equal(2, notifications);
        Assert.Equal(
            PersistedTaskStatus.Processing,
            Assert.Single(subscription.Current.Entries).Status
        );

        // Removal: the key projection becomes empty and the subscriber is told.
        await registry.OnTaskRemoved(
            TaskRow(3, new RenameMangaTask(5, "t", false, "op"), PersistedTaskStatus.Processing)
        );
        registry.FlushPendingUpdates();
        Assert.Equal(3, notifications);
        Assert.Empty(subscription.Current.Entries);
        Assert.False(subscription.Current.HasLock(mangaKey));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MultiKeyMerge_AppearsUnderEveryDeclaredMangaKey_AndMutationLockIsPerWatchedKey()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);
        MergeMangaTask merge = new(
            new Manga { Id = 1 },
            [new Manga { Id = 2 }, new Manga { Id = 3 }]
        );
        await registry.OnTaskChanged(TaskRow(4, merge, PersistedTaskStatus.Pending));

        int notifications = 0;
        using ITaskResourceSubscription watched = registry.SubscribeResources(
            [TaskResourceKey.Manga(1), TaskResourceKey.Manga(2)],
            _ => Interlocked.Increment(ref notifications)
        );
        // A subscription on an unrelated key sees neither entries nor locked ids.
        using ITaskResourceSubscription unwatched = registry.SubscribeResources(
            [TaskResourceKey.Manga(9)],
            _ => { }
        );
        registry.FlushPendingUpdates();

        // The merge appears under every manga key it declares that the subscription watches.
        foreach (
            TaskResourceKey key in new[] { TaskResourceKey.Manga(1), TaskResourceKey.Manga(2) }
        )
        {
            TaskResourceEntry entry = Assert.Single(watched.Current.EntriesFor(key));
            Assert.Equal(4, entry.TaskId);
            Assert.Equal("MergeMangaTask", entry.TaskTypeName);
        }

        // Manga 3 is declared by the task but not watched, so it is not a keyed projection —
        // the flat entry list still contains the task once (it touches watched resources).
        Assert.Empty(watched.Current.EntriesFor(TaskResourceKey.Manga(3)));
        Assert.Equal(4, Assert.Single(watched.Current.Entries).TaskId);

        // The mutation-lock set is answered per watched key only: manga 3 is declared but not
        // watched, so it is not locked for this subscription.
        Assert.True(watched.Current.HasMangaMutationLock(1));
        Assert.True(watched.Current.HasMangaMutationLock(2));
        Assert.False(watched.Current.HasMangaMutationLock(3));
        // An unrelated manga's lock never leaks into another subscription's view.
        Assert.False(unwatched.Current.HasMangaMutationLock(2));
        Assert.Empty(unwatched.Current.Entries);
        Assert.Equal(1, notifications);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UnrelatedMangaLock_NoNotify()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);

        int notifications = 0;
        using ITaskResourceSubscription subscription = registry.SubscribeResources(
            [TaskResourceKey.Manga(5)],
            _ => Interlocked.Increment(ref notifications)
        );

        // A locking task on an unrelated manga contributes neither an entry nor a locked id, so
        // it can never notify this subscription or change its view.
        await registry.OnTaskChanged(
            TaskRow(10, new RenameMangaTask(7, "t", false, "op"), PersistedTaskStatus.Pending)
        );
        registry.FlushPendingUpdates();

        Assert.Equal(0, notifications);
        Assert.Empty(subscription.Current.Entries);
        Assert.False(subscription.Current.HasLock(TaskResourceKey.Manga(5)));
        Assert.False(subscription.Current.HasMangaMutationLock(7));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProgressOnlyChange_DefaultSubscriptionSilent_ProgressSubscriptionNotified()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);
        PersistedTask task = TaskRow(
            6,
            new RenameMangaTask(5, "t", false, "op"),
            PersistedTaskStatus.Processing
        );
        await registry.OnTaskChanged(task);
        registry.FlushPendingUpdates();

        int silentNotifications = 0;
        int progressNotifications = 0;
        using ITaskResourceSubscription silent = registry.SubscribeResources(
            [TaskResourceKey.Manga(5)],
            _ => Interlocked.Increment(ref silentNotifications)
        );
        using ITaskResourceSubscription progress = registry.SubscribeResources(
            [TaskResourceKey.Manga(5)],
            _ => Interlocked.Increment(ref progressNotifications),
            includeProgress: true
        );

        // Progress-only change: the lock projection is identical.
        task.Data.Progress.Current = 4;
        await registry.OnTaskChanged(task);
        registry.FlushPendingUpdates();

        Assert.Equal(0, silentNotifications);
        Assert.Equal(1, progressNotifications);
        Assert.Equal(4, Assert.Single(progress.Current.Entries).ProgressCurrent);

        // A real lock change notifies both.
        await registry.OnTaskChanged(
            TaskRow(6, new RenameMangaTask(5, "t", false, "op"), PersistedTaskStatus.Pending)
        );
        registry.FlushPendingUpdates();

        Assert.Equal(1, silentNotifications);
        Assert.Equal(2, progressNotifications);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RetryableFailedKeepsLock_TerminalAndExhaustedReleaseIt()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);
        TaskResourceKey mangaKey = TaskResourceKey.Manga(5);

        using ITaskResourceSubscription subscription = registry.SubscribeResources([mangaKey]);

        // RenameMangaTask.RetryFor is 2.
        await registry.OnTaskChanged(FailedRow(7, retryCount: 1));
        registry.FlushPendingUpdates();
        Assert.True(subscription.Current.HasLock(mangaKey));

        await registry.OnTaskChanged(FailedRow(7, retryCount: 2));
        registry.FlushPendingUpdates();
        Assert.False(subscription.Current.HasLock(mangaKey));

        await registry.OnTaskChanged(
            TaskRow(7, new RenameMangaTask(5, "t", false, "op"), PersistedTaskStatus.Completed)
        );
        registry.FlushPendingUpdates();
        Assert.False(subscription.Current.HasLock(mangaKey));

        await registry.OnTaskChanged(
            TaskRow(7, new RenameMangaTask(5, "t", false, "op"), PersistedTaskStatus.Canceled)
        );
        registry.FlushPendingUpdates();
        Assert.False(subscription.Current.HasLock(mangaKey));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SnapshotEntries_CopyValues_AndDoNotTrackLiveTaskState()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);
        PersistedTask task = TaskRow(
            8,
            new RenameMangaTask(5, "t", false, "op"),
            PersistedTaskStatus.Pending
        );
        await registry.OnTaskChanged(task);
        registry.FlushPendingUpdates();

        using ITaskResourceSubscription subscription = registry.SubscribeResources([
            TaskResourceKey.Manga(5),
        ]);
        TaskResourceEntry entry = Assert.Single(subscription.Current.Entries);

        // Mutating the live task (whose Data reference the entry was copied from) must not change
        // the copied entry: subscribers can never observe queue state through a snapshot.
        task.Status = PersistedTaskStatus.Processing;
        task.Data.Progress.Current = 9;
        task.Data.Progress.Phase = "late";

        Assert.Equal(PersistedTaskStatus.Pending, entry.Status);
        Assert.Equal(0, entry.ProgressCurrent);
        Assert.Null(entry.ProgressPhase);
        Assert.Equal("RenameMangaTask", entry.TaskTypeName);
        Assert.Equal(2, entry.RetryFor);
        Assert.True(entry.CanCancelPending);
        Assert.True(entry.CanCancelRunning);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Disposal_StopsNotifications_IsIdempotent_AndLateSubscribeIsInert()
    {
        using ServiceProvider provider = BuildProvider();
        TaskRegistry registry = BuildRegistry(provider);

        int notifications = 0;
        ITaskResourceSubscription subscription = registry.SubscribeResources(
            [TaskResourceKey.Manga(5)],
            _ => Interlocked.Increment(ref notifications)
        );

        subscription.Dispose();
        subscription.Dispose(); // second dispose must not throw

        await registry.OnTaskChanged(
            TaskRow(9, new RenameMangaTask(5, "t", false, "op"), PersistedTaskStatus.Pending)
        );
        registry.FlushPendingUpdates();
        Assert.Equal(0, notifications);

        registry.Dispose();
        registry.Dispose(); // idempotent teardown

        // A late subscriber degrades to an inert "nothing locked" view instead of throwing.
        using ITaskResourceSubscription late = registry.SubscribeResources([
            TaskResourceKey.Manga(5),
        ]);
        Assert.Empty(late.Current.Entries);
        Assert.False(late.Current.HasLock(TaskResourceKey.Manga(5)));
    }

    private static PersistedTask TaskRow(int id, BaseTask data, PersistedTaskStatus status) =>
        new()
        {
            Id = id,
            Data = data,
            Status = status,
            Order = id,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

    [Fact]
    public async Task SubscribeResources_RestoresSubscriberCultureOnFlush()
    {
        using ServiceProvider provider = BuildProvider();
        using TaskRegistry registry = BuildRegistry(provider);

        var jaJp = System.Globalization.CultureInfo.GetCultureInfo("ja-JP");
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        string? observedCulture = null;
        string? observedUiCulture = null;
        ITaskResourceSubscription subscription;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = jaJp;
            System.Globalization.CultureInfo.CurrentUICulture = jaJp;
            subscription = registry.SubscribeResources([TaskResourceKey.Manga(5)], _ =>
            {
                observedCulture = System.Globalization.CultureInfo.CurrentCulture.Name;
                observedUiCulture = System.Globalization.CultureInfo.CurrentUICulture.Name;
            });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = System
                .Globalization
                .CultureInfo
                .InvariantCulture;
            System.Globalization.CultureInfo.CurrentUICulture = System
                .Globalization
                .CultureInfo
                .InvariantCulture;
        }

        try
        {
            using (subscription)
            {
                await registry.OnTaskChanged(FailedRow(1, 1));
                registry.FlushPendingUpdates();

                Assert.Equal("ja-JP", observedCulture);
                Assert.Equal("ja-JP", observedUiCulture);
                Assert.Equal(
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.CultureInfo.CurrentCulture
                );
                Assert.Equal(
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.CultureInfo.CurrentUICulture
                );
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static PersistedTask FailedRow(int id, int retryCount) =>
        new()
        {
            Id = id,
            Data = new RenameMangaTask(5, "t", false, "op"),
            Status = PersistedTaskStatus.Failed,
            RetryCount = retryCount,
            Order = id,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseInMemoryDatabase($"TaskRegistrySubs_{Guid.NewGuid()}")
        );
        services.AddSingleton<IOptions<UpscalerConfig>>(
            Options.Create(new UpscalerConfig { RemoteOnly = true })
        );

        services.AddSingleton(Substitute.For<ITaskPersistenceService>());

        return services.BuildServiceProvider();
    }

    private static TaskRegistry BuildRegistry(ServiceProvider provider)
    {
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        UnifiedTaskScheduler scheduler = new(
            scopeFactory,
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0, () => 0),
            provider.GetRequiredService<ILogger<UnifiedTaskScheduler>>()
        );
        TaskQueue taskQueue = new(
            scopeFactory,
            provider.GetRequiredService<ILogger<TaskQueue>>(),
            scheduler
        );

        var persistence = provider.GetRequiredService<ITaskPersistenceService>();
        DistributedUpscaleTaskProcessor distributed = new(
            taskQueue,
            scopeFactory,
            provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            Substitute.For<ILogger<DistributedUpscaleTaskProcessor>>(),
            persistence,
            scheduler
        );

        return new TaskRegistry(scopeFactory, taskQueue, distributed, scheduler);
    }
}
