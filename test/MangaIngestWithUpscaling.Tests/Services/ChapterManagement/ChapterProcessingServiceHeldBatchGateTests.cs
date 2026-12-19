using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
/// The held-batch overload of <see cref="IChapterProcessingService.MoveUpscaledFileToLibrary" />
/// must serialize on the chapter archive write gate itself, without deadlocking a caller (like the
/// integrity checker) that already holds the real chapter gate plus a covering mutation permit.
/// </summary>
public class ChapterProcessingServiceHeldBatchGateTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ApplicationDbContext _dbContext;
    private readonly string _tempRoot;

    public ChapterProcessingServiceHeldBatchGateTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _tempRoot = Directory.CreateTempSubdirectory("chapter-processing-held-gate-").FullName;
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
    public async Task HeldBatch_WithOuterChapterGateAndPermit_DoesNotDeadlockAndMovesFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "lic-like");
        string sourcePath = await WriteSourceAsync("lic-like");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex index = MutationGateTestSupport.VersionedIndex([], roots);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        ChapterProcessingService service = CreateService(_dbContext, new GenericFileSystem());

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
                Assert.True(ChapterArchiveWriteGate.IsTracked(targetPath));
            }

            Assert.False(ChapterArchiveWriteGate.IsTracked(targetPath));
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
    public async Task HeldBatch_WithoutOuterChapterGate_WaitsForConcurrentChapterWriter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync(_dbContext, "concurrent-writer");
        string sourcePath = await WriteSourceAsync("concurrent-writer");
        string targetRelative = Path.Combine("Series", "Chapter 1.cbz");
        string targetPath = Path.Combine(library.UpscaledLibraryPath!, targetRelative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        OriginalArchiveIndex index = MutationGateTestSupport.VersionedIndex([], roots);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        ChapterProcessingService service = CreateService(_dbContext, new GenericFileSystem());

        using IDisposable blocker = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [sourcePath, targetPath],
            ct
        );
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task moveTask = Task.Run(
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
        );
        try
        {
            await WaitForChapterGateWaiterAsync(
                sourcePath,
                targetPath,
                expectedReferences: 2,
                moveTask,
                ct
            );
            Assert.False(moveTask.IsCompleted);
            Assert.True(File.Exists(sourcePath));
            Assert.False(File.Exists(targetPath));
            Assert.False(batch.MutationStarted);
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );
        }
        finally
        {
            blocker.Dispose();
        }

        await moveTask.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(batch.MutationStarted);
        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));

        batch.Dispose();
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(ChapterArchiveWriteGate.IsTracked(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    private static async Task WaitForChapterGateWaiterAsync(
        string sourcePath,
        string targetPath,
        int expectedReferences,
        Task moveTask,
        CancellationToken cancellationToken
    )
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        int MaximumReferences() =>
            Math.Max(
                ChapterArchiveWriteGate.ReferencesFor(sourcePath),
                ChapterArchiveWriteGate.ReferencesFor(targetPath)
            );
        while (MaximumReferences() < expectedReferences)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"Timed out waiting for {expectedReferences} chapter gate references on '{sourcePath}'/'{targetPath}' "
                        + $"(task status: {moveTask.Status}, exception: {moveTask.Exception}, "
                        + $"references: {MaximumReferences()})."
                );
            }

            await Task.Delay(10, cancellationToken);
        }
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
        IFileSystem fileSystem
    ) =>
        new(
            db,
            Substitute.For<IUpscalerJsonHandlingService>(),
            fileSystem,
            Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
            NullLogger<ChapterProcessingService>.Instance
        );
}
