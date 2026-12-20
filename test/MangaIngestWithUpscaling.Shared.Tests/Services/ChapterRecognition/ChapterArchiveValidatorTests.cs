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

    private static readonly byte[] WebpHeader =
    [
        0x52, // R
        0x49, // I
        0x46, // F
        0x46, // F
        0x1A,
        0x00,
        0x00,
        0x00,
        0x57, // W
        0x45, // E
        0x42, // B
        0x50, // P
        0x56,
        0x50,
        0x38,
        0x20,
    ];

    private static readonly byte[] AvifHeader =
    [
        0x00,
        0x00,
        0x00,
        0x1C,
        0x66, // f
        0x74, // t
        0x79, // y
        0x70, // p
        0x61, // a
        0x76, // v
        0x69, // i
        0x66, // f
        0x6D,
        0x69,
        0x66,
        0x31,
    ];

    private static readonly byte[] AvifCompatibleBrandHeader =
    [
        0x00,
        0x00,
        0x00,
        0x1C, // size = 28
        0x66, // f
        0x74, // t
        0x79, // y
        0x70, // p
        0x6D, // m
        0x69, // i
        0x66, // f
        0x31, // 1 (major brand mif1)
        0x00,
        0x00,
        0x00,
        0x00, // minor version
        0x6D,
        0x69,
        0x66,
        0x31, // compatible brand mif1
        0x61,
        0x76,
        0x69,
        0x66, // compatible brand avif (offset 20)
        0x6D,
        0x69,
        0x61,
        0x66, // compatible brand miaf
    ];

    private static readonly byte[] TiffHeader = [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00];

    private static readonly byte[] BmpHeader =
    [
        0x42, // B
        0x4D, // M
        0x36,
        0x00,
        0x00,
        0x00,
        0x00,
        0x00,
        0x00,
        0x00,
        0x36,
        0x00,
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
        // .jpeg/.tif are aliases of formats the detector does recognise, so their content must be
        // inspected like any other.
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
        string archivePath = CreateArchiveWithCorruptPageAndGoodPage();

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Theory]
    [InlineData(".png", Png)]
    [InlineData(".jpg", Jpeg)]
    [InlineData(".webp", Webp)]
    [InlineData(".avif", Avif)]
    [InlineData(".tiff", Tiff)]
    [InlineData(".bmp", Bmp)]
    public void TryValidateAllUsablePages_WhenEveryPageHasRecognizedMagicHeader_Passes(
        string extension,
        string headerKind
    )
    {
        byte[] header = headerKind switch
        {
            Png => PngHeader,
            Jpeg => JpegHeader,
            Webp => WebpHeader,
            Avif => AvifHeader,
            Tiff => TiffHeader,
            Bmp => BmpHeader,
            _ => throw new ArgumentOutOfRangeException(nameof(headerKind)),
        };
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ($"001{extension}", header),
            ($"002{extension}", [.. header, 0x01, 0x02])
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"Expected valid {extension} pages to pass; reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifUsesCompatibleBrandHeader_Passes()
    {
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("001.avif", AvifCompatibleBrandHeader)
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(
            result,
            $"Expected a compatible-brand AVIF page to pass; reason: {failureReason}"
        );
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void Validate_WhenAvifUsesCompatibleBrandHeader_ReturnsHasUsablePages()
    {
        string archivePath = CreateArchive(("001.avif", AvifCompatibleBrandHeader));

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenArchiveHasOnlyNonImageEntries_Fails()
    {
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("upscaler.json", "{}"u8.ToArray())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("archive contains no supported image pages", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAZeroLengthPageSitsBesideAGoodPage_Fails()
    {
        string archivePath = CreateArchive(("001.png", PngHeader), ("002.png", []));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '002.png' is empty", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPageHasUnrecognizedBytes_Fails()
    {
        string archivePath = CreateArchive(("001.jpg", [0x00, 0x01, 0x02, 0x03, 0x04]));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '001.jpg' does not have a recognized image header", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPageHeaderIsTruncated_Fails()
    {
        // A prefix of the PNG signature is not a complete recognizable header.
        string archivePath = CreateArchive(("001.png", PngHeader[..4]));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '001.png' does not have a recognized image header", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPageCompressedDataIsCorrupt_Fails()
    {
        string archivePath = CreateCorruptEntryArchive("001.jpg");

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '001.jpg' could not be read completely", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenFileIsNotAZip_Fails()
    {
        string archivePath = WriteRawFile("this is not a zip archive"u8.ToArray());

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.StartsWith("the archive could not be opened or read", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenZipIsTruncated_Fails()
    {
        string validPath = CreateArchive(("001.png", PngHeader));
        byte[] bytes = File.ReadAllBytes(validPath);
        string truncatedPath = WriteRawFile(bytes[..(bytes.Length / 2)]);

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            truncatedPath,
            out string failureReason
        );

        Assert.False(result);
        Assert.StartsWith("the archive could not be opened or read", failureReason);
    }

    private const string Png = "png";
    private const string Jpeg = "jpeg";
    private const string Webp = "webp";
    private const string Avif = "avif";
    private const string Tiff = "tiff";
    private const string Bmp = "bmp";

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
