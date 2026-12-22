using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

public class ReconcileCommittedUpscaledOutputReuseTests : IDisposable
{
    private readonly string _tempDir = Directory
        .CreateTempSubdirectory("reconcile-reuse-")
        .FullName;
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly IMetadataHandlingService _metadataHandling =
        Substitute.For<IMetadataHandlingService>();

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Reconcile_NoHeldBatch_ReusesValidSuppliedSnapshotWithoutLoading()
    {
        (Chapter chapter, string committedPath, string[] roots) = CreateSetup();
        OriginalArchiveIndex supplied = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        int loads = 0;

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                protectedOriginals: supplied,
                reloadProtectedOriginalsAsync: _ =>
                {
                    Interlocked.Increment(ref loads);
                    return Task.FromResult(VersionedOriginalArchiveIndexTestHelper.Create(chapter));
                }
            );

        Assert.True(result.IsSatisfied, result.Reason);
        Assert.Equal(0, loads);
        Assert.NotNull(supplied);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Reconcile_NoHeldBatch_StaleSnapshotReloadsOnce()
    {
        (Chapter chapter, string committedPath, string[] roots) = CreateSetup();
        OriginalArchiveIndex stale = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);

        int loads = 0;
        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                protectedOriginals: stale,
                reloadProtectedOriginalsAsync: _ =>
                {
                    Interlocked.Increment(ref loads);
                    return Task.FromResult(VersionedOriginalArchiveIndexTestHelper.Create(chapter));
                }
            );

        Assert.True(result.IsSatisfied, result.Reason);
        Assert.Equal(1, loads);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Reconcile_NoHeldBatch_UncoveredSnapshotReloadsOnce()
    {
        (Chapter chapter, string committedPath, string[] roots) = CreateSetup();
        OriginalArchiveIndex uncovered = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(chapter.Id, Path.Combine(roots[0]!, chapter.RelativePath))],
            isComplete: true,
            libraryRoots: [roots[0]]
        );
        int loads = 0;

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                protectedOriginals: uncovered,
                reloadProtectedOriginalsAsync: _ =>
                {
                    Interlocked.Increment(ref loads);
                    return Task.FromResult(VersionedOriginalArchiveIndexTestHelper.Create(chapter));
                }
            );

        Assert.True(result.IsSatisfied, result.Reason);
        Assert.Equal(1, loads);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Reconcile_NoHeldBatch_LoaderReturningIncompleteFailsClosed()
    {
        (Chapter chapter, string committedPath, string[] roots) = CreateSetup();
        OriginalArchiveIndex stale = VersionedOriginalArchiveIndexTestHelper.Create(chapter);
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        int loads = 0;

        UpscaledFileReconciliationResult result =
            await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                new GenericFileSystem(),
                _metadataHandling,
                _logger,
                chapter,
                committedPath,
                _ => Task.CompletedTask,
                TestContext.Current.CancellationToken,
                protectedOriginals: stale,
                reloadProtectedOriginalsAsync: _ =>
                {
                    Interlocked.Increment(ref loads);
                    return Task.FromResult(
                        OriginalArchiveIndex.FromEntries(
                            [],
                            isComplete: false,
                            failureReason: "loader returned incomplete",
                            libraryRoots: roots
                        )
                    );
                }
            );

        Assert.False(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.Equal(1, loads);
        Assert.True(File.Exists(committedPath));
    }

    private (Chapter Chapter, string CommittedPath, string[] Roots) CreateSetup()
    {
        string notUpscaledRoot = Path.Combine(_tempDir, "not_upscaled");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string relativePath = Path.Combine("Series", "chapter.cbz");
        string committedPath = Path.Combine(upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(committedPath)!);
        File.WriteAllText(committedPath, "out");
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var chapter = new Chapter
        {
            Id = 21,
            FileName = "chapter.cbz",
            RelativePath = relativePath,
            Manga = new Manga { PrimaryTitle = "Series", Library = library },
        };
        _metadataHandling
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Series", null, null)));
        return (chapter, committedPath, [notUpscaledRoot, upscaledRoot]);
    }
}
