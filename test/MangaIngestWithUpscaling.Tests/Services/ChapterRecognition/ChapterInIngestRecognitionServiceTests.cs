using System.IO.Compression;
using System.Text;
using System.Threading;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterRecognition;

public class ChapterInIngestRecognitionServiceTests : IDisposable
{
    private readonly string _ingestRoot;
    private readonly ILogger<ChapterInIngestRecognitionService> _logger;
    private readonly ChapterInIngestRecognitionService _service;

    public ChapterInIngestRecognitionServiceTests()
    {
        _ingestRoot = Path.Combine(
            Path.GetTempPath(),
            "ingest_recognition_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_ingestRoot);
        _logger = Substitute.For<ILogger<ChapterInIngestRecognitionService>>();
        _service = new ChapterInIngestRecognitionService(
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                Substitute.For<IFileSystem>()
            ),
            Substitute.For<ILibraryFilteringService>(),
            _logger
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_ingestRoot))
        {
            try
            {
                Directory.Delete(_ingestRoot, true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenCbzInSeriesFolderHasNoComicInfo_DerivesSeriesAndTitle()
    {
        string archivePath = Path.Combine(_ingestRoot, "Series", "Chapter 5.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", [1, 2, 3]));

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal("Chapter 5.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 5.cbz"), chapter.RelativePath);
        Assert.Equal(ChapterStorageType.Cbz, chapter.StorageType);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 5", null), chapter.Metadata);
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenCbzHasValidComicInfo_PrefersComicInfoOverPath()
    {
        // Folder and file names say something else entirely; ComicInfo must win.
        string archivePath = Path.Combine(_ingestRoot, "PathSeries", "PathChapter.cbz");
        await CreateArchiveAsync(
            archivePath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Title>ComicTitle</Title><Series>ComicSeries</Series><Number>7</Number></ComicInfo>"
                )
            ),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(Path.Combine("PathSeries", "PathChapter.cbz"), chapter.RelativePath);
        Assert.Equal(new ExtractedMetadata("ComicSeries", "ComicTitle", "7"), chapter.Metadata);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenCbzIsInIngestRootWithoutComicInfo_IsIgnoredAndUntouched()
    {
        string archivePath = Path.Combine(_ingestRoot, "Chapter 1.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", [1, 2, 3]));
        byte[] originalBytes = await File.ReadAllBytesAsync(
            archivePath,
            TestContext.Current.CancellationToken
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Empty(found);
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(archivePath, TestContext.Current.CancellationToken)
        );
        // Per file at Debug, once per run at Information.
        _logger
            .Received(1)
            .Log(
                LogLevel.Debug,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("no parent folder to derive a series from")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        _logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("ignored 1 file(s)")
                    && o.ToString()!.Contains("no parent folder to derive a series from")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenRootCbzComicInfoHasBlankSeries_IsIgnoredWithDistinctReason()
    {
        string archivePath = Path.Combine(_ingestRoot, "Chapter 1.cbz");
        await CreateArchiveAsync(
            archivePath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Title>Chapter 1</Title><Series>   </Series></ComicInfo>"
                )
            ),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Empty(found);
        _logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("ignored 1 file(s)")
                    && o.ToString()!.Contains("ComicInfo.xml has no <Series>")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenSeriesFolderCbzComicInfoHasBlankSeries_DerivesFromPath()
    {
        string archivePath = Path.Combine(_ingestRoot, "Series", "Chapter 1.cbz");
        await CreateArchiveAsync(
            archivePath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Title>Old Title</Title><Series></Series></ComicInfo>"
                )
            ),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 1", null), chapter.Metadata);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenFolderComicInfoHasSeries_YieldsOneChapterForTheFolder()
    {
        string folder = Path.Combine(_ingestRoot, "PathSeries", "Chapter 1");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(
            Path.Combine(folder, "ComicInfo.xml"),
            "<ComicInfo><Title>ComicTitle</Title><Series>ComicSeries</Series><Number>2</Number></ComicInfo>",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            Path.Combine(folder, "001.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0],
            TestContext.Current.CancellationToken
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        // The chapter is the folder, not its ComicInfo.xml; that old shape is what made conversion fail.
        FoundChapter chapter = Assert.Single(found);
        Assert.Equal("Chapter 1.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("PathSeries", "Chapter 1"), chapter.RelativePath);
        Assert.Equal(ChapterStorageType.Folder, chapter.StorageType);
        Assert.Equal(new ExtractedMetadata("ComicSeries", "ComicTitle", "2"), chapter.Metadata);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenFolderOfLooseImagesHasNoComicInfo_DerivesSeriesAndTitle()
    {
        string folder = Path.Combine(_ingestRoot, "Series", "Chapter 5");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(
            Path.Combine(folder, "001.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0],
            TestContext.Current.CancellationToken
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal("Chapter 5.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 5"), chapter.RelativePath);
        Assert.Equal(ChapterStorageType.Folder, chapter.StorageType);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 5", null), chapter.Metadata);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenChapterFolderHasNestedImageFolder_YieldsOneChapterForTheChapterFolder()
    {
        string nested = Path.Combine(_ingestRoot, "Series", "Chapter 5", "scans");
        Directory.CreateDirectory(nested);
        await File.WriteAllBytesAsync(
            Path.Combine(nested, "001.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0],
            TestContext.Current.CancellationToken
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(Path.Combine("Series", "Chapter 5"), chapter.RelativePath);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenFolderAtIngestRootHasNoComicInfo_YieldsNothing()
    {
        string folder = Path.Combine(_ingestRoot, "Chapter 5");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(
            Path.Combine(folder, "001.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0],
            TestContext.Current.CancellationToken
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Empty(found);
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenChapterFolderIsALinkedDirectory_DoesNotYieldChapter()
    {
        string external = Path.Combine(
            Path.GetTempPath(),
            "ingest_link_target_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(external);
        await File.WriteAllBytesAsync(
            Path.Combine(external, "001.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0],
            TestContext.Current.CancellationToken
        );

        string seriesFolder = Path.Combine(_ingestRoot, "Series");
        Directory.CreateDirectory(seriesFolder);
        bool linked = true;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(seriesFolder, "Chapter 5"), external);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            linked = false;
        }

        try
        {
            Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");
            List<FoundChapter> found = await CollectAsync(
                _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
            );

            Assert.Empty(found);
        }
        finally
        {
            Directory.Delete(external, true);
        }
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenSeveralFilesAreIgnored_EmitsOneSummaryWithCountAndReasons()
    {
        await CreateArchiveAsync(Path.Combine(_ingestRoot, "Alpha.cbz"), ("001.jpg", [1, 2, 3]));
        await CreateArchiveAsync(
            Path.Combine(_ingestRoot, "Beta.cbz"),
            ("ComicInfo.xml", Encoding.UTF8.GetBytes("<ComicInfo><Series></Series></ComicInfo>")),
            ("001.jpg", [1, 2, 3])
        );

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Empty(found);
        _logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("ignored 2 file(s)")
                    && o.ToString()!.Contains("1 no ComicInfo.xml and no parent folder")
                    && o.ToString()!
                        .Contains("1 ComicInfo.xml has no <Series> and no parent folder")
                ),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        _logger
            .Received(2)
            .Log(
                LogLevel.Debug,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenSafetyArtifactsAndReplacementTempsExist_IgnoresThem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesFolder = Path.Combine(_ingestRoot, "Series");
        string normalPath = Path.Combine(seriesFolder, "Chapter 5.cbz");
        await CreateArchiveAsync(normalPath, ("001.jpg", [1, 2, 3]));

        string backupPath = Path.Combine(
            seriesFolder,
            $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}.cbz"
        );
        string stagedPath = Path.Combine(
            seriesFolder,
            $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}.cbz"
        );
        byte[] artifactComicInfo = Encoding.UTF8.GetBytes(
            "<ComicInfo><Series>Series</Series><Title>Artifact</Title><Number>9</Number></ComicInfo>"
        );
        await CreateArchiveAsync(
            backupPath,
            ("ComicInfo.xml", artifactComicInfo),
            ("001.jpg", [4, 5, 6])
        );
        await CreateArchiveAsync(
            stagedPath,
            ("ComicInfo.xml", artifactComicInfo),
            ("001.jpg", [7, 8, 9])
        );

        string quarantinePath = Path.Combine(
            seriesFolder,
            $"{TempSiblingPath.DeleteQuarantinePrefix}{Guid.NewGuid():N}.tmp"
        );
        await File.WriteAllTextAsync(quarantinePath, "quarantined bytes", ct);
        string replacementPath = TempSiblingPath.For(normalPath, "merge");
        await File.WriteAllTextAsync(replacementPath, "stale replacement", ct);

        string safetyFolder = Path.Combine(
            seriesFolder,
            $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}"
        );
        Directory.CreateDirectory(safetyFolder);
        await File.WriteAllBytesAsync(
            Path.Combine(safetyFolder, "001.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0],
            ct
        );
        await File.WriteAllTextAsync(
            Path.Combine(safetyFolder, "ComicInfo.xml"),
            "<ComicInfo><Series>Series</Series><Title>Folder artifact</Title><Number>10</Number></ComicInfo>",
            ct
        );

        string replacementFolder = Path.Combine(
            seriesFolder,
            Path.GetFileName(
                TempSiblingPath.For(Path.Combine(seriesFolder, "Chapter 6.cbz"), "merge")
            )
        );
        Directory.CreateDirectory(replacementFolder);
        await File.WriteAllBytesAsync(
            Path.Combine(replacementFolder, "001.jpg"),
            [0xFF, 0xD8, 0xFF, 0xE0],
            ct
        );

        // Truncated legacy pre-#536 staging file: opening it would throw InvalidDataException and
        // log "Failed to process file".
        string legacyPartialPath = Path.Combine(
            seriesFolder,
            "Chapter 5.part-b1c2d3e4f5061728394a5b6c7d8e9f01.cbz"
        );
        byte[] truncatedLegacyBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
        await File.WriteAllBytesAsync(legacyPartialPath, truncatedLegacyBytes, ct);

        List<FoundChapter> found = await CollectAsync(
            _service.FindAllChaptersAt(_ingestRoot, null, ct)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(Path.Combine("Series", "Chapter 5.cbz"), chapter.RelativePath);
        Assert.Equal(ChapterStorageType.Cbz, chapter.StorageType);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 5", null), chapter.Metadata);
        Assert.True(File.Exists(backupPath));
        Assert.True(File.Exists(stagedPath));
        Assert.True(File.Exists(quarantinePath));
        Assert.True(File.Exists(replacementPath));
        Assert.True(File.Exists(legacyPartialPath));
        Assert.True(Directory.Exists(safetyFolder));
        Assert.True(Directory.Exists(replacementFolder));
        Assert.Equal("quarantined bytes", await File.ReadAllTextAsync(quarantinePath, ct));
        Assert.Equal("stale replacement", await File.ReadAllTextAsync(replacementPath, ct));
        Assert.Equal(truncatedLegacyBytes, await File.ReadAllBytesAsync(legacyPartialPath, ct));
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenLegacyPartialStagingFileExists_SkipsWithoutReadingMetadata()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesFolder = Path.Combine(_ingestRoot, "Series");
        string canonicalPath = Path.Combine(seriesFolder, "Chapter 5.cbz");
        await CreateArchiveAsync(canonicalPath, ("001.jpg", [1, 2, 3]));

        // A valid zip with ComicInfo: recognition before the legacy-name skip would have read it
        // and yielded it as a second chapter.
        string validLegacyPath = Path.Combine(
            seriesFolder,
            "Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz"
        );
        await CreateArchiveAsync(
            validLegacyPath,
            (
                "ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Series</Series><Title>Chapter 5</Title><Number>5</Number></ComicInfo>"
                )
            ),
            ("001.jpg", [4, 5, 6])
        );
        // Truncated legacy staging file at the ingest root, matching the production failure.
        string truncatedLegacyPath = Path.Combine(
            _ingestRoot,
            "Chapter 5.part-a1b2c3d4e5f60718293a4b5c6d7e8f90.cbz"
        );
        byte[] truncatedBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
        await File.WriteAllBytesAsync(truncatedLegacyPath, truncatedBytes, ct);
        byte[] validLegacyBytes = await File.ReadAllBytesAsync(validLegacyPath, ct);

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(default(ComicInfoReadResult)));
        var service = new ChapterInIngestRecognitionService(
            metadata,
            Substitute.For<ILibraryFilteringService>(),
            _logger
        );

        List<FoundChapter> found = await CollectAsync(
            service.FindAllChaptersAt(_ingestRoot, null, ct)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(Path.Combine("Series", "Chapter 5.cbz"), chapter.RelativePath);
        Assert.Equal(ChapterStorageType.Cbz, chapter.StorageType);
        Assert.Equal(new ExtractedMetadata("Series", "Chapter 5", null), chapter.Metadata);
        await metadata.Received(1).ReadComicInfoAsync(canonicalPath);
        await metadata.DidNotReceive().ReadComicInfoAsync(validLegacyPath);
        await metadata.DidNotReceive().ReadComicInfoAsync(truncatedLegacyPath);
        Assert.Equal(validLegacyBytes, await File.ReadAllBytesAsync(validLegacyPath, ct));
        Assert.Equal(truncatedBytes, await File.ReadAllBytesAsync(truncatedLegacyPath, ct));
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenMetadataReadCancels_NoFailedToProcessFileErrorLog()
    {
        string archivePath = Path.Combine(_ingestRoot, "Series", "Chapter 1.cbz");
        await CreateArchiveAsync(archivePath, ("001.jpg", [1, 2, 3]));
        using CancellationTokenSource cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
            {
                cancellation.Cancel();
                return Task.FromException<ComicInfoReadResult>(
                    new OperationCanceledException(cancellation.Token)
                );
            });
        var service = new ChapterInIngestRecognitionService(
            metadata,
            Substitute.For<ILibraryFilteringService>(),
            _logger
        );

        List<FoundChapter> found = [];
        Exception? error = null;
        try
        {
            found = await CollectAsync(
                service.FindAllChaptersAt(_ingestRoot, null, cancellation.Token)
            );
        }
        catch (Exception ex)
        {
            error = ex;
        }

        Assert.True(error is null or OperationCanceledException, $"Unexpected exception: {error}");
        Assert.Empty(found);
        _logger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenMetadataThrows_LogsFailedFileAndStillYieldsOthers()
    {
        string goodPath = Path.Combine(_ingestRoot, "Series", "Good.cbz");
        string badPath = Path.Combine(_ingestRoot, "Series", "Bad.cbz");
        await CreateArchiveAsync(goodPath, ("001.jpg", [1, 2, 3]));
        await CreateArchiveAsync(badPath, ("001.jpg", [4, 5, 6]));
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
            {
                string path = ci.Arg<string>();
                if (path.EndsWith("Bad.cbz", StringComparison.Ordinal))
                {
                    return Task.FromException<ComicInfoReadResult>(
                        new InvalidOperationException("boom")
                    );
                }

                return Task.FromResult(
                    new ComicInfoReadResult(true, new ExtractedMetadata("Series", "Good", "1"))
                );
            });
        var service = new ChapterInIngestRecognitionService(
            metadata,
            Substitute.For<ILibraryFilteringService>(),
            _logger
        );

        List<FoundChapter> found = await CollectAsync(
            service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(Path.Combine("Series", "Good.cbz"), chapter.RelativePath);
        _logger
            .Received(1)
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("Failed to process file", StringComparison.Ordinal)
                    && o.ToString()!.Contains("Bad.cbz", StringComparison.Ordinal)
                ),
                Arg.Is<Exception>(ex => ex is InvalidOperationException),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WhenOperationCanceledForUncanceledToken_LogsAndContinues()
    {
        string goodPath = Path.Combine(_ingestRoot, "Series", "Good.cbz");
        string badPath = Path.Combine(_ingestRoot, "Series", "Bad.cbz");
        await CreateArchiveAsync(goodPath, ("001.jpg", [1, 2, 3]));
        await CreateArchiveAsync(badPath, ("001.jpg", [4, 5, 6]));
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(ci =>
            {
                string path = ci.Arg<string>();
                if (path.EndsWith("Bad.cbz", StringComparison.Ordinal))
                {
                    return Task.FromException<ComicInfoReadResult>(
                        new OperationCanceledException(new CancellationToken(false))
                    );
                }

                return Task.FromResult(
                    new ComicInfoReadResult(true, new ExtractedMetadata("Series", "Good", "1"))
                );
            });
        var service = new ChapterInIngestRecognitionService(
            metadata,
            Substitute.For<ILibraryFilteringService>(),
            _logger
        );

        List<FoundChapter> found = await CollectAsync(
            service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        FoundChapter chapter = Assert.Single(found);
        Assert.Equal(Path.Combine("Series", "Good.cbz"), chapter.RelativePath);
        _logger
            .Received(1)
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Is<object>(o =>
                    o.ToString()!.Contains("Failed to process file", StringComparison.Ordinal)
                    && o.ToString()!.Contains("Bad.cbz", StringComparison.Ordinal)
                ),
                Arg.Is<Exception>(ex => ex is OperationCanceledException),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FindAllChaptersAt_WithConfiguredConcurrencyBound_NeverExceedsTheBoundAndYieldsAll()
    {
        const int archiveCount = 24;
        const int bound = 3;
        for (int i = 0; i < archiveCount; i++)
        {
            await CreateArchiveAsync(
                Path.Combine(_ingestRoot, "Series", $"Chapter {i:D2}.cbz"),
                ("001.jpg", [1, 2, 3])
            );
        }

        // Each read stalls long enough for the parallel loop to overlap several candidates, so an
        // unbounded implementation would observably exceed the configured bound.
        var sync = new object();
        int inFlight = 0;
        int maxInFlight = 0;
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(async _ =>
            {
                int current = Interlocked.Increment(ref inFlight);
                lock (sync)
                {
                    if (current > maxInFlight)
                    {
                        maxInFlight = current;
                    }
                }

                await Task.Delay(25, TestContext.Current.CancellationToken);
                Interlocked.Decrement(ref inFlight);
                return new ComicInfoReadResult(true, new ExtractedMetadata("Series", "Title", "1"));
            });
        var service = new ChapterInIngestRecognitionService(
            metadata,
            Substitute.For<ILibraryFilteringService>(),
            _logger,
            maxDegreeOfParallelism: bound
        );

        List<FoundChapter> found = await CollectAsync(
            service.FindAllChaptersAt(_ingestRoot, null, TestContext.Current.CancellationToken)
        );

        Assert.Equal(archiveCount, found.Count);
        Assert.Equal(
            archiveCount,
            found.Select(chapter => chapter.RelativePath).Distinct().Count()
        );
        Assert.True(
            maxInFlight <= bound,
            $"Observed {maxInFlight} concurrent metadata reads; the bound was {bound}."
        );
    }

    private static async Task<List<FoundChapter>> CollectAsync(
        IAsyncEnumerable<FoundChapter> source
    )
    {
        var result = new List<FoundChapter>();
        await foreach (
            FoundChapter chapter in source.WithCancellation(TestContext.Current.CancellationToken)
        )
        {
            result.Add(chapter);
        }

        return result;
    }

    private static async Task CreateArchiveAsync(
        string archivePath,
        params (string Name, byte[] Content)[] entries
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        await using FileStream file = new(archivePath, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            await using Stream entryStream = entry.Open();
            await entryStream.WriteAsync(content, TestContext.Current.CancellationToken);
        }
    }
}
