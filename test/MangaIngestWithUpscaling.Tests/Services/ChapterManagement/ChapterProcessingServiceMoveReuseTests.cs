using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

public class ChapterProcessingServiceMoveReuseTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("chapter-processing-reuse-")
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
    public async Task Move_NoHeldBatch_WithValidPreflightSnapshot_ReusesSnapshotWithZeroLoads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(db, "reuse-valid");
        string sourcePath = await WriteSourceAsync("reuse-valid");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex preflight = MutationGateTestSupport.VersionedIndex([], roots);
        long before = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        var interceptor = new IndexLoadCountInterceptor();
        await using ApplicationDbContext intercepted =
            MutationGateTestSupport.CreateContextWithInterceptor(_database, interceptor);
        ChapterProcessingService service = CreateService(intercepted);

        await Task.Run(
                () =>
                    service.MoveUpscaledFileToLibrary(
                        sourcePath,
                        library,
                        relative,
                        ct,
                        null,
                        preflight
                    ),
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.Equal(0, interceptor.Count);
        Assert.Equal(before + 1, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Move_NoHeldBatch_WithStaleSnapshot_ReloadsOnceAndMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(db, "reuse-stale");
        string sourcePath = await WriteSourceAsync("reuse-stale");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex stale = MutationGateTestSupport.VersionedIndex([], roots);
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        long beforeMove = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        var interceptor = new IndexLoadCountInterceptor();
        await using ApplicationDbContext intercepted =
            MutationGateTestSupport.CreateContextWithInterceptor(_database, interceptor);
        ChapterProcessingService service = CreateService(intercepted);

        await Task.Run(
                () =>
                    service.MoveUpscaledFileToLibrary(
                        sourcePath,
                        library,
                        relative,
                        ct,
                        null,
                        stale
                    ),
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(1, interceptor.Count);
        Assert.Equal(beforeMove + 1, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Move_NoHeldBatch_StaleReloadFailsClosedWithoutWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = await SeedLibraryAsync(db, "reuse-fail");
        string sourcePath = await WriteSourceAsync("reuse-fail");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, relative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex stale = MutationGateTestSupport.VersionedIndex([], roots);
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        var interceptor = new IndexLoadCountInterceptor(() =>
            LibraryArchiveMutationGate.MarkLibraryMutated(roots)
        );
        await using ApplicationDbContext intercepted =
            MutationGateTestSupport.CreateContextWithInterceptor(_database, interceptor);
        ChapterProcessingService service = CreateService(intercepted);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.Run(
                () =>
                    service.MoveUpscaledFileToLibrary(
                        sourcePath,
                        library,
                        relative,
                        ct,
                        null,
                        stale
                    ),
                ct
            )
        );

        Assert.True(interceptor.Count >= 1);
        Assert.Contains("predates", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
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

    private static ChapterProcessingService CreateService(ApplicationDbContext db) =>
        new(
            db,
            Substitute.For<IUpscalerJsonHandlingService>(),
            new GenericFileSystem(),
            Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
            NullLogger<ChapterProcessingService>.Instance
        );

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
}
