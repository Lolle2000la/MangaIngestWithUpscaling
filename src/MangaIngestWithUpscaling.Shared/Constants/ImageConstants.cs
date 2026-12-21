using System.Buffers;

namespace MangaIngestWithUpscaling.Shared.Constants;

/// <summary>
/// Constants related to image processing and formats
/// </summary>
public static class ImageConstants
{
    /// <summary>
    /// Upper bound on the ISO-BMFF <c>ftyp</c> box read while detecting an AVIF brand (64 KiB). A
    /// declared box larger than this is not scanned further, so sniffing stays bounded for crafted
    /// inputs while still covering every realistic compatible-brand list.
    /// </summary>
    public const int MaxFtypBoxBytes = 64 * 1024;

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
    /// Detects the image format from the file header bytes.
    /// </summary>
    /// <param name="fileBytes">
    /// The leading bytes of the file. For ISO-BMFF the span is parsed up to the declared ftyp box
    /// size (or its end when that size is available), so an AVIF whose avif/avis brand is only a
    /// compatible brand anywhere in a moderately sized ftyp box is detected without scanning past
    /// the box.
    /// </param>
    /// <returns>The detected format, or null if the format is not recognized</returns>
    public static ImageFormat? DetectImageFormatFromHeader(ReadOnlySpan<byte> fileBytes)
    {
        ImageFormat? magicFormat = DetectImageFormatFromMagicBytes(fileBytes);
        if (magicFormat is not null)
            return magicFormat;

        // AVIF: ISO-BMFF ftyp box. The box parser bounds its compatible-brand scan by the declared
        // box size, so bytes after the box cannot produce a false positive.
        if (fileBytes.Length >= 12 && IsFtypBoxType(fileBytes.Slice(4, 4)))
            return DetectAvifFormatInFtypSpan(fileBytes);

        return null;
    }

    /// <summary>
    /// Detects the image format from a readable stream, leaving its position advanced only by the
    /// bytes inspected. AVIF detection reads at most <see cref="MaxFtypBoxBytes"/> bytes of the
    /// declared ftyp box, so compatible brands beyond the old 64-byte sniffing window are covered
    /// without allowing an unbounded read.
    /// </summary>
    /// <param name="stream">Stream positioned at the start of the file bytes.</param>
    /// <returns>The detected format, or null if the format is not recognized</returns>
    public static ImageFormat? DetectImageFormatFromStream(Stream stream)
    {
        if (stream is null)
            return null;

        Span<byte> prefix = stackalloc byte[16];
        int prefixLength = ReadUpTo(stream, prefix);
        if (prefixLength == 0)
            return null;

        ImageFormat? magicFormat = DetectImageFormatFromMagicBytes(prefix[..prefixLength]);
        if (magicFormat is not null)
            return magicFormat;

        if (prefixLength < 12 || !IsFtypBoxType(prefix.Slice(4, 4)))
            return null;

        uint size32 = ReadUInt32BigEndian(prefix[..4]);
        long declaredSize;
        if (size32 == 1)
        {
            if (prefixLength < 16)
                return null;

            ulong largeSize = ReadUInt64BigEndian(prefix.Slice(8, 8));
            if (largeSize < 16 || largeSize > long.MaxValue)
                return null;

            declaredSize = (long)largeSize;
        }
        else if (size32 == 0)
        {
            // A zero size runs to EOF; the cap keeps the read bounded.
            declaredSize = long.MaxValue;
        }
        else
        {
            declaredSize = size32;
            if (declaredSize < 12)
                return null;
        }

        int boxReadLimit =
            declaredSize == long.MaxValue
                ? MaxFtypBoxBytes
                : (int)Math.Min(declaredSize, MaxFtypBoxBytes);
        int bufferSize = Math.Max(prefixLength, boxReadLimit);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            prefix[..prefixLength].CopyTo(buffer);
            int totalRead = prefixLength;
            while (totalRead < boxReadLimit)
            {
                int read = stream.Read(buffer, totalRead, boxReadLimit - totalRead);
                if (read <= 0)
                    break;
                totalRead += read;
            }

            return DetectAvifFormatInFtypSpan(buffer.AsSpan(0, totalRead));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ImageFormat? DetectImageFormatFromMagicBytes(ReadOnlySpan<byte> fileBytes)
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

        return null;
    }

    private static ImageFormat? DetectAvifFormatInFtypSpan(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12 || !IsFtypBoxType(bytes.Slice(4, 4)))
            return null;

        uint size32 = ReadUInt32BigEndian(bytes[..4]);
        long declaredBoxSize;
        int headerSize;
        if (size32 == 1)
        {
            if (bytes.Length < 16)
                return null;

            ulong largeSize = ReadUInt64BigEndian(bytes.Slice(8, 8));
            if (largeSize < 16 || largeSize > long.MaxValue)
                return null;

            declaredBoxSize = (long)largeSize;
            headerSize = 16;
        }
        else if (size32 == 0)
        {
            declaredBoxSize = long.MaxValue;
            headerSize = 8;
        }
        else
        {
            declaredBoxSize = size32;
            headerSize = 8;
            if (declaredBoxSize < headerSize + 4)
                return null;
        }

        // ISO-BMFF ftyp layout: header (8 bytes, or 16 with a 64-bit largesize), major brand
        // (4 bytes), minor version (4 bytes), then 4-byte compatible brands.
        int majorBrandOffset = headerSize;
        if (majorBrandOffset + 4 <= bytes.Length)
        {
            if (declaredBoxSize == long.MaxValue || declaredBoxSize >= majorBrandOffset + 4L)
            {
                if (IsAvifBrand(bytes.Slice(majorBrandOffset, 4)))
                    return ImageFormat.Avif;
            }
        }

        long brandsStart = headerSize + 8L;
        long scanEnd =
            declaredBoxSize == long.MaxValue
                ? bytes.Length
                : Math.Min(declaredBoxSize, bytes.Length);
        for (long offset = brandsStart; offset + 4 <= scanEnd; offset += 4)
        {
            if (IsAvifBrand(bytes.Slice((int)offset, 4)))
                return ImageFormat.Avif;
        }

        return null;
    }

    private static bool IsFtypBoxType(ReadOnlySpan<byte> boxType) =>
        boxType.Length == 4
        && boxType[0] == 0x66 // f
        && boxType[1] == 0x74 // t
        && boxType[2] == 0x79 // y
        && boxType[3] == 0x70; // p

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> bytes) =>
        ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];

    private static ulong ReadUInt64BigEndian(ReadOnlySpan<byte> bytes) =>
        ((ulong)ReadUInt32BigEndian(bytes) << 32) | ReadUInt32BigEndian(bytes[4..]);

    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer[totalRead..]);
            if (read <= 0)
                break;
            totalRead += read;
        }

        return totalRead;
    }

    internal static bool IsAvifBrand(ReadOnlySpan<byte> brand) =>
        brand.Length >= 4
        && (
            brand[0] == 0x61
            && brand[1] == 0x76
            && brand[2] == 0x69
            && (brand[3] == 0x66 || brand[3] == 0x73)
        ); // avif or avis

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
            return DetectImageFormatFromStream(fileStream);
        }
        catch
        {
            return null;
        }
    }
}
