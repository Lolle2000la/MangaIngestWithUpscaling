using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterRecognition;

public class ChapterInIngestRecognitionServiceTests : IDisposable
{
    private readonly string _ingestRoot;
    private readonly ILogger<ChapterInIngestRecognitionService> _logger;
    private readonly ChapterInIngestRecognitionService _service;

    public ChapterInIngestRecognitionServiceTests()
    {
        _ingestRoot = Path.Combine(
            Path.GetTempPath(),
            "ingest_recognition_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_ingestRoot);
        _logger = Substitute.For<ILogger<ChapterInIngestRecognitionService>>();
        _service = new ChapterInIngestRecognitionService(
            new MetadataHandlingService(NullLogger<MetadataHandlingService>.Instance),
            Substitute.For<ILibraryFilteringService>(),
            _logger
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_ingestRoot))
        {
            try
            {
                Directory.Delete(_ingestRoot, true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenCbzInSeriesFolderHasNoComicInfo_DerivesSeriesAndTitle()
    {
        string archivePath = Path.Combine(_ingestRoot, "Series", "Chapter 5.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", [1, 2, 3]));

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal("Chapter 5.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 5.cbz"), chapter.RelativePath);
        Assert.Equal(ChapterStorageType.Cbz, chapter.StorageType);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 5", null), chapter.Metadata);
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenCbzHasValidComicInfo_PrefersComicInfoOverPath()
    {
        // Folder and file names say something else entirely; ComicInfo must win.
        string archivePath = Path.Combine(_ingestRoot, "PathSeries", "PathChapter.cbz");
        await CreateArchiveAsync(
            archivePath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Title>ComicTitle</Title><Series>ComicSeries</Series><Number>7</Number></ComicInfo>"
                )
            ),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(Path.Combine("PathSeries", "PathChapter.cbz"), chapter.RelativePath);
        Assert.Equal(new ExtractedMetadata("ComicSeries", "ComicTitle", "7"), chapter.Metadata);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenCbzIsInIngestRootWithoutComicInfo_IsIgnoredAndUntouched()
    {
        string archivePath = Path.Combine(_ingestRoot, "Chapter 1.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", [1, 2, 3]));
        byte[] originalBytes = await File.ReadAllBytesAsync(
            archivePath,
            TestContext.Current.CancellationToken
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Empty(found);
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(archivePath, TestContext.Current.CancellationToken)
        );
        // Per file at Debug, once per run at Information.
        _logger
            .Received(1)
            .Log(
                LogLevel.Debug,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("no parent folder to derive a series from")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        _logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("ignored 1 file(s)")
                    && o.ToString()!.Contains("no parent folder to derive a series from")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenRootCbzComicInfoHasBlankSeries_IsIgnoredWithDistinctReason()
    {
        string archivePath = Path.Combine(_ingestRoot, "Chapter 1.cbz");
        await CreateArchiveAsync(
            archivePath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Title>Chapter 1</Title><Series>   </Series></ComicInfo>"
                )
            ),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Empty(found);
        _logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("ignored 1 file(s)")
                    && o.ToString()!.Contains("ComicInfo.xml has no <Series>")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenSeriesFolderCbzComicInfoHasBlankSeries_DerivesFromPath()
    {
        string archivePath = Path.Combine(_ingestRoot, "Series", "Chapter 1.cbz");
        await CreateArchiveAsync(
            archivePath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Title>Old Title</Title><Series></Series></ComicInfo>"
                )
            ),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 1", null), chapter.Metadata);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenFolderComicInfoHasSeries_YieldsFolderChapter()
    {
        string comicInfoPath = Path.Combine(_ingestRoot, "Series", "Chapter 1", "ComicInfo.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(comicInfoPath)!);
        await File.WriteAllTextAsync(
            comicInfoPath,
            "<ComicInfo><Title>Chapter 1</Title><Series>Series</Series><Number>1</Number></ComicInfo>",
            TestContext.Current.CancellationToken
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal("ComicInfo.xml", chapter.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 1", "ComicInfo.xml"), chapter.RelativePath);
        Assert.Equal(ChapterStorageType.Folder, chapter.StorageType);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 1", "1"), chapter.Metadata);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenSeveralFilesAreIgnored_EmitsOneSummaryWithCountAndReasons()
    {
        await CreateArchiveAsync(Path.Combine(_ingestRoot, "Alpha.cbz"), ("001.jpg", [1, 2, 3]));
        await CreateArchiveAsync(
            Path.Combine(_ingestRoot, "Beta.cbz"),
            ("ComicInfo.xml", Encoding.UTF8.GetBytes("<ComicInfo><Series></Series></ComicInfo>")),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Empty(found);
        _logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("ignored 2 file(s)")
                    && o.ToString()!.Contains("1 no ComicInfo.xml and no parent folder")
                    && o.ToString()!
                        .Contains("1 ComicInfo.xml has no <Series> and no parent folder")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        _logger
            .Received(2)
            .Log(
                LogLevel.Debug,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private static async Task<List<FoundChapter>> CollectAsync(
        IAsyncEnumerable<FoundChapter> source
    )
    {
        var result = new List<FoundChapter>();
        await foreach (
            FoundChapter chapter in source.WithCancellation(TestContext.Current.CancellationToken)
        )
        {
            result.Add(chapter);
        }

        return result;
    }

    private static async Task CreateArchiveAsync(
        string archivePath,
        params (string Name, byte[] Content)[] entries
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await using FileStream file = new(archivePath, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            await using Stream entryStream = entry.Open();
            await entryStream.WriteAsync(content, TestContext.Current.CancellationToken);
        }
    }
}
