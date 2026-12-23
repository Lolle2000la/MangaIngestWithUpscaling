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

    [Fact]
    public async Task ReadComicInfoAsync_WithLooseComicInfoXml_ReadsMetadataAndReportsHasComicInfo()
    {
        string looseDir = Path.Combine(_chapterDir, "loose");
        Directory.CreateDirectory(looseDir);
        string loosePath = Path.Combine(looseDir, "ComicInfo.xml");
        await File.WriteAllTextAsync(
            loosePath,
            "<ComicInfo><Series>Loose Series</Series><Title>Chapter 4</Title><Number>4</Number></ComicInfo>",
            TestContext.Current.CancellationToken
        );

        ComicInfoReadResult result = await _service.ReadComicInfoAsync(loosePath);

        Assert.True(result.HasComicInfo);
        Assert.Equal(new ExtractedMetadata("Loose Series", "Chapter 4", "4"), result.Metadata);
        Assert.True(MetadataHandlingService.IsSupportedMetadataPath(loosePath));
    }

    [Fact]
    public async Task ReadComicInfoAsync_WithNestedComicInfoXmlInArchive_ReportsAbsentAndEmptyMetadata()
    {
        // Only a root-level ComicInfo.xml entry is the chapter metadata; a nested one is a page
        // container's file and must read as absent, not as the chapter's series.
        string nestedDir = Path.Combine(_chapterDir, "nested");
        Directory.CreateDirectory(nestedDir);
        string cbz = Path.Combine(nestedDir, "Chapter 1.cbz");
        using (var archive = ZipFile.Open(cbz, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "page001.jpg", FirstPageBytes);
            WriteEntry(
                archive,
                "Meta/ComicInfo.xml",
                System.Text.Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Nested Series</Series><Title>Nested</Title><Number>9</Number></ComicInfo>"
                )
            );
        }

        ComicInfoReadResult result = await _service.ReadComicInfoAsync(cbz);

        Assert.False(result.HasComicInfo);
        Assert.Equal(
            new ExtractedMetadata(string.Empty, string.Empty, string.Empty),
            result.Metadata
        );
    }

    [Fact]
    public async Task WriteComicInfoAsync_WithLooseComicInfoXml_UpdatesInPlaceWithoutPublishMove()
    {
        string looseDir = Path.Combine(_chapterDir, "loose-write");
        Directory.CreateDirectory(looseDir);
        string loosePath = Path.Combine(looseDir, "ComicInfo.xml");
        await File.WriteAllTextAsync(
            loosePath,
            "<ComicInfo><Series>Old Series</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>",
            TestContext.Current.CancellationToken
        );

        await _service.WriteComicInfoAsync(
            loosePath,
            new ExtractedMetadata("New Series", "Chapter 1", "1")
        );

        XDocument document = XDocument.Load(loosePath);
        Assert.Equal("New Series", document.Root!.Element("Series")!.Value);
        // A loose XML file is rewritten in place: no staging temp and no publish move through
        // the file system (which would chown a non-archive file).
        Assert.Empty(_fileSystem.Moves);
        Assert.Equal(["ComicInfo.xml"], Directory.GetFiles(looseDir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task TryStageComicInfoWriteAsync_WithCbz_StagesTempWithoutTouchingTargetAndPublishesOnPublish()
    {
        string cbz = CreateChapter(("page001.jpg", FirstPageBytes));
        byte[] before = File.ReadAllBytes(cbz);

        StagedComicInfoWrite? staged = await _service.TryStageComicInfoWriteAsync(
            cbz,
            new ExtractedMetadata("Staged Series", "Chapter 1", "1"),
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(staged);
        Assert.True(File.Exists(staged.TempPath));
        Assert.StartsWith(".Chapter 1.comicinfo.", Path.GetFileName(staged.TempPath));
        // Staging must not commit: the target stays byte-identical until Publish is called.
        Assert.Equal(before, File.ReadAllBytes(cbz));
        Assert.Empty(_fileSystem.Moves);

        staged.Publish();
        // Dispose after a successful publish must leave the published chapter alone.
        staged.Dispose();

        Assert.Empty(Directory.GetFiles(_chapterDir, "*.tmp"));
        ComicInfoReadResult read = await _service.ReadComicInfoAsync(cbz);
        Assert.True(read.HasComicInfo);
        Assert.Equal("Staged Series", read.Metadata.Series);
        Assert.Equal(FirstPageBytes, ReadPageBytes(cbz, "page001.jpg"));
        Assert.Single(_fileSystem.Moves);
        Assert.Equal(cbz, _fileSystem.Moves[0].Destination);
    }

    [Fact]
    public async Task TryStageComicInfoWriteAsync_WhenDisposedUnpublished_RemovesTempAndLeavesTarget()
    {
        string cbz = CreateChapter(("page001.jpg", FirstPageBytes));
        byte[] before = File.ReadAllBytes(cbz);

        StagedComicInfoWrite? staged = await _service.TryStageComicInfoWriteAsync(
            cbz,
            new ExtractedMetadata("Staged Series", "Chapter 1", "1"),
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(staged);
        string tempPath = staged.TempPath;

        staged.Dispose();
        // Disposing again is idempotent.
        staged.Dispose();

        Assert.False(File.Exists(tempPath));
        Assert.Equal(before, File.ReadAllBytes(cbz));
        Assert.Empty(_fileSystem.Moves);
    }

    [Fact]
    public async Task TryStageComicInfoWriteAsync_WithLooseComicInfoXml_ReturnsNull()
    {
        string looseDir = Path.Combine(_chapterDir, "loose-stage");
        Directory.CreateDirectory(looseDir);
        string loosePath = Path.Combine(looseDir, "ComicInfo.xml");
        await File.WriteAllTextAsync(
            loosePath,
            "<ComicInfo><Series>Old Series</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>",
            TestContext.Current.CancellationToken
        );
        byte[] before = File.ReadAllBytes(loosePath);

        StagedComicInfoWrite? staged = await _service.TryStageComicInfoWriteAsync(
            loosePath,
            new ExtractedMetadata("New Series", "Chapter 1", "1"),
            TestContext.Current.CancellationToken
        );

        // A loose ComicInfo.xml is rewritten in place, not staged: the caller falls back to the
        // inline write, and nothing was built beside the file.
        Assert.Null(staged);
        Assert.Equal(before, File.ReadAllBytes(loosePath));
        Assert.Equal(["ComicInfo.xml"], Directory.GetFiles(looseDir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task TryStageComicInfoWriteAsync_WithMissingCbz_ReturnsNull()
    {
        string missing = Path.Combine(_chapterDir, "Missing.cbz");

        StagedComicInfoWrite? staged = await _service.TryStageComicInfoWriteAsync(
            missing,
            new ExtractedMetadata("Series", "Chapter 1", "1"),
            TestContext.Current.CancellationToken
        );

        Assert.Null(staged);
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task ReadComicInfoMetadata_ParsesTheSameTripleForArchivesAndLooseFiles()
    {
        // The shared parser is the single rule both the archive/loose readers and the integrity
        // inspector use; a document with a missing Title must answer an empty string, not null.
        string loosePath = Path.Combine(_chapterDir, "ComicInfo.xml");
        await File.WriteAllTextAsync(
            loosePath,
            "<ComicInfo><Series>S</Series><Number>6</Number></ComicInfo>",
            TestContext.Current.CancellationToken
        );

        ExtractedMetadata viaReader = (await _service.ReadComicInfoAsync(loosePath)).Metadata;
        ExtractedMetadata viaShared = MetadataHandlingService.ReadComicInfoMetadata(
            XDocument.Load(loosePath)
        );

        Assert.Equal(new ExtractedMetadata("S", string.Empty, "6"), viaReader);
        Assert.Equal(viaReader, viaShared);
    }

    private static byte[] ReadPageBytes(string archivePath, string entryName)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return ReadEntry(archive.GetEntry(entryName)!);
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
