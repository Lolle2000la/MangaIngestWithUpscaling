using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Tests.Services.RepairServices;

/// <summary>
/// Guards the forced-page-stem resolution that lets a repair re-upscale pages present in both
/// archives: forced stems may only narrow or redirect the existing difference (never invent pages),
/// and a source that changed or cannot be read must never read as "no differences".
/// </summary>
public class RepairPageSelectionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_ForcedStemPresentInSource_IsAppendedAfterMissingPages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateSourceCbz(
            ("001.jpg", Encoding.UTF8.GetBytes("original 001")),
            ("002.jpg", Encoding.UTF8.GetBytes("original 002")),
            ("003.jpg", Encoding.UTF8.GetBytes("original 003"))
        );
        try
        {
            var differences = new PageDifferenceResult(["003"], ["extra"]);

            // Input order is deliberately not ordinal: the filtered forced list must be ordinal.
            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                ["002", "001"],
                ct
            );

            // Effective missing = existing missing first, then the forced stems (ordinal).
            Assert.Equal(["003", "001", "002"], result.Differences.MissingPages);
            Assert.Equal(["extra"], result.Differences.ExtraPages);
            Assert.Equal(["001", "002"], result.ForcedStems);
            Assert.False(result.Differences.Corrupt);
            Assert.False(result.Differences.ReadFailed);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_IgnoresAbsentEmptyAndDuplicateForcedStems()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateSourceCbz(
            ("001.jpg", Encoding.UTF8.GetBytes("original 001")),
            ("002.jpg", Encoding.UTF8.GetBytes("original 002"))
        );
        try
        {
            var differences = new PageDifferenceResult([], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                ["999", "", "001", "001"],
                ct
            );

            // "999" is absent from the source (never invented), "" is empty, the duplicate collapses.
            Assert.Equal(["001"], result.Differences.MissingPages);
            Assert.Equal(["001"], result.ForcedStems);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_ForcedStemAlreadyMissing_IsNotDuplicatedAndExtraPagesSurvive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateSourceCbz(("001.jpg", Encoding.UTF8.GetBytes("original 001")));
        try
        {
            var differences = new PageDifferenceResult(["001"], ["extra1", "extra2"]);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                ["001"],
                ct
            );

            Assert.Equal(["001"], result.Differences.MissingPages);
            Assert.Equal(["extra1", "extra2"], result.Differences.ExtraPages);
            Assert.Equal(["001"], result.ForcedStems);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_SkipsNonPageEntriesDirectoryEntriesAndComicInfo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateSourceCbz(
            ("pages/", Array.Empty<byte>()),
            ("pages/001.jpg", Encoding.UTF8.GetBytes("original 001")),
            ("002.png", Encoding.UTF8.GetBytes("original 002")),
            ("ComicInfo.xml", Encoding.UTF8.GetBytes("<ComicInfo/>"))
        );
        try
        {
            var differences = new PageDifferenceResult([], []);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                ["001", "002", "ComicInfo", "pages"],
                ct
            );

            // Nested pages contribute their stem; the directory entry, ComicInfo and non-image
            // entries contribute none, so those forced stems are ignored.
            Assert.Equal(["001", "002"], result.Differences.MissingPages);
            Assert.Equal(["001", "002"], result.ForcedStems);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WithoutForcedStems_ReturnsUnchangedWithoutTouchingSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A source path that does not exist proves the archive is never read on this path.
        string missingSource = Path.Combine(
            Path.GetTempPath(),
            $"repair-selection-missing-{Guid.NewGuid():N}.cbz"
        );
        var differences = new PageDifferenceResult(["001"], ["extra"]);

        RepairPageSelectionResult nullForced = await RepairPageSelection.ResolveAsync(
            differences,
            missingSource,
            null,
            ct
        );
        Assert.Same(differences, nullForced.Differences);
        Assert.Empty(nullForced.ForcedStems);

        RepairPageSelectionResult emptyForced = await RepairPageSelection.ResolveAsync(
            differences,
            missingSource,
            [],
            ct
        );
        Assert.Same(differences, emptyForced.Differences);
        Assert.Empty(emptyForced.ForcedStems);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WithCorruptOrReadFailedDiff_ReturnsUnchangedWithoutTouchingSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = CreateSourceCbz(("001.jpg", Encoding.UTF8.GetBytes("original 001")));
        try
        {
            var corrupt = new PageDifferenceResult([], []) { Corrupt = true };
            RepairPageSelectionResult corruptResult = await RepairPageSelection.ResolveAsync(
                corrupt,
                source,
                ["001"],
                ct
            );
            Assert.Same(corrupt, corruptResult.Differences);
            Assert.Empty(corruptResult.ForcedStems);

            var readFailed = new PageDifferenceResult([], []) { ReadFailed = true };
            RepairPageSelectionResult readFailedResult = await RepairPageSelection.ResolveAsync(
                readFailed,
                source,
                ["001"],
                ct
            );
            Assert.Same(readFailed, readFailedResult.Differences);
            Assert.Empty(readFailedResult.ForcedStems);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WithMalformedSourceArchive_ReturnsCorruptWithoutThrowing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string source = Path.Combine(
            Path.GetTempPath(),
            $"repair-selection-corrupt-{Guid.NewGuid():N}.cbz"
        );
        await File.WriteAllBytesAsync(source, "not a zip archive"u8.ToArray(), ct);
        try
        {
            var differences = new PageDifferenceResult(["001"], ["extra"]);

            RepairPageSelectionResult result = await RepairPageSelection.ResolveAsync(
                differences,
                source,
                ["001"],
                ct
            );

            // A source change/read failure must not read as "no differences": report corrupt with
            // the original difference and no forced stems, instead of throwing.
            Assert.True(result.Differences.Corrupt);
            Assert.False(result.Differences.ReadFailed);
            Assert.Equal(["001"], result.Differences.MissingPages);
            Assert.Equal(["extra"], result.Differences.ExtraPages);
            Assert.Empty(result.ForcedStems);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        string source = CreateSourceCbz(("001.jpg", Encoding.UTF8.GetBytes("original 001")));
        try
        {
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                RepairPageSelection.ResolveAsync(
                    new PageDifferenceResult([], []),
                    source,
                    ["001"],
                    cancelled.Token
                )
            );
        }
        finally
        {
            File.Delete(source);
        }
    }

    private static string CreateSourceCbz(params (string Name, byte[] Content)[] entries)
    {
        string path = Path.Combine(Path.GetTempPath(), $"repair-selection-{Guid.NewGuid():N}.cbz");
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
}
