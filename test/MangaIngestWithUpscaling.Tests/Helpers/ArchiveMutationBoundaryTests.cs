using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class ArchiveMutationBoundaryTests : IDisposable
{
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly IMetadataHandlingService _metadata =
        Substitute.For<IMetadataHandlingService>();
    private readonly string _tempDir;

    public ArchiveMutationBoundaryTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("mutation-boundary-test-").FullName;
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
    public async Task EnsureSeriesMetadataAsync_WhenAlreadyCorrect_ReturnsAlreadyCorrectWithoutWriting()
    {
        string path = CreateFile("lib/metadata/chapter.cbz", "archive"u8.ToArray());
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Series", "Chapter 5", "5")));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.AlreadyCorrect, result.Status);
        Assert.True(result.IsSatisfied);
        Assert.True(result.Succeeded);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenSeriesDiffers_ReturnsUpdatedAndWritesCorrectedMetadata()
    {
        string path = CreateFile("lib/metadata-update/chapter.cbz", "archive"u8.ToArray());
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 5", "5")));
        ConfigureWriteWithConfirmedReadback(path);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                path,
                Arg.Is<ExtractedMetadata>(m =>
                    m.Series == "New Series" && m.ChapterTitle == "Chapter 5" && m.Number == "5"
                )
            );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenReadReturnsNullTask_ReturnsFailed()
    {
        string path = CreateFile("lib/meta-null-task/chapter.cbz", "archive"u8.ToArray());
        _metadata.GetSeriesAndTitleFromComicInfoAsync(path).Returns((Task<ExtractedMetadata>)null!);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenReadReturnsNullResult_ReturnsFailed()
    {
        string path = CreateFile("lib/meta-null-result/chapter.cbz", "archive"u8.ToArray());
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult<ExtractedMetadata>(null!));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenReadThrows_ReturnsFailedAndLeavesBytesUnchanged()
    {
        byte[] bytes = "original-archive-bytes"u8.ToArray();
        string path = CreateFile("lib/meta-read-throw/chapter.cbz", bytes);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns<Task<ExtractedMetadata>>(_ => throw new IOException("read failed"));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenWriteThrows_ReturnsFailedAndPreservesArchiveBytes()
    {
        byte[] bytes = "original-archive-bytes"u8.ToArray();
        string path = CreateFile("lib/meta-write-throw/chapter.cbz", bytes);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 5", "5")));
        _metadata
            .When(m => m.WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>()))
            .Do(_ => throw new IOException("write failed"));

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("write failed", result.Reason);
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenWriteReturnsNullTask_ReturnsFailedNotUpdated()
    {
        string path = CreateFile("lib/meta-write-null/chapter.cbz", "archive"u8.ToArray());
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 5", "5")));
        _metadata.WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>()).Returns((Task)null!);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("no task", result.Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithoutLibraryRootOrHeldBatch_RefusesAndPreservesArchive()
    {
        byte[] bytes = "rootless-archive-bytes"u8.ToArray();
        string path = CreateFile("lib/metadata-rootless/chapter.cbz", bytes);
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("library root", result.Reason, StringComparison.Ordinal);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_tempDir]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_SnapshotMissingRequiredRootCoverage_RefusesBeforeWrite()
    {
        string root = CreateLibraryRoot("meta-coverage-root");
        string otherRoot = CreateLibraryRoot("meta-coverage-other");
        string path = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "archive"u8.ToArray()
        );
        byte[] bytes = "archive"u8.ToArray();
        OriginalArchiveIndex partialCoverage = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [root]
        );
        long versionBefore = MutationGateTestSupport.Version([root]);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: partialCoverage,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            libraryRoots: [root, otherRoot]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains(
            "does not carry mutation versions",
            result.Reason,
            StringComparison.Ordinal
        );
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)
        );
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(otherRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenProtectedIndexRefuses_PreservesArchiveAndDoesNotWrite()
    {
        byte[] bytes = "original-archive-bytes"u8.ToArray();
        string originalPath = CreateFile("protected/orig/Series/chapter.cbz", bytes);
        OriginalArchiveIndex index = CreateIndex(_tempDir, (1, originalPath));
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(originalPath)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 5", "5")));
        ConfigureWriteWithConfirmedReadback(originalPath);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            originalPath,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: index,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            libraryRoots: [_tempDir]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("original archive", result.Reason);
        await _metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );

        MetadataEnsureResult ownAllowed = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            originalPath,
            "Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir, (1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: true,
            libraryRoots: [_tempDir]
        );
        Assert.Equal(MetadataEnsureStatus.Updated, ownAllowed.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_HoldingLeasePermit_AllowsNestedGateAcquisitionWithoutDeadlock()
    {
        string path = CreateFile("lib/meta-permit/chapter.cbz", "archive"u8.ToArray());
        var metadata = new GateAcquiringMetadataService();

        Task<MetadataEnsureResult> task = ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );

        MetadataEnsureResult result = await task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(metadata.WriteCalled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_SerializesConcurrentWritersThroughTheGate()
    {
        string path = CreateFile("lib/meta-serialization/chapter.cbz", "archive"u8.ToArray());
        var blocking = new BlockingMetadataService();
        Task<MetadataEnsureResult> firstTask = ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            blocking,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateIndex(_tempDir),
            libraryRoots: [_tempDir]
        );
        await blocking.WriteEntered.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 5", "5")));
        ConfigureWriteWithConfirmedReadback(path);

        try
        {
            Task<MetadataEnsureResult> secondTask =
                ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                    _metadata,
                    _logger,
                    path,
                    "New Series",
                    TestContext.Current.CancellationToken,
                    protectedOriginals: CreateIndex(_tempDir),
                    freshOriginalsLoader: _ =>
                        Task.FromResult(
                            OriginalArchiveIndex.FromEntries([], libraryRoots: [_tempDir])
                        ),
                    libraryRoots: [_tempDir]
                );

            await Task.Delay(200, TestContext.Current.CancellationToken);
            await _metadata.DidNotReceive().GetSeriesAndTitleFromComicInfoAsync(path);

            blocking.Release();
            MetadataEnsureResult first = await firstTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );
            MetadataEnsureResult second = await secondTask.WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );

            Assert.Equal(MetadataEnsureStatus.Updated, first.Status);
            Assert.Equal(MetadataEnsureStatus.Updated, second.Status);
            Assert.Equal(1, blocking.MaxActiveWrites);
            await _metadata.Received(1).GetSeriesAndTitleFromComicInfoAsync(path);
        }
        finally
        {
            blocking.Release();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileAsync_MovesDistinctArchiveInsideRootAndInvalidatesIndex()
    {
        string root = CreateLibraryRoot("move-ok");
        string originalPath = CreateFile("move-ok/orig/Series/Ch1.cbz", "original"u8.ToArray());
        string sourcePath = CreateFile("move-ok/up/Series/Old.cbz", "upscaled"u8.ToArray());
        string targetPath = Path.Combine(root, "up", "Series", "New.cbz");
        OriginalArchiveIndex index = CreateIndex(root, (1, originalPath));

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            sourcePath,
            targetPath,
            root,
            _logger,
            index,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "upscaled"u8.ToArray(),
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        Assert.True(index.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileAsync_GuardsTargetExistsOutsideRootAndStaleIndexWithoutMutation()
    {
        string root = CreateLibraryRoot("move-guards");
        string originalPath = CreateFile("move-guards/orig/Series/Ch1.cbz", "original"u8.ToArray());
        string sourcePath = CreateFile("move-guards/up/Series/Old.cbz", "source"u8.ToArray());
        string existingTarget = CreateFile(
            "move-guards/up/Series/Existing.cbz",
            "existing"u8.ToArray()
        );
        string outsideTarget = Path.Combine(_tempDir, "outside-target.cbz");
        var fs = new GenericFileSystem();

        ArchiveDecision existsDecision = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            sourcePath,
            existingTarget,
            root,
            _logger,
            CreateIndex(root, (1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, existsDecision.Action);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal(
            "existing"u8.ToArray(),
            await File.ReadAllBytesAsync(existingTarget, TestContext.Current.CancellationToken)
        );

        ArchiveDecision outsideDecision = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            sourcePath,
            outsideTarget,
            root,
            _logger,
            CreateIndex(root, (1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, outsideDecision.Action);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(outsideTarget));

        OriginalArchiveIndex staleIndex = CreateIndex(root, (1, originalPath));
        staleIndex.Invalidate();
        string staleTarget = Path.Combine(root, "up", "Series", "Stale.cbz");
        ArchiveDecision staleDecision = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            sourcePath,
            staleTarget,
            root,
            _logger,
            staleIndex,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
        Assert.Contains("stale", staleDecision.Reason);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(staleTarget));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileAsync_WhenSourceIsSymlinkAliasOfProtectedOriginal_RefusesWithoutMutation()
    {
        string root = CreateLibraryRoot("move-alias");
        string originalPath = CreateFile("move-alias/orig/Series/Ch1.cbz", "original"u8.ToArray());
        string sourcePath = Path.Combine(root, "up", "Series", "alias.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        try
        {
            File.CreateSymbolicLink(sourcePath, originalPath);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string targetPath = Path.Combine(root, "up", "Series", "target.cbz");
        OriginalArchiveIndex index = CreateIndex(root, (1, originalPath));

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            sourcePath,
            targetPath,
            root,
            _logger,
            index,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.True(File.Exists(originalPath));
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            "original"u8.ToArray(),
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteFile_DeletesNonOriginalAndRefusesAliasOutsideRootAndStaleIndex()
    {
        string root = CreateLibraryRoot("delete-guards");
        string originalPath = CreateFile(
            "delete-guards/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string upscaledPath = CreateFile("delete-guards/up/Series/Ch1.cbz", "upscaled"u8.ToArray());
        string aliasPath = Path.Combine(root, "up", "Series", "alias.cbz");
        try
        {
            File.CreateSymbolicLink(aliasPath, originalPath);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string outsidePath = Path.Combine(_tempDir, "outside-delete.cbz");
        File.WriteAllBytes(outsidePath, "outside"u8.ToArray());

        ArchiveDecision deleted = await ArchiveMutationBoundary.DeleteFileAsync(
            upscaledPath,
            root,
            _logger,
            CreateIndex(root, (1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, deleted.Action);
        Assert.False(File.Exists(upscaledPath));
        Assert.True(File.Exists(originalPath));

        ArchiveDecision aliasDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            aliasPath,
            root,
            _logger,
            CreateIndex(root, (1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, aliasDecision.Action);
        Assert.True(File.Exists(aliasPath));
        Assert.True(File.Exists(originalPath));

        ArchiveDecision outsideDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            outsidePath,
            root,
            _logger,
            CreateIndex(root, (1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, outsideDecision.Action);
        Assert.True(File.Exists(outsidePath));

        OriginalArchiveIndex stale = CreateIndex(root, (1, originalPath));
        stale.Invalidate();
        string stalePath = CreateFile("delete-guards/up/Series/Stale.cbz", "stale"u8.ToArray());
        ArchiveDecision staleDecision = ArchiveMutationBoundary.DeleteFile(
            stalePath,
            root,
            _logger,
            stale,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
        Assert.Contains("stale", staleDecision.Reason);
        Assert.True(File.Exists(stalePath));

        ArchiveDecision absent = await ArchiveMutationBoundary.DeleteFileAsync(
            Path.Combine(root, "up", "Series", "missing.cbz"),
            root,
            _logger,
            CreateIndex(root, (1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, absent.Action);
        Assert.Contains("already absent", absent.Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_WhenDestinationMissing_PublishesStagedAndVerifies()
    {
        string root = CreateLibraryRoot("publish-missing");
        string originalPath = CreateFile(
            "publish-missing/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string stagedPath = CreateFile(
            "publish-missing/up/Series/staging-new.cbz",
            "new"u8.ToArray()
        );
        string destinationPath = Path.Combine(root, "up", "Series", "Ch1.cbz");
        bool classifierCalled = false;

        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            CreateIndex(root, (1, originalPath)),
            OwnerChapterId: 1,
            (_, _) =>
            {
                classifierCalled = true;
                return Task.FromResult(ArchivePublishTargetDecision.PreserveAndStage());
            }
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.True(result.IsSatisfied);
        Assert.False(result.RecoveryNeeded);
        Assert.Equal(destinationPath, result.FinalPath);
        Assert.Null(result.RecoveryPath);
        Assert.False(classifierCalled);
        Assert.False(File.Exists(stagedPath));
        Assert.Equal(
            "new"u8.ToArray(),
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_AdoptExisting_KeepsOldDestinationAndRemovesStaged()
    {
        string root = CreateLibraryRoot("publish-adopt");
        string originalPath = CreateFile(
            "publish-adopt/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string stagedPath = CreateFile("publish-adopt/up/Series/staging.cbz", "new"u8.ToArray());
        string destinationPath = CreateFile("publish-adopt/up/Series/Ch1.cbz", "old"u8.ToArray());
        int classifies = 0;
        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            CreateIndex(root, (1, originalPath)),
            OwnerChapterId: 1,
            (path, _) =>
            {
                classifies++;
                Assert.Equal(destinationPath, path);
                return Task.FromResult(
                    ArchivePublishTargetDecision.AdoptExisting("verified existing")
                );
            }
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.AlreadySatisfied, result.Status);
        Assert.True(result.IsSatisfied);
        Assert.Equal(destinationPath, result.FinalPath);
        Assert.Equal(1, classifies);
        Assert.False(File.Exists(stagedPath));
        Assert.Equal(
            "old"u8.ToArray(),
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_PreserveAndStage_KeepsDestinationAndStagesNewDurably()
    {
        string root = CreateLibraryRoot("publish-preserve");
        string originalPath = CreateFile(
            "publish-preserve/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string stagedPath = CreateFile("publish-preserve/up/Series/staging.cbz", "new"u8.ToArray());
        string destinationPath = CreateFile(
            "publish-preserve/up/Series/Ch1.cbz",
            "old"u8.ToArray()
        );
        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            CreateIndex(root, (1, originalPath)),
            OwnerChapterId: 1,
            (_, _) =>
                Task.FromResult(
                    ArchivePublishTargetDecision.PreserveAndStage("destination conflicts")
                )
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.True(result.RecoveryNeeded);
        Assert.False(result.IsSatisfied);
        Assert.Null(result.FinalPath);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.NotNull(result.RecoveryPath);
        Assert.True(File.Exists(result.RecoveryPath));
        Assert.StartsWith(
            TempSiblingPath.StagedSafetyPrefix,
            Path.GetFileName(result.RecoveryPath)
        );
        Assert.Equal(
            Path.GetDirectoryName(destinationPath),
            Path.GetDirectoryName(result.RecoveryPath)
        );
        Assert.False(File.Exists(stagedPath));
        Assert.Equal(
            "old"u8.ToArray(),
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "new"u8.ToArray(),
            await File.ReadAllBytesAsync(result.RecoveryPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_ReplaceVerifiedPrevious_BacksUpOldAndPublishesNew()
    {
        string root = CreateLibraryRoot("publish-replace");
        string originalPath = CreateFile(
            "publish-replace/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string stagedPath = CreateFile("publish-replace/up/Series/staging.cbz", "new"u8.ToArray());
        string destinationPath = CreateFile("publish-replace/up/Series/Ch1.cbz", "old"u8.ToArray());
        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            CreateIndex(root, (1, originalPath)),
            OwnerChapterId: 1,
            (_, _) =>
                Task.FromResult(
                    ArchivePublishTargetDecision.ReplaceVerifiedPrevious("verified previous")
                )
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.True(result.IsSatisfied);
        Assert.Equal(destinationPath, result.FinalPath);
        Assert.NotNull(result.RecoveryPath);
        Assert.True(File.Exists(result.RecoveryPath));
        Assert.StartsWith(
            TempSiblingPath.BackupSafetyPrefix,
            Path.GetFileName(result.RecoveryPath)
        );
        Assert.Equal(
            Path.GetDirectoryName(destinationPath),
            Path.GetDirectoryName(result.RecoveryPath)
        );
        Assert.False(File.Exists(stagedPath));
        Assert.Equal(
            "new"u8.ToArray(),
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "old"u8.ToArray(),
            await File.ReadAllBytesAsync(result.RecoveryPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_ReplaceVerifiedPreviousWhenPublishFails_RestoresBackupAndKeepsStaged()
    {
        string root = CreateLibraryRoot("publish-replace-fail");
        string originalPath = CreateFile(
            "publish-replace-fail/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string stagedPath = CreateFile(
            "publish-replace-fail/up/Series/staging.cbz",
            "new"u8.ToArray()
        );
        string destinationPath = CreateFile(
            "publish-replace-fail/up/Series/Ch1.cbz",
            "old"u8.ToArray()
        );
        var failingFs = new SelectiveFailingFileSystem(new GenericFileSystem(), (source, _) =>
            string.Equals(source, stagedPath, StringComparison.Ordinal)
        );
        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            CreateIndex(root, (1, originalPath)),
            OwnerChapterId: 1,
            (_, _) =>
                Task.FromResult(
                    ArchivePublishTargetDecision.ReplaceVerifiedPrevious("verified previous")
                )
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                failingFs,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Null(result.FinalPath);
        Assert.Equal(stagedPath, result.RecoveryPath);
        Assert.Equal(
            "old"u8.ToArray(),
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "new"u8.ToArray(),
            await File.ReadAllBytesAsync(stagedPath, TestContext.Current.CancellationToken)
        );
        Assert.Empty(
            Directory.GetFiles(
                Path.GetDirectoryName(destinationPath)!,
                ".miwu-backup-*",
                SearchOption.TopDirectoryOnly
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_ReplaceVerifiedPreviousWhenRestoreFails_ReturnsNeedsRecoveryWithBackup()
    {
        string root = CreateLibraryRoot("publish-replace-restore-fail");
        string originalPath = CreateFile(
            "publish-replace-restore-fail/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string stagedPath = CreateFile(
            "publish-replace-restore-fail/up/Series/staging.cbz",
            "new"u8.ToArray()
        );
        string destinationPath = CreateFile(
            "publish-replace-restore-fail/up/Series/Ch1.cbz",
            "old"u8.ToArray()
        );
        var failingFs = new SelectiveFailingFileSystem(new GenericFileSystem(), (source, dest) =>
            string.Equals(source, stagedPath, StringComparison.Ordinal)
            || (
                source.Contains(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
                && string.Equals(dest, destinationPath, StringComparison.Ordinal)
            )
        );
        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            CreateIndex(root, (1, originalPath)),
            OwnerChapterId: 1,
            (_, _) =>
                Task.FromResult(
                    ArchivePublishTargetDecision.ReplaceVerifiedPrevious("verified previous")
                )
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                failingFs,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.NeedsRecovery, result.Status);
        Assert.True(result.RecoveryNeeded);
        Assert.Null(result.FinalPath);
        Assert.NotNull(result.RecoveryPath);
        Assert.StartsWith(
            TempSiblingPath.BackupSafetyPrefix,
            Path.GetFileName(result.RecoveryPath)
        );
        Assert.True(File.Exists(result.RecoveryPath));
        Assert.Equal(
            "old"u8.ToArray(),
            await File.ReadAllBytesAsync(result.RecoveryPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(stagedPath));
        Assert.False(File.Exists(destinationPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_WhenDestinationAliasesProtectedOriginal_RefusesWithoutMutation()
    {
        string root = CreateLibraryRoot("publish-protected");
        string originalPath = CreateFile(
            "publish-protected/orig/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string stagedPath = CreateFile(
            "publish-protected/up/Series/staging.cbz",
            "new"u8.ToArray()
        );
        bool classifierCalled = false;
        var request = new ArchivePublishRequest(
            stagedPath,
            originalPath,
            root,
            CreateIndex(root, (1, originalPath)),
            OwnerChapterId: 1,
            (_, _) =>
            {
                classifierCalled = true;
                return Task.FromResult(ArchivePublishTargetDecision.AdoptExisting());
            }
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("original archive", result.Reason);
        Assert.False(classifierCalled);
        Assert.True(File.Exists(stagedPath));
        Assert.Equal(
            "original"u8.ToArray(),
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UpscaledFileReconciliationResult_FactoriesEnforceInvariants()
    {
        UpscaledFileReconciliationResult success = UpscaledFileReconciliationResult.Success(
            "/lib/dest.cbz",
            "ok",
            "/lib/backup.cbz"
        );
        Assert.True(success.IsSatisfied);
        Assert.False(success.RecoveryNeeded);
        Assert.Equal("/lib/dest.cbz", success.FinalPath);
        Assert.Equal("/lib/backup.cbz", success.RecoveryPath);

        UpscaledFileReconciliationResult refused = UpscaledFileReconciliationResult.Refused("no");
        Assert.False(refused.IsSatisfied);
        Assert.False(refused.RecoveryNeeded);
        Assert.Null(refused.FinalPath);
        Assert.Equal("no", refused.Reason);

        UpscaledFileReconciliationResult recovery = UpscaledFileReconciliationResult.NeedsRecovery(
            "staged",
            "/lib/.miwu-staged-x.cbz"
        );
        Assert.True(recovery.RecoveryNeeded);
        Assert.Null(recovery.FinalPath);
        Assert.Equal("/lib/.miwu-staged-x.cbz", recovery.RecoveryPath);

        Assert.Throws<ArgumentException>(() => UpscaledFileReconciliationResult.Success(" "));
        Assert.Throws<ArgumentException>(() => UpscaledFileReconciliationResult.Refused(" "));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveOwnedOriginalFileAsync_MovesOwnOriginalAcrossRootsAndInvalidatesBothIndexes()
    {
        string sourceRoot = CreateLibraryRoot("owned-move-source");
        string targetRoot = CreateLibraryRoot("owned-move-target");
        string sourcePath = CreateFile("owned-move-source/Series/Ch1.cbz", "original"u8.ToArray());
        string otherSourcePath = CreateFile(
            "owned-move-source/Other/Ch2.cbz",
            "other-original"u8.ToArray()
        );
        string targetPath = Path.Combine(targetRoot, "New Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        OriginalArchiveIndex sourceIndex = CreateIndex(
            sourceRoot,
            (1, sourcePath),
            (2, otherSourcePath)
        );
        OriginalArchiveIndex targetIndex = CreateIndex(
            targetRoot,
            (3, Path.Combine(targetRoot, "Existing", "Ch3.cbz"))
        );

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            new GenericFileSystem(),
            sourcePath,
            targetPath,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex,
            targetIndex,
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "original"u8.ToArray(),
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(otherSourcePath));
        Assert.True(sourceIndex.IsStale);
        Assert.True(targetIndex.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveOwnedOriginalFileAsync_AllowsTargetMatchingOwnIndexedCanonicalEntry()
    {
        string sourceRoot = CreateLibraryRoot("owned-own-target-source");
        string targetRoot = CreateLibraryRoot("owned-own-target-target");
        string sourcePath = CreateFile(
            "owned-own-target-source/Old Title/Ch1.cbz",
            "original"u8.ToArray()
        );
        string ownCanonical = Path.Combine(targetRoot, "Alt Title", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(ownCanonical)!);
        string otherOriginal = CreateFile(
            "owned-own-target-source/Other/Ch2.cbz",
            "other-original"u8.ToArray()
        );
        OriginalArchiveIndex sourceIndex = CreateIndex(
            sourceRoot,
            (1, sourcePath),
            (1, ownCanonical),
            (2, otherOriginal)
        );
        OriginalArchiveIndex targetIndex = CreateIndex(
            targetRoot,
            (1, ownCanonical),
            (2, Path.Combine(targetRoot, "Other", "Ch2.cbz"))
        );

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            new GenericFileSystem(),
            sourcePath,
            ownCanonical,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex,
            targetIndex,
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(ownCanonical));
        Assert.Equal(
            "original"u8.ToArray(),
            await File.ReadAllBytesAsync(ownCanonical, TestContext.Current.CancellationToken)
        );
        Assert.True(sourceIndex.IsStale);
        Assert.True(targetIndex.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveOwnedOriginalFileAsync_RefusesTargetMatchingAnotherChaptersIndexedEntry()
    {
        string sourceRoot = CreateLibraryRoot("owned-other-target-source");
        string targetRoot = CreateLibraryRoot("owned-other-target-target");
        string sourcePath = CreateFile(
            "owned-other-target-source/Old Title/Ch1.cbz",
            "original"u8.ToArray()
        );
        string otherTarget = Path.Combine(targetRoot, "Other", "Ch2.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(otherTarget)!);
        OriginalArchiveIndex sourceIndex = CreateIndex(sourceRoot, (1, sourcePath));
        OriginalArchiveIndex targetIndex = CreateIndex(targetRoot, (2, otherTarget));

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            new GenericFileSystem(),
            sourcePath,
            otherTarget,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex,
            targetIndex,
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("chapter 2", decision.Reason);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(otherTarget));
        Assert.False(sourceIndex.IsStale);
        Assert.False(targetIndex.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveOwnedOriginalFileAsync_RefusesUnownedSourceExistingTargetAliasStaleAndOutsideRoot()
    {
        string sourceRoot = CreateLibraryRoot("owned-guard-source");
        string targetRoot = CreateLibraryRoot("owned-guard-target");
        string sourcePath = CreateFile("owned-guard-source/Series/Ch1.cbz", "original"u8.ToArray());
        string otherSourcePath = CreateFile(
            "owned-guard-source/Other/Ch2.cbz",
            "other-original"u8.ToArray()
        );
        string targetPath = Path.Combine(targetRoot, "New Series", "Ch1.cbz");
        string existingTarget = CreateFile(
            "owned-guard-target/Existing/Ch3.cbz",
            "existing-target"u8.ToArray()
        );
        var fs = new GenericFileSystem();
        (int, string)[] sourceEntries = [(1, sourcePath), (2, otherSourcePath)];
        (int, string)[] targetEntries = [(3, existingTarget)];

        OriginalArchiveIndex sourceIndex = CreateIndex(sourceRoot, sourceEntries);
        ArchiveDecision unowned = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            otherSourcePath,
            targetPath,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex,
            CreateIndex(targetRoot, targetEntries),
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, unowned.Action);
        Assert.True(File.Exists(otherSourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.False(sourceIndex.IsStale);

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        string existingBytesTarget = Path.Combine(targetRoot, "New Series", "Ch1.cbz");
        CreateFile("owned-guard-target/New Series/Ch1.cbz", "already-there"u8.ToArray());
        OriginalArchiveIndex sourceIndex2 = CreateIndex(sourceRoot, sourceEntries);
        ArchiveDecision existing = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            existingBytesTarget,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex2,
            CreateIndex(targetRoot, targetEntries),
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, existing.Action);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal(
            "already-there"u8.ToArray(),
            await File.ReadAllBytesAsync(existingBytesTarget, TestContext.Current.CancellationToken)
        );
        Assert.False(sourceIndex2.IsStale);

        string aliasTarget = Path.Combine(targetRoot, "New Series", "alias.cbz");
        try
        {
            File.CreateSymbolicLink(aliasTarget, otherSourcePath);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        OriginalArchiveIndex sourceIndex3 = CreateIndex(sourceRoot, sourceEntries);
        ArchiveDecision alias = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            aliasTarget,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex3,
            CreateIndex(targetRoot, targetEntries),
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, alias.Action);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(otherSourcePath));

        string outsideTarget = Path.Combine(_tempDir, "outside-owned-target.cbz");
        ArchiveDecision outside = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            outsideTarget,
            sourceRoot,
            targetRoot,
            _logger,
            CreateIndex(sourceRoot, sourceEntries),
            CreateIndex(targetRoot, targetEntries),
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, outside.Action);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(outsideTarget));

        OriginalArchiveIndex staleSourceIndex = CreateIndex(sourceRoot, sourceEntries);
        staleSourceIndex.Invalidate();
        string staleTarget = Path.Combine(targetRoot, "New Series", "stale.cbz");
        ArchiveDecision stale = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            staleTarget,
            sourceRoot,
            targetRoot,
            _logger,
            staleSourceIndex,
            CreateIndex(targetRoot, targetEntries),
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, stale.Action);
        Assert.Contains("stale", stale.Reason);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(staleTarget));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveOwnedOriginalFileAsync_WhenMoveLeavesAmbiguousState_PreservesAndInvalidatesIndexes()
    {
        string sourceRoot = CreateLibraryRoot("owned-ambiguous-source");
        string targetRoot = CreateLibraryRoot("owned-ambiguous-target");
        string sourcePath = CreateFile(
            "owned-ambiguous-source/Series/Ch1.cbz",
            "original"u8.ToArray()
        );
        string targetPath = Path.Combine(targetRoot, "Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        OriginalArchiveIndex sourceIndex = CreateIndex(sourceRoot, (1, sourcePath));
        OriginalArchiveIndex targetIndex = CreateIndex(
            targetRoot,
            (2, Path.Combine(targetRoot, "Other", "Ch2.cbz"))
        );
        var fileSystem = new MoveThenThrowFileSystem(new GenericFileSystem());

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fileSystem,
            sourcePath,
            targetPath,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex,
            targetIndex,
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Preserve, decision.Action);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(sourceIndex.IsStale);
        Assert.True(targetIndex.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestoreMovedOriginalFileAsync_RestoresMovedFileAndRefusesOverwrite()
    {
        string oldRoot = CreateLibraryRoot("owned-restore-old");
        string newRoot = CreateLibraryRoot("owned-restore-new");
        string originalPath = Path.Combine(oldRoot, "Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        string movedPath = CreateFile("owned-restore-new/Series/Ch1.cbz", "original"u8.ToArray());
        string otherOldOriginal = CreateFile(
            "owned-restore-old/Other/Ch2.cbz",
            "other-original"u8.ToArray()
        );
        OriginalArchiveIndex oldIndex = CreateIndex(
            oldRoot,
            (1, originalPath),
            (2, otherOldOriginal)
        );
        OriginalArchiveIndex newIndex = CreateIndex(
            newRoot,
            (3, Path.Combine(newRoot, "Existing", "Ch3.cbz"))
        );
        var fs = new GenericFileSystem();

        ArchiveDecision restored = await ArchiveMutationBoundary.RestoreMovedOriginalFileAsync(
            fs,
            movedPath,
            originalPath,
            newRoot,
            oldRoot,
            _logger,
            oldIndex,
            newIndex,
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, restored.Action);
        Assert.False(File.Exists(movedPath));
        Assert.True(File.Exists(originalPath));
        Assert.Equal(
            "original"u8.ToArray(),
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
        Assert.True(oldIndex.IsStale);
        Assert.True(newIndex.IsStale);

        // Refuse to overwrite a file that already exists at the original path.
        string movedAgain = CreateFile("owned-restore-new/Series/Ch1.cbz", "new-bytes"u8.ToArray());
        OriginalArchiveIndex oldIndex2 = CreateIndex(
            oldRoot,
            (1, originalPath),
            (2, otherOldOriginal)
        );
        OriginalArchiveIndex newIndex2 = CreateIndex(
            newRoot,
            (3, Path.Combine(newRoot, "Existing", "Ch3.cbz"))
        );
        ArchiveDecision refused = await ArchiveMutationBoundary.RestoreMovedOriginalFileAsync(
            fs,
            movedAgain,
            originalPath,
            newRoot,
            oldRoot,
            _logger,
            oldIndex2,
            newIndex2,
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, refused.Action);
        Assert.True(File.Exists(movedAgain));
        Assert.Equal(
            "original"u8.ToArray(),
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
        Assert.False(oldIndex2.IsStale);
        Assert.False(newIndex2.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileAsync_WithFreshLoaderAfterSymlinkSwap_RefusesAliasAndPreservesFiles()
    {
        string root = CreateLibraryRoot("fresh-move-swap");
        string realX = Path.Combine(root, "realX");
        string realY = Path.Combine(root, "realY");
        Directory.CreateDirectory(realX);
        Directory.CreateDirectory(realY);
        string swap = Path.Combine(root, "swap");
        try
        {
            Directory.CreateSymbolicLink(swap, realX);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string indexedAliasPath = Path.Combine(swap, "Ch.cbz");
        // Cached index resolves swap/Ch.cbz under realX while swap points at realX.
        OriginalArchiveIndex cachedIndex = CreateIndex(root, (2, indexedAliasPath));
        Directory.Delete(swap);
        Directory.CreateSymbolicLink(swap, realY);

        string sourcePath = CreateFile("fresh-move-swap/up/source.cbz", "source"u8.ToArray());
        string targetPath = Path.Combine(realY, "Ch.cbz");
        Assert.False(File.Exists(targetPath));

        bool loaderCalled = false;
        ArchiveDecision decision = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            sourcePath,
            targetPath,
            root,
            _logger,
            cachedIndex,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: _ =>
            {
                loaderCalled = true;
                // Reloading sees swap now pointing at realY, so the entry aliases the target.
                return Task.FromResult(CreateIndex(root, (2, indexedAliasPath)));
            }
        );

        Assert.True(loaderCalled);
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("chapter 2", decision.Reason);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(
            "source"u8.ToArray(),
            await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteFileAsync_WithFreshLoaderAfterSymlinkSwap_RunsUnderGatesAndRefusesAlias()
    {
        string root = CreateLibraryRoot("fresh-delete-swap");
        string realX = Path.Combine(root, "realX");
        string realY = Path.Combine(root, "realY");
        Directory.CreateDirectory(realX);
        Directory.CreateDirectory(realY);
        string swap = Path.Combine(root, "swap");
        try
        {
            Directory.CreateSymbolicLink(swap, realX);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string indexedAliasPath = Path.Combine(swap, "Ch.cbz");
        OriginalArchiveIndex cachedIndex = CreateIndex(root, (2, indexedAliasPath));
        Directory.Delete(swap);
        Directory.CreateSymbolicLink(swap, realY);
        string candidatePath = CreateFile("fresh-delete-swap/realY/Ch.cbz", "original"u8.ToArray());

        bool loaderCalled = false;
        bool libraryGateHeld = false;
        bool pathGateHeld = false;
        ArchiveDecision decision = await ArchiveMutationBoundary.DeleteFileAsync(
            candidatePath,
            root,
            _logger,
            cachedIndex,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: _ =>
            {
                loaderCalled = true;
                libraryGateHeld = LibraryArchiveMutationGate.ReferencesFor(root) >= 1;
                pathGateHeld = ChapterArchiveWriteGate.ReferencesFor(candidatePath) >= 1;
                return Task.FromResult(CreateIndex(root, (2, indexedAliasPath)));
            }
        );

        Assert.True(loaderCalled);
        Assert.True(libraryGateHeld);
        Assert.True(pathGateHeld);
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("chapter 2", decision.Reason);
        Assert.True(File.Exists(candidatePath));
        Assert.Equal(
            "original"u8.ToArray(),
            await File.ReadAllBytesAsync(candidatePath, TestContext.Current.CancellationToken)
        );
        Assert.False(cachedIndex.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileAsync_WithOwnOriginalOrDistinctSource_AllowsNewSourceAndRefusesOtherOriginal()
    {
        string root = CreateLibraryRoot("own-or-distinct");
        string ownOriginal = CreateFile("own-or-distinct/orig/Series/Ch1.cbz", "own"u8.ToArray());
        string otherOriginal = CreateFile(
            "own-or-distinct/orig/Other/Ch2.cbz",
            "other"u8.ToArray()
        );
        var fs = new GenericFileSystem();

        string orphanSource = CreateFile(
            "own-or-distinct/up/Series/orphan.cbz",
            "orphan"u8.ToArray()
        );
        string newTarget = Path.Combine(root, "up", "Series", "new.cbz");
        ArchiveDecision orphanAllowed = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            orphanSource,
            newTarget,
            root,
            _logger,
            CreateIndex(root, (1, ownOriginal), (2, otherOriginal)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            sourceProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
            targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, orphanAllowed.Action);
        Assert.False(File.Exists(orphanSource));
        Assert.True(File.Exists(newTarget));

        string refusedTarget = Path.Combine(root, "up", "Other", "refused.cbz");
        ArchiveDecision otherOriginalRefused = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            otherOriginal,
            refusedTarget,
            root,
            _logger,
            CreateIndex(root, (1, ownOriginal), (2, otherOriginal)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            sourceProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
            targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, otherOriginalRefused.Action);
        Assert.Contains("chapter 2", otherOriginalRefused.Reason);
        Assert.Contains(";", otherOriginalRefused.Reason);
        Assert.True(File.Exists(otherOriginal));
        Assert.False(File.Exists(refusedTarget));

        string aliasSource = Path.Combine(root, "up", "Other", "alias.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(aliasSource)!);
        try
        {
            File.CreateSymbolicLink(aliasSource, otherOriginal);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        ArchiveDecision aliasRefused = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            aliasSource,
            Path.Combine(root, "up", "Other", "alias-target.cbz"),
            root,
            _logger,
            CreateIndex(root, (1, ownOriginal), (2, otherOriginal)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            sourceProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
            targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, aliasRefused.Action);
        Assert.Contains("chapter 2", aliasRefused.Reason);
        Assert.True(File.Exists(otherOriginal));
        Assert.True(File.Exists(aliasSource));

        string ownSource = File.Exists(ownOriginal)
            ? ownOriginal
            : CreateFile("own-or-distinct/orig/Series/Ch1.cbz", "own"u8.ToArray());
        string ownTarget = Path.Combine(root, "up", "Series", "own-moved.cbz");
        ArchiveDecision ownAllowed = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            ownSource,
            ownTarget,
            root,
            _logger,
            CreateIndex(root, (1, ownOriginal), (2, otherOriginal)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            sourceProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
            targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, ownAllowed.Action);
        Assert.False(File.Exists(ownSource));
        Assert.True(File.Exists(ownTarget));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileAsync_WithFreshLoader_HoldsLibraryGateBeforePathGateAndSerialisesSameLibrary()
    {
        string root = CreateLibraryRoot("fresh-gate-order");
        string protectedOriginal = CreateFile(
            "fresh-gate-order/orig/Series/Protected.cbz",
            "protected"u8.ToArray()
        );
        string sourceOne = CreateFile("fresh-gate-order/up/a/source.cbz", "one"u8.ToArray());
        string targetOne = Path.Combine(root, "up", "a", "target.cbz");
        string sourceTwo = CreateFile("fresh-gate-order/up/b/source.cbz", "two"u8.ToArray());
        string targetTwo = Path.Combine(root, "up", "b", "target.cbz");

        var loaderEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseLoader = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        bool libraryGateHeld = false;
        bool pathGateHeld = false;
        int referencesWhileFirstHeld = -1;
        Task<ArchiveDecision> firstTask = ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            sourceOne,
            targetOne,
            root,
            _logger,
            CreateIndex(root, (3, protectedOriginal)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: async ct =>
            {
                referencesWhileFirstHeld = LibraryArchiveMutationGate.ReferencesFor(root);
                libraryGateHeld = referencesWhileFirstHeld >= 1;
                pathGateHeld = ChapterArchiveWriteGate.ReferencesFor(targetOne) >= 1;
                loaderEntered.SetResult();
                await releaseLoader.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return CreateIndex(root, (3, protectedOriginal));
            }
        );

        await loaderEntered.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );
        Assert.True(libraryGateHeld);
        Assert.True(pathGateHeld);
        Assert.Equal(1, referencesWhileFirstHeld);

        Task<ArchiveDecision> secondTask = ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            sourceTwo,
            targetTwo,
            root,
            _logger,
            CreateIndex(root, (3, protectedOriginal)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: _ => Task.FromResult(CreateIndex(root, (3, protectedOriginal)))
        );

        // The second boundary must queue on the same library root before touching its own files.
        // Wait for the gate's reference count to include the queued waiter (first holder + waiter)
        // instead of relying on a timing sleep.
        await LibraryArchiveMutationGate
            .WaitForReferencesAtLeastAsync(root, expected: 2, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(secondTask.IsCompleted);
        Assert.True(File.Exists(sourceTwo));
        Assert.False(File.Exists(targetTwo));

        releaseLoader.SetResult();
        ArchiveDecision first = await firstTask.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );
        ArchiveDecision second = await secondTask.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, first.Action);
        Assert.Equal(ArchiveMutationDecision.Proceed, second.Action);
        Assert.True(File.Exists(targetOne));
        Assert.True(File.Exists(targetTwo));
        Assert.False(File.Exists(sourceOne));
        Assert.False(File.Exists(sourceTwo));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StaleLibraryMutationSnapshot_AsyncDeleteAndMoveWithoutLoader_RefuseAndInvalidate()
    {
        string root = CreateLibraryRoot("version-async-stale");
        CreateFileUnderRoot(root, Path.Combine("Series", "Ch1.cbz"), "original"u8.ToArray());
        Chapter chapter = CreateVersionedChapter(root);
        OriginalArchiveIndex deleteSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        OriginalArchiveIndex moveSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        long versionBefore = MutationGateTestSupport.Version([root]);
        Assert.Equal(versionBefore, deleteSnapshot.LibraryMutationVersion);
        Assert.Equal(versionBefore, moveSnapshot.LibraryMutationVersion);

        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.True(MutationGateTestSupport.Version([root]) > versionBefore);

        string deleteVictim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Victim.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision deleteDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            deleteVictim,
            root,
            _logger,
            deleteSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, deleteDecision.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            deleteDecision.Reason,
            StringComparison.Ordinal
        );
        Assert.True(deleteSnapshot.IsStale);
        Assert.True(File.Exists(deleteVictim));
        Assert.Equal(
            "victim"u8.ToArray(),
            await File.ReadAllBytesAsync(deleteVictim, TestContext.Current.CancellationToken)
        );

        string moveSource = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "MoveSource.cbz"),
            "source"u8.ToArray()
        );
        string moveTarget = Path.Combine(root, "Series", "MoveTarget.cbz");
        ArchiveDecision moveDecision = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            moveSource,
            moveTarget,
            root,
            _logger,
            moveSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, moveDecision.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            moveDecision.Reason,
            StringComparison.Ordinal
        );
        Assert.True(moveSnapshot.IsStale);
        Assert.True(File.Exists(moveSource));
        Assert.False(File.Exists(moveTarget));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StaleLibraryMutationSnapshot_AsyncDeleteAndMoveWithFreshLoader_ApplyMutation()
    {
        string root = CreateLibraryRoot("version-async-fresh");
        CreateFileUnderRoot(root, Path.Combine("Series", "Ch1.cbz"), "original"u8.ToArray());
        Chapter chapter = CreateVersionedChapter(root);
        OriginalArchiveIndex deleteSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        OriginalArchiveIndex moveSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        string deleteVictim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "LoaderVictim.cbz"),
            "victim"u8.ToArray()
        );
        int deleteLoaderCalls = 0;
        ArchiveDecision deleteDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            deleteVictim,
            root,
            _logger,
            deleteSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref deleteLoaderCalls);
                return Task.FromResult(OriginalArchiveIndex.FromSingleChapter(chapter, root));
            }
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, deleteDecision.Action);
        Assert.Equal(1, deleteLoaderCalls);
        Assert.False(File.Exists(deleteVictim));
        Assert.True(deleteSnapshot.IsStale);

        string moveSource = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "LoaderSource.cbz"),
            "source"u8.ToArray()
        );
        string moveTarget = Path.Combine(root, "Series", "LoaderTarget.cbz");
        int moveLoaderCalls = 0;
        ArchiveDecision moveDecision = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            moveSource,
            moveTarget,
            root,
            _logger,
            moveSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref moveLoaderCalls);
                return Task.FromResult(OriginalArchiveIndex.FromSingleChapter(chapter, root));
            }
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, moveDecision.Action);
        Assert.Equal(1, moveLoaderCalls);
        Assert.False(File.Exists(moveSource));
        Assert.True(File.Exists(moveTarget));
        Assert.True(moveSnapshot.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void StaleLibraryMutationSnapshot_SyncDeleteAndMoveRefuseWhenGateFree()
    {
        string root = CreateLibraryRoot("version-sync-stale");
        CreateFileUnderRoot(root, Path.Combine("Series", "Ch1.cbz"), "original"u8.ToArray());
        Chapter chapter = CreateVersionedChapter(root);
        OriginalArchiveIndex deleteSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        OriginalArchiveIndex moveSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        string deleteVictim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "SyncVictim.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision deleteDecision = ArchiveMutationBoundary.DeleteFile(
            deleteVictim,
            root,
            _logger,
            deleteSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, deleteDecision.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            deleteDecision.Reason,
            StringComparison.Ordinal
        );
        Assert.True(deleteSnapshot.IsStale);
        Assert.True(File.Exists(deleteVictim));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));

        string moveSource = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "SyncSource.cbz"),
            "source"u8.ToArray()
        );
        string moveTarget = Path.Combine(root, "Series", "SyncTarget.cbz");
        ArchiveDecision moveDecision = ArchiveMutationBoundary.MoveFile(
            new GenericFileSystem(),
            moveSource,
            moveTarget,
            root,
            _logger,
            moveSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, moveDecision.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            moveDecision.Reason,
            StringComparison.Ordinal
        );
        Assert.True(moveSnapshot.IsStale);
        Assert.True(File.Exists(moveSource));
        Assert.False(File.Exists(moveTarget));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FromEntriesIsUnversionedAndBoundaryRefusesWhileFreshLoaderSucceeds_FromSingleChapterCapturesRootVersion()
    {
        string root = CreateLibraryRoot("version-normal");
        string originalPath = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "original"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        long currentRootVersion = MutationGateTestSupport.Version([root]);
        Assert.True(currentRootVersion > 0);
        OriginalArchiveIndex postMark = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        Assert.Equal(currentRootVersion, postMark.LibraryMutationVersion);
        Assert.NotEmpty(postMark.LibraryMutationVersions);
        string victim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "PostMarkVictim.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision deleteDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            victim,
            root,
            _logger,
            postMark,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, deleteDecision.Action);
        Assert.False(File.Exists(victim));

        OriginalArchiveIndex unversionedFromEntries = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(chapter.Id, originalPath),
        ]);
        Assert.Equal(-1, unversionedFromEntries.LibraryMutationVersion);
        Assert.Empty(unversionedFromEntries.LibraryMutationVersions);
        Assert.False(unversionedFromEntries.IsStale);
        string source = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "FreshFromEntriesSource.cbz"),
            "source"u8.ToArray()
        );
        string target = Path.Combine(root, "Series", "FreshFromEntriesTarget.cbz");
        ArchiveDecision refusedMove = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            source,
            target,
            root,
            _logger,
            unversionedFromEntries,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, refusedMove.Action);
        Assert.Contains("not versioned", refusedMove.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));

        ArchiveDecision loadedMove = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            source,
            target,
            root,
            _logger,
            unversionedFromEntries,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: _ =>
                Task.FromResult(OriginalArchiveIndex.FromSingleChapter(chapter, root))
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, loadedMove.Action);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_StaleProtectedSnapshotWithoutLoader_FailsAndInvalidatesSnapshot()
    {
        string root = CreateLibraryRoot("meta-stale-protected");
        string path = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "archive"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root);
        OriginalArchiveIndex staleSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 1", "1")));
        ConfigureWriteWithConfirmedReadback(path);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: staleSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: true,
            libraryRoots: [root]
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains(
            "predates a completed library-wide mutation",
            result.Reason,
            StringComparison.Ordinal
        );
        Assert.True(staleSnapshot.IsStale);
        await _metadata.DidNotReceive().WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>());
        Assert.Equal(
            "archive",
            await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_StaleProtectedSnapshotWithFreshLoader_Succeeds()
    {
        string root = CreateLibraryRoot("meta-stale-fresh-loader");
        string path = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "archive"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root);
        OriginalArchiveIndex staleSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 1", "1")));
        ConfigureWriteWithConfirmedReadback(path);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        int loaderCalls = 0;

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: staleSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: true,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                return Task.FromResult(OriginalArchiveIndex.FromSingleChapter(chapter, root));
            },
            libraryRoots: [root]
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        Assert.Equal(1, loaderCalls);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                path,
                Arg.Is<ExtractedMetadata>(metadata => metadata.Series == "New Series")
            );
        Assert.Contains(
            "updated-metadata",
            await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken),
            StringComparison.Ordinal
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_CurrentSnapshotUnderHeldLibraryGate_Succeeds()
    {
        string root = CreateLibraryRoot("meta-current-held-gate");
        string path = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "archive"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        OriginalArchiveIndex currentSnapshot = OriginalArchiveIndex.FromSingleChapter(
            chapter,
            root
        );
        Assert.Equal(
            MutationGateTestSupport.Version([root]),
            currentSnapshot.LibraryMutationVersion
        );
        Assert.False(currentSnapshot.IsStale);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 1", "1")));
        ConfigureWriteWithConfirmedReadback(path);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            TestContext.Current.CancellationToken
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: currentSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: true,
            libraryRoots: [root],
            heldLibraryMutationBatch: held
        );

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        await _metadata
            .Received(1)
            .WriteComicInfoAsync(
                path,
                Arg.Is<ExtractedMetadata>(metadata => metadata.Series == "New Series")
            );
        Assert.Contains(
            "updated-metadata",
            await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken),
            StringComparison.Ordinal
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Combine_CurrentSnapshots_CombinesToCurrentVersionAndMutates()
    {
        string root = CreateLibraryRoot("combine-current");
        string firstPath = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "first"u8.ToArray()
        );
        string secondPath = CreateFileUnderRoot(
            root,
            Path.Combine("Other", "Ch2.cbz"),
            "second"u8.ToArray()
        );
        Chapter firstChapter = CreateVersionedChapter(root, 1, "Series", "Ch1.cbz");
        Chapter secondChapter = CreateVersionedChapter(root, 2, "Other", "Ch2.cbz");
        OriginalArchiveIndex first = OriginalArchiveIndex.FromSingleChapter(firstChapter, root);
        OriginalArchiveIndex second = OriginalArchiveIndex.FromSingleChapter(secondChapter, root);

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        Assert.True(combined.IsComplete);
        Assert.False(combined.IsStale);
        Assert.Equal(MutationGateTestSupport.Version([root]), combined.LibraryMutationVersion);
        Assert.Contains(combined.Entries, entry => entry.Path == firstPath);
        Assert.Contains(combined.Entries, entry => entry.Path == secondPath);
        string victim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "CombinedVictim.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision decision = await ArchiveMutationBoundary.DeleteFileAsync(
            victim,
            root,
            _logger,
            combined,
            ownerChapterId: firstChapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.False(File.Exists(victim));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Combine_OneStaleInput_FailsClosedOnMutation()
    {
        string root = CreateLibraryRoot("combine-one-stale");
        CreateFileUnderRoot(root, Path.Combine("Series", "Ch1.cbz"), "first"u8.ToArray());
        CreateFileUnderRoot(root, Path.Combine("Other", "Ch2.cbz"), "second"u8.ToArray());
        Chapter firstChapter = CreateVersionedChapter(root, 1, "Series", "Ch1.cbz");
        Chapter secondChapter = CreateVersionedChapter(root, 2, "Other", "Ch2.cbz");
        OriginalArchiveIndex staleFirst = OriginalArchiveIndex.FromSingleChapter(
            firstChapter,
            root
        );
        long versionBefore = MutationGateTestSupport.Version([root]);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.True(MutationGateTestSupport.Version([root]) > versionBefore);
        OriginalArchiveIndex currentSecond = OriginalArchiveIndex.FromSingleChapter(
            secondChapter,
            root
        );
        Assert.Equal(MutationGateTestSupport.Version([root]), currentSecond.LibraryMutationVersion);

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(staleFirst, currentSecond);

        Assert.False(combined.IsComplete);
        Assert.False(combined.IsStale);
        Assert.Contains(
            "conflicting mutation versions",
            combined.FailureReason,
            StringComparison.Ordinal
        );
        string victim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "StaleCombinedVictim.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision decision = await ArchiveMutationBoundary.DeleteFileAsync(
            victim,
            root,
            _logger,
            combined,
            ownerChapterId: firstChapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("incomplete", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("conflicting mutation versions", decision.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(victim));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void VersionMaps_FromEntriesUnversioned_WithEntriesAndDeltaHelpersPreserveRootMap()
    {
        string root = CreateLibraryRoot("delta-version");
        string originalPath = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "original"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        long rootVersion = MutationGateTestSupport.Version([root]);

        OriginalArchiveIndex unversioned = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(chapter.Id, originalPath),
        ]);
        Assert.Equal(-1, unversioned.LibraryMutationVersion);
        Assert.Empty(unversioned.LibraryMutationVersions);

        OriginalArchiveIndex fromSingle = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        Assert.Equal(rootVersion, fromSingle.LibraryMutationVersion);
        Assert.NotEmpty(fromSingle.LibraryMutationVersions);
        Assert.False(fromSingle.IsStale);

        OriginalArchiveIndex withEntries = fromSingle.WithEntries([
            new OriginalArchiveEntry(chapter.Id, originalPath),
        ]);
        Assert.Equal(rootVersion, withEntries.LibraryMutationVersion);
        AssertSameVersionMap(
            fromSingle.LibraryMutationVersions,
            withEntries.LibraryMutationVersions
        );

        string movedPath = Path.Combine(root, "Moved", "Ch1.cbz");
        OriginalArchiveIndex? moved = fromSingle.TryMoveChapterPath(
            chapter.Id,
            originalPath,
            movedPath
        );
        Assert.NotNull(moved);
        Assert.Equal(rootVersion, moved!.LibraryMutationVersion);
        AssertSameVersionMap(fromSingle.LibraryMutationVersions, moved.LibraryMutationVersions);
        Assert.False(moved.IsStale);

        OriginalArchiveIndex? replaced = fromSingle.TryReplaceChapterEntries(
            chapter.Id,
            [movedPath, originalPath]
        );
        Assert.NotNull(replaced);
        Assert.Equal(rootVersion, replaced!.LibraryMutationVersion);
        AssertSameVersionMap(fromSingle.LibraryMutationVersions, replaced.LibraryMutationVersions);
        Assert.False(replaced.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LibraryMutationVersion_IsScopedPerRoot_OtherRootMarkDoesNotInvalidateSnapshot()
    {
        string rootA = CreateLibraryRoot("scope-root-a");
        string rootB = CreateLibraryRoot("scope-root-b");
        CreateFileUnderRoot(rootA, Path.Combine("Series", "Ch1.cbz"), "a original"u8.ToArray());
        CreateFileUnderRoot(rootB, Path.Combine("Series", "Ch1.cbz"), "b original"u8.ToArray());
        Chapter chapterA = CreateVersionedChapter(rootA);
        Chapter chapterB = CreateVersionedChapter(rootB);
        OriginalArchiveIndex staleA = OriginalArchiveIndex.FromSingleChapter(chapterA, rootA);
        OriginalArchiveIndex bumpableA = OriginalArchiveIndex.FromSingleChapter(chapterA, rootA);
        OriginalArchiveIndex snapshotB = OriginalArchiveIndex.FromSingleChapter(chapterB, rootB);
        long versionABefore = MutationGateTestSupport.Version([rootA]);
        long versionBBefore = MutationGateTestSupport.Version([rootB]);
        Assert.Equal(versionABefore, staleA.LibraryMutationVersion);
        Assert.Equal(versionBBefore, snapshotB.LibraryMutationVersion);

        LibraryArchiveMutationGate.MarkLibraryMutated([rootB]);

        Assert.Equal(versionABefore, MutationGateTestSupport.Version([rootA]));
        Assert.True(MutationGateTestSupport.Version([rootB]) > versionBBefore);
        Assert.False(
            LibraryArchiveMutationGate.HasMutationVersionChanged(staleA.LibraryMutationVersions)
        );
        Assert.True(
            LibraryArchiveMutationGate.HasMutationVersionChanged(snapshotB.LibraryMutationVersions)
        );

        string victimA = CreateFileUnderRoot(
            rootA,
            Path.Combine("Series", "VictimA.cbz"),
            "victim a"u8.ToArray()
        );
        ArchiveDecision firstDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            victimA,
            rootA,
            _logger,
            staleA,
            ownerChapterId: chapterA.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, firstDecision.Action);
        Assert.False(File.Exists(victimA));

        string victimB = CreateFileUnderRoot(
            rootB,
            Path.Combine("Series", "VictimB.cbz"),
            "victim b"u8.ToArray()
        );
        ArchiveDecision secondDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            victimB,
            rootB,
            _logger,
            snapshotB,
            ownerChapterId: chapterB.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, secondDecision.Action);
        Assert.True(snapshotB.IsStale);
        Assert.True(File.Exists(victimB));

        LibraryArchiveMutationGate.MarkLibraryMutated([rootA]);
        Assert.True(MutationGateTestSupport.Version([rootA]) > versionABefore);
        Assert.True(
            LibraryArchiveMutationGate.HasMutationVersionChanged(bumpableA.LibraryMutationVersions)
        );
        string victimA2 = CreateFileUnderRoot(
            rootA,
            Path.Combine("Series", "VictimA2.cbz"),
            "victim a2"u8.ToArray()
        );
        ArchiveDecision bumpedDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            victimA2,
            rootA,
            _logger,
            bumpableA,
            ownerChapterId: chapterA.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, bumpedDecision.Action);
        Assert.True(bumpableA.IsStale);
        Assert.True(File.Exists(victimA2));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveOwnedOriginalFileAsync_StaleSnapshotsRefuseAndFreshLoadersSucceed()
    {
        string sourceRoot = CreateLibraryRoot("version-owned-move-source");
        string targetRoot = CreateLibraryRoot("version-owned-move-target");
        string sourcePath = CreateFileUnderRoot(
            sourceRoot,
            Path.Combine("Series", "Ch1.cbz"),
            "owned original"u8.ToArray()
        );
        string otherSourcePath = CreateFileUnderRoot(
            sourceRoot,
            Path.Combine("Other", "Ch2.cbz"),
            "other original"u8.ToArray()
        );
        string targetPath = Path.Combine(targetRoot, "Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        string existingTarget = CreateFileUnderRoot(
            targetRoot,
            Path.Combine("Existing", "Ch3.cbz"),
            "existing"u8.ToArray()
        );
        OriginalArchiveEntry[] sourceEntries =
        [
            new OriginalArchiveEntry(1, sourcePath),
            new OriginalArchiveEntry(2, otherSourcePath),
        ];
        OriginalArchiveEntry[] targetEntries = [new OriginalArchiveEntry(3, existingTarget)];
        Chapter sourceBaseChapter = CreateVersionedChapter(sourceRoot, 1, "Series", "Ch1.cbz");
        Chapter targetBaseChapter = CreateVersionedChapter(targetRoot, 3, "Existing", "Ch3.cbz");
        OriginalArchiveIndex VersionedSource() =>
            OriginalArchiveIndex
                .FromSingleChapter(sourceBaseChapter, sourceRoot)
                .WithEntries(sourceEntries);
        OriginalArchiveIndex VersionedTarget() =>
            OriginalArchiveIndex
                .FromSingleChapter(targetBaseChapter, targetRoot)
                .WithEntries(targetEntries);
        OriginalArchiveIndex staleSource = VersionedSource();
        OriginalArchiveIndex staleTarget = VersionedTarget();
        OriginalArchiveIndex loaderSource = VersionedSource();
        OriginalArchiveIndex loaderTarget = VersionedTarget();
        LibraryArchiveMutationGate.MarkLibraryMutated([sourceRoot]);
        var fs = new GenericFileSystem();

        ArchiveDecision stale = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            targetPath,
            sourceRoot,
            targetRoot,
            _logger,
            staleSource,
            staleTarget,
            ownerChapterId: 1,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, stale.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            stale.Reason,
            StringComparison.Ordinal
        );
        Assert.True(staleSource.IsStale);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));

        int sourceLoaderCalls = 0;
        int targetLoaderCalls = 0;
        ArchiveDecision fresh = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            targetPath,
            sourceRoot,
            targetRoot,
            _logger,
            loaderSource,
            loaderTarget,
            ownerChapterId: 1,
            cancellationToken: TestContext.Current.CancellationToken,
            freshSourceOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref sourceLoaderCalls);
                return Task.FromResult(VersionedSource());
            },
            freshTargetOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref targetLoaderCalls);
                return Task.FromResult(VersionedTarget());
            }
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, fresh.Action);
        Assert.Equal(1, sourceLoaderCalls);
        Assert.Equal(1, targetLoaderCalls);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            "owned original"u8.ToArray(),
            await File.ReadAllBytesAsync(targetPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestoreMovedOriginalFileAsync_StaleSnapshotsRefuseAndFreshLoadersSucceed()
    {
        string oldRoot = CreateLibraryRoot("version-restore-old");
        string newRoot = CreateLibraryRoot("version-restore-new");
        string originalPath = Path.Combine(oldRoot, "Series", "Ch1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        string otherOldOriginal = CreateFileUnderRoot(
            oldRoot,
            Path.Combine("Other", "Ch2.cbz"),
            "other original"u8.ToArray()
        );
        string movedPath = CreateFileUnderRoot(
            newRoot,
            Path.Combine("Series", "Ch1.cbz"),
            "moved original"u8.ToArray()
        );
        OriginalArchiveEntry[] originalEntries =
        [
            new OriginalArchiveEntry(1, originalPath),
            new OriginalArchiveEntry(2, otherOldOriginal),
        ];
        OriginalArchiveEntry[] movedEntries =
        [
            new OriginalArchiveEntry(3, Path.Combine(newRoot, "Existing", "Ch3.cbz")),
        ];
        Chapter oldRootBaseChapter = CreateVersionedChapter(oldRoot, 2, "Other", "Ch2.cbz");
        Chapter newRootBaseChapter = CreateVersionedChapter(newRoot, 1, "Series", "Ch1.cbz");
        OriginalArchiveIndex VersionedOriginal() =>
            OriginalArchiveIndex
                .FromSingleChapter(oldRootBaseChapter, oldRoot)
                .WithEntries(originalEntries);
        OriginalArchiveIndex VersionedMoved() =>
            OriginalArchiveIndex
                .FromSingleChapter(newRootBaseChapter, newRoot)
                .WithEntries(movedEntries);
        OriginalArchiveIndex staleOriginal = VersionedOriginal();
        OriginalArchiveIndex staleMoved = VersionedMoved();
        OriginalArchiveIndex loaderOriginal = VersionedOriginal();
        OriginalArchiveIndex loaderMoved = VersionedMoved();
        LibraryArchiveMutationGate.MarkLibraryMutated([oldRoot]);
        var fs = new GenericFileSystem();

        ArchiveDecision stale = await ArchiveMutationBoundary.RestoreMovedOriginalFileAsync(
            fs,
            movedPath,
            originalPath,
            newRoot,
            oldRoot,
            _logger,
            staleOriginal,
            staleMoved,
            ownerChapterId: 1,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, stale.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            stale.Reason,
            StringComparison.Ordinal
        );
        Assert.True(staleOriginal.IsStale);
        Assert.True(File.Exists(movedPath));
        Assert.False(File.Exists(originalPath));

        int originalLoaderCalls = 0;
        int movedLoaderCalls = 0;
        ArchiveDecision fresh = await ArchiveMutationBoundary.RestoreMovedOriginalFileAsync(
            fs,
            movedPath,
            originalPath,
            newRoot,
            oldRoot,
            _logger,
            loaderOriginal,
            loaderMoved,
            ownerChapterId: 1,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalOwnerOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref originalLoaderCalls);
                return Task.FromResult(VersionedOriginal());
            },
            freshMovedOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref movedLoaderCalls);
                return Task.FromResult(VersionedMoved());
            }
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, fresh.Action);
        Assert.Equal(1, originalLoaderCalls);
        Assert.Equal(1, movedLoaderCalls);
        Assert.False(File.Exists(movedPath));
        Assert.True(File.Exists(originalPath));
        Assert.Equal(
            "moved original"u8.ToArray(),
            await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_StaleProtectedIndexRefusesAndFreshLoaderSucceeds()
    {
        string root = CreateLibraryRoot("version-publish");
        string originalPath = CreateFileUnderRoot(
            root,
            Path.Combine("orig", "Series", "Ch1.cbz"),
            "original"u8.ToArray()
        );
        string stagedPath = CreateFileUnderRoot(
            root,
            Path.Combine("up", "Series", "staging.cbz"),
            "new"u8.ToArray()
        );
        string destinationPath = Path.Combine(root, "up", "Series", "Ch1.cbz");
        Chapter publishBaseChapter = CreateVersionedChapter(
            root,
            1,
            Path.Combine("orig", "Series"),
            "Ch1.cbz"
        );
        OriginalArchiveIndex VersionedPublish() =>
            OriginalArchiveIndex
                .FromSingleChapter(publishBaseChapter, root)
                .WithEntries([new OriginalArchiveEntry(1, originalPath)]);
        OriginalArchiveIndex staleSnapshot = VersionedPublish();
        OriginalArchiveIndex staleForLoader = VersionedPublish();
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        bool classifierCalled = false;
        var staleRequest = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            staleSnapshot,
            OwnerChapterId: 1,
            (_, _) =>
            {
                classifierCalled = true;
                return Task.FromResult(ArchivePublishTargetDecision.AdoptExisting());
            }
        );

        UpscaledFileReconciliationResult staleResult =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                staleRequest,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.Refused, staleResult.Status);
        Assert.Contains(
            "predates a completed library-wide mutation",
            staleResult.Reason,
            StringComparison.Ordinal
        );
        Assert.True(staleSnapshot.IsStale);
        Assert.False(classifierCalled);
        Assert.True(File.Exists(stagedPath));
        Assert.False(File.Exists(destinationPath));

        int loaderCalls = 0;
        var freshRequest = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            staleForLoader,
            OwnerChapterId: 1,
            (_, _) =>
            {
                classifierCalled = true;
                return Task.FromResult(ArchivePublishTargetDecision.AdoptExisting());
            },
            FreshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                return Task.FromResult(VersionedPublish());
            }
        );
        UpscaledFileReconciliationResult freshResult =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                freshRequest,
                _logger,
                TestContext.Current.CancellationToken
            );

        Assert.True(freshResult.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, freshResult.Status);
        Assert.Equal(destinationPath, freshResult.FinalPath);
        Assert.Equal(1, loaderCalls);
        Assert.False(classifierCalled);
        Assert.False(File.Exists(stagedPath));
        Assert.True(File.Exists(destinationPath));
        Assert.Equal(
            "new"u8.ToArray(),
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDeleteDuplicateFile_WithLibraryRoot_StaleIndexRefusesAndCurrentSucceeds()
    {
        string root = CreateLibraryRoot("version-duplicate");
        string originalPath = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string duplicateSource = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "DuplicateA.cbz"),
            "duplicate"u8.ToArray()
        );
        string preservedTarget = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "DuplicateB.cbz"),
            "duplicate"u8.ToArray()
        );
        Chapter duplicateBaseChapter = CreateVersionedChapter(root, 1, "Series", "Original.cbz");
        OriginalArchiveIndex VersionedDuplicate() =>
            OriginalArchiveIndex
                .FromSingleChapter(duplicateBaseChapter, root)
                .WithEntries([new OriginalArchiveEntry(1, originalPath)]);
        OriginalArchiveIndex staleSnapshot = VersionedDuplicate();
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        bool staleResult = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            duplicateSource,
            preservedTarget,
            _logger,
            protectedOriginals: staleSnapshot,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            libraryRoot: root
        );

        Assert.False(staleResult);
        Assert.True(staleSnapshot.IsStale);
        Assert.True(File.Exists(duplicateSource));
        Assert.True(File.Exists(preservedTarget));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));

        OriginalArchiveIndex currentSnapshot = VersionedDuplicate();
        bool currentResult = ArchiveMutationBoundary.TryDeleteDuplicateFile(
            duplicateSource,
            preservedTarget,
            _logger,
            protectedOriginals: currentSnapshot,
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            libraryRoot: root
        );

        Assert.True(currentResult);
        Assert.False(File.Exists(duplicateSource));
        Assert.True(File.Exists(preservedTarget));
        Assert.Equal("duplicate"u8.ToArray(), File.ReadAllBytes(preservedTarget));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HeldLibraryGateBoundaryMethods_CurrentEpochIndexPassesAndStaleIndexRefuses()
    {
        string root = CreateLibraryRoot("version-held-gate");
        string originalPath = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        OriginalArchiveEntry[] entries = [new OriginalArchiveEntry(1, originalPath)];
        Chapter heldBaseChapter = CreateVersionedChapter(root, 1, "Series", "Original.cbz");
        OriginalArchiveIndex VersionedHeld() =>
            OriginalArchiveIndex.FromSingleChapter(heldBaseChapter, root).WithEntries(entries);
        OriginalArchiveIndex staleDeleteSnapshot = VersionedHeld();
        OriginalArchiveIndex staleMoveSnapshot = VersionedHeld();
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        OriginalArchiveIndex currentDeleteSnapshot = VersionedHeld();
        OriginalArchiveIndex currentMoveSnapshot = VersionedHeld();
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            TestContext.Current.CancellationToken
        );
        Assert.True(LibraryArchiveMutationGate.IsTracked(root));

        string staleDeleteVictim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "StaleHeldDelete.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision staleDeleteDecision = await ArchiveMutationBoundary
            .DeleteFileWithHeldLibraryGateAsync(
                held,
                staleDeleteVictim,
                root,
                _logger,
                staleDeleteSnapshot,
                ownerChapterId: 1,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveMutationDecision.Refuse, staleDeleteDecision.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            staleDeleteDecision.Reason,
            StringComparison.Ordinal
        );
        Assert.True(staleDeleteSnapshot.IsStale);
        Assert.True(File.Exists(staleDeleteVictim));

        string currentDeleteVictim = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "CurrentHeldDelete.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision currentDeleteDecision = await ArchiveMutationBoundary
            .DeleteFileWithHeldLibraryGateAsync(
                held,
                currentDeleteVictim,
                root,
                _logger,
                currentDeleteSnapshot,
                ownerChapterId: 1,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveMutationDecision.Proceed, currentDeleteDecision.Action);
        Assert.False(File.Exists(currentDeleteVictim));

        string staleMoveSource = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "StaleHeldMove.cbz"),
            "source"u8.ToArray()
        );
        string staleMoveTarget = Path.Combine(root, "Series", "StaleHeldMoveTarget.cbz");
        ArchiveDecision staleMoveDecision = await ArchiveMutationBoundary
            .MoveFileWithHeldLibraryGateAsync(
                held,
                new GenericFileSystem(),
                staleMoveSource,
                staleMoveTarget,
                root,
                _logger,
                staleMoveSnapshot,
                ownerChapterId: 1,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveMutationDecision.Refuse, staleMoveDecision.Action);
        Assert.Contains(
            "predates a completed library-wide mutation",
            staleMoveDecision.Reason,
            StringComparison.Ordinal
        );
        Assert.True(staleMoveSnapshot.IsStale);
        Assert.True(File.Exists(staleMoveSource));
        Assert.False(File.Exists(staleMoveTarget));

        string currentMoveSource = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "CurrentHeldMove.cbz"),
            "source"u8.ToArray()
        );
        string currentMoveTarget = Path.Combine(root, "Series", "CurrentHeldMoveTarget.cbz");
        ArchiveDecision currentMoveDecision = await ArchiveMutationBoundary
            .MoveFileWithHeldLibraryGateAsync(
                held,
                new GenericFileSystem(),
                currentMoveSource,
                currentMoveTarget,
                root,
                _logger,
                currentMoveSnapshot,
                ownerChapterId: 1,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ArchiveMutationDecision.Proceed, currentMoveDecision.Action);
        Assert.False(File.Exists(currentMoveSource));
        Assert.True(File.Exists(currentMoveTarget));
        Assert.True(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));

        held.Dispose();
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));

        // Releasing the batch published the mutation version before releasing the library gate.
        Assert.True(held.MutationVersionPublished);
        Assert.True(
            MutationGateTestSupport.Version([root]) > currentDeleteSnapshot.LibraryMutationVersion
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BoundaryMoveDeleteAndPublish_BumpCapturedRootVersionAndStaleExternalSnapshotsRefuse()
    {
        string root = CreateLibraryRoot("protocol-move-delete-publish");
        string unrelatedRoot = CreateLibraryRoot("protocol-unrelated");
        string originalPath = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root, 1, "Series", "Original.cbz");
        long unrelatedBefore = MutationGateTestSupport.Version([unrelatedRoot]);
        var fs = new GenericFileSystem();

        // Move boundary: complete mutation bumps the captured root version and makes an external
        // snapshot stale for the next destructive call.
        OriginalArchiveIndex moveSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        OriginalArchiveIndex externalAfterMove = OriginalArchiveIndex.FromSingleChapter(
            chapter,
            root
        );
        long beforeMove = MutationGateTestSupport.Version([root]);
        string moveSource = CreateFileUnderRoot(
            root,
            Path.Combine("up", "Source.cbz"),
            "source"u8.ToArray()
        );
        string moveTarget = Path.Combine(root, "up", "Target.cbz");
        ArchiveDecision moveDecision = await ArchiveMutationBoundary.MoveFileAsync(
            fs,
            moveSource,
            moveTarget,
            root,
            _logger,
            moveSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, moveDecision.Action);
        Assert.True(MutationGateTestSupport.Version([root]) > beforeMove);
        Assert.Equal(unrelatedBefore, MutationGateTestSupport.Version([unrelatedRoot]));

        string staleVictim = CreateFileUnderRoot(
            root,
            Path.Combine("up", "StaleAfterMove.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision staleMoveRefusal = await ArchiveMutationBoundary.DeleteFileAsync(
            staleVictim,
            root,
            _logger,
            externalAfterMove,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, staleMoveRefusal.Action);
        Assert.Contains("predates a completed library-wide mutation", staleMoveRefusal.Reason);
        Assert.True(externalAfterMove.IsStale);
        Assert.True(File.Exists(staleVictim));

        // Delete boundary with deterministic observer proving the version was published before the
        // gate was released to a queued waiter.
        long deleteBefore = MutationGateTestSupport.Version([root]);
        string deleteVictim = CreateFileUnderRoot(
            root,
            Path.Combine("archive", "DeleteVictim.cbz"),
            "victim"u8.ToArray()
        );
        long versionObservedByWaiter = -1;
        Task? waiterTask = null;
        OriginalArchiveIndex deleteSnapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        ArchiveDecision deleteDecision = await ArchiveMutationBoundary.DeleteFileAsync(
            deleteVictim,
            root,
            _logger,
            deleteSnapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            deleteFile: path =>
            {
                waiterTask = Task.Run(
                    async () =>
                    {
                        await using LibraryMutationBatch waiter =
                            await LibraryArchiveMutationGate.AcquireBatchAsync(
                                [root],
                                TestContext.Current.CancellationToken
                            );
                        versionObservedByWaiter = MutationGateTestSupport.Version([root]);
                    },
                    TestContext.Current.CancellationToken
                );
                LibraryArchiveMutationGate
                    .WaitForReferencesAtLeastAsync(
                        root,
                        expected: 2,
                        TestContext.Current.CancellationToken
                    )
                    .GetAwaiter()
                    .GetResult();
                File.Delete(path);
            },
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, deleteDecision.Action);
        Assert.NotNull(waiterTask);
        await waiterTask!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(MutationGateTestSupport.Version([root]) > deleteBefore);
        Assert.Equal(MutationGateTestSupport.Version([root]), versionObservedByWaiter);
        Assert.False(File.Exists(deleteVictim));

        // Publish boundary: destination-missing publish bumps the version too.
        long publishBefore = MutationGateTestSupport.Version([root]);
        string stagedPath = CreateFileUnderRoot(
            root,
            Path.Combine("up", "PublishStaged.cbz"),
            "new"u8.ToArray()
        );
        string destinationPath = Path.Combine(root, "up", "Published.cbz");
        OriginalArchiveIndex publishSnapshot = OriginalArchiveIndex.FromSingleChapter(
            chapter,
            root
        );
        var publishRequest = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            root,
            publishSnapshot,
            OwnerChapterId: chapter.Id,
            (_, _) => Task.FromResult(ArchivePublishTargetDecision.AdoptExisting())
        );
        UpscaledFileReconciliationResult publishResult =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                publishRequest,
                fs,
                _logger,
                TestContext.Current.CancellationToken
            );
        Assert.True(publishResult.IsSatisfied, publishResult.Reason);
        Assert.True(MutationGateTestSupport.Version([root]) > publishBefore);
        Assert.Equal(unrelatedBefore, MutationGateTestSupport.Version([unrelatedRoot]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BoundaryOwnedMoveAndRestore_BumpBothRootVersionsAndStaleExternalSnapshotsRefuse()
    {
        string sourceRoot = CreateLibraryRoot("protocol-owned-source");
        string targetRoot = CreateLibraryRoot("protocol-owned-target");
        string unrelatedRoot = CreateLibraryRoot("protocol-owned-unrelated");
        string sourcePath = CreateFileUnderRoot(
            sourceRoot,
            Path.Combine("Series", "Ch1.cbz"),
            "owned original"u8.ToArray()
        );
        Directory.CreateDirectory(Path.Combine(targetRoot, "Series"));
        string targetPath = Path.Combine(targetRoot, "Series", "Ch1.cbz");
        Chapter sourceChapter = CreateVersionedChapter(sourceRoot, 1, "Series", "Ch1.cbz");
        Chapter targetChapter = CreateVersionedChapter(targetRoot, 2, "Series", "Ch2.cbz");
        var fs = new GenericFileSystem();
        long sourceBefore = MutationGateTestSupport.Version([sourceRoot]);
        long targetBefore = MutationGateTestSupport.Version([targetRoot]);
        long unrelatedBefore = MutationGateTestSupport.Version([unrelatedRoot]);

        OriginalArchiveIndex sourceSnapshot = OriginalArchiveIndex.FromSingleChapter(
            sourceChapter,
            sourceRoot
        );
        OriginalArchiveIndex targetSnapshot = OriginalArchiveIndex.FromSingleChapter(
            targetChapter,
            targetRoot
        );
        OriginalArchiveIndex externalTargetSnapshot = OriginalArchiveIndex.FromSingleChapter(
            targetChapter,
            targetRoot
        );
        ArchiveDecision moveDecision = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            targetPath,
            sourceRoot,
            targetRoot,
            _logger,
            sourceSnapshot,
            targetSnapshot,
            ownerChapterId: 1,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, moveDecision.Action);
        Assert.True(MutationGateTestSupport.Version([sourceRoot]) > sourceBefore);
        Assert.True(MutationGateTestSupport.Version([targetRoot]) > targetBefore);
        Assert.Equal(unrelatedBefore, MutationGateTestSupport.Version([unrelatedRoot]));

        string targetVictim = CreateFileUnderRoot(
            targetRoot,
            Path.Combine("Series", "StaleVictim.cbz"),
            "victim"u8.ToArray()
        );
        ArchiveDecision staleTargetRefusal = await ArchiveMutationBoundary.DeleteFileAsync(
            targetVictim,
            targetRoot,
            _logger,
            externalTargetSnapshot,
            ownerChapterId: 2,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, staleTargetRefusal.Action);
        Assert.True(externalTargetSnapshot.IsStale);
        Assert.True(File.Exists(targetVictim));

        // Restore back to the source root and assert both roots bump again.
        long sourceBeforeRestore = MutationGateTestSupport.Version([sourceRoot]);
        long targetBeforeRestore = MutationGateTestSupport.Version([targetRoot]);
        OriginalArchiveIndex restoreOriginalSnapshot = OriginalArchiveIndex.FromSingleChapter(
            sourceChapter,
            sourceRoot
        );
        OriginalArchiveIndex restoreMovedSnapshot = OriginalArchiveIndex.FromSingleChapter(
            targetChapter,
            targetRoot
        );
        ArchiveDecision restoreDecision =
            await ArchiveMutationBoundary.RestoreMovedOriginalFileAsync(
                fs,
                targetPath,
                sourcePath,
                targetRoot,
                sourceRoot,
                _logger,
                restoreOriginalSnapshot,
                restoreMovedSnapshot,
                ownerChapterId: 1,
                cancellationToken: TestContext.Current.CancellationToken
            );
        Assert.Equal(ArchiveMutationDecision.Proceed, restoreDecision.Action);
        Assert.True(MutationGateTestSupport.Version([sourceRoot]) > sourceBeforeRestore);
        Assert.True(MutationGateTestSupport.Version([targetRoot]) > targetBeforeRestore);
        Assert.False(File.Exists(targetPath));
        Assert.True(File.Exists(sourcePath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BoundaryPartialMutationAfterMarkStarting_StillAdvancesVersionAndReleasesGate()
    {
        string root = CreateLibraryRoot("protocol-partial");
        string sourcePath = CreateFileUnderRoot(
            root,
            Path.Combine("up", "PartialSource.cbz"),
            "source"u8.ToArray()
        );
        string targetPath = Path.Combine(root, "up", "PartialTarget.cbz");
        Chapter chapter = CreateVersionedChapter(root);
        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        long before = MutationGateTestSupport.Version([root]);

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveFileAsync(
            new MoveThenThrowFileSystem(new GenericFileSystem()),
            sourcePath,
            targetPath,
            root,
            _logger,
            snapshot,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(ArchiveMutationDecision.Preserve, decision.Action);
        Assert.True(MutationGateTestSupport.Version([root]) > before);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HeldLibraryGateBoundary_RefusesWrongRootBatchWithoutMutating()
    {
        string batchRoot = CreateLibraryRoot("protocol-batch-root");
        string otherRoot = CreateLibraryRoot("protocol-other-root");
        CreateFileUnderRoot(
            otherRoot,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        string victim = CreateFileUnderRoot(
            otherRoot,
            Path.Combine("Series", "Victim.cbz"),
            "victim"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(otherRoot, 1, "Series", "Original.cbz");
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [batchRoot],
            TestContext.Current.CancellationToken
        );

        ArchiveDecision decision = await ArchiveMutationBoundary
            .DeleteFileWithHeldLibraryGateAsync(
                held,
                victim,
                otherRoot,
                _logger,
                OriginalArchiveIndex.FromSingleChapter(chapter, otherRoot),
                ownerChapterId: 1,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("does not cover library root", decision.Reason);
        Assert.False(held.MutationStarted);
        Assert.True(File.Exists(victim));
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(batchRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(otherRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task BoundaryWithFreshLoader_SkipsPreGateEvaluationOfStalePassedSnapshot()
    {
        string root = CreateLibraryRoot("protocol-stale-loader");
        CreateFileUnderRoot(root, Path.Combine("Series", "Original.cbz"), "original"u8.ToArray());
        string sourcePath = CreateFileUnderRoot(
            root,
            Path.Combine("up", "LoaderSource.cbz"),
            "source"u8.ToArray()
        );
        string targetPath = Path.Combine(root, "up", "LoaderTarget.cbz");
        Chapter chapter = CreateVersionedChapter(root);
        OriginalArchiveIndex stalePassed = OriginalArchiveIndex.FromSingleChapter(chapter, root);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.False(stalePassed.IsStale);
        Assert.True(
            LibraryArchiveMutationGate.HasMutationVersionChanged(
                stalePassed.LibraryMutationVersions
            )
        );
        bool libraryGateHeldInLoader = false;
        int loaderCalls = 0;

        ArchiveDecision decision = await ArchiveMutationBoundary.MoveFileAsync(
            new GenericFileSystem(),
            sourcePath,
            targetPath,
            root,
            _logger,
            stalePassed,
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken,
            freshOriginalsLoader: _ =>
            {
                Interlocked.Increment(ref loaderCalls);
                libraryGateHeldInLoader = LibraryArchiveMutationGate.ReferencesFor(root) >= 1;
                return Task.FromResult(OriginalArchiveIndex.FromSingleChapter(chapter, root));
            }
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.Equal(1, loaderCalls);
        Assert.True(libraryGateHeldInLoader);
        Assert.True(stalePassed.IsStale);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithLibraryRoot_MarksVersionOnlyWhenWriteOccurs()
    {
        string root = CreateLibraryRoot("protocol-metadata");
        string path = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "archive"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root);
        long before = MutationGateTestSupport.Version([root]);

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("New Series", "Chapter 1", "1")));
        MetadataEnsureResult noOp = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: OriginalArchiveIndex.FromSingleChapter(chapter, root),
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: true,
            libraryRoots: [root]
        );
        Assert.Equal(MetadataEnsureStatus.AlreadyCorrect, noOp.Status);
        Assert.Equal(before, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));

        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        ConfigureWriteWithConfirmedReadback(path);
        MetadataEnsureResult updated = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: OriginalArchiveIndex.FromSingleChapter(chapter, root),
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: true,
            libraryRoots: [root]
        );
        Assert.Equal(MetadataEnsureStatus.Updated, updated.Status);
        Assert.True(MutationGateTestSupport.Version([root]) > before);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));

        long afterUpdate = MutationGateTestSupport.Version([root]);
        MetadataEnsureResult unversioned = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            _metadata,
            _logger,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: OriginalArchiveIndex.FromEntries([
                new OriginalArchiveEntry(chapter.Id, path),
            ]),
            ownerChapterId: chapter.Id,
            operationTargetsOwnOriginal: true,
            libraryRoots: [root]
        );
        Assert.Equal(MetadataEnsureStatus.Failed, unversioned.Status);
        Assert.Equal(afterUpdate, MutationGateTestSupport.Version([root]));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithHeldBatch_SharesHeldGateWithoutDeadlock()
    {
        string root = CreateLibraryRoot("protocol-metadata-held-batch");
        string path = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Ch1.cbz"),
            "archive"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(path)
            .Returns(Task.FromResult(new ExtractedMetadata("Old", "Chapter 1", "1")));
        ConfigureWriteWithConfirmedReadback(path);
        long before = MutationGateTestSupport.Version([root]);

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            TestContext.Current.CancellationToken
        );
        MetadataEnsureResult result = await ArchiveMutationBoundary
            .EnsureSeriesMetadataAsync(
                _metadata,
                _logger,
                path,
                "New Series",
                TestContext.Current.CancellationToken,
                protectedOriginals: OriginalArchiveIndex.FromSingleChapter(chapter, root),
                ownerChapterId: chapter.Id,
                operationTargetsOwnOriginal: true,
                libraryRoots: [root],
                heldLibraryMutationBatch: held
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(held.MutationStarted);
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
        Assert.Equal(before, MutationGateTestSupport.Version([root]));

        held.Dispose();
        Assert.True(held.MutationVersionPublished);
        Assert.True(MutationGateTestSupport.Version([root]) > before);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileWithHeldLibraryGateAsync_WithPreserveProtectedOriginalsOnVerifiedSuccess_LeavesSnapshotCurrent()
    {
        string root = CreateLibraryRoot("preserve-held-move");
        string original = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root, 1, "Series", "Original.cbz");
        OriginalArchiveIndex index = OriginalArchiveIndex
            .FromSingleChapter(chapter, root)
            .WithEntries([new OriginalArchiveEntry(1, original)]);
        string source = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Source.cbz"),
            "source"u8.ToArray()
        );
        string target = Path.Combine(root, "Series", "Target.cbz");
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            TestContext.Current.CancellationToken
        );

        ArchiveDecision decision = await ArchiveMutationBoundary
            .MoveFileWithHeldLibraryGateAsync(
                held,
                new GenericFileSystem(),
                source,
                target,
                root,
                _logger,
                index,
                ownerChapterId: 1,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken,
                invalidateProtectedOriginals: true,
                preserveProtectedOriginalsOnVerifiedSuccess: true
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.False(index.IsStale);
        Assert.Null(index.GetMutationStaleReason());
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.True(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MoveFileWithHeldLibraryGateAsync_DefaultInvalidatesProtectedOriginalsOnVerifiedSuccess()
    {
        string root = CreateLibraryRoot("invalidate-held-move");
        string original = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Original.cbz"),
            "original"u8.ToArray()
        );
        Chapter chapter = CreateVersionedChapter(root, 1, "Series", "Original.cbz");
        OriginalArchiveIndex index = OriginalArchiveIndex
            .FromSingleChapter(chapter, root)
            .WithEntries([new OriginalArchiveEntry(1, original)]);
        string source = CreateFileUnderRoot(
            root,
            Path.Combine("Series", "Source.cbz"),
            "source"u8.ToArray()
        );
        string target = Path.Combine(root, "Series", "Target.cbz");
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            TestContext.Current.CancellationToken
        );

        ArchiveDecision decision = await ArchiveMutationBoundary
            .MoveFileWithHeldLibraryGateAsync(
                held,
                new GenericFileSystem(),
                source,
                target,
                root,
                _logger,
                index,
                ownerChapterId: 1,
                operationTargetsOwnOriginal: false,
                cancellationToken: TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.True(index.IsStale);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_WithHeldLibraryBatch_PublishesWithoutDisposingBatchOrInvalidatingSnapshot()
    {
        string root = CreateLibraryRoot("publish-held");
        string staged = CreateFileUnderRoot(
            root,
            Path.Combine("up", "staged.cbz"),
            "new"u8.ToArray()
        );
        string destination = Path.Combine(root, "up", "final.cbz");
        OriginalArchiveEntry[] entries = [];
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [root]
        );
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [root],
            TestContext.Current.CancellationToken
        );
        var request = new ArchivePublishRequest(staged, destination, root, index, 1, (_, _) =>
            Task.FromResult(ArchivePublishTargetDecision.AdoptExisting())
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                new GenericFileSystem(),
                _logger,
                TestContext.Current.CancellationToken,
                heldLibraryBatch: held
            );

        Assert.True(result.IsSatisfied);
        Assert.Equal(UpscaledReconciliationStatus.Success, result.Status);
        Assert.Equal(destination, result.FinalPath);
        Assert.False(File.Exists(staged));
        Assert.True(File.Exists(destination));
        Assert.False(held.IsDisposed);
        Assert.True(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(1, LibraryArchiveMutationGate.ReferencesFor(root));
        Assert.True(held.MutationStarted);
        Assert.False(index.IsStale);
        Assert.Null(index.GetMutationStaleReason());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchiveAsync_WithHeldLibraryBatchNotCoveringRoot_RefusesWithoutMutation()
    {
        string root = CreateLibraryRoot("publish-held-uncovered");
        string otherRoot = CreateLibraryRoot("publish-held-other");
        string staged = CreateFileUnderRoot(
            root,
            Path.Combine("up", "staged.cbz"),
            "new"u8.ToArray()
        );
        string destination = Path.Combine(root, "up", "final.cbz");
        OriginalArchiveEntry[] entries = [];
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [root]
        );
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [otherRoot],
            TestContext.Current.CancellationToken
        );
        var request = new ArchivePublishRequest(staged, destination, root, index, 1, (_, _) =>
            Task.FromResult(ArchivePublishTargetDecision.AdoptExisting())
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                new GenericFileSystem(),
                _logger,
                TestContext.Current.CancellationToken,
                heldLibraryBatch: held
            );

        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("does not cover", result.Reason ?? string.Empty);
        Assert.True(File.Exists(staged));
        Assert.False(File.Exists(destination));
        Assert.False(held.IsDisposed);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    private Chapter CreateVersionedChapter(
        string root,
        int chapterId = 1,
        string title = "Series",
        string fileName = "Ch1.cbz"
    )
    {
        var library = new Library
        {
            Id = 1,
            Name = "VersionLib",
            NotUpscaledLibraryPath = root,
        };
        var manga = new Manga
        {
            Id = chapterId,
            PrimaryTitle = title,
            Library = library,
        };
        var chapter = new Chapter
        {
            Id = chapterId,
            FileName = fileName,
            RelativePath = Path.Combine(title, fileName),
            Manga = manga,
        };
        return chapter;
    }

    private string CreateFileUnderRoot(string root, string relativePath, byte[] bytes)
    {
        string path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void AssertSameVersionMap(
        IReadOnlyDictionary<string, long> expected,
        IReadOnlyDictionary<string, long> actual
    )
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (KeyValuePair<string, long> pair in expected)
        {
            Assert.True(
                actual.TryGetValue(pair.Key, out long value),
                $"Missing mutation version key '{pair.Key}'."
            );
            Assert.Equal(pair.Value, value);
        }
    }

    private void ConfigureWriteWithConfirmedReadback(string path)
    {
        ExtractedMetadata? written = null;
        _metadata
            .When(m => m.WriteComicInfoAsync(path, Arg.Any<ExtractedMetadata>()))
            .Do(call =>
            {
                written = call.Arg<ExtractedMetadata>();
                File.AppendAllText(path, "updated-metadata");
            });
        _metadata
            .ReadComicInfoAsync(path)
            .Returns(_ =>
                Task.FromResult(
                    written is null
                        ? default(ComicInfoReadResult)
                        : new ComicInfoReadResult(true, written)
                )
            );
    }

    private string CreateLibraryRoot(string name)
    {
        string root = Path.Combine(_tempDir, name);
        Directory.CreateDirectory(root);
        return root;
    }

    private string CreateFile(string relativePath, byte[] bytes)
    {
        string path = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static OriginalArchiveIndex CreateIndex(
        string root,
        params (int ChapterId, string Path)[] entries
    ) =>
        OriginalArchiveIndex.FromEntries(
            entries.Select(entry => new OriginalArchiveEntry(entry.ChapterId, entry.Path)),
            libraryRoots: [root]
        );

    private sealed class GateAcquiringMetadataService : IMetadataHandlingService
    {
        private ExtractedMetadata? _written;

        public bool WriteCalled { get; private set; }

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            Task.FromResult(new ExtractedMetadata("Old", "Chapter 5", "5"));

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            Task.FromResult(
                _written is null
                    ? default(ComicInfoReadResult)
                    : new ComicInfoReadResult(true, _written)
            );

        public async Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            WriteCalled = true;
            using IDisposable scope = await ChapterArchiveWriteGate.AcquireAsync(file);
            File.AppendAllText(file, "updated-metadata");
            _written = metadata;
        }

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            throw new NotSupportedException();

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
    }

    private sealed class BlockingMetadataService : IMetadataHandlingService
    {
        private readonly TaskCompletionSource _writeEntered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _releaseWrite = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private ExtractedMetadata? _written;
        private int _activeWrites;
        private int _maxActiveWrites;

        public Task WriteEntered => _writeEntered.Task;

        public int MaxActiveWrites => Volatile.Read(ref _maxActiveWrites);

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            Task.FromResult(new ExtractedMetadata("Old", "Chapter 5", "5"));

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            Task.FromResult(
                _written is null
                    ? default(ComicInfoReadResult)
                    : new ComicInfoReadResult(true, _written)
            );

        public async Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            int active = Interlocked.Increment(ref _activeWrites);
            int observed;
            while (active > (observed = Volatile.Read(ref _maxActiveWrites)))
            {
                if (Interlocked.CompareExchange(ref _maxActiveWrites, active, observed) == observed)
                {
                    break;
                }
            }

            _writeEntered.TrySetResult();
            try
            {
                await _releaseWrite.Task.WaitAsync(TimeSpan.FromSeconds(10));
                File.AppendAllText(file, "updated-metadata");
                _written = metadata;
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }

        public void Release() => _releaseWrite.TrySetResult();

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            throw new NotSupportedException();

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
    }

    private sealed class MoveThenThrowFileSystem(IFileSystem inner) : IFileSystem
    {
        public void Move(string sourceFileName, string destFileName) =>
            inner.Move(sourceFileName, destFileName);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            inner.Move(sourceFileName, destFileName, overwrite);
            throw new IOException("injected failure after moving");
        }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => inner.ApplyPermissions(path);

        public bool FileExists(string path) => inner.FileExists(path);
    }

    private sealed class SelectiveFailingFileSystem(
        IFileSystem inner,
        Func<string, string, bool> shouldFailMove
    ) : IFileSystem
    {
        public void Move(string sourceFileName, string destFileName) =>
            inner.Move(sourceFileName, destFileName);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (shouldFailMove(sourceFileName, destFileName))
            {
                throw new IOException("injected move failure");
            }

            inner.Move(sourceFileName, destFileName, overwrite);
        }

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => inner.ApplyPermissions(path);

        public bool FileExists(string path) => inner.FileExists(path);
    }
}
