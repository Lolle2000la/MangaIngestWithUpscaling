using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI.Helpers;

/// <summary>
/// DI wiring for the background-task services the manga-management UI and the tasks page inject.
/// Two modes:
/// <list type="bullet">
/// <item>
/// <b>Inert</b>: a <see cref="TaskRegistry" /> substitute whose resource subscriptions hand back
/// empty snapshots, for tests that only exercise the components' enqueue/cancel call sites.
/// </item>
/// <item>
/// <b>Live</b>: a real <see cref="TaskQueue" /> and <see cref="TaskRegistry" /> over the test
/// database, for tests that assert the UI reacts to locks created or released outside the
/// component (the queue's public API is the only writer the tests drive).
/// </item>
/// </list>
/// </summary>
internal static class TaskQueueUiTestSupport
{
    /// <summary>
    /// A <see cref="TaskQueue" /> substitute for components that only call the queue (enqueue,
    /// cancel): every member returns the type default unless the test configures it.
    /// </summary>
    public static ITaskQueue CreateInertTaskQueue() => Substitute.For<ITaskQueue>();

    /// <summary>
    /// A <see cref="TaskRegistry" /> substitute for components that only need to render their
    /// unlocked state. <see cref="TaskRegistry.SubscribeResources" /> is <b>not</b> virtual, so the
    /// substitute cannot stub it; instead the inherited real method runs against the substitute's
    /// constructor-initialized fields. Because no task is ever loaded (no <c>StartAsync</c>, no
    /// queue events), it builds an empty snapshot, which every component reads as "nothing locked".
    /// The processors are substitutes so the real constructor's event bookkeeping has something to
    /// subscribe to without a live queue behind it.
    /// </summary>
    public static TaskRegistry CreateInertTaskRegistry(TaskQueue? queue = null)
    {
        queue ??= CreateQueueSubstitute();
        return Substitute.For<TaskRegistry>(
            Substitute.For<IServiceScopeFactory>(),
            queue,
            CreateStandardProcessorSubstitute(queue),
            CreateUpscaleProcessorSubstitute(queue),
            CreateDistributedProcessorSubstitute(queue),
            NullLogger<TaskRegistry>.Instance
        );
    }

    public static TaskQueue CreateQueueSubstitute() =>
        Substitute.For<TaskQueue>(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<TaskQueue>>()
        );

    public static StandardTaskProcessor CreateStandardProcessorSubstitute(TaskQueue queue) =>
        Substitute.For<StandardTaskProcessor>(
            queue,
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<StandardTaskProcessor>>(),
            Substitute.For<ITaskPersistenceService>()
        );

    public static UpscaleTaskProcessor CreateUpscaleProcessorSubstitute(TaskQueue queue) =>
        Substitute.For<UpscaleTaskProcessor>(
            queue,
            Substitute.For<IServiceScopeFactory>(),
            Options.Create(new UpscalerConfig()),
            Substitute.For<ILogger<UpscaleTaskProcessor>>(),
            Substitute.For<ITaskPersistenceService>(),
            new PreprocessedInputCache(),
            Substitute.For<IQuietHoursGate>()
        );

    public static DistributedUpscaleTaskProcessor CreateDistributedProcessorSubstitute(
        TaskQueue queue
    ) =>
        Substitute.For<DistributedUpscaleTaskProcessor>(
            queue,
            Substitute.For<IServiceScopeFactory>(),
            Options.Create(new UpscalerConfig()),
            Substitute.For<ILogger<DistributedUpscaleTaskProcessor>>(),
            Substitute.For<ITaskPersistenceService>()
        );

    /// <summary>
    /// A real, unstarted <see cref="TaskRegistry" /> for tests that push rows through the
    /// registry's internal change hooks (below) instead of a live queue. Deterministic: nothing
    /// flushes until <see cref="FlushRegistry" /> is called.
    /// </summary>
    public static TaskRegistry CreateUnstartedRegistry()
    {
        TaskQueue queue = CreateQueueSubstitute();
        return new TaskRegistry(
            Substitute.For<IServiceScopeFactory>(),
            queue,
            CreateStandardProcessorSubstitute(queue),
            CreateUpscaleProcessorSubstitute(queue),
            CreateDistributedProcessorSubstitute(queue),
            NullLogger<TaskRegistry>.Instance
        );
    }

