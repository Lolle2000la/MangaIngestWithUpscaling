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

public class ChapterProcessingServiceMutationTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ApplicationDbContext _dbContext;
    private readonly string _tempRoot;

    public ChapterProcessingServiceMutationTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _tempRoot = Directory.CreateTempSubdirectory("chapter-processing-gate-").FullName;
    }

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
    public async Task MoveUpscaledFileToLibrary_WithHeldBatch_SharesOuterBatchWithoutPublishingVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "held");
        string sourcePath = await WriteSourceAsync("held");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex index = MutationGateTestSupport.VersionedIndex([], roots);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        ChapterProcessingService service = CreateService(_dbContext, new GenericFileSystem());

        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            await Task.Run(
                    () =>
                        service.MoveUpscaledFileToLibrary(
                            sourcePath,
                            library,
                            targetRelative,
                            ct,
                            batch,
                            index
                        ),
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(File.Exists(targetPath));
            Assert.False(File.Exists(sourcePath));
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );
            Assert.True(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
            Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(library.UpscaledLibraryPath));
            Assert.True(Directory.Exists(targetDirectory));
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveUpscaledFileToLibrary_WithoutHeldBatch_SerializesOnLibraryGateAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "serializes");
        string sourcePath = await WriteSourceAsync("serializes");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        ChapterProcessingService service = CreateService(_dbContext, new GenericFileSystem());

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task moveTask;
        try
        {
            moveTask = Task.Run(
                () => service.MoveUpscaledFileToLibrary(sourcePath, library, targetRelative, ct),
                ct
            );
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath!, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(moveTask.IsCompleted);
            Assert.True(File.Exists(sourcePath));
            Assert.False(File.Exists(targetPath));
            Assert.False(Directory.Exists(targetDirectory));
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );
        }
        finally
        {
            holder.Dispose();
        }

        await moveTask.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveUpscaledFileToLibrary_WithHeldBatch_RefusesStaleAndUnversionedSnapshotsBeforeWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "stale-held");
        string sourcePath = await WriteSourceAsync("stale-held");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        ChapterProcessingService service = CreateService(_dbContext, new GenericFileSystem());

        OriginalArchiveIndex unversioned = OriginalArchiveIndex.FromEntries([]);
        long expectedAfterRefusals;
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            InvalidOperationException unversionedError =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Task.Run(
                        () =>
                            service.MoveUpscaledFileToLibrary(
                                sourcePath,
                                library,
                                targetRelative,
                                ct,
                                batch,
                                unversioned
                            ),
                        ct
                    )
                );
            Assert.Contains(
                "versioned",
                unversionedError.Message,
                StringComparison.OrdinalIgnoreCase
            );
            Assert.False(batch.MutationStarted);
            Assert.False(File.Exists(targetPath));
            Assert.False(Directory.Exists(targetDirectory));
            Assert.True(File.Exists(sourcePath));

            OriginalArchiveIndex stale = MutationGateTestSupport.VersionedIndex([], roots);
            long afterBump = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
            LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            long afterMark = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
            expectedAfterRefusals = afterMark;
            Assert.True(afterMark > afterBump);

            InvalidOperationException staleError =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Task.Run(
                        () =>
                            service.MoveUpscaledFileToLibrary(
                                sourcePath,
                                library,
                                targetRelative,
                                ct,
                                batch,
                                stale
                            ),
                        ct
                    )
                );
            Assert.Contains("stale", staleError.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(batch.MutationStarted);
            Assert.Equal(
                expectedAfterRefusals,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );
            Assert.False(File.Exists(targetPath));
            Assert.False(Directory.Exists(targetDirectory));
            Assert.True(File.Exists(sourcePath));
        }
        finally
        {
            batch.Dispose();
        }

        Assert.Equal(
            expectedAfterRefusals,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MoveUpscaledFileToLibrary_WithoutHeldBatch_RefusesStaleFreshSnapshotBeforeWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "stale-fresh");
        string sourcePath = await WriteSourceAsync("stale-fresh");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        )
        {
            Enabled = true,
        };
        // The scoped context has no interceptor: the stale bump can only be observed if the index
        // load runs on a context created by the factory.
        ChapterProcessingService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            interceptor
        );

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.Run(
                () => service.MoveUpscaledFileToLibrary(sourcePath, library, targetRelative, ct),
                ct
            )
        );

        Assert.True(interceptor.TriggerCount >= 1);
        Assert.Contains("predates", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(Directory.Exists(targetDirectory));
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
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

    private ChapterProcessingService CreateService(
        ApplicationDbContext db,
        IFileSystem fileSystem,
        IInterceptor? interceptor = null
    ) =>
        new(
            db,
            Substitute.For<IUpscalerJsonHandlingService>(),
            fileSystem,
            Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
            NullLogger<ChapterProcessingService>.Instance,
            interceptor is null
                ? new TestDbContextFactory(_database)
                : new TestDbContextFactory(_database, interceptor)
        );
}
