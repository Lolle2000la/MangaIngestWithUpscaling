using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

public class CbzCleanupHelpersTests : IDisposable
{
    private readonly string _chapterDir;
    private readonly string _cbzPath;
    private readonly RecordingFileSystem _fileSystem = new();

    private static readonly byte[] FirstPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
    private static readonly byte[] SecondPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 5, 6, 7, 8];

    public CbzCleanupHelpersTests()
    {
        _chapterDir = Path.Combine(
            Path.GetTempPath(),
            "cbz_cleanup_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_chapterDir);
        _cbzPath = Path.Combine(_chapterDir, "Chapter 1.cbz");
    }

    public void Dispose()
    {
        if (Directory.Exists(_chapterDir))
        {
            Directory.Delete(_chapterDir, true);
        }
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_RemovesOnlyTheNamedEntryAndKeepsTheRestIntact()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        HashSet<string> scratchBefore = CaptureCleanupScratchDirectories();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            NullLogger.Instance
        );

        Assert.True(removed);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page002.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
        // The surviving page keeps its exact bytes: the rewrite must not re-encode or drop pages.
        Assert.Equal(SecondPageBytes, ReadEntry(archive.Entries.Single()));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhenTheImageIsMissing_LeavesTheArchiveUnchanged()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] before = File.ReadAllBytes(_cbzPath);
        HashSet<string> scratchBefore = CaptureCleanupScratchDirectories();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page999.jpg",
            _fileSystem,
            NullLogger.Instance
        );

        Assert.False(removed);
        // A miss must not publish a rebuilt archive: nothing changed, so the chapter on disk is the
        // same file, byte for byte.
        Assert.Equal(before, File.ReadAllBytes(_cbzPath));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhenTheArchiveCannotBeOpened_KeepsTheOriginalAndNoTemp()
    {
        byte[] notAZip = "not a zip archive"u8.ToArray();
        await File.WriteAllBytesAsync(_cbzPath, notAZip, TestContext.Current.CancellationToken);
        HashSet<string> scratchBefore = CaptureCleanupScratchDirectories();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            NullLogger.Instance
        );

        Assert.False(removed);
        // The doomed rewrite ran against a copy, so the chapter still holds the bytes that were there.
        Assert.Equal(notAZip, File.ReadAllBytes(_cbzPath));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByBaseNameAsync_RemovesTheEntryWhoseExtensionChanged()
    {
        CreateChapter(("page003.jpg", FirstPageBytes), ("page004.jpg", SecondPageBytes));
        HashSet<string> scratchBefore = CaptureCleanupScratchDirectories();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByBaseNameAsync(
            _cbzPath,
            "page003.jpg",
            _fileSystem,
            NullLogger.Instance
        );

        Assert.True(removed);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page004.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
        Assert.Equal(SecondPageBytes, ReadEntry(archive.Entries.Single()));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_PublishesTheCopyThroughTheFileSystem()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            NullLogger.Instance
        );

        // Publishing through IFileSystem is what keeps the chapter's configured owner/group: a bare
        // File.Move hands it to whoever wrote the copy.
        Assert.True(removed);
        RecordingFileSystem.MoveCall move = Assert.Single(_fileSystem.Moves);
        Assert.Equal(_cbzPath, move.Destination);
        Assert.Equal(_chapterDir, Path.GetDirectoryName(move.Source));
        Assert.StartsWith(".Chapter 1.cleanup.", Path.GetFileName(move.Source));
        Assert.True(move.Overwrite);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhenPublishingFails_KeepsTheChapterAndDeletesTheTemp()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] before = File.ReadAllBytes(_cbzPath);
        HashSet<string> scratchBefore = CaptureCleanupScratchDirectories();
        _fileSystem.FailOnMove = true;

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            NullLogger.Instance
        );

        Assert.False(removed);
        // The swap never happened, so the chapter still holds the page that was to be removed...
        Assert.Equal(before, File.ReadAllBytes(_cbzPath));
        // ...and neither the copy nor a gate reference is left behind.
        AssertNoTempSibling();
        Assert.False(ChapterArchiveWriteGate.IsTracked(_cbzPath));
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_ReclaimsAStaleTempBesideTheChapter()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        string stale = Path.Combine(_chapterDir, ".Chapter 1.splits.abcd0123.cbz.tmp");
        await File.WriteAllTextAsync(
            stale,
            "half a chapter",
            TestContext.Current.CancellationToken
        );
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            NullLogger.Instance
        );

        // A hard kill during any rewrite of this chapter leaves a chapter-sized temp in this folder;
        // the next rewrite there is what reclaims it.
        Assert.True(removed);
        Assert.False(File.Exists(stale));
        AssertNoTempSibling();
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] before = File.ReadAllBytes(_cbzPath);
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            _cbzPath,
            TestContext.Current.CancellationToken
        );

        Task<bool> rewrite = Task.Run(
            () =>
                CbzCleanupHelpers.TryRemoveImageByNameAsync(
                    _cbzPath,
                    "page001.jpg",
                    _fileSystem,
                    NullLogger.Instance
                ),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        // It must sit behind the gate rather than building and publishing its own copy.
        Assert.False(rewrite.IsCompleted);
        Assert.Equal(before, File.ReadAllBytes(_cbzPath));

        held.Dispose();
        Assert.True(
            await rewrite.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
        );
        AssertNoTempSibling();
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithHeldLibraryBatch_MarksAndPublishesOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        string?[] roots = [_chapterDir];
        long before = LibraryArchiveMutationGate.GetMutationVersion(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
                _cbzPath,
                "page001.jpg",
                _fileSystem,
                NullLogger.Instance,
                batch
            );

            Assert.True(removed);
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            // The batch publishes only while its gate is still held, on dispose.
            Assert.Equal(before, LibraryArchiveMutationGate.GetMutationVersion(roots));
            using var archive = ZipFile.OpenRead(_cbzPath);
            Assert.Equal(["page002.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(before + 1, LibraryArchiveMutationGate.GetMutationVersion(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithHeldBatchAndMissingImage_DoesNotMarkOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        string?[] roots = [_chapterDir];
        long beforeVersion = LibraryArchiveMutationGate.GetMutationVersion(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
                _cbzPath,
                "page999.jpg",
                _fileSystem,
                NullLogger.Instance,
                batch
            );

            // Scratch copy/mutation happened outside the library; no library mutation was marked.
            Assert.False(removed);
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeVersion, LibraryArchiveMutationGate.GetMutationVersion(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(beforeVersion, LibraryArchiveMutationGate.GetMutationVersion(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithHeldBatchWhenPublishFails_StillMarksAndPublishesOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        _fileSystem.FailOnMove = true;
        string?[] roots = [_chapterDir];
        long beforeVersion = LibraryArchiveMutationGate.GetMutationVersion(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
                _cbzPath,
                "page001.jpg",
                _fileSystem,
                NullLogger.Instance,
                batch
            );

            // The library temp was created and the publish failed: the partial failure stays marked
            // so disposing the held batch advances the version and invalidates stale snapshots.
            Assert.False(removed);
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeVersion, LibraryArchiveMutationGate.GetMutationVersion(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(beforeVersion + 1, LibraryArchiveMutationGate.GetMutationVersion(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    private void CreateChapter(params (string Name, byte[] Data)[] entries)
    {
        using var archive = ZipFile.Open(_cbzPath, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }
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
        string[] strays = Directory
            .GetFiles(_chapterDir)
            .Where(p => p.EndsWith(".tmp", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(strays);
        Assert.Single(Directory.GetFiles(_chapterDir));
    }

    private static HashSet<string> CaptureCleanupScratchDirectories() =>
        Directory
            .GetDirectories(Path.GetTempPath(), "miwu-cbz-cleanup-*")
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.Ordinal);

    private static void AssertNoNewCleanupScratchDirectories(HashSet<string> before)
    {
        string[] created = Directory
            .GetDirectories(Path.GetTempPath(), "miwu-cbz-cleanup-*")
            .Select(Path.GetFullPath)
            .Where(path => !before.Contains(path))
            .ToArray();
        Assert.Empty(created);
    }
}
