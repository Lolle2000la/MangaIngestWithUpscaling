using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ChapterRecognition;

public class ChapterArchiveValidatorTests : IDisposable
{
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    private static readonly byte[] PngHeader =
    [
        0x89,
        0x50,
        0x4E,
        0x47,
        0x0D,
        0x0A,
        0x1A,
        0x0A,
        0x00,
        0x00,
        0x00,
        0x0D,
    ];

    private readonly List<string> _createdArchives = [];

    public void Dispose()
    {
        foreach (string path in _createdArchives)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Validate_WhenArchiveHasOneValidPage_ReturnsHasUsablePages()
    {
        string archivePath = CreateArchive(("001.jpg", JpegHeader));

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Fact]
    public void Validate_WhenArchiveHasOnlyComicInfoAndZeroBytePage_ReturnsNoUsablePages()
    {
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("001.jpg", [])
        );

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.NoUsablePages, result);
    }

    [Fact]
    public void Validate_WhenArchiveHasExtraZeroBytePageBesideGoodPages_ReturnsHasUsablePages()
    {
        string archivePath = CreateArchive(
            ("001.jpg", JpegHeader),
            ("002.png", PngHeader),
            ("003.jpg", [])
        );

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Fact]
    public void Validate_WhenFileIsNotAZip_ReturnsUnreadable()
    {
        string archivePath = WriteRawFile("this is not a zip archive"u8.ToArray());

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.Unreadable, result);
    }

    [Theory]
    [InlineData(".jpeg")]
    [InlineData(".tif")]
    public void Validate_WhenAliasExtensionEntryHasJunkBytesBesideComicInfo_ReturnsNoUsablePages(
        string extension
    )
    {
        // .jpeg and .tif are aliases of formats the magic-byte detector does recognise (JPEG and
        // TIFF), so their content must be inspected like any other. A zero-page placeholder under an
        // alias extension must not slip through on length alone.
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ($"001{extension}", [0x00, 0x01, 0x02, 0x03, 0x04])
        );

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.NoUsablePages, result);
    }

    [Fact]
    public void Validate_WhenDetectableEntryHasUnrecognisedBytes_ReturnsNoUsablePages()
    {
        // A non-zero .jpg whose bytes are not a JPEG must not count: the content check is what
        // distinguishes a real page from a placeholder.
        string archivePath = CreateArchive(("001.jpg", [0x00, 0x01, 0x02, 0x03, 0x04]));

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.NoUsablePages, result);
    }

    [Fact]
    public void Validate_WhenTheOnlySupportedEntryCannotBeRead_ReturnsUnreadable()
    {
        // An entry that fails to decompress (encrypted, deflate64, unsupported method, CRC/block
        // error) might be a good page. With nothing else usable, the archive's contents are unknown,
        // so report it as unreadable and let the caller fail open instead of quarantining it.
        string archivePath = CreateCorruptEntryArchive("001.jpg");

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.Unreadable, result);
    }

    [Fact]
    public void Validate_WhenACorruptPageSitsBesideAGoodPage_ReturnsHasUsablePages()
    {
        // The corrupt entry must not veto a chapter that also has a readable page.
        string archivePath = CreateArchiveWithCorruptPageAndGoodPage();

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    private string CreateArchive(params (string Name, byte[] Content)[] entries)
    {
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach ((string name, byte[] content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream entryStream = entry.Open();
                entryStream.Write(content);
            }
        }

        _createdArchives.Add(path);
        return path;
    }

    private string CreateCorruptEntryArchive(string entryName)
    {
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using Stream entryStream = entry.Open();
            var payload = new byte[20000];
            new Random(1).NextBytes(payload);
            entryStream.Write(payload);
        }

        CorruptFirstEntryData(path, entryName);
        _createdArchives.Add(path);
        return path;
    }

    private string CreateArchiveWithCorruptPageAndGoodPage()
    {
        const string corruptEntryName = "001.png";
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            ZipArchiveEntry corrupt = archive.CreateEntry(
                corruptEntryName,
                CompressionLevel.Optimal
            );
            using (Stream corruptStream = corrupt.Open())
            {
                var payload = new byte[20000];
                new Random(1).NextBytes(payload);
                corruptStream.Write(payload);
            }

            ZipArchiveEntry good = archive.CreateEntry("002.jpg", CompressionLevel.Optimal);
            using Stream goodStream = good.Open();
            goodStream.Write(JpegHeader);
        }

        // Only the first entry's deflate stream is damaged; the good page after it stays readable.
        CorruptFirstEntryData(path, corruptEntryName);
        _createdArchives.Add(path);
        return path;
    }

    private static void CorruptFirstEntryData(string path, string firstEntryName)
    {
        // Corrupt bytes inside the deflate stream so decompression throws, while the central
        // directory still enumerates. The local file header is 30 bytes plus the entry name, so the
        // compressed data starts right after that.
        byte[] bytes = File.ReadAllBytes(path);
        int dataStart = 30 + firstEntryName.Length;
        for (int i = dataStart + 1; i < dataStart + 80 && i < bytes.Length; i++)
        {
            bytes[i] = 0xFF;
        }

        File.WriteAllBytes(path, bytes);
    }

    private string WriteRawFile(byte[] content)
    {
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        File.WriteAllBytes(path, content);
        _createdArchives.Add(path);
        return path;
    }
}
