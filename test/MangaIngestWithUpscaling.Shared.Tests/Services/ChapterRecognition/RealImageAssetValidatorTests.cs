using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using NetVips;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ChapterRecognition;

public class RealImageAssetValidatorTests : IDisposable
{
    private static readonly string RealImageDirectory = Path.Combine(
        AppContext.BaseDirectory,
        "TestAssets",
        "RealImages"
    );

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

    public static IEnumerable<object[]> RealImageAssets =>
        [
            new object[] { "real.png", ".png", ImageFormat.Png },
            new object[] { "real-baseline.jpg", ".jpg", ImageFormat.Jpeg },
            new object[] { "real-progressive.jpg", ".jpg", ImageFormat.Jpeg },
            new object[] { "real.webp", ".webp", ImageFormat.Webp },
            new object[] { "real-animated.webp", ".webp", ImageFormat.Webp },
            new object[] { "real.avif", ".avif", ImageFormat.Avif },
            new object[] { "real.tiff", ".tiff", ImageFormat.Tiff },
            new object[] { "real.bmp", ".bmp", ImageFormat.Bmp },
        ];

    [Theory]
    [MemberData(nameof(RealImageAssets))]
    public void TryValidateAllUsablePages_WhenPageIsRealEncoderOutput_Passes(
        string assetFileName,
        string extension,
        ImageFormat expectedFormat
    )
    {
        string assetPath = Path.Combine(RealImageDirectory, assetFileName);
        Assert.True(File.Exists(assetPath), $"missing real asset '{assetPath}'");
        byte[] content = File.ReadAllBytes(assetPath);
        Assert.NotEmpty(content);
        Assert.Equal(expectedFormat, ImageConstants.DetectImageFormatFromFile(assetPath));

        string archivePath = CreateArchive(($"001{extension}", content));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"real asset '{assetFileName}' should pass: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Theory]
    [InlineData("real.webp", ".jpg")]
    [InlineData("real-animated.webp", ".jpg")]
    [InlineData("real.png", ".jpg")]
    [InlineData("real.avif", ".jpg")]
    [InlineData("real-baseline.jpg", ".png")]
    public void TryValidateAllUsablePages_WhenRealEncoderOutputHasDifferentSupportedExtension_Passes(
        string assetFileName,
        string extension
    )
    {
        string assetPath = Path.Combine(RealImageDirectory, assetFileName);
        Assert.True(File.Exists(assetPath), $"missing real asset '{assetPath}'");
        byte[] content = File.ReadAllBytes(assetPath);

        string archivePath = CreateArchive(($"001{extension}", content));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(
            result,
            $"real asset '{assetFileName}' named '001{extension}' should pass: {failureReason}"
        );
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void RealImageAssets_CarryExpectedFormatStructures()
    {
        byte[] png = ReadAsset("real.png");
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.True(png.AsSpan().StartsWith(pngSignature));

        Assert.Equal(0xC0, ReadJpegSofMarker(ReadAsset("real-baseline.jpg")));
        Assert.Equal(0xC2, ReadJpegSofMarker(ReadAsset("real-progressive.jpg")));

        List<string> staticWebpChunks = ReadWebpChunkFourCcs(ReadAsset("real.webp"));
        Assert.Contains(staticWebpChunks, chunk => chunk is "VP8 " or "VP8L");

        List<string> animatedWebpChunks = ReadWebpChunkFourCcs(ReadAsset("real-animated.webp"));
        Assert.Contains("VP8X", animatedWebpChunks);
        Assert.Contains("ANMF", animatedWebpChunks);

        byte[] avif = ReadAsset("real.avif");
        List<string> avifBoxes = ReadIsoBmffBoxTypes(avif);
        Assert.Contains("ftyp", avifBoxes);
        Assert.Contains("meta", avifBoxes);
        Assert.Contains("mdat", avifBoxes);
        Assert.True(ImageConstants.IsAvifBrand(avif.AsSpan(8, 4)));

        byte[] tiff = ReadAsset("real.tiff");
        byte[] tiffSignature = [0x49, 0x49, 0x2A, 0x00];
        Assert.True(tiff.AsSpan().StartsWith(tiffSignature));

        byte[] bmp = ReadAsset("real.bmp");
        byte[] bmpSignature = [0x42, 0x4D];
        Assert.True(bmp.AsSpan().StartsWith(bmpSignature));
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".webp")]
    public void TryValidateAllUsablePages_WhenPageIsNetVipsEncoded_Passes(string extension)
    {
        string imagePath = Path.Combine(
            Path.GetTempPath(),
            $"real_vips_{Guid.NewGuid():N}{extension}"
        );
        try
        {
            using (Image image = Image.Black(8, 8))
            {
                image.WriteToFile(imagePath);
            }

            byte[] content = File.ReadAllBytes(imagePath);
            string archivePath = CreateArchive(($"001{extension}", content));

            bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
                archivePath,
                out string failureReason
            );

            Assert.True(result, $"NetVips {extension} output should pass: {failureReason}");
            Assert.Equal(string.Empty, failureReason);
        }
        finally
        {
            if (File.Exists(imagePath))
            {
                File.Delete(imagePath);
            }
        }
    }

