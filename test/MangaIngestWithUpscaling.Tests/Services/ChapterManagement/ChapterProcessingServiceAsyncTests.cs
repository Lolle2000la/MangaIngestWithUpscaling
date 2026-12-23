using System.Collections.Concurrent;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

public class ChapterProcessingServiceAsyncTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("chapter-processing-async-")
        .FullName;

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveAsync_NoHeldBatch_WithValidPreflightSnapshot_ReusesWithoutFactoryOrScopedContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(seed, "async-reuse-valid");
        string sourcePath = await WriteSourceAsync("async-reuse-valid");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex preflight = MutationGateTestSupport.VersionedIndex([], roots);
        long before = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        var interceptor = new IndexLoadCountInterceptor();
        var factory = new TestDbContextFactory(_database, interceptor);
        await using ApplicationDbContext observer = await _database.CreateContextAsync(ct);
        ChapterProcessingService service = CreateService(
            observer,
            new GenericFileSystem(),
            factory
        );

        await service.MoveUpscaledFileToLibraryAsync(
            sourcePath,
            library,
            relative,
            ct,
            heldLibraryMutationBatch: null,
            protectedOriginals: preflight
        );

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.Equal(0, interceptor.Count);
        Assert.Equal(0, factory.CreatedCount);
        Assert.Empty(observer.ChangeTracker.Entries());
        Assert.Equal(before + 1, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveAsync_NoHeldBatch_WithStaleSnapshot_ReloadsThroughFactoryContextAndMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(seed, "async-reuse-stale");
        string sourcePath = await WriteSourceAsync("async-reuse-stale");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex stale = MutationGateTestSupport.VersionedIndex([], roots);
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        long beforeMove = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        var interceptor = new IndexLoadCountInterceptor();
        var factory = new TestDbContextFactory(_database, interceptor);
        await using ApplicationDbContext observer = await _database.CreateContextAsync(ct);
        ChapterProcessingService service = CreateService(
            observer,
            new GenericFileSystem(),
            factory
        );

        await service.MoveUpscaledFileToLibraryAsync(
            sourcePath,
            library,
            relative,
            ct,
            heldLibraryMutationBatch: null,
            protectedOriginals: stale
        );

        Assert.True(File.Exists(targetPath));
        Assert.Equal(1, interceptor.Count);
        Assert.True(factory.CreatedCount >= 1);
        Assert.Empty(observer.ChangeTracker.Entries());
        Assert.Equal(beforeMove + 1, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveAsync_NoHeldBatch_WithStaleReload_FailsClosedWithSameReasonAndReleasesGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(seed, "async-reuse-fail");
        string sourcePath = await WriteSourceAsync("async-reuse-fail");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex stale = MutationGateTestSupport.VersionedIndex([], roots);
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        var interceptor = new IndexLoadCountInterceptor(() =>
            LibraryArchiveMutationGate.MarkLibraryMutated(roots)
        );
        var factory = new TestDbContextFactory(_database, interceptor);
        await using ApplicationDbContext observer = await _database.CreateContextAsync(ct);
        ChapterProcessingService service = CreateService(
            observer,
            new GenericFileSystem(),
            factory
        );

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.MoveUpscaledFileToLibraryAsync(
                sourcePath,
                library,
                relative,
                ct,
                heldLibraryMutationBatch: null,
                protectedOriginals: stale
            )
        );

        Assert.True(interceptor.Count >= 1);
        Assert.Contains("predates", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(observer.ChangeTracker.Entries());
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveAsync_HeldBatch_UnderOuterGateAndPermit_DoesNotDeadlockOrPublish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(seed, "async-held");
        string sourcePath = await WriteSourceAsync("async-held");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex index = MutationGateTestSupport.VersionedIndex([], roots);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        var factory = new TestDbContextFactory(_database);
        ChapterProcessingService service = CreateService(seed, new GenericFileSystem(), factory);

        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            using (
                IDisposable outerGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                    [sourcePath, targetPath],
                    ct
                )
            )
            using (
                IDisposable outerPermit = ArchiveMutationPermit.CreateScope([
                    sourcePath,
                    targetPath,
                ])
            )
            {
                await service
                    .MoveUpscaledFileToLibraryAsync(sourcePath, library, relative, ct, batch, index)
                    .WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.True(File.Exists(targetPath));
                Assert.False(File.Exists(sourcePath));
                Assert.True(batch.MutationStarted);
                Assert.False(batch.MutationVersionPublished);
                Assert.Equal(
                    beforeUpscaled,
                    MutationGateTestSupport.Version(library.UpscaledLibraryPath)
                );
                Assert.Equal(0, factory.CreatedCount);
            }
        }
        finally
        {
            batch.Dispose();
        }

        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(ChapterArchiveWriteGate.IsTracked(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveAsync_NoHeldBatch_FromSingleThreadedSynchronizationContext_ReturnsBeforeGateRelease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(seed, "async-sync-context");
        string sourcePath = await WriteSourceAsync("async-sync-context");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        var factory = new TestDbContextFactory(_database);
        ChapterProcessingService service = CreateService(seed, new GenericFileSystem(), factory);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        var invoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var thread = new Thread(() =>
        {
            var syncContext = new PumpingSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                Task moveTask = service.MoveUpscaledFileToLibraryAsync(
                    sourcePath,
                    library,
                    relative,
                    ct
                );
                invoked.TrySetResult();
                while (!moveTask.IsCompleted)
                {
                    while (syncContext.PumpOne()) { }
                    Thread.Sleep(1);
                }

                moveTask.GetAwaiter().GetResult();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        try
        {
            // The async overload must return its task without blocking on the library gate, even
            // when invoked from a single-threaded synchronization context.
            await invoked.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(completion.Task.IsCompleted);
        }
        finally
        {
            holder.Dispose();
        }

        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveSync_NoHeldBatch_WithoutFactory_FailsClosedWithoutTouchingScopedContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        Library library;
        string sourcePath;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            library = await SeedLibraryAsync(seed, "sync-no-factory");
            sourcePath = await WriteSourceAsync("sync-no-factory");
        }

        // A disposed scoped context would throw ObjectDisposedException if the move path touched it.
        ApplicationDbContext disposedScoped = _database.CreateContext();
        disposedScoped.Dispose();
        ChapterProcessingService service = new(
            disposedScoped,
            Substitute.For<IUpscalerJsonHandlingService>(),
            new GenericFileSystem(),
            Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
            NullLogger<ChapterProcessingService>.Instance,
            dbContextFactory: null
        );
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
            service.MoveUpscaledFileToLibrary(sourcePath, library, relative, ct)
        );

        Assert.Contains("IDbContextFactory", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveAsync_NoHeldBatch_CancelDuringMove_PropagatesWithoutErrorLog()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(seed, "async-cancel");
        string sourcePath = await WriteSourceAsync("async-cancel");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var logger = new CapturingLogger<ChapterProcessingService>();
        var fileSystem = new CancelingMoveFileSystem(cancellation);
        ChapterProcessingService service = new(
            seed,
            Substitute.For<IUpscalerJsonHandlingService>(),
            fileSystem,
            Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
            logger,
            new TestDbContextFactory(_database)
        );

        OperationCanceledException exception =
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.MoveUpscaledFileToLibraryAsync(
                    sourcePath,
                    library,
                    relative,
                    cancellation.Token
                )
            );

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(1, fileSystem.MoveAttempts);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath!));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath!));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AcquireAsync_UnversionedSnapshot_ThrowsVersionedRefusalAndReleasesGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempRoot, "acquire-unversioned");
        Directory.CreateDirectory(root);
        OriginalArchiveIndex unversioned = OriginalArchiveIndex.FromEntries([]);
        long before = MutationGateTestSupport.Version([root]);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LibraryMutationSession.AcquireAsync(
                [root],
                snapshot: unversioned,
                freshOriginalsLoader: null,
                NullLogger.Instance,
                ct,
                reuseValidatedSnapshot: true
            )
        );

        Assert.Contains("versioned", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    private async Task<Library> SeedLibraryAsync(ApplicationDbContext db, string name)
    {
        string notUpscaledRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        var library = new Library
        {
            Name = name,
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return library;
    }

    private async Task<string> WriteSourceAsync(string name)
    {
        string sourcePath = Path.Combine(_tempRoot, name, "ingest", "Chapter 1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(
            sourcePath,
            "upscaled-source-bytes",
            TestContext.Current.CancellationToken
        );
        return sourcePath;
    }

    private static ChapterProcessingService CreateService(
        ApplicationDbContext db,
        IFileSystem fileSystem,
        IDbContextFactory<ApplicationDbContext> factory
    ) =>
        new(
            db,
            Substitute.For<IUpscalerJsonHandlingService>(),
            fileSystem,
            Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
            NullLogger<ChapterProcessingService>.Instance,
            factory
        );

    private sealed class PumpingSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue =
            new();

        public override void Post(SendOrPostCallback d, object? state) =>
            _queue.Enqueue((d, state));

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new NotSupportedException();

        public bool PumpOne() =>
            _queue.TryDequeue(out (SendOrPostCallback Callback, object? State) item) && Pump(item);

        private static bool Pump((SendOrPostCallback Callback, object? State) item)
        {
            item.Callback(item.State);
            return true;
        }
    }

    private sealed class IndexLoadCountInterceptor(Action? onFirstQueryReturned = null)
        : DbCommandInterceptor
    {
        private int _count;
        private int _bumped;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIndexLoad(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            CountIndexLoad(command);
            return result;
        }

        private void CountIndexLoad(DbCommand command)
        {
            string text = command.CommandText;
            if (
                text.AsSpan().TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("JOIN \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("\"LibraryId\"", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _count);
                if (onFirstQueryReturned is not null && Interlocked.Exchange(ref _bumped, 1) == 0)
                {
                    onFirstQueryReturned();
                }
            }
        }
    }

    private sealed class CancelingMoveFileSystem(CancellationTokenSource cancellation) : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public int MoveAttempts { get; private set; }

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            MoveAttempts++;
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _sync = new();
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_sync)
            {
                _entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }
}
