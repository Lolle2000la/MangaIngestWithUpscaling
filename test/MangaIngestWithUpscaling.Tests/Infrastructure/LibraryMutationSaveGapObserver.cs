using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.Infrastructure;

/// <summary>
///     Captures a real <see cref="OriginalArchiveIndex" /> load in the gap between a committed
///     <c>SaveChangesAsync</c> and the production code's mutation-version publication. The load runs
///     on its own context against the real test database, so the snapshot is a genuine live load
///     of the committed rows rather than a constructed fake.
/// </summary>
public sealed class LibrarySaveGapObserver : SaveChangesInterceptor
{
    private readonly TestDatabase _database;
    private readonly Func<Library> _library;

    public LibrarySaveGapObserver(TestDatabase database, Func<Library> library)
    {
        _database = database;
        _library = library;
    }

    public bool Enabled { get; set; } = true;

    public List<OriginalArchiveIndex> Snapshots { get; } = [];

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        await CaptureAsync(cancellationToken);
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        CaptureAsync(CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    private async Task CaptureAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return;
        }

        Library library = _library();
        await using ApplicationDbContext loader = await _database.CreateContextAsync(
            cancellationToken
        );
        Library? persisted = await loader
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == library.Id, cancellationToken);
        OriginalArchiveIndex snapshot = await OriginalArchiveIndex.LoadForLibraryAsync(
            loader,
            persisted ?? library,
            cancellationToken
        );
        Snapshots.Add(snapshot);
    }
}

/// <summary>
///     Captures a real <see cref="OriginalArchiveIndex" /> load immediately after an explicit
///     database transaction commits and before the production code publishes its mutation version.
/// </summary>
public sealed class LibraryTransactionGapObserver : DbTransactionInterceptor
{
    private readonly TestDatabase _database;
    private readonly Func<Library> _library;

    public LibraryTransactionGapObserver(TestDatabase database, Func<Library> library)
    {
        _database = database;
        _library = library;
    }

    public List<OriginalArchiveIndex> Snapshots { get; } = [];

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        Library library = _library();
        await using ApplicationDbContext loader = await _database.CreateContextAsync(
            cancellationToken
        );
        Library? persisted = await loader
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == library.Id, cancellationToken);
        OriginalArchiveIndex snapshot = await OriginalArchiveIndex.LoadForLibraryAsync(
            loader,
            persisted ?? library,
            cancellationToken
        );
        Snapshots.Add(snapshot);
    }
}

internal static class GraphVersionAssertions
{
    public static async Task AssertFreshIndexConsistentAsync(
        TestDatabase database,
        Library library,
        Func<OriginalArchiveIndex, bool> expected,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext loader = await database.CreateContextAsync(
            cancellationToken
        );
        Library persisted = await loader
            .Libraries.AsNoTracking()
            .FirstAsync(l => l.Id == library.Id, cancellationToken);
        OriginalArchiveIndex fresh = await OriginalArchiveIndex.LoadForLibraryAsync(
            loader,
            persisted,
            cancellationToken
        );
        Assert.True(fresh.IsComplete, fresh.FailureReason);
        Assert.Null(fresh.GetMutationStaleReason());
        Assert.True(
            !LibraryArchiveMutationGate.HasMutationVersionChanged(fresh.LibraryMutationVersions)
        );
        Assert.True(expected(fresh));
        Assert.False(
            LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath),
            "the library gate must be released after the flow"
        );
    }

    public static void AssertSnapshotStale(OriginalArchiveIndex snapshot, string protectedPath)
    {
        Assert.NotNull(snapshot.GetMutationStaleReason());
        Assert.NotNull(snapshot.GetMutationStaleReason());
        Assert.Equal(
            ArchiveMutationDecision.Refuse,
            snapshot
                .Evaluate(
                    protectedPath,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
                )
                .Action
        );
    }
}
