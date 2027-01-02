using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
/// Pins the teardown ordering of <see cref="TestDatabaseHelper.TestDbContext"/>: disposing the
/// shared context waits for in-flight connection work before dropping and disposing it.
/// </summary>
public class TestDbContextTeardownTests
{
    /// <summary>
    /// DisposeAsync must not tear the database down while connection work is still in flight; an
    /// explicitly opened connection stands in for a detached component query.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_WaitsForInFlightConnectionWork_BeforeDisposingContext()
    {
        TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase();
        ApplicationDbContext context = testDb.Context;
        CancellationToken ct = TestContext.Current.CancellationToken;

        await context.Database.OpenConnectionAsync(ct);
        Assert.Equal(ConnectionState.Open, context.Database.GetDbConnection().State);

        Task? dispose = null;
        try
        {
            dispose = testDb.DisposeAsync().AsTask();

            // Teardown must refuse new connection work before it waits.
            Assert.True(
                testDb.IsClosing,
                "TestDbContext.DisposeAsync must close the tracker to new connection opens before "
                    + "waiting for the in-flight ones."
            );

            // Give a non-waiting teardown time to finish; with the fix the wait is still pending.
            await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(2), ct));
            Assert.False(
                dispose.IsCompleted,
                "TestDbContext.DisposeAsync must wait for in-flight connection work on the shared "
                    + "context before dropping the database and disposing the context; otherwise it "
                    + "races detached component queries and PostgreSQL UI teardown throws 'Can't "
                    + "close, connection is in state Connecting'."
            );

