using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins that a revert holds the chapter gate across the whole read-restore-delete, so a merge
///     cannot append pages to the archive between the restore and the delete.
/// </summary>
public class ChapterMergeRevertGateTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly string _notUpscaledDir;
    private readonly string _upscaledDir;

    public ChapterMergeRevertGateTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        string root = Path.Combine(
            Path.GetTempPath(),
            "revert_gate_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        _notUpscaledDir = Path.Combine(root, "not-upscaled");
        _upscaledDir = Path.Combine(root, "upscaled");
        Directory.CreateDirectory(Path.Combine(_notUpscaledDir, "Test Manga"));
        Directory.CreateDirectory(Path.Combine(_upscaledDir, "Test Manga"));
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        string? root = Path.GetDirectoryName(_notUpscaledDir);
        if (root is not null && Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        (Chapter chapter, string mergedPath, ChapterMergeRevertService service) =
            await ArrangeAsync(upscaled: false);
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            mergedPath,
            TestContext.Current.CancellationToken
        );

        Task<List<Chapter>> revert = Task.Run(
            () => service.RevertMergedChapterAsync(chapter, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        // The revert reads the merged archive before it deletes it, so it must not start reading while
        // another writer holds the chapter.
        Assert.False(revert.IsCompleted);
        Assert.True(File.Exists(mergedPath));
        // The parts are restored from the archive this revert then deletes, so the restore itself must
        // wait: a gate around the delete alone would let it read the parts list and the archive first.
        Assert.False(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));

        held.Dispose();
        List<Chapter> restored = await revert.WaitAsync(
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, restored.Count);
        Assert.False(File.Exists(mergedPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithAnUpscaledPart_WhileAnotherRewriteHoldsIt_WaitsForTheGate()
    {
        (Chapter chapter, _, ChapterMergeRevertService service) = await ArrangeAsync(
            upscaled: true
        );
        string upscaledMergedPath = Path.Combine(_upscaledDir, "Test Manga", "Chapter 5.cbz");
        Assert.True(File.Exists(upscaledMergedPath));
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            upscaledMergedPath,
            TestContext.Current.CancellationToken
        );

        Task<List<Chapter>> revert = Task.Run(
            () => service.RevertMergedChapterAsync(chapter, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.False(revert.IsCompleted);
        Assert.True(File.Exists(upscaledMergedPath));
        // The upscaled parts come out of the upscaled archive, so its restore must wait too.
        Assert.False(File.Exists(Path.Combine(_upscaledDir, "Test Manga", "Chapter 5.1.cbz")));

        held.Dispose();
        await revert.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(upscaledMergedPath));
    }

    private async Task<(
        Chapter Chapter,
        string MergedPath,
        ChapterMergeRevertService Service
    )> ArrangeAsync(bool upscaled)
    {
        ApplicationDbContext context = _testDb.Context;

        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = _notUpscaledDir,
            UpscaledLibraryPath = _upscaledDir,
        };
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(profile);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        string mergedPath = Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.cbz");
        CreateMergedChapter(mergedPath, pageCount: 6);
        if (upscaled)
        {
            CreateMergedChapter(Path.Combine(_upscaledDir, "Test Manga", "Chapter 5.cbz"), 6);
        }

        var chapter = new Chapter
        {
            FileName = "Chapter 5.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 5.cbz"),
            Manga = manga,
            IsUpscaled = upscaled,
            UpscalerProfile = upscaled ? profile : null,
        };
        context.Chapters.Add(chapter);
        context.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                Chapter = chapter,
                MergedChapterNumber = "5",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 5.1.cbz",
                        StartPageIndex = 0,
                        EndPageIndex = 2,
                        PageNames = ["0000.jpg", "0001.jpg", "0002.jpg"],
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 5.2.cbz",
                        StartPageIndex = 3,
                        EndPageIndex = 5,
                        PageNames = ["0003.jpg", "0004.jpg", "0005.jpg"],
                    },
                ],
            }
        );
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var partMerger = new ChapterPartMerger(
            Substitute.For<IMetadataHandlingService>(),
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            Substitute.For<ILogger<ChapterPartMerger>>()
        );
        var service = new ChapterMergeRevertService(
            context,
            partMerger,
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IUpscalerJsonHandlingService>(),
            Substitute.For<ITaskQueue>(),
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            Substitute.For<ILogger<ChapterMergeRevertService>>()
        );

        return (chapter, mergedPath, service);
    }

    private static void CreateMergedChapter(string path, int pageCount)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < pageCount; i++)
        {
            using Stream stream = archive.CreateEntry($"{i:D4}.jpg").Open();
            stream.Write([0xFF, 0xD8, 0xFF, 0xE0, (byte)i]);
        }
    }
}
