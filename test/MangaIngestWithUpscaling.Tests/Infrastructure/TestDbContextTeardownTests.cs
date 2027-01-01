using System.Data;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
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
}