    private static byte[] ReadAsset(string fileName) =>
        File.ReadAllBytes(Path.Combine(RealImageDirectory, fileName));

    private static byte ReadJpegSofMarker(byte[] bytes)
    {
        int offset = 2;
        while (offset + 1 < bytes.Length)
        {
            if (bytes[offset] != 0xFF)
            {
                throw new InvalidOperationException(
                    $"expected a JPEG marker prefix at offset {offset}"
                );
            }

            offset++;
            while (offset < bytes.Length && bytes[offset] == 0xFF)
            {
                offset++;
            }

            if (offset >= bytes.Length)
            {
                break;
            }

            byte marker = bytes[offset++];
            if (marker == 0xD9 || marker == 0xDA)
            {
                break;
            }

            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (offset + 2 > bytes.Length)
            {
                break;
            }

            if (
                marker >= 0xC0
                && marker <= 0xCF
                && marker != 0xC4
                && marker != 0xC8
                && marker != 0xCC
            )
            {
                return marker;
            }

            int segmentLength = (bytes[offset] << 8) | bytes[offset + 1];
            if (segmentLength < 2)
            {
                break;
            }

            offset += segmentLength;
        }

        throw new InvalidOperationException("JPEG has no SOF marker");
    }

    private static List<string> ReadWebpChunkFourCcs(byte[] bytes)
    {
        var chunks = new List<string>();
        int offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            string fourcc = Encoding.ASCII.GetString(bytes, offset, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            chunks.Add(fourcc);
            long padded = chunkSize + (chunkSize & 1u);
            long next = offset + 8L + padded;
            if (next > bytes.Length)
            {
                break;
            }

            offset = (int)next;
        }

        return chunks;
    }

    private static List<string> ReadIsoBmffBoxTypes(byte[] bytes)
    {
        var boxes = new List<string>();
        long offset = 0;
        while (offset + 8 <= bytes.Length)
        {
            int start = (int)offset;
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(start, 4));
            boxes.Add(Encoding.ASCII.GetString(bytes, start + 4, 4));
            long headerSize;
            long boxSize;
            if (size32 == 1)
            {
                if (offset + 16 > bytes.Length)
                {
                    break;
                }

                ulong largeSize = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(start + 8, 8));
                headerSize = 16;
                boxSize = (long)largeSize;
            }
            else if (size32 == 0)
            {
                headerSize = 8;
                boxSize = bytes.Length - offset;
            }
            else
            {
                headerSize = 8;
                boxSize = size32;
            }

            if (boxSize < headerSize || offset + boxSize > bytes.Length)
            {
                break;
            }

            offset += boxSize;
        }

        return boxes;
    }

    private string CreateArchive(params (string Name, byte[] Content)[] entries)
    {
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach ((string name, byte[] content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                entryStream.Write(content);
            }
        }

        _createdArchives.Add(path);
        return path;
    }
}
