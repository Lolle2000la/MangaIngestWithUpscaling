using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

public class LibraryArchiveInspectorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("archive_inspector_").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch
            {
                // Best-effort; the temp directory may still be locked.
            }
        }
    }

    [Fact]
    public async Task InspectAsync_WhenArchiveOpensOnce_ReturnsSortedPagesAndParsedComicInfo()
    {
        string path = CreateCbz(
            "Series/Ch1.cbz",
            ("002.png", Encoding.UTF8.GetBytes("second")),
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>S</Series><Title>T</Title><Number>7</Number></ComicInfo>"
                )
            ),
            ("001.png", Encoding.UTF8.GetBytes("first"))
        );
        LibraryArchiveInspector inspector = new();

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: false,
            TestContext.Current.CancellationToken
        );

        Assert.True(inspection.Opened);
        // Page names are ordered like the lists PagesEqualAsync compares, not archive entry order.
        Assert.Equal(["001", "002"], inspection.PageNames);
        Assert.Equal(ArchiveComicInfoStatus.Present, inspection.ComicInfoStatus);
        Assert.Equal(new ExtractedMetadata("S", "T", "7"), inspection.Metadata);
        Assert.False(inspection.ImageFormatsSniffed);
        Assert.Equal(1, inspector.ArchiveOpenCount);
    }

    [Fact]
    public async Task InspectAsync_WhenNoComicInfoEntry_ReportsAbsentWithEmptyMetadata()
    {
        string path = CreateCbz("Series/Ch1.cbz", ("001.png", [1, 2, 3]));
        LibraryArchiveInspector inspector = new();

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: false,
            TestContext.Current.CancellationToken
        );

        Assert.True(inspection.Opened);
        Assert.Equal(ArchiveComicInfoStatus.Absent, inspection.ComicInfoStatus);
        Assert.Equal(
            new ExtractedMetadata(string.Empty, string.Empty, string.Empty),
            inspection.Metadata
        );
        Assert.Null(inspection.ComicInfoException);
    }

    [Fact]
    public async Task InspectAsync_WhenComicInfoUnparsable_ReportsCorruptWithException()
    {
        string path = CreateCbz(
            "Series/Ch1.cbz",
            ("001.png", [1, 2, 3]),
            ("ComicInfo.xml", Encoding.UTF8.GetBytes("<ComicInfo><Series>unclosed"))
        );
        LibraryArchiveInspector inspector = new();

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: false,
            TestContext.Current.CancellationToken
        );

        Assert.True(inspection.Opened);
        Assert.Equal(ArchiveComicInfoStatus.Corrupt, inspection.ComicInfoStatus);
        Assert.Null(inspection.Metadata);
        Assert.NotNull(inspection.ComicInfoException);
    }

    [Theory]
    [InlineData("not a zip archive at all")]
    [InlineData("")]
    public async Task InspectAsync_WhenUnreadable_ReportsNotOpened(string content)
    {
        string path = Path.Combine(_root, "broken.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
        LibraryArchiveInspector inspector = new();

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: true,
            TestContext.Current.CancellationToken
        );

        Assert.False(inspection.Opened);
        // The open was attempted (and failed); the counter counts attempts, not successes.
        Assert.Equal(1, inspector.ArchiveOpenCount);
    }

    [Fact]
    public async Task InspectAsync_WhenMissingPath_ReportsNotOpenedWithoutOpening()
    {
        LibraryArchiveInspector inspector = new();

        ArchiveInspection inspection = await inspector.InspectAsync(
            Path.Combine(_root, "does-not-exist.cbz"),
            sniffImageFormats: true,
            TestContext.Current.CancellationToken
        );

        Assert.False(inspection.Opened);
        Assert.Equal(0, inspector.ArchiveOpenCount);
    }

    [Fact]
    public async Task InspectAsync_WhenEntryExtensionDisagreesWithFormat_SniffingFlagsFixOnlyWhenRequested()
    {
        // JPEG magic bytes under a .png entry name: the canonical extension for the detected
        // format is .jpg, so the extension preflight answer is "fix needed".
        byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
        string path = CreateCbz("Series/Ch1.cbz", ("001.png", jpegBytes));
        LibraryArchiveInspector inspector = new();

        ArchiveInspection sniffed = await inspector.InspectAsync(
            path,
            sniffImageFormats: true,
            TestContext.Current.CancellationToken
        );
        ArchiveInspection notSniffed = await inspector.InspectAsync(
            path,
            sniffImageFormats: false,
            TestContext.Current.CancellationToken
        );

        Assert.True(sniffed.ImageFormatsSniffed);
        Assert.True(sniffed.RequiresImageExtensionFix);
        Assert.False(notSniffed.ImageFormatsSniffed);
        Assert.False(notSniffed.RequiresImageExtensionFix);
        Assert.Equal(2, inspector.ArchiveOpenCount);
    }

    [Fact]
    public async Task InspectAsync_WhenExtensionsCanonical_DoesNotFlagFix()
    {
        byte[] pngBytes =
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
            0x49,
            0x48,
            0x44,
            0x52,
        ];
        string path = CreateCbz("Series/Ch1.cbz", ("001.png", pngBytes));
        LibraryArchiveInspector inspector = new();

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: true,
            TestContext.Current.CancellationToken
        );

        Assert.True(inspection.Opened);
        Assert.True(inspection.ImageFormatsSniffed);
        Assert.False(inspection.RequiresImageExtensionFix);
    }

    [Fact]
    public async Task InspectAsync_WhenImageEntryStreamCorrupt_AbsorbsFixFlagAndKeepsScanning()
    {
        // Regression guard: a corrupt compressed entry stream used to throw out of InspectAsync
        // because the extension-sniff loop had no guard. The old ArchiveRequiresImageExtensionFix
        // preflight caught every exception and answered "requires fix"; the inspection must keep
        // that answer, keep scanning the remaining entries and still answer page names and
        // ComicInfo from the same open.
        byte[] pngBytes =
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
            0x49,
            0x48,
            0x44,
            0x52,
        ];
        string path = CreateCbz(
            "Series/Ch1.cbz",
            ("001.png", pngBytes),
            ("002.png", pngBytes),
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>S</Series><Title>T</Title><Number>7</Number></ComicInfo>"
                )
            )
        );
        CorruptFirstCompressedByte(path, "001.png");
        LibraryArchiveInspector inspector = new();

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: true,
            TestContext.Current.CancellationToken
        );

        Assert.True(inspection.Opened);
        Assert.True(inspection.ImageFormatsSniffed);
        // The corrupt entry answers the old preflight's catch-all "requires fix".
        Assert.True(inspection.RequiresImageExtensionFix);
        // Scanning continued past the corrupt entry: both page names are reported (the corrupt
        // entry still counts as a page) and ComicInfo is still read from the same open.
        Assert.Equal(["001", "002"], inspection.PageNames);
        Assert.Equal(ArchiveComicInfoStatus.Present, inspection.ComicInfoStatus);
        Assert.Equal(new ExtractedMetadata("S", "T", "7"), inspection.Metadata);
    }

    [Fact]
    public async Task InspectAsync_PageClassificationAndMetadataParse_AgreeWithMetadataHandlingService()
    {
        // Parity guard for the de-duplicated parsing: the inspector and the metadata service
        // must classify the same entries as pages (including mixed-case extensions, excluding
        // .gif/.txt/ComicInfo.xml) and parse the same Series/Title/Number from the same XML.
        byte[] pngBytes =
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
            0x49,
            0x48,
            0x44,
            0x52,
        ];
        byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];
        string path = CreateCbz(
            "Parity/Ch1.cbz",
            ("001.JPG", jpegBytes),
            ("002.png", pngBytes),
            ("003.gif", [0x47, 0x49, 0x46, 0x38]),
            ("notes.txt", Encoding.UTF8.GetBytes("not a page")),
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Parity Series</Series><Number>12</Number></ComicInfo>"
                )
            )
        );
        // Same page set under different extensions: PagesEqualAsync compares base names, so a
        // page-predicate drift between the two readers would make this false.
        string equivalent = CreateCbz(
            "Parity/Ch1Equivalent.cbz",
            ("001.jpeg", jpegBytes),
            ("002.webp", pngBytes)
        );
        LibraryArchiveInspector inspector = new();
        MetadataHandlingService metadata = new(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: false,
            TestContext.Current.CancellationToken
        );
        ComicInfoReadResult read = await metadata.ReadComicInfoAsync(path);
        bool pagesEqual = await metadata.PagesEqualAsync(path, equivalent);

        Assert.True(inspection.Opened);
        Assert.Equal(["001", "002"], inspection.PageNames);
        Assert.True(pagesEqual);
        Assert.Equal(ArchiveComicInfoStatus.Present, inspection.ComicInfoStatus);
        Assert.Equal(
            read.HasComicInfo,
            inspection.ComicInfoStatus == ArchiveComicInfoStatus.Present
        );
        // Missing Title parses as an empty string on both sides, not null.
        Assert.Equal(new ExtractedMetadata("Parity Series", string.Empty, "12"), read.Metadata);
        Assert.Equal(read.Metadata, inspection.Metadata);
    }

    [Fact]
    public async Task InspectAsync_WithLooseComicInfoXmlDocument_ParsesIdenticallyToTheMetadataService()
    {
        string xml =
            "<ComicInfo><Series>Loose Series</Series><Title>Chapter 2</Title><Number>2</Number></ComicInfo>";
        LibraryArchiveInspector inspector = new();
        ExtractedMetadata viaShared = MetadataHandlingService.ReadComicInfoMetadata(
            XDocument.Parse(xml)
        );
        string looseDir = Path.Combine(_root, "Loose");
        Directory.CreateDirectory(looseDir);
        string loosePath = Path.Combine(looseDir, "ComicInfo.xml");
        await File.WriteAllTextAsync(loosePath, xml, TestContext.Current.CancellationToken);
        MetadataHandlingService metadata = new(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );

        ComicInfoReadResult read = await metadata.ReadComicInfoAsync(loosePath);

        Assert.True(read.HasComicInfo);
        Assert.Equal(new ExtractedMetadata("Loose Series", "Chapter 2", "2"), viaShared);
        Assert.Equal(viaShared, read.Metadata);
        // A loose XML file is not an archive: the inspector never opens it.
        ArchiveInspection notAnArchive = await inspector.InspectAsync(
            loosePath,
            sniffImageFormats: false,
            TestContext.Current.CancellationToken
        );
        Assert.False(notAnArchive.Opened);
        Assert.Equal(0, inspector.ArchiveOpenCount);
    }

    [Fact]
    public async Task InspectAsync_WhenComicInfoIsNestedOnly_ReportsAbsentLikeTheMetadataService()
    {
        string path = CreateCbz(
            "Nested/Ch1.cbz",
            ("001.png", [1, 2, 3]),
            (
                "Meta/ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Nested Series</Series><Title>Nested</Title><Number>9</Number></ComicInfo>"
                )
            )
        );
        LibraryArchiveInspector inspector = new();
        MetadataHandlingService metadata = new(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );

        ArchiveInspection inspection = await inspector.InspectAsync(
            path,
            sniffImageFormats: false,
            TestContext.Current.CancellationToken
        );
        ComicInfoReadResult read = await metadata.ReadComicInfoAsync(path);

        // Both readers only recognise a root-level entry: a nested file is not the chapter's
        // metadata, so both answer absent/empty rather than parsing it.
        Assert.False(read.HasComicInfo);
        Assert.Equal(ArchiveComicInfoStatus.Absent, inspection.ComicInfoStatus);
        Assert.Equal(read.Metadata, inspection.Metadata);
        Assert.Equal(
            new ExtractedMetadata(string.Empty, string.Empty, string.Empty),
            inspection.Metadata
        );
    }

    private string CreateCbz(string relativePath, params (string Name, byte[] Content)[] entries)
    {
        string path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(content);
        }

        return path;
    }

    /// <summary>
    /// Corrupts the first compressed byte of one deflate-compressed entry so opening/reading the
    /// entry throws, reproducing the corrupt-entry case the sniff loop must absorb.
    /// </summary>
    private static void CorruptFirstCompressedByte(string archivePath, string entryName)
    {
        byte[] bytes = File.ReadAllBytes(archivePath);
        for (int i = 0; i + 30 <= bytes.Length; i++)
        {
            if (
                bytes[i] != 0x50
                || bytes[i + 1] != 0x4B
                || bytes[i + 2] != 0x03
                || bytes[i + 3] != 0x04
            )
            {
                continue;
            }

            int nameLength = bytes[i + 26] | (bytes[i + 27] << 8);
            int extraLength = bytes[i + 28] | (bytes[i + 29] << 8);
            if (nameLength > bytes.Length - i - 30)
            {
                continue;
            }

            string name = Encoding.UTF8.GetString(bytes, i + 30, nameLength);
            if (!string.Equals(name, entryName, StringComparison.Ordinal))
            {
                continue;
            }

            int dataOffset = i + 30 + nameLength + extraLength;
            if (dataOffset >= bytes.Length)
            {
                throw new InvalidOperationException(
                    $"Entry '{entryName}' in '{archivePath}' has no compressed data to corrupt."
                );
            }

            bytes[dataOffset] = 0xE0; // invalid deflate block header
            File.WriteAllBytes(archivePath, bytes);
            return;
        }

        throw new InvalidOperationException(
            $"Entry '{entryName}' was not found in '{archivePath}'."
        );
    }
}
