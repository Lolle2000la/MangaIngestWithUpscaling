using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
/// Pins the teardown ordering of <see cref="TestDatabaseHelper.TestDbContext"/>: disposing the
/// shared test context must wait for asynchronous database work the renderer started to finish
/// before the database is dropped and the context is disposed.
/// </summary>
/// <remarks>
/// A bUnit test can finish while a component's unawaited database work (for example
/// <c>EditManga</c>'s reload-on-lock-release) is still opening or using the shared context's
/// connection. Disposing the context during that window races the connection lifecycle: on
/// PostgreSQL the UI teardown throws <c>"Can't close, connection is in state Connecting"</c> (see
/// AGENTS.md, "UI tests"). The in-flight-work tracker makes the wait bounded, so this test also
/// covers the release path that lets the wait finish.
/// </remarks>
public class TestDbContextTeardownTests
{
    /// <summary>
    /// DisposeAsync must not tear the database down while the shared context still has
    /// outstanding connection work. An explicitly opened connection stands in for a detached
    /// component query: it keeps the tracker busy until it is closed, so a teardown that does not
    /// wait would dispose the context immediately instead of blocking.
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

            // Teardown must refuse new connection work before it waits, so a detached operation
            // that reaches its next query in the idle gap cannot open a connection during teardown.
            Assert.True(
                testDb.IsClosing,
                "TestDbContext.DisposeAsync must close the tracker to new connection opens before "
                    + "waiting for the in-flight ones."
            );

            // Give a teardown that does not wait time to run to completion. With the fix the wait
            // is still outstanding here, so the task has not completed.
            await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(2), ct));
            Assert.False(
                dispose.IsCompleted,
                "TestDbContext.DisposeAsync must wait for in-flight connection work on the shared "
                    + "context before dropping the database and disposing the context; otherwise it "
                    + "races detached component queries and PostgreSQL UI teardown throws 'Can't "
                    + "close, connection is in state Connecting'."
            );

            // Releasing the in-flight work lets the bounded wait finish and the teardown complete.
            await context.Database.CloseConnectionAsync();
            await dispose.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            // If an assertion failed while the wait was still outstanding, release the in-flight
            // work and let the teardown finish so the test database is cleaned up rather than left
            // blocked on the bounded wait.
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
    /// An open that is cancelled mid-flight must release its in-flight-work count. EF's
    /// <c>ConnectionCanceledAsync</c> logger method dispatches the <b>synchronous</b>
    /// <c>ConnectionCanceled</c> interceptor hook (while the close/failure paths dispatch their
    /// asynchronous hooks), so a tracker that only overrides the asynchronous cancellation hook
    /// leaks the count and makes teardown wait out its bounded timeout.
    /// </summary>
    /// <remarks>
    /// A custom <see cref="DbConnection"/> stalls <c>OpenAsync</c> on a cancellation-aware wait
    /// instead of a network socket, so the cancellation path is deterministic and does not depend
    /// on thread-pool timing. The connection reports <c>Closed</c> as soon as its cancelled open
    /// unwinds, so disposing the context cannot throw <c>"Can't close, connection is in state
    /// Connecting"</c> and mask the assertion. EF's relational dispatch is provider-agnostic, so
    /// the SQLite provider exercises the same hooks without a real database.
    /// </remarks>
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

            // Cancel while the connection is still opening, so EF takes its cancellation path and
            // logs ConnectionCanceledAsync.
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
    /// Once closing begins, a new open must be rejected before the connection is touched, while an
    /// open that was already counted is still waited for. That linearizes the idle check against a
    /// detached operation that starts its next query after the check observed zero.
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
    /// The closing gate rejects a late EF open via the interceptor, before the underlying
    /// connection can enter <c>Connecting</c>, and leaves the tracker count at zero.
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
    /// A duplicate terminal hook for one connection must not decrement another connection's
    /// tracked open. Some EF versions dispatch both the synchronous and the asynchronous
    /// cancellation hook for a single cancelled open; without per-connection accounting the
    /// second hook consumes another in-flight connection's count and <c>WaitForIdleAsync</c>
    /// reports idle while a query is still opening.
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
    /// A connection whose <c>OpenAsync</c> blocks without any network I/O and reports
    /// <c>Closed</c> again as soon as the cancelled open unwinds, so the cancellation path and
    /// cleanup are deterministic.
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
