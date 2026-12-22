using System.IO.Compression;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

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
