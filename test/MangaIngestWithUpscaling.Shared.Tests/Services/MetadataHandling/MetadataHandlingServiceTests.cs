using System.IO.Compression;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.MetadataHandling;

public class MetadataHandlingServiceTests : IDisposable
{
    private readonly MetadataHandlingService _service;
    private readonly string _chapterDir;
    private readonly RecordingFileSystem _fileSystem = new();

    private static readonly byte[] FirstPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
    private static readonly byte[] SecondPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 5, 6, 7, 8];

    public MetadataHandlingServiceTests()
    {
        _service = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            _fileSystem
        );
        _chapterDir = Path.Combine(
            Path.GetTempPath(),
            "metadata_handling_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_chapterDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_chapterDir))
        {
            Directory.Delete(_chapterDir, true);
        }
    }

    [Fact]
    public async Task GetSeriesAndTitleFromComicInfoAsync_ReturnsEmpty_WhenFileDoesNotExist()
    {
        // Act
        var result = await _service.GetSeriesAndTitleFromComicInfoAsync("nonexistent.cbz");

        // Assert
        Assert.Equal(string.Empty, result.Series);
        Assert.Equal(string.Empty, result.ChapterTitle);
        Assert.Equal(string.Empty, result.Number);
    }

    [Fact]
    public async Task PagesEqualAsync_ReturnsTrue_WhenNeitherFileExists()
    {
        // Act
        var result = await _service.PagesEqualAsync("nonexistent1.cbz", "nonexistent2.cbz");

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task AnalyzePageDifferencesAsync_ReturnsEmptyResult_WhenFilesDoNotExist()
    {
        // Act
        var result = await _service.AnalyzePageDifferencesAsync(
            "nonexistent1.cbz",
            "nonexistent2.cbz"
        );

        // Assert
        Assert.Empty(result.MissingPages);
        Assert.Empty(result.ExtraPages);
        Assert.True(result.AreEqual);
        Assert.False(result.CanRepair);
    }

    [Theory]
    [InlineData(null, "upscaled.cbz")]
    [InlineData("original.cbz", null)]
    [InlineData("original.txt", "upscaled.txt")]
    public async Task AnalyzePageDifferencesAsync_FlagsAnUninspectablePath(
        string? original,
        string? upscaled
    )
    {
        // A null/empty/non-cbz path cannot be inspected, so it must not read as "no differences" and
        // let a caller complete a repair without looking.
        var result = await _service.AnalyzePageDifferencesAsync(original, upscaled);

        Assert.True(result.ReadFailed);
        Assert.False(result.AreEqual);
    }

    [Fact]
    public async Task AnalyzePageDifferencesAsync_FlagsACorruptArchive()
    {
        string corrupt = Path.Combine(Path.GetTempPath(), $"corrupt_{Guid.NewGuid():N}.cbz");
        await File.WriteAllTextAsync(corrupt, "not a zip", TestContext.Current.CancellationToken);
        try
        {
            var result = await _service.AnalyzePageDifferencesAsync(corrupt, "nonexistent.cbz");

            // Reported as "no differences", but flagged so the repair path can classify it as terminal
            // instead of a transient restart.
            Assert.Empty(result.MissingPages);
            Assert.True(result.Corrupt);
        }
        finally
        {
            File.Delete(corrupt);
        }
    }

    [Fact]
    public async Task WriteComicInfoAsync_DoesNotThrow_WhenFileDoesNotExist()
    {
        // Act & Assert
        var exception = await Record.ExceptionAsync(() =>
            _service.WriteComicInfoAsync("nonexistent.cbz", new ExtractedMetadata("S", "T", "1"))
        );

        Assert.Null(exception);
    }

    [Fact]
    public async Task WriteComicInfoAsync_AddsComicInfo_KeepingEveryPageEntryInPlace()
    {
        string cbz = CreateChapter(
            ("page001.jpg", FirstPageBytes),
            ("page002.jpg", SecondPageBytes)
        );

        await _service.WriteComicInfoAsync(cbz, new ExtractedMetadata("Series", "Chapter 1", "1"));

        using var archive = ZipFile.OpenRead(cbz);
        // Page order survives the rewrite and the new entry is appended: readers that rely on entry
        // order must see what an in-place ComicInfo write produced.
        Assert.Equal(
            ["page001.jpg", "page002.jpg", "ComicInfo.xml"],
            archive.Entries.Select(e => e.FullName)
        );
        Assert.Equal(FirstPageBytes, ReadEntry(archive.GetEntry("page001.jpg")!));
        Assert.Equal(SecondPageBytes, ReadEntry(archive.GetEntry("page002.jpg")!));

        using var comicInfo = new MemoryStream(ReadEntry(archive.GetEntry("ComicInfo.xml")!));
        XDocument document = XDocument.Load(comicInfo);
        Assert.Equal("Series", document.Root!.Element("Series")!.Value);
        Assert.Equal("Chapter 1", document.Root.Element("Title")!.Value);
        Assert.Equal("1", document.Root.Element("Number")!.Value);
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteComicInfoAsync_WhenTheChapterCannotBeOpened_ThrowsAndLeavesTheOriginal()
    {
        string cbz = Path.Combine(_chapterDir, "Chapter 1.cbz");
        byte[] notAZip = "not a zip archive"u8.ToArray();
        await File.WriteAllBytesAsync(cbz, notAZip, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.WriteComicInfoAsync(cbz, new ExtractedMetadata("S", "T", "1"))
        );

        // The failed rewrite ran against a copy, so the broken chapter is exactly as it was and the
        // copy is gone.
        Assert.Equal(notAZip, File.ReadAllBytes(cbz));
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteComicInfoAsync_WhileTheChapterIsReadRepeatedly_ReadersSeeACompleteArchive()
    {
        // The production failure behind this change: a reader opening the chapter while ComicInfo.xml
        // is rewritten saw "End of Central Directory record could not be found". With the rewrite
        // published by a rename, every open observes a complete archive — the old one or the new one.
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Windows refuses the publishing rename while a reader holds the chapter open."
        );

        const int pageCount = 40;
        string cbz = CreateChapter(
            Enumerable
                .Range(1, pageCount)
                .Select(i => ($"page{i:D3}.jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4 }))
                .ToArray()
        );

        using var stopReading = new CancellationTokenSource();
        int completedReads = 0;
        Exception? readerFailure = null;

        // A dedicated thread rather than the pool: a queued work item first waits for the pool to
        // inject a thread, and on a loaded runner the rewrite loop below can finish in tens of
        // milliseconds before it ever runs, which leaves completedReads at zero on a rewrite that is
        // perfectly atomic. The thread below is scheduled by the OS.
        var reader = new Thread(() =>
        {
            while (!stopReading.IsCancellationRequested)
            {
                try
                {
                    using var archive = ZipFile.OpenRead(cbz);
                    List<string> names = archive.Entries.Select(e => e.FullName).ToList();

                    // A complete archive lists every page in order, optionally followed by the
                    // ComicInfo.xml the rewrite adds. Fewer entries means a reader caught the
                    // archive mid-rewrite.
                    Assert.InRange(names.Count, pageCount, pageCount + 1);
                    for (int i = 0; i < pageCount; i++)
                    {
                        if (names[i] != $"page{i + 1:D3}.jpg")
                        {
                            throw new InvalidOperationException(
                                $"reader saw {names[i]} at position {i} instead of a complete archive"
                            );
                        }
                    }

                    Interlocked.Increment(ref completedReads);
                }
                catch (Exception ex)
                {
                    readerFailure = ex;
                    return;
                }
            }
        })
        {
            IsBackground = true,
            Name = "ComicInfoRewriteReader",
        };

        // Rewrite only once the reader has completed another pass, so every rewrite is preceded by a
        // read of the archive that the previous one published. A reader that stopped making progress
        // either failed (readerFailure says why) or never got a turn; return instead of spinning out
        // the budget and let the assertions below report which.
        async Task WaitForReaderProgressAsync(int baseline)
        {
            long deadline = Environment.TickCount64 + 30_000;
            while (Volatile.Read(ref completedReads) <= baseline)
            {
                if (
                    Volatile.Read(ref readerFailure) is not null
                    || Environment.TickCount64 > deadline
                )
                {
                    return;
                }

                await Task.Yield();
            }
        }

        reader.Start();

        try
        {
            int readsSoFar = 0;
            for (int i = 0; i < 20; i++)
            {
                await WaitForReaderProgressAsync(readsSoFar);
                readsSoFar = Volatile.Read(ref completedReads);

                await _service.WriteComicInfoAsync(
                    cbz,
                    new ExtractedMetadata("Series", $"Chapter {i}", "1")
                );
            }
        }
        finally
        {
            stopReading.Cancel();
            reader.Join();
        }

        Assert.Null(readerFailure);
        Assert.True(
            completedReads > 0,
            "the reader never ran while the chapter was being rewritten"
        );
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteComicInfoAsync_PublishesTheCopyThroughTheFileSystem()
    {
        string cbz = CreateChapter(("page001.jpg", FirstPageBytes));

        await _service.WriteComicInfoAsync(cbz, new ExtractedMetadata("Series", "Chapter 1", "1"));

        // Publishing through IFileSystem (UnixFileSystem chowns the destination) is what keeps the
        // chapter's configured owner/group; a bare File.Move would re-own it on every metadata write.
        RecordingFileSystem.MoveCall move = Assert.Single(_fileSystem.Moves);
        Assert.Equal(cbz, move.Destination);
        Assert.Equal(_chapterDir, Path.GetDirectoryName(move.Source));
        Assert.StartsWith(".Chapter 1.comicinfo.", Path.GetFileName(move.Source));
        Assert.True(move.Overwrite);
    }

    [Fact]
    public async Task WriteComicInfoAsync_WhenPublishingFails_KeepsTheChapterAndDeletesTheTemp()
    {
        string cbz = CreateChapter(
            ("page001.jpg", FirstPageBytes),
            ("page002.jpg", SecondPageBytes)
        );
        byte[] before = File.ReadAllBytes(cbz);
        _fileSystem.FailOnMove = true;

        await Assert.ThrowsAsync<IOException>(() =>
            _service.WriteComicInfoAsync(cbz, new ExtractedMetadata("Series", "Chapter 1", "1"))
        );

        Assert.Equal(before, File.ReadAllBytes(cbz));
        AssertNoTempSibling();
        Assert.False(ChapterArchiveWriteGate.IsTracked(cbz));
    }

    [Fact]
    public async Task WriteComicInfoAsync_ReclaimsAStaleTempBesideTheChapter()
    {
        string cbz = CreateChapter(("page001.jpg", FirstPageBytes));
        string stale = Path.Combine(_chapterDir, ".Chapter 1.splits.abcd0123.cbz.tmp");
        await File.WriteAllTextAsync(
            stale,
            "half a chapter",
            TestContext.Current.CancellationToken
        );
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));

        await _service.WriteComicInfoAsync(cbz, new ExtractedMetadata("Series", "Chapter 1", "1"));

        // The comment on the rewrite claims a hard kill is reclaimed by the sweep; that only holds if
        // the sweep actually runs in the directory the temp is written to.
        Assert.False(File.Exists(stale));
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteComicInfoAsync_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        string cbz = CreateChapter(("page001.jpg", FirstPageBytes));
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            cbz,
            TestContext.Current.CancellationToken
        );

        Task write = Task.Run(
            () =>
                _service.WriteComicInfoAsync(
                    cbz,
                    new ExtractedMetadata("Series", "Chapter 1", "1")
                ),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.False(write.IsCompleted);
        using (var untouched = ZipFile.OpenRead(cbz))
        {
            Assert.DoesNotContain(untouched.Entries, e => e.FullName == "ComicInfo.xml");
        }

        held.Dispose();
        await write.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        using var archive = ZipFile.OpenRead(cbz);
        Assert.Contains(archive.Entries, e => e.FullName == "ComicInfo.xml");
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteComicInfoAsync_ConcurrentWithAnImageRemoval_KeepsBothEffects()
    {
        // A copy-rename publish does not lock the chapter, so without the gate one of these two
        // rewrites is silently discarded and the chapter keeps only one of the effects.
        const string metadataTitle = "Chapter 1";
        string libraryRoot = Path.Combine(_chapterDir, "library-root");
        Directory.CreateDirectory(libraryRoot);
        CbzCleanupMutationScope cleanupScope =
            CbzCleanupMutationScope.ForScratchOutsideLibraryRoots([libraryRoot]);
        for (int round = 0; round < 10; round++)
        {
            string roundDir = Path.Combine(_chapterDir, $"round{round}");
            Directory.CreateDirectory(roundDir);
            string cbz = Path.Combine(roundDir, "Chapter 1.cbz");
            using (var create = ZipFile.Open(cbz, ZipArchiveMode.Create))
            {
                WriteEntry(create, "page001.jpg", FirstPageBytes);
                WriteEntry(create, "page002.jpg", SecondPageBytes);
            }

            await Task.WhenAll(
                _service.WriteComicInfoAsync(
                    cbz,
                    new ExtractedMetadata("Series", metadataTitle, "1")
                ),
                CbzCleanupHelpers.TryRemoveImageByNameAsync(
                    cbz,
                    "page001.jpg",
                    _fileSystem,
                    cleanupScope,
                    NullLogger.Instance
                )
            );

            using var archive = ZipFile.OpenRead(cbz);
            List<string> names = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();
            Assert.Equal(["ComicInfo.xml", "page002.jpg"], names);
            using var comicInfo = new MemoryStream(ReadEntry(archive.GetEntry("ComicInfo.xml")!));
            Assert.Equal(metadataTitle, XDocument.Load(comicInfo).Root!.Element("Title")!.Value);
        }
    }

    private string CreateChapter(params (string Name, byte[] Data)[] entries)
    {
        string cbz = Path.Combine(_chapterDir, "Chapter 1.cbz");
        using var archive = ZipFile.Open(cbz, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            WriteEntry(archive, name, data);
        }

        return cbz;
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] data)
    {
        using Stream stream = archive.CreateEntry(name).Open();
        stream.Write(data);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private void AssertNoTempSibling()
    {
        // Only the chapter itself may remain: a published rewrite consumed its temp, and a failed one
        // deleted it.
        Assert.Equal(
            ["Chapter 1.cbz"],
            Directory
                .GetFiles(_chapterDir)
                .Select(Path.GetFileName)
                .OrderBy(n => n, StringComparer.Ordinal)
        );
    }
}
