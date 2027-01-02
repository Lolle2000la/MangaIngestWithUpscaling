using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using NetVips;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Content class of an image derived from its Otsu ink fraction on the 256x256 luminance grid.
/// The class selects which dense matching rule applies (<see cref="DenseImageMatchPolicy" />).
/// </summary>
public enum DenseImageClass : byte
{
    /// <summary>Ordinary page: minority ink fraction at least <c>0.0046</c>.</summary>
    Ordinary = 0,

    /// <summary>
    /// Information-free blank page: minority ink fraction below <c>0.001</c>. Never matched
    /// perceptually or densely; only an exact content hash may remove it.
    /// </summary>
    Empty = 1,

    /// <summary>Near-all-black page: Otsu ink fraction above <c>0.5</c> (checked after Empty).</summary>
    NearBlack = 2,

    /// <summary>
    /// Very sparse page in the unmeasured band <c>0.001 &lt;= minority ink &lt; 0.0046</c>. Uses
    /// the conservative low-ink rule and fails open in the coarse screen.
    /// </summary>
    LowInk = 3,
}

/// <summary>
/// Full dense luminance descriptor of one image, used to verify perceptual filter matches. Stored
/// on <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.FilteredImage" /> in compressed
/// form (<see cref="DenseDescriptorCodec" />); page-side descriptors are computed in memory at scan
/// time and only the compact coarse part is stored on
/// <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage" />.
/// </summary>
/// <param name="Class">Content class derived from the 256x256 luminance grid.</param>
/// <param name="Coarse16">16x16 Rec.601 luminance grid (256 bytes), resampled directly from the image.</param>
/// <param name="Luma256">256x256 Rec.601 luminance grid (65,536 bytes), used for Otsu ink classes.</param>
/// <param name="Luma512">512x512 Rec.601 luminance grid (262,144 bytes), used for dense gates.</param>
/// <param name="Luma512Crop">
/// 512x512 Rec.601 luminance grid of the minority-ink bounding-box crop with 5% padding
/// (262,144 bytes), used by the near-black branch.
/// </param>
public sealed record DenseImageDescriptor(
    DenseImageClass Class,
    byte[] Coarse16,
    byte[] Luma256,
    byte[] Luma512,
    byte[] Luma512Crop
);

/// <summary>
/// Compact page-side dense descriptor stored on a
/// <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage" />:
/// <c>[version byte][class byte][16x16 luminance bytes]</c> (258 bytes, uncompressed).
/// </summary>
public static class CoarseDescriptorCodec
{
    /// <summary>Format version of the raw page-side coarse descriptor.</summary>
    public const byte FormatVersion = 1;

    /// <summary>Length in bytes of the fixed header (<c>[version byte][class byte]</c>).</summary>
    public const int HeaderLength = 2;

    /// <summary>Length in bytes of the 16x16 luminance grid that follows the header.</summary>
    public const int Grid16Length = DenseImageMetrics.Grid16 * DenseImageMetrics.Grid16;

    /// <summary>Size in bytes of the raw page-side coarse descriptor.</summary>
    public const int Length = HeaderLength + Grid16Length;

    /// <summary>
    /// Reads and validates only the fixed header of a stored coarse descriptor, without copying
    /// the 256-byte grid. Returns false for a wrong length, an unknown format version or an
    /// undefined class. The caller can slice the grid from the same span.
    /// </summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> blob, out DenseImageClass imageClass)
    {
        imageClass = DenseImageClass.Ordinary;
        if (blob.Length != Length || blob[0] != FormatVersion)
        {
            return false;
        }

        DenseImageClass parsedClass = (DenseImageClass)blob[1];
        if (!Enum.IsDefined(parsedClass))
        {
            return false;
        }

        imageClass = parsedClass;
        return true;
    }

