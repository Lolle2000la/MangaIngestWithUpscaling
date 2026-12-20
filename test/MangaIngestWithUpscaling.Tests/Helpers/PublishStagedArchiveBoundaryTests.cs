using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
/// Publish boundary storage-failure contract: a failure to create a durable staged/backup artifact
/// must never be reported as NeedsRecovery with the caller's transient staged path, and must leave
/// the existing destination untouched.
/// </summary>
public class PublishStagedArchiveBoundaryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("publish-boundary-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchive_WhenPreserveAndStageMoveFails_ReturnsRefusedWithStagedPathAndDurableDestination()
    {
        string stagedPath = Path.Combine(_root, "source.cbz");
        string destinationPath = Path.Combine(_root, "Chapter 1.cbz");
        byte[] stagedBytes = "new upscale bytes"u8.ToArray();
        byte[] destinationBytes = "existing destination bytes"u8.ToArray();
        await File.WriteAllBytesAsync(
            stagedPath,
            stagedBytes,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            destinationPath,
            destinationBytes,
            TestContext.Current.CancellationToken
        );

        var fileSystem = new FailingStagedMoveFileSystem();
        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            _root,
            OriginalArchiveIndex.FromEntries(
                Array.Empty<OriginalArchiveEntry>(),
                libraryRoots: [_root]
            ),
            OwnerChapterId: 1,
            (_, _) =>
                Task.FromResult(
                    ArchivePublishTargetDecision.PreserveAndStage("existing target unverified")
                )
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                fileSystem,
                Substitute.For<ILogger>(),
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Null(result.FinalPath);
        Assert.Equal(stagedPath, result.RecoveryPath);
        Assert.True(File.Exists(stagedPath));
        Assert.Equal(
            stagedBytes,
            await File.ReadAllBytesAsync(stagedPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            destinationBytes,
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
        Assert.Empty(Directory.GetFiles(_root, TempSiblingPath.StagedSafetyPrefix + "*"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PublishStagedArchive_WhenBackupMoveFails_ReturnsRefusedWithStagedPathAndNoDurableBackup()
    {
        string stagedPath = Path.Combine(_root, "source.cbz");
        string destinationPath = Path.Combine(_root, "Chapter 1.cbz");
        byte[] stagedBytes = "new upscale bytes"u8.ToArray();
        byte[] destinationBytes = "existing verified bytes"u8.ToArray();
        await File.WriteAllBytesAsync(
            stagedPath,
            stagedBytes,
            TestContext.Current.CancellationToken
        );
        await File.WriteAllBytesAsync(
            destinationPath,
            destinationBytes,
            TestContext.Current.CancellationToken
        );

        var fileSystem = new FailingStagedMoveFileSystem(TempSiblingPath.BackupSafetyPrefix);
        var request = new ArchivePublishRequest(
            stagedPath,
            destinationPath,
            _root,
            OriginalArchiveIndex.FromEntries(
                Array.Empty<OriginalArchiveEntry>(),
                libraryRoots: [_root]
            ),
            OwnerChapterId: 1,
            (_, _) => Task.FromResult(ArchivePublishTargetDecision.ReplaceVerifiedPrevious())
        );

        UpscaledFileReconciliationResult result =
            await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                request,
                fileSystem,
                Substitute.For<ILogger>(),
                TestContext.Current.CancellationToken
            );

        Assert.Equal(UpscaledReconciliationStatus.Refused, result.Status);
        Assert.Equal(stagedPath, result.RecoveryPath);
        Assert.True(File.Exists(stagedPath));
        Assert.Equal(
            destinationBytes,
            await File.ReadAllBytesAsync(destinationPath, TestContext.Current.CancellationToken)
        );
        Assert.Empty(Directory.GetFiles(_root, TempSiblingPath.BackupSafetyPrefix + "*"));
    }

    /// <summary>Delegates to the real filesystem but fails moves targeting a chosen sibling prefix.</summary>
    private sealed class FailingStagedMoveFileSystem(string? failPrefix = null) : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();
        private readonly string _prefix = failPrefix ?? TempSiblingPath.StagedSafetyPrefix;

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (Path.GetFileName(destFileName).StartsWith(_prefix, StringComparison.Ordinal))
            {
                throw new IOException(
                    $"simulated move failure to {Path.GetFileName(destFileName)}"
                );
            }

            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public bool FileExists(string path) => _inner.FileExists(path);
    }
}
