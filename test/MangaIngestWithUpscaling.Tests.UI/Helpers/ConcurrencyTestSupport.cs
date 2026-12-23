using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.UI.Helpers;

/// <summary>
/// SaveChanges interceptor that can block a save until a gate is released and counts save attempts,
/// so a test can hold a component's save in flight and prove a second click is rejected by its
/// in-flight guard.
/// </summary>
internal sealed class BlockingSaveInterceptor : SaveChangesInterceptor
{
    private int _saveCount;

    /// <summary>Runs before every async save; throw from it to simulate a save failure.</summary>
    public Func<DbContext, CancellationToken, Task>? OnSavingAsync { get; set; }

    public int SaveCount => Volatile.Read(ref _saveCount);

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        Interlocked.Increment(ref _saveCount);
        Func<DbContext, CancellationToken, Task>? handler = OnSavingAsync;
        if (handler is not null)
        {
            await handler(eventData.Context!, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }
}

/// <summary>
/// Command interceptor that throws for commands matching a predicate, so a test can fail one
/// specific write (for example the ExecuteUpdate that repoints references) and verify the
/// surrounding transaction rolls back.
/// </summary>
internal sealed class FailingCommandInterceptor : DbCommandInterceptor
{
    public Func<DbCommand, bool>? FailWhen { get; set; }

    private void Check(DbCommand command)
    {
        if (FailWhen?.Invoke(command) == true)
        {
            throw new InvalidOperationException(
                "Simulated database failure for command: " + command.CommandText
            );
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        Check(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        Check(command);
        return ValueTask.FromResult(result);
    }
}