    /// <summary>
    /// Buffers a task state change into the registry exactly like the queue/processor events do.
    /// The registry's <c>OnTaskChanged</c>/<c>OnTaskRemoved</c>/<c>FlushPendingUpdates</c> are
    /// internal to the app assembly, which grants internals to the unit-test project only, so the
    /// hooks are reached through reflection; the main project's registry tests call them directly.
    /// </summary>
    public static Task NotifyTaskChangedAsync(TaskRegistry registry, PersistedTask task) =>
        (Task)InvokeRegistryHook(
            registry,
            task,
            typeof(TaskRegistry).GetMethod(
                "OnTaskChanged",
                BindingFlags.Instance | BindingFlags.NonPublic
            )!
        );

    public static Task NotifyTaskRemovedAsync(TaskRegistry registry, PersistedTask task) =>
        (Task)InvokeRegistryHook(
            registry,
            task,
            typeof(TaskRegistry).GetMethod(
                "OnTaskRemoved",
                BindingFlags.Instance | BindingFlags.NonPublic
            )!
        );

    /// <summary>Applies every buffered registry change now and notifies subscribers.</summary>
    public static void FlushRegistry(TaskRegistry registry) =>
        typeof(TaskRegistry)
            .GetMethod("FlushPendingUpdates", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(registry, null);

    /// <summary>
    /// The key sets every live subscription of the registry currently watches, in registration
    /// order. Used to pin that a page subscribes to exactly the ids it displays.
    /// </summary>
    public static IReadOnlyList<HashSet<TaskResourceKey>> GetSubscribedKeys(TaskRegistry registry)
    {
        object subscriptions = typeof(TaskRegistry)
            .GetField("_subscriptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(registry)!;

        List<HashSet<TaskResourceKey>> result = [];
        foreach (object subscription in (IEnumerable)subscriptions)
        {
            // The concrete subscription type is internal to the app assembly; its Keys property
            // is internal too, so both the object and the property are reached reflectively.
            PropertyInfo keysProperty = subscription
                .GetType()
                .GetProperty("Keys", BindingFlags.Instance | BindingFlags.NonPublic)!;
            result.Add((HashSet<TaskResourceKey>)keysProperty.GetValue(subscription)!);
        }
        return result;
    }

    private static object InvokeRegistryHook(TaskRegistry registry, object arg, MethodInfo method)
    {
        try
        {
            return method.Invoke(registry, [arg])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }
}

/// <summary>
/// A real <see cref="TaskQueue" /> + <see cref="TaskRegistry" /> pair over a test database. The
/// queue writes through per-scope contexts (the queue never shares the component-scoped context),
/// the registry loads the database on <see cref="StartAsync" /> and then follows the queue's
/// events through its 100 ms flush loop, so every lock transition the tests drive is the one the
/// production pipeline produces.
/// </summary>
internal sealed class LiveTaskHost : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;

    public LiveTaskHost(TestDatabaseHelper.TestDbContext testDb)
    {
        _testDb = testDb;
        ScopeFactory = new PerScopeContextFactory(testDb.CreateContext);
        Queue = new TaskQueue(ScopeFactory, NullLogger<TaskQueue>.Instance);
        StandardProcessor = TaskQueueUiTestSupport.CreateStandardProcessorSubstitute(Queue);
        UpscaleProcessor = TaskQueueUiTestSupport.CreateUpscaleProcessorSubstitute(Queue);
        DistributedProcessor = TaskQueueUiTestSupport.CreateDistributedProcessorSubstitute(Queue);
        Registry = new TaskRegistry(
            ScopeFactory,
            Queue,
            StandardProcessor,
            UpscaleProcessor,
            DistributedProcessor,
            NullLogger<TaskRegistry>.Instance
        );
    }

    public TaskQueue Queue { get; }

    public TaskRegistry Registry { get; }

    public IServiceScopeFactory ScopeFactory { get; }

    public StandardTaskProcessor StandardProcessor { get; }

    public UpscaleTaskProcessor UpscaleProcessor { get; }

    public DistributedUpscaleTaskProcessor DistributedProcessor { get; }

    /// <summary>Registers the live queue and registry (plus the processors the tasks page injects).</summary>
    public void Register(IServiceCollection services)
    {
        services.AddSingleton(Queue);
        services.AddSingleton<ITaskQueue>(Queue);
        services.AddSingleton(Registry);
        services.AddSingleton(StandardProcessor);
        services.AddSingleton(UpscaleProcessor);
        services.AddSingleton(DistributedProcessor);
    }

    /// <summary>
    /// Loads the database snapshot and starts the registry's flush loop. Call before rendering the
    /// component under test so seeded rows appear as pre-existing locks.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default) =>
        Registry.StartAsync(cancellationToken);

    /// <summary>
    /// Inserts a task row directly into the database, bypassing the queue's enqueue validation, so
    /// a test can create the lock state it needs (e.g. a Processing row the queue could not
    /// produce through its public API).
    /// </summary>
    public async Task<PersistedTask> SeedTaskAsync(
        BaseTask data,
        PersistedTaskStatus status = PersistedTaskStatus.Pending,
        CancellationToken cancellationToken = default
    )
    {
        await using ApplicationDbContext context = _testDb.CreateContext();
        PersistedTask row = new()
        {
            Data = data,
            Status = status,
            Order = 1,
            CreatedAt = DateTime.UtcNow,
        };
        context.PersistedTasks.Add(row);
        await context.SaveChangesAsync(cancellationToken);
        return new PersistedTask
        {
            Id = row.Id,
            Data = data,
            Status = status,
            Order = row.Order,
            CreatedAt = row.CreatedAt,
        };
    }

    /// <summary>Moves a persisted task row to a new status, as a claim or completion would.</summary>
    public async Task SetTaskStatusAsync(
        int taskId,
        PersistedTaskStatus status,
        CancellationToken cancellationToken = default
    )
    {
        await using ApplicationDbContext context = _testDb.CreateContext();
        PersistedTask? row = await context.PersistedTasks.FirstOrDefaultAsync(
            t => t.Id == taskId,
            cancellationToken
        );
        if (row is null)
        {
            throw new InvalidOperationException($"Task {taskId} does not exist.");
        }
        row.Status = status;
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Commits a new primary title for a manga through a separate context, as a completed rename
    /// task would, so the UI's reload-on-release picks the committed state up.
    /// </summary>
    public async Task UpdateMangaTitleAsync(
        int mangaId,
        string newTitle,
        CancellationToken cancellationToken = default
    )
    {
        await using ApplicationDbContext context = _testDb.CreateContext();
        Manga manga = await context.MangaSeries.SingleAsync(
            m => m.Id == mangaId,
            cancellationToken
        );
        manga.PrimaryTitle = newTitle;
        await context.SaveChangesAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Registry.StopAsync(CancellationToken.None);
        Registry.Dispose();
    }

    /// <summary>
    /// One fresh <see cref="ApplicationDbContext" /> per scope, so the queue's writers never share
    /// the component-scoped context. <see cref="IQueueCleanup" /> resolves to a substitute that
    /// reports no removed ids (the queue dereferences its result right after every enqueue).
    /// </summary>
    private sealed class PerScopeContextFactory : IServiceScopeFactory
    {
        private readonly Func<ApplicationDbContext> _contextFactory;

        public PerScopeContextFactory(Func<ApplicationDbContext> contextFactory) =>
            _contextFactory = contextFactory;

        public IServiceScope CreateScope() => new Scope(_contextFactory());

        private sealed class Scope : IServiceScope
        {
            private readonly ApplicationDbContext _context;

            public Scope(ApplicationDbContext context)
            {
                _context = context;
                IQueueCleanup queueCleanup = Substitute.For<IQueueCleanup>();
                queueCleanup
                    .CleanupAsync()
                    .Returns(Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>()));
                ServiceProvider = new ServiceCollection()
                    .AddSingleton(context)
                    .AddSingleton(queueCleanup)
                    .BuildServiceProvider();
            }

            public IServiceProvider ServiceProvider { get; }

            public void Dispose() => _context.Dispose();
        }
    }
}
