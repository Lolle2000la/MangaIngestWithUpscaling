using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

public class ChapterMergeMetadataRound6Tests : IDisposable
{
    private readonly string _tempDir;
    private readonly ChapterPartMerger _merger;

    public ChapterMergeMetadataRound6Tests()
    {
        _tempDir = Directory.CreateTempSubdirectory("merge-metadata-round6-").FullName;
        _merger = new ChapterPartMerger(
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChapterPartsAsync_WithRealMetadataService_CorrectsMergedArchiveComicInfo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<FoundChapter> parts =
        [
            CreatePart(
                "Chapter 5.1.cbz",
                "Chapter 5.1",
                "5.1",
                new ExtractedMetadata("Old Series", "Chapter 5.1", "5.1")
            ),
            CreatePart(
                "Chapter 5.2.cbz",
                "Chapter 5.2",
                "5.2",
                new ExtractedMetadata("Old Series", "Chapter 5.2", "5.2")
            ),
        ];

        (FoundChapter merged, _) = await _merger.MergeChapterPartsAsync(
            parts,
            _tempDir,
            _tempDir,
            "5",
            new ExtractedMetadata("Correct Series", "Chapter 5", "1"),
            cancellationToken: ct
        );

        string mergedPath = Path.Combine(_tempDir, merged.FileName);
        Assert.True(File.Exists(mergedPath));
        using ZipArchive archive = ZipFile.OpenRead(mergedPath);
        Assert.Equal(4, archive.Entries.Count(e => e.FullName.EndsWith(".jpg")));
        ZipArchiveEntry? comicInfoEntry = archive.GetEntry("ComicInfo.xml");
        Assert.NotNull(comicInfoEntry);
        using var comicInfoStream = new MemoryStream();
        await using (Stream entryStream = comicInfoEntry!.Open())
        {
            await entryStream.CopyToAsync(comicInfoStream, ct);
        }

        comicInfoStream.Position = 0;
        XDocument document = XDocument.Load(comicInfoStream);
        Assert.Equal("Correct Series", document.Root!.Element("Series")!.Value);
        Assert.Equal("Chapter 5", document.Root.Element("Title")!.Value);
        Assert.Equal("5", document.Root.Element("Number")!.Value);

        Assert.DoesNotContain(Directory.GetFiles(_tempDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChapterPartsAsync_WhenPartsHaveNoComicInfo_WritesComicInfoIntoMergedArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<FoundChapter> parts =
        [
            CreatePartWithoutComicInfo("Chapter 7.1.cbz", "Chapter 7.1", "7.1"),
            CreatePartWithoutComicInfo("Chapter 7.2.cbz", "Chapter 7.2", "7.2"),
        ];

        (FoundChapter merged, _) = await _merger.MergeChapterPartsAsync(
            parts,
            _tempDir,
            _tempDir,
            "7",
            new ExtractedMetadata("Correct Series", "Chapter 7", "7"),
            cancellationToken: ct
        );

        string mergedPath = Path.Combine(_tempDir, merged.FileName);
        using ZipArchive archive = ZipFile.OpenRead(mergedPath);
        Assert.Equal(4, archive.Entries.Count(e => e.FullName.EndsWith(".jpg")));
        ZipArchiveEntry? comicInfoEntry = archive.GetEntry("ComicInfo.xml");
        Assert.NotNull(comicInfoEntry);
        using var comicInfoStream = new MemoryStream();
        await using (Stream entryStream = comicInfoEntry!.Open())
        {
            await entryStream.CopyToAsync(comicInfoStream, ct);
        }

        comicInfoStream.Position = 0;
        XDocument document = XDocument.Load(comicInfoStream);
        Assert.Equal("Correct Series", document.Root!.Element("Series")!.Value);
        Assert.Equal("Chapter 7", document.Root.Element("Title")!.Value);
        Assert.Equal("7", document.Root.Element("Number")!.Value);
    }

    private FoundChapter CreatePart(
        string fileName,
        string title,
        string number,
        ExtractedMetadata metadata
    )
    {
        string path = Path.Combine(_tempDir, fileName);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WritePage(archive, "001.jpg", 1);
        WritePage(archive, "002.jpg", 2);
        using (Stream comicInfo = archive.CreateEntry("ComicInfo.xml").Open())
        {
            byte[] xml = Encoding.UTF8.GetBytes(
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <ComicInfo>
                    <Series>{metadata.Series}</Series>
                    <Title>{metadata.ChapterTitle}</Title>
                    <Number>{metadata.Number}</Number>
                </ComicInfo>
                """
            );
            comicInfo.Write(xml);
        }

        return new FoundChapter(fileName, fileName, ChapterStorageType.Cbz, metadata);
    }

    private FoundChapter CreatePartWithoutComicInfo(string fileName, string title, string number)
    {
        string path = Path.Combine(_tempDir, fileName);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WritePage(archive, "001.jpg", 3);
        WritePage(archive, "002.jpg", 4);
        return new FoundChapter(
            fileName,
            fileName,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Correct Series", title, number)
        );
    }

    private static void WritePage(ZipArchive archive, string name, byte marker)
    {
        using Stream entry = archive.CreateEntry(name).Open();
        entry.Write([0xFF, 0xD8, 0xFF, 0xE0, marker]);
    }
}
