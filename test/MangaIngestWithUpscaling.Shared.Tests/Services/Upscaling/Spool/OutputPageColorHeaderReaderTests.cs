using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using NetVips;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

/// <summary>
///     Pins <see cref="PageImageHeaderReader.ReadOutputColorRepresentationFromZipEntry" /> against
///     real encode → read cycles. The image bytes are built at test time by mirroring
///     <c>OnnxUpscaleEngine.WriteUpscaledPage</c>/<c>SaveImage</c>, so no fixture assets are
///     committed and the probe stays honest about what each format's header actually records.
/// </summary>
public class OutputPageColorHeaderReaderTests : IDisposable
{
    private readonly string _root = Directory
        .CreateTempSubdirectory("output_page_color_header")
        .FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".png")]
    public void MonoOutput_JpegAndPng_HeadersProveMono(string extension)
    {
        Assert.Equal(
            PageHeaderColorRepresentation.Mono,
            ReadRepresentation(grayscale: true, extension)
        );
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".png")]
    public void ColourOutput_JpegAndPng_HeadersReportColor(string extension)
    {
        Assert.Equal(
            PageHeaderColorRepresentation.Color,
            ReadRepresentation(grayscale: false, extension)
        );
    }

    [Theory]
    [InlineData(".webp")]
    [InlineData(".avif")]
    public void WebpAndAvif_MonoAndColour_AreIndistinguishableFromTheHeader(string extension)
    {
        // Documented limitation: WebP (VP8/VP8L) and AVIF (av1C/pixi) headers do not record
        // mono-vs-colour — a mono page encoded through them reads back as 3-band sRGB, exactly
        // like a colour one. If an encoder ever starts recording the distinction, the Mono
        // assertion below fails and we can promote these formats out of Indistinguishable.
        Assert.Equal(
            PageHeaderColorRepresentation.Indistinguishable,
            ReadRepresentation(grayscale: true, extension)
        );
        Assert.Equal(
            PageHeaderColorRepresentation.Indistinguishable,
            ReadRepresentation(grayscale: false, extension)
        );
    }

    [Fact]
    public void CorruptEntryBytes_DegradeToUnreadable()
    {
        string zipPath = Path.Combine(_root, "corrupt.cbz");
        using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = zip.CreateEntry("001.png");
            using Stream stream = entry.Open();
            stream.Write([1, 2, 3, 4]);
        }

        using ZipArchive read = ZipFile.OpenRead(zipPath);
        PageHeaderColorRepresentation representation =
            PageImageHeaderReader.ReadOutputColorRepresentationFromZipEntry(
                read.GetEntry("001.png")!
            );

        Assert.Equal(PageHeaderColorRepresentation.Unreadable, representation);
    }

    /// <summary>
    ///     Encodes a page the way <c>OnnxUpscaleEngine</c> writes one and reads the colour
    ///     representation back from a zip entry holding the encoded bytes.
    /// </summary>
    private PageHeaderColorRepresentation ReadRepresentation(bool grayscale, string extension)
    {
        byte[] pageBytes = EncodePage(grayscale, extension);
        string entryName = "001" + extension;
        string zipPath = Path.Combine(_root, $"archive-{Guid.NewGuid():N}.cbz");
        using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName);
            using Stream stream = entry.Open();
            stream.Write(pageBytes);
        }

        using ZipArchive read = ZipFile.OpenRead(zipPath);
        return PageImageHeaderReader.ReadOutputColorRepresentationFromZipEntry(
            read.GetEntry(entryName)!
        );
    }

    /// <summary>
    ///     Mirrors <c>OnnxUpscaleEngine.WriteUpscaledPage</c>: a 3-band sRGB image built from
    ///     pixels, with a <c>Colourspace(Bw)</c> sibling for grayscale pages, saved with the same
    ///     per-format calls <c>SaveImage</c> uses.
    /// </summary>
    private byte[] EncodePage(bool grayscale, string extension)
    {
        const int size = 32;
        byte[] pixels = new byte[size * size * 3];
        for (int i = 0; i < pixels.Length; i += 3)
        {
            if (grayscale)
            {
                // Neutral grey source: every channel identical, so any colour cast in the output
                // would come from the pipeline, not the input.
                pixels[i] = 128;
                pixels[i + 1] = 128;
                pixels[i + 2] = 128;
            }
            else
            {
                // Saturated split channels: an unmistakable colour page under any colourspace.
                pixels[i] = 255;
                pixels[i + 1] = 0;
                pixels[i + 2] = 0;
            }
        }

        using Image outImage = Image.NewFromMemory(pixels, size, size, 3, Enums.BandFormat.Uchar);
        if (outImage.HasAlpha())
        {
            throw new InvalidOperationException(
                "Fixture image unexpectedly carries an alpha band."
            );
        }

        // Same as WriteUpscaledPage: label the 3-band buffer as sRGB before any encode.
        using Image srgbImg = outImage.Copy(interpretation: Enums.Interpretation.Srgb);

        string path = Path.Combine(_root, $"page-{Guid.NewGuid():N}{extension}");
        if (grayscale)
        {
            // True luminance, same as the engine: Colourspace(Bw) on the sRGB sibling.
            using Image bwImg = srgbImg.Colourspace(Enums.Interpretation.Bw);
            if (bwImg.Bands != 1)
            {
                throw new InvalidOperationException(
                    $"Expected a 1-band Bw fixture, got {bwImg.Bands} bands."
                );
            }

            SaveImage(bwImg, path, extension);
        }
        else
        {
            SaveImage(srgbImg, path, extension);
        }

        return File.ReadAllBytes(path);
    }

    private static void SaveImage(Image image, string outputPath, string extension)
    {
        switch (extension)
        {
            case ".jpg":
                image.Jpegsave(outputPath, q: 85);
                break;
            case ".png":
                image.Pngsave(outputPath);
                break;
            case ".webp":
                image.Webpsave(outputPath, q: 80);
                break;
            case ".avif":
                image.Heifsave(outputPath, q: 80, compression: Enums.ForeignHeifCompression.Av1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(extension), extension, null);
        }
    }
}
