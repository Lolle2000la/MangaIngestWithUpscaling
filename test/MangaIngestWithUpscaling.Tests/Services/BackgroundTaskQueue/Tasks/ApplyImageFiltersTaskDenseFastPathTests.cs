using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.ImageFiltering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

public class ApplyImageFiltersTaskDenseFastPathTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempRoot;

    public ApplyImageFiltersTaskDenseFastPathTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("apply-filters-dense-").FullName;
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
    public void ResolveRemovedPageIds_DeletesOnlyActuallyRemovedEntryNamesNotCoarseCandidates()
    {
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "candidate.png", 0, "h1"),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "other.png", 0, "h2"),
        };
        var result = new ImageFilterResult { FilteredCount = 1 };
        result.FilteredImageNames.Add("other.png");
        result.RemovedImageNames.Add("other.png");

        // Page 1 was only a coarse-screen candidate; the scan actually removed other.png, so only
        // row 2 may be deleted. The coarse false positive must not delete a different page's row.
        List<int> removed = ApplyImageFiltersTask.ResolveRemovedPageIds(
            pages,
            result,
            candidateMatchedPageIds: [1]
        );
        Assert.Equal([2], removed);
    }

    [Fact]
    public void ResolveRemovedPageIds_FailsClosedWhenNothingWasRemovedOrNamesAreEmpty()
    {
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "a.png", 0, "h1"),
        };

        // FilteredCount 0: nothing removed, never delete candidates.
        var zeroCount = new ImageFilterResult { FilteredCount = 0 };
        Assert.Empty(ApplyImageFiltersTask.ResolveRemovedPageIds(pages, zeroCount, [1]));

        // FilteredCount > 0 but no removed names reported (matched-only or legacy/mocked caller):
        // the coarse candidate list is only a proposal and must not be deleted.
        var matchedOnly = new ImageFilterResult { FilteredCount = 1 };
        matchedOnly.FilteredImageNames.Add("a.png");
        Assert.Empty(ApplyImageFiltersTask.ResolveRemovedPageIds(pages, matchedOnly, [1]));
    }

    [Fact]
    public void ResolveRemovedPageIds_MatchedNamesAndRemovedNamesAreDisjoint()
    {
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "matched.png", 0, "h1"),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "removed.png", 0, "h2"),
            new ApplyImageFiltersTask.ChapterPageHashProjection(3, 10, "ghost.png", 0, "h3"),
        };
        var result = new ImageFilterResult { FilteredCount = 1 };
        result.FilteredImageNames.Add("matched.png");
        result.FilteredImageNames.Add("ghost.png");
        result.RemovedImageNames.Add("ghost.png");

        // matched.png was only matched, not removed -> its row survives. ghost.png was removed
        // from the archive but has no surviving row, so it maps to nothing and no named row is
        // deleted for it.
        Assert.Equal([3], ApplyImageFiltersTask.ResolveRemovedPageIds(pages, result, [1, 2]));
    }

    [Fact]
    public void ResolveRemovedPageIds_DuplicateEntryNamesDeleteOnlyAsManyRowsAsRemoved()
    {
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                1,
                10,
                "dup.png",
                0,
                "h1",
                PageIndex: 1
            ),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                2,
                10,
                "dup.png",
                0,
                "h2",
                PageIndex: 0
            ),
        };

        // One occurrence removed, two rows share the name: only the lowest PageIndex row goes.
        var oneRemoved = new ImageFilterResult { FilteredCount = 1 };
        oneRemoved.RemovedImageNames.Add("dup.png");
        Assert.Equal([2], ApplyImageFiltersTask.ResolveRemovedPageIds(pages, oneRemoved, [1, 2]));

        // Two occurrences removed: both rows go in PageIndex/Id order.
        var twoRemoved = new ImageFilterResult { FilteredCount = 2 };
        twoRemoved.RemovedImageNames.Add("dup.png");
        twoRemoved.RemovedImageNames.Add("dup.png");
        Assert.Equal(
            [2, 1],
            ApplyImageFiltersTask.ResolveRemovedPageIds(pages, twoRemoved, [1, 2])
        );
    }

    [Fact]
    public void ResolveRemovedPageIds_NormalizesBackslashAndUnicodeEntryNames()
    {
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "dir\\ページ.png", 0, "h1"),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "other.png", 0, "h2"),
        };
        var result = new ImageFilterResult { FilteredCount = 1 };
        result.RemovedImageNames.Add("dir/ページ.png");

        Assert.Equal([1], ApplyImageFiltersTask.ResolveRemovedPageIds(pages, result, [1]));
    }

    [Fact]
    public void ResolveRemovedPageIds_MapsRemainingUnmappedRemovalsOnlyToUnnamedCandidateRows()
    {
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, null, 0, "h1", PageIndex: 0),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, null, 0, "h2", PageIndex: 1),
            new ApplyImageFiltersTask.ChapterPageHashProjection(
                3,
                10,
                "candidate.png",
                0,
                "h3",
                PageIndex: 2
            ),
        };
        var result = new ImageFilterResult { FilteredCount = 1 };
        result.RemovedImageNames.Add("some-entry.png");

        // The removed name maps to no named row; only unnamed candidate rows may stand in, capped
        // at the remaining removed count and ordered by PageIndex/Id.
        Assert.Equal([1], ApplyImageFiltersTask.ResolveRemovedPageIds(pages, result, [1, 2, 3]));

        // When only the named candidate is a candidate, nothing is deleted for the missing name.
        Assert.Empty(ApplyImageFiltersTask.ResolveRemovedPageIds(pages, result, [3]));

        // A mapped named row consumes the removal, so unnamed rows stay untouched.
        var matchingPages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, null, 0, "h1"),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "some-entry.png", 0, "h2"),
        };
        Assert.Equal(
            [2],
            ApplyImageFiltersTask.ResolveRemovedPageIds(matchingPages, result, [1, 2])
        );
    }

    [Fact]
    public void MergeMatchedPageIds_UnionsHashAndDenseCandidatesInPageOrderWithoutDuplicates()
    {
        var pages = new[]
        {
            new ApplyImageFiltersTask.ChapterPageHashProjection(3, 10, "3.png", 0, "h3"),
            new ApplyImageFiltersTask.ChapterPageHashProjection(1, 10, "1.png", 0, "h1"),
            new ApplyImageFiltersTask.ChapterPageHashProjection(2, 10, "2.png", 0, "h2"),
        };

        List<int> merged = ApplyImageFiltersTask.MergeMatchedPageIds(
            pages,
            hashMatchedPageIds: [3],
            denseCandidatePageIds: [1, 3]
        );

        Assert.Equal([3, 1], merged);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_DenseCoarseCandidate_OpensChapterAndDeletesRemovedPageRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageImage = DenseImageMatchGateTests.CreatePage(900, 1200, seed: 42);
        byte[] variantImage = DenseImageMatchGateTests.AddCentralHomogeneousBlock(
            pageImage,
            fraction: 0.01
        );
        string libraryRoot = Path.Combine(_tempRoot, "dense-candidate", "library");
        Directory.CreateDirectory(libraryRoot);
        string relativePath = Path.Combine("Series", "chapter.cbz");
        string archivePath = Path.Combine(libraryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await File.WriteAllBytesAsync(archivePath, [0x01, 0x02, 0x03], ct);

        int libraryId;
        await using (ApplicationDbContext db = _database.CreateContext())
        {
            var library = new Library
            {
                Name = "DenseCandidateLib",
                NotUpscaledLibraryPath = libraryRoot,
            };
            var filter = new FilteredImage
            {
                Library = library,
                OriginalFileName = "blocked.png",
                ContentHash = "filter-content-hash",
                PerceptualHash = 0UL, // degenerate on both sides -> only the dense path can match
                PerceptualHashProvenance = PerceptualHashProvenance.Original,
                DenseDescriptor = DenseDescriptorCodec.Encode(
                    DenseImageDescriptorFactory.CreateFromImageBytes(pageImage)
                ),
            };
            library.FilteredImages.Add(filter);
            var manga = new Manga { PrimaryTitle = "DenseSeries", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "chapter.cbz",
                RelativePath = relativePath,
            };
            db.Libraries.Add(library);
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);

            byte[] variantCoarse = DenseImageDescriptorFactory.CreateCoarseDescriptorFromBytes(
                variantImage
            );
            db.ChapterPages.Add(
                new ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                    EntryName = "blocked.png",
                    ContentHash = "page-content-hash",
                    PerceptualHash = 0UL,
                    CoarseDescriptor = variantCoarse,
                }
            );
            await db.SaveChangesAsync(ct);
            libraryId = library.Id;
        }

        IImageFilterService filterService = Substitute.For<IImageFilterService>();
        filterService
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                var result = new ImageFilterResult { FilteredCount = 1 };
                result.FilteredImageNames.Add("blocked.png");
                result.RemovedImageNames.Add("blocked.png");
                return result;
            });
        await using ServiceProvider provider = BuildProvider(filterService);

        var task = new ApplyImageFiltersTask
        {
            LibraryId = libraryId,
            LibraryName = "DenseCandidateLib",
        };
        await task.ProcessAsync(provider, ct);

        await filterService
            .Received(1)
            .ApplyFiltersToChapterAsync(
                archivePath,
                null,
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Is<ImageFilterLibraryMutationScope>(scope => scope.OwnerChapterId > 0),
                Arg.Any<CancellationToken>()
            );
        await using ApplicationDbContext verify = _database.CreateContext();
        Assert.Equal(0, await verify.ChapterPages.CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_CoarseFalsePositive_DoesNotDeleteUnrelatedPageRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageImage = DenseImageMatchGateTests.CreatePage(900, 1200, seed: 42);
        byte[] variantImage = DenseImageMatchGateTests.AddCentralHomogeneousBlock(
            pageImage,
            fraction: 0.01
        );
        string libraryRoot = Path.Combine(_tempRoot, "false-positive", "library");
        Directory.CreateDirectory(libraryRoot);
        string relativePath = Path.Combine("Series", "chapter.cbz");
        string archivePath = Path.Combine(libraryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await File.WriteAllBytesAsync(archivePath, [0x01, 0x02, 0x03], ct);

        int libraryId;
        await using (ApplicationDbContext db = _database.CreateContext())
        {
            var library = new Library
            {
                Name = "FalsePositiveLib",
                NotUpscaledLibraryPath = libraryRoot,
            };
            var filter = new FilteredImage
            {
                Library = library,
                OriginalFileName = "blocked.png",
                ContentHash = "filter-content-hash",
                PerceptualHash = 0UL,
                PerceptualHashProvenance = PerceptualHashProvenance.Original,
                DenseDescriptor = DenseDescriptorCodec.Encode(
                    DenseImageDescriptorFactory.CreateFromImageBytes(pageImage)
                ),
            };
            library.FilteredImages.Add(filter);
            var manga = new Manga { PrimaryTitle = "FalsePositiveSeries", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "chapter.cbz",
                RelativePath = relativePath,
            };
            db.Libraries.Add(library);
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);

            byte[] variantCoarse = DenseImageDescriptorFactory.CreateCoarseDescriptorFromBytes(
                variantImage
            );
            db.ChapterPages.AddRange(
                new ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                    EntryName = "candidate.png",
                    ContentHash = "candidate-content-hash",
                    PerceptualHash = 0UL,
                    CoarseDescriptor = variantCoarse,
                },
                new ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                    EntryName = "other.png",
                    ContentHash = "other-content-hash",
                    PerceptualHash = 0UL,
                    CoarseDescriptor = null,
                }
            );
            await db.SaveChangesAsync(ct);
            libraryId = library.Id;
        }

        IImageFilterService filterService = Substitute.For<IImageFilterService>();
        filterService
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                // The authoritative scan removed other.png, not the coarse-screen candidate.
                var result = new ImageFilterResult { FilteredCount = 1 };
                result.FilteredImageNames.Add("other.png");
                result.RemovedImageNames.Add("other.png");
                return result;
            });
        await using ServiceProvider provider = BuildProvider(filterService);

        var task = new ApplyImageFiltersTask
        {
            LibraryId = libraryId,
            LibraryName = "FalsePositiveLib",
        };
        await task.ProcessAsync(provider, ct);

        await using ApplicationDbContext verify = _database.CreateContext();
        List<string?> remaining = await verify
            .ChapterPages.AsNoTracking()
            .Select(p => p.EntryName)
            .ToListAsync(ct);
        Assert.Equal(["candidate.png"], remaining);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_NoUsableDenseFilters_DoesNotQueryCoarseDescriptor()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string libraryRoot = Path.Combine(_tempRoot, "no-dense", "library");
        Directory.CreateDirectory(libraryRoot);
        string relativePath = Path.Combine("Series", "chapter.cbz");
        string archivePath = Path.Combine(libraryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await File.WriteAllBytesAsync(archivePath, [0x01, 0x02, 0x03], ct);

        int libraryId;
        await using (ApplicationDbContext db = _database.CreateContext())
        {
            var library = new Library { Name = "NoDenseLib", NotUpscaledLibraryPath = libraryRoot };
            var filter = new FilteredImage
            {
                Library = library,
                OriginalFileName = "legacy.png",
                ContentHash = "legacy-content-hash",
                PerceptualHash = 0xFFFF_0000_FFFF_0000UL,
                // Legacy filter: no dense descriptor at all.
                DenseDescriptor = null,
            };
            library.FilteredImages.Add(filter);
            var manga = new Manga { PrimaryTitle = "NoDenseSeries", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "chapter.cbz",
                RelativePath = relativePath,
            };
            db.Libraries.Add(library);
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);
            db.ChapterPages.Add(
                new ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                    EntryName = "001.jpg",
                    ContentHash = "page-hash",
                    PerceptualHash = 0x0000_0000_0000_0001UL,
                    CoarseDescriptor = null,
                }
            );
            await db.SaveChangesAsync(ct);
            libraryId = library.Id;
        }

        IImageFilterService filterService = Substitute.For<IImageFilterService>();
        var counter = new CoarseQueryCounter();
        await using ServiceProvider provider = BuildProvider(filterService, counter);

        var task = new ApplyImageFiltersTask { LibraryId = libraryId, LibraryName = "NoDenseLib" };
        await task.ProcessAsync(provider, ct);

        Assert.Equal(0, counter.Count);
        await filterService
            .DidNotReceive()
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WithUsableDenseFilter_RunsCoarseScreenQueryAndLogsMissingDescriptors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] pageImage = DenseImageMatchGateTests.CreatePage(900, 1200, seed: 42);
        string libraryRoot = Path.Combine(_tempRoot, "dense-query", "library");
        Directory.CreateDirectory(libraryRoot);
        string relativePath = Path.Combine("Series", "chapter.cbz");
        string archivePath = Path.Combine(libraryRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await File.WriteAllBytesAsync(archivePath, [0x01, 0x02, 0x03], ct);

        int libraryId;
        await using (ApplicationDbContext db = _database.CreateContext())
        {
            var library = new Library
            {
                Name = "DenseQueryLib",
                NotUpscaledLibraryPath = libraryRoot,
            };
            var filter = new FilteredImage
            {
                Library = library,
                OriginalFileName = "dense.png",
                ContentHash = "dense-filter-hash",
                PerceptualHash = 0UL,
                PerceptualHashProvenance = PerceptualHashProvenance.Original,
                DenseDescriptor = DenseDescriptorCodec.Encode(
                    DenseImageDescriptorFactory.CreateFromImageBytes(pageImage)
                ),
            };
            library.FilteredImages.Add(filter);
            var manga = new Manga { PrimaryTitle = "DenseQuerySeries", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "chapter.cbz",
                RelativePath = relativePath,
            };
            db.Libraries.Add(library);
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);
            db.ChapterPages.AddRange(
                new ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                    EntryName = "unrelated.png",
                    ContentHash = "unrelated-content-hash",
                    PerceptualHash = 0UL,
                    CoarseDescriptor = null,
                },
                new ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                    EntryName = "broken.png",
                    ContentHash = "broken-content-hash",
                    PerceptualHash = 0UL,
                    // Broken rows legitimately have no descriptor and must not count as missing.
                    CoarseDescriptor = null,
                    ErrorKind = ChapterPageErrorKind.UnreadableImage,
                }
            );
            await db.SaveChangesAsync(ct);
            libraryId = library.Id;
        }

        IImageFilterService filterService = Substitute.For<IImageFilterService>();
        var counter = new CoarseQueryCounter();
        var taskLogger = new CapturingLogger<ApplyImageFiltersTask>();
        await using ServiceProvider provider = BuildProvider(filterService, counter, taskLogger);

        var task = new ApplyImageFiltersTask
        {
            LibraryId = libraryId,
            LibraryName = "DenseQueryLib",
        };
        await task.ProcessAsync(provider, ct);

        // One keyset batch plus its empty terminator query: the missing-descriptor count is
        // folded into the streamed pass instead of costing a separate COUNT query over
        // CoarseDescriptor (which would make three commands for these two rows).
        Assert.Equal(2, counter.Count);
        Assert.Contains(taskLogger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "1 indexed chapter pages have no coarse dense descriptor",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(taskLogger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "2 indexed chapter pages have no coarse dense descriptor",
                StringComparison.Ordinal
            )
        );
        await filterService
            .DidNotReceive()
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LoadDenseCandidatePageIdsAsync_PopulatesEmptyPageIdsByChapterAndSkipsEmptyCandidates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int libraryId;
        int chapterId;
        int emptyPageId;

        await using (ApplicationDbContext db = _database.CreateContext())
        {
            var library = new Library { Name = "EmptyScreenLib", NotUpscaledLibraryPath = "/orig" };
            var manga = new Manga { PrimaryTitle = "EmptySeries", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "c.cbz",
                RelativePath = "EmptySeries/c.cbz",
            };
            db.Libraries.Add(library);
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);

            var emptyPage = new ChapterPage
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                EntryName = "empty.png",
                ContentHash = "empty-hash",
                PerceptualHash = 0,
                CoarseDescriptor = CoarseDescriptorCodec.Encode(
                    DenseImageClass.Empty,
                    new byte[256]
                ),
            };
            var normalPage = new ChapterPage
            {
                ChapterId = chapter.Id,
                PageIndex = 1,
                EntryName = "normal.png",
                ContentHash = "normal-hash",
                PerceptualHash = 0,
                CoarseDescriptor = CoarseDescriptorCodec.Encode(
                    DenseImageClass.Ordinary,
                    Enumerable.Repeat((byte)100, 256).ToArray()
                ),
            };
            db.ChapterPages.AddRange(emptyPage, normalPage);
            await db.SaveChangesAsync(ct);
            libraryId = library.Id;
            chapterId = chapter.Id;
            emptyPageId = emptyPage.Id;
        }

        var filter = new FilteredImage
        {
            Library = new Library { Name = "EmptyFilterLib", NotUpscaledLibraryPath = "/orig" },
            OriginalFileName = "filter.png",
            PerceptualHashProvenance = PerceptualHashProvenance.Original,
            DenseDescriptor = DenseDescriptorCodec.Encode(
                new DenseImageDescriptor(
                    DenseImageClass.Ordinary,
                    Enumerable.Repeat((byte)100, 256).ToArray(),
                    new byte[256 * 256],
                    new byte[512 * 512],
                    new byte[512 * 512]
                )
            ),
        };
        IReadOnlyList<PreparedCoarseFilter> coarseFilters =
            DenseImageMatchPolicy.PrepareUsableCoarseFilters([filter]);
        Assert.Single(coarseFilters);

        await using ApplicationDbContext queryDb = _database.CreateContext();
        ApplyImageFiltersTask.DenseCoarseScreenResult result =
            await ApplyImageFiltersTask.LoadDenseCandidatePageIdsAsync(
                queryDb,
                libraryId,
                coarseFilters,
                new CapturingLogger<ApplyImageFiltersTask>(),
                ct
            );

        Assert.True(
            result.EmptyPageIdsByChapter.TryGetValue(chapterId, out HashSet<int>? emptyIds)
        );
        Assert.Equal([emptyPageId], emptyIds!.ToArray());
        Assert.False(
            result.CandidatePageIdsByChapter.TryGetValue(chapterId, out HashSet<int>? candidates)
                && candidates!.Contains(emptyPageId)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LoadDenseCandidatePageIdsAsync_StreamsAcrossKeysetBatchBoundaryWithoutSkippingOrDuplicating()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // More than two keyset batches (batch size 2048) with candidate, Empty and non-candidate
        // rows on both sides of the 2047/2048 boundary.
        const int totalPages = 2105;
        const int batchBoundary = ApplyImageFiltersTask.DenseScreenBatchSize;
        byte[] candidateGrid = CandidateCoarseGrid();
        byte[] nonCandidateGrid = NonCandidateCoarseGrid();

        int libraryId;
        int chapterId;
        int[] pageIds = new int[totalPages];
        await using (ApplicationDbContext db = _database.CreateContext())
        {
            var library = new Library { Name = "BatchLib", NotUpscaledLibraryPath = "/orig" };
            var manga = new Manga { PrimaryTitle = "BatchSeries", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "c.cbz",
                RelativePath = "BatchSeries/c.cbz",
            };
            db.Libraries.Add(library);
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);

            var pages = new List<ChapterPage>(totalPages);
            for (int i = 0; i < totalPages; i++)
            {
                DenseImageClass pageClass;
                byte[] grid;
                if (i == batchBoundary - 1)
                {
                    pageClass = DenseImageClass.Empty;
                    grid = candidateGrid;
                }
                else if (i == batchBoundary)
                {
                    pageClass = DenseImageClass.Ordinary;
                    grid = candidateGrid;
                }
                else if (i == batchBoundary - 2)
                {
                    pageClass = DenseImageClass.Ordinary;
                    grid = nonCandidateGrid;
                }
                else if (i % 100 == 0)
                {
                    pageClass = DenseImageClass.Empty;
                    grid = candidateGrid;
                }
                else if (i % 7 == 0)
                {
                    pageClass = DenseImageClass.Ordinary;
                    grid = candidateGrid;
                }
                else
                {
                    pageClass = DenseImageClass.Ordinary;
                    grid = nonCandidateGrid;
                }

                pages.Add(
                    new ChapterPage
                    {
                        ChapterId = chapter.Id,
                        PageIndex = i,
                        EntryName = $"p{i}.png",
                        ContentHash = $"hash-{i}",
                        PerceptualHash = 0UL,
                        CoarseDescriptor = CoarseDescriptorCodec.Encode(pageClass, grid),
                    }
                );
            }

            db.ChapterPages.AddRange(pages);
            await db.SaveChangesAsync(ct);
            for (int i = 0; i < totalPages; i++)
            {
                pageIds[i] = pages[i].Id;
            }

            libraryId = library.Id;
            chapterId = chapter.Id;
        }

        var expectedCandidates = new List<int>();
        var expectedEmpty = new List<int>();
        for (int i = 0; i < totalPages; i++)
        {
            bool isEmpty = i == batchBoundary - 1 || i % 100 == 0;
            bool isCandidate = !isEmpty && (i == batchBoundary || i % 7 == 0);
            if (isEmpty)
            {
                expectedEmpty.Add(pageIds[i]);
            }
            else if (isCandidate)
            {
                expectedCandidates.Add(pageIds[i]);
            }
        }

        var filter = new FilteredImage
        {
            Library = new Library { Name = "BatchFilterLib", NotUpscaledLibraryPath = "/orig" },
            OriginalFileName = "filter.png",
            PerceptualHashProvenance = PerceptualHashProvenance.Original,
            DenseDescriptor = DenseDescriptorCodec.Encode(
                new DenseImageDescriptor(
                    DenseImageClass.Ordinary,
                    candidateGrid,
                    new byte[256 * 256],
                    new byte[512 * 512],
                    new byte[512 * 512]
                )
            ),
        };
        IReadOnlyList<PreparedCoarseFilter> coarseFilters =
            DenseImageMatchPolicy.PrepareUsableCoarseFilters([filter]);
        Assert.Single(coarseFilters);

        await using ApplicationDbContext queryDb = _database.CreateContext();
        ApplyImageFiltersTask.DenseCoarseScreenResult result =
            await ApplyImageFiltersTask.LoadDenseCandidatePageIdsAsync(
                queryDb,
                libraryId,
                coarseFilters,
                new CapturingLogger<ApplyImageFiltersTask>(),
                ct
            );

        Assert.True(
            result.CandidatePageIdsByChapter.TryGetValue(chapterId, out HashSet<int>? candidateIds)
        );
        Assert.True(
            result.EmptyPageIdsByChapter.TryGetValue(chapterId, out HashSet<int>? emptyIds)
        );
        Assert.Equal(expectedCandidates.OrderBy(id => id), candidateIds!.OrderBy(id => id));
        Assert.Equal(expectedEmpty.OrderBy(id => id), emptyIds!.OrderBy(id => id));
        Assert.Empty(candidateIds.Intersect(emptyIds));

        // The rows immediately around the batch boundary.
        Assert.Contains(pageIds[batchBoundary - 1], emptyIds); // PageIndex 2047
        Assert.Contains(pageIds[batchBoundary], candidateIds); // PageIndex 2048
        Assert.DoesNotContain(pageIds[batchBoundary - 2], candidateIds); // PageIndex 2046
        Assert.DoesNotContain(pageIds[batchBoundary - 2], emptyIds);
        Assert.Contains(expectedCandidates, id => id < pageIds[batchBoundary]);
        Assert.Contains(expectedCandidates, id => id > pageIds[batchBoundary]);
        Assert.Contains(expectedEmpty, id => id < pageIds[batchBoundary]);
    }

    private static byte[] CandidateCoarseGrid() =>
        Enumerable.Range(0, 256).Select(i => (byte)((i * 5) % 251)).ToArray();

    private static byte[] NonCandidateCoarseGrid()
    {
        byte[] candidate = CandidateCoarseGrid();
        return candidate.Select(value => (byte)(255 - value)).ToArray();
    }

    private ServiceProvider BuildProvider(
        IImageFilterService imageFilterService,
        DbCommandInterceptor? interceptor = null,
        ILogger<ApplyImageFiltersTask>? taskLogger = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (taskLogger is not null)
        {
            services.AddSingleton(taskLogger);
        }

        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton(imageFilterService);
        return services.BuildServiceProvider();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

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
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private sealed class CoarseQueryCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            CountIfCoarse(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            CountIfCoarse(command);
            return ValueTask.FromResult(result);
        }

        private void CountIfCoarse(DbCommand command)
        {
            if (
                command.CommandText.Contains("CoarseDescriptor", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
