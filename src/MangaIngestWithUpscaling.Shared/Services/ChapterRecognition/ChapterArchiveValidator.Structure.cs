using System.Text;
using MangaIngestWithUpscaling.Shared.Constants;

namespace MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

public static partial class ChapterArchiveValidator
{
    // Must stay >= ImageConstants.MaxFtypBoxBytes so the sniffed leading buffer covers a full
    // AVIF ftyp compatible-brand scan before the parser is selected from the content header.
    internal const int PageReadBufferSize = 81920;

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }

    private static string FormatDisplayName(ImageFormat format) =>
        format switch
        {
            ImageFormat.Png => "PNG",
            ImageFormat.Jpeg => "JPEG",
            ImageFormat.Webp => "WebP",
            ImageFormat.Avif => "AVIF",
            ImageFormat.Tiff => "TIFF",
            ImageFormat.Bmp => "BMP",
            _ => format.ToString(),
        };

    private static void ValidateImageStructure(ImageFormat format, PageEntryReader reader)
    {
        // Structural container/framing validation only: no image codec is invoked and pixels are
        // not decoded. A payload whose codec data is corrupt can still pass when its framing is
        // well formed and the entry's ZIP CRC32 matches. Callers pass the format sniffed from the
        // decompressed content header, never the ZIP entry extension.
        switch (format)
        {
            case ImageFormat.Png:
                ValidatePngStructure(reader);
                break;
            case ImageFormat.Jpeg:
                ValidateJpegStructure(reader);
                break;
            case ImageFormat.Webp:
                ValidateWebpStructure(reader);
                break;
            case ImageFormat.Avif:
                ValidateAvifStructure(reader);
                break;
            case ImageFormat.Tiff:
                ValidateTiffStructure(reader);
                break;
            case ImageFormat.Bmp:
                ValidateBmpStructure(reader);
                break;
            default:
                throw new NotRecognizedImageHeaderException();
        }
    }

    private static void ValidatePngStructure(PageEntryReader reader)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Span<byte> signatureBuffer = stackalloc byte[8];
        int signatureLength = reader.ReadUpTo(signatureBuffer);
        if (
            signatureLength < signature.Length
            || !signatureBuffer[..signatureLength].SequenceEqual(signature)
        )
        {
            throw new NotRecognizedImageHeaderException();
        }

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> ihdr = stackalloc byte[13];
        bool seenIhdr = false;
        bool seenPlte = false;
        bool seenIdat = false;
        bool hasNonEmptyIdat = false;
        int colorType = -1;
        long chunkIndex = 0;

        while (true)
        {
            if (!reader.TryReadExactly(chunkHeader, "PNG chunk header"))
            {
                throw new ImageStructureException("missing IEND chunk");
            }

            uint length = ReadUInt32BigEndian(chunkHeader[..4]);
            for (int index = 4; index < 8; index++)
            {
                byte code = chunkHeader[index];
                bool isLetter =
                    (code >= (byte)'A' && code <= (byte)'Z')
                    || (code >= (byte)'a' && code <= (byte)'z');
                if (!isLetter)
                {
                    throw new ImageStructureException("chunk type is not four ASCII letters");
                }
            }

            string type = Encoding.ASCII.GetString(chunkHeader[4..8]);
            long remaining = reader.DeclaredLength - reader.TotalRead;
            if ((long)length + 4 > remaining)
            {
                throw new ImageStructureException(
                    $"chunk '{type}' extends past the end of the entry"
                );
            }

            if (chunkIndex == 0 && type != "IHDR")
            {
                throw new ImageStructureException("IHDR must be the first PNG chunk");
            }

            if (type == "IHDR")
            {
                if (seenIhdr)
                {
                    throw new ImageStructureException("PNG contains more than one IHDR chunk");
                }

                if (length != 13)
                {
                    throw new ImageStructureException($"IHDR chunk length {length} is not 13");
                }

                reader.ReadExactly(ihdr, "IHDR data");
                uint width = ReadUInt32BigEndian(ihdr[..4]);
                uint height = ReadUInt32BigEndian(ihdr[4..8]);
                byte bitDepth = ihdr[8];
                byte color = ihdr[9];
                byte compression = ihdr[10];
                byte filter = ihdr[11];
                byte interlace = ihdr[12];
                if (width == 0 || height == 0)
                {
                    throw new ImageStructureException("IHDR width and height must be positive");
                }

                if (!IsValidPngBitDepthAndColor(bitDepth, color))
                {
                    throw new ImageStructureException(
                        $"IHDR bit depth {bitDepth} is not valid for colour type {color}"
                    );
                }

                if (compression != 0 || filter != 0 || interlace > 1)
                {
                    throw new ImageStructureException(
                        "IHDR compression and filter methods must be 0 and interlace must be 0 or 1"
                    );
                }

                colorType = color;
                seenIhdr = true;
                reader.Skip(4, "IHDR CRC");
            }
            else if (type == "PLTE")
            {
                if (seenIdat)
                {
                    throw new ImageStructureException("PLTE chunk appears after IDAT");
                }

                if (length == 0 || length % 3 != 0)
                {
                    throw new ImageStructureException(
                        "PLTE chunk length must be a non-zero multiple of 3"
                    );
                }

                if (length > 0)
                {
                    reader.Skip(length, "PLTE data");
                }

                reader.Skip(4, "PLTE CRC");
                seenPlte = true;
            }
            else if (type == "IDAT")
            {
                if (colorType == 3 && !seenPlte)
                {
                    throw new ImageStructureException(
                        "indexed-colour PNG is missing a PLTE chunk before IDAT"
                    );
                }

                if (length > 0)
                {
                    hasNonEmptyIdat = true;
                }

                seenIdat = true;
                reader.Skip(length, "IDAT data");
                reader.Skip(4, "IDAT CRC");
            }
            else if (type == "IEND")
            {
                if (length != 0)
                {
                    throw new ImageStructureException($"IEND chunk length {length} is not 0");
                }

                reader.Skip(4, "IEND CRC");
                if (reader.TotalRead != reader.DeclaredLength)
                {
                    throw new ImageStructureException("trailing data after IEND");
                }

                if (!seenIhdr)
                {
                    throw new ImageStructureException("PNG has no IHDR chunk");
                }

                if (!hasNonEmptyIdat)
                {
                    throw new ImageStructureException("PNG has no non-empty IDAT chunk");
                }

                return;
            }
            else
            {
                reader.Skip(length, $"PNG chunk '{type}'");
                reader.Skip(4, $"PNG chunk '{type}' CRC");
            }

            chunkIndex++;
        }
    }

    private static bool IsValidPngBitDepthAndColor(byte bitDepth, byte colorType) =>
        colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => false,
        };

    private static void ValidateJpegStructure(PageEntryReader reader)
    {
        Span<byte> soi = stackalloc byte[3];
        int soiLength = reader.ReadUpTo(soi);
        if (soiLength < 3 || soi[0] != 0xFF || soi[1] != 0xD8 || soi[2] != 0xFF)
        {
            throw new NotRecognizedImageHeaderException();
        }

        bool afterMarkerPrefix = true;
        int? pendingMarker = null;
        int sofCount = 0;
        int sosCount = 0;
        // A spec-valid JPEG may declare SOF height 0 and defer the line count to a DNL marker
        // inside the entropy-coded scan; the height only stays unresolved if no DNL fixes it.
        bool sofHeightDeferred = false;
        bool sawDnl = false;
        Span<byte> lengthBytes = stackalloc byte[2];
        Span<byte> sof = stackalloc byte[6];
        Span<byte> dnlLineCountBytes = stackalloc byte[2];

        while (true)
        {
            int marker;
            if (pendingMarker is int pending)
            {
                pendingMarker = null;
                marker = pending;
            }
            else if (afterMarkerPrefix)
            {
                afterMarkerPrefix = false;
                marker = ReadJpegMarkerCodeAfterPrefix(reader);
                if (marker < 0)
                {
                    throw new ImageStructureException("missing EOI marker before end of entry");
                }
            }
            else
            {
                int value = reader.ReadByte();
                if (value < 0)
                {
                    throw new ImageStructureException("missing EOI marker before end of entry");
                }

                if (value != 0xFF)
                {
                    throw new ImageStructureException(
                        "unexpected data between JPEG marker segments"
                    );
                }

                marker = ReadJpegMarkerCodeAfterPrefix(reader);
                if (marker < 0)
                {
                    throw new ImageStructureException("missing EOI marker before end of entry");
                }
            }

            if (marker == 0xD9)
            {
                if (sofCount == 0)
                {
                    throw new ImageStructureException("EOI encountered before a SOF marker");
                }

                if (sosCount == 0)
                {
                    throw new ImageStructureException("EOI encountered before a SOS marker");
                }

                if (sofHeightDeferred && !sawDnl)
                {
                    throw new ImageStructureException(
                        "SOF height is zero but no DNL marker supplied a line count"
                    );
                }

                return;
            }

            if (marker == 0xD8)
            {
                throw new ImageStructureException("unexpected duplicate SOI marker");
            }

            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                // Standalone marker (TEM or RST) carries no length payload.
                continue;
            }

            reader.ReadExactly(lengthBytes, "JPEG marker segment length");
            int segmentLength = (lengthBytes[0] << 8) | lengthBytes[1];
            if (segmentLength < 2)
            {
                throw new ImageStructureException(
                    $"marker FF{marker:X2} has invalid segment length {segmentLength}"
                );
            }

            int payloadLength = segmentLength - 2;
            if (IsJpegSofMarker(marker))
            {
                if (payloadLength < 6)
                {
                    throw new ImageStructureException(
                        $"SOF marker FF{marker:X2} payload is too short"
                    );
                }

                reader.ReadExactly(sof, "JPEG SOF header");
                byte precision = sof[0];
                int height = (sof[1] << 8) | sof[2];
                int width = (sof[3] << 8) | sof[4];
                int components = sof[5];
                if (precision != 8 && precision != 12 && precision != 16)
                {
                    throw new ImageStructureException($"SOF precision {precision} is invalid");
                }

                if (width <= 0)
                {
                    throw new ImageStructureException("SOF width must be positive");
                }

                if (height == 0)
                {
                    sofHeightDeferred = true;
                }

                if (components < 1 || components > 4)
                {
                    throw new ImageStructureException(
                        $"SOF component count {components} is not plausible"
                    );
                }

                if (payloadLength != 6 + 3 * components)
                {
                    throw new ImageStructureException(
                        "SOF payload length does not match its component count"
                    );
                }

                int remainingSof = payloadLength - 6;
                if (remainingSof > 0)
                {
                    reader.Skip(remainingSof, "JPEG SOF component data");
                }

                sofCount++;
            }
            else if (marker == 0xDA)
            {
                if (sofCount == 0)
                {
                    throw new ImageStructureException("SOS encountered before a SOF marker");
                }

                if (payloadLength < 4)
                {
                    throw new ImageStructureException("SOS segment is too short");
                }

                int componentsInScan = reader.ReadByte();
                if (componentsInScan < 1 || componentsInScan > 4)
                {
                    throw new ImageStructureException(
                        $"SOS component count {componentsInScan} is not plausible"
                    );
                }

                if (payloadLength != 4 + 2 * componentsInScan)
                {
                    throw new ImageStructureException(
                        "SOS payload length does not match its component count"
                    );
                }

                int remainingSos = payloadLength - 1;
                if (remainingSos > 0)
                {
                    reader.Skip(remainingSos, "JPEG SOS data");
                }

                sosCount++;
                pendingMarker = ScanJpegEntropyCodedScan(reader);
            }
            else if (marker == 0xDC)
            {
                // DNL can appear inside entropy-coded data; after its line count the same scan
                // continues, so resume entropy scanning instead of expecting a new marker prefix.
                if (sosCount == 0)
                {
                    throw new ImageStructureException("DNL encountered before a SOS marker");
                }

                if (segmentLength != 4)
                {
                    throw new ImageStructureException(
                        $"DNL segment length {segmentLength} is not 4"
                    );
                }

                reader.ReadExactly(dnlLineCountBytes, "JPEG DNL line count");
                int lineCount = (dnlLineCountBytes[0] << 8) | dnlLineCountBytes[1];
                if (lineCount <= 0)
                {
                    throw new ImageStructureException("DNL line count must be positive");
                }

                sawDnl = true;
                pendingMarker = ScanJpegEntropyCodedScan(reader);
            }
            else
            {
                if (payloadLength > 0)
                {
                    reader.Skip(payloadLength, $"JPEG marker FF{marker:X2} payload");
                }
            }
        }
    }

    private static bool IsJpegSofMarker(int marker) =>
        marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;

    private static int ReadJpegMarkerCodeAfterPrefix(PageEntryReader reader)
    {
        while (true)
        {
            int value = reader.ReadByte();
            if (value < 0)
            {
                return -1;
            }

            if (value == 0xFF)
            {
                continue;
            }

            if (value == 0x00)
            {
                throw new ImageStructureException(
                    "invalid JPEG marker code 0x00 after 0xFF outside an entropy scan"
                );
            }

            return value;
        }
    }

    private static int ScanJpegEntropyCodedScan(PageEntryReader reader)
    {
        // Scans the entropy-coded segment in buffered chunks instead of one byte per read:
        // data bytes are skipped with a vectorized search for the 0xFF marker prefix, and a
        // prefix run is carried across chunk boundaries. FF00 (byte stuffing) and RST0-RST7
        // continue the same scan; any other marker code ends it and is returned to the caller.
        bool sawPrefix = false;
        while (true)
        {
            if (!reader.TryGetBuffered(out ReadOnlySpan<byte> chunk))
            {
                throw new ImageStructureException(
                    "truncated entropy-coded scan before the next marker"
                );
            }

            if (!sawPrefix)
            {
                int prefixIndex = chunk.IndexOf((byte)0xFF);
                if (prefixIndex < 0)
                {
                    reader.Consume(chunk.Length);
                    continue;
                }

                reader.Consume(prefixIndex + 1);
                sawPrefix = true;
                continue;
            }

            int codeIndex = chunk.IndexOfAnyExcept((byte)0xFF);
            if (codeIndex < 0)
            {
                // The chunk was all 0xFF; the prefix run continues in the next chunk.
                reader.Consume(chunk.Length);
                continue;
            }

            byte code = chunk[codeIndex];
            reader.Consume(codeIndex + 1);
            sawPrefix = false;
            if (code == 0x00 || (code >= 0xD0 && code <= 0xD7))
            {
                continue;
            }

            return code;
        }
    }

    private static void ValidateWebpStructure(PageEntryReader reader)
    {
        Span<byte> header = stackalloc byte[12];
        int headerLength = reader.ReadUpTo(header);
        if (
            headerLength < 12
            || header[0] != (byte)'R'
            || header[1] != (byte)'I'
            || header[2] != (byte)'F'
            || header[3] != (byte)'F'
            || header[8] != (byte)'W'
            || header[9] != (byte)'E'
            || header[10] != (byte)'B'
            || header[11] != (byte)'P'
        )
        {
            throw new NotRecognizedImageHeaderException();
        }

        uint riffSize = ReadUInt32LittleEndian(header[4..8]);
        long totalLength = reader.DeclaredLength;
        if ((long)riffSize + 8 != totalLength)
        {
            throw new ImageStructureException(
                $"RIFF size {riffSize} does not match the entry length {totalLength}"
            );
        }

        bool hasVp8 = false;
        bool hasVp8L = false;
        bool hasVp8X = false;
        bool hasAnmf = false;
        int chunkCount = 0;
        Span<byte> chunkHeader = stackalloc byte[8];

        while (reader.TotalRead < totalLength)
        {
            long remaining = totalLength - reader.TotalRead;
            if (remaining < 8)
            {
                throw new ImageStructureException("truncated WebP chunk header");
            }

            reader.ReadExactly(chunkHeader, "WebP chunk header");
            string fourcc = Encoding.ASCII.GetString(chunkHeader[0..4]);
            uint chunkSize = ReadUInt32LittleEndian(chunkHeader[4..8]);
            long paddedSize = (long)chunkSize + (chunkSize & 1u);
            if (paddedSize > totalLength - reader.TotalRead)
            {
                throw new ImageStructureException(
                    $"WebP chunk '{fourcc}' extends past the end of the entry"
                );
            }

            if (fourcc == "VP8 ")
            {
                hasVp8 = true;
            }
            else if (fourcc == "VP8L")
            {
                hasVp8L = true;
            }
            else if (fourcc == "VP8X")
            {
                hasVp8X = true;
            }
            else if (fourcc == "ANMF")
            {
                hasAnmf = true;
            }

            if (paddedSize > 0)
            {
                reader.Skip(paddedSize, $"WebP chunk '{fourcc}' payload");
            }

            chunkCount++;
        }

        if (chunkCount == 0)
        {
            throw new ImageStructureException("WebP entry contains no chunks");
        }

        if (!hasVp8 && !hasVp8L && !(hasVp8X && hasAnmf))
        {
            throw new ImageStructureException("WebP entry contains no image payload chunk");
        }
    }

    private static void ValidateAvifStructure(PageEntryReader reader)
    {
        long totalLength = reader.DeclaredLength;
        if (totalLength < 8)
        {
            throw new NotRecognizedImageHeaderException();
        }

        bool firstBox = true;
        bool seenFtyp = false;
        bool seenMeta = false;
        bool seenMdat = false;
        Span<byte> boxHeader = stackalloc byte[8];
        Span<byte> extendedSizeBytes = stackalloc byte[8];

        while (reader.TotalRead < totalLength)
        {
            long boxStart = reader.TotalRead;
            string boxType;
            if (firstBox)
            {
                int headerLength = reader.ReadUpTo(boxHeader);
                if (headerLength < 8 || !ImageConstants.IsFtypBoxType(boxHeader[4..8]))
                {
                    throw new NotRecognizedImageHeaderException();
                }

                boxType = "ftyp";
            }
            else
            {
                if (!reader.TryReadExactly(boxHeader, "ISO-BMFF top-level box header"))
                {
                    if (reader.TotalRead >= totalLength)
                    {
                        break;
                    }

                    throw new ImageStructureException("truncated ISO-BMFF top-level box header");
                }

                boxType = Encoding.ASCII.GetString(boxHeader[4..8]);
            }

            uint size32 = ReadUInt32BigEndian(boxHeader[0..4]);
            ulong largeSize = 0;
            if (size32 == 1)
            {
                reader.ReadExactly(extendedSizeBytes, "ISO-BMFF extended box size");
                largeSize = ReadUInt64BigEndian(extendedSizeBytes);
            }

            if (
                !ImageConstants.TryInterpretIsobmffBoxSize(
                    size32,
                    largeSize,
                    out long interpretedSize,
                    out int headerSize
                )
            )
            {
                throw new ImageStructureException(
                    $"ISO-BMFF box '{boxType}' has an invalid 64-bit size"
                );
            }

            long boxSize;
            if (size32 == 0)
            {
                boxSize = totalLength - boxStart;
            }
            else
            {
                boxSize = interpretedSize;
                if (boxSize < 8)
                {
                    throw new ImageStructureException(
                        $"ISO-BMFF box '{boxType}' declared size {boxSize} is smaller than its header"
                    );
                }
            }

            if (boxSize < headerSize)
            {
                throw new ImageStructureException(
                    $"ISO-BMFF box '{boxType}' declared size is smaller than its header"
                );
            }

            if (boxSize > totalLength - boxStart)
            {
                throw new ImageStructureException(
                    $"ISO-BMFF box '{boxType}' extends past the end of the entry"
                );
            }

            long payloadSize = boxSize - headerSize;
            if (boxType == "ftyp")
            {
                if (boxSize > ImageConstants.MaxFtypBoxBytes)
                {
                    throw new ImageStructureException(
                        $"ftyp box size {boxSize} exceeds the maximum supported {ImageConstants.MaxFtypBoxBytes} bytes"
                    );
                }

                if (payloadSize < 8)
                {
                    throw new ImageStructureException(
                        "ftyp box is too small to carry a major brand and minor version"
                    );
                }

                // The declared box fits the entry and the cap, so reading exactly the payload
                // bounds the shared brand scan to the complete ftyp box.
                byte[] payload = new byte[(int)payloadSize];
                reader.ReadExactly(payload, "ftyp payload");
                if (!ImageConstants.FtypBrandsContainAvifBrand(payload))
                {
                    throw new NotRecognizedImageHeaderException();
                }

                seenFtyp = true;
            }
            else
            {
                if (boxType == "meta")
                {
                    if (boxSize < headerSize + 4)
                    {
                        throw new ImageStructureException(
                            "meta box is too small to carry full-box flags"
                        );
                    }

                    seenMeta = true;
                }
                else if (boxType == "mdat")
                {
                    if (payloadSize <= 0)
                    {
                        throw new ImageStructureException("mdat box has an empty payload");
                    }

                    seenMdat = true;
                }

                if (payloadSize > 0)
                {
                    reader.Skip(payloadSize, $"ISO-BMFF box '{boxType}' payload");
                }
            }

            firstBox = false;
        }

        if (!seenFtyp)
        {
            throw new NotRecognizedImageHeaderException();
        }

        if (!seenMeta)
        {
            throw new ImageStructureException("AVIF entry has no meta box");
        }

        if (!seenMdat)
        {
            throw new ImageStructureException("AVIF entry has no non-empty mdat box");
        }
    }

    private static void ValidateTiffStructure(PageEntryReader reader)
    {
        Span<byte> header = stackalloc byte[4];
        int headerLength = reader.ReadUpTo(header);
        if (headerLength < 4)
        {
            throw new NotRecognizedImageHeaderException();
        }

        bool littleEndian;
        if (header[0] == 0x49 && header[1] == 0x49 && header[2] == 0x2A && header[3] == 0x00)
        {
            littleEndian = true;
        }
        else if (header[0] == 0x4D && header[1] == 0x4D && header[2] == 0x00 && header[3] == 0x2A)
        {
            littleEndian = false;
        }
        else
        {
            throw new NotRecognizedImageHeaderException();
        }

        long totalLength = reader.DeclaredLength;
        if (totalLength < 8)
        {
            throw new ImageStructureException(
                "TIFF header is truncated before the first IFD offset"
            );
        }

        Span<byte> offsetBytes = stackalloc byte[4];
        reader.ReadExactly(offsetBytes, "TIFF first IFD offset");
        uint firstIfdOffset = littleEndian
            ? ReadUInt32LittleEndian(offsetBytes)
            : ReadUInt32BigEndian(offsetBytes);
        if (firstIfdOffset < 8)
        {
            throw new ImageStructureException(
                $"TIFF first IFD offset {firstIfdOffset} overlaps the header"
            );
        }

        if (firstIfdOffset > totalLength)
        {
            throw new ImageStructureException(
                "TIFF first IFD offset lies past the end of the entry"
            );
        }

        if (firstIfdOffset > reader.TotalRead)
        {
            reader.Skip(firstIfdOffset - reader.TotalRead, "TIFF data before the first IFD");
        }

        Span<byte> countBytes = stackalloc byte[2];
        if (reader.TotalRead + 2 > totalLength)
        {
            throw new ImageStructureException("TIFF first IFD entry count is truncated");
        }

        reader.ReadExactly(countBytes, "TIFF first IFD entry count");
        ushort entryCount = littleEndian
            ? ReadUInt16LittleEndian(countBytes)
            : ReadUInt16BigEndian(countBytes);
        if (entryCount == 0)
        {
            throw new ImageStructureException("TIFF first IFD has no entries");
        }

        long tableEnd;
        try
        {
            checked
            {
                tableEnd = (long)firstIfdOffset + 2 + (long)entryCount * 12 + 4;
            }
        }
        catch (OverflowException)
        {
            throw new ImageStructureException("TIFF first IFD table size overflows");
        }

        if (tableEnd > totalLength)
        {
            throw new ImageStructureException(
                "TIFF first IFD table extends past the end of the entry"
            );
        }

        long remaining = tableEnd - reader.TotalRead;
        if (remaining > 0)
        {
            reader.Skip(remaining, "TIFF first IFD table");
        }
    }

    private static void ValidateBmpStructure(PageEntryReader reader)
    {
        Span<byte> magic = stackalloc byte[2];
        int magicLength = reader.ReadUpTo(magic);
        if (magicLength < 2 || magic[0] != (byte)'B' || magic[1] != (byte)'M')
        {
            throw new NotRecognizedImageHeaderException();
        }

        long totalLength = reader.DeclaredLength;
        if (totalLength < 18)
        {
            throw new ImageStructureException("BMP header is truncated");
        }

        Span<byte> fileHeaderRest = stackalloc byte[12];
        reader.ReadExactly(fileHeaderRest, "BMP file header");
        uint fileSize = ReadUInt32LittleEndian(fileHeaderRest[0..4]);
        uint pixelOffset = ReadUInt32LittleEndian(fileHeaderRest[8..12]);
        if (fileSize != totalLength)
        {
            throw new ImageStructureException(
                $"BMP file size field {fileSize} does not match the entry length {totalLength}"
            );
        }

        Span<byte> dibSizeBytes = stackalloc byte[4];
        reader.ReadExactly(dibSizeBytes, "BMP DIB header size");
        uint dibSize = ReadUInt32LittleEndian(dibSizeBytes);
        bool coreHeader = dibSize == 12;
        if (!coreHeader && dibSize < 40)
        {
            throw new ImageStructureException($"BMP DIB header size {dibSize} is invalid");
        }

        long headerEnd = 14L + dibSize;
        if (headerEnd > totalLength)
        {
            throw new ImageStructureException("BMP DIB header extends past the end of the entry");
        }

        if (pixelOffset < headerEnd)
        {
            throw new ImageStructureException("BMP pixel data offset lies inside the header");
        }

        if (pixelOffset > totalLength)
        {
            throw new ImageStructureException(
                "BMP pixel data offset extends past the end of the entry"
            );
        }

        long width;
        long height;
        int bitsPerPixel;
        uint compression = 0;
        if (coreHeader)
        {
            Span<byte> coreHeaderBytes = stackalloc byte[8];
            reader.ReadExactly(coreHeaderBytes, "BMP core header");
            width = ReadUInt16LittleEndian(coreHeaderBytes[0..2]);
            height = ReadUInt16LittleEndian(coreHeaderBytes[2..4]);
            ushort planes = ReadUInt16LittleEndian(coreHeaderBytes[4..6]);
            bitsPerPixel = ReadUInt16LittleEndian(coreHeaderBytes[6..8]);
            if (width <= 0 || height <= 0)
            {
                throw new ImageStructureException("BMP width and height must be positive");
            }

            if (planes != 1)
            {
                throw new ImageStructureException($"BMP planes value {planes} is not 1");
            }

            if (!IsValidBmpBitsPerPixel(bitsPerPixel))
            {
                throw new ImageStructureException(
                    $"BMP bits per pixel {bitsPerPixel} is not supported"
                );
            }
        }
        else
        {
            Span<byte> infoHeader = stackalloc byte[16];
            reader.ReadExactly(infoHeader, "BMP info header");
            int widthField = (int)ReadUInt32LittleEndian(infoHeader[0..4]);
            int heightField = (int)ReadUInt32LittleEndian(infoHeader[4..8]);
            ushort planes = ReadUInt16LittleEndian(infoHeader[8..10]);
            bitsPerPixel = ReadUInt16LittleEndian(infoHeader[10..12]);
            compression = ReadUInt32LittleEndian(infoHeader[12..16]);
            if (widthField <= 0)
            {
                throw new ImageStructureException("BMP width must be positive");
            }

            if (heightField == 0)
            {
                throw new ImageStructureException("BMP height must not be zero");
            }

            width = widthField;
            height = heightField == int.MinValue ? 2147483648L : Math.Abs((long)heightField);
            if (planes != 1)
            {
                throw new ImageStructureException($"BMP planes value {planes} is not 1");
            }

            if (!IsValidBmpBitsPerPixel(bitsPerPixel))
            {
                throw new ImageStructureException(
                    $"BMP bits per pixel {bitsPerPixel} is not supported"
                );
            }

            long remainingDib = headerEnd - reader.TotalRead;
            if (remainingDib > 0)
            {
                reader.Skip(remainingDib, "BMP DIB header remainder");
            }
        }

        long paletteOrGap = pixelOffset - reader.TotalRead;
        if (paletteOrGap < 0)
        {
            throw new ImageStructureException(
                "BMP pixel data offset lies before the end of the DIB header"
            );
        }

        if (paletteOrGap > 0)
        {
            reader.Skip(paletteOrGap, "BMP palette data");
        }

        if (compression == 0)
        {
            long pixelBytes;
            try
            {
                checked
                {
                    long rowBits = width * bitsPerPixel;
                    long rowBytes = ((rowBits + 31) / 32) * 4;
                    pixelBytes = rowBytes * height;
                }
            }
            catch (OverflowException)
            {
                throw new ImageStructureException("BMP pixel data size overflows");
            }

            if (pixelBytes > totalLength - pixelOffset)
            {
                throw new ImageStructureException(
                    "BMP pixel data extends past the end of the entry"
                );
            }
        }
        else if (pixelOffset >= totalLength)
        {
            throw new ImageStructureException("BMP compressed pixel payload is empty");
        }
    }

    private static bool IsValidBmpBitsPerPixel(int bitsPerPixel) =>
        bitsPerPixel is 1 or 4 or 8 or 16 or 24 or 32;

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> bytes) =>
        ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];

    private static uint ReadUInt32LittleEndian(ReadOnlySpan<byte> bytes) =>
        bytes[0] | ((uint)bytes[1] << 8) | ((uint)bytes[2] << 16) | ((uint)bytes[3] << 24);

    private static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> bytes) =>
        (ushort)((bytes[0] << 8) | bytes[1]);

    private static ushort ReadUInt16LittleEndian(ReadOnlySpan<byte> bytes) =>
        (ushort)(bytes[0] | (bytes[1] << 8));

    private static ulong ReadUInt64BigEndian(ReadOnlySpan<byte> bytes) =>
        ((ulong)ReadUInt32BigEndian(bytes) << 32) | ReadUInt32BigEndian(bytes[4..]);

    private sealed class NotRecognizedImageHeaderException : Exception { }

    private sealed class ImageStructureException(string message) : Exception(message) { }

    private sealed class EntryReadException : Exception { }

    private sealed class PageFailureException(string message) : Exception(message) { }

    private sealed class PageEntryReader
    {
        private readonly Stream _stream;
        private readonly string _fullName;
        private readonly long _entryLength;
        private readonly long _maxEntryBytes;
        private readonly long _maxArchiveBytes;
        private readonly long _archiveBytesBeforeEntry;
        private readonly CancellationToken _cancellationToken;
        private readonly Action<long>? _progress;
        private readonly PageValidationTelemetry? _telemetry;
        private readonly byte[] _buffer;
        private int _bufferPos;
        private int _bufferLen;
        private bool _streamEnded;
        private long _bytesFetched;
        private uint _crc = 0xFFFFFFFFu;

        public PageEntryReader(
            Stream stream,
            string fullName,
            long entryLength,
            long maxEntryBytes,
            long maxArchiveBytes,
            long archiveBytesBeforeEntry,
            CancellationToken cancellationToken,
            Action<long>? progress,
            byte[] readBuffer,
            PageValidationTelemetry? telemetry = null
        )
        {
            _stream = stream;
            _fullName = fullName;
            _entryLength = entryLength;
            _maxEntryBytes = maxEntryBytes;
            _maxArchiveBytes = maxArchiveBytes;
            _archiveBytesBeforeEntry = archiveBytesBeforeEntry;
            _cancellationToken = cancellationToken;
            _progress = progress;
            _buffer = readBuffer;
            _telemetry = telemetry;
        }

        public long TotalRead { get; private set; }

        public long DeclaredLength => _entryLength;

        public uint ComputeCrc() => _crc ^ 0xFFFFFFFFu;

        /// <summary>
        /// Returns the currently buffered bytes without consuming them, refilling the internal
        /// buffer (one underlying stream read batch, one progress callback) when it is exhausted.
        /// </summary>
        public bool TryGetBuffered(out ReadOnlySpan<byte> chunk)
        {
            if (_bufferPos >= _bufferLen && !FillBuffer())
            {
                chunk = default;
                return false;
            }

            chunk = _buffer.AsSpan(_bufferPos, _bufferLen - _bufferPos);
            return true;
        }

        /// <summary>
        /// Consumes <paramref name="count"/> bytes from the buffered chunk returned by
        /// <see cref="TryGetBuffered"/>, updating the CRC32 and logical position over exactly
        /// those bytes.
        /// </summary>
        public void Consume(int count)
        {
            if (count < 0 || count > _bufferLen - _bufferPos)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            if (count == 0)
            {
                return;
            }

            _telemetry?.RecordBufferConsume();
            ReadOnlySpan<byte> source = _buffer.AsSpan(_bufferPos, count);
            _bufferPos += count;
            UpdateCrc(source);
            TotalRead += count;
        }

        public int Read(Span<byte> destination)
        {
            _telemetry?.RecordRead();
            if (destination.Length == 0)
            {
                return 0;
            }

            if (_bufferPos >= _bufferLen && !FillBuffer())
            {
                return 0;
            }

            int count = Math.Min(_bufferLen - _bufferPos, destination.Length);
            _buffer.AsSpan(_bufferPos, count).CopyTo(destination);
            Consume(count);
            return count;
        }

        public int ReadUpTo(Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = Read(destination[total..]);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }

        public void ReadExactly(Span<byte> destination, string detail)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = Read(destination[total..]);
                if (read <= 0)
                {
                    throw new ImageStructureException(
                        $"unexpected end of entry while reading {detail}"
                    );
                }

                total += read;
            }
        }

        public bool TryReadExactly(Span<byte> destination, string detail)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = Read(destination[total..]);
                if (read <= 0)
                {
                    if (total == 0)
                    {
                        return false;
                    }

                    throw new ImageStructureException(
                        $"unexpected end of entry while reading {detail}"
                    );
                }

                total += read;
            }

            return true;
        }

        public int ReadByte()
        {
            _telemetry?.RecordByteRead();
            if (_bufferPos >= _bufferLen && !FillBuffer())
            {
                return -1;
            }

            byte value = _buffer[_bufferPos++];
            UpdateCrc(value);
            TotalRead++;
            return value;
        }

        public void Skip(long count, string detail)
        {
            while (count > 0)
            {
                if (_bufferPos >= _bufferLen && !FillBuffer())
                {
                    throw new ImageStructureException(
                        $"unexpected end of entry while reading {detail}"
                    );
                }

                int take = (int)Math.Min(count, _bufferLen - _bufferPos);
                ReadOnlySpan<byte> source = _buffer.AsSpan(_bufferPos, take);
                _bufferPos += take;
                UpdateCrc(source);
                TotalRead += take;
                count -= take;
            }
        }

        public void DrainRemaining()
        {
            while (true)
            {
                if (_bufferPos < _bufferLen)
                {
                    int remaining = _bufferLen - _bufferPos;
                    ReadOnlySpan<byte> source = _buffer.AsSpan(_bufferPos, remaining);
                    _bufferPos = _bufferLen;
                    UpdateCrc(source);
                    TotalRead += remaining;
                    continue;
                }

                if (!FillBuffer())
                {
                    return;
                }
            }
        }

        private bool FillBuffer()
        {
            if (_streamEnded)
            {
                return false;
            }

            _bufferPos = 0;
            _bufferLen = 0;
            int total = 0;
            _cancellationToken.ThrowIfCancellationRequested();
            while (total < _buffer.Length)
            {
                int read;
                try
                {
                    _telemetry?.RecordUnderlyingStreamRead();
                    read = _stream.Read(_buffer, total, _buffer.Length - total);
                }
                catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                    when (ex
                            is IOException
                                or InvalidDataException
                                or UnauthorizedAccessException
                                or NotSupportedException
                    )
                {
                    throw new EntryReadException();
                }

                if (read <= 0)
                {
                    _streamEnded = true;
                    break;
                }

                long fetched = _bytesFetched + total;
                if (read > _entryLength - fetched)
                {
                    throw new EntryReadException();
                }

                if (read > _maxEntryBytes - fetched)
                {
                    throw new PageFailureException(
                        $"page entry '{_fullName}' exceeds the maximum allowed entry size of {_maxEntryBytes} bytes"
                    );
                }

                long archiveRemaining = _maxArchiveBytes - _archiveBytesBeforeEntry - fetched;
                if (read > archiveRemaining)
                {
                    throw new PageFailureException(
                        $"archive decompressed size would exceed the maximum allowed total of {_maxArchiveBytes} bytes while reading page entry '{_fullName}'"
                    );
                }

                total += read;
                _cancellationToken.ThrowIfCancellationRequested();
            }

            if (total == 0)
            {
                return false;
            }

            _bufferLen = total;
            _bytesFetched += total;
            // Progress is reported per underlying buffered chunk, never per consumed byte, so a
            // large JPEG scan cannot amplify callbacks into one per byte.
            _progress?.Invoke(_bytesFetched);
            _cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        private void UpdateCrc(byte value)
        {
            _crc = Crc32Table[(_crc ^ value) & 0xFF] ^ (_crc >> 8);
        }

        private void UpdateCrc(ReadOnlySpan<byte> data)
        {
            uint crc = _crc;
            foreach (byte value in data)
            {
                crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
            }

            _crc = crc;
        }
    }
}
