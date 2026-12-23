using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

/// <summary>
/// Pins the shared archive page selection and output naming rules used by both the streamed server
/// manifests and the local whole-CBZ planner.
/// </summary>
public class ArchivePageEnumeratorTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void SelectOrderedImageEntries_FiltersSortsDedupesAndReportsUnsafeEntries()
    {
        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "10.png", [1, 2, 3]);
            WriteEntry(archive, "2.png", [4, 5]);
            WriteEntry(archive, "001.jpg", [6]);
            WriteEntry(archive, "notes.txt", [7]);
            WriteEntry(archive, "folder/", []);
            WriteEntry(archive, "001.jpg", [8, 9]); // duplicate name; the first wins
            WriteEntry(archive, "../evil.jpg", [10]);
            WriteEntry(archive, "/absolute.jpg", [11]);
        }

        var unsafeEntries = new List<string>();
        using ZipArchive read = new(stream, ZipArchiveMode.Read);
        List<ZipArchiveEntry> selected = ArchivePageEnumerator.SelectOrderedImageEntries(
            read,
            unsafeEntries.Add
        );

        Assert.Equal(
            new[] { "001.jpg", "2.png", "10.png" },
            selected.Select(entry => entry.FullName)
        );
        // The duplicate is the first occurrence (length 1), not the later 2-byte entry.
        Assert.Equal(1, selected[0].Length);
        Assert.Equal(new[] { "../evil.jpg", "/absolute.jpg" }, unsafeEntries);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SelectOrderedImageEntries_WithNoCallbackStillSkipsUnsafeEntries()
    {
        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "../evil.jpg", [1]);
            WriteEntry(archive, "ok.webp", [2]);
        }

        using ZipArchive read = new(stream, ZipArchiveMode.Read);
        List<ZipArchiveEntry> selected = ArchivePageEnumerator.SelectOrderedImageEntries(read);

        Assert.Single(selected);
        Assert.Equal("ok.webp", selected[0].FullName);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("ch/005.jpg", "webp", "ch/005.webp")]
    [InlineData("ch/005.jpg", ".webp", "ch/005.webp")]
    [InlineData("page", "webp", "page.webp")]
    [InlineData("page", ".webp", "page.webp")]
    [InlineData("ch/page", ".webp", "ch/page.webp")]
    public void ReplaceExtension_PreservesFoldersAndNormalizesTheDot(
        string entryName,
        string extension,
        string expected
    )
    {
        Assert.Equal(expected, ArchivePageEnumerator.ReplaceExtension(entryName, extension));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UniqueOutputName_DisambiguatesCollidingStemsAndPreservesFolders()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);

        string first = ArchivePageEnumerator.UniqueOutputName("001.webp", used);
        string second = ArchivePageEnumerator.UniqueOutputName("001.webp", used);
        string third = ArchivePageEnumerator.UniqueOutputName("001.webp", used);
        string nested = ArchivePageEnumerator.UniqueOutputName("ch/001.webp", used);
        string nestedCollision = ArchivePageEnumerator.UniqueOutputName("ch/001.webp", used);

        Assert.Equal("001.webp", first);
        Assert.Equal("001_1.webp", second);
        Assert.Equal("001_2.webp", third);
        Assert.Equal("ch/001.webp", nested);
        Assert.Equal("ch/001_1.webp", nestedCollision);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReplaceExtensionAndUniqueOutputName_DisambiguateSameStemPages()
    {
        string extension = "webp";
        var used = new HashSet<string>(StringComparer.Ordinal);

        string first = ArchivePageEnumerator.UniqueOutputName(
            ArchivePageEnumerator.ReplaceExtension("001.jpg", extension),
            used
        );
        string second = ArchivePageEnumerator.UniqueOutputName(
            ArchivePageEnumerator.ReplaceExtension("001.png", extension),
            used
        );

        Assert.Equal("001.webp", first);
        Assert.Equal("001_1.webp", second);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] data)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using Stream stream = entry.Open();
        stream.Write(data);
    }
}