    /// <summary>
    /// Parses a stored <c>ChapterPage.CoarseDescriptor</c> blob. Returns false for null, wrong
    /// length, an unknown format version, an undefined class or a missing grid.
    /// </summary>
    public static bool TryParse(byte[]? blob, out DenseImageClass imageClass, out byte[]? coarse16)
    {
        imageClass = DenseImageClass.Ordinary;
        coarse16 = null;
        if (blob is null || !TryReadHeader(blob.AsSpan(), out DenseImageClass parsedClass))
        {
            return false;
        }

        byte[] grid = blob.AsSpan(HeaderLength, Grid16Length).ToArray();
        imageClass = parsedClass;
        coarse16 = grid;
        return true;
    }

    /// <summary>Builds the raw 258-byte page-side coarse descriptor.</summary>
    public static byte[] Encode(DenseImageClass imageClass, ReadOnlySpan<byte> coarse16)
    {
        if (coarse16.Length != DenseImageMetrics.Grid16 * DenseImageMetrics.Grid16)
        {
            throw new ArgumentException(
                "The coarse grid must contain exactly 256 luminance bytes.",
                nameof(coarse16)
            );
        }

        byte[] blob = new byte[Length];
        blob[0] = FormatVersion;
        blob[1] = (byte)imageClass;
        coarse16.CopyTo(blob.AsSpan(2));
        return blob;
    }
}

/// <summary>
/// Encodes and decodes the compressed filter-side
/// <see cref="MangaIngestWithUpscaling.Data.LibraryManagement.FilteredImage.DenseDescriptor" />
/// blob. The payload is Deflate-compressed (the raw grids are ~590 KiB per row) and guarded by a
/// magic marker, a format version, a header class byte and a SHA-256 checksum so a version bump or
/// corruption rejects old blobs cleanly instead of matching with stale descriptor semantics. The
/// class byte sits in the uncompressed header so callers can reject Empty filters without
/// inflating the payload.
/// </summary>
public static class DenseDescriptorCodec
{
    /// <summary>
    /// Current format version. Bump when the preprocessing pipeline, grids or semantics change so
    /// previously stored blobs are treated as unsupported and must be recomputed.
    /// </summary>
    public const byte FormatVersion = 1;

    private static readonly byte[] Magic = "MIDD"u8.ToArray();

    // magic (4) + version (1) + class (1) + uncompressed length (4) + checksum (4)
    private const int HeaderLength = 4 + 1 + 1 + 4 + 4;
    private const int VersionOffset = 4;
    private const int ClassOffset = 5;
    private const int LengthOffset = 6;
    private const int ChecksumOffset = 10;

    private const int Coarse16Length = DenseImageMetrics.Grid16 * DenseImageMetrics.Grid16;
    private const int Luma256Length = DenseImageMetrics.Grid256 * DenseImageMetrics.Grid256;
    private const int Luma512Length = DenseImageMetrics.Grid512 * DenseImageMetrics.Grid512;

    /// <summary>Uncompressed payload length: class + coarse16 + luma256 + luma512 + luma512Crop.</summary>
    public const int PayloadLength =
        1 + Coarse16Length + Luma256Length + Luma512Length + Luma512Length;

    /// <summary>Compresses and frames <paramref name="descriptor" /> into the stored blob format.</summary>
    public static byte[] Encode(DenseImageDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ValidateLength(descriptor.Coarse16, Coarse16Length, nameof(descriptor.Coarse16));
        ValidateLength(descriptor.Luma256, Luma256Length, nameof(descriptor.Luma256));
        ValidateLength(descriptor.Luma512, Luma512Length, nameof(descriptor.Luma512));
        ValidateLength(descriptor.Luma512Crop, Luma512Length, nameof(descriptor.Luma512Crop));

        byte[] payload = new byte[PayloadLength];
        payload[0] = (byte)descriptor.Class;
        int offset = 1;
        descriptor.Coarse16.CopyTo(payload, offset);
        offset += Coarse16Length;
        descriptor.Luma256.CopyTo(payload, offset);
        offset += Luma256Length;
        descriptor.Luma512.CopyTo(payload, offset);
        offset += Luma512Length;
        descriptor.Luma512Crop.CopyTo(payload, offset);

        byte[] hash = SHA256.HashData(payload);
        uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(0, 4));

