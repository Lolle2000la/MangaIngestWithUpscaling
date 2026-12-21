using System.Buffers.Binary;
using System.Text;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

namespace MangaIngestWithUpscaling.Testing;

/// <summary>
/// Builds synthetic framing-only image payloads for every supported extension plus matching
/// header-only, truncated and deliberately malformed variants. The bytes are deliberately not
/// decodable by a real image decoder (synthetic headers/frames and opaque payload bytes): they
/// exercise <c>ChapterArchiveValidator</c>'s streamed structural and CRC32 checks without
/// NetVips. Real encoder-generated positive fixtures live under
/// <c>TestAssets/RealImages</c> instead.
/// </summary>
internal static class StructuralImageFixtures
{
    // Distinct marker placed in front of payloads embedded by WithPayload so extraction can tell
    // wrapped fixtures apart from arbitrary real image content.
    private static readonly byte[] PayloadMarker =
    [
        (byte)'M',
        (byte)'I',
        (byte)'W',
        (byte)'U',
        0x50,
        0x41,
        0x59,
        0x21,
    ];

    public static byte[] Valid(string extension, byte variant = 0) =>
        extension.ToLowerInvariant() switch
        {
            ".png" => Png(variant),
            ".jpg" or ".jpeg" => Jpeg(variant),
            ".webp" => Webp(variant),
            ".avif" => Avif(variant),
            ".tif" or ".tiff" => Tiff(variant),
            ".bmp" => Bmp(variant),
            _ => throw new ArgumentOutOfRangeException(nameof(extension)),
        };

    public static byte[] HeaderOnly(string extension) =>
        extension.ToLowerInvariant() switch
        {
            ".png" => PngHeaderOnly(),
            ".jpg" or ".jpeg" => JpegHeaderOnly(),
            ".webp" => WebpHeaderOnly(),
            ".avif" => AvifHeaderOnly(),
            ".tif" or ".tiff" => TiffHeaderOnly(),
            ".bmp" => BmpHeaderOnly(),
            _ => throw new ArgumentOutOfRangeException(nameof(extension)),
        };

    public static byte[] TruncatedMidPayload(string extension, byte variant = 0)
    {
        byte[] valid = Valid(extension, variant);
        return valid[..^2];
    }

    /// <summary>
    /// Builds a structurally valid image of <paramref name="extension"/> that carries an arbitrary
    /// payload byte sequence inside its payload area, so tests can keep synthetic page payloads
    /// while strict structural/CRC32 validation accepts the archive.
    /// </summary>
    public static byte[] WithPayload(string extension, ReadOnlySpan<byte> payload) =>
        extension.ToLowerInvariant() switch
        {
            ".png" => PngCore(8, 2, 0, WrapPayload(payload)),
            ".jpg" or ".jpeg" => JpegWithPayload(payload),
            ".webp" => WebpWithPayload(payload),
            _ => throw new ArgumentOutOfRangeException(nameof(extension)),
        };

    /// <summary>
    /// Recovers the payload embedded by <see cref="WithPayload"/>. Returns false for image content
    /// that does not carry the marker, so real PNG/COM-JPEG/VP8L-WebP bytes are never mislabelled.
    /// </summary>
    public static bool TryExtractPayload(byte[] bytes, out byte[] payload)
    {
        payload = [];
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(pngSignature))
        {
            return TryExtractPngPayload(bytes, out payload);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return TryExtractJpegPayload(bytes, out payload);
        }

        if (
            bytes.Length >= 12
            && bytes[0] == (byte)'R'
            && bytes[1] == (byte)'I'
            && bytes[2] == (byte)'F'
            && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W'
            && bytes[9] == (byte)'E'
            && bytes[10] == (byte)'B'
            && bytes[11] == (byte)'P'
        )
        {
            return TryExtractWebpPayload(bytes, out payload);
        }

