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
    /// Sentinel size for an ISO-BMFF box whose 32-bit size field is zero: the box extends to the
    /// end of the file/stream (bounded by <see cref="MaxFtypBoxBytes"/> when parsing <c>ftyp</c>).
    /// </summary>
    internal const long IsobmffBoxSizeToEndOfFile = long.MaxValue;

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
    /// Detects the image format from the file header bytes.
    /// </summary>
    /// <param name="fileBytes">
    /// The leading bytes of the file. For ISO-BMFF the <c>ftyp</c> box header is parsed with the
    /// shared bounded parser: size 1 selects the 64-bit largesize field, size 0 means the box runs
    /// to the end of the span, and a 4-byte major brand at the header end (<c>avif</c>/<c>avis</c>)
    /// is recognized from as little as a 12-byte <c>size + 'ftyp' + majorBrand</c> prefix when the
    /// declared box is otherwise valid. Compatible brands are scanned every 4 bytes after the
    /// 4-byte minor version, bounded by the declared box size, the supplied span and
    /// <see cref="MaxFtypBoxBytes"/>. A declared size past the cap still allows brands inside the
    /// first 64 KiB to be recognized here; the strict streamed validator rejects such an oversized
    /// <c>ftyp</c> box.
    /// </param>
    /// <returns>The detected format, or null if the format is not recognized</returns>
    public static ImageFormat? DetectImageFormatFromHeader(ReadOnlySpan<byte> fileBytes)
    {
        ImageFormat? magicFormat = DetectImageFormatFromMagicBytes(fileBytes);
        if (magicFormat is not null)
            return magicFormat;

        // AVIF: ISO-BMFF ftyp box. The box parser bounds its compatible-brand scan by the declared
        // box size (and the cap), so bytes after the box cannot produce a false positive.
        if (fileBytes.Length >= 12 && IsFtypBoxType(fileBytes.Slice(4, 4)))
            return DetectAvifFormatInFtypSpan(fileBytes);

        return null;
    }

    /// <summary>
    /// Detects the image format from a readable stream, leaving its position advanced only by the
    /// bytes inspected. AVIF detection uses the shared bounded <c>ftyp</c> parser: a 12-byte
    /// prefix can recognize an <c>avif</c>/<c>avis</c> major brand, and otherwise at most
    /// <see cref="MaxFtypBoxBytes"/> bytes of the declared <c>ftyp</c> box are read (or the box's
    /// declared size when smaller) so compatible brands beyond the old 64-byte sniffing window are
    /// covered without allowing an unbounded read.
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
        ulong largeSize = 0;
        if (size32 == 1)
        {
            if (prefixLength < 16)
                return null;

            largeSize = ReadUInt64BigEndian(prefix.Slice(8, 8));
        }

        if (
            !TryInterpretIsobmffBoxSize(
                size32,
                largeSize,
                out long declaredSize,
                out int headerSize
            )
        )
            return null;

        int boxReadLimit =
            declaredSize == IsobmffBoxSizeToEndOfFile
                ? MaxFtypBoxBytes
                : (int)Math.Min(declaredSize, MaxFtypBoxBytes);
        if (boxReadLimit <= headerSize)
            return null;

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

    /// <summary>
    /// Interprets an ISO-BMFF box header size field: a 32-bit size of 1 selects the 64-bit
    /// <paramref name="largeSize"/> field, a size of 0 runs to the end of the file/stream
    /// (<see cref="IsobmffBoxSizeToEndOfFile"/>) and any other value is the box size. Returns false
    /// only when the 64-bit largesize is invalid (below its 16-byte header or above
    /// <see cref="long.MaxValue"/>); callers enforce framing, fit and cap bounds themselves.
    /// </summary>
    internal static bool TryInterpretIsobmffBoxSize(
        uint size32,
        ulong largeSize,
        out long declaredBoxSize,
        out int headerSize
    )
    {
        if (size32 == 1)
        {
            if (largeSize < 16 || largeSize > long.MaxValue)
            {
                declaredBoxSize = 0;
                headerSize = 0;
                return false;
            }

            declaredBoxSize = (long)largeSize;
            headerSize = 16;
            return true;
        }

        if (size32 == 0)
        {
            declaredBoxSize = IsobmffBoxSizeToEndOfFile;
            headerSize = 8;
            return true;
        }

        declaredBoxSize = size32;
        headerSize = 8;
        return true;
    }

    /// <summary>
    /// Scans the brands of an ISO-BMFF <c>ftyp</c> box for an AVIF brand (<c>avif</c> or
    /// <c>avis</c>). <paramref name="brands"/> starts immediately after the box header (at the
    /// 4-byte major brand) and must already be bounded by the caller to the declared box size,
    /// the available bytes and <see cref="MaxFtypBoxBytes"/>.
    /// </summary>
    /// <remarks>
    /// The major brand is checked whenever its 4 bytes are present, so a 12-byte
    /// <c>size + 'ftyp' + majorBrand</c> prefix is enough to recognize an AVIF major brand.
    /// Compatible brands follow the 4-byte minor version in 4-byte slots, starting 8 bytes after
    /// the major brand.
    /// </remarks>
    internal static bool FtypBrandsContainAvifBrand(ReadOnlySpan<byte> brands)
    {
        if (brands.Length >= 4 && IsAvifBrand(brands[..4]))
            return true;

        for (int offset = 8; offset + 4 <= brands.Length; offset += 4)
        {
            if (IsAvifBrand(brands.Slice(offset, 4)))
                return true;
        }

        return false;
    }

    private static ImageFormat? DetectAvifFormatInFtypSpan(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12 || !IsFtypBoxType(bytes.Slice(4, 4)))
            return null;

        uint size32 = ReadUInt32BigEndian(bytes[..4]);
        ulong largeSize = 0;
        if (size32 == 1 && bytes.Length >= 16)
            largeSize = ReadUInt64BigEndian(bytes.Slice(8, 8));

        if (
            !TryInterpretIsobmffBoxSize(
                size32,
                largeSize,
                out long declaredBoxSize,
                out int headerSize
            )
        )
            return null;

        // Scan only inside the declared ftyp box, the supplied bytes and the 64 KiB cap. A
        // declared size past the cap still allows the major brand (and any compatible brand
        // inside the first 64 KiB) to be detected; the strict streaming validator rejects the
        // box as oversized.
        long limit = Math.Min(Math.Min((long)bytes.Length, declaredBoxSize), MaxFtypBoxBytes);
        if (limit <= headerSize)
            return null;

        return FtypBrandsContainAvifBrand(bytes[headerSize..(int)limit]) ? ImageFormat.Avif : null;
    }

    internal static bool IsFtypBoxType(ReadOnlySpan<byte> boxType) =>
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
