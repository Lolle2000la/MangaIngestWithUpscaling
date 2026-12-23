using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Testing;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ChapterRecognition;

public class ChapterArchiveValidatorTests : IDisposable
{
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    private static readonly byte[] PngHeader =
    [
        0x89,
        0x50,
        0x4E,
        0x47,
        0x0D,
        0x0A,
        0x1A,
        0x0A,
        0x00,
        0x00,
        0x00,
        0x0D,
    ];

    private static readonly byte[] WebpHeader =
    [
        0x52, // R
        0x49, // I
        0x46, // F
        0x46, // F
        0x1A,
        0x00,
        0x00,
        0x00,
        0x57, // W
        0x45, // E
        0x42, // B
        0x50, // P
        0x56,
        0x50,
        0x38,
        0x20,
    ];

    private static readonly byte[] AvifCompatibleBrandHeader =
    [
        0x00,
        0x00,
        0x00,
        0x1C, // size = 28
        0x66, // f
        0x74, // t
        0x79, // y
        0x70, // p
        0x6D, // m
        0x69, // i
        0x66, // f
        0x31, // 1 (major brand mif1)
        0x00,
        0x00,
        0x00,
        0x00, // minor version
        0x6D,
        0x69,
        0x66,
        0x31, // compatible brand mif1
        0x61,
        0x76,
        0x69,
        0x66, // compatible brand avif (offset 20)
        0x6D,
        0x69,
        0x61,
        0x66, // compatible brand miaf
    ];

    private readonly List<string> _createdArchives = [];

