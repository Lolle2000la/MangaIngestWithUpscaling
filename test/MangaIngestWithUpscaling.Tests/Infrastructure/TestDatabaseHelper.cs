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
            // Register one composite connection interceptor: EF 10.0.16 drops the cancellation
            // hooks when it builds its own composite over several connection interceptors.
            IInterceptor[] composed = ComposeInterceptors(_inFlightWork, interceptors);
            Context = database.CreateContext(builder => builder.AddInterceptors(composed));
        }

        /// <summary>
        /// Creates an additional independent context against the same database (for another writer
        /// such as a background service) without racing the renderer's shared context.
        /// </summary>
        public ApplicationDbContext CreateContext() => _database.CreateContext();

        /// <summary>
        /// Creates a factory that produces short-lived contexts against the same database, for
        /// services whose constructors take an <see cref="Microsoft.EntityFrameworkCore.IDbContextFactory{TContext}" />.
        /// </summary>
        public TestDbContextFactory CreateFactory() => new(_database);

        /// <summary>Connection work currently counted by the teardown tracker.</summary>
        internal int InFlightOperations => _inFlightWork.InFlightOperations;

        /// <summary>Runs the bounded idle wait the teardown uses, without disposing the database.</summary>
        internal Task<bool> WaitForIdleAsync() => _inFlightWork.WaitForIdleAsync();

        /// <summary>True once teardown has begun and refuses new connection opens.</summary>
        internal bool IsClosing => _inFlightWork.IsClosing;

        public async ValueTask DisposeAsync()
        {
            // Refuse new opens before waiting, so a detached task cannot start one in the idle gap
            // and race the drop and context disposal below.
            _inFlightWork.BeginClosing();

            // Wait for detached component queries that outlived the renderer: disposing the context
            // while a connection is still opening throws "Can't close, connection is in state
            // Connecting" (see AGENTS.md "UI tests").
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
                // The wait expired with a connection still opening; dropping the database already
                // cut its backend, so do not fail the test on the local "Connecting" close error.
            }
        }
    }

    /// <summary>
    /// Wraps the tracker and any extra connection interceptors in one
    /// <see cref="CompositeDbConnectionInterceptor"/> and passes all other interceptors through.
    /// </summary>
    internal static IInterceptor[] ComposeInterceptors(
        SharedContextInFlightWorkTracker tracker,
        IEnumerable<IInterceptor> extra
    )
    {
        var connectionInterceptors = new List<IDbConnectionInterceptor> { tracker };
        var otherInterceptors = new List<IInterceptor>();
        foreach (IInterceptor interceptor in extra)
        {
            if (ReferenceEquals(interceptor, tracker))
            {
                continue;
            }

            if (interceptor is IDbConnectionInterceptor connectionInterceptor)
            {
                if (ImplementsOtherInterceptorInterface(connectionInterceptor))
                {
                    // The composite only forwards connection hooks; folding an interceptor that
                    // also implements another hook interface would silently drop those hooks.
                    throw new NotSupportedException(
                        $"Interceptor {interceptor.GetType().Name} implements IDbConnectionInterceptor "
                            + "together with another interceptor interface; the composite cannot forward "
                            + "the other hooks. Register the hooks on separate interceptors."
                    );
                }

                connectionInterceptors.Add(connectionInterceptor);
            }
            else
            {
                otherInterceptors.Add(interceptor);
            }
        }

        var composed = new List<IInterceptor>
        {
            new CompositeDbConnectionInterceptor(connectionInterceptors),
        };
        composed.AddRange(otherInterceptors);
        return composed.ToArray();
    }

    private static bool ImplementsOtherInterceptorInterface(IDbConnectionInterceptor interceptor)
    {
        foreach (Type implemented in interceptor.GetType().GetInterfaces())
        {
            if (
                implemented != typeof(IDbConnectionInterceptor)
                && implemented != typeof(IInterceptor)
                && typeof(IInterceptor).IsAssignableFrom(implemented)
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Tracks connection work in flight on the shared test context so teardown can wait for it
    /// before dropping the database. <see cref="BeginClosing"/> refuses new opens once teardown
    /// starts.
    /// </summary>
    /// <remarks>
    /// Both sync and async hooks are overridden because EF 10.0.16 dispatches cancellation to the
    /// synchronous <c>ConnectionCanceled</c> hook. Counting is per connection so a duplicate
    /// terminal hook cannot release another connection's open.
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
        /// Refuses new connection opens. Counted opens still finish and are waited for; an open
        /// that starts afterwards is rejected before the connection is touched.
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
                    // Refuse before EF touches the connection, so it never enters Connecting after
                    // teardown started.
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
                    // A terminal hook for an open this tracker never counted; keep other
                    // connections' counts intact.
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
        /// Waits until no connection work is in flight, or returns <c>false</c> when the bounded
        /// wait expires.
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

/// <summary>
/// Forwards every <see cref="IDbConnectionInterceptor"/> hook to an ordered list of children,
/// including the connection-canceled hooks.
/// </summary>
/// <remarks>
/// EF Core 10.0.16's own composite connection interceptor omits <c>ConnectionCanceled</c> and
/// <c>ConnectionCanceledAsync</c>; registering this single composite with EF keeps the forwarding
/// under our control.
/// </remarks>
internal sealed class CompositeDbConnectionInterceptor : DbConnectionInterceptor
{
    private readonly IDbConnectionInterceptor[] _children;

    public CompositeDbConnectionInterceptor(IEnumerable<IDbConnectionInterceptor> children)
    {
        _children = new List<IDbConnectionInterceptor>(children).ToArray();
    }

    public override InterceptionResult<DbConnection> ConnectionCreating(
        ConnectionCreatingEventData eventData,
        InterceptionResult<DbConnection> result
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = child.ConnectionCreating(eventData, result);
        }

        return result;
    }

    public override DbConnection ConnectionCreated(
        ConnectionCreatedEventData eventData,
        DbConnection result
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = child.ConnectionCreated(eventData, result);
        }

        return result;
    }

    public override InterceptionResult ConnectionOpening(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = child.ConnectionOpening(connection, eventData, result);
        }

        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = await child
                .ConnectionOpeningAsync(connection, eventData, result, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            child.ConnectionOpened(connection, eventData);
        }
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            await child
                .ConnectionOpenedAsync(connection, eventData, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public override InterceptionResult ConnectionClosing(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = child.ConnectionClosing(connection, eventData, result);
        }

        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionClosingAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = await child
                .ConnectionClosingAsync(connection, eventData, result)
                .ConfigureAwait(false);
        }

        return result;
    }

    public override void ConnectionClosed(DbConnection connection, ConnectionEndEventData eventData)
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            child.ConnectionClosed(connection, eventData);
        }
    }

    public override async Task ConnectionClosedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            await child.ConnectionClosedAsync(connection, eventData).ConfigureAwait(false);
        }
    }

    public override InterceptionResult ConnectionDisposing(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = child.ConnectionDisposing(connection, eventData, result);
        }

        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionDisposingAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            result = await child
                .ConnectionDisposingAsync(connection, eventData, result)
                .ConfigureAwait(false);
        }

        return result;
    }

    public override void ConnectionDisposed(
        DbConnection connection,
        ConnectionEndEventData eventData
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            child.ConnectionDisposed(connection, eventData);
        }
    }

    public override async Task ConnectionDisposedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            await child.ConnectionDisposedAsync(connection, eventData).ConfigureAwait(false);
        }
    }

    public override void ConnectionFailed(
        DbConnection connection,
        ConnectionErrorEventData eventData
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            child.ConnectionFailed(connection, eventData);
        }
    }

    public override async Task ConnectionFailedAsync(
        DbConnection connection,
        ConnectionErrorEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            await child
                .ConnectionFailedAsync(connection, eventData, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public override void ConnectionCanceled(
        DbConnection connection,
        ConnectionEndEventData eventData
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            child.ConnectionCanceled(connection, eventData);
        }
    }

    public override async Task ConnectionCanceledAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        foreach (IDbConnectionInterceptor child in _children)
        {
            await child
                .ConnectionCanceledAsync(connection, eventData, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
