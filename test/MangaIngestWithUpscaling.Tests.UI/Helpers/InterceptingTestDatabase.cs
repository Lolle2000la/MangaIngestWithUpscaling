using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.UI.Helpers;

/// <summary>
/// A single-context test database whose DbContext carries an interceptor, for UI tests that need
/// to hold an EF query in flight or reject unexpected queries. Disposal mirrors
/// <see cref="TestDatabaseHelper.TestDbContext"/>: drop the database before disposing the shared
/// context, so a context left with an in-flight query cannot block PostgreSQL teardown.
/// </summary>
internal sealed class InterceptingTestDatabase : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly Action? _release;

    public ApplicationDbContext Context { get; }

    private InterceptingTestDatabase(
        TestDatabase database,
        ApplicationDbContext context,
        Action? release
    )
    {
        _database = database;
        Context = context;
        _release = release;
    }

    public static InterceptingTestDatabase Create(IInterceptor interceptor, Action? release = null)
    {
        TestDatabase database = TestDatabaseFactory.Create();

        // Create the schema with a context that has no interceptor attached, then build the shared
        // context with the interceptor so seeding and setup cannot accidentally trip its gates.
        using (database.CreateContext()) { }

        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        database.Configure(builder);
        builder.AddInterceptors(interceptor);
        return new InterceptingTestDatabase(
            database,
            new ApplicationDbContext(builder.Options),
            release
        );
    }

    public async ValueTask DisposeAsync()
    {
        _release?.Invoke();
        await _database.DisposeAsync().ConfigureAwait(false);
        await Context.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// DbCommand interceptor that can hold matching reader queries or non-query write commands until
/// a gate is released, and can throw for unexpected queries so a test fails loudly if a component
/// starts querying.
/// </summary>
internal sealed class BlockingQueryInterceptor : DbCommandInterceptor
{
    private readonly object _sync = new();
    private readonly List<QueryGate> _gates = new();
    private readonly List<string> _commands = new();
    private int _queryCount;
    private int _activeQueries;
    private int _maxConcurrentQueries;

    /// <summary>Throws on any reader query while true.</summary>
    public bool ThrowOnQuery { get; set; }

    /// <summary>Throws on reader queries matching this predicate while set.</summary>
    public Func<DbCommand, bool>? ThrowWhen { get; set; }

    public int QueryCount => Volatile.Read(ref _queryCount);

    /// <summary>
    /// Reader or non-query interceptions currently between entry and exit of their executing hook.
    /// </summary>
    public int ActiveQueries => Volatile.Read(ref _activeQueries);

    /// <summary>
    /// Highest number of reader and non-query interceptions that overlapped at the same time. It
    /// stays 1 when a serialization gate keeps the second operation from starting until the first
    /// finishes.
    /// </summary>
    public int MaxConcurrentQueries => Volatile.Read(ref _maxConcurrentQueries);

    public IReadOnlyList<string> CommandTexts
    {
        get
        {
            lock (_sync)
            {
                return _commands.ToArray();
            }
        }
    }

    public void ResetObservedQueries()
    {
        lock (_sync)
        {
            _commands.Clear();
            Interlocked.Exchange(ref _queryCount, 0);
            Interlocked.Exchange(ref _maxConcurrentQueries, 0);
        }
    }

    /// <summary>
    /// Holds the first reader query or non-query command matching <paramref name="predicate" />
    /// until the returned gate is released.
    /// </summary>
    public QueryGate Block(Func<DbCommand, bool> predicate)
    {
        var gate = new QueryGate(predicate);
        lock (_sync)
        {
            _gates.Add(gate);
        }
        return gate;
    }

    public void ReleaseAll()
    {
        lock (_sync)
        {
            foreach (QueryGate gate in _gates)
            {
                gate.Release();
            }
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        if (ThrowOnQuery || ThrowWhen?.Invoke(command) == true)
        {
            Interlocked.Increment(ref _queryCount);
            throw new InvalidOperationException(
                "Unexpected database query while a gate was configured to reject it: "
                    + command.CommandText
            );
        }

        lock (_sync)
        {
            Interlocked.Increment(ref _queryCount);
            _commands.Add(command.CommandText);
        }
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        int active = Interlocked.Increment(ref _activeQueries);
        lock (_sync)
        {
            if (active > _maxConcurrentQueries)
            {
                _maxConcurrentQueries = active;
            }
        }

        try
        {
            QueryGate? gate = Observe(command, isQuery: true);
            if (gate is not null)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _activeQueries);
        }
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        int active = Interlocked.Increment(ref _activeQueries);
        lock (_sync)
        {
            if (active > _maxConcurrentQueries)
            {
                _maxConcurrentQueries = active;
            }
        }

        try
        {
            QueryGate? gate = Observe(command, isQuery: false);
            if (gate is not null)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        finally
        {
            Interlocked.Decrement(ref _activeQueries);
        }
    }

    private QueryGate? Observe(DbCommand command, bool isQuery)
    {
        if (isQuery && (ThrowOnQuery || ThrowWhen?.Invoke(command) == true))
        {
            Interlocked.Increment(ref _queryCount);
            throw new InvalidOperationException(
                "Unexpected database query while a gate was configured to reject it: "
                    + command.CommandText
            );
        }

        lock (_sync)
        {
            if (isQuery)
            {
                Interlocked.Increment(ref _queryCount);
                _commands.Add(command.CommandText);
            }
            foreach (QueryGate gate in _gates)
            {
                if (!gate.Consumed && gate.Predicate(command))
                {
                    gate.Consumed = true;
                    return gate;
                }
            }
        }

        return null;
    }
}

internal sealed class QueryGate
{
    private readonly TaskCompletionSource<bool> _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource<bool> _released = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource<bool> _canceled = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public QueryGate(Func<DbCommand, bool> predicate)
    {
        Predicate = predicate;
    }

    public Func<DbCommand, bool> Predicate { get; }

    public bool Consumed { get; set; }

    public Task Started => _started.Task;

    /// <summary>
    /// Completes when the query waiting on this gate observes its cancellation token, proving the
    /// token was linked through to the database call rather than the wait being left dangling.
    /// </summary>
    public Task Canceled => _canceled.Task;

    public void Release() => _released.TrySetResult(true);

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _started.TrySetResult(true);
        try
        {
            await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _canceled.TrySetResult(true);
            throw;
        }
    }
}
