using System;
using System.Data;
using System.Net;
using System.Net.Sockets;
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
    /// The tracker is the only connection interceptor registered here, matching
    /// <see cref="TestDatabaseHelper.TestDbContext"/>: with several connection interceptors EF
    /// wraps them in a composite, and in Microsoft.EntityFrameworkCore.Relational 10.0.16 that
    /// composite does not forward the cancellation hooks at all. A local TCP listener that
    /// accepts and never replies stalls the Npgsql open so the token can cancel it
    /// deterministically without Docker or an external network.
    /// </remarks>
    [Fact]
    public async Task CancelledAsyncOpen_ReleasesTrackedWork()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var tracker = new TestDatabaseHelper.SharedContextInFlightWorkTracker();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(
                    $"Host=127.0.0.1;Port={port};Database=test;Username=test;Password=test;"
                        + "Pooling=false;SSL Mode=Disable"
                )
                .AddInterceptors(tracker)
                .Options;
            await using var context = new ApplicationDbContext(options);

            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task openTask = context.Database.OpenConnectionAsync(openCts.Token);
            using TcpClient client = await listener
                .AcceptTcpClientAsync(ct)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, tracker.InFlightOperations);

            // Cancel the open while Npgsql is waiting for the server's authentication
            // response, so EF's OpenInternalAsync takes its cancellation path and logs
            // ConnectionCanceledAsync.
            openCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                openTask.WaitAsync(TimeSpan.FromSeconds(10), ct)
            );

            Assert.Equal(0, tracker.InFlightOperations);
            Assert.True(
                await tracker.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(1), ct),
                "WaitForIdleAsync must complete promptly once a cancelled open has released its count."
            );
        }
        finally
        {
            listener.Stop();
        }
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
}