        return false;
    }

    public static byte[] ExtractPayload(byte[] bytes) =>
        TryExtractPayload(bytes, out byte[] payload)
            ? payload
            : throw new InvalidOperationException(
                "expected an image fixture produced by StructuralImageFixtures.WithPayload"
            );

    public static byte[] Png(byte variant = 0) => PngCore(8, 2, 0, [0x00, variant, 0x00, 0x00]);

    public static byte[] PngWithInterlace(byte interlace, byte variant = 0) =>
        PngCore(8, 2, interlace, [0x00, variant, 0x00, 0x00]);

    public static byte[] PngWithTrailingBytes(byte variant = 0) =>
        PngCore(8, 2, 0, [0x00, variant, 0x00, 0x00], trailing: [0x00]);

    public static byte[] PngIndexedWithPlte(byte variant = 0) =>
        PngIndexed(variant, plteAfterIdat: false);

    public static byte[] PngIndexedWithPlteAfterIdat(byte variant = 0) =>
        PngIndexed(variant, plteAfterIdat: true);

    public static byte[] Jpeg(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };

        // COM: length 5 (2 length bytes + 3 payload bytes), variant in the payload.
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);

        // SOF0: segment length 17 = 8 + 3 components, 1x1, 8-bit, 3 components.
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);

        // SOS: segment length 8 = 6 + 2 * 1 scan component.
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);

        // Entropy data including a byte-stuffed 0xFF marker byte and a restart marker.
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD0, 0x78]);
        bytes.AddRange([0xFF, 0xD9]); // EOI
        return [.. bytes];
    }

    public static byte[] JpegWithSosBeforeSof(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        bytes.AddRange([0x12, 0x34, 0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] JpegWithDnlBeforeSos(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDC, 0x00, 0x04, 0x00, 0x01]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] JpegWithDnlInsideEntropyScan(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);

        // Entropy-coded data, then a DNL marker (length 4, line count 1) and more entropy data.
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00]);
        bytes.AddRange([0xFF, 0xDC, 0x00, 0x04, 0x00, 0x01]);
        bytes.AddRange([0x56, 0xFF, 0xD0, 0x78]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] JpegWithZeroSofHeightAndDnl(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);

        // SOF0 with height 0 (line count deferred to DNL), 1 pixel wide, 8-bit, 3 components.
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x00, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);

        // DNL inside the entropy scan supplying the positive line count that resolves the height.
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00]);
        bytes.AddRange([0xFF, 0xDC, 0x00, 0x04, 0x00, 0x01]);
        bytes.AddRange([0x56, 0xFF, 0xD0, 0x78]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] JpegWithZeroSofHeightWithoutDnl(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x00, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD0, 0x78]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] JpegWithDnlInvalidSegmentLength(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);

        // DNL segment length 5 instead of the required 4.
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00]);
        bytes.AddRange([0xFF, 0xDC, 0x00, 0x05, 0x00, 0x01, 0x00]);
        bytes.AddRange([0x56, 0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] JpegWithDnlZeroLineCount(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);

        // DNL segment length 4 but a zero line count.
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00]);
        bytes.AddRange([0xFF, 0xDC, 0x00, 0x04, 0x00, 0x00]);
        bytes.AddRange([0x56, 0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] JpegProgressiveWithMultipleScans(byte variant = 0)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);

        // SOF2 (progressive): same layout as SOF0, 1x1, 8-bit, 3 components.
        bytes.AddRange([0xFF, 0xC2, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);

        // Two scans, each terminated by the next marker (the second by EOI).
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        bytes.AddRange([0x11, 0xFF, 0x00, 0x22]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        bytes.AddRange([0x33, 0x44]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    /// <summary>
    /// Data bytes written between the FF00/RST markers of
    /// <see cref="JpegWithLargeEntropyPayload"/>. 64 KiB keeps the marker count in the tens for
    /// megabyte-sized payloads, so the buffered-chunk entropy scanner does O(chunks + markers)
    /// work while a byte-wise scanner would still touch every payload byte.
    /// </summary>
    private const int EntropyMarkerSpacing = 64 * 1024;

    /// <summary>
    /// Builds a structurally valid baseline JPEG whose entropy-coded scan is
    /// <paramref name="entropyPayloadBytes"/> bytes long: mostly regular non-FF data carrying a
    /// small, controlled number of <c>FF00</c> byte-stuffing and RST0-RST7 restart markers spaced
    /// <see cref="EntropyMarkerSpacing"/> data bytes apart. The sparse markers keep the
    /// buffered-chunk scanner's work at a few dozen buffered consumes for a megabyte payload,
    /// while a byte-at-a-time scanner would call ReadByte/Read/Consume roughly once per payload
    /// byte. Used to prove the validator reads the payload in buffered chunks. Like every
    /// fixture here it is framing-only and not decodable.
    /// </summary>
    public static byte[] JpegWithLargeEntropyPayload(int entropyPayloadBytes, byte variant = 0)
    {
        if (entropyPayloadBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entropyPayloadBytes));
        }

        var bytes = new List<byte>(entropyPayloadBytes + 64);
        bytes.AddRange([0xFF, 0xD8]);
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);

        int written = 0;
        int phase = 0;
        while (written < entropyPayloadBytes)
        {
            for (int i = 0; i < EntropyMarkerSpacing && written < entropyPayloadBytes; i++)
            {
                bytes.Add((byte)(0x10 + ((written + variant) & 0x0F)));
                written++;
            }

            if (written + 2 > entropyPayloadBytes)
            {
                while (written < entropyPayloadBytes)
                {
                    bytes.Add((byte)(0x10 + ((written + variant) & 0x0F)));
                    written++;
                }

                break;
            }

            bytes.Add(0xFF);
            bytes.Add((phase & 1) == 0 ? (byte)0x00 : (byte)(0xD0 + (phase % 8)));
            written += 2;
            phase++;
        }

        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    /// <summary>
    /// Baseline JPEG whose EOI marker prefix straddles the validator's 80 KiB read buffer
    /// boundary: the 0xFF prefix is the last byte of the first buffered chunk (absolute offset
    /// 81919) and the 0xD9 EOI code is the first byte of the second chunk (absolute offset
    /// 81920). Strict validation only succeeds if the entropy scanner carries its pending marker
    /// prefix across the buffer boundary.
    /// </summary>
    public static byte[] JpegWithEoiPrefixAcrossBufferBoundary(byte variant = 0)
    {
        const int entropyStartOffset = 38;
        const int bufferSize = ChapterArchiveValidator.PageReadBufferSize;
        var bytes = new List<byte>(bufferSize + 1);
        AppendBaselineJpegHeaderWithSos(bytes, variant);
        for (int offset = entropyStartOffset; offset < bufferSize - 1; offset++)
        {
            bytes.Add(0x11);
        }

        bytes.Add(0xFF); // absolute offset 81919: last byte of the first buffered chunk
        bytes.Add(0xD9); // absolute offset 81920: EOI code, first byte of the second chunk
        return [.. bytes];
    }

    /// <summary>
    /// Baseline JPEG whose entropy scan carries a 0xFF prefix across an entirely 0xFF second
    /// buffered chunk: the 0xFF at absolute offset 81919 is followed by 81920 bytes of 0xFF fill
    /// (the whole second 80 KiB chunk, absolute offsets 81920..163839) and then the 0xD9 EOI code
    /// at absolute offset 163840. Exercises the scanner's all-0xFF chunk branch while a pending
    /// marker prefix is carried across buffer boundaries.
    /// </summary>
    public static byte[] JpegWithLongFillRunAcrossBufferBoundaries(byte variant = 0)
    {
        const int entropyStartOffset = 38;
        const int bufferSize = ChapterArchiveValidator.PageReadBufferSize;
        var bytes = new List<byte>(bufferSize * 2 + 1);
        AppendBaselineJpegHeaderWithSos(bytes, variant);
        for (int offset = entropyStartOffset; offset < bufferSize - 1; offset++)
        {
            bytes.Add(0x11);
        }

        bytes.Add(0xFF); // absolute offset 81919: last byte of the first buffered chunk
        for (int index = 0; index < bufferSize; index++)
        {
            bytes.Add(0xFF); // second buffered chunk (offsets 81920..163839) all 0xFF fill
        }

        bytes.Add(0xD9); // absolute offset 163840: EOI code, first byte after the all-FF chunk
        return [.. bytes];
    }

    private static void AppendBaselineJpegHeaderWithSos(List<byte> bytes, byte variant)
    {
        // SOI (2) + COM (7) + SOF0 (19) + SOS (10) = 38 bytes before entropy-coded data.
        bytes.AddRange([0xFF, 0xD8]);
        bytes.AddRange([0xFF, 0xFE, 0x00, 0x05, variant, 0x41, 0x42]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
    }

    public static byte[] Webp(byte variant = 0)
    {
        byte[] chunkData = [variant, 0x2F, 0x00, 0x00, 0x00];
        int chunkTotal = 8 + chunkData.Length + (chunkData.Length & 1);
        int riffPayloadSize = 4 + chunkTotal;

        var bytes = new List<byte>();
        AppendAscii(bytes, "RIFF");
        AppendUInt32LittleEndian(bytes, (uint)riffPayloadSize);
        AppendAscii(bytes, "WEBP");

        AppendAscii(bytes, "VP8L");
        AppendUInt32LittleEndian(bytes, (uint)chunkData.Length);
        bytes.AddRange(chunkData);
        if ((chunkData.Length & 1) != 0)
        {
            bytes.Add(0);
        }

        return [.. bytes];
    }

    public static byte[] WebpWithOddChunkPadding(byte variant = 0)
    {
        byte[] exifData = [0x45, 0x78, 0x69]; // 3 bytes, padded to 4
        byte[] imageData = [variant, 0x2F, 0x00, 0x00, 0x00]; // 5 bytes, padded to 6
        int riffPayloadSize = 4 + 12 + 14;

        var bytes = new List<byte>();
        AppendAscii(bytes, "RIFF");
        AppendUInt32LittleEndian(bytes, (uint)riffPayloadSize);
        AppendAscii(bytes, "WEBP");

        AppendAscii(bytes, "EXIF");
        AppendUInt32LittleEndian(bytes, (uint)exifData.Length);
        bytes.AddRange(exifData);
        bytes.Add(0);

        AppendAscii(bytes, "VP8L");
        AppendUInt32LittleEndian(bytes, (uint)imageData.Length);
        bytes.AddRange(imageData);
        bytes.Add(0);

        return [.. bytes];
    }

    public static byte[] WebpAnimated(byte variant = 0)
    {
        byte[] vp8x = [0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        byte[] anim = [0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        byte[] nested = [variant, 0x2F, 0x00, 0x00, 0x00];

        var anmf = new List<byte>();
        anmf.AddRange(new byte[16]); // frame header
        anmf.AddRange([(byte)'V', (byte)'P', (byte)'8', (byte)'L']);
        AppendUInt32LittleEndian(anmf, (uint)nested.Length);
        anmf.AddRange(nested);
        anmf.Add(0); // odd nested chunk padding

        int chunksTotal = 8 + vp8x.Length + 8 + anim.Length + 8 + anmf.Count + (anmf.Count & 1);
        int riffPayloadSize = 4 + chunksTotal;

        var bytes = new List<byte>();
        AppendAscii(bytes, "RIFF");
        AppendUInt32LittleEndian(bytes, (uint)riffPayloadSize);
        AppendAscii(bytes, "WEBP");

        AppendAscii(bytes, "VP8X");
        AppendUInt32LittleEndian(bytes, (uint)vp8x.Length);
        bytes.AddRange(vp8x);

        AppendAscii(bytes, "ANIM");
        AppendUInt32LittleEndian(bytes, (uint)anim.Length);
        bytes.AddRange(anim);

        AppendAscii(bytes, "ANMF");
        AppendUInt32LittleEndian(bytes, (uint)anmf.Count);
        bytes.AddRange(anmf);
        if ((anmf.Count & 1) != 0)
        {
            bytes.Add(0);
        }

        return [.. bytes];
    }

    public static byte[] WebpWithTruncatedChunk()
    {
        var bytes = new List<byte>();
        AppendAscii(bytes, "RIFF");
        AppendUInt32LittleEndian(bytes, 16); // 4 ("WEBP") + 8 chunk header + 4 present bytes
        AppendAscii(bytes, "WEBP");

        AppendAscii(bytes, "VP8L");
        AppendUInt32LittleEndian(bytes, 100); // declared chunk payload, only 4 bytes follow
        bytes.AddRange([0x2F, 0x00, 0x00, 0x00]);
        return [.. bytes];
    }

    public static byte[] Avif(byte variant = 0)
    {
        var bytes = new List<byte>();
        bytes.AddRange(FtypBox());
        bytes.AddRange(MetaBox());
        bytes.AddRange(MdatBox(variant));
        return [.. bytes];
    }

    /// <summary>
    /// AVIF with a 128-byte ftyp box whose only avif brand is a compatible brand at offset 80,
    /// well beyond the old 64-byte sniffing window.
    /// </summary>
    public static byte[] AvifWithLargeFtypBox(byte variant = 0)
    {
        const int ftypBoxSize = 128;
        const int avifBrandOffset = 80;
        var bytes = new List<byte>();
        AppendUInt32BigEndian(bytes, ftypBoxSize);
        AppendAscii(bytes, "ftyp");
        AppendAscii(bytes, "mif1"); // major brand
        AppendUInt32BigEndian(bytes, 0); // minor version
        for (int offset = 16; offset + 4 <= ftypBoxSize; offset += 4)
        {
            AppendAscii(bytes, offset == avifBrandOffset ? "avif" : "mif1");
        }

        bytes.AddRange(MetaBox());
        bytes.AddRange(MdatBox(variant));
        return [.. bytes];
    }

    public static byte[] AvifWithExtendedSizeFtyp(byte variant = 0)
    {
        var bytes = new List<byte>();
        AppendUInt32BigEndian(bytes, 1); // size == 1 selects the 64-bit largesize field
        AppendAscii(bytes, "ftyp");
        AppendUInt64BigEndian(bytes, 24); // 16-byte header + major brand + minor version
        AppendAscii(bytes, "avif");
        AppendUInt32BigEndian(bytes, 0);
        bytes.AddRange(MetaBox());
        bytes.AddRange(MdatBox(variant));
        return [.. bytes];
    }

    public static byte[] AvifWithZeroSizeLastBox(byte variant = 0)
    {
        var bytes = new List<byte>();
        bytes.AddRange(FtypBox());
        bytes.AddRange(MetaBox());
        AppendUInt32BigEndian(bytes, 0); // size 0 means the box extends to the end of the file
        AppendAscii(bytes, "mdat");
        bytes.AddRange([variant, 0x01, 0x02, 0x03]);
        return [.. bytes];
    }

    public static byte[] AvifWithOversizedFtypBox(byte variant = 0)
    {
        int boxSize = ImageConstants.MaxFtypBoxBytes + 8;
        var bytes = new List<byte>();
        AppendUInt32BigEndian(bytes, (uint)boxSize);
        AppendAscii(bytes, "ftyp");
        AppendAscii(bytes, "avif");
        AppendUInt32BigEndian(bytes, 0);
        int brandsBytes = boxSize - 16;
        for (int offset = 0; offset + 4 <= brandsBytes; offset += 4)
        {
            AppendAscii(bytes, "mif1");
        }

        bytes.AddRange(MetaBox());
        bytes.AddRange(MdatBox(variant));
        return [.. bytes];
    }

    public static byte[] AvifWithoutMeta(byte variant = 0)
    {
        var bytes = new List<byte>();
        bytes.AddRange(FtypBox());
        bytes.AddRange(MdatBox(variant));
        return [.. bytes];
    }

    public static byte[] AvifWithoutMdat(byte variant = 0)
    {
        var bytes = new List<byte>();
        bytes.AddRange(FtypBox());
        bytes.AddRange(MetaBox());
        return [.. bytes];
    }

    public static byte[] AvifHeaderOnly() => [.. FtypBox()];

    public static byte[] Tiff(byte variant = 0)
    {
        var bytes = new List<byte>();
        AppendAscii(bytes, "II");
        AppendUInt16LittleEndian(bytes, 42);
        AppendUInt32LittleEndian(bytes, 8); // first IFD offset

        AppendUInt16LittleEndian(bytes, 1); // entry count
        AppendUInt16LittleEndian(bytes, 0x0100); // ImageWidth tag
        AppendUInt16LittleEndian(bytes, 3); // SHORT
        AppendUInt32LittleEndian(bytes, 1); // count
        AppendUInt16LittleEndian(bytes, 1);
        bytes.AddRange([variant, 0x00]); // value padding / variant (structurally opaque)
        AppendUInt32LittleEndian(bytes, 0); // next IFD offset
        return [.. bytes];
    }

    public static byte[] TiffBigEndian(byte variant = 0)
    {
        var bytes = new List<byte>();
        AppendAscii(bytes, "MM");
        AppendUInt16BigEndian(bytes, 42);
        AppendUInt32BigEndian(bytes, 8);

        AppendUInt16BigEndian(bytes, 1); // entry count
        AppendUInt16BigEndian(bytes, 0x0100); // ImageWidth tag
        AppendUInt16BigEndian(bytes, 3); // SHORT
        AppendUInt32BigEndian(bytes, 1); // count
        AppendUInt16BigEndian(bytes, 1);
        bytes.AddRange([variant, 0x00]);
        AppendUInt32BigEndian(bytes, 0); // next IFD offset
        return [.. bytes];
    }

    public static byte[] TiffWithIfdOffset(uint firstIfdOffset)
    {
        var bytes = new List<byte>();
        AppendAscii(bytes, "II");
        AppendUInt16LittleEndian(bytes, 42);
        AppendUInt32LittleEndian(bytes, firstIfdOffset);
        bytes.AddRange(new byte[16]);
        return [.. bytes];
    }

    public static byte[] TiffWithZeroEntryCount()
    {
        var bytes = new List<byte>();
        AppendAscii(bytes, "II");
        AppendUInt16LittleEndian(bytes, 42);
        AppendUInt32LittleEndian(bytes, 8);
        AppendUInt16LittleEndian(bytes, 0); // entry count
        AppendUInt32LittleEndian(bytes, 0); // next IFD offset
        return [.. bytes];
    }

    public static byte[] TiffWithIfdTablePastEnd()
    {
        var bytes = new List<byte>();
        AppendAscii(bytes, "II");
        AppendUInt16LittleEndian(bytes, 42);
        AppendUInt32LittleEndian(bytes, 8);
        AppendUInt16LittleEndian(bytes, 3); // entry count needing 3 * 12 bytes
        AppendUInt32LittleEndian(bytes, 0);
        return [.. bytes];
    }

    public static byte[] Bmp(byte variant = 0) => BuildBmpInfo(1, 1, [variant, 0x00, 0x00, 0x00]);

    public static byte[] BmpWithCoreHeader(byte variant = 0)
    {
        const int dibHeaderSize = 12;
        const int pixelOffset = 14 + dibHeaderSize;
        const int pixelSize = 4;
        int fileSize = pixelOffset + pixelSize;

        var bytes = new List<byte>();
        AppendAscii(bytes, "BM");
        AppendUInt32LittleEndian(bytes, (uint)fileSize);
        AppendUInt32LittleEndian(bytes, 0);
        AppendUInt32LittleEndian(bytes, pixelOffset);

        AppendUInt32LittleEndian(bytes, dibHeaderSize);
        AppendUInt16LittleEndian(bytes, 1); // width
        AppendUInt16LittleEndian(bytes, 1); // height
        AppendUInt16LittleEndian(bytes, 1); // planes
        AppendUInt16LittleEndian(bytes, 24); // bits per pixel

        bytes.AddRange([variant, 0x00, 0x00, 0x00]);
        return [.. bytes];
    }

    public static byte[] BmpRle8(byte variant = 0) =>
        BuildBmpInfo(
            1,
            1,
            [0x01, variant, 0x00, 0x01],
            bpp: 8,
            compression: 1, // BI_RLE8
            paletteSize: 256 * 4
        );

    public static byte[] BmpWithNegativeWidth(byte variant = 0) =>
        BuildBmpInfo(0xFFFFFFFFu, 1, [variant, 0x00, 0x00, 0x00]);

    public static byte[] BmpWithZeroHeight(byte variant = 0) =>
        BuildBmpInfo(1, 0, [variant, 0x00, 0x00, 0x00]);

    public static byte[] BmpWithTruncatedPixels(byte variant = 0) =>
        BuildBmpInfo(1, 1, [variant, 0x00, 0x00]); // 3 pixel bytes instead of 4

    private static byte[] PngIndexed(byte variant, bool plteAfterIdat) =>
        PngCore(
            8,
            3,
            0,
            [0x00, variant, 0x00, 0x00],
            plte: [0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF],
            plteAfterIdat: plteAfterIdat
        );

    private static byte[] PngCore(
        byte bitDepth,
        byte colorType,
        byte interlace,
        byte[] idatData,
        byte[]? plte = null,
        bool plteAfterIdat = false,
        byte[]? trailing = null
    )
    {
        var bytes = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        AppendUInt32BigEndian(bytes, 13);
        AppendAscii(bytes, "IHDR");
        AppendUInt32BigEndian(bytes, 1);
        AppendUInt32BigEndian(bytes, 1);
        bytes.AddRange([bitDepth, colorType, 0, 0, interlace]);
        AppendUInt32BigEndian(bytes, 0); // chunk CRC, not validated

        if (plte is not null && !plteAfterIdat)
        {
            AppendChunk(bytes, "PLTE", plte);
        }

        AppendChunk(bytes, "IDAT", idatData);

        if (plte is not null && plteAfterIdat)
        {
            AppendChunk(bytes, "PLTE", plte);
        }

        AppendUInt32BigEndian(bytes, 0);
        AppendAscii(bytes, "IEND");
        AppendUInt32BigEndian(bytes, 0);

        if (trailing is not null)
        {
            bytes.AddRange(trailing);
        }

        return [.. bytes];
    }

    private static void AppendChunk(List<byte> bytes, string type, byte[] data)
    {
        AppendUInt32BigEndian(bytes, (uint)data.Length);
        AppendAscii(bytes, type);
        bytes.AddRange(data);
        AppendUInt32BigEndian(bytes, 0); // chunk CRC, not validated
    }

    private static byte[] FtypBox()
    {
        var bytes = new List<byte>();
        AppendUInt32BigEndian(bytes, 16);
        AppendAscii(bytes, "ftyp");
        AppendAscii(bytes, "avif");
        AppendUInt32BigEndian(bytes, 0);
        return [.. bytes];
    }

    private static byte[] MetaBox()
    {
        var bytes = new List<byte>();
        AppendUInt32BigEndian(bytes, 12);
        AppendAscii(bytes, "meta");
        AppendUInt32BigEndian(bytes, 0); // version/flags
        return [.. bytes];
    }

    private static byte[] MdatBox(byte variant)
    {
        var bytes = new List<byte>();
        AppendUInt32BigEndian(bytes, 12);
        AppendAscii(bytes, "mdat");
        bytes.AddRange([variant, 0x01, 0x02, 0x03]);
        return [.. bytes];
    }

    private static byte[] BuildBmpInfo(
        uint widthField,
        uint heightField,
        byte[] pixelData,
        int bpp = 24,
        uint compression = 0,
        int paletteSize = 0
    )
    {
        const int fileHeaderSize = 14;
        const int dibHeaderSize = 40;
        int pixelOffset = fileHeaderSize + dibHeaderSize + paletteSize;
        int fileSize = pixelOffset + pixelData.Length;

        var bytes = new List<byte>();
        AppendAscii(bytes, "BM");
        AppendUInt32LittleEndian(bytes, (uint)fileSize);
        AppendUInt32LittleEndian(bytes, 0); // reserved
        AppendUInt32LittleEndian(bytes, (uint)pixelOffset);

        AppendUInt32LittleEndian(bytes, dibHeaderSize);
        AppendUInt32LittleEndian(bytes, widthField);
        AppendUInt32LittleEndian(bytes, heightField);
        AppendUInt16LittleEndian(bytes, 1); // planes
        AppendUInt16LittleEndian(bytes, (ushort)bpp);
        AppendUInt32LittleEndian(bytes, compression);
        AppendUInt32LittleEndian(bytes, (uint)pixelData.Length);
        AppendUInt32LittleEndian(bytes, 0); // x pixels per metre
        AppendUInt32LittleEndian(bytes, 0); // y pixels per metre
        AppendUInt32LittleEndian(bytes, 0); // colours used
        AppendUInt32LittleEndian(bytes, 0); // important colours

        if (paletteSize > 0)
        {
            bytes.AddRange(new byte[paletteSize]);
        }

        bytes.AddRange(pixelData);
        return [.. bytes];
    }

    private static byte[] PngHeaderOnly() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static byte[] JpegHeaderOnly() => [0xFF, 0xD8, 0xFF];

    private static byte[] WebpHeaderOnly()
    {
        var bytes = new List<byte>();
        AppendAscii(bytes, "RIFF");
        AppendUInt32LittleEndian(bytes, 4); // only the "WEBP" form type, no chunks
        AppendAscii(bytes, "WEBP");
        return [.. bytes];
    }

    private static byte[] TiffHeaderOnly() => [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00];

    private static byte[] BmpHeaderOnly() => [0x42, 0x4D];

    private static byte[] WrapPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "payload must not be empty");
        }

        byte[] wrapped = new byte[PayloadMarker.Length + payload.Length];
        PayloadMarker.CopyTo(wrapped, 0);
        payload.CopyTo(wrapped.AsSpan(PayloadMarker.Length));
        return wrapped;
    }

    private static bool TryStripPayloadMarker(ReadOnlySpan<byte> candidate, out byte[] payload)
    {
        if (!candidate.StartsWith(PayloadMarker))
        {
            payload = [];
            return false;
        }

        payload = candidate[PayloadMarker.Length..].ToArray();
        return true;
    }

    private static byte[] JpegWithPayload(ReadOnlySpan<byte> payload)
    {
        byte[] wrapped = WrapPayload(payload);
        if (wrapped.Length > ushort.MaxValue - 2)
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        var bytes = new List<byte> { 0xFF, 0xD8 };

        bytes.AddRange([0xFF, 0xFE]);
        AppendUInt16BigEndian(bytes, (ushort)(wrapped.Length + 2));
        bytes.AddRange(wrapped);

        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x01, 0x00, 0x01, 0x03]);
        bytes.AddRange([0x01, 0x11, 0x00, 0x02, 0x11, 0x00, 0x03, 0x11, 0x00]);
        bytes.AddRange([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        bytes.AddRange([0x12, 0x34, 0xFF, 0x00, 0x56, 0xFF, 0xD0, 0x78]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    private static byte[] WebpWithPayload(ReadOnlySpan<byte> payload)
    {
        byte[] chunkData = WrapPayload(payload);
        int paddedChunkSize = (chunkData.Length + 1) & ~1;
        int riffPayloadSize = 4 + 8 + paddedChunkSize;

        var bytes = new List<byte>();
        AppendAscii(bytes, "RIFF");
        AppendUInt32LittleEndian(bytes, (uint)riffPayloadSize);
        AppendAscii(bytes, "WEBP");
        AppendAscii(bytes, "VP8L");
        AppendUInt32LittleEndian(bytes, (uint)chunkData.Length);
        bytes.AddRange(chunkData);
        if ((chunkData.Length & 1) != 0)
        {
            bytes.Add(0);
        }

        return [.. bytes];
    }

    private static bool TryExtractPngPayload(byte[] bytes, out byte[] payload)
    {
        payload = [];
        int offset = 8;
        while (offset + 8 <= bytes.Length)
        {
            int length = (int)ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
            if (length < 0 || offset + 12 + length > bytes.Length)
            {
                return false;
            }

            string type = Encoding.ASCII.GetString(bytes, offset + 4, 4);
            if (type == "IDAT" && length > 0)
            {
                return TryStripPayloadMarker(bytes.AsSpan(offset + 8, length), out payload);
            }

            offset += 12 + length;
        }

        return false;
    }

    private static bool TryExtractJpegPayload(byte[] bytes, out byte[] payload)
    {
        payload = [];
        int offset = 2;
        while (offset < bytes.Length)
        {
            if (bytes[offset] != 0xFF)
            {
                return false;
            }

            while (offset < bytes.Length && bytes[offset] == 0xFF)
            {
                offset++;
            }

            if (offset >= bytes.Length)
            {
                return false;
            }

            byte marker = bytes[offset++];
            if (marker == 0xD9 || marker == 0xDA)
            {
                return false;
            }

            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (offset + 2 > bytes.Length)
            {
                return false;
            }

            int segmentLength = (bytes[offset] << 8) | bytes[offset + 1];
            if (segmentLength < 2 || offset + segmentLength > bytes.Length)
            {
                return false;
            }

            if (marker == 0xFE)
            {
                return TryStripPayloadMarker(
                    bytes.AsSpan(offset + 2, segmentLength - 2),
                    out payload
                );
            }

            offset += segmentLength;
        }

        return false;
    }

    private static bool TryExtractWebpPayload(byte[] bytes, out byte[] payload)
    {
        payload = [];
        int offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            string fourcc = Encoding.ASCII.GetString(bytes, offset, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            long padded = (long)chunkSize + (chunkSize & 1u);
            if (padded > bytes.Length - offset - 8)
            {
                return false;
            }

            if (fourcc == "VP8L")
            {
                return TryStripPayloadMarker(bytes.AsSpan(offset + 8, (int)chunkSize), out payload);
            }

            offset += 8 + (int)padded;
        }

        return false;
    }

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> bytes) =>
        ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];

    private static void AppendAscii(List<byte> bytes, string text) =>
        bytes.AddRange(Encoding.ASCII.GetBytes(text));

    private static void AppendUInt16LittleEndian(List<byte> bytes, ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
        bytes.AddRange(buffer.ToArray());
    }

    private static void AppendUInt16BigEndian(List<byte> bytes, ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
        bytes.AddRange(buffer.ToArray());
    }

    private static void AppendUInt32LittleEndian(List<byte> bytes, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        bytes.AddRange(buffer.ToArray());
    }

    private static void AppendUInt32BigEndian(List<byte> bytes, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        bytes.AddRange(buffer.ToArray());
    }

    private static void AppendUInt64BigEndian(List<byte> bytes, ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buffer, value);
        bytes.AddRange(buffer.ToArray());
    }
}
