namespace MangaIngestWithUpscaling.Shared.Constants;

/// <summary>
/// Constants related to image processing and formats
/// </summary>
public static class ImageConstants
{
    /// <summary>
    /// Accepted extension to canonical format. Aliases (.jpeg/.jpg, .tif/.tiff) share a format.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, ImageFormat> FormatByExtension =
        new Dictionary<string, ImageFormat>(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = ImageFormat.Jpeg,
            [".jpeg"] = ImageFormat.Jpeg,
            [".png"] = ImageFormat.Png,
            [".webp"] = ImageFormat.Webp,
            [".bmp"] = ImageFormat.Bmp,
            [".tiff"] = ImageFormat.Tiff,
            [".tif"] = ImageFormat.Tiff,
            [".avif"] = ImageFormat.Avif,
        };

    /// <summary>
    /// File extensions for supported image formats. Keep in agreement with
    /// <see cref="FormatByExtension"/>; guarded by
    /// <c>ImageConstantsTests.SupportedImageExtensions_WhenComparedWithFormatTable_Agree</c>.
    /// </summary>
    public static readonly HashSet<string> SupportedImageExtensions = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".bmp",
        ".tiff",
        ".tif",
        ".avif",
    };

    /// <summary>
    /// MIME type mappings for supported image formats, derived from <see cref="FormatByExtension"/>.
    /// </summary>
    public static readonly Dictionary<string, string> MimeTypeMapping =
        FormatByExtension.ToDictionary(
            entry => entry.Key,
            entry => MimeTypeFor(entry.Value),
            StringComparer.OrdinalIgnoreCase
        );

    /// <summary>
    /// Gets the MIME type for a given file extension
    /// </summary>
    /// <param name="extension">File extension (with or without dot)</param>
    /// <returns>MIME type or null if not supported</returns>
    public static string? GetMimeTypeFromExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension))
            return null;

        if (!extension.StartsWith('.'))
            extension = "." + extension;

        return MimeTypeMapping.TryGetValue(extension, out var mimeType) ? mimeType : null;
    }

    /// <summary>
    /// Checks if the given file extension is supported
    /// </summary>
    /// <param name="extension">File extension (with or without dot)</param>
    /// <returns>True if the extension is supported</returns>
    public static bool IsSupportedImageExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension))
            return false;

        extension = extension.ToLowerInvariant();

        if (!extension.StartsWith('.'))
            extension = "." + extension;

        return SupportedImageExtensions.Contains(extension);
    }

    /// <summary>
    /// Checks whether an archive or directory entry name has a supported image extension. This is the
    /// single predicate used to decide whether a file (or a ZIP entry) is a chapter page, so merge,
    /// add-parts and archive validation cannot drift apart. <c>.gif</c> is deliberately rejected
    /// because the validator and magic-byte detector do not support it; <c>.tif</c>/<c>.tiff</c> are
    /// accepted because both do.
    /// </summary>
    /// <param name="fileName">A file name or an archive entry path</param>
    /// <returns>True when the name ends in a supported image extension</returns>
    public static bool IsSupportedImageFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        return IsSupportedImageExtension(GetExtension(fileName));
    }

    private static string GetExtension(string fileName)
    {
        int lastSeparator = Math.Max(fileName.LastIndexOf('/'), fileName.LastIndexOf('\\'));
        ReadOnlySpan<char> name =
            lastSeparator >= 0 ? fileName.AsSpan(lastSeparator + 1) : fileName.AsSpan();
        int dot = name.LastIndexOf('.');
        return dot < 0 ? string.Empty : name[dot..].ToString();
    }

    /// <summary>
    /// Resolves an accepted extension to its canonical format.
    /// </summary>
    /// <param name="extension">File extension (with or without dot)</param>
    /// <param name="format">The format the extension maps to, when this returns true</param>
    /// <returns>True if the extension is a supported image format</returns>
    public static bool TryGetFormatForExtension(string extension, out ImageFormat format)
    {
        if (string.IsNullOrEmpty(extension))
        {
            format = default;
            return false;
        }

        if (!extension.StartsWith('.'))
            extension = "." + extension;

        return FormatByExtension.TryGetValue(extension, out format);
    }

    /// <summary>
    /// Gets the canonical extension for a format.
    /// </summary>
    /// <param name="format">The image format</param>
    /// <returns>The extension, with dot</returns>
    // An ImageFormat value can only come from the sniffer or the alias table, both closed over the
    // enum, so an unnamed value cannot reach these switches. Suppressing CS8524 rather than adding a
    // discard keeps them exhaustive, so CS8509 fails the build when a member is added.