    public void Dispose()
    {
        foreach (string path in _createdArchives)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Validate_WhenArchiveHasOneValidPage_ReturnsHasUsablePages()
    {
        string archivePath = CreateArchive(("001.jpg", JpegHeader));

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Fact]
    public void Validate_WhenArchiveHasOnlyComicInfoAndZeroBytePage_ReturnsNoUsablePages()
    {
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("001.jpg", [])
        );

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.NoUsablePages, result);
    }

    [Fact]
    public void Validate_WhenArchiveHasExtraZeroBytePageBesideGoodPages_ReturnsHasUsablePages()
    {
        string archivePath = CreateArchive(
            ("001.jpg", JpegHeader),
            ("002.png", PngHeader),
            ("003.jpg", [])
        );

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Fact]
    public void Validate_WhenFileIsNotAZip_ReturnsUnreadable()
    {
        string archivePath = WriteRawFile("this is not a zip archive"u8.ToArray());

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.Unreadable, result);
    }

    [Theory]
    [InlineData(".jpeg")]
    [InlineData(".tif")]
    public void Validate_WhenAliasExtensionEntryHasJunkBytesBesideComicInfo_ReturnsNoUsablePages(
        string extension
    )
    {
        // .jpeg/.tif are aliases of formats the detector does recognise, so their content must be
        // inspected like any other.
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ($"001{extension}", [0x00, 0x01, 0x02, 0x03, 0x04])
        );

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.NoUsablePages, result);
    }

    [Fact]
    public void Validate_WhenDetectableEntryHasUnrecognisedBytes_ReturnsNoUsablePages()
    {
        // A non-zero .jpg whose bytes are not a JPEG must not count: the content check is what
        // distinguishes a real page from a placeholder.
        string archivePath = CreateArchive(("001.jpg", [0x00, 0x01, 0x02, 0x03, 0x04]));

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.NoUsablePages, result);
    }

    [Fact]
    public void Validate_WhenTheOnlySupportedEntryCannotBeRead_ReturnsUnreadable()
    {
        // An entry that fails to decompress (encrypted, deflate64, unsupported method, CRC/block
        // error) might be a good page. With nothing else usable, the archive's contents are unknown,
        // so report it as unreadable and let the caller fail open instead of quarantining it.
        string archivePath = CreateCorruptEntryArchive("001.jpg");

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.Unreadable, result);
    }

    [Fact]
    public void Validate_WhenACorruptPageSitsBesideAGoodPage_ReturnsHasUsablePages()
    {
        string archivePath = CreateArchiveWithCorruptPageAndGoodPage();

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".jpeg")]
    [InlineData(".webp")]
    [InlineData(".avif")]
    [InlineData(".tiff")]
    [InlineData(".tif")]
    [InlineData(".bmp")]
    public void TryValidateAllUsablePages_WhenEverySupportedFormatIsStructurallyValid_Passes(
        string extension
    )
    {
        // Two pages with different variant bytes prove every page is validated, not just the first,
        // while non-image entries are skipped.
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ($"001{extension}", StructuralImageFixtures.Valid(extension, 1)),
            ($"002{extension}", StructuralImageFixtures.Valid(extension, 2))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"Expected valid {extension} pages to pass; reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Theory]
    [InlineData(".jpg", ".webp")]
    [InlineData(".jpg", ".png")]
    [InlineData(".jpeg", ".webp")]
    [InlineData(".png", ".jpg")]
    [InlineData(".tif", ".png")]
    [InlineData(".webp", ".avif")]
    [InlineData(".bmp", ".tiff")]
    [InlineData(".avif", ".bmp")]
    public void TryValidateAllUsablePages_WhenContentFormatDiffersFromExtension_Passes(
        string entryExtension,
        string contentExtension
    )
    {
        // The supported-image-extension filter only decides which entries are pages; the parser
        // is chosen from the sniffed content header, so mislabelled pages still validate.
        string archivePath = CreateArchive(
            ($"001{entryExtension}", StructuralImageFixtures.Valid(contentExtension))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(
            result,
            $"Expected {entryExtension} holding {contentExtension} content to pass; reason: {failureReason}"
        );
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpgEntryHoldsAnimatedWebp_Passes()
    {
        // Mirrors the production archive whose *.jpg entries are WebP VP8X payloads.
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.WebpAnimated(1)),
            ("002.jpg", StructuralImageFixtures.WebpAnimated(2))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenMismatchedExtensionHoldsMalformedWebp_FailsUnderDetectedFormat()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.WebpWithTruncatedChunk())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.jpg' is not a structurally valid WebP image: WebP chunk 'VP8L' extends past the end of the entry",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifCompatibleBrandIsBeyondOffset60_Passes()
    {
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("001.avif", StructuralImageFixtures.AvifWithLargeFtypBox())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(
            result,
            $"Expected a compatible-brand AVIF page to pass; reason: {failureReason}"
        );
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void Validate_WhenAvifUsesCompatibleBrandHeader_ReturnsHasUsablePages()
    {
        string archivePath = CreateArchive(("001.avif", AvifCompatibleBrandHeader));

        ChapterArchiveValidationResult result = ChapterArchiveValidator.Validate(archivePath);

        Assert.Equal(ChapterArchiveValidationResult.HasUsablePages, result);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenArchiveHasOnlyNonImageEntries_Fails()
    {
        string archivePath = CreateArchive(
            ("ComicInfo.xml", "<ComicInfo></ComicInfo>"u8.ToArray()),
            ("upscaler.json", "{}"u8.ToArray())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("archive contains no supported image pages", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAZeroLengthPageSitsBesideAGoodPage_Fails()
    {
        string archivePath = CreateArchive(
            ("001.png", StructuralImageFixtures.Png()),
            ("002.png", [])
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '002.png' is empty", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPageHasUnrecognizedBytes_Fails()
    {
        string archivePath = CreateArchive(("001.jpg", [0x00, 0x01, 0x02, 0x03, 0x04]));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '001.jpg' does not have a recognized image header", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPageHeaderIsTruncated_Fails()
    {
        // A prefix of the PNG signature is not a complete recognizable header.
        string archivePath = CreateArchive(("001.png", PngHeader[..4]));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '001.png' does not have a recognized image header", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPageCompressedDataIsCorrupt_Fails()
    {
        string archivePath = CreateCorruptEntryArchive("001.jpg");

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '001.jpg' could not be read completely", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenFileIsNotAZip_Fails()
    {
        string archivePath = WriteRawFile("this is not a zip archive"u8.ToArray());

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.StartsWith("the archive could not be opened or read", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenZipIsTruncated_Fails()
    {
        string validPath = CreateArchive(("001.png", StructuralImageFixtures.Png()));
        byte[] bytes = File.ReadAllBytes(validPath);
        string truncatedPath = WriteRawFile(bytes[..(bytes.Length / 2)]);

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            truncatedPath,
            out string failureReason
        );

        Assert.False(result);
        Assert.StartsWith("the archive could not be opened or read", failureReason);
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".webp")]
    [InlineData(".avif")]
    [InlineData(".tiff")]
    [InlineData(".bmp")]
    public void TryValidateAllUsablePages_WhenOnlyTheMagicHeaderIsPresent_Fails(string extension)
    {
        string archivePath = CreateArchive(
            ($"001{extension}", StructuralImageFixtures.HeaderOnly(extension))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.StartsWith(
            $"page entry '001{extension}' is not a structurally valid ",
            failureReason
        );
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".webp")]
    [InlineData(".avif")]
    [InlineData(".tiff")]
    [InlineData(".bmp")]
    public void TryValidateAllUsablePages_WhenPayloadIsTruncatedMidStream_Fails(string extension)
    {
        string archivePath = CreateArchive(
            ($"001{extension}", StructuralImageFixtures.TruncatedMidPayload(extension))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.StartsWith(
            $"page entry '001{extension}' is not a structurally valid ",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenGoodAndStructurallyMalformedPages_Fails()
    {
        string archivePath = CreateArchive(
            ("001.png", StructuralImageFixtures.Png(1)),
            ("002.png", StructuralImageFixtures.TruncatedMidPayload(".png", 2))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.StartsWith(
            "page entry '002.png' is not a structurally valid PNG image:",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenCentralDirectoryCrc32DoesNotMatch_Fails()
    {
        string archivePath = CreateArchive(
            CompressionLevel.NoCompression,
            ("001.png", StructuralImageFixtures.Png(3))
        );
        PatchCentralDirectoryCrc(archivePath, "001.png");

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal("page entry '001.png' failed its CRC32 integrity check", failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenEntryExceedsMaxEntryBytes_Fails()
    {
        byte[] page = StructuralImageFixtures.Png();
        string archivePath = CreateArchive(("001.png", page));
        long maxEntryBytes = page.Length - 1;

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            CancellationToken.None,
            maxEntryBytes,
            1024 * 1024,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            $"page entry '001.png' exceeds the maximum allowed entry size of {maxEntryBytes} bytes",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenArchiveExceedsMaxArchiveBytes_Fails()
    {
        byte[] first = StructuralImageFixtures.Png(1);
        byte[] second = StructuralImageFixtures.Png(2);
        string archivePath = CreateArchive(("001.png", first), ("002.png", second));
        long maxArchiveBytes = first.Length + second.Length - 1;

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            CancellationToken.None,
            first.Length,
            maxArchiveBytes,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            $"archive decompressed size would exceed the maximum allowed total of {maxArchiveBytes} bytes",
            failureReason
        );
    }

    [Theory]
    [InlineData(0, 1024)]
    [InlineData(-1, 1024)]
    [InlineData(1024, 0)]
    [InlineData(1024, -1)]
    public void TryValidateAllUsablePages_WhenLimitsAreNotPositive_Throws(
        long maxEntryBytes,
        long maxArchiveBytes
    )
    {
        string archivePath = CreateArchive(("001.png", StructuralImageFixtures.Png()));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ChapterArchiveValidator.TryValidateAllUsablePages(
                archivePath,
                CancellationToken.None,
                maxEntryBytes,
                maxArchiveBytes,
                out _
            )
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenTokenIsPreCanceled_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        string archivePath = CreateArchive(("001.png", StructuralImageFixtures.Png()));

        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            ChapterArchiveValidator.TryValidateAllUsablePages(archivePath, cts.Token, out _);
        });
        Assert.True(File.Exists(archivePath));
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenCanceledFromProgressCallback_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        byte[] page = StructuralImageFixtures.Png(3);
        string archivePath = CreateArchive(("001.png", page));
        long lastProgress = 0;
        int progressCalls = 0;

        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            ChapterArchiveValidator.TryValidateAllUsablePages(
                archivePath,
                cts.Token,
                1024 * 1024,
                1024 * 1024,
                out _,
                bytesRead =>
                {
                    progressCalls++;
                    Assert.True(bytesRead > lastProgress);
                    lastProgress = bytesRead;
                    if (bytesRead >= 20)
                    {
                        cts.Cancel();
                    }
                }
            );
        });

        // Progress is reported per buffered chunk: the whole small page arrives in one read
        // batch, and cancellation raised from that callback still propagates.
        Assert.Equal(1, progressCalls);
        Assert.Equal(page.Length, lastProgress);
        Assert.True(File.Exists(archivePath));
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegEntropyPayloadIsLarge_ReportsBoundedProgress()
    {
        const int entropyPayloadBytes = 1024 * 1024;
        byte[] jpeg = StructuralImageFixtures.JpegWithLargeEntropyPayload(entropyPayloadBytes);
        string archivePath = CreateArchive(("001.jpg", jpeg));
        int progressCalls = 0;
        long lastProgress = 0;
        var telemetry = new PageValidationTelemetry();

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            CancellationToken.None,
            8 * 1024 * 1024,
            8 * 1024 * 1024,
            out string failureReason,
            bytesRead =>
            {
                progressCalls++;
                Assert.True(bytesRead > lastProgress);
                lastProgress = bytesRead;
            },
            telemetry
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
        Assert.Equal(jpeg.Length, lastProgress);

        // Progress callbacks alone do not prove chunked scanning: they fire from FillBuffer once
        // per buffered refill, so a scanner that consumed the same buffered chunks byte by byte
        // would still produce ~13 callbacks for a 1 MiB page and pass a progress-only bound.
        // The telemetry counters count the scanner's own calls instead: the fixture's sparse
        // FF00/RST markers keep the chunked scanner in the tens, while a per-byte
        // ReadByte/Read/Consume regression over the 1 MiB payload would push each counter to
        // ~1M and fail the bounds below. The lower halves prove the counters were exercised at
        // all (header parsing and the scan both must run), so the bounds cannot pass vacuously.
        Assert.InRange(progressCalls, 1, 32);
        Assert.True(
            telemetry.UnderlyingStreamReadCalls is > 0 and < 32,
            $"underlying stream reads: {telemetry.UnderlyingStreamReadCalls}"
        );
        Assert.True(
            telemetry.ByteReadCalls is > 0 and < 256,
            $"byte reads: {telemetry.ByteReadCalls}"
        );
        Assert.True(telemetry.ReadCalls is > 0 and < 256, $"span reads: {telemetry.ReadCalls}");
        Assert.True(
            telemetry.BufferConsumeCalls is > 0 and < 256,
            $"buffered consumes: {telemetry.BufferConsumeCalls}"
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegEoiPrefixSplitsAcrossBufferBoundary_Passes()
    {
        const int bufferSize = ChapterArchiveValidator.PageReadBufferSize;
        byte[] jpeg = StructuralImageFixtures.JpegWithEoiPrefixAcrossBufferBoundary();
        Assert.Equal(bufferSize + 1, jpeg.Length);
        Assert.Equal((byte)0xFF, jpeg[bufferSize - 1]);
        Assert.Equal((byte)0xD9, jpeg[bufferSize]);
        string archivePath = CreateArchive(("001.jpg", jpeg));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegEntropyCarriesPrefixAcrossAllFfChunk_Passes()
    {
        const int bufferSize = ChapterArchiveValidator.PageReadBufferSize;
        byte[] jpeg = StructuralImageFixtures.JpegWithLongFillRunAcrossBufferBoundaries();
        Assert.Equal(bufferSize * 2 + 1, jpeg.Length);
        Assert.Equal((byte)0xFF, jpeg[bufferSize - 1]);
        Assert.Equal(-1, jpeg.AsSpan(bufferSize, bufferSize).IndexOfAnyExcept((byte)0xFF));
        Assert.Equal((byte)0xD9, jpeg[bufferSize * 2]);
        string archivePath = CreateArchive(("001.jpg", jpeg));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPngIsInterlaced_Passes()
    {
        string archivePath = CreateArchive(
            ("001.png", StructuralImageFixtures.PngWithInterlace(1, 4))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPngInterlaceMethodIsInvalid_Fails()
    {
        string archivePath = CreateArchive(
            ("001.png", StructuralImageFixtures.PngWithInterlace(2))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.png' is not a structurally valid PNG image: IHDR compression and filter methods must be 0 and interlace must be 0 or 1",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenPngHasTrailingBytesAfterIend_Fails()
    {
        string archivePath = CreateArchive(
            ("001.png", StructuralImageFixtures.PngWithTrailingBytes())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.png' is not a structurally valid PNG image: trailing data after IEND",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenIndexedPngHasPlteBeforeIdat_Passes()
    {
        string archivePath = CreateArchive(
            ("001.png", StructuralImageFixtures.PngIndexedWithPlte())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenIndexedPngHasPlteAfterIdat_Fails()
    {
        string archivePath = CreateArchive(
            ("001.png", StructuralImageFixtures.PngIndexedWithPlteAfterIdat())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.png' is not a structurally valid PNG image: indexed-colour PNG is missing a PLTE chunk before IDAT",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegSosPrecedesSof_Fails()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegWithSosBeforeSof())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.jpg' is not a structurally valid JPEG image: SOS encountered before a SOF marker",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegHasDnlBeforeSos_Fails()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegWithDnlBeforeSos())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.jpg' is not a structurally valid JPEG image: DNL encountered before a SOS marker",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegHasDnlInsideEntropyScan_Passes()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegWithDnlInsideEntropyScan())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegDefersSofHeightToDnlInsideEntropyScan_Passes()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegWithZeroSofHeightAndDnl())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegHasZeroSofHeightWithoutDnl_Fails()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegWithZeroSofHeightWithoutDnl())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.jpg' is not a structurally valid JPEG image: SOF height is zero but no DNL marker supplied a line count",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegDnlSegmentLengthIsNotFour_Fails()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegWithDnlInvalidSegmentLength())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.jpg' is not a structurally valid JPEG image: DNL segment length 5 is not 4",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegDnlLineCountIsZero_Fails()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegWithDnlZeroLineCount())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.jpg' is not a structurally valid JPEG image: DNL line count must be positive",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegProgressiveHasMultipleScans_Passes()
    {
        string archivePath = CreateArchive(
            ("001.jpg", StructuralImageFixtures.JpegProgressiveWithMultipleScans())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenJpegIsTruncatedBeforeEoi_Fails()
    {
        byte[] valid = StructuralImageFixtures.Jpeg();
        string archivePath = CreateArchive(("001.jpg", valid[..^2]));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.jpg' is not a structurally valid JPEG image: truncated entropy-coded scan before the next marker",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenWebpIsAnimatedContainer_Passes()
    {
        string archivePath = CreateArchive(("001.webp", StructuralImageFixtures.WebpAnimated()));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenWebpHasOddChunkPadding_Passes()
    {
        string archivePath = CreateArchive(
            ("001.webp", StructuralImageFixtures.WebpWithOddChunkPadding())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenWebpChunkIsTruncated_Fails()
    {
        string archivePath = CreateArchive(
            ("001.webp", StructuralImageFixtures.WebpWithTruncatedChunk())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.webp' is not a structurally valid WebP image: WebP chunk 'VP8L' extends past the end of the entry",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifFtypDeclaresOnlyTwelveBytes_Fails()
    {
        // A 12-byte prefix (size + 'ftyp' + avif major brand) is enough for lenient format
        // detection, but strict validation requires the ftyp box to carry the minor version and
        // full payload; declared size 12 leaves only 4 payload bytes.
        byte[] twelveByteFtyp =
        [
            0x00,
            0x00,
            0x00,
            0x0C, // size = 12
            0x66,
            0x74,
            0x79,
            0x70, // ftyp
            0x61,
            0x76,
            0x69,
            0x66, // major brand avif
        ];
        string archivePath = CreateArchive(("001.avif", twelveByteFtyp));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.avif' is not a structurally valid AVIF image: ftyp box is too small to carry a major brand and minor version",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifFtypUsesExtendedSize_Passes()
    {
        string archivePath = CreateArchive(
            ("001.avif", StructuralImageFixtures.AvifWithExtendedSizeFtyp())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifLastBoxHasSizeZero_Passes()
    {
        string archivePath = CreateArchive(
            ("001.avif", StructuralImageFixtures.AvifWithZeroSizeLastBox())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifFtypExceedsCap_Fails()
    {
        string archivePath = CreateArchive(
            ("001.avif", StructuralImageFixtures.AvifWithOversizedFtypBox())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            $"page entry '001.avif' is not a structurally valid AVIF image: ftyp box size 65544 exceeds the maximum supported {ImageConstants.MaxFtypBoxBytes} bytes",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifIsMissingMetaBox_Fails()
    {
        string archivePath = CreateArchive(("001.avif", StructuralImageFixtures.AvifWithoutMeta()));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.avif' is not a structurally valid AVIF image: AVIF entry has no meta box",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenAvifIsMissingMdatBox_Fails()
    {
        string archivePath = CreateArchive(("001.avif", StructuralImageFixtures.AvifWithoutMdat()));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.avif' is not a structurally valid AVIF image: AVIF entry has no non-empty mdat box",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenTiffIsBigEndian_Passes()
    {
        string archivePath = CreateArchive(("001.tiff", StructuralImageFixtures.TiffBigEndian()));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenTiffIfdOffsetOverlapsHeader_Fails()
    {
        string archivePath = CreateArchive(
            ("001.tiff", StructuralImageFixtures.TiffWithIfdOffset(4))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.tiff' is not a structurally valid TIFF image: TIFF first IFD offset 4 overlaps the header",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenTiffIfdOffsetLiesPastEnd_Fails()
    {
        string archivePath = CreateArchive(
            ("001.tiff", StructuralImageFixtures.TiffWithIfdOffset(4096))
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.tiff' is not a structurally valid TIFF image: TIFF first IFD offset lies past the end of the entry",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenTiffIfdHasNoEntries_Fails()
    {
        string archivePath = CreateArchive(
            ("001.tiff", StructuralImageFixtures.TiffWithZeroEntryCount())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.tiff' is not a structurally valid TIFF image: TIFF first IFD has no entries",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenTiffIfdTableExtendsPastEnd_Fails()
    {
        string archivePath = CreateArchive(
            ("001.tiff", StructuralImageFixtures.TiffWithIfdTablePastEnd())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.tiff' is not a structurally valid TIFF image: TIFF first IFD table extends past the end of the entry",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenBmpUsesCoreHeader_Passes()
    {
        string archivePath = CreateArchive(
            ("001.bmp", StructuralImageFixtures.BmpWithCoreHeader())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenBmpIsRle8Compressed_Passes()
    {
        string archivePath = CreateArchive(("001.bmp", StructuralImageFixtures.BmpRle8()));

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.True(result, $"reason: {failureReason}");
        Assert.Equal(string.Empty, failureReason);
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenBmpHasNegativeWidth_Fails()
    {
        string archivePath = CreateArchive(
            ("001.bmp", StructuralImageFixtures.BmpWithNegativeWidth())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.bmp' is not a structurally valid BMP image: BMP width must be positive",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenBmpHasZeroHeight_Fails()
    {
        string archivePath = CreateArchive(
            ("001.bmp", StructuralImageFixtures.BmpWithZeroHeight())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.bmp' is not a structurally valid BMP image: BMP height must not be zero",
            failureReason
        );
    }

    [Fact]
    public void TryValidateAllUsablePages_WhenBmpPixelDataIsTruncated_Fails()
    {
        string archivePath = CreateArchive(
            ("001.bmp", StructuralImageFixtures.BmpWithTruncatedPixels())
        );

        bool result = ChapterArchiveValidator.TryValidateAllUsablePages(
            archivePath,
            out string failureReason
        );

        Assert.False(result);
        Assert.Equal(
            "page entry '001.bmp' is not a structurally valid BMP image: BMP pixel data extends past the end of the entry",
            failureReason
        );
    }

    [Fact]
    public void PageReadBufferSize_CoversFullSniffedFtypBox()
    {
        Assert.True(
            ChapterArchiveValidator.PageReadBufferSize >= ImageConstants.MaxFtypBoxBytes,
            $"PageReadBufferSize ({ChapterArchiveValidator.PageReadBufferSize}) must be at least "
                + $"ImageConstants.MaxFtypBoxBytes ({ImageConstants.MaxFtypBoxBytes}) so the sniffed "
                + "leading buffer covers a full AVIF ftyp compatible-brand scan."
        );
    }

    private string CreateArchive(params (string Name, byte[] Content)[] entries) =>
        CreateArchive(CompressionLevel.Optimal, entries);

    private string CreateArchive(
        CompressionLevel compressionLevel,
        params (string Name, byte[] Content)[] entries
    )
    {
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach ((string name, byte[] content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name, compressionLevel);
                using Stream entryStream = entry.Open();
                entryStream.Write(content);
            }
        }

        _createdArchives.Add(path);
        return path;
    }

    private static void PatchCentralDirectoryCrc(string archivePath, string entryName)
    {
        byte[] bytes = File.ReadAllBytes(archivePath);
        for (int i = 0; i + 46 <= bytes.Length; i++)
        {
            if (
                bytes[i] != 0x50
                || bytes[i + 1] != 0x4B
                || bytes[i + 2] != 0x01
                || bytes[i + 3] != 0x02
            )
            {
                continue;
            }

            int nameLength = bytes[i + 28] | (bytes[i + 29] << 8);
            int extraLength = bytes[i + 30] | (bytes[i + 31] << 8);
            int commentLength = bytes[i + 32] | (bytes[i + 33] << 8);
            if (i + 46 + nameLength > bytes.Length)
            {
                continue;
            }

            string name = Encoding.UTF8.GetString(bytes, i + 46, nameLength);
            if (name == entryName)
            {
                uint crc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i + 16, 4));
                crc ^= 0xFFFFFFFFu;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i + 16, 4), crc);
                File.WriteAllBytes(archivePath, bytes);
                return;
            }

            i += 45 + nameLength + extraLength + commentLength;
        }

        throw new InvalidOperationException(
            $"central directory entry '{entryName}' was not found in '{archivePath}'"
        );
    }

    private string CreateCorruptEntryArchive(string entryName)
    {
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
            using Stream entryStream = entry.Open();
            var payload = new byte[20000];
            new Random(1).NextBytes(payload);
            entryStream.Write(payload);
        }

        CorruptFirstEntryData(path, entryName);
        _createdArchives.Add(path);
        return path;
    }

    private string CreateArchiveWithCorruptPageAndGoodPage()
    {
        const string corruptEntryName = "001.png";
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
        {
            ZipArchiveEntry corrupt = archive.CreateEntry(
                corruptEntryName,
                CompressionLevel.Optimal
            );
            using (Stream corruptStream = corrupt.Open())
            {
                var payload = new byte[20000];
                new Random(1).NextBytes(payload);
                corruptStream.Write(payload);
            }

            ZipArchiveEntry good = archive.CreateEntry("002.jpg", CompressionLevel.Optimal);
            using Stream goodStream = good.Open();
            goodStream.Write(JpegHeader);
        }

        // Only the first entry's deflate stream is damaged; the good page after it stays readable.
        CorruptFirstEntryData(path, corruptEntryName);
        _createdArchives.Add(path);
        return path;
    }

    private static void CorruptFirstEntryData(string path, string firstEntryName)
    {
        // Corrupt bytes inside the deflate stream so decompression throws, while the central
        // directory still enumerates. The local file header is 30 bytes plus the entry name, so the
        // compressed data starts right after that.
        byte[] bytes = File.ReadAllBytes(path);
        int dataStart = 30 + firstEntryName.Length;
        for (int i = dataStart + 1; i < dataStart + 80 && i < bytes.Length; i++)
        {
            bytes[i] = 0xFF;
        }

        File.WriteAllBytes(path, bytes);
    }

    private string WriteRawFile(byte[] content)
    {
        string path = Path.Combine(Path.GetTempPath(), $"chapter_archive_{Guid.NewGuid():N}.cbz");
        File.WriteAllBytes(path, content);
        _createdArchives.Add(path);
        return path;
    }
}
