using System.IO.Compression;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.MetadataHandling;

public class MetadataHandlingArchiveTempPathTests : IDisposable
{
    private static readonly byte[] FirstPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
    private static readonly byte[] SecondPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 5, 6, 7, 8];

    private readonly MetadataHandlingService _service;
    private readonly string _directory;

    public MetadataHandlingArchiveTempPathTests()
    {
        _service = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        _directory = Directory.CreateTempSubdirectory("metadata-temp-archive-test-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("Series/Chapter 1.cbz")]
    [InlineData("Series/Chapter 1.CBZ")]
    [InlineData("Series/.Chapter 1.merge.abc.cbz.tmp")]
    [InlineData("Series/.Chapter 1.merge.abc.CBZ.TMP")]
    public void IsArchivePath_RecognizesCbzAndSiblingReplacementTemps(string path)
    {
        Assert.True(MetadataHandlingService.IsArchivePath(path));
        Assert.True(MetadataHandlingService.IsSupportedMetadataPath(path));
    }

    [Theory]
    [InlineData("Series/Chapter 1.cbz.tmp")]
    [InlineData("Series/Chapter 1.zip")]
    [InlineData("Series/.miwu-delete-abc.cbz.tmp")]
    [InlineData("ComicInfo.xml")]
    public void IsArchivePath_RejectsNonSiblingTempsAndOtherExtensions(string path)
    {
        Assert.False(MetadataHandlingService.IsArchivePath(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteComicInfoAsync_OnTempSiblingArchive_WritesAndReadsBackCorrectedMetadata()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = CreateCbz("Series/Chapter 12.cbz");
        string tempPath = TempSiblingPath.For(archivePath, "merge");
        File.Copy(archivePath, tempPath);

        await _service.WriteComicInfoAsync(
            tempPath,
            new ExtractedMetadata("New Series", "Chapter 12", "1")
        );

        ComicInfoReadResult read = await _service.ReadComicInfoAsync(tempPath);
        Assert.True(read.HasComicInfo);
        Assert.Equal("New Series", read.Metadata.Series);
        Assert.Equal("Chapter 12", read.Metadata.ChapterTitle);
        // CheckAndCorrect normalises the number from the title on write.
        Assert.Equal("12", read.Metadata.Number);

        using ZipArchive archive = ZipFile.OpenRead(tempPath);
        Assert.Equal(
            ["001.jpg", "002.jpg"],
            archive.Entries.Select(e => e.FullName).Where(name => name != "ComicInfo.xml").ToArray()
        );
        using var comicInfoStream = new MemoryStream();
        await using (Stream comicInfoEntryStream = archive.GetEntry("ComicInfo.xml")!.Open())
        {
            await comicInfoEntryStream.CopyToAsync(comicInfoStream, ct);
        }

        comicInfoStream.Position = 0;
        XDocument document = XDocument.Load(comicInfoStream);
        Assert.Equal("New Series", document.Root!.Element("Series")!.Value);
        Assert.Equal("Chapter 12", document.Root.Element("Title")!.Value);
        Assert.Equal("12", document.Root.Element("Number")!.Value);

        // The original archive was only a source for the temp copy and must be unchanged.
        ComicInfoReadResult original = await _service.ReadComicInfoAsync(archivePath);
        Assert.False(original.HasComicInfo);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PagesEqualAsync_AndAnalyzePageDifferences_AcceptTempSiblingArchives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archivePath = CreateCbz("Series/Chapter 12.cbz");
        string tempPath = TempSiblingPath.For(archivePath, "merge");
        File.Copy(archivePath, tempPath);

        await _service.WriteComicInfoAsync(
            tempPath,
            new ExtractedMetadata("Series", "Chapter 12", "12")
        );

        Assert.True(await _service.PagesEqualAsync(archivePath, tempPath));

        PageDifferenceResult differences = await _service.AnalyzePageDifferencesAsync(
            archivePath,
            tempPath
        );
        Assert.False(differences.ReadFailed);
        Assert.False(differences.Corrupt);
        Assert.Empty(differences.MissingPages);
        Assert.Empty(differences.ExtraPages);
    }

    private string CreateCbz(string relativePath)
    {
        string path = Path.Combine(_directory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "001.jpg", FirstPageBytes);
        WriteEntry(archive, "002.jpg", SecondPageBytes);
        return path;
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        using Stream entryStream = archive.CreateEntry(name).Open();
        entryStream.Write(bytes);
    }
}
