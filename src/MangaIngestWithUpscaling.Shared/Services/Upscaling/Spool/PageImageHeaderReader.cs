using System.IO.Compression;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     What a page's image header says about whether the saved page is monochrome or colour.
///     The values differ in how much the header can be trusted, because not every container
///     format records the distinction at all.
/// </summary>
public enum PageHeaderColorRepresentation
{
    /// <summary>
    ///     The header proves a 1-band/grayscale encoding: libvips reports one band, or the
    ///     Bw/Grey16 interpretation. Only formats whose headers keep band count (JPEG, PNG)
    ///     produce this for a genuinely mono page.
    /// </summary>
    Mono,

    /// <summary>
    ///     A format whose header authoritatively encodes channel count (JPEG/PNG) reports 3+
    ///     bands/colour. The page really is a colour encoding.
    /// </summary>
    Color,

    /// <summary>
    ///     The header is readable, but the format does not expose the model's output encoding:
    ///     WebP (lossy and lossless) and AVIF both read back as 3-band sRGB whether the saved
    ///     page was mono or colour, so the header carries no usable mono-vs-colour distinction
    ///     (verified empirically with NetVips 3.2.0 + libvips 8.18.8). Callers must fall back
    ///     to another signal, such as the old-vs-fixed classification of the page, rather than
    ///     treating this as Mono or Color.
    /// </summary>
    Indistinguishable,

    /// <summary>
    ///     The entry header could not be read or decoded at all. Callers must treat the page as
    ///     transient/unverified — never as Mono or Indistinguishable — and retry or fall back
    ///     through whatever path a missing header would take.
    /// </summary>
    Unreadable,
}

/// <summary>
///     Cheap header-only page metadata read shared by the local whole-CBZ planner and the streamed
///     worker planner, used when preprocessing did not report metadata for a page. Dimensions come
///     from the image header via libvips random access (no pixel decode). Grayscale is only reported
///     as definitive when the header itself says so (one band, or the Bw/Grey16 interpretation); any
///     other header is marked unknown and low-confidence, which keeps the page a singleton in the
///     plan. A header read failure degrades the same way rather than failing the chapter.
/// </summary>
public static class PageImageHeaderReader
{
    /// <summary>Metadata for a page whose header could not be read or reported no usable shape.</summary>
    public static PageImageMetadata Unknown { get; } =
        new(0, 0, IsGrayscale: null, HasConfidence: false);

    /// <summary>
    ///     Reads the header of an image file on disk. <paramref name="definitiveGrayscaleIsConfident" />
    ///     controls whether a definitive grayscale header is trusted as confident metadata (the
    ///     streamed worker does) or still reported as low-confidence (the local engine treats every
    ///     header-only read conservatively).
    /// </summary>
    public static PageImageMetadata ReadFromPath(
        string path,
        ILogger? logger = null,
        bool definitiveGrayscaleIsConfident = true
    )
    {
        try
        {
            using NetVips.Image image = NetVips.Image.NewFromFile(
                path,
                access: NetVips.Enums.Access.Random
            );
            return FromImage(image, definitiveGrayscaleIsConfident);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(
                ex,
                "Could not read the image header of {Path}; keeping the page in its original order.",
                path
            );
            return Unknown;
        }
    }

    /// <summary>
    ///     Reads the header of a zip entry without extracting it first. See
    ///     <see cref="ReadFromPath" /> for the confidence parameter.
    /// </summary>
    public static PageImageMetadata ReadFromZipEntry(
        ZipArchiveEntry entry,
        ILogger? logger = null,
        bool definitiveGrayscaleIsConfident = true
    )
    {
        try
        {
            using Stream stream = entry.Open();
            using NetVips.Image image = NetVips.Image.NewFromStream(
                stream,
                access: NetVips.Enums.Access.Random
            );
            return FromImage(image, definitiveGrayscaleIsConfident);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(
                ex,
                "Could not read header metadata for page {Entry}; it will run as a singleton.",
                entry.FullName
            );
            return Unknown;
        }
    }

    /// <summary>
    ///     Reads a spooled output page's header to decide whether the saved page is mono or
    ///     colour, or whether the format makes that question unanswerable from the header alone.
    /// </summary>
    public static PageHeaderColorRepresentation ReadOutputColorRepresentationFromZipEntry(
        ZipArchiveEntry entry,
        ILogger? logger = null
    )
    {
        try
        {
            using Stream stream = entry.Open();
            using NetVips.Image image = NetVips.Image.NewFromStream(
                stream,
                access: NetVips.Enums.Access.Random
            );

            if (
                image.Bands == 1
                || image.Interpretation
                    is NetVips.Enums.Interpretation.Bw
                        or NetVips.Enums.Interpretation.Grey16
            )
            {
                return PageHeaderColorRepresentation.Mono;
            }

            if (image.Bands >= 3)
            {
                // JPEG/PNG headers authoritatively record the band count, so 3+ bands means the
                // saved page really is colour. WebP (VP8/VP8L) and AVIF (av1C/pixi) do not: a
                // mono page saved through them reads back as 3-band sRGB, exactly like a colour
                // one, so their header cannot answer the question. Callers must fall back to
                // another signal (the old-vs-fixed classification of the page) for those
                // extensions instead of guessing from the header.
                string extension = Path.GetExtension(entry.FullName);
                return
                    extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                    ? PageHeaderColorRepresentation.Color
                    : PageHeaderColorRepresentation.Indistinguishable;
            }

            // Two-band (or other unusual) encodings are not what the upscaler writes; treat the
            // header as unable to answer rather than claiming Mono or Color.
            return PageHeaderColorRepresentation.Indistinguishable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(
                ex,
                "Could not read the output colour header of page {Entry}; treating it as unverified.",
                entry.FullName
            );
            return PageHeaderColorRepresentation.Unreadable;
        }
    }

    private static PageImageMetadata FromImage(
        NetVips.Image image,
        bool definitiveGrayscaleIsConfident
    )
    {
        int width = image.Width;
        int height = image.Height;
        if (width <= 0 || height <= 0)
        {
            return Unknown;
        }

        bool definitiveGrayscale =
            image.Bands == 1
            || image.Interpretation
                is NetVips.Enums.Interpretation.Bw
                    or NetVips.Enums.Interpretation.Grey16;
        return definitiveGrayscale
            ? new PageImageMetadata(
                width,
                height,
                IsGrayscale: true,
                HasConfidence: definitiveGrayscaleIsConfident
            )
            : new PageImageMetadata(width, height, IsGrayscale: null, HasConfidence: false);
    }
}
