using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
/// Convenience wrapper around <see cref="TestDatabaseFactory"/> for tests that only need a single
/// context. The backend is selected through <c>TEST_DB_PROVIDER</c>.
/// </summary>
public static class TestDatabaseHelper
{
    /// <summary>
    /// Creates a fresh, isolated database for testing and returns an asynchronously disposable
    /// wrapper around a context connected to it. The backend follows <c>TEST_DB_PROVIDER</c> (SQLite
    /// or PostgreSQL), so this is deliberately not an "in-memory" helper.
    /// </summary>
    public static TestDbContext CreateDatabase(params IInterceptor[] interceptors)
    {
        return new TestDbContext(TestDatabaseFactory.Create(), interceptors);
    }

    /// <summary>
    /// Owns a context and its underlying <see cref="TestDatabase"/>. Disposal is asynchronous
    /// because the database teardown (and the PostgreSQL container) is asynchronous; owning test
    /// classes should implement <see cref="IAsyncDisposable"/> so xUnit awaits it.
    /// </summary>
    public class TestDbContext : IAsyncDisposable
    {
        private readonly TestDatabase _database;
        private readonly SharedContextInFlightWorkTracker _inFlightWork;

        public ApplicationDbContext Context { get; }

        public TestDbContext(TestDatabase database, params IInterceptor[] interceptors)
        {
            _database = database;
            _inFlightWork = new SharedContextInFlightWorkTracker();
            // The shared context carries an in-flight-work tracker so DisposeAsync can wait for a
            // component's asynchronous database work to finish before the database is torn down.
            // Callers may attach extra interceptors (for example a query gate) on top of it.
            Context = database.CreateContext(builder =>
            {
                builder.AddInterceptors(_inFlightWork);
                if (interceptors.Length > 0)
                {
                    builder.AddInterceptors(interceptors);
                }
            });
        }

        /// <summary>
        /// Creates an additional independent context against the same database. Use this when a test
        /// needs to simulate another writer (for example a background service) without racing the
        /// component-scoped context that the renderer shares.
        /// </summary>
        public ApplicationDbContext CreateContext() => _database.CreateContext();

        /// <summary>
        /// Creates a factory that produces short-lived contexts against the same database, for
        /// services whose constructors take an <see cref="Microsoft.EntityFrameworkCore.IDbContextFactory{TContext}" />.
        /// </summary>
        public TestDbContextFactory CreateFactory() => new(_database);

        /// <summary>
        /// Connection work currently counted by the teardown tracker. Exposed so tests can assert
        /// that a failed or cancelled open released its count.
        /// </summary>
        internal int InFlightOperations => _inFlightWork.InFlightOperations;

        /// <summary>Runs the bounded idle wait the teardown uses, without disposing the database.</summary>
        internal Task<bool> WaitForIdleAsync() => _inFlightWork.WaitForIdleAsync();

        /// <summary>True once teardown has begun and refuses new connection opens.</summary>
        internal bool IsClosing => _inFlightWork.IsClosing;

        public async ValueTask DisposeAsync()
        {
            // Close the tracker to new opens first. A detached task can reach its next query in the
            // gap where the tracker observes idle (between two queries of the same operation, or
            // after the renderer is disposed without awaiting its lifecycle): that open would then
            // race the drop and context disposal below. Marking the tracker closing before the
            // wait linearizes "in-flight and awaited" against "late and rejected": every counted
            // open still finishes and is waited for, while any later open is refused by the
            // interceptor before a connection enters Connecting. Components also cancel their
            // detached work on Dispose, so the rejected path is a safety net.
            _inFlightWork.BeginClosing();

            // Wait for any asynchronous database work the renderer started to finish before the
            // database is torn down. Components now cancel their detached work on Dispose, so the
            // wait normally observes no in-flight connection at all; it stays as a safety net for
            // any detached query that still outlived its component. A bUnit test can finish while
            // such work is still opening or using the shared context's connection. Dropping the
            // database and disposing the context then races that work: PostgreSQL teardown can
            // hang on the in-flight reader, and disposing the context while its connection is
            // still opening throws "Can't close, connection is in state Connecting" (see AGENTS.md
            // "UI tests").
            bool idle = await _inFlightWork.WaitForIdleAsync().ConfigureAwait(false);

            // Drop the database before disposing the context. Dropping it terminates the context's
            // backend connection, so the context disposal cannot block waiting for a query that the
            // bUnit renderer left in flight. On PostgreSQL that wait hangs the whole run (see
            // AGENTS.md "UI tests"); on SQLite it is local and synchronous, so it never showed.
            await _database.DisposeAsync().ConfigureAwait(false);
            try
            {
                await Context.DisposeAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
                when (!idle && exception.Message.Contains("Connecting", StringComparison.Ordinal))
            {
                // The bounded idle wait expired with a connection still opening. Dropping the
                // database above already terminated its backend connection; the local connection
                // can still report "Connecting", which makes EF's close throw. Do not fail the
                // test in teardown for a tracking gap that the wait could not resolve.
            }
        }
    }

