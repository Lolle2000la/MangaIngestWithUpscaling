using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
/// Shared deterministic helpers for library mutation-gate tests: versioned snapshots, version
/// observation and a DB interceptor that advances the mutation version after a query starts so a
/// snapshot loaded by that query becomes stale before it is validated.
/// </summary>
public static class MutationGateTestSupport
{
    public static long Version(params string?[] roots) =>
        LibraryArchiveMutationGate.GetMutationVersions(roots).Values.Sum();

    public static OriginalArchiveIndex VersionedIndex(
        IEnumerable<OriginalArchiveEntry> entries,
        params string?[] roots
    ) => OriginalArchiveIndex.FromEntries(entries, isComplete: true, libraryRoots: roots);

    public static Task WaitForGateWaiterAsync(
        string root,
        int expectedReferences = 2,
        CancellationToken cancellationToken = default
    ) =>
        LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
            root,
            expectedReferences,
            cancellationToken
        );

    public static ApplicationDbContext CreateContextWithInterceptor(
        TestDatabase database,
        IInterceptor interceptor
    )
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        database.Configure(builder);
        builder.AddInterceptors(interceptor);
        return new ApplicationDbContext(builder.Options);
    }

    /// <summary>
    ///     Invokes <paramref name="bump" /> once after the first matching SELECT query returns. A
    ///     fresh index load captures its mutation versions before running its queries, so this makes
    ///     the returned snapshot observe a changed gate version (stale).
    /// </summary>
    public sealed class LibraryVersionBumpInterceptor(
        Action bump,
        Func<DbCommand, bool>? predicate = null
    ) : DbCommandInterceptor
    {
        private int _triggered;

        public bool Enabled { get; set; }

        public int TriggerCount => Volatile.Read(ref _triggered);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            TryBump(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            TryBump(command);
            return result;
        }

        private void TryBump(DbCommand command)
        {
            if (
                !Enabled
                || (predicate is not null && !predicate(command))
                || Interlocked.Exchange(ref _triggered, 1) != 0
            )
            {
                return;
            }

            bump();
        }
    }
}
