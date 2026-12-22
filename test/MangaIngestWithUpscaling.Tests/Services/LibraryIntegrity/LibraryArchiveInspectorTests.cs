using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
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
