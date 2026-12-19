using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

public class UpscalerJsonHandlingServiceTests : IDisposable
{
    private readonly string _chapterDir;
    private readonly string _chapterPath;
    private readonly RecordingFileSystem _fileSystem = new();
    private readonly UpscalerJsonHandlingService _service;

    private static readonly byte[] PageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];

    public UpscalerJsonHandlingServiceTests()
    {
        _chapterDir = Path.Combine(
            Path.GetTempPath(),
            "upscaler_json_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_chapterDir);
        _chapterPath = Path.Combine(_chapterDir, "Chapter 1.cbz");
        _service = new UpscalerJsonHandlingService(
            NullLogger<UpscalerJsonHandlingService>.Instance,
            _fileSystem
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_chapterDir))
        {
            Directory.Delete(_chapterDir, true);
        }
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_PublishesTheCopyThroughTheFileSystem()
    {
        CreateChapter();

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Test Profile"),
            TestContext.Current.CancellationToken
        );

        // Publishing through IFileSystem is what applies the configured owner; a bare File.Move would
        // hand the chapter to whoever wrote the copy.
        RecordingFileSystem.MoveCall move = Assert.Single(_fileSystem.Moves);
        Assert.Equal(_chapterPath, move.Destination);
        Assert.Equal(_chapterDir, Path.GetDirectoryName(move.Source));
        Assert.StartsWith(".Chapter 1.upscalerjson.", Path.GetFileName(move.Source));
        Assert.True(move.Overwrite);
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_AddsTheEntryAndKeepsEveryPageEntry()
    {
        CreateChapter();

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Test Profile"),
            TestContext.Current.CancellationToken
        );

        using var archive = ZipFile.OpenRead(_chapterPath);
        Assert.Equal(["page001.jpg", "upscaler.json"], archive.Entries.Select(e => e.FullName));
        using Stream page = archive.GetEntry("page001.jpg")!.Open();
        using var buffer = new MemoryStream();
        page.CopyTo(buffer);
        Assert.Equal(PageBytes, buffer.ToArray());

        UpscalerProfileJsonDto? written = await _service.ReadUpscalerJsonAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );
        Assert.NotNull(written);
        Assert.Equal("Test Profile", written.Name);
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ReplacesAnExistingEntryInPlace()
    {
        CreateChapter(("upscaler.json", "{\"Name\":\"Old\"}"u8.ToArray()));

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Test Profile"),
            TestContext.Current.CancellationToken
        );

        // A replaced entry is deleted and re-appended, never duplicated or re-ordered around the pages.
        using var archive = ZipFile.OpenRead(_chapterPath);
        Assert.Equal(["page001.jpg", "upscaler.json"], archive.Entries.Select(e => e.FullName));
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_ReclaimsAStaleTempBesideTheChapter()
    {
        CreateChapter();
        string stale = Path.Combine(_chapterDir, ".Chapter 1.splits.abcd0123.cbz.tmp");
        await File.WriteAllTextAsync(
            stale,
            "half a chapter",
            TestContext.Current.CancellationToken
        );
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));

        await _service.WriteUpscalerJsonToChapterAsync(
            _chapterPath,
            CreateProfile("Test Profile"),
            TestContext.Current.CancellationToken
        );

        Assert.False(File.Exists(stale));
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteUpscalerJsonToChapterAsync_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        CreateChapter();
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            _chapterPath,
            TestContext.Current.CancellationToken
        );

        Task write = Task.Run(
            () =>
                _service.WriteUpscalerJsonToChapterAsync(
                    _chapterPath,
                    CreateProfile("Test Profile"),
                    TestContext.Current.CancellationToken
                ),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        // It must sit behind the gate rather than building and publishing its own copy.
        Assert.False(write.IsCompleted);

        held.Dispose();
        await write.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        using var archive = ZipFile.OpenRead(_chapterPath);
        Assert.Contains(archive.Entries, e => e.FullName == "upscaler.json");
    }

    [Fact]
    public async Task WriteUpscalerJsonToStagingFileAsync_WhenGivenALiveCbzPath_Refuses()
    {
        CreateChapter();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.WriteUpscalerJsonToStagingFileAsync(
                _chapterPath,
                CreateProfile("Test Profile"),
                TestContext.Current.CancellationToken
            )
        );

        // A live chapter must only be touched through the gated publish path, never an in-place write.
        using var archive = ZipFile.OpenRead(_chapterPath);
        Assert.DoesNotContain(archive.Entries, e => e.FullName == "upscaler.json");
        AssertNoTempSibling();
    }

    [Fact]
    public async Task WriteUpscalerJsonToStagingFileAsync_WritesTheStagingArchiveInPlace()
    {
        string stagingPath = Path.Combine(_chapterDir, ".Chapter 1.upscaled.abc123.cbz.tmp");
        using (var archive = ZipFile.Open(stagingPath, ZipArchiveMode.Create))
        using (Stream page = archive.CreateEntry("page001.jpg").Open())
        {
            page.Write(PageBytes);
        }

        await _service.WriteUpscalerJsonToStagingFileAsync(
            stagingPath,
            CreateProfile("Test Profile"),
            TestContext.Current.CancellationToken
        );

        Assert.True(File.Exists(stagingPath));
        Assert.Empty(_fileSystem.Moves);
        using var written = ZipFile.OpenRead(stagingPath);
        Assert.Equal(["page001.jpg", "upscaler.json"], written.Entries.Select(e => e.FullName));
        using Stream json = written.GetEntry("upscaler.json")!.Open();
        using var reader = new StreamReader(json);
        string text = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Test Profile", text, StringComparison.Ordinal);
    }

    private void CreateChapter(params (string Name, byte[] Data)[] extraEntries)
    {
        using var archive = ZipFile.Open(_chapterPath, ZipArchiveMode.Create);
        using (Stream page = archive.CreateEntry("page001.jpg").Open())
        {
            page.Write(PageBytes);
        }

        foreach ((string name, byte[] data) in extraEntries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }
    }

    private static UpscalerProfile CreateProfile(string name) =>
        new()
        {
            Name = name,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };

    private void AssertNoTempSibling()
    {
        Assert.Equal(
            ["Chapter 1.cbz"],
            Directory
                .GetFiles(_chapterDir)
                .Select(Path.GetFileName)
                .OrderBy(n => n, StringComparer.Ordinal)
        );
    }
}
