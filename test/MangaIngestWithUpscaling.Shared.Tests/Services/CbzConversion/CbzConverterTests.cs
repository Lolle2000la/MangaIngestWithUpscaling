using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Threading;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.CbzConversion;

public class CbzConverterTests : IDisposable
{
    private readonly string _tempDir;
    private readonly CbzConverter _converter;
    private readonly RecordingFileSystem _fileSystem = new();

    public CbzConverterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDir);
        _converter = CreateConverter(_fileSystem);
    }

    private static CbzConverter CreateConverter(RecordingFileSystem fileSystem) =>
        new(
            Substitute.For<IStringLocalizer<CbzConverter>>(),
            fileSystem,
            NullLogger<CbzConverter>.Instance,
            // The real marker reader: the extension fix remaps a schema-2 marker's page names to
            // follow the entry renames, which only a real read can exercise.
            new UpscalerJsonHandlingService(
                NullLogger<UpscalerJsonHandlingService>.Instance,
                fileSystem
            )
        );

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    public void ConvertToCbz_ReturnsSameChapter_WhenAlreadyCbz()
    {
        var chapter = new FoundChapter(
            "test.cbz",
            "test.cbz",
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test", "1", null)
        );

        var result = _converter.ConvertToCbz(chapter, _tempDir);

        Assert.Same(chapter, result);
    }

    [Fact]
    public void ConvertToCbz_CorrectsMismatchedImageExtensions()
    {
        var chapterDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(chapterDir);

        // Create a WebP file with .jpg extension (mismatched)
        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        var mismatchedFile = Path.Combine(chapterDir, "page001.jpg");
        File.WriteAllBytes(mismatchedFile, webpHeader);

        // Create a proper JPEG file with .jpg extension (correct)
        byte[] jpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
        var correctFile = Path.Combine(chapterDir, "page002.jpg");
        File.WriteAllBytes(correctFile, jpegHeader);

        var chapter = new FoundChapter(
            "TestChapter",
            "TestChapter",
            ChapterStorageType.Folder,
            new ExtractedMetadata("Test", "1", null)
        );

        var result = _converter.ConvertToCbz(chapter, _tempDir);

        Assert.Equal(ChapterStorageType.Cbz, result.StorageType);
        Assert.Equal("TestChapter.cbz", result.FileName);

        var cbzPath = Path.Combine(_tempDir, "TestChapter.cbz");
        Assert.True(File.Exists(cbzPath));

        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();

        Assert.Equal(2, entries.Count);
        Assert.Contains("page001.webp", entries);
        Assert.Contains("page002.jpg", entries);
    }

    [Fact]
    public void ConvertToCbz_PreservesNonImageFiles()
    {
        var chapterDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(chapterDir);

        // Create an image file
        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        File.WriteAllBytes(Path.Combine(chapterDir, "page001.png"), pngHeader);

        // Create a non-image file (ComicInfo.xml)
        File.WriteAllText(Path.Combine(chapterDir, "ComicInfo.xml"), "<ComicInfo></ComicInfo>");

        var chapter = new FoundChapter(
            "TestChapter",
            "TestChapter",
            ChapterStorageType.Folder,
            new ExtractedMetadata("Test", "1", null)
        );

        var result = _converter.ConvertToCbz(chapter, _tempDir);

        var cbzPath = Path.Combine(_tempDir, "TestChapter.cbz");
        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();

        Assert.Equal(2, entries.Count);
        Assert.Contains("ComicInfo.xml", entries);
        Assert.Contains("page001.png", entries);
    }

    [Fact]
    public void ConvertToCbz_PreservesDirectoryStructure()
    {
        var chapterDir = Path.Combine(_tempDir, "TestChapter");
        var subDir = Path.Combine(chapterDir, "subfolder");
        Directory.CreateDirectory(subDir);

        byte[] jpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
        File.WriteAllBytes(Path.Combine(chapterDir, "page001.jpg"), jpegHeader);
        File.WriteAllBytes(Path.Combine(subDir, "page002.jpg"), jpegHeader);

        var chapter = new FoundChapter(
            "TestChapter",
            "TestChapter",
            ChapterStorageType.Folder,
            new ExtractedMetadata("Test", "1", null)
        );

        var result = _converter.ConvertToCbz(chapter, _tempDir);

        var cbzPath = Path.Combine(_tempDir, "TestChapter.cbz");
        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).OrderBy(n => n).ToList();

        Assert.Equal(2, entries.Count);
        Assert.Contains("page001.jpg", entries);
        Assert.Contains("subfolder/page002.jpg", entries);
    }

    [Fact]
    public void ConvertToCbz_CorrectsMismatchedExtensionInSubdirectory()
    {
        var chapterDir = Path.Combine(_tempDir, "TestChapter");
        var subDir = Path.Combine(chapterDir, "images");
        Directory.CreateDirectory(subDir);

        // Create a PNG file with .jpg extension in subdirectory
        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        File.WriteAllBytes(Path.Combine(subDir, "page001.jpg"), pngHeader);

        var chapter = new FoundChapter(
            "TestChapter",
            "TestChapter",
            ChapterStorageType.Folder,
            new ExtractedMetadata("Test", "1", null)
        );

        var result = _converter.ConvertToCbz(chapter, _tempDir);

        var cbzPath = Path.Combine(_tempDir, "TestChapter.cbz");
        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).ToList();

        Assert.Single(entries);
        Assert.Equal("images/page001.png", entries[0]);
    }

    [Fact]
    public void ConvertToCbz_WhenSourceFolderIsMissing_LeavesNoArchiveBehind()
    {
        var chapter = new FoundChapter(
            "MissingFolder.cbz",
            "MissingFolder",
            ChapterStorageType.Folder,
            new ExtractedMetadata("Test", "1", null)
        );

        Assert.Throws<DirectoryNotFoundException>(() => _converter.ConvertToCbz(chapter, _tempDir));

        // A failed conversion must not leave the half-built archive the next sweep would scan.
        Assert.False(File.Exists(Path.Combine(_tempDir, "MissingFolder.cbz")));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void ConvertToCbz_WhenPublishingFails_LeavesNoArchiveAndDeletesTheTemp()
    {
        string folder = Path.Combine(_tempDir, "PublishFailsChapter");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "page001.jpg"), [0xFF, 0xD8, 0xFF, 0xE0]);

        var chapter = new FoundChapter(
            "PublishFailsChapter.cbz",
            "PublishFailsChapter",
            ChapterStorageType.Folder,
            new ExtractedMetadata("Test", "1", null)
        );

        _fileSystem.FailOnMove = true;
        Assert.Throws<IOException>(() => _converter.ConvertToCbz(chapter, _tempDir));

        Assert.False(File.Exists(Path.Combine(_tempDir, "PublishFailsChapter.cbz")));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void ConvertToCbz_ThrowsForUnsupportedStorageType()
    {
        var chapter = new FoundChapter(
            "test",
            "test",
            (ChapterStorageType)999,
            new ExtractedMetadata("Test", "1", null)
        );

        Assert.Throws<InvalidOperationException>(() => _converter.ConvertToCbz(chapter, _tempDir));
    }

    [Fact]
    public void FixImageExtensionsInCbz_CorrectsMismatchedExtensions()
    {
        // Create a CBZ with mismatched extensions
        var tempCbzDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(tempCbzDir);

        // Create a WebP file with .jpg extension
        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), webpHeader);

        // Create a PNG file with .jpg extension
        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page002.jpg"), pngHeader);

        // Create CBZ
        var cbzPath = Path.Combine(_tempDir, "test.cbz");
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);

        // Fix extensions
        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        // Verify corrections were made
        Assert.True(result);

        // Verify CBZ contents
        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList();

        Assert.Equal(2, entries.Count);
        Assert.Contains("page001.webp", entries);
        Assert.Contains("page002.png", entries);
    }

    [Fact]
    public void FixImageExtensionsInCbz_ReturnsFalseWhenNoChangesNeeded()
    {
        // Create a CBZ with correct extensions
        var tempCbzDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(tempCbzDir);

        // Create a proper JPEG file with .jpg extension
        byte[] jpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), jpegHeader);

        // Create CBZ
        var cbzPath = Path.Combine(_tempDir, "test.cbz");
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);

        // Try to fix extensions
        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        // No corrections should be made
        Assert.False(result);

        // Verify CBZ contents unchanged
        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).ToList();

        Assert.Single(entries);
        Assert.Equal("page001.jpg", entries[0]);
    }

    [Fact]
    public void FixImageExtensionsInCbz_ThrowsForNonExistentFile()
    {
        var nonExistentPath = Path.Combine(_tempDir, "nonexistent.cbz");
        Assert.Throws<FileNotFoundException>(() =>
            _converter.FixImageExtensionsInCbz(nonExistentPath)
        );
    }

    [Fact]
    public void FixImageExtensionsInCbz_PreservesNonImageFiles()
    {
        // Create a CBZ with image and non-image files
        var tempCbzDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(tempCbzDir);

        // Create a WebP file with .jpg extension
        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), webpHeader);

        // Create a non-image file
        File.WriteAllText(Path.Combine(tempCbzDir, "ComicInfo.xml"), "<ComicInfo></ComicInfo>");

        // Create CBZ
        var cbzPath = Path.Combine(_tempDir, "test.cbz");
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);

        // Fix extensions
        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        // Verify corrections were made
        Assert.True(result);

        // Verify CBZ contents
        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList();

        Assert.Equal(2, entries.Count);
        Assert.Contains("ComicInfo.xml", entries);
        Assert.Contains("page001.webp", entries);
    }

    [Fact]
    public void FixImageExtensionsInCbz_RemapsUpscalerJsonMarkerNamesToFollowEntryRenames()
    {
        // The extension fix renames mismatched image entries, so a schema-2 marker's page records
        // must follow the renames (the upscaled archive's names describe the entries it holds)
        // while everything else — root fields, schema version and unknown fields — round-trips.
        var tempCbzDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(tempCbzDir);

        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), webpHeader);

        string markerJson = """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[{"pageIndex":0,"outputEntryName":"page001.jpg","sourceEntryName":"src001.jpg","futureField":{"kept":true}}]}
            """;
        File.WriteAllText(Path.Combine(tempCbzDir, "upscaler.json"), markerJson);

        var cbzPath = Path.Combine(_tempDir, "test.cbz");
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);

        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        Assert.True(result);

        using var archive = ZipFile.OpenRead(cbzPath);
        var entries = archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList();
        Assert.Equal(["page001.webp", "upscaler.json"], entries);

        ZipArchiveEntry marker = archive.GetEntry("upscaler.json")!;
        using StreamReader reader = new(marker.Open());
        using JsonDocument rewritten = JsonDocument.Parse(reader.ReadToEnd());
        JsonElement root = rewritten.RootElement;

        // The renamed entry's record follows the rename; the source side and the root survive.
        Assert.Equal("profile", root.GetProperty("name").GetString());
        Assert.Equal(2, root.GetProperty("scalingFactor").GetInt32());
        Assert.Equal(90, root.GetProperty("quality").GetInt32());
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        JsonElement page = root.GetProperty("pages")[0];
        Assert.Equal(0, page.GetProperty("pageIndex").GetInt32());
        Assert.Equal("page001.webp", page.GetProperty("outputEntryName").GetString());
        Assert.Equal("src001.jpg", page.GetProperty("sourceEntryName").GetString());
        // An unknown per-page field rides the record through the remap (the DTO carrier).
        Assert.True(page.GetProperty("futureField").GetProperty("kept").GetBoolean());
    }

    [Fact]
    public void FixImageExtensionsInCbz_DoesNotRemapSourceEntryNamesCollidingWithRenamedEntries()
    {
        // The source side belongs to the source/original archive, whose entries the extension
        // fix never touches: a sourceEntryName that merely collides with a renamed upscaled
        // entry must survive untouched, while the output side follows the rename.
        var tempCbzDir = Path.Combine(_tempDir, "SourceCollisionChapter");
        Directory.CreateDirectory(tempCbzDir);

        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), webpHeader);

        // Both names name the pre-rename entry: the output side must follow the rename to
        // page001.webp, the source side must stay page001.jpg.
        string markerJson = """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[{"pageIndex":0,"sourceEntryName":"page001.jpg","outputEntryName":"page001.jpg","futureField":{"kept":true}}]}
            """;
        File.WriteAllText(Path.Combine(tempCbzDir, "upscaler.json"), markerJson);

        var cbzPath = Path.Combine(_tempDir, "source-collision.cbz");
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);

        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        Assert.True(result);

        using var archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(
            ["page001.webp", "upscaler.json"],
            archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList()
        );
        ZipArchiveEntry marker = archive.GetEntry("upscaler.json")!;
        using StreamReader reader = new(marker.Open());
        using JsonDocument rewritten = JsonDocument.Parse(reader.ReadToEnd());
        JsonElement page = rewritten.RootElement.GetProperty("pages")[0];
        Assert.Equal("page001.webp", page.GetProperty("outputEntryName").GetString());
        Assert.Equal("page001.jpg", page.GetProperty("sourceEntryName").GetString());
        // The unknown field still rides the record through the remap.
        Assert.True(page.GetProperty("futureField").GetProperty("kept").GetBoolean());
    }

    [Fact]
    public void FixImageExtensionsInCbz_UnderSingleThreadedSynchronizationContext_CompletesWithoutDeadlock()
    {
        // The staging path is reachable from synchronous call paths on threads that carry a
        // single-threaded SynchronizationContext (e.g. a Blazor renderer context via the
        // integrity checker). Blocking an async marker read on such a thread would capture
        // the context for its continuations, and the blocked thread is the only one that
        // could pump them — a deadlock. The concrete marker service must read synchronously.
        string cbzPath = CreateExtensionFixFixture("SyncContextChapter", "sync-context.cbz");

        bool fixReturned = RunFixUnderSingleThreadedContext(_converter, cbzPath);

        Assert.True(fixReturned);
        using var archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(
            ["page001.webp", "upscaler.json"],
            archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList()
        );
    }

    [Fact]
    public void FixImageExtensionsInCbz_UnderSingleThreadedContext_WithAnAsyncOnlyService_OffloadsWithoutDeadlock()
    {
        // An implementation that is not the concrete UpscalerJsonHandlingService takes the
        // thread-pool offload branch: the async read runs on the pool, where no context is
        // captured, and the calling thread only waits.
        string cbzPath = CreateExtensionFixFixture(
            "SyncContextOffloadChapter",
            "sync-context-offload.cbz"
        );
        UpscalerJsonHandlingService real = new(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            new GenericFileSystem()
        );
        IUpscalerJsonHandlingService asyncOnly = Substitute.For<IUpscalerJsonHandlingService>();
        asyncOnly
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(args =>
                real.ReadUpscalerMarkerAsync(args.Arg<string>(), args.Arg<CancellationToken>())
            );
        CbzConverter converter = new(
            Substitute.For<IStringLocalizer<CbzConverter>>(),
            new GenericFileSystem(),
            NullLogger<CbzConverter>.Instance,
            asyncOnly
        );

        bool fixReturned = RunFixUnderSingleThreadedContext(converter, cbzPath);

        Assert.True(fixReturned);
        using var archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(
            ["page001.webp", "upscaler.json"],
            archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList()
        );
    }

    private string CreateExtensionFixFixture(string chapterDirName, string cbzName)
    {
        var tempCbzDir = Path.Combine(_tempDir, chapterDirName);
        Directory.CreateDirectory(tempCbzDir);

        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), webpHeader);
        string markerJson = """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[{"pageIndex":0,"sourceEntryName":"src001.jpg","outputEntryName":"page001.jpg","futureField":{"kept":true}}]}
            """;
        File.WriteAllText(Path.Combine(tempCbzDir, "upscaler.json"), markerJson);

        string cbzPath = Path.Combine(_tempDir, cbzName);
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);
        return cbzPath;
    }

    /// <summary>
    ///     Runs <see cref="CbzConverter.FixImageExtensionsInCbz" /> on a dedicated thread that
    ///     carries a single-threaded, never-pumped <see cref="SynchronizationContext" />, and
    ///     fails the test if it does not complete within the timeout. The worker is a
    ///     background thread so a deadlocked run still lets the test host exit.
    /// </summary>
    private static bool RunFixUnderSingleThreadedContext(CbzConverter converter, string cbzPath)
    {
        SingleThreadSynchronizationContext syncContext = new();
        Exception? failure = null;
        bool completed = false;
        bool fixReturned = false;

        Thread worker = new(() =>
        {
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                fixReturned = converter.FixImageExtensionsInCbz(cbzPath);
                completed = true;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };
        worker.Start();

        Assert.True(
            worker.Join(TimeSpan.FromSeconds(30)),
            "FixImageExtensionsInCbz deadlocked under a single-threaded SynchronizationContext"
        );
        Assert.Null(failure);
        Assert.True(completed);
        return fixReturned;
    }

    /// <summary>
    ///     A <see cref="SynchronizationContext" /> that never pumps: <see
    ///     cref="Post(SendOrPostCallback, object?)" /> queues the continuation and <see
    ///     cref="Send(SendOrPostCallback, object?)" /> fails immediately. While the owner
    ///     thread is blocked inside the call under test, queued continuations never run —
    ///     exactly the deadlock condition the sync-over-async marker read used to create.
    /// </summary>
    private sealed class SingleThreadSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue =
            new();

        public override void Post(SendOrPostCallback d, object? state) =>
            _queue.Enqueue((d, state));

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new NotSupportedException(
                "Send on the blocked single-threaded test context cannot be pumped"
            );
    }

    [Fact]
    public void FixImageExtensionsInCbz_LegacyUpscalerJsonMarker_StaysVerbatimWhenEntriesAreRenamed()
    {
        // A legacy (page-less) marker records no entry names, so there is nothing to remap: the
        // marker must survive the extract/repack byte-identically.
        var tempCbzDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(tempCbzDir);

        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), webpHeader);

        string markerJson = """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90}
            """;
        File.WriteAllText(Path.Combine(tempCbzDir, "upscaler.json"), markerJson);

        var cbzPath = Path.Combine(_tempDir, "test.cbz");
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);

        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        Assert.True(result);

        using var archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(
            ["page001.webp", "upscaler.json"],
            archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList()
        );
        ZipArchiveEntry marker = archive.GetEntry("upscaler.json")!;
        using StreamReader reader = new(marker.Open());
        Assert.Equal(markerJson, reader.ReadToEnd());
    }

    [Fact]
    public void FixImageExtensionsInCbz_KeepsMarkerNamesThatNoEntryWasRenamedFor()
    {
        // Only the renamed entry's record follows the rename; a record naming an entry that kept
        // its name stands as it was.
        var tempCbzDir = Path.Combine(_tempDir, "TestChapter");
        Directory.CreateDirectory(tempCbzDir);

        byte[] webpHeader =
        [
            0x52,
            0x49,
            0x46,
            0x46,
            0x00,
            0x00,
            0x00,
            0x00,
            0x57,
            0x45,
            0x42,
            0x50,
        ];
        File.WriteAllBytes(Path.Combine(tempCbzDir, "page001.jpg"), webpHeader);
        // A proper JPEG keeps its .jpg name: no rename applies to it.
        File.WriteAllBytes(
            Path.Combine(tempCbzDir, "page002.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]
        );

        string markerJson = """
            {"name":"profile","upscalerMethod":0,"scalingFactor":2,"compressionFormat":0,"quality":90,"schemaVersion":2,"pages":[{"pageIndex":0,"outputEntryName":"page001.jpg"},{"pageIndex":1,"outputEntryName":"page002.jpg"}]}
            """;
        File.WriteAllText(Path.Combine(tempCbzDir, "upscaler.json"), markerJson);

        var cbzPath = Path.Combine(_tempDir, "test.cbz");
        ZipFile.CreateFromDirectory(tempCbzDir, cbzPath);

        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        Assert.True(result);

        using var archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(
            ["page001.webp", "page002.jpg", "upscaler.json"],
            archive.Entries.Select(e => e.FullName).OrderBy(e => e).ToList()
        );
        ZipArchiveEntry marker = archive.GetEntry("upscaler.json")!;
        using StreamReader reader = new(marker.Open());
        using JsonDocument rewritten = JsonDocument.Parse(reader.ReadToEnd());
        JsonElement pages = rewritten.RootElement.GetProperty("pages");
        Assert.Equal("page001.webp", pages[0].GetProperty("outputEntryName").GetString());
        Assert.Equal("page002.jpg", pages[1].GetProperty("outputEntryName").GetString());
    }

    [Fact]
    public void FixImageExtensionsInCbz_ReplacesTheChapterWithoutLeavingATempSibling()
    {
        var sourceDir = Path.Combine(_tempDir, "source");
        var libraryDir = Path.Combine(_tempDir, "library");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(libraryDir);

        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        File.WriteAllBytes(Path.Combine(sourceDir, "page001.jpg"), pngHeader);
        var cbzPath = Path.Combine(libraryDir, "test.cbz");
        ZipFile.CreateFromDirectory(sourceDir, cbzPath);

        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        Assert.True(result);
        using (var archive = ZipFile.OpenRead(cbzPath))
        {
            Assert.Equal(["page001.png"], archive.Entries.Select(e => e.FullName));
        }

        // The rebuilt chapter was published by a rename, so the temp that held it is gone.
        Assert.Equal(["test.cbz"], Directory.GetFiles(libraryDir).Select(Path.GetFileName));
    }

    [Fact]
    public void FixImageExtensionsInCbz_WhenTheArchiveCannotBeRead_KeepsTheOriginal()
    {
        var libraryDir = Path.Combine(_tempDir, "library");
        Directory.CreateDirectory(libraryDir);
        var cbzPath = Path.Combine(libraryDir, "test.cbz");
        byte[] notAZip = "not a zip archive"u8.ToArray();
        File.WriteAllBytes(cbzPath, notAZip);

        Assert.Throws<InvalidDataException>(() => _converter.FixImageExtensionsInCbz(cbzPath));

        // The repackaging never got as far as replacing anything: the chapter is untouched.
        Assert.Equal(notAZip, File.ReadAllBytes(cbzPath));
    }

    [Fact]
    public void FixImageExtensionsInCbz_PublishesTheRepackagedChapterThroughTheFileSystem()
    {
        var (libraryDir, cbzPath) = CreateChapterNeedingCorrection();

        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        // Publishing through IFileSystem keeps the chapter's configured owner/group; a bare File.Move
        // hands it to whoever wrote the repackaged copy.
        Assert.True(result);
        RecordingFileSystem.MoveCall move = Assert.Single(_fileSystem.Moves);
        Assert.Equal(cbzPath, move.Destination);
        Assert.Equal(libraryDir, Path.GetDirectoryName(move.Source));
        Assert.StartsWith(".test.extfix.", Path.GetFileName(move.Source));
        Assert.True(move.Overwrite);
    }

    [Fact]
    public void FixImageExtensionsInCbz_WhenPublishingFails_KeepsTheChapterAndDeletesTheTemp()
    {
        var (libraryDir, cbzPath) = CreateChapterNeedingCorrection();
        byte[] before = File.ReadAllBytes(cbzPath);
        _fileSystem.FailOnMove = true;

        Assert.Throws<IOException>(() => _converter.FixImageExtensionsInCbz(cbzPath));

        Assert.Equal(before, File.ReadAllBytes(cbzPath));
        Assert.Equal(["test.cbz"], Directory.GetFiles(libraryDir).Select(Path.GetFileName));
        Assert.False(ChapterArchiveWriteGate.IsTracked(cbzPath));
    }

    [Fact]
    public void FixImageExtensionsInCbz_ReclaimsAStaleTempBesideTheChapter()
    {
        var (libraryDir, cbzPath) = CreateChapterNeedingCorrection();
        string stale = Path.Combine(libraryDir, ".test.splits.abcd0123.cbz.tmp");
        File.WriteAllText(stale, "half a chapter");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));

        bool result = _converter.FixImageExtensionsInCbz(cbzPath);

        Assert.True(result);
        Assert.False(File.Exists(stale));
        Assert.Equal(["test.cbz"], Directory.GetFiles(libraryDir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task FixImageExtensionsInCbz_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        var (libraryDir, cbzPath) = CreateChapterNeedingCorrection();
        byte[] before = File.ReadAllBytes(cbzPath);
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            cbzPath,
            TestContext.Current.CancellationToken
        );

        Task<bool> fix = Task.Run(
            () => _converter.FixImageExtensionsInCbz(cbzPath),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.False(fix.IsCompleted);
        Assert.Equal(before, File.ReadAllBytes(cbzPath));

        held.Dispose();
        Assert.True(
            await fix.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
        );
        using var archive = ZipFile.OpenRead(cbzPath);
        Assert.Equal(["page001.png"], archive.Entries.Select(e => e.FullName));
        Assert.Equal(["test.cbz"], Directory.GetFiles(libraryDir).Select(Path.GetFileName));
    }

    private (string LibraryDir, string CbzPath) CreateChapterNeedingCorrection()
    {
        var sourceDir = Path.Combine(_tempDir, "source");
        var libraryDir = Path.Combine(_tempDir, "library");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(libraryDir);

        // A PNG saved as .jpg, so the extension has to be corrected and the chapter repackaged.
        byte[] pngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        File.WriteAllBytes(Path.Combine(sourceDir, "page001.jpg"), pngHeader);
        var cbzPath = Path.Combine(libraryDir, "test.cbz");
        ZipFile.CreateFromDirectory(sourceDir, cbzPath);
        return (libraryDir, cbzPath);
    }
}