        using var output = new MemoryStream();
        output.Write(Magic, 0, Magic.Length);
        output.WriteByte(FormatVersion);
        output.WriteByte((byte)descriptor.Class);
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, PayloadLength);
        output.Write(lengthBytes);
        Span<byte> checksumBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(checksumBytes, checksum);
        output.Write(checksumBytes);

        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(payload, 0, payload.Length);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Reads the content class from the uncompressed blob header without inflating the payload.
    /// Returns false for null, too-short, unknown magic/version, a length mismatch or an undefined
    /// class byte. This is a fast header-only check: it cannot detect payload corruption, which
    /// only <see cref="TryDecode" /> verifies via the checksum.
    /// </summary>
    public static bool TryReadClass(byte[]? blob, out DenseImageClass imageClass) =>
        TryReadHeader(blob, out imageClass);

    private static bool TryReadHeader(byte[]? blob, out DenseImageClass imageClass)
    {
        imageClass = DenseImageClass.Ordinary;
        if (blob is null || blob.Length <= HeaderLength)
        {
            return false;
        }

        ReadOnlySpan<byte> span = blob;
        if (!span[..4].SequenceEqual(Magic) || span[VersionOffset] != FormatVersion)
        {
            return false;
        }

        if (BinaryPrimitives.ReadInt32LittleEndian(span.Slice(LengthOffset, 4)) != PayloadLength)
        {
            return false;
        }

        DenseImageClass parsedClass = (DenseImageClass)span[ClassOffset];
        if (!Enum.IsDefined(parsedClass))
        {
            return false;
        }

        imageClass = parsedClass;
        return true;
    }

    /// <summary>
    /// Parses and validates a stored blob. Returns false for null, an unknown magic/version, a
    /// length mismatch, a class header/payload mismatch, a corrupt Deflate stream, a checksum
    /// mismatch or an undefined class.
    /// </summary>
    public static bool TryDecode(byte[]? blob, out DenseImageDescriptor? descriptor)
    {
        descriptor = null;
        if (!TryReadHeader(blob, out DenseImageClass headerClass))
        {
            return false;
        }

        byte[] bytes = blob!;
        ReadOnlySpan<byte> span = bytes;
        uint expectedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(
            span.Slice(ChecksumOffset, 4)
        );

        byte[] payload = new byte[PayloadLength];
        try
        {
            using var input = new MemoryStream(bytes, HeaderLength, bytes.Length - HeaderLength);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            int read = 0;
            while (read < payload.Length)
            {
                int chunk = deflate.Read(payload, read, payload.Length - read);
                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
            }

            if (read != payload.Length)
            {
                return false;
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }

        byte[] hash = SHA256.HashData(payload);
        uint actualChecksum = BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(0, 4));
        if (actualChecksum != expectedChecksum)
        {
            return false;
        }

        DenseImageClass imageClass = (DenseImageClass)payload[0];
        if (!Enum.IsDefined(imageClass) || imageClass != headerClass)
        {
            return false;
        }

        int offset = 1;
        byte[] coarse16 = payload.AsSpan(offset, Coarse16Length).ToArray();
        offset += Coarse16Length;
        byte[] luma256 = payload.AsSpan(offset, Luma256Length).ToArray();
        offset += Luma256Length;
        byte[] luma512 = payload.AsSpan(offset, Luma512Length).ToArray();
        offset += Luma512Length;
        byte[] luma512Crop = payload.AsSpan(offset, Luma512Length).ToArray();

        descriptor = new DenseImageDescriptor(imageClass, coarse16, luma256, luma512, luma512Crop);
        return true;
    }

    private static void ValidateLength(byte[] values, int expected, string name)
    {
        if (values.Length != expected)
        {
            throw new ArgumentException(
                $"Expected {expected} bytes for {name}, got {values.Length}.",
                name
            );
        }
    }
}

