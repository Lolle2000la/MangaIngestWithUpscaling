using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Testing;

namespace MangaIngestWithUpscaling.Shared.Tests.Constants;

public class ImageConstantsTests
{
    [Fact]
    public void DetectImageFormatFromHeader_DetectsJpeg()
    {
        byte[] jpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
        var result = ImageConstants.DetectImageFormatFromHeader(jpegHeader);
        Assert.Equal(ImageFormat.Jpeg, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsPng()
    {
        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var result = ImageConstants.DetectImageFormatFromHeader(pngHeader);
        Assert.Equal(ImageFormat.Png, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsWebp()
    {
        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46, // RIFF
            0x00,
            0x00,
            0x00,
            0x00, // file size (placeholder)
            0x57,
            0x45,
            0x42,
            0x50, // WEBP
        ];
        var result = ImageConstants.DetectImageFormatFromHeader(webpHeader);
        Assert.Equal(ImageFormat.Webp, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsBmp()
    {
        byte[] bmpHeader = [0x42, 0x4D, 0x00, 0x00];
        var result = ImageConstants.DetectImageFormatFromHeader(bmpHeader);
        Assert.Equal(ImageFormat.Bmp, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsTiffLittleEndian()
    {
        byte[] tiffHeader = [0x49, 0x49, 0x2A, 0x00];
        var result = ImageConstants.DetectImageFormatFromHeader(tiffHeader);
        Assert.Equal(ImageFormat.Tiff, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsTiffBigEndian()
    {
        byte[] tiffHeader = [0x4D, 0x4D, 0x00, 0x2A];
        var result = ImageConstants.DetectImageFormatFromHeader(tiffHeader);
        Assert.Equal(ImageFormat.Tiff, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsAvif()
    {
        byte[] avifHeader =
        [
            0x00,
            0x00,
            0x00,
            0x20, // size
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x61,
            0x76,
            0x69,
            0x66, // avif
        ];
        var result = ImageConstants.DetectImageFormatFromHeader(avifHeader);
        Assert.Equal(ImageFormat.Avif, result);
    }

    [Theory]
    [InlineData("avif")]
    [InlineData("avis")]
    public void DetectImageFormatFromHeader_DetectsAvifMajorBrand(string majorBrand)
    {
        byte[] avifHeader =
        [
            0x00,
            0x00,
            0x00,
            0x10, // size = 16
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x00,
            0x00,
            0x00,
            0x00, // major brand, filled from the case below
            0x00,
            0x00,
            0x00,
            0x00, // minor version 0
        ];
        System.Text.Encoding.ASCII.GetBytes(majorBrand).CopyTo(avifHeader, 8);

        var result = ImageConstants.DetectImageFormatFromHeader(avifHeader);
        Assert.Equal(ImageFormat.Avif, result);
    }

    [Theory]
    [InlineData("avif")]
    [InlineData("avis")]
    public void DetectImageFormatFromHeader_DetectsAvifCompatibleBrandAtOffset16(
        string compatibleBrand
    )
    {
        // ISO-BMFF ftyp: size, 'ftyp', major brand (8-11), minor version (12-15), then
        // compatible brands from offset 16. A spec-valid AVIF need not carry avif as major brand,
        // so the major brand is always mif1 here and only the compatible brand varies.
        byte[] avifHeader =
        [
            0x00,
            0x00,
            0x00,
            0x14, // size = 20
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x6D,
            0x69,
            0x66,
            0x31, // mif1 major brand
            0x00,
            0x00,
            0x00,
            0x00, // minor version 0
            0x00,
            0x00,
            0x00,
            0x00, // compatible brand, filled from the case below
        ];
        System.Text.Encoding.ASCII.GetBytes(compatibleBrand).CopyTo(avifHeader, 16);

        var result = ImageConstants.DetectImageFormatFromHeader(avifHeader);
        Assert.Equal(ImageFormat.Avif, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_ReturnsNullForCompatibleBrandOutsideFtypBox()
    {
        // Declared ftyp size 20 covers offsets 0-19 only; the avif brand at offset 20 lies outside
        // the box and must not be scanned.
        byte[] avifHeader =
        [
            0x00,
            0x00,
            0x00,
            0x14, // size = 20
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x6D,
            0x69,
            0x66,
            0x31, // mif1 major brand
            0x00,
            0x00,
            0x00,
            0x00, // minor version 0
            0x6D,
            0x69,
            0x66,
            0x31, // mif1 compatible (offset 16, inside box)
            0x61,
            0x76,
            0x69,
            0x66, // avif outside box (offset 20)
        ];

        var result = ImageConstants.DetectImageFormatFromHeader(avifHeader);
        Assert.Null(result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_ReturnsNullWhenFtypBoxSizeIsBelowHeader()
    {
        // A declared size under the 16-byte ftyp header carries no compatible brands.
        byte[] avifHeader =
        [
            0x00,
            0x00,
            0x00,
            0x0C, // size = 12
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x6D,
            0x69,
            0x66,
            0x31, // mif1 major brand
            0x00,
            0x00,
            0x00,
            0x00, // minor version 0
            0x61,
            0x76,
            0x69,
            0x66, // avif at offset 16 (outside declared box)
        ];

        var result = ImageConstants.DetectImageFormatFromHeader(avifHeader);
        Assert.Null(result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsAvifCompatibleBrandBeyondFirstSlot()
    {
        byte[] avifHeader =
        [
            0x00,
            0x00,
            0x00,
            0x1C, // size = 28
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x6D,
            0x69,
            0x66,
            0x31, // mif1 major brand
            0x00,
            0x00,
            0x00,
            0x00, // minor version 0
            0x6D,
            0x69,
            0x66,
            0x31, // mif1 compatible
            0x61,
            0x76,
            0x69,
            0x66, // avif compatible (offset 20)
            0x6D,
            0x69,
            0x61,
            0x66, // miaf compatible
        ];

        var result = ImageConstants.DetectImageFormatFromHeader(avifHeader);
        Assert.Equal(ImageFormat.Avif, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsAvifMajorBrandFromTwelveBytePrefix()
    {
        // Only the 8-byte box header plus the 4-byte major brand are present; declared box size
        // is a valid 16 bytes (within the cap), so lenient detection accepts the major brand.
        byte[] twelveBytePrefix =
        [
            0x00,
            0x00,
            0x00,
            0x10, // size = 16
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x61,
            0x76,
            0x69,
            0x66, // major brand avif
        ];

        var result = ImageConstants.DetectImageFormatFromHeader(twelveBytePrefix);

        Assert.Equal(ImageFormat.Avif, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsAvifWithExtendedSizeFtyp()
    {
        byte[] avif = StructuralImageFixtures.AvifWithExtendedSizeFtyp();

        Assert.Equal(ImageFormat.Avif, ImageConstants.DetectImageFormatFromHeader(avif));
        using var stream = new MemoryStream(avif);
        Assert.Equal(ImageFormat.Avif, ImageConstants.DetectImageFormatFromStream(stream));
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsAvifWithZeroSizeFtyp()
    {
        // size == 0 means the ftyp box runs to the end of the available bytes.
        byte[] zeroSizeFtyp =
        [
            0x00,
            0x00,
            0x00,
            0x00, // size = 0 (to end)
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x6D,
            0x69,
            0x66,
            0x31, // major brand mif1
            0x00,
            0x00,
            0x00,
            0x00, // minor version
            0x61,
            0x76,
            0x69,
            0x66, // compatible brand avif
        ];

        Assert.Equal(ImageFormat.Avif, ImageConstants.DetectImageFormatFromHeader(zeroSizeFtyp));
        using var stream = new MemoryStream(zeroSizeFtyp);
        Assert.Equal(ImageFormat.Avif, ImageConstants.DetectImageFormatFromStream(stream));
    }

    [Theory]
    [InlineData(ImageConstants.MaxFtypBoxBytes - 4, ImageFormat.Avif)]
    [InlineData(ImageConstants.MaxFtypBoxBytes, null)]
    public void DetectImageFormatFromHeader_ScansFtypBrandsOnlyWithinCap(
        int avifBrandOffset,
        ImageFormat? expected
    )
    {
        // Declared ftyp size exceeds the 64 KiB cap. Compatible brands scan stops at the cap, so
        // a brand slot just inside it (absolute offset 65532) is seen and one at the cap boundary
        // (65536) is not.
        const int declaredBoxSize = ImageConstants.MaxFtypBoxBytes + 8;
        int length = avifBrandOffset + 4;
        byte[] bytes = new byte[length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(
            bytes.AsSpan(0, 4),
            (uint)declaredBoxSize
        );
        System.Text.Encoding.ASCII.GetBytes("ftyp").CopyTo(bytes, 4);
        System.Text.Encoding.ASCII.GetBytes("mif1").CopyTo(bytes, 8);
        for (int offset = 16; offset + 4 <= length; offset += 4)
        {
            System.Text.Encoding.ASCII.GetBytes("mif1").CopyTo(bytes, offset);
        }

        System.Text.Encoding.ASCII.GetBytes("avif").CopyTo(bytes, avifBrandOffset);

        var result = ImageConstants.DetectImageFormatFromHeader(bytes);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_ReturnsNullForUnknownFormat()
    {
        byte[] unknownHeader = [0x00, 0x00, 0x00, 0x00];
        var result = ImageConstants.DetectImageFormatFromHeader(unknownHeader);
        Assert.Null(result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_ReturnsNullForInsufficientBytes()
    {
        byte[] tooShort = [0xFF];
        var result = ImageConstants.DetectImageFormatFromHeader(tooShort);
        Assert.Null(result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_ReturnsNullForEmptyArray()
    {
        byte[] empty = [];
        var result = ImageConstants.DetectImageFormatFromHeader(empty);
        Assert.Null(result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DetectsAvifCompatibleBrandBeyondOffset60()
    {
        byte[] avifBytes = StructuralImageFixtures.AvifWithLargeFtypBox();

        var result = ImageConstants.DetectImageFormatFromHeader(avifBytes);

        Assert.Equal(ImageFormat.Avif, result);
    }

    [Fact]
    public void DetectImageFormatFromHeader_DoesNotDetectBrandBeyondSuppliedSpan()
    {
        // The compatible brand sits at offset 80 in a 128-byte ftyp box; a short 64-byte prefix
        // does not contain it and must not be guessed.
        byte[] avifBytes = StructuralImageFixtures.AvifWithLargeFtypBox();

        var result = ImageConstants.DetectImageFormatFromHeader(avifBytes.AsSpan(0, 64));

        Assert.Null(result);
    }

    [Fact]
    public void DetectImageFormatFromFile_DetectsCompatibleBrandBeyondOffset60()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tempFile, StructuralImageFixtures.AvifWithLargeFtypBox());

            var result = ImageConstants.DetectImageFormatFromFile(tempFile);

            Assert.Equal(ImageFormat.Avif, result);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectImageFormatFromStream_DetectsCompatibleBrandBeyondOffset60()
    {
        using var stream = new MemoryStream(StructuralImageFixtures.AvifWithLargeFtypBox());

        var result = ImageConstants.DetectImageFormatFromStream(stream);

        Assert.Equal(ImageFormat.Avif, result);
    }

    [Fact]
    public void DetectImageFormatFromFile_ReturnsNullForNonExistentFile()
    {
        var result = ImageConstants.DetectImageFormatFromFile("/nonexistent/file.jpg");
        Assert.Null(result);
    }

    [Fact]
    public void DetectImageFormatFromFile_DetectsJpegFile()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            byte[] jpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
            File.WriteAllBytes(tempFile, jpegHeader);

            var result = ImageConstants.DetectImageFormatFromFile(tempFile);
            Assert.Equal(ImageFormat.Jpeg, result);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectImageFormatFromFile_DetectsPngFile()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            File.WriteAllBytes(tempFile, pngHeader);

            var result = ImageConstants.DetectImageFormatFromFile(tempFile);
            Assert.Equal(ImageFormat.Png, result);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectImageFormatFromFile_DetectsWebpFile()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            byte[] webpHeader =
            [
                0x52,
                0x49,
                0x46,
                0x46,
                0x00,
                0x00,
                0x00,
                0x00,
                0x57,
                0x45,
                0x42,
                0x50,
            ];
            File.WriteAllBytes(tempFile, webpHeader);

            var result = ImageConstants.DetectImageFormatFromFile(tempFile);
            Assert.Equal(ImageFormat.Webp, result);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectImageFormatFromFile_DetectsCompatibleBrandAvif()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            // ftyp size 28, mif1 major brand, avif compatible brand at offset 20: beyond the old
            // 16-byte header read.
            byte[] avifHeader =
            [
                0x00,
                0x00,
                0x00,
                0x1C, // size = 28
                0x66,
                0x74,
                0x79,
                0x70, // ftyp
                0x6D,
                0x69,
                0x66,
                0x31, // mif1 major brand
                0x00,
                0x00,
                0x00,
                0x00, // minor version 0
                0x6D,
                0x69,
                0x66,
                0x31, // mif1 compatible (offset 16)
                0x61,
                0x76,
                0x69,
                0x66, // avif compatible (offset 20)
                0x6D,
                0x69,
                0x61,
                0x66, // miaf compatible
            ];
            File.WriteAllBytes(tempFile, avifHeader);

            var result = ImageConstants.DetectImageFormatFromFile(tempFile);
            Assert.Equal(ImageFormat.Avif, result);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void EveryImageFormatMember_IsReachableThroughTheFormatTable()
    {
        HashSet<ImageFormat> reachable = ImageConstants.FormatByExtension.Values.ToHashSet();

        Assert.Equal(Enum.GetValues<ImageFormat>().Order(), reachable.Order());
    }

    [Fact]
    public void EveryImageFormatMember_CanonicalExtensionIsSupported()
    {
        foreach (ImageFormat format in Enum.GetValues<ImageFormat>())
        {
            Assert.True(
                ImageConstants.SupportedImageExtensions.Contains(
                    ImageConstants.ToExtension(format)
                ),
                $"Canonical extension {ImageConstants.ToExtension(format)} for {format} is not in SupportedImageExtensions."
            );
        }
    }

    [Fact]
    public void EverySupportedExtension_ResolvesToAFormat()
    {
        foreach (string extension in ImageConstants.SupportedImageExtensions)
        {
            Assert.True(
                ImageConstants.TryGetFormatForExtension(extension, out _),
                $"Supported extension {extension} has no mapped format."
            );
        }
    }

    [Fact]
    public void TryGetFormatForExtension_ForCanonicalExtension_RoundTrips()
    {
        foreach (ImageFormat format in Enum.GetValues<ImageFormat>())
        {
            Assert.True(
                ImageConstants.TryGetFormatForExtension(
                    ImageConstants.ToExtension(format),
                    out ImageFormat resolved
                )
            );
            Assert.Equal(format, resolved);
        }
    }

    [Fact]
    public void SupportedImageExtensions_WhenComparedWithFormatTable_Agree()
    {
        Assert.Equal(
            ImageConstants.FormatByExtension.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase),
            ImageConstants.SupportedImageExtensions.OrderBy(
                k => k,
                StringComparer.OrdinalIgnoreCase
            )
        );
    }
}