    /// <summary>
    /// Tracks asynchronous EF work in flight on the shared circuit context so test teardown can wait
    /// for it. BUnit disposes the renderer without awaiting the component's unawaited database work,
    /// and an open that is still in progress when the context is disposed makes Npgsql throw
    /// "Can't close, connection is in state Connecting". The tracker counts connection opens and
    /// releases on the terminal connection hooks, so <see cref="WaitForIdleAsync"/> returns once the
    /// shared context has no connection work outstanding. <see cref="BeginClosing"/> closes the
    /// tracker to new opens at the start of teardown so an open cannot start after the idle check
    /// (the gap between two queries of a detached operation) and race the context disposal.
    /// </summary>
    /// <remarks>
    /// Both the synchronous and the asynchronous connection hooks are overridden, because EF's
    /// dispatch is not symmetric: <c>RelationalConnectionDiagnosticsLogger.ConnectionCanceledAsync</c>
    /// calls the synchronous <c>ConnectionCanceled</c> interceptor hook, while
    /// <c>ConnectionClosedAsync</c> and <c>ConnectionFailedAsync</c> call their asynchronous hooks
    /// (verified against Microsoft.EntityFrameworkCore.Relational 10.0.16). An open cancelled
    /// mid-flight therefore only ever reached the synchronous hook; overriding only the
    /// asynchronous pair leaked the count and made teardown burn the full bounded wait.
    /// This relies on the tracker being the only <see cref="DbConnectionInterceptor"/> registered
    /// on the context: with several, EF wraps them in a composite interceptor that in
    /// Microsoft.EntityFrameworkCore.Relational 10.0.16 does not forward the cancellation hooks at
    /// all (the test helper registers only this tracker; other test interceptors are command
    /// interceptors or the UI helper's own database). The count is kept per connection so an extra
    /// terminal hook on one connection (for example a path that dispatches both the synchronous and
    /// the asynchronous cancellation hook) cannot decrement the count of another connection's
    /// in-flight open.
    /// </remarks>
    internal sealed class SharedContextInFlightWorkTracker : DbConnectionInterceptor
    {
        private const int IdleWaitTimeoutMilliseconds = 5_000;

        private readonly object _sync = new();
        private readonly Dictionary<DbConnection, int> _inFlightByConnection = new(
            ReferenceEqualityComparer.Instance
        );
        private int _inFlightOperations;
        private bool _closing;
        private TaskCompletionSource? _idle;

        public int InFlightOperations
        {
            get
            {
                lock (_sync)
                {
                    return _inFlightOperations;
                }
            }
        }

        public override InterceptionResult ConnectionOpening(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            Track(connection);
            return base.ConnectionOpening(connection, eventData, result);
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            Track(connection);
            return base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
        }

        public override void ConnectionClosed(
            DbConnection connection,
            ConnectionEndEventData eventData
        )
        {
            Release(connection);
            base.ConnectionClosed(connection, eventData);
        }

        public override Task ConnectionClosedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData
        )
        {
            Release(connection);
            return base.ConnectionClosedAsync(connection, eventData);
        }

        public override void ConnectionFailed(
            DbConnection connection,
            ConnectionErrorEventData eventData
        )
        {
            Release(connection);
            base.ConnectionFailed(connection, eventData);
        }

        public override Task ConnectionFailedAsync(
            DbConnection connection,
            ConnectionErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Release(connection);
            return base.ConnectionFailedAsync(connection, eventData, cancellationToken);
        }

        public override void ConnectionCanceled(
            DbConnection connection,
            ConnectionEndEventData eventData
        )
        {
            Release(connection);
            base.ConnectionCanceled(connection, eventData);
        }

        public override Task ConnectionCanceledAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Release(connection);
            return base.ConnectionCanceledAsync(connection, eventData, cancellationToken);
        }

        /// <summary>True once teardown has refused new connection opens.</summary>
        internal bool IsClosing
        {
            get
            {
                lock (_sync)
                {
                    return _closing;
                }
            }
        }

        /// <summary>
        /// Stops accepting new connection opens. Counted opens still finish and are waited for by
        /// <see cref="WaitForIdleAsync"/>; an open that starts afterwards is rejected before the
        /// underlying connection is touched.
        /// </summary>
        internal void BeginClosing()
        {
            lock (_sync)
            {
                _closing = true;
            }
        }

        private void Track(DbConnection connection)
        {
            lock (_sync)
            {
                if (_closing)
                {
                    // Reject before EF touches the connection, so it never enters Connecting after
                    // teardown started. The exception is the standard cancellation signal and
                    // matches the cancellation paths the tracker already expects.
                    throw new OperationCanceledException(
                        "The shared test context is shutting down; no new database connection work "
                            + "may start."
                    );
                }

                _inFlightByConnection.TryGetValue(connection, out int count);
                _inFlightByConnection[connection] = count + 1;
                _inFlightOperations++;
                // Nothing is awaited yet: a fresh signal lets the next WaitForIdleAsync wait for
                // this operation without polling.
                _idle ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
            }
        }

        private void Release(DbConnection connection)
        {
            lock (_sync)
            {
                if (!_inFlightByConnection.TryGetValue(connection, out int count) || count == 0)
                {
                    // A terminal hook for an open this tracker never counted (for example a
                    // synchronous open that completed before counting, or a duplicate hook for
                    // the same open): keep the other connections' counts intact.
                    return;
                }

                if (count == 1)
                {
                    _inFlightByConnection.Remove(connection);
                }
                else
                {
                    _inFlightByConnection[connection] = count - 1;
                }

                _inFlightOperations--;
                if (_inFlightOperations == 0)
                {
                    _idle?.TrySetResult();
                    _idle = null;
                }
            }
        }

        /// <summary>
        /// Waits until the shared context has no connection work in flight. Returns <c>false</c>
        /// when the bounded wait expires (a tracking gap); the caller then proceeds with the
        /// normal best-effort teardown instead of stalling the whole test run.
        /// </summary>
        public async Task<bool> WaitForIdleAsync()
        {
            Task idleTask;
            lock (_sync)
            {
                if (_inFlightOperations == 0)
                {
                    return true;
                }

                idleTask = (
                    _idle ??= new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    )
                ).Task;
            }

            try
            {
                await idleTask
                    .WaitAsync(TimeSpan.FromMilliseconds(IdleWaitTimeoutMilliseconds))
                    .ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }
}