/// <summary>
/// Builds dense descriptors from decoded image bytes using the study's preprocessing pipeline:
/// decode -> flatten alpha onto white -> convert to 3-band sRGB uchar -> Rec.601 luminance
/// (<c>0.299R + 0.587G + 0.114B</c>) after an aspect-ignoring deterministic Lanczos-3 resize to
/// each square grid. No EXIF auto-rotation is applied, matching the PIL study pipeline.
/// Luminance is stored as bytes (rounded and clamped to 0..255); metrics are computed in double.
/// The sub-byte quantization error is negligible against the measured gate margins.
/// </summary>
public static class DenseImageDescriptorFactory
{
    private static readonly double[] WhiteBackground = [255, 255, 255];

    /// <summary>Creates the full descriptor from encoded image bytes.</summary>
    public static DenseImageDescriptor CreateFromImageBytes(byte[] imageBytes)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        using Image image = Image.NewFromBuffer(imageBytes);
        return CreateFromImage(image);
    }

    /// <summary>Creates the full descriptor from an already decoded image (caller owns it).</summary>
    public static DenseImageDescriptor CreateFromImage(Image image)
    {
        ArgumentNullException.ThrowIfNull(image);
        using Image? flattened = image.HasAlpha() ? image.Flatten(WhiteBackground) : null;
        Image opaque = flattened ?? image;
        Image rgb = ConvertToRgbUchar(opaque, out Image? owned);
        try
        {
            byte[] luma16 = ComputeLumaGrid(rgb, DenseImageMetrics.Grid16);
            byte[] luma256 = ComputeLumaGrid(rgb, DenseImageMetrics.Grid256);
            DenseImageClass imageClass = DenseImageMetrics.Classify(
                luma256,
                out int otsuThreshold,
                out double inkFraction
            );

            byte[] luma512;
            byte[] luma512Crop;
            if (imageClass == DenseImageClass.Empty)
            {
                // A blank page is never matched densely; skip the expensive 512 grids.
                luma512 = new byte[DenseImageMetrics.Grid512 * DenseImageMetrics.Grid512];
                luma512Crop = new byte[DenseImageMetrics.Grid512 * DenseImageMetrics.Grid512];
            }
            else
            {
                luma512 = ComputeLumaGrid(rgb, DenseImageMetrics.Grid512);
                byte[] mask = DenseImageMetrics.BuildMinorityInkMask(
                    luma256,
                    otsuThreshold,
                    inkFraction
                );
                PixelBox? box = DenseImageMetrics.ComputeMinorityInkCropBox(
                    mask,
                    rgb.Width,
                    rgb.Height
                );
                if (box is null)
                {
                    luma512Crop = new byte[DenseImageMetrics.Grid512 * DenseImageMetrics.Grid512];
                }
                else
                {
                    PixelBox crop = box.Value;
                    using Image cropped = rgb.ExtractArea(
                        crop.Left,
                        crop.Top,
                        crop.Width,
                        crop.Height
                    );
                    luma512Crop = ComputeLumaGrid(cropped, DenseImageMetrics.Grid512);
                }
            }

            return new DenseImageDescriptor(imageClass, luma16, luma256, luma512, luma512Crop);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>
    /// Classifies encoded image bytes using only the 256x256 luminance grid (no 512 resamples).
    /// Used to reject information-free (Empty) pages from perceptual pHash deletion, which is
    /// possible even when the pHash itself has popcount 32 (e.g. a flat mid-grey image).
    /// </summary>
    public static DenseImageClass ClassifyImageBytes(byte[] imageBytes)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        using Image image = Image.NewFromBuffer(imageBytes);
        using Image? flattened = image.HasAlpha() ? image.Flatten(WhiteBackground) : null;
        Image opaque = flattened ?? image;
        Image rgb = ConvertToRgbUchar(opaque, out Image? owned);
        try
        {
            byte[] luma256 = ComputeLumaGrid(rgb, DenseImageMetrics.Grid256);
            return DenseImageMetrics.Classify(luma256, out _, out _);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>
    /// Builds the raw 258-byte page-side coarse descriptor (class + 16x16 grid) using one decode
    /// and only the 16 and 256 resamples; indexing never computes the 512 grids or the crop.
    /// </summary>
    public static byte[] CreateCoarseDescriptor(Image image)
    {
        ArgumentNullException.ThrowIfNull(image);
        using Image? flattened = image.HasAlpha() ? image.Flatten(WhiteBackground) : null;
        Image opaque = flattened ?? image;
        Image rgb = ConvertToRgbUchar(opaque, out Image? owned);
        try
        {
            byte[] luma16 = ComputeLumaGrid(rgb, DenseImageMetrics.Grid16);
            byte[] luma256 = ComputeLumaGrid(rgb, DenseImageMetrics.Grid256);
            DenseImageClass imageClass = DenseImageMetrics.Classify(luma256, out _, out _);
            return CoarseDescriptorCodec.Encode(imageClass, luma16);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>Builds the raw page-side coarse descriptor from encoded image bytes.</summary>
    public static byte[] CreateCoarseDescriptorFromBytes(byte[] imageBytes)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        using Image image = Image.NewFromBuffer(imageBytes);
        return CreateCoarseDescriptor(image);
    }

    /// <summary>
    /// Resamples the RGB image to a square <paramref name="grid" /> with Lanczos-3 and computes
    /// Rec.601 luminance bytes. Resampling happens in RGB before luminance to match the study's
    /// PIL pipeline; alpha must already be flattened and the image must be 3-band RGB uchar.
    /// </summary>
    private static byte[] ComputeLumaGrid(Image rgb, int grid)
    {
        using Image resized = rgb.Resize(
            grid / (double)rgb.Width,
            kernel: Enums.Kernel.Lanczos3,
            vscale: grid / (double)rgb.Height
        );
        if (resized.Width != grid || resized.Height != grid)
        {
            throw new InvalidOperationException(
                $"Resizing a {rgb.Width}x{rgb.Height} image to a {grid}x{grid} grid produced {resized.Width}x{resized.Height}."
            );
        }

        byte[] raw = resized.WriteToMemory<byte>();
        int pixelCount = grid * grid;
        if (raw.Length != pixelCount * 3)
        {
            throw new InvalidOperationException(
                $"Expected {pixelCount * 3} RGB bytes for a {grid}x{grid} grid, got {raw.Length}."
            );
        }

        byte[] luma = new byte[pixelCount];
        for (int i = 0; i < pixelCount; i++)
        {
            int offset = i * 3;
            double value =
                (0.299 * raw[offset]) + (0.587 * raw[offset + 1]) + (0.114 * raw[offset + 2]);
            int rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
            luma[i] = (byte)Math.Clamp(rounded, 0, 255);
        }

        return luma;
    }

    /// <summary>
    /// Returns a 3-band sRGB uchar image. <paramref name="owned" /> is non-null when a new image
    /// was created and the caller must dispose it; otherwise the input image itself is returned.
    /// </summary>
    private static Image ConvertToRgbUchar(Image opaque, out Image? owned)
    {
        Image current = opaque;
        Image? created = null;
        if (current.Bands != 3 || current.Interpretation != Enums.Interpretation.Srgb)
        {
            Image converted = current.Colourspace(Enums.Interpretation.Srgb);
            created = converted;
            current = converted;
        }

        if (current.Format != Enums.BandFormat.Uchar)
        {
            Image cast = current.Cast(Enums.BandFormat.Uchar);
            created?.Dispose();
            created = cast;
            current = cast;
        }

        owned = created;
        return current;
    }
}

/// <summary>
/// Cheap page-side fingerprint computed from one decode: the 64-bit pHash plus the raw 258-byte
/// coarse dense descriptor. Indexing uses this so the pHash and the coarse grid share one decode.
/// </summary>
/// <param name="PerceptualHash">64-bit DCT perceptual hash of the page.</param>
/// <param name="CoarseDescriptor">Raw <see cref="CoarseDescriptorCodec" /> blob.</param>
public sealed record PageFingerprint(ulong PerceptualHash, byte[] CoarseDescriptor);
