using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins that the chapter-merge coordinator publishes a library mutation version after its
///     database save commits, so a snapshot loaded between the commit and the version bump is
///     stale and cannot authorize a later destructive boundary against the rewritten rows.
/// </summary>
public class ChapterMergeCoordinatorGraphSaveTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempRoot;
    private readonly string _libraryRoot;

    public ChapterMergeCoordinatorGraphSaveTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("merge-graph-save-").FullName;
        _libraryRoot = Path.Combine(_tempRoot, "not-upscaled");
        Directory.CreateDirectory(_libraryRoot);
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
    public async Task MergeChapters_WhileLoaderLoadsAfterDatabaseCommit_InvalidatesCapturedSnapshotAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library
        {
            Name = "Merge Library",
            NotUpscaledLibraryPath = _libraryRoot,
            UpscaledLibraryPath = null,
        };
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var first = new Chapter
        {
            FileName = "Chapter 1.1.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 1.1.cbz"),
            Manga = manga,
        };
        var second = new Chapter
        {
            FileName = "Chapter 1.2.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 1.2.cbz"),
            Manga = manga,
        };
        manga.Chapters.Add(first);
        manga.Chapters.Add(second);

        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string firstPath = Path.Combine(_libraryRoot, first.RelativePath);
        string secondPath = Path.Combine(_libraryRoot, second.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(firstPath)!);
        CreateValidCbz(firstPath, "0001.png");
        CreateValidCbz(secondPath, "0001.png");
        string mergedRelative = ChapterArchivePath.RelativeKeepingFileName(
            "Test Manga",
            "Chapter 1.cbz"
        );
        string mergedPath = Path.Combine(_libraryRoot, mergedRelative);

        var observer = new LibrarySaveGapObserver(_database, () => library);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            observer
        );
        Library trackedLibrary = await db.Libraries.FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        List<Chapter> trackedChapters = trackedManga.Chapters.OrderBy(c => c.FileName).ToList();
        trackedChapters[0].Manga = trackedManga;
        trackedChapters[1].Manga = trackedManga;

        FoundChapter mergedFound = new(
            "Chapter 1.cbz",
            mergedRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Manga", "Chapter 1", "1")
        );
        MergeInfo mergeInfo = new(
            mergedFound,
            [
                new OriginalChapterPart { FileName = "Chapter 1.1.cbz", ChapterNumber = "1.1" },
                new OriginalChapterPart { FileName = "Chapter 1.2.cbz", ChapterNumber = "1.2" },
            ],
            "1"
        );
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        chapterPartMerger
            .ProcessExistingChapterPartsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<HashSet<int>>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Dictionary<string, List<string>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new ChapterMergeResult([mergedFound], [mergeInfo])));
        var upscaleManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscaleManager
            .CheckUpscaleCompatibilityForMergeAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new UpscaleCompatibilityResult(true)));
        upscaleManager
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        var coordinator = new ChapterMergeCoordinator(
            db,
            chapterPartMerger,
            upscaleManager,
            Substitute.For<ITaskQueue>(),
            Substitute.For<IMetadataHandlingService>(),
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            Substitute.For<ILogger<ChapterMergeCoordinator>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionBefore = MutationGateTestSupport.Version(_libraryRoot);

        await coordinator
            .MergeChaptersAsync(trackedChapters, trackedLibrary, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Chapter trackedPrimary = trackedChapters[0];
        Assert.Equal("Chapter 1.cbz", trackedPrimary.FileName);
        Assert.Equal(mergedRelative, trackedPrimary.RelativePath);
        Assert.Equal(1, await db.Chapters.AsNoTracking().CountAsync(ct));
        OriginalArchiveIndex gapSnapshot = Assert.Single(observer.Snapshots);
        Assert.Contains(gapSnapshot.Entries, entry =>
            entry.ChapterId == trackedPrimary.Id
            && string.Equals(
                Path.GetFullPath(entry.Path),
                Path.GetFullPath(mergedPath),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            )
        );
        GraphVersionAssertions.AssertSnapshotStale(gapSnapshot, mergedPath);
        Assert.True(MutationGateTestSupport.Version(_libraryRoot) > versionBefore);
        await GraphVersionAssertions.AssertFreshIndexConsistentAsync(
            _database,
            trackedLibrary,
            fresh =>
                fresh.Entries.Any(entry =>
                    entry.ChapterId == trackedPrimary.Id
                    && string.Equals(
                        Path.GetFullPath(entry.Path),
                        Path.GetFullPath(mergedPath),
                        OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal
                    )
                ),
            ct
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChapters_TrackedChapterRowDeletedByMergerSubstitute_SaveGuardRejectsBeforeSaveAndPreservesInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var library = new Library
        {
            Name = "Merge Library",
            NotUpscaledLibraryPath = _libraryRoot,
            UpscaledLibraryPath = null,
        };
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var first = new Chapter
        {
            FileName = "Chapter 1.1.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 1.1.cbz"),
            Manga = manga,
        };
        var second = new Chapter
        {
            FileName = "Chapter 1.2.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 1.2.cbz"),
            Manga = manga,
        };
        manga.Chapters.Add(first);
        manga.Chapters.Add(second);

        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string firstPath = Path.Combine(_libraryRoot, first.RelativePath);
        string secondPath = Path.Combine(_libraryRoot, second.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(firstPath)!);
        CreateValidCbz(firstPath, "0001.png");
        CreateValidCbz(secondPath, "0001.png");
        byte[] firstBefore = await File.ReadAllBytesAsync(firstPath, ct);
        byte[] secondBefore = await File.ReadAllBytesAsync(secondPath, ct);
        string mergedRelative = ChapterArchivePath.RelativeKeepingFileName(
            "Test Manga",
            "Chapter 1.cbz"
        );
        string mergedPath = Path.Combine(_libraryRoot, mergedRelative);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library trackedLibrary = await db.Libraries.FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        List<Chapter> trackedChapters = trackedManga.Chapters.OrderBy(c => c.FileName).ToList();
        trackedChapters[0].Manga = trackedManga;
        trackedChapters[1].Manga = trackedManga;

        FoundChapter mergedFound = new(
            "Chapter 1.cbz",
            mergedRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Manga", "Chapter 1", "1")
        );
        MergeInfo mergeInfo = new(
            mergedFound,
            [
                new OriginalChapterPart { FileName = "Chapter 1.1.cbz", ChapterNumber = "1.1" },
                new OriginalChapterPart { FileName = "Chapter 1.2.cbz", ChapterNumber = "1.2" },
            ],
            "1"
        );
        int? removedChapterId = null;
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        chapterPartMerger
            .ProcessExistingChapterPartsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<HashSet<int>>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Dictionary<string, List<string>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<ChapterMergeResult>>(_ =>
            {
                // A separate context removes the tracked target row after planning but before
                // the coordinator's guarded save; the guard must reject before any DB write.
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == trackedChapters[0].Id);
                removedChapterId = row.Id;
                concurrent.MergedChapterInfos.RemoveRange(
                    concurrent.MergedChapterInfos.Where(m => m.ChapterId == row.Id)
                );
                concurrent.Chapters.Remove(row);
                concurrent.SaveChanges();
                return Task.FromResult(new ChapterMergeResult([mergedFound], [mergeInfo]));
            });
        var upscaleManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscaleManager
            .CheckUpscaleCompatibilityForMergeAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new UpscaleCompatibilityResult(true)));
        upscaleManager
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        var coordinator = new ChapterMergeCoordinator(
            db,
            chapterPartMerger,
            upscaleManager,
            Substitute.For<ITaskQueue>(),
            Substitute.For<IMetadataHandlingService>(),
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            Substitute.For<ILogger<ChapterMergeCoordinator>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
        long versionBefore = MutationGateTestSupport.Version(_libraryRoot);

        DbUpdateConcurrencyException ex = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(
            () =>
                coordinator
                    .MergeChaptersAsync(trackedChapters, trackedLibrary, ct)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.NotNull(removedChapterId);
        Assert.Contains($"chapter row {removedChapterId}", ex.Message, StringComparison.Ordinal);
        Assert.Contains("removed concurrently", ex.Message, StringComparison.Ordinal);
        Assert.Equal(firstBefore, await File.ReadAllBytesAsync(firstPath, ct));
        Assert.Equal(secondBefore, await File.ReadAllBytesAsync(secondPath, ct));
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_libraryRoot));
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(_libraryRoot, "Test Manga")), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(_libraryRoot));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == removedChapterId, ct));
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    private static void CreateValidCbz(string path, params string[] pageNames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = System.IO.Compression.ZipFile.Open(
            path,
            System.IO.Compression.ZipArchiveMode.Create
        );
        foreach (string pageName in pageNames)
        {
            using var stream = archive.CreateEntry(pageName).Open();
            byte[] pageBytes = MergeTestPageFixtures.FromText(
                pageName,
                $"page bytes for {pageName}"
            );
            stream.Write(pageBytes, 0, pageBytes.Length);
        }
    }
}
