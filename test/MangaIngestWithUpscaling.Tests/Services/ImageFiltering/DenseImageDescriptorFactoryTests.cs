using MangaIngestWithUpscaling.Services.ImageFiltering;
using NetVips;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

public class DenseImageDescriptorFactoryTests
{
    [Fact]
    public void CreateFromImageBytes_FlattensAlphaOntoWhiteBeforeComputingLuminance()
    {
        const int size = 256;
        byte[] rgba = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int offset = ((y * size) + x) * 4;
                rgba[offset] = 255;
                rgba[offset + 1] = 0;
                rgba[offset + 2] = 0;
                // Top half fully transparent; bottom half opaque pure red.
                rgba[offset + 3] = y < size / 2 ? (byte)0 : (byte)255;
            }
        }

        byte[] png = EncodePng(rgba, size, size, bands: 4);
        DenseImageDescriptor descriptor = DenseImageDescriptorFactory.CreateFromImageBytes(png);

        // Transparent red composited on white is white (luma 255); opaque red is 0.299*255 = 76.245.
        Assert.InRange(descriptor.Luma256[(40 * size) + 128], 254, 255);
        Assert.InRange(descriptor.Luma256[(200 * size) + 128], 75, 77);
    }

    [Fact]
    public void CreateFromImageBytes_ReadsRgbBandsInRec601LumaOrder()
    {
        const int size = 256;
        byte[] rgb = new byte[size * size * 3];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int offset = ((y * size) + x) * 3;
                if (x < 85)
                {
                    rgb[offset] = 255; // red -> 0.299 * 255 = 76.245
                }
                else if (x < 170)
                {
                    rgb[offset + 1] = 255; // green -> 0.587 * 255 = 149.685
                }
                else
                {
                    rgb[offset + 2] = 255; // blue -> 0.114 * 255 = 29.07
                }
            }
        }

        byte[] png = EncodePng(rgb, size, size, bands: 3);
        DenseImageDescriptor descriptor = DenseImageDescriptorFactory.CreateFromImageBytes(png);

        Assert.InRange(descriptor.Luma256[(128 * size) + 42], 75, 77);
        Assert.InRange(descriptor.Luma256[(128 * size) + 127], 149, 151);
        Assert.InRange(descriptor.Luma256[(128 * size) + 212], 28, 30);
    }

    [Fact]
    public void CreateFromImageBytes_HandlesGrayscaleAndFlattenedGrayAlpha()
    {
        const int size = 256;
        byte[] gray = Enumerable.Repeat((byte)128, size * size).ToArray();
        byte[] grayPng = Image
            .NewFromMemory(gray, size, size, 1, Enums.BandFormat.Uchar)
            .PngsaveBuffer();

        DenseImageDescriptor grayDescriptor = DenseImageDescriptorFactory.CreateFromImageBytes(
            grayPng
        );
        Assert.InRange(grayDescriptor.Luma256[0], 127, 129);
        Assert.Equal(DenseImageClass.Empty, grayDescriptor.Class);

        // 2-band gray+alpha: alpha 0 becomes white (255), opaque background stays 128.
        byte[] grayAlpha = new byte[size * size * 2];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int offset = ((y * size) + x) * 2;
                grayAlpha[offset] = 128;
                grayAlpha[offset + 1] = y < size / 2 ? (byte)0 : (byte)255;
            }
        }

        byte[] grayAlphaPng = EncodePng(grayAlpha, size, size, bands: 2);
        DenseImageDescriptor converted = DenseImageDescriptorFactory.CreateFromImageBytes(
            grayAlphaPng
        );
        Assert.InRange(converted.Luma256[(40 * size) + 128], 254, 255);
        Assert.InRange(converted.Luma256[(200 * size) + 128], 127, 129);
    }

    [Fact]
    public void CreateCoarseDescriptor_ResamplesDirectlyAndMatchesFullDescriptorCoarseGrid()
    {
        byte[] image = CreateNoiseRgbImage(200, 300, seed: 17);
        DenseImageDescriptor full = DenseImageDescriptorFactory.CreateFromImageBytes(image);
        byte[] coarseBlob = DenseImageDescriptorFactory.CreateCoarseDescriptorFromBytes(image);

        Assert.Equal(CoarseDescriptorCodec.Length, coarseBlob.Length);
        Assert.True(
            CoarseDescriptorCodec.TryParse(
                coarseBlob,
                out DenseImageClass imageClass,
                out byte[]? grid
            )
        );
        Assert.Equal(full.Class, imageClass);
        Assert.Equal(full.Coarse16, grid);

        // The coarse grid must be resampled directly from the image, not box-averaged from the
        // 512 grid (the study measured a 2.4x larger error for the box-average derivation).
        byte[] boxAverage = new byte[16 * 16];
        for (int by = 0; by < 16; by++)
        {
            for (int bx = 0; bx < 16; bx++)
            {
                long sum = 0;
                for (int y = 0; y < 32; y++)
                {
                    for (int x = 0; x < 32; x++)
                    {
                        sum += full.Luma512[((by * 32) + y) * 512 + (bx * 32) + x];
                    }
                }

                boxAverage[(by * 16) + bx] = (byte)Math.Round(sum / 1024.0);
            }
        }

        Assert.NotEqual(boxAverage, full.Coarse16);
    }

    [Fact]
    public void BlankWhiteAndBlackImagesAreEmpty()
    {
        foreach (byte value in new byte[] { 0, 255 })
        {
            byte[] pixels = Enumerable.Repeat(value, 128 * 128).ToArray();
            byte[] png = Image
                .NewFromMemory(pixels, 128, 128, 1, Enums.BandFormat.Uchar)
                .PngsaveBuffer();

            DenseImageDescriptor descriptor = DenseImageDescriptorFactory.CreateFromImageBytes(png);
            Assert.Equal(DenseImageClass.Empty, descriptor.Class);
            Assert.Equal(
                DenseImageClass.Empty,
                DenseImageDescriptorFactory.ClassifyImageBytes(png)
            );
            Assert.All(descriptor.Luma512, b => Assert.Equal((byte)0, b));
        }
    }

    [Fact]
    public void NearBlackAndLowInkSyntheticImagesClassifyIntoTheirBranches()
    {
        byte[] nearBlack = CreateNearBlackPng(out DenseImageDescriptor nearBlackDescriptor);
        Assert.Equal(DenseImageClass.NearBlack, nearBlackDescriptor.Class);
        Assert.Equal(
            DenseImageClass.NearBlack,
            DenseImageDescriptorFactory.ClassifyImageBytes(nearBlack)
        );
        Assert.Contains(nearBlackDescriptor.Luma512Crop, b => b != 0);

        byte[] lowInk = CreateLowInkPng(out DenseImageDescriptor lowInkDescriptor);
        Assert.Equal(DenseImageClass.LowInk, lowInkDescriptor.Class);
        Assert.Equal(
            DenseImageClass.LowInk,
            DenseImageDescriptorFactory.ClassifyImageBytes(lowInk)
        );
    }

    internal static byte[] CreateNearBlackPng(out DenseImageDescriptor descriptor)
    {
        const int size = 256;
        byte[] rgb = new byte[size * size * 3];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int offset = ((y * size) + x) * 3;
                bool lightBlock =
                    (x >= 200 && x < 240 && y >= 20 && y < 50)
                    || (x >= 20 && x < 30 && y >= 100 && y < 230);
                byte value = lightBlock ? (byte)(235 + ((x + y) % 20)) : (byte)((x + y) % 12);
                rgb[offset] = value;
                rgb[offset + 1] = value;
                rgb[offset + 2] = value;
            }
        }

        byte[] png = EncodePng(rgb, size, size, bands: 3);
        descriptor = DenseImageDescriptorFactory.CreateFromImageBytes(png);
        return png;
    }

    internal static byte[] CreateLowInkPng(out DenseImageDescriptor descriptor)
    {
        const int size = 256;
        byte[] rgb = new byte[size * size * 3];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int offset = ((y * size) + x) * 3;
                // 16x8 dark blob = 128 / 65536 = 0.195% ink, inside the LowInk band.
                bool dark = x >= 220 && x < 236 && y >= 150 && y < 158;
                byte value = dark ? (byte)(2 + ((x + y) % 18)) : (byte)(235 + ((x + y) % 19));
                rgb[offset] = value;
                rgb[offset + 1] = value;
                rgb[offset + 2] = value;
            }
        }

        byte[] png = EncodePng(rgb, size, size, bands: 3);
        descriptor = DenseImageDescriptorFactory.CreateFromImageBytes(png);
        return png;
    }

    internal static byte[] CreateNoiseRgbImage(int width, int height, int seed)
    {
        byte[] rgb = new byte[width * height * 3];
        uint state = (uint)seed;
        for (int i = 0; i < width * height; i++)
        {
            state = unchecked((state * 1664525u) + 1013904223u);
            byte value = (byte)(state >> 24);
            rgb[(i * 3) + 0] = value;
            rgb[(i * 3) + 1] = (byte)(value ^ 0x5A);
            rgb[(i * 3) + 2] = (byte)(state >> 16);
        }

        return EncodePng(rgb, width, height, bands: 3);
    }

    private static byte[] EncodePng(byte[] pixels, int width, int height, int bands)
    {
        using Image image = Image.NewFromMemory(
            pixels,
            width,
            height,
            bands,
            Enums.BandFormat.Uchar
        );
        return image.PngsaveBuffer();
    }
}
