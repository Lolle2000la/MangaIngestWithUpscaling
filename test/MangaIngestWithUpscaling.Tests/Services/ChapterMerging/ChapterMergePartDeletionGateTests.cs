using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins that coordinator part deletion runs through the library mutation gate, reloads a fresh
///     versioned index under that gate (so a pre-epoch snapshot cannot authorize the delete), waits
///     for another library-wide mutation, and advances the mutation version while releasing the gate.
/// </summary>
public class ChapterMergePartDeletionGateTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergePartDeletionGateTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("merge-part-delete-").FullName;
        _notUpscaledRoot = Path.Combine(_root, "not-upscaled");
        _upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(_notUpscaledRoot);
        Directory.CreateDirectory(_upscaledRoot);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeletePendingUpscaledPartFiles_SerializesWithLibraryGateAndReloadsFreshIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext context = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = _upscaledRoot,
        };
        context.Libraries.Add(library);
        await context.SaveChangesAsync(ct);

        string partPath = Path.Combine(_upscaledRoot, "Test Manga", "Chapter 5.1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        await File.WriteAllBytesAsync(partPath, "merged upscaled part"u8.ToArray(), ct);
        string?[] roots = ChapterMergeMutationTestSupport.Roots(library);
        // The caller's snapshot is pre-epoch; deletion must reload under the held gate instead of
        // trusting it.
        OriginalArchiveIndex preEpoch = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        long versionBefore = LibraryArchiveMutationGate.GetMutationVersion(roots);

        ChapterMergeCoordinator coordinator = CreateCoordinator(context);
        using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            ct
        );
        MethodInfo method = typeof(ChapterMergeCoordinator).GetMethod(
            "DeletePendingUpscaledPartFilesAsync",
            BindingFlags.NonPublic | BindingFlags.Instance
        ) ?? throw new InvalidOperationException("DeletePendingUpscaledPartFilesAsync is gone");

        Task deleteTask = (Task)
            method.Invoke(
                coordinator,
                new object[]
                {
                    new List<string> { partPath },
                    library,
                    preEpoch,
                    ct,
                }
            )!;
        await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
            _notUpscaledRoot,
            expected: 2,
            ct
        );

        Assert.False(deleteTask.IsCompleted);
        Assert.True(File.Exists(partPath));

        held.Dispose();
        await deleteTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.False(File.Exists(partPath));
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            LibraryArchiveMutationGate.GetMutationVersion(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
    }

    private static ChapterMergeCoordinator CreateCoordinator(ApplicationDbContext context) =>
        new(
            context,
            Substitute.For<IChapterPartMerger>(),
            Substitute.For<IChapterMergeUpscaleTaskManager>(),
            Substitute.For<ITaskQueue>(),
            Substitute.For<IMetadataHandlingService>(),
            Substitute.For<IFileSystem>(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            Substitute.For<ILogger<ChapterMergeCoordinator>>()
        );
}
