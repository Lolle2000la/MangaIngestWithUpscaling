using System.IO.Compression;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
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
            TestContext.Current.CancellationToken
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
            TestContext.Current.CancellationToken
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
            TestContext.Current.CancellationToken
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
            TestContext.Current.CancellationToken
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
            TestContext.Current.CancellationToken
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
            TestContext.Current.CancellationToken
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
            TestContext.Current.CancellationToken
        );

        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains("no task", result.Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WhenProtectedIndexRefuses_PreservesArchiveAndDoesNotWrite()
    {
        byte[] bytes = "original-archive-bytes"u8.ToArray();
        string originalPath = CreateFile("protected/orig/Series/chapter.cbz", bytes);
        OriginalArchiveIndex index = CreateIndex((1, originalPath));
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
            operationTargetsOwnOriginal: false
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
            protectedOriginals: CreateIndex((1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: true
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
            TestContext.Current.CancellationToken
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
            TestContext.Current.CancellationToken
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
                    TestContext.Current.CancellationToken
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
        OriginalArchiveIndex index = CreateIndex((1, originalPath));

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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, outsideDecision.Action);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(outsideTarget));

        OriginalArchiveIndex staleIndex = CreateIndex((1, originalPath));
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
        OriginalArchiveIndex index = CreateIndex((1, originalPath));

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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
            ownerChapterId: 1,
            operationTargetsOwnOriginal: false,
            cancellationToken: TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, outsideDecision.Action);
        Assert.True(File.Exists(outsidePath));

        OriginalArchiveIndex stale = CreateIndex((1, originalPath));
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
            CreateIndex((1, originalPath)),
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
        OriginalArchiveIndex sourceIndex = CreateIndex((1, sourcePath), (2, otherSourcePath));
        OriginalArchiveIndex targetIndex = CreateIndex(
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
            (1, sourcePath),
            (1, ownCanonical),
            (2, otherOriginal)
        );
        OriginalArchiveIndex targetIndex = CreateIndex(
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
        OriginalArchiveIndex sourceIndex = CreateIndex((1, sourcePath));
        OriginalArchiveIndex targetIndex = CreateIndex((2, otherTarget));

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

        OriginalArchiveIndex sourceIndex = CreateIndex(sourceEntries);
        ArchiveDecision unowned = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            otherSourcePath,
            targetPath,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex,
            CreateIndex(targetEntries),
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
        OriginalArchiveIndex sourceIndex2 = CreateIndex(sourceEntries);
        ArchiveDecision existing = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            existingBytesTarget,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex2,
            CreateIndex(targetEntries),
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

        OriginalArchiveIndex sourceIndex3 = CreateIndex(sourceEntries);
        ArchiveDecision alias = await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
            fs,
            sourcePath,
            aliasTarget,
            sourceRoot,
            targetRoot,
            _logger,
            sourceIndex3,
            CreateIndex(targetEntries),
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
            CreateIndex(sourceEntries),
            CreateIndex(targetEntries),
            ownerChapterId: 1,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, outside.Action);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(outsideTarget));

        OriginalArchiveIndex staleSourceIndex = CreateIndex(sourceEntries);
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
            CreateIndex(targetEntries),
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
        OriginalArchiveIndex sourceIndex = CreateIndex((1, sourcePath));
        OriginalArchiveIndex targetIndex = CreateIndex(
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
        OriginalArchiveIndex oldIndex = CreateIndex((1, originalPath), (2, otherOldOriginal));
        OriginalArchiveIndex newIndex = CreateIndex(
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
        OriginalArchiveIndex oldIndex2 = CreateIndex((1, originalPath), (2, otherOldOriginal));
        OriginalArchiveIndex newIndex2 = CreateIndex(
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
        params (int ChapterId, string Path)[] entries
    ) =>
        OriginalArchiveIndex.FromEntries(
            entries.Select(entry => new OriginalArchiveEntry(entry.ChapterId, entry.Path))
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