            // Releasing the in-flight work lets the bounded wait finish.
            await context.Database.CloseConnectionAsync();
            await dispose.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            // Unblock a still-waiting teardown after a failed assertion so cleanup runs.
            if (dispose is not null && !dispose.IsCompleted)
            {
                try
                {
                    await context.Database.CloseConnectionAsync();
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }

                try
                {
                    await dispose.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
                }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// An open cancelled mid-flight must release its in-flight-work count; EF 10.0.16 dispatches
    /// <c>ConnectionCanceledAsync</c> to the synchronous <c>ConnectionCanceled</c> hook.
    /// </summary>
    [Fact]
    public async Task CancelledAsyncOpen_ReleasesTrackedWork()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();
        await using var connection = new BlockingOpenConnection();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(tracker)
            .Options;
        await using var context = new ApplicationDbContext(options);

        using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task openTask = context.Database.OpenConnectionAsync(openCts.Token);
        try
        {
            await connection.OpenStarted.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(ConnectionState.Connecting, connection.State);
            Assert.Equal(1, tracker.InFlightOperations);

            // Cancel while the connection is still opening, so EF takes its cancellation path.
            openCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                openTask.WaitAsync(TimeSpan.FromSeconds(10), ct)
            );

            Assert.Equal(ConnectionState.Closed, connection.State);
            Assert.Equal(0, tracker.InFlightOperations);
            Assert.True(
                await tracker.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1), ct),
                "WaitForIdleAsync must complete promptly once a cancelled open has released its count."
            );
        }
        finally
        {
            // Let a blocked open settle before the context is disposed, so a failed assertion is not
            // masked by a teardown exception.
            if (!openTask.IsCompleted)
            {
                openCts.Cancel();
                try
                {
                    await openTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// Composing the tracker with another connection interceptor must still forward the
    /// cancellation hooks; EF 10.0.16's own composite drops them, so the helper registers its own.
    /// </summary>
    [Fact]
    public async Task ComposedConnectionInterceptors_ForwardCanceledHookAndReleaseTracker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();
        var recorder = new RecordingConnectionInterceptor();
        await using var connection = new BlockingOpenConnection();

        IInterceptor[] interceptors = TestDatabaseHelper.ComposeInterceptors(
            tracker,
            new IInterceptor[] { recorder }
        );
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptors)
            .Options;
        await using var context = new ApplicationDbContext(options);

        using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task openTask = context.Database.OpenConnectionAsync(openCts.Token);
        try
        {
            await connection.OpenStarted.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, tracker.InFlightOperations);
            Assert.Equal(1, recorder.OpeningCount);

            openCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                openTask.WaitAsync(TimeSpan.FromSeconds(10), ct)
            );

            Assert.Equal(0, tracker.InFlightOperations);
            Assert.True(
                await tracker.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1), ct),
                "A composed tracker must still release on a cancelled open."
            );
            // Exactly one cancellation hook must reach the other interceptor through the composite.
            Assert.Equal(1, recorder.CanceledCount);
        }
        finally
        {
            if (!openTask.IsCompleted)
            {
                openCts.Cancel();
                try
                {
                    await openTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
                catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// <see cref="TestDatabaseHelper.CreateDatabase"/> with an extra connection interceptor still
    /// tracks connection work and forwards hooks to the extra interceptor.
    /// </summary>
    [Fact]
    public async Task CreateDatabase_WithExtraConnectionInterceptor_TracksAndForwards()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var recorder = new RecordingConnectionInterceptor();
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase(
            recorder
        );
        int openedBefore = recorder.OpenedCount;
        int closedBefore = recorder.ClosedCount;

        await testDb.Context.Database.OpenConnectionAsync(ct);
        Assert.Equal(1, testDb.InFlightOperations);
        Assert.Equal(openedBefore + 1, recorder.OpenedCount);

        await testDb.Context.Database.CloseConnectionAsync();
        Assert.Equal(0, testDb.InFlightOperations);
        Assert.Equal(closedBefore + 1, recorder.ClosedCount);
    }

    /// <summary>
    /// The shared context must register the single composite connection interceptor rather than
    /// the tracker and extra interceptors separately; EF's own composite over separate
    /// connection interceptors drops the connection-canceled hooks.
    /// </summary>
    [Fact]
    public async Task CreateDatabase_RegistersSingleCompositeConnectionInterceptor()
    {
        var recorder = new RecordingConnectionInterceptor();
        await using TestDatabaseHelper.TestDbContext testDb = TestDatabaseHelper.CreateDatabase(
            recorder
        );

        IDbContextOptions options = testDb.Context.GetService<IDbContextOptions>();
        CoreOptionsExtension? extension = options.FindExtension<CoreOptionsExtension>();
        Assert.NotNull(extension);
        Assert.NotNull(extension!.Interceptors);

        IInterceptor[] registered = extension.Interceptors!.ToArray();
        IDbConnectionInterceptor connectionInterceptor = Assert.Single(
            registered.OfType<IDbConnectionInterceptor>()
        );
        Assert.IsType<CompositeDbConnectionInterceptor>(connectionInterceptor);
    }

    /// <summary>
    /// Composition rejects an interceptor that would lose non-connection hooks by being folded into
    /// the composite, while mixed lists of separate interceptors keep working.
    /// </summary>
    [Fact]
    public void ComposeInterceptors_ConnectionInterceptorWithOtherHooks_Throws()
    {
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();
        var both = new ConnectionAndCommandInterceptor();

        Assert.Throws<NotSupportedException>(() =>
            TestDatabaseHelper.ComposeInterceptors(tracker, new IInterceptor[] { both })
        );
    }

    [Fact]
    public void ComposeInterceptors_MixedSeparateInterceptors_KeepsBoth()
    {
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();
        var connection = new RecordingConnectionInterceptor();
        var command = new NoOpCommandInterceptor();

        IInterceptor[] composed = TestDatabaseHelper.ComposeInterceptors(
            tracker,
            new IInterceptor[] { connection, command }
        );

        Assert.IsType<CompositeDbConnectionInterceptor>(
            Assert.Single(composed.OfType<IDbConnectionInterceptor>())
        );
        Assert.Contains(command, composed);
    }

    /// <summary>
    /// A suppressing child must not stop the remaining children from observing the hook, matching
    /// EF Core's own composite connection interceptor.
    /// </summary>
    [Fact]
    public async Task CompositeConnectionInterceptor_ForwardsHooksAfterSuppressedResult()
    {
        var suppressor = new SuppressingConnectionInterceptor();
        var recorder = new RecordingConnectionInterceptor();
        var composite = new CompositeDbConnectionInterceptor(
            new IDbConnectionInterceptor[] { suppressor, recorder }
        );
        await using var connection = new SqliteConnection("Data Source=:memory:");

        Assert.True(composite.ConnectionOpening(connection, null!, default).IsSuppressed);
        Assert.Equal(1, recorder.OpeningCount);
        Assert.True(
            (
                await composite.ConnectionOpeningAsync(
                    connection,
                    null!,
                    default,
                    CancellationToken.None
                )
            ).IsSuppressed
        );
        Assert.Equal(2, recorder.OpeningCount);

        Assert.True(composite.ConnectionClosing(connection, null!, default).IsSuppressed);
        Assert.Equal(1, recorder.ClosingCount);
        Assert.True(
            (await composite.ConnectionClosingAsync(connection, null!, default)).IsSuppressed
        );
        Assert.Equal(2, recorder.ClosingCount);
    }

    /// <summary>
    /// Once closing begins, new opens are rejected before the connection is touched while an
    /// already counted open is still waited for.
    /// </summary>
    [Fact]
    public async Task BeginClosing_RejectsNewOpensAndStillWaitsForTrackedWork()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();
        await using var first = new SqliteConnection("Data Source=:memory:");
        await using var second = new SqliteConnection("Data Source=:memory:");

        await tracker.ConnectionOpeningAsync(first, null!, default, ct);
        Assert.Equal(1, tracker.InFlightOperations);
        Assert.False(tracker.IsClosing);

        tracker.BeginClosing();
        Assert.True(tracker.IsClosing);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await tracker.ConnectionOpeningAsync(second, null!, default, ct)
        );
        Assert.Equal(1, tracker.InFlightOperations);

        Task<bool> idleTask = tracker.WaitForIdleAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        Assert.False(
            idleTask.IsCompleted,
            "WaitForIdleAsync must keep waiting for a counted open even after closing begins."
        );

        await tracker.ConnectionClosedAsync(first, null!);
        Assert.True(await idleTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(0, tracker.InFlightOperations);
    }

    /// <summary>
    /// The closing gate rejects a late EF open before the connection enters <c>Connecting</c>.
    /// </summary>
    [Fact]
    public async Task BeginClosing_RejectsLateEfOpenBeforeConnectionEntersConnecting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();
        await using var connection = new BlockingOpenConnection();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(tracker)
            .Options;
        await using var context = new ApplicationDbContext(options);

        tracker.BeginClosing();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await context.Database.OpenConnectionAsync(ct)
        );

        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(0, tracker.InFlightOperations);
        Assert.False(connection.OpenCalled);
    }

    /// <summary>
    /// A duplicate terminal hook for one connection must not decrement another connection's tracked
    /// open.
    /// </summary>
    [Fact]
    public async Task DuplicateTerminalHooks_ReleaseOnlyTheConnectionsOpen()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();
        await using var first = new SqliteConnection("Data Source=:memory:");
        await using var second = new SqliteConnection("Data Source=:memory:");

        await tracker.ConnectionOpeningAsync(first, null!, default, ct);
        await tracker.ConnectionOpeningAsync(second, null!, default, ct);
        Assert.Equal(2, tracker.InFlightOperations);

        tracker.ConnectionCanceled(first, null!);
        await tracker.ConnectionCanceledAsync(first, null!, ct);
        Assert.Equal(1, tracker.InFlightOperations);

        await tracker.ConnectionClosedAsync(second, null!);
        Assert.Equal(0, tracker.InFlightOperations);
    }

    /// <summary>
    /// Records the connection hooks it receives so a test can prove composition forwards them.
    /// </summary>
    private sealed class RecordingConnectionInterceptor : DbConnectionInterceptor
    {
        private int _openingCount;
        private int _closingCount;
        private int _openedCount;
        private int _closedCount;
        private int _canceledCount;

        public int OpeningCount => Volatile.Read(ref _openingCount);

        public int ClosingCount => Volatile.Read(ref _closingCount);

        public int OpenedCount => Volatile.Read(ref _openedCount);

        public int ClosedCount => Volatile.Read(ref _closedCount);

        public int CanceledCount => Volatile.Read(ref _canceledCount);

        public override InterceptionResult ConnectionOpening(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            Interlocked.Increment(ref _openingCount);
            return base.ConnectionOpening(connection, eventData, result);
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _openingCount);
            return base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
        }

        public override InterceptionResult ConnectionClosing(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            Interlocked.Increment(ref _closingCount);
            return base.ConnectionClosing(connection, eventData, result);
        }

        public override ValueTask<InterceptionResult> ConnectionClosingAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            Interlocked.Increment(ref _closingCount);
            return base.ConnectionClosingAsync(connection, eventData, result);
        }

        public override void ConnectionOpened(
            DbConnection connection,
            ConnectionEndEventData eventData
        )
        {
            Interlocked.Increment(ref _openedCount);
            base.ConnectionOpened(connection, eventData);
        }

        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _openedCount);
            return base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
        }

        public override void ConnectionClosed(
            DbConnection connection,
            ConnectionEndEventData eventData
        )
        {
            Interlocked.Increment(ref _closedCount);
            base.ConnectionClosed(connection, eventData);
        }

        public override Task ConnectionClosedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData
        )
        {
            Interlocked.Increment(ref _closedCount);
            return base.ConnectionClosedAsync(connection, eventData);
        }

        public override void ConnectionCanceled(
            DbConnection connection,
            ConnectionEndEventData eventData
        )
        {
            Interlocked.Increment(ref _canceledCount);
            base.ConnectionCanceled(connection, eventData);
        }

        public override Task ConnectionCanceledAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref _canceledCount);
            return base.ConnectionCanceledAsync(connection, eventData, cancellationToken);
        }
    }

    private sealed class SuppressingConnectionInterceptor : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        ) => InterceptionResult.Suppress();

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult(InterceptionResult.Suppress());

        public override InterceptionResult ConnectionClosing(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        ) => InterceptionResult.Suppress();

        public override ValueTask<InterceptionResult> ConnectionClosingAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        ) => ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class NoOpCommandInterceptor : DbCommandInterceptor { }

    private sealed class ConnectionAndCommandInterceptor
        : DbConnectionInterceptor,
            IDbCommandInterceptor { }

    /// <summary>
    /// A connection whose <c>OpenAsync</c> blocks without network I/O and reports <c>Closed</c> again
    /// as soon as the cancelled open unwinds.
    /// </summary>
    private sealed class BlockingOpenConnection : DbConnection
    {
        private readonly TaskCompletionSource _openStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private ConnectionState _state = ConnectionState.Closed;
        private string _connectionString = string.Empty;

        public Task OpenStarted => _openStarted.Task;

        public bool OpenCalled { get; private set; }

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString
        {
            get => _connectionString;
            set => _connectionString = value ?? string.Empty;
        }

        public override string Database => "test";

        public override string DataSource => "test";

        public override string ServerVersion => "1.0";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) =>
            throw new NotSupportedException();

        public override void Close() => _state = ConnectionState.Closed;

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

        public override void Open() => throw new NotSupportedException();

        public override async Task OpenAsync(CancellationToken cancellationToken)
        {
            OpenCalled = true;
            cancellationToken.ThrowIfCancellationRequested();
            _state = ConnectionState.Connecting;
            _openStarted.TrySetResult();
            var canceled = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            using (cancellationToken.Register(() => canceled.TrySetCanceled(cancellationToken)))
            {
                try
                {
                    await canceled.Task.ConfigureAwait(false);
                }
                finally
                {
                    _state = ConnectionState.Closed;
                }
            }
        }
    }
}
