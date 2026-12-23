using MangaIngestWithUpscaling.Services.ChapterManagement;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
/// Unit tests for the process-local per-library ingest gate: same-library callers serialize,
/// different libraries run concurrently, cancelled waiters do not hold or poison the gate, and a
/// lease cannot over-release on repeated disposal.
/// </summary>
public class LibraryIngestGateTests
{
    private static int _nextLibraryId = 1_000_000_000;

    private static int NewLibraryId() => Interlocked.Increment(ref _nextLibraryId);

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_SameLibrary_SecondWaitsUntilRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = NewLibraryId();
        using IDisposable first = await LibraryIngestGate.AcquireAsync(libraryId, ct);

        Task<IDisposable> second = LibraryIngestGate.AcquireAsync(libraryId, ct);
        await WaitUntilAsync(() => LibraryIngestGate.WaiterCountFor(libraryId) == 1, ct);
        Assert.False(second.IsCompleted);

        first.Dispose();
        using IDisposable secondLease = await second.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, LibraryIngestGate.WaiterCountFor(libraryId));

        secondLease.Dispose();
        using IDisposable third = await LibraryIngestGate
            .AcquireAsync(libraryId, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_DifferentLibraries_DoNotBlockEachOther()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int firstLibraryId = NewLibraryId();
        int secondLibraryId = NewLibraryId();
        using IDisposable first = await LibraryIngestGate.AcquireAsync(firstLibraryId, ct);

        using IDisposable second = await LibraryIngestGate
            .AcquireAsync(secondLibraryId, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(0, LibraryIngestGate.WaiterCountFor(secondLibraryId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_CancellationWhileWaiting_ThrowsWithoutPoisoningGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = NewLibraryId();
        using IDisposable first = await LibraryIngestGate.AcquireAsync(libraryId, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task<IDisposable> cancelledWaiter = LibraryIngestGate.AcquireAsync(libraryId, cts.Token);
        await WaitUntilAsync(() => LibraryIngestGate.WaiterCountFor(libraryId) == 1, ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelledWaiter.WaitAsync(TimeSpan.FromSeconds(5), ct)
        );
        Assert.Equal(0, LibraryIngestGate.WaiterCountFor(libraryId));
        Assert.False(cancelledWaiter.IsCompletedSuccessfully);

        // The cancelled waiter must not have consumed the gate: a fresh waiter still blocks until
        // the holder releases, then enters normally.
        Task<IDisposable> waiter = LibraryIngestGate.AcquireAsync(libraryId, ct);
        await WaitUntilAsync(() => LibraryIngestGate.WaiterCountFor(libraryId) == 1, ct);
        Assert.False(waiter.IsCompleted);
        first.Dispose();
        using IDisposable entered = await waiter.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lease_DisposedTwice_DoesNotReleaseAnotherHolder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId = NewLibraryId();
        IDisposable first = await LibraryIngestGate.AcquireAsync(libraryId, ct);
        first.Dispose();
        first.Dispose();

        using IDisposable second = await LibraryIngestGate
            .AcquireAsync(libraryId, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Task<IDisposable> third = LibraryIngestGate.AcquireAsync(libraryId, ct);
        await WaitUntilAsync(() => LibraryIngestGate.WaiterCountFor(libraryId) == 1, ct);
        Assert.False(third.IsCompleted);

        second.Dispose();
        using IDisposable entered = await third.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
