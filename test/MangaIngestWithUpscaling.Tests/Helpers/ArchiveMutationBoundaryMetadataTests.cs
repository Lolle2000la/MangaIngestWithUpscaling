using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class ArchiveMutationBoundaryMetadataTests : IDisposable
{
    private readonly MetadataHandlingService _metadata;
    private readonly string _tempDir;

    public ArchiveMutationBoundaryMetadataTests()
    {
        _metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        _tempDir = Directory.CreateTempSubdirectory("boundary-metadata-test-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithRealServiceAndMissingArchive_ReturnsFailedWithoutCreatingFile()
    {
        string path = Path.Combine(_tempDir, "Series", "Missing.cbz");

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("missing or unreadable", result.Reason);
        Assert.False(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithUnsupportedPath_ReturnsFailedAndLeavesBytesUnchanged()
    {
        byte[] bytes = "not an archive"u8.ToArray();
        string path = Path.Combine(_tempDir, "Series", "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("not a supported", result.Reason);
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithDirectoryNamedLikeArchive_ReturnsFailed()
    {
        string path = Path.Combine(_tempDir, "Series", "directory.cbz");
        Directory.CreateDirectory(path);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("missing or unreadable", result.Reason);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithBrokenSymlinkArchive_ReturnsFailed()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        string path = Path.Combine(_tempDir, "Series", "broken.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string missingTarget = Path.Combine(_tempDir, "Series", "does-not-exist.cbz");
        try
        {
            File.CreateSymbolicLink(path, missingTarget);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("could not be resolved", result.Reason);
        Assert.Contains("symlink", result.Reason);
        Assert.False(File.Exists(missingTarget));
        Assert.NotNull(new FileInfo(path).LinkTarget);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithCorruptCbz_ReturnsFailedAndLeavesBytesUnchanged()
    {
        byte[] corruptBytes = "not a zip archive"u8.ToArray();
        string path = Path.Combine(_tempDir, "Series", "corrupt.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, corruptBytes, TestContext.Current.CancellationToken);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Equal(
            corruptBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithRealArchive_UpdatesAndVerifiesCorrectedMetadata()
    {
        string path = CreateCbz(
            "Series/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "1")
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);

        ComicInfoReadResult read = await _metadata.ReadComicInfoAsync(path);
        Assert.True(read.HasComicInfo);
        Assert.Equal("New Series", read.Metadata.Series);
        Assert.Equal("Chapter 5", read.Metadata.ChapterTitle);
        Assert.Equal("5", read.Metadata.Number);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithRealTempSiblingArchive_UpdatesTheTempArchive()
    {
        string archivePath = CreateCbz(
            "Series/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        string tempPath = TempSiblingPath.For(archivePath, "merge");
        File.Copy(archivePath, tempPath);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            tempPath,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        ComicInfoReadResult tempRead = await _metadata.ReadComicInfoAsync(tempPath);
        Assert.True(tempRead.HasComicInfo);
        Assert.Equal("New Series", tempRead.Metadata.Series);
        ComicInfoReadResult originalRead = await _metadata.ReadComicInfoAsync(archivePath);
        Assert.Equal("Old Series", originalRead.Metadata.Series);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenWriteIsNoOpAndReadbackStillOld_ReturnsFailed()
    {
        string path = CreateCbz(
            "Series/noop-readback.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        byte[] before = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var noop = new NoOpMetadataService(
            "Old Series",
            "Chapter 5",
            "5",
            NoOpReadbackMode.OldMetadata
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            noop,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("did not match", result.Reason);
        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenWriteIsNoOpAndReadbackReturnsDefault_ReturnsFailed()
    {
        string path = CreateCbz(
            "Series/noop-default-readback.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        byte[] before = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var noop = new NoOpMetadataService(
            "Old Series",
            "Chapter 5",
            "5",
            NoOpReadbackMode.DefaultResult
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            noop,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("could not be confirmed", result.Reason);
        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenWriteIsNoOpAndReadbackThrowsNotSupported_ReturnsFailed()
    {
        string path = CreateCbz(
            "Series/noop-unsupported-readback.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        byte[] before = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        var noop = new NoOpMetadataService(
            "Old Series",
            "Chapter 5",
            "5",
            NoOpReadbackMode.ThrowNotSupported
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            noop,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("could not be confirmed", result.Reason);
        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithStubServiceAndRealArchiveUnsupportedReadback_ReturnsFailed()
    {
        string path = CreateCbz(
            "StubSeries/unsupported-readback.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        var stale = new StatefulMetadataService(
            new Dictionary<string, ExtractedMetadata>
            {
                [path] = new("Old Series", "Chapter 5", "5"),
            },
            throwNotSupportedOnReadback: true
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            stale,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("could not be confirmed", result.Reason);
        Assert.Contains("ReadbackUnsupported", result.Reason);
        Assert.Equal(1, stale.WriteCount);
        Assert.True(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithStubServiceAndRealArchiveDefaultReadback_ReturnsFailed()
    {
        string path = CreateCbz(
            "StubSeries/default-readback.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        var stale = new StatefulMetadataService(
            new Dictionary<string, ExtractedMetadata>
            {
                [path] = new("Old Series", "Chapter 5", "5"),
            },
            defaultComicInfoReadResult: true
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            stale,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("could not be confirmed", result.Reason);
        Assert.Contains("ReadbackUnavailable", result.Reason);
        Assert.Equal(1, stale.WriteCount);
        Assert.True(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithStubServiceAndRealArchiveConfirmedReadback_ReturnsUpdated()
    {
        string path = CreateCbz(
            "StubSeries/confirmed-readback.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        var confirmed = new StatefulMetadataService(
            new Dictionary<string, ExtractedMetadata>
            {
                [path] = new("Old Series", "Chapter 5", "5"),
            }
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            confirmed,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        Assert.Equal(1, confirmed.WriteCount);
        Assert.True(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithCachedUnchangedMetadata_ReturnsAlreadyCorrectWithoutMetadataCallsOrWrites()
    {
        string path = Path.Combine(_tempDir, "CachedSeries", "unchanged.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(
            path,
            "archive-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        var metadata = Substitute.For<IMetadataHandlingService>();

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.AlreadyCorrect, result.Status);
        Assert.True(result.IsSatisfied);
        await metadata.DidNotReceiveWithAnyArgs().GetSeriesAndTitleFromComicInfoAsync(default!);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
        Assert.True(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithSubstituteServiceAndCachedUnchangedMetadataMissingArchive_ReturnsFailedWithoutMetadataCalls()
    {
        // The missing-archive guard must fail closed for every IMetadataHandlingService
        // implementation, not only MetadataHandlingService: a decorator or substitute that
        // simulates a file system may not report success for an archive that does not exist.
        string path = Path.Combine(_tempDir, "DecoratorSeries", "missing-cached.cbz");
        var metadata = Substitute.For<IMetadataHandlingService>();

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("does not exist", result.Reason);
        await metadata.DidNotReceiveWithAnyArgs().GetSeriesAndTitleFromComicInfoAsync(default!);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
        Assert.False(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithSubstituteServiceAndChangedMetadataMissingArchive_ReturnsFailedWithoutWriting()
    {
        string path = Path.Combine(_tempDir, "DecoratorSeries", "missing-changed.cbz");
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(Task.CompletedTask);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("does not exist", result.Reason);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
        Assert.False(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithCachedChangedMetadata_WritesAndVerifiesReadbackWithoutReadingOriginal()
    {
        string path = CreateCbz(
            "CachedSeries/changed.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        var metadata = Substitute.For<IMetadataHandlingService>();
        var corrected = new ExtractedMetadata("New Series", "Chapter 5", "5");
        metadata
            .WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>())
            .Returns(Task.CompletedTask);
        metadata
            .ReadComicInfoAsync(path)
            .Returns(Task.FromResult(new ComicInfoReadResult(true, corrected)));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        await metadata
            .Received(1)
            .WriteComicInfoAsync(
                path,
                Arg.Is<ExtractedMetadata>(m =>
                    m.Series == "New Series" && m.ChapterTitle == "Chapter 5" && m.Number == "5"
                )
            );
        await metadata.Received(1).ReadComicInfoAsync(path);
        await metadata.DidNotReceiveWithAnyArgs().GetSeriesAndTitleFromComicInfoAsync(default!);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithCachedChangedMetadataAndUnreadableArchivePath_FailsProbeWithoutWriting()
    {
        string path = Path.Combine(_tempDir, "CachedSeries", "directory.cbz");
        Directory.CreateDirectory(path);
        var metadata = Substitute.For<IMetadataHandlingService>();

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("missing or unreadable", result.Reason);
        Assert.Contains("directory", result.Reason);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
        await metadata.DidNotReceiveWithAnyArgs().GetSeriesAndTitleFromComicInfoAsync(default!);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithCachedChangedMetadataAndReadbackMismatch_Fails()
    {
        string path = CreateCbz(
            "CachedSeries/readback-mismatch.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>())
            .Returns(Task.CompletedTask);
        metadata
            .ReadComicInfoAsync(path)
            .Returns(
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("Old Series", "Chapter 5", "5")
                    )
                )
            );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("did not match", result.Reason);
        await metadata.Received(1).WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>());
        await metadata.Received(1).ReadComicInfoAsync(path);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithUncachedUnchangedMetadata_ReadsOnceWithoutWritingOrReadingBack()
    {
        string path = Path.Combine(_tempDir, "UncachedSeries", "unchanged.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(
            path,
            "archive-bytes"u8.ToArray(),
            TestContext.Current.CancellationToken
        );
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 5", "5")));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.AlreadyCorrect, result.Status);
        Assert.True(result.IsSatisfied);
        await metadata.Received(1).GetSeriesAndTitleFromComicInfoAsync(path);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithUncachedUnchangedMetadataAndMissingArchive_ReturnsFailedWithoutWritesOrReadback()
    {
        // A decorator or alternate IMetadataHandlingService that reports matching metadata must
        // not be able to skip the fail-closed probe on the uncached unchanged path: a missing
        // archive never reports success.
        string path = Path.Combine(_tempDir, "UncachedDecorator", "missing.cbz");
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 5", "5")));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("missing or unreadable", result.Reason);
        Assert.Contains("does not exist", result.Reason);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
        Assert.False(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithUncachedUnchangedMetadataAndDirectoryPath_ReturnsFailedWithoutWritesOrReadback()
    {
        string path = Path.Combine(_tempDir, "UncachedDecorator", "directory.cbz");
        Directory.CreateDirectory(path);
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 5", "5")));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("missing or unreadable", result.Reason);
        Assert.Contains("directory", result.Reason);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithCachedUnchangedMetadataAndDirectoryPath_ReturnsFailedWithoutMetadataCalls()
    {
        // The unchanged-path probe is unconditional: even a cached payload supplied by an
        // alternate/decorator service may not report success for a directory path.
        string path = Path.Combine(_tempDir, "CachedDecorator", "directory.cbz");
        Directory.CreateDirectory(path);
        var metadata = Substitute.For<IMetadataHandlingService>();

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("missing or unreadable", result.Reason);
        Assert.Contains("directory", result.Reason);
        await metadata.DidNotReceiveWithAnyArgs().GetSeriesAndTitleFromComicInfoAsync(default!);
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
        await metadata.DidNotReceiveWithAnyArgs().ReadComicInfoAsync(default!);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithCachedUnchangedMetadataAndMissingRealArchive_ReturnsFailedWithoutWriting()
    {
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        string path = Path.Combine(_tempDir, "CachedReal", "missing.cbz");

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir],
            existingMetadata: new ExtractedMetadata("Series", "Chapter 5", "5")
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("missing", result.Reason);
        Assert.False(File.Exists(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithHeldBatchAndInvalidNonBlankRoot_RefusesBeforeAnyWrite()
    {
        // An embedded NUL makes the root non-blank but unnormalizable. The old coverage proof
        // resolved required roots through a subset construction that silently skips roots whose
        // normalization fails, so the invalid root produced an empty subset that every batch
        // "covered" and the mutation proceeded; the per-root check must refuse it instead.
        string invalidRoot = _tempDir + Path.DirectorySeparatorChar + "bad" + '\0' + "root";
        string path = CreateCbz(
            "InvalidRootSeries/unchanged.cbz",
            new ExtractedMetadata("Series", "Chapter 5", "5")
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(
            path,
            TestContext.Current.CancellationToken
        );
        var metadata = Substitute.For<IMetadataHandlingService>();

        using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch([_tempDir]);

        // The batch cannot cover a root it cannot resolve: no gate keys derive from it.
        Assert.False(batch.Covers(invalidRoot));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [invalidRoot],
            heldLibraryMutationBatch: batch
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Equal(
            $"the held library mutation batch does not cover library root '{invalidRoot}'",
            result.Reason
        );
        Assert.Equal(
            originalBytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        await metadata
            .DidNotReceiveWithAnyArgs()
            .WriteComicInfoAsync(default(string)!, default(ExtractedMetadata)!);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatch_StagesRewriteOutsideLibraryGateAndPublishesUnderIt()
    {
        // Hook-order proof for the Phase 4a staging flow: the full sibling copy + ZIP update must
        // run under the chapter path gate while the library gate is NOT held, and the publish
        // readback must run under the short library-gate window — with exactly one version bump.
        string path = CreateCbz(
            "StagingOrder/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        var observer = new GateObservingMetadataService(_metadata, _tempDir, path);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            observer,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.Equal(1, observer.StageCalls);
        Assert.False(
            observer.LibraryGateHeldDuringStage,
            "the staged copy/ZIP update must not hold the library mutation gate"
        );
        Assert.True(
            observer.ChapterGateHeldDuringStage,
            "staging must run under the target's chapter write gate"
        );
        Assert.True(
            observer.LibraryGateHeldDuringReadback,
            "the published target's readback must run under the library gate"
        );
        Assert.Equal(0, observer.InlineWrites);
        // Exactly one publication for the one committed metadata rewrite: not merely "some"
        // advance, which a double publish or an unrelated stray bump would also satisfy.
        Assert.Equal(versionBefore + 1, MutationGateTestSupport.Version([_tempDir]));
        ComicInfoReadResult read = await _metadata.ReadComicInfoAsync(path);
        Assert.True(read.HasComicInfo);
        Assert.Equal("New Series", read.Metadata.Series);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatch_TargetChangedBetweenStagingAndPublish_FailsClosedWithoutClobber()
    {
        // A concurrent rewrite of the target between staging and publish must be detected under
        // the final gates: the stale staged copy may not clobber it, nothing is marked, and the
        // staged temp is reclaimed.
        string path = CreateCbz(
            "StaleTarget/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        var service = new TargetChangingStagingService(_metadata, path);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            service,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains(
            "changed between staging and publishing",
            result.Reason,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "external-writer",
            await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_tempDir]));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatch_CancelledDuringStaging_LeavesTargetAndVersionUnchanged()
    {
        // Cancellation landing right after staging must leave the target bytes and mtime
        // untouched, publish no version, and leak no staged temp.
        string path = CreateCbz(
            "CancelStaging/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        byte[] before = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        DateTime lastWriteBefore = File.GetLastWriteTimeUtc(path);
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        using CancellationTokenSource cancellation = new();
        var service = new CancelDuringStagingService(_metadata, cancellation);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                service,
                NullLogger.Instance,
                path,
                "New Series",
                cancellation.Token,
                protectedOriginals: CreateVersionedIndex(),
                libraryRoots: [_tempDir]
            )
        );

        Assert.Equal(
            before,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Equal(lastWriteBefore, File.GetLastWriteTimeUtc(path));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_tempDir]));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatchAndFreshLoader_PublicationBetweenStagingAndPublish_ReloadsUnderGateAndFailsClosed()
    {
        // Phase C reload proof: a committed publication landing between staging and publish
        // advances the library version, so the under-gate revalidation must see the stale
        // baseline, reload it through the fresh loader under the held gate, and still fail
        // closed on the target that changed underneath — without clobbering it, marking or
        // publishing a second version.
        string path = CreateCbz(
            "StaleReload/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        byte[] before = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        int loaderCalls = 0;
        FreshOriginalArchiveIndexLoader loader = _ =>
        {
            // A fresh snapshot per call: an invalidated instance is never reused across phases.
            loaderCalls++;
            return Task.FromResult(
                OriginalArchiveIndex.FromEntries([], isComplete: true, libraryRoots: [_tempDir])
            );
        };
        var service = new PublishingBetweenStagingService(_metadata, path, _tempDir);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            service,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            freshOriginalsLoader: loader,
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains(
            "changed between staging and publishing",
            result.Reason,
            StringComparison.Ordinal
        );
        // Phase A load + the under-gate reload the version change triggered: a boundary that
        // revalidated the stale baseline instead of reloading would call the loader once.
        Assert.Equal(2, loaderCalls);
        // Only the hooked publication advanced the version: the refused operation marked
        // nothing, so it published nothing on top of it.
        Assert.Equal(versionBefore + 1, MutationGateTestSupport.Version([_tempDir]));
        // The staged "New Series" rewrite never reached the target: the external append
        // survived byte for byte beneath it, so the stale staged copy did not clobber the
        // changed target.
        byte[] after = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(before.Length + "external-writer"u8.Length, after.Length);
        Assert.Equal(before, after[..before.Length]);
        Assert.Contains(
            "external-writer",
            await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithLooseComicInfoXmlPath_UpdatesInPlaceAndPublishesExactlyOneVersion()
    {
        // A loose ComicInfo.xml is a supported metadata path but never stages (the real service
        // returns null for it): the boundary must write it inline under the library gate,
        // confirm it by readback and publish exactly one version for the rewrite.
        string loosePath = Path.Combine(_tempDir, "LooseSeries", "ComicInfo.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(loosePath)!);
        await File.WriteAllTextAsync(
            loosePath,
            """
            <?xml version="1.0" encoding="utf-8"?>
            <ComicInfo>
                <Series>Old Series</Series>
                <Title>Chapter 5</Title>
                <Number>5</Number>
            </ComicInfo>
            """,
            TestContext.Current.CancellationToken
        );
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            loosePath,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        string text = await File.ReadAllTextAsync(loosePath, TestContext.Current.CancellationToken);
        Assert.Contains("New Series", text);
        Assert.Contains("Chapter 5", text);
        Assert.Equal(versionBefore + 1, MutationGateTestSupport.Version([_tempDir]));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(loosePath)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithNestedComicInfoEntry_WritesRootEntryAndLeavesNestedUntouched()
    {
        // ComicInfo.xml nested under a folder is invisible to the root-only entry lookup: the
        // boundary reads empty metadata, overrides the series and stages a root entry, leaving
        // the nested file exactly as it was.
        string path = CreateCbzWithEntries(
            "NestedSeries/Chapter 5.cbz",
            ("001.jpg", [0xFF, 0xD8, 0xFF, 0xE0]),
            (
                "Meta/ComicInfo.xml",
                Encoding.UTF8.GetBytes(
                    "<ComicInfo><Series>Old Series</Series><Title>Chapter 5</Title><Number>5</Number></ComicInfo>"
                )
            )
        );
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        ComicInfoReadResult read = await _metadata.ReadComicInfoAsync(path);
        Assert.True(read.HasComicInfo);
        Assert.Equal("New Series", read.Metadata.Series);
        using (ZipArchive archive = ZipFile.OpenRead(path))
        {
            Assert.NotNull(archive.GetEntry("ComicInfo.xml"));
            ZipArchiveEntry? nestedEntry = archive.GetEntry("Meta/ComicInfo.xml");
            Assert.NotNull(nestedEntry);
            using Stream nestedStream = nestedEntry.Open();
            Assert.Contains(
                "Old Series",
                new StreamReader(nestedStream).ReadToEnd(),
                StringComparison.Ordinal
            );
        }

        Assert.Equal(versionBefore + 1, MutationGateTestSupport.Version([_tempDir]));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    private OriginalArchiveIndex CreateVersionedIndex() =>
        OriginalArchiveIndex.FromEntries([], libraryRoots: [_tempDir]);

    private string CreateCbzWithEntries(
        string relativePath,
        params (string Name, byte[] Content)[] entries
    )
    {
        string path = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            using Stream entryStream = archive.CreateEntry(name).Open();
            entryStream.Write(content);
        }

        return path;
    }

    private string CreateCbz(string relativePath, ExtractedMetadata metadata)
    {
        string path = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        using (Stream page = archive.CreateEntry("001.jpg").Open())
        {
            page.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46]);
        }

        using (Stream comicInfo = archive.CreateEntry("ComicInfo.xml").Open())
        {
            byte[] xml = Encoding.UTF8.GetBytes(
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <ComicInfo>
                    <Series>{metadata.Series}</Series>
                    <Title>{metadata.ChapterTitle}</Title>
                    <Number>{metadata.Number}</Number>
                </ComicInfo>
                """
            );
            comicInfo.Write(xml);
        }

        return path;
    }

    private enum NoOpReadbackMode
    {
        OldMetadata,
        DefaultResult,
        ThrowNotSupported,
    }

    private sealed class NoOpMetadataService(
        string series,
        string title,
        string number,
        NoOpReadbackMode readbackMode
    ) : IMetadataHandlingService
    {
        private ExtractedMetadata Metadata => new(series, title, number);

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            Task.FromResult(Metadata);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            readbackMode switch
            {
                NoOpReadbackMode.ThrowNotSupported => throw new NotSupportedException(
                    "readback not supported"
                ),
                NoOpReadbackMode.DefaultResult => Task.FromResult(default(ComicInfoReadResult)),
                _ => Task.FromResult(new ComicInfoReadResult(true, Metadata)),
            };

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
    }

    private sealed class StatefulMetadataService(
        Dictionary<string, ExtractedMetadata> store,
        bool throwNotSupportedOnReadback = false,
        bool defaultComicInfoReadResult = false
    ) : IMetadataHandlingService
    {
        public int WriteCount { get; private set; }

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            Task.FromResult(store[file]);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file)
        {
            if (throwNotSupportedOnReadback)
            {
                throw new NotSupportedException("readback not supported");
            }

            if (defaultComicInfoReadResult)
            {
                return Task.FromResult(default(ComicInfoReadResult));
            }

            return Task.FromResult(
                store.TryGetValue(file, out ExtractedMetadata? metadata)
                    ? new ComicInfoReadResult(true, metadata)
                    : default
            );
        }

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            WriteCount++;
            store[file] = metadata;
            return Task.CompletedTask;
        }

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
    }

    /// <summary>
    ///     Staging-capable observer: records whether the library/chapter gates are held at staging
    ///     and readback time while delegating the real work to <see cref="MetadataHandlingService" />.
    /// </summary>
    private sealed class GateObservingMetadataService(
        MetadataHandlingService inner,
        string libraryRoot,
        string targetPath
    ) : IMetadataHandlingService
    {
        public int StageCalls { get; private set; }

        public int InlineWrites { get; private set; }

        public bool LibraryGateHeldDuringStage { get; private set; }

        public bool ChapterGateHeldDuringStage { get; private set; }

        public bool LibraryGateHeldDuringReadback { get; private set; }

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file)
        {
            if (IsTarget(file))
            {
                LibraryGateHeldDuringReadback |=
                    LibraryArchiveMutationGate.ReferencesFor(libraryRoot) >= 1;
            }

            return inner.ReadComicInfoAsync(file);
        }

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            if (IsTarget(file))
            {
                InlineWrites++;
            }

            return inner.WriteComicInfoAsync(file, metadata);
        }

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
            string file,
            ExtractedMetadata metadata,
            CancellationToken cancellationToken = default
        )
        {
            if (IsTarget(file))
            {
                StageCalls++;
                LibraryGateHeldDuringStage |=
                    LibraryArchiveMutationGate.ReferencesFor(libraryRoot) >= 1;
                ChapterGateHeldDuringStage = ChapterArchiveWriteGate.ReferencesFor(targetPath) >= 1;
            }

            return inner.TryStageComicInfoWriteAsync(file, metadata, cancellationToken);
        }

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);

        private bool IsTarget(string file) =>
            string.Equals(
                Path.GetFullPath(file),
                Path.GetFullPath(targetPath),
                StringComparison.Ordinal
            );
    }

    /// <summary>
    ///     Stages through the real service and then simulates an external rewrite of the target,
    ///     so the boundary's staging-vs-publish staleness check must fail closed.
    /// </summary>
    private sealed class TargetChangingStagingService(
        MetadataHandlingService inner,
        string targetPath
    ) : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(file, metadata);

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public async Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
            string file,
            ExtractedMetadata metadata,
            CancellationToken cancellationToken = default
        )
        {
            StagedComicInfoWrite? staged = await inner.TryStageComicInfoWriteAsync(
                file,
                metadata,
                cancellationToken
            );
            await File.AppendAllTextAsync(
                targetPath,
                "external-writer",
                TestContext.Current.CancellationToken
            );
            return staged;
        }

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }

    /// <summary>
    ///     Stages through the real service and then commits a publication-like library mutation
    ///     against the same root (holding its batch only for the call), simulating another writer's
    ///     epoch landing between staging and publish. That advances the published version, so the
    ///     boundary's under-gate revalidation must detect the stale baseline and reload it.
    /// </summary>
    private sealed class PublishingBetweenStagingService(
        MetadataHandlingService inner,
        string targetPath,
        string libraryRoot
    ) : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(file, metadata);

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public async Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
            string file,
            ExtractedMetadata metadata,
            CancellationToken cancellationToken = default
        )
        {
            StagedComicInfoWrite? staged = await inner.TryStageComicInfoWriteAsync(
                file,
                metadata,
                cancellationToken
            );
            // The publish half targets the read after staging: stage a file, advance the root's
            // published version through a real batch, and let the boundary's next step observe it.
            using (
                LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                    [libraryRoot],
                    cancellationToken
                )
            )
            {
                batch.MarkMutationStarting();
                batch.PublishMutationVersion();
            }

            // And the target itself changed underneath: the boundary must fail closed.
            await File.AppendAllTextAsync(
                targetPath,
                "external-writer",
                TestContext.Current.CancellationToken
            );
            return staged;
        }

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }

    /// <summary>
    ///     Stages through the real service and then cancels, so the boundary must abandon the
    ///     staged rewrite without touching the target, publishing a version or leaking the temp.
    /// </summary>
    private sealed class CancelDuringStagingService(
        MetadataHandlingService inner,
        CancellationTokenSource cancellation
    ) : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(file, metadata);

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public async Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
            string file,
            ExtractedMetadata metadata,
            CancellationToken cancellationToken = default
        )
        {
            StagedComicInfoWrite? staged = await inner.TryStageComicInfoWriteAsync(
                file,
                metadata,
                cancellationToken
            );
            await cancellation.CancelAsync();
            return staged;
        }

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }
}