#pragma warning disable CS8524
    public static string ToExtension(ImageFormat format) =>
        format switch
        {
            ImageFormat.Jpeg => ".jpg",
            ImageFormat.Png => ".png",
            ImageFormat.Webp => ".webp",
            ImageFormat.Bmp => ".bmp",
            ImageFormat.Tiff => ".tiff",
            ImageFormat.Avif => ".avif",
        };

    private static string MimeTypeFor(ImageFormat format) =>
        format switch
        {
            ImageFormat.Jpeg => "image/jpeg",
            ImageFormat.Png => "image/png",
            ImageFormat.Webp => "image/webp",
            ImageFormat.Bmp => "image/bmp",
            ImageFormat.Tiff => "image/tiff",
            ImageFormat.Avif => "image/avif",
        };
#pragma warning restore CS8524

    /// <summary>
    /// Detects the image format from the file header (magic bytes)
    /// </summary>
    /// <param name="fileBytes">The first few bytes of the file (at least 12 bytes recommended)</param>
    /// <returns>The detected format, or null if the format is not recognized</returns>
    public static ImageFormat? DetectImageFormatFromHeader(ReadOnlySpan<byte> fileBytes)
    {
        if (fileBytes.Length < 2)
            return null;

        // JPEG: FF D8 FF
        if (
            fileBytes[0] == 0xFF
            && fileBytes[1] == 0xD8
            && fileBytes.Length >= 3
            && fileBytes[2] == 0xFF
        )
            return ImageFormat.Jpeg;

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (
            fileBytes.Length >= 8
            && fileBytes[0] == 0x89
            && fileBytes[1] == 0x50
            && fileBytes[2] == 0x4E
            && fileBytes[3] == 0x47
            && fileBytes[4] == 0x0D
            && fileBytes[5] == 0x0A
            && fileBytes[6] == 0x1A
            && fileBytes[7] == 0x0A
        )
            return ImageFormat.Png;

        // WebP: "RIFF" followed by file size, then "WEBP"
        if (
            fileBytes.Length >= 12
            && fileBytes[0] == 0x52
            && // R
            fileBytes[1] == 0x49
            && // I
            fileBytes[2] == 0x46
            && // F
            fileBytes[3] == 0x46
            && // F
            fileBytes[8] == 0x57
            && // W
            fileBytes[9] == 0x45
            && // E
            fileBytes[10] == 0x42
            && // B
            fileBytes[11] == 0x50
        ) // P
            return ImageFormat.Webp;

        // BMP: "BM"
        if (fileBytes[0] == 0x42 && fileBytes[1] == 0x4D)
            return ImageFormat.Bmp;

        // TIFF: "II" (little-endian) or "MM" (big-endian)
        if (fileBytes.Length >= 4)
        {
            if (
                (
                    fileBytes[0] == 0x49
                    && fileBytes[1] == 0x49
                    && fileBytes[2] == 0x2A
                    && fileBytes[3] == 0x00
                )
                || (
                    fileBytes[0] == 0x4D
                    && fileBytes[1] == 0x4D
                    && fileBytes[2] == 0x00
                    && fileBytes[3] == 0x2A
                )
            )
                return ImageFormat.Tiff;
        }

        // AVIF: starts with ftyp box
        if (fileBytes.Length >= 12)
        {
            // Check for ftyp box (bytes 4-7 should be "ftyp")
            if (
                fileBytes[4] == 0x66
                && // f
                fileBytes[5] == 0x74
                && // t
                fileBytes[6] == 0x79
                && // y
                fileBytes[7] == 0x70
            ) // p
            {
                // Check for avif brand (bytes 8-11)
                if (
                    (
                        fileBytes[8] == 0x61
                        && fileBytes[9] == 0x76
                        && fileBytes[10] == 0x69
                        && fileBytes[11] == 0x66
                    )
                    || // avif
                    (
                        fileBytes.Length >= 16
                        && fileBytes[12] == 0x61
                        && fileBytes[13] == 0x76
                        && fileBytes[14] == 0x69
                        && fileBytes[15] == 0x66
                    )
                ) // avif in compatible brands
                    return ImageFormat.Avif;
            }
        }

        return null;
    }

    /// <summary>
    /// Detects the image format from a file.
    /// </summary>
    /// <param name="filePath">Path to the image file</param>
    /// <returns>The detected format, or null if the format is not recognized</returns>
    public static ImageFormat? DetectImageFormatFromFile(string filePath)
    {
        if (!File.Exists(filePath))
            return null;

        try
        {
            using var fileStream = File.OpenRead(filePath);
            Span<byte> header = stackalloc byte[16];
            int bytesRead = fileStream.Read(header);
            return DetectImageFormatFromHeader(header[..bytesRead]);
        }
        catch
        {
            return null;
        }
    }
}
