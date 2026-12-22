using System.Diagnostics;
using System.Text;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

internal static class JournalCacheTestCollection
{
    public const string Name = "Chapter merge journal cache";
}

[Collection(JournalCacheTestCollection.Name)]
public class ChapterMergeJournalTests : IDisposable
{
    private readonly string _root;
    private readonly string _seriesDir;

    public ChapterMergeJournalTests()
    {
        _root = Directory.CreateTempSubdirectory("merge-journal-").FullName;
        _seriesDir = Path.Combine(_root, "Series");
        Directory.CreateDirectory(_seriesDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private string TargetPath => Path.Combine(_seriesDir, "Chapter 1.cbz");

    private static ChapterMergeRecoveryMutationGuard CreateTestGuard() =>
        new(
            (requiredRoots, _) =>
                Task.FromResult(OriginalArchiveIndex.FromEntries([], libraryRoots: requiredRoots)),
            heldBatch: null
        );

    private ChapterMergeRecoveryMutationGuard CreatePreExistingTargetGuard()
    {
        string partPath = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        return new ChapterMergeRecoveryMutationGuard(
            (requiredRoots, _) =>
                Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [
                            new OriginalArchiveEntry(1, TargetPath),
                            new OriginalArchiveEntry(11, partPath),
                        ],
                        libraryRoots: requiredRoots
                    )
                ),
            heldBatch: null,
            targetRowLoader: (chapterId, _) =>
                Task.FromResult<ChapterMergeTargetRowIdentity?>(
                    chapterId == 1
                        ? new ChapterMergeTargetRowIdentity(
                            1,
                            2,
                            1,
                            Path.GetRelativePath(_root, TargetPath),
                            HasTargetEvidence: true,
                            FileName: "Chapter 1.cbz",
                            MergedOriginalParts:
                            [
                                new OriginalChapterPart
                                {
                                    FileName = "Chapter 1.cbz",
                                    ChapterNumber = "1",
                                    OriginalRelativePath = "Series/Chapter 1.cbz",
                                    OriginalChapterId = 1,
                                    StartPageIndex = 0,
                                    EndPageIndex = 1,
                                },
                                new OriginalChapterPart
                                {
                                    FileName = "Chapter 1.1.cbz",
                                    ChapterNumber = "1.1",
                                    OriginalRelativePath = "Series/Chapter 1.1.cbz",
                                    OriginalChapterId = 11,
                                    StartPageIndex = 0,
                                    EndPageIndex = 1,
                                },
                            ]
                        )
                        : null
                )
        );
    }

    private string WriteContent(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return Hash(content);
    }

    private static string Hash(string content) =>
        ContentHash.ComputeSha256Hex(Encoding.UTF8.GetBytes(content));

    private static ChapterMergeJournalConsumedFile Consumed(
        string path,
        string? hash,
        string role = "OriginalPart"
    ) =>
        new()
        {
            FullPath = path,
            RelativePath = Path.GetFileName(path),
            ContentHash = hash,
            ChapterId = 1,
            IsUpscaled = false,
            Role = role,
        };

    private ChapterMergeJournalRecord Record(
        string operationId,
        string targetPath,
        bool targetPreExisted,
        string? preHash,
        string? postHash,
        string? backupPath = null,
        string? stagingPath = null,
        IReadOnlyList<ChapterMergeJournalConsumedFile>? consumed = null
    ) =>
        new()
        {
            OperationId = operationId,
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = 1,
            MangaId = 2,
            TargetChapterId = targetPreExisted ? 1 : null,
            LibraryRoot = _root,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.GetRelativePath(_root, targetPath),
            TargetPreExisted = targetPreExisted,
            BackupPath = backupPath,
            StagingTempPath = stagingPath,
            TargetPreHash = preHash,
            TargetPostHash = postHash,
            ExpectedPageCount = 2,
            ExpectedPageNames = ["0000.jpg", "0001.jpg"],
            ResultingOriginalParts = targetPreExisted
                ?
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 1.cbz",
                        ChapterNumber = "1",
                        Metadata = new ExtractedMetadata("Series", "Chapter 1", "1"),
                        PageNames = ["001.jpg", "002.jpg"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                        OriginalRelativePath = "Series/Chapter 1.cbz",
                        OriginalChapterId = 1,
                        ContentHash = preHash ?? "target-pre-hash",
                        OperationId = operationId,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 1.1.cbz",
                        ChapterNumber = "1.1",
                        Metadata = new ExtractedMetadata("Series", "Chapter 1.1", "1.1"),
                        PageNames = ["001.jpg", "002.jpg"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                        OriginalRelativePath = "Series/Chapter 1.1.cbz",
                        OriginalChapterId = 11,
                        ContentHash = "source-hash",
                        OperationId = operationId,
                    },
                ]
                :
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 1.1.cbz",
                        ChapterNumber = "1.1",
                        Metadata = new ExtractedMetadata("Series", "Chapter 1.1", "1.1"),
                        PageNames = ["001.jpg", "002.jpg"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                        OriginalRelativePath = "Series/Chapter 1.1.cbz",
                        OriginalChapterId = 11,
                        ContentHash = "source-hash",
                        OperationId = operationId,
                    },
                ],
            ConsumedFiles = consumed?.ToList() ?? [],
            Phase = ChapterMergeJournalPhase.Published,
        };

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteReadUpdatePhase_IsAtomicAndRoundTrips()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string journalPath = ChapterMergeJournal.GetJournalPath(TargetPath, "op-roundtrip");
        ChapterMergeJournalRecord record = Record(
            "op-roundtrip",
            TargetPath,
            targetPreExisted: true,
            preHash: Hash("old"),
            postHash: Hash("new")
        );

        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        Assert.True(File.Exists(journalPath));
        Assert.EndsWith(
            ".miwu-merge-journal-op-roundtrip.json",
            journalPath,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain(Directory.EnumerateFiles(_seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Assert.True(TempSiblingPath.IsMergeJournalName(Path.GetFileName(journalPath)));
        Assert.Contains(journalPath, ChapterMergeJournal.EnumerateJournalFiles(_root));

        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.NotNull(read.Record);
        Assert.Equal("op-roundtrip", read.Record!.OperationId);
        Assert.Equal(TargetPath, read.Record.TargetFullPath);
        Assert.Equal(record.TargetPreHash, read.Record.TargetPreHash);
        Assert.Equal(record.TargetPostHash, read.Record.TargetPostHash);
        Assert.Equal(2, read.Record.ResultingOriginalParts!.Count);
        Assert.Equal("op-roundtrip", read.Record.ResultingOriginalParts![0].OperationId);
        Assert.Equal(
            "Series/Chapter 1.1.cbz",
            read.Record.ResultingOriginalParts![1].OriginalRelativePath
        );

        await ChapterMergeJournal.UpdatePhaseAsync(
            journalPath,
            ChapterMergeJournalPhase.DbCommitted,
            error: null,
            mutate: r => r.ExpectedPageCount = 42,
            cancellationToken: ct
        );

        ChapterMergeJournalReadResult updated = await ChapterMergeJournal.ReadAsync(
            journalPath,
            ct
        );
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, updated.Status);
        Assert.Equal(ChapterMergeJournalPhase.DbCommitted, updated.Record!.Phase);
        Assert.Equal(42, updated.Record.ExpectedPageCount);

        ChapterMergeJournal.Delete(journalPath);
        Assert.Equal(
            ChapterMergeJournalReadStatus.Missing,
            (await ChapterMergeJournal.ReadAsync(journalPath, ct)).Status
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommit_RestoresBackupDeletesStagingAndPreservesConsumed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op1.cbz");
        string stagingPath = TempSiblingPath.For(TargetPath, "merge");
        string consumedPath = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        string oldHash = WriteContent(backupPath, "old-merged");
        WriteContent(stagingPath, "half-built");
        string consumedHash = WriteContent(consumedPath, "part-one");
        string journalPath = ChapterMergeJournal.GetJournalPath(TargetPath, "op1");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op1",
                TargetPath,
                targetPreExisted: true,
                preHash: oldHash,
                postHash: Hash("new-merged"),
                backupPath: backupPath,
                stagingPath: stagingPath,
                consumed: [Consumed(consumedPath, consumedHash)]
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: CreatePreExistingTargetGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, result.Outcome);
        Assert.False(result.DbCommitted);
        Assert.Equal("old-merged", File.ReadAllText(TargetPath));
        Assert.False(File.Exists(backupPath));
        Assert.False(File.Exists(stagingPath));
        Assert.True(File.Exists(consumedPath));
        Assert.False(File.Exists(journalPath));
        Assert.Equal(oldHash, Hash(File.ReadAllText(TargetPath)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommit_RemovesOwnPublishedTargetAndRestoresBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string targetPath = TargetPath;
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op2.cbz");
        WriteContent(targetPath, "new-merged");
        string oldHash = WriteContent(backupPath, "old-merged");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "op2");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op2",
                targetPath,
                targetPreExisted: true,
                preHash: oldHash,
                postHash: Hash("new-merged"),
                backupPath: backupPath
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: CreatePreExistingTargetGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, result.Outcome);
        Assert.Equal("old-merged", File.ReadAllText(targetPath));
        Assert.False(File.Exists(backupPath));
        Assert.False(File.Exists(journalPath));
        Assert.Contains(result.Actions, action =>
            action.Kind == ChapterMergeRecoveryActionKind.RestoreBackupToTarget
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommit_ForNewTarget_DeletesPublishedTargetOnlyWhenHashMatches()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string targetPath = TargetPath;
        string stagingPath = TempSiblingPath.For(TargetPath, "merge");
        string consumedPath = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        WriteContent(targetPath, "new-merged");
        WriteContent(stagingPath, "temp");
        string consumedHash = WriteContent(consumedPath, "part");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "op3");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op3",
                targetPath,
                targetPreExisted: false,
                preHash: null,
                postHash: Hash("new-merged"),
                stagingPath: stagingPath,
                consumed: [Consumed(consumedPath, consumedHash)]
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: CreateTestGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, result.Outcome);
        Assert.False(File.Exists(targetPath));
        Assert.False(File.Exists(stagingPath));
        Assert.True(File.Exists(consumedPath));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommit_CleansRecordedCreatedEmptyDirectoriesAfterDeletingTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string createdSeriesDir = Path.Combine(_root, "New Series");
        string nestedDir = Path.Combine(createdSeriesDir, "Nested");
        Directory.CreateDirectory(nestedDir);
        string targetPath = Path.Combine(nestedDir, "Chapter 1.cbz");
        WriteContent(targetPath, "new-merged");
        string nonEmptyDir = Path.Combine(_root, "NonEmpty");
        Directory.CreateDirectory(nonEmptyDir);
        string keptPath = Path.Combine(nonEmptyDir, "keep.txt");
        File.WriteAllText(keptPath, "keep");
        string preExistingDir = Path.Combine(_root, "PreExistingEmpty");
        Directory.CreateDirectory(preExistingDir);
        // Track a missing child under the pre-existing empty directory through the real helper:
        // only the missing child is recorded, never its pre-existing parent.
        string createdUnderPreExisting = Path.Combine(preExistingDir, "Created Child");
        var trackedUnderPreExisting = new List<string>();
        ChapterMergeStagingDirectories.CreateDirectoryTracked(
            createdUnderPreExisting,
            trackedUnderPreExisting,
            [_root]
        );
        Assert.Equal(
            [Path.GetFullPath(createdUnderPreExisting)],
            trackedUnderPreExisting.Select(Path.GetFullPath).ToArray()
        );
        string outsideDir = Directory.CreateTempSubdirectory("merge-journal-outside-").FullName;
        string outsideName = Path.GetFileName(outsideDir);
        string? symlinkPath = null;
        string symlinkTarget = Path.Combine(_root, "SymlinkTarget");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(symlinkTarget);
            symlinkPath = Path.Combine(_root, "SymlinkDir");
            Directory.CreateSymbolicLink(symlinkPath, symlinkTarget);
        }

        try
        {
            string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "opcreateddirs");
            ChapterMergeJournalRecord record = Record(
                "opcreateddirs",
                targetPath,
                targetPreExisted: false,
                preHash: null,
                postHash: Hash("new-merged")
            );
            var recordedDirectories = new List<string>
            {
                _root,
                Path.GetDirectoryName(_root)!,
                createdSeriesDir,
                nestedDir,
                nonEmptyDir,
                createdUnderPreExisting,
                outsideDir,
                Path.Combine(_root, "..", outsideName),
                string.Empty,
                "relative-created-dir",
                Path.Combine(_root, "invalid\0path"),
            };
            if (symlinkPath is not null)
            {
                recordedDirectories.Add(symlinkPath);
            }

            record.CreatedDirectories = recordedDirectories;
            await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

            ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
                journalPath,
                (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
                cancellationToken: ct,
                mutationGuard: CreateTestGuard()
            );

            Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, result.Outcome);
            Assert.False(File.Exists(targetPath));
            Assert.False(Directory.Exists(nestedDir));
            Assert.False(Directory.Exists(createdSeriesDir));
            Assert.True(Directory.Exists(nonEmptyDir));
            Assert.Equal("keep", await File.ReadAllTextAsync(keptPath, ct));
            // The child was recorded and removed; its pre-existing parent was never recorded and
            // therefore survives because the parent directory itself is preserved.
            Assert.False(Directory.Exists(createdUnderPreExisting));
            Assert.True(Directory.Exists(preExistingDir));
            Assert.True(Directory.Exists(outsideDir));
            Assert.True(Directory.Exists(_root));
            Assert.True(Directory.Exists(Path.GetDirectoryName(_root)!));
            Assert.True(Directory.Exists(_seriesDir));
            if (symlinkPath is not null)
            {
                Assert.True(new DirectoryInfo(symlinkPath).LinkTarget is not null);
                Assert.True(Directory.Exists(symlinkPath));
                Assert.True(Directory.Exists(symlinkTarget));
            }

            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            if (Directory.Exists(outsideDir))
            {
                Directory.Delete(outsideDir, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadAsync_Schema2MergeJournalWithoutCreatedDirectories_RollsBackSafely()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string legacyDir = Path.Combine(_root, "Legacy Series");
        Directory.CreateDirectory(legacyDir);
        // An empty directory the old journal never recorded must not be removed by inference.
        string unknownEmptyDir = Path.Combine(legacyDir, "Unknown Empty");
        Directory.CreateDirectory(unknownEmptyDir);
        string targetPath = Path.Combine(legacyDir, "Chapter 1.cbz");
        string targetHash = WriteContent(targetPath, "published-legacy");
        string preExistingDir = Path.Combine(_root, "PreExisting");
        Directory.CreateDirectory(preExistingDir);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "schema2legacy");
        string json = $$"""
            {
              "SchemaVersion": 2,
              "OperationId": "schema2legacy",
              "Kind": "Merge",
              "LibraryId": 1,
              "MangaId": 2,
              "LibraryRoot": "{{_root.Replace("\\", "\\\\")}}",
              "TargetFullPath": "{{targetPath.Replace("\\", "\\\\")}}",
              "TargetRelativePath": "{{Path.GetRelativePath(_root, targetPath).Replace(
                "\\",
                "\\\\"
            )}}",
              "TargetPreExisted": false,
              "TargetPostHash": "{{targetHash}}",
              "ExpectedPageCount": 2,
              "ExpectedPageNames": ["0000.jpg", "0001.jpg"],
              "Phase": "Published"
            }
            """;
        await File.WriteAllTextAsync(journalPath, json, ct);

        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);

        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.NotNull(read.Record);
        Assert.Null(read.Record!.CreatedDirectories);

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: CreateTestGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, result.Outcome);
        Assert.False(File.Exists(targetPath));
        Assert.False(File.Exists(journalPath));
        // An old journal without CreatedDirectories must be a cleanup no-op: no heuristic removal
        // of the now-empty directory that held the target/journal or of an unrelated empty
        // sibling directory, and pre-existing dirs stay.
        Assert.True(Directory.Exists(legacyDir));
        Assert.True(Directory.Exists(unknownEmptyDir));
        Assert.True(Directory.Exists(preExistingDir));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_CrashAfterTargetDeletedBeforeJournalRemoval_RetryRemovesJournalAndCreatedDirectories()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string createdParent = Path.Combine(_root, "Created Series");
        string createdDir = Path.Combine(createdParent, "Nested");
        Directory.CreateDirectory(createdDir);
        string targetPath = Path.Combine(createdDir, "Chapter 1.cbz");
        string targetHash = WriteContent(targetPath, "new-merged");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "deletedtarget");
        ChapterMergeJournalRecord record = Record(
            "deletedtarget",
            targetPath,
            targetPreExisted: false,
            preHash: null,
            postHash: targetHash
        );
        record.CreatedDirectories = [createdParent, createdDir];
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        using (
            ChapterMergeJournal.BeginJournalMutationBeforeFilesystemChangeHookForTest(() =>
                throw new IOException("injected crash before journal removal")
            )
        )
        {
            ChapterMergeRecoveryResult first = await ChapterMergeJournalRecovery.RecoverAsync(
                journalPath,
                (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
                cancellationToken: ct,
                mutationGuard: CreateTestGuard()
            );

            Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, first.Outcome);
        }

        Assert.False(File.Exists(targetPath));
        Assert.True(File.Exists(journalPath));
        Assert.True(Directory.Exists(createdDir));
        Assert.True(Directory.Exists(createdParent));

        ChapterMergeRecoveryResult second = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: CreateTestGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, second.Outcome);
        Assert.False(File.Exists(journalPath));
        Assert.False(Directory.Exists(createdDir));
        Assert.False(Directory.Exists(createdParent));
        Assert.True(Directory.Exists(_root));
    }

    [Theory]
    [InlineData("aacreator", "zzsibling")]
    [InlineData("zzcreator", "aasibling")]
    [Trait("Category", "Unit")]
    public async Task RecoverRootsAsync_SiblingJournalsSharingCreatedDirectory_CleanDirectoryAfterAllRollBack(
        string creatorOperationId,
        string siblingOperationId
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string createdParent = Path.Combine(_root, "Shared Series");
        string createdDir = Path.Combine(createdParent, "Nested");
        Directory.CreateDirectory(createdDir);
        string preExistingDir = Path.Combine(_root, "PreExisting");
        Directory.CreateDirectory(preExistingDir);
        string creatorTarget = Path.Combine(createdDir, "Chapter 1.cbz");
        string siblingTarget = Path.Combine(createdDir, "Chapter 2.cbz");
        string creatorHash = WriteContent(creatorTarget, "creator-target");
        string siblingHash = WriteContent(siblingTarget, "sibling-target");
        string creatorJournal = ChapterMergeJournal.GetJournalPath(
            creatorTarget,
            creatorOperationId
        );
        string siblingJournal = ChapterMergeJournal.GetJournalPath(
            siblingTarget,
            siblingOperationId
        );

        ChapterMergeJournalRecord creatorRecord = Record(
            creatorOperationId,
            creatorTarget,
            targetPreExisted: false,
            preHash: null,
            postHash: creatorHash
        );
        creatorRecord.CreatedDirectories = [createdParent, createdDir];
        ChapterMergeJournalRecord siblingRecord = Record(
            siblingOperationId,
            siblingTarget,
            targetPreExisted: false,
            preHash: null,
            postHash: siblingHash
        );
        // The sibling is an old-schema style record without CreatedDirectories. Only the
        // batch-wide second pass after every journal recovers can reclaim the shared directory,
        // whichever journal is processed first (the two InlineData cases pin both orders).
        Assert.Null(siblingRecord.CreatedDirectories);
        await ChapterMergeJournal.WriteAsync(creatorJournal, creatorRecord, ct);
        await ChapterMergeJournal.WriteAsync(siblingJournal, siblingRecord, ct);

        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverRootsAsync(
                [_root],
                (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
                heldBatch: null,
                NullLogger.Instance,
                ct,
                mutationGuard: CreateTestGuard()
            );

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.Equal(2, summary.Results.Count);
        Assert.All(summary.Results, recovery =>
            Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, recovery.Outcome)
        );
        Assert.False(File.Exists(creatorTarget));
        Assert.False(File.Exists(siblingTarget));
        Assert.False(File.Exists(creatorJournal));
        Assert.False(File.Exists(siblingJournal));
        Assert.False(Directory.Exists(createdDir));
        Assert.False(Directory.Exists(createdParent));
        Assert.True(Directory.Exists(preExistingDir));
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_CrossRunCreatorThenOldSibling_LeavesSharedCreatedDirectoryRetained_DocumentedResidual()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string createdParent = Path.Combine(_root, "Cross Run Shared Series");
        string createdDir = Path.Combine(createdParent, "Nested");
        Directory.CreateDirectory(createdDir);
        string preExistingDir = Path.Combine(_root, "PreExisting");
        Directory.CreateDirectory(preExistingDir);
        string creatorTarget = Path.Combine(createdDir, "Chapter 1.cbz");
        string siblingTarget = Path.Combine(createdDir, "Chapter 2.cbz");
        string creatorHash = WriteContent(creatorTarget, "creator-target");
        string siblingHash = WriteContent(siblingTarget, "sibling-target");
        string creatorJournal = ChapterMergeJournal.GetJournalPath(creatorTarget, "creator");
        string siblingJournal = ChapterMergeJournal.GetJournalPath(siblingTarget, "sibling");

        ChapterMergeJournalRecord creatorRecord = Record(
            "creator",
            creatorTarget,
            targetPreExisted: false,
            preHash: null,
            postHash: creatorHash
        );
        creatorRecord.CreatedDirectories = [createdParent, createdDir];
        ChapterMergeJournalRecord siblingRecord = Record(
            "sibling",
            siblingTarget,
            targetPreExisted: false,
            preHash: null,
            postHash: siblingHash
        );
        Assert.Null(siblingRecord.CreatedDirectories);
        await ChapterMergeJournal.WriteAsync(creatorJournal, creatorRecord, ct);
        await ChapterMergeJournal.WriteAsync(siblingJournal, siblingRecord, ct);

        // First run recovers only the creator journal while the sibling journal and target are
        // still in the shared created directory, so the directory is non-empty and retained.
        ChapterMergeRecoveryResult creatorResult = await ChapterMergeJournalRecovery.RecoverAsync(
            creatorJournal,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: CreateTestGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, creatorResult.Outcome);
        Assert.False(File.Exists(creatorJournal));
        Assert.False(File.Exists(creatorTarget));
        Assert.True(File.Exists(siblingJournal));
        Assert.True(File.Exists(siblingTarget));
        Assert.True(Directory.Exists(createdDir));
        Assert.True(Directory.Exists(createdParent));

        // A later run recovers the old sibling journal alone. It has no CreatedDirectories and the
        // creator's recorded directories were deleted with its journal, so the now-empty shared
        // directory is retained. This is the documented cross-run residual leak: fixing it would
        // require retaining/replaying journal directory records across separate recovery runs.
        ChapterMergeRecoveryResult siblingResult = await ChapterMergeJournalRecovery.RecoverAsync(
            siblingJournal,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: CreateTestGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, siblingResult.Outcome);
        Assert.False(File.Exists(siblingJournal));
        Assert.False(File.Exists(siblingTarget));
        Assert.True(Directory.Exists(createdDir));
        Assert.True(Directory.Exists(createdParent));
        Assert.True(Directory.Exists(preExistingDir));
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommit_WhenTargetChanged_ReportsNeedsAttentionAndTouchesNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string targetPath = TargetPath;
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op4.cbz");
        string stagingPath = TempSiblingPath.For(TargetPath, "merge");
        string consumedPath = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        WriteContent(targetPath, "operator-replaced");
        File.WriteAllText(Path.Combine(_seriesDir, "keep.txt"), "keep");
        string oldHash = WriteContent(backupPath, "old-merged");
        WriteContent(stagingPath, "temp");
        string consumedHash = WriteContent(consumedPath, "part");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "op4");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op4",
                targetPath,
                targetPreExisted: true,
                preHash: oldHash,
                postHash: Hash("new-merged"),
                backupPath: backupPath,
                stagingPath: stagingPath,
                consumed: [Consumed(consumedPath, consumedHash)]
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.Equal("operator-replaced", File.ReadAllText(targetPath));
        Assert.True(File.Exists(backupPath));
        Assert.True(File.Exists(stagingPath));
        Assert.True(File.Exists(consumedPath));
        Assert.True(File.Exists(journalPath));
        Assert.Contains("matches neither", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_AfterCommit_DeletesVerifiedConsumedBackupAndStaging()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string targetPath = TargetPath;
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op5.cbz");
        string stagingPath = TempSiblingPath.For(TargetPath, "merge");
        string consumedPath = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        string missingConsumedPath = Path.Combine(_seriesDir, "Chapter 1.2.cbz");
        string postHash = WriteContent(targetPath, "new-merged");
        WriteContent(backupPath, "old-merged");
        WriteContent(stagingPath, "temp");
        string consumedHash = WriteContent(consumedPath, "part-one");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "op5");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op5",
                targetPath,
                targetPreExisted: true,
                preHash: Hash("old-merged"),
                postHash: postHash,
                backupPath: backupPath,
                stagingPath: stagingPath,
                consumed:
                [
                    Consumed(consumedPath, consumedHash),
                    Consumed(missingConsumedPath, Hash("part-two")),
                ]
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            mutationGuard: CreateTestGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.Equal("new-merged", File.ReadAllText(targetPath));
        Assert.False(File.Exists(consumedPath));
        Assert.False(File.Exists(backupPath));
        Assert.False(File.Exists(stagingPath));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_AfterCommit_LeavesChangedConsumedFileAndJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string targetPath = TargetPath;
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op6.cbz");
        string verifiedConsumed = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        string changedConsumed = Path.Combine(_seriesDir, "Chapter 1.2.cbz");
        string postHash = WriteContent(targetPath, "new-merged");
        WriteContent(backupPath, "old-merged");
        string verifiedHash = WriteContent(verifiedConsumed, "part-one");
        WriteContent(changedConsumed, "changed-later");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "op6");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op6",
                targetPath,
                targetPreExisted: true,
                preHash: Hash("old-merged"),
                postHash: postHash,
                backupPath: backupPath,
                consumed:
                [
                    Consumed(verifiedConsumed, verifiedHash),
                    Consumed(changedConsumed, Hash("part-two-original")),
                ]
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            mutationGuard: CreateTestGuard()
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.False(File.Exists(verifiedConsumed));
        Assert.True(File.Exists(changedConsumed));
        Assert.Equal("changed-later", File.ReadAllText(changedConsumed));
        Assert.True(File.Exists(journalPath));
        Assert.Contains("changed or has no recorded hash", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverAsync_AfterCommit_TargetMissingOrMismatched_ReportsNeedsAttentionWithoutRestoringBackup(
        bool targetExists
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string targetPath = TargetPath;
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op7.cbz");
        string consumedPath = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        if (targetExists)
        {
            WriteContent(targetPath, "unexpected-after-commit");
        }

        WriteContent(backupPath, "old-merged");
        string consumedHash = WriteContent(consumedPath, "part-one");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "op7");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op7",
                targetPath,
                targetPreExisted: true,
                preHash: Hash("old-merged"),
                postHash: Hash("new-merged"),
                backupPath: backupPath,
                consumed: [Consumed(consumedPath, consumedHash)]
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.True(File.Exists(backupPath));
        Assert.True(File.Exists(consumedPath));
        Assert.True(File.Exists(journalPath));
        Assert.False(File.Exists(targetPath) && targetExists == false);
        if (targetExists)
        {
            Assert.Equal("unexpected-after-commit", File.ReadAllText(targetPath));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_MalformedOrForeignJournal_IsReportedAndLeftUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string malformedPath = ChapterMergeJournal.GetJournalPath(TargetPath, "malformed");
        const string malformedJson = "{ this is not json";
        await File.WriteAllTextAsync(malformedPath, malformedJson, ct);

        ChapterMergeRecoveryResult malformed = await ChapterMergeJournalRecovery.RecoverAsync(
            malformedPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, malformed.Outcome);
        Assert.Equal(ChapterMergeJournalReadStatus.Malformed, malformed.JournalRead.Status);
        Assert.Equal(malformedJson, await File.ReadAllTextAsync(malformedPath, ct));

        string foreignPath = ChapterMergeJournal.GetJournalPath(TargetPath, "foreign");
        string foreignJson = $$"""
            {
              "SchemaVersion": 99,
              "OperationId": "foreign",
              "Kind": "Merge",
              "LibraryRoot": "{{_root.Replace("\\", "\\\\")}}",
              "TargetFullPath": "{{TargetPath.Replace("\\", "\\\\")}}",
              "Phase": "Published"
            }
            """;
        await File.WriteAllTextAsync(foreignPath, foreignJson, ct);

        ChapterMergeRecoveryResult foreign = await ChapterMergeJournalRecovery.RecoverAsync(
            foreignPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, foreign.Outcome);
        Assert.Equal(ChapterMergeJournalReadStatus.Foreign, foreign.JournalRead.Status);
        Assert.Equal(foreignJson, await File.ReadAllTextAsync(foreignPath, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_JournalPathsOutsideRoot_IsTreatedAsForeignAndUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string journalPath = ChapterMergeJournal.GetJournalPath(TargetPath, "outside");
        string outsidePath = Path.Combine(
            Path.GetTempPath(),
            "outside-" + Guid.NewGuid().ToString("N")
        );
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "outside",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _root,
                TargetFullPath = outsidePath,
                TargetPreExisted = false,
                TargetPostHash = Hash("new"),
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeJournalReadStatus.Foreign, result.JournalRead.Status);
        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.True(File.Exists(journalPath));
        Assert.False(File.Exists(outsidePath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void JournalNames_AreDurableSafetyArtifacts_NeverSweptOrTreatedAsReplacements()
    {
        string journalPath = Path.Combine(
            _seriesDir,
            TempSiblingPath.MergeJournalFileName("oldop")
        );
        string quarantinePath = Path.Combine(_seriesDir, ".miwu-quarantine-old.bin");
        string staleProbe = Path.Combine(_seriesDir, ".miwu-root-alias-probe-old.tmp");
        string staleTemp = Path.Combine(_seriesDir, ".Chapter 1.splits.abc.cbz.tmp");
        File.WriteAllText(journalPath, "journal");
        File.WriteAllText(quarantinePath, "quarantine");
        File.WriteAllText(staleProbe, "probe");
        File.WriteAllText(staleTemp, "temp");
        DateTime old = DateTime.UtcNow.AddDays(-10);
        File.SetLastWriteTimeUtc(journalPath, old);
        File.SetLastWriteTimeUtc(quarantinePath, old);
        File.SetLastWriteTimeUtc(staleProbe, old);
        File.SetLastWriteTimeUtc(staleTemp, old);

        string journalName = Path.GetFileName(journalPath);
        Assert.True(TempSiblingPath.IsMergeJournalName(journalName));
        Assert.False(TempSiblingPath.IsReplacementName(journalName));
        Assert.True(TempSiblingPath.IsQuarantineSafetyName(Path.GetFileName(quarantinePath)));
        Assert.True(TempSiblingPath.ContainsSafetyArtifact(_seriesDir));

        TempSiblingPath.DeleteStaleSiblings(_seriesDir, NullLogger.Instance, TimeSpan.FromHours(1));

        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(quarantinePath));
        Assert.False(File.Exists(staleProbe));
        Assert.False(File.Exists(staleTemp));

        File.WriteAllText(staleProbe, "probe");
        File.SetLastWriteTimeUtc(staleProbe, old);
        TempSiblingPath.SweepStaleRootAliasProbes(
            _seriesDir,
            NullLogger.Instance,
            TimeSpan.FromHours(1)
        );
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(quarantinePath));
        Assert.False(File.Exists(staleProbe));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_CommittedForwardCleanupWithoutMutationGuard_RefusesAndPreservesBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string postHash = WriteContent(TargetPath, "new-merged");
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op8.cbz");
        WriteContent(backupPath, "old-merged");
        string journalPath = ChapterMergeJournal.GetJournalPath(TargetPath, "op8");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op8",
                TargetPath,
                targetPreExisted: true,
                preHash: Hash("old-merged"),
                postHash: postHash,
                backupPath: backupPath
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.Contains("no recovery mutation guard", result.Reason, StringComparison.Ordinal);
        Assert.True(File.Exists(backupPath));
        Assert.Equal("old-merged", File.ReadAllText(backupPath));
        Assert.True(File.Exists(TargetPath));
        Assert.True(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommitRollbackWithoutMutationGuard_RefusesDestructiveActionsAndPreservesFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        WriteContent(TargetPath, "new-merged");
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op9.cbz");
        WriteContent(backupPath, "old-merged");
        string journalPath = ChapterMergeJournal.GetJournalPath(TargetPath, "op9");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "op9",
                TargetPath,
                targetPreExisted: true,
                preHash: Hash("old-merged"),
                postHash: Hash("new-merged"),
                backupPath: backupPath
            ),
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.Contains("no recovery mutation guard", result.Reason, StringComparison.Ordinal);
        Assert.Equal("new-merged", File.ReadAllText(TargetPath));
        Assert.True(File.Exists(backupPath));
        Assert.Equal("old-merged", File.ReadAllText(backupPath));
        Assert.True(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommitRollbackTargetProtectedAlias_GuardRefusesAndPreserves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        WriteContent(TargetPath, "new-merged");
        string backupPath = Path.Combine(_seriesDir, ".miwu-backup-op10.cbz");
        WriteContent(backupPath, "old-merged");
        string journalPath = ChapterMergeJournal.GetJournalPath(TargetPath, "op10");
        ChapterMergeJournalRecord record = Record(
            "op10",
            TargetPath,
            targetPreExisted: true,
            preHash: Hash("old-merged"),
            postHash: Hash("new-merged"),
            backupPath: backupPath
        );
        record.TargetChapterId = 1;
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);
        var guard = new ChapterMergeRecoveryMutationGuard(
            (requiredRoots, _) =>
                Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(99, TargetPath)],
                        libraryRoots: requiredRoots
                    )
                ),
            heldBatch: null
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.Contains("original archive path", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("new-merged", File.ReadAllText(TargetPath));
        Assert.True(File.Exists(backupPath));
        Assert.Equal("old-merged", File.ReadAllText(backupPath));
        Assert.True(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_BeforeCommitRevertRollbackRestoredPartProtectedAlias_GuardRefusesAndPreserves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string restoredPath = Path.Combine(_seriesDir, "Chapter 1.1.cbz");
        string restoredHash = WriteContent(restoredPath, "restored-part");
        string journalPath = ChapterMergeJournal.GetJournalPath(TargetPath, "op11");
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "op11",
            Kind = ChapterMergeJournalKind.Revert,
            TargetChapterId = 1,
            LibraryRoot = _root,
            TargetFullPath = TargetPath,
            TargetPreExisted = true,
            Revert = new ChapterMergeJournalRevertFiles
            {
                RestoredParts =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = restoredPath,
                        RelativePath = Path.GetFileName(restoredPath),
                        ContentHash = restoredHash,
                        Role = "RestoredPart",
                    },
                ],
            },
            Phase = ChapterMergeJournalPhase.DbCommitted,
        };
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);
        var guard = new ChapterMergeRecoveryMutationGuard(
            (requiredRoots, _) =>
                Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(99, restoredPath)],
                        libraryRoots: requiredRoots
                    )
                ),
            heldBatch: null
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.Contains("original archive path", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(restoredPath));
        Assert.Equal("restored-part", File.ReadAllText(restoredPath));
        Assert.True(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EnumerateJournalFiles_SkipsSymlinks()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        string realJournal = Path.Combine(_seriesDir, TempSiblingPath.MergeJournalFileName("real"));
        File.WriteAllText(realJournal, "{}");
        string outside = Path.Combine(_root, "outside.json");
        File.WriteAllText(outside, "{}");
        string linkJournal = Path.Combine(_seriesDir, TempSiblingPath.MergeJournalFileName("link"));
        try
        {
            File.CreateSymbolicLink(linkJournal, outside);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        IReadOnlyList<string> journals = ChapterMergeJournal.EnumerateJournalFiles(_root);

        string found = Assert.Single(journals);
        Assert.Equal(Path.GetFullPath(realJournal), found, ignoreCase: false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EnumerateJournalFiles_VolumeRoot_IsSkippedSafely()
    {
        string realJournal = Path.Combine(
            _seriesDir,
            TempSiblingPath.MergeJournalFileName("volscan")
        );
        File.WriteAllText(realJournal, "{}");
        string volumeRoot = Path.GetPathRoot(_root)!;

        // The journal exists below the volume root, so a recursive scan that accepted the root
        // would find it; rejection must return immediately without walking the filesystem.
        Assert.Contains(
            Path.GetFullPath(realJournal),
            ChapterMergeJournal.EnumerateJournalFiles(_root)
        );
        Assert.False(ChapterMergeRootRules.TryNormalizeRoot(volumeRoot, out _));

        Stopwatch stopwatch = Stopwatch.StartNew();
        IReadOnlyList<string> scanned = ChapterMergeJournal.EnumerateJournalFiles(volumeRoot);
        IReadOnlyList<string> direct = ChapterMergeJournal.EnumerateJournalFilesInDirectory(
            volumeRoot
        );
        IReadOnlyList<string> pending = ChapterMergePendingRecovery.EnumerateJournalPaths([
            volumeRoot,
        ]);
        bool hasPending = ChapterMergePendingRecovery.HasPendingJournals([volumeRoot]);
        stopwatch.Stop();

        Assert.Empty(scanned);
        Assert.Empty(direct);
        Assert.Empty(pending);
        Assert.False(hasPending);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Volume-root journal enumeration must reject the root immediately, took {stopwatch.Elapsed}."
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PendingJournalProbe_CachesEmptyWalk_AndInvalidatesOnWriteAndDelete()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var metrics = new ChapterMergeJournalWalkMetrics();
        using (ChapterMergeJournal.BeginWalkMetricsScope(metrics))
        {
            Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.Equal(1, metrics.RecursiveWalkCount);
            Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.Equal(1, metrics.RecursiveWalkCount);

            string target = TargetPath;
            string journalPath = ChapterMergeJournal.GetJournalPath(target, "cacheprobe");
            await ChapterMergeJournal.WriteAsync(
                journalPath,
                new ChapterMergeJournalRecord
                {
                    OperationId = "cacheprobe",
                    LibraryRoot = _root,
                    TargetFullPath = target,
                    TargetRelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                },
                ct
            );

            // The cached root entry is patched in place on write; the nested journal must be
            // visible without another full recursive walk of the root.
            Assert.True(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.Equal(1, metrics.RecursiveWalkCount);
            Assert.Contains(
                Path.GetFullPath(journalPath),
                ChapterMergePendingRecovery.EnumerateJournalPaths([_root])
            );
            Assert.Equal(1, metrics.RecursiveWalkCount);

            ChapterMergeJournal.Delete(journalPath);

            Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.Equal(1, metrics.RecursiveWalkCount);
            Assert.Empty(ChapterMergePendingRecovery.EnumerateJournalPaths([_root]));
            Assert.Equal(1, metrics.RecursiveWalkCount);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task JournalCache_WriteAndDeleteRefreshCachedRootAndDirectoryEntriesWithoutWalking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string target = TargetPath;
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "refreshcache");
        var metrics = new ChapterMergeJournalWalkMetrics();
        using (ChapterMergeJournal.BeginWalkMetricsScope(metrics))
        {
            Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.False(
                ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes([
                    (_root, _seriesDir),
                ])
            );
            Assert.Equal(1, metrics.RecursiveWalkCount);
            Assert.Equal(1, metrics.ShallowScanCount);

            await ChapterMergeJournal.WriteAsync(
                journalPath,
                Record(
                    "refreshcache",
                    target,
                    targetPreExisted: false,
                    preHash: null,
                    postHash: Hash("new")
                ),
                ct
            );

            Assert.True(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.True(
                ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes([
                    (_root, _seriesDir),
                ])
            );
            Assert.Equal(1, metrics.RecursiveWalkCount);
            Assert.Equal(1, metrics.ShallowScanCount);

            ChapterMergeJournal.Delete(journalPath);

            Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.False(
                ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes([
                    (_root, _seriesDir),
                ])
            );
            Assert.Equal(1, metrics.RecursiveWalkCount);
            Assert.Equal(1, metrics.ShallowScanCount);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task JournalCache_RawExternalJournalIsDiscoveredByForceRefreshDespiteCachedRoot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string target = TargetPath;
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "rawexternal");

        // Prime the cached recursive root enumeration as empty.
        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));

        // Write raw bytes outside the API (no generation bump or cache patch).
        await File.WriteAllTextAsync(journalPath, "{}", ct);

        Assert.Contains(
            Path.GetFullPath(journalPath),
            ChapterMergeJournal.EnumerateJournalFilesCached(_root, forceRefresh: true)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Schema1MergeJournal_IsRejectedAsForeignAndLeftUntouched_Schema1RevertStillReads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string target = TargetPath;
        WriteContent(target, "published");
        string mergeJournal = ChapterMergeJournal.GetJournalPath(target, "schema1merge");
        string mergeJson = $$"""
            {
              "SchemaVersion": 1,
              "OperationId": "schema1merge",
              "Kind": "Merge",
              "LibraryRoot": "{{_root.Replace("\\", "\\\\")}}",
              "TargetFullPath": "{{target.Replace("\\", "\\\\")}}",
              "Phase": "Published"
            }
            """;
        await File.WriteAllTextAsync(mergeJournal, mergeJson, ct);

        ChapterMergeRecoveryResult recovery = await ChapterMergeJournalRecovery.RecoverAsync(
            mergeJournal,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, recovery.Outcome);
        Assert.Equal(ChapterMergeJournalReadStatus.Foreign, recovery.JournalRead.Status);
        Assert.Equal(mergeJson, await File.ReadAllTextAsync(mergeJournal, ct));
        Assert.Equal("published", await File.ReadAllTextAsync(target, ct));

        string revertJournal = ChapterMergeJournal.GetJournalPath(target, "schema1revert");
        await ChapterMergeJournal.WriteAsync(
            revertJournal,
            new ChapterMergeJournalRecord
            {
                SchemaVersion = 1,
                OperationId = "schema1revert",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryRoot = _root,
                TargetFullPath = target,
                TargetPreExisted = true,
            },
            ct
        );
        ChapterMergeJournalReadResult revertRead = await ChapterMergeJournal.ReadAsync(
            revertJournal,
            ct
        );
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, revertRead.Status);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DirectoryScopedJournalProbe_CachesEmptyScan_AndInvalidatesOnWriteUpdateAndDelete()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (string? Root, string? Directory)[] scopes = [(_root, _seriesDir)];
        var metrics = new ChapterMergeJournalWalkMetrics();
        using (ChapterMergeJournal.BeginWalkMetricsScope(metrics))
        {
            Assert.False(ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(scopes));
            Assert.Equal(1, metrics.ShallowScanCount);
            Assert.False(ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(scopes));
            Assert.Equal(1, metrics.ShallowScanCount);

            string target = TargetPath;
            string journalPath = ChapterMergeJournal.GetJournalPath(target, "dirscope");
            await ChapterMergeJournal.WriteAsync(
                journalPath,
                Record(
                    "dirscope",
                    target,
                    targetPreExisted: false,
                    preHash: null,
                    postHash: Hash("new")
                ),
                ct
            );

            Assert.True(ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(scopes));
            Assert.Equal(1, metrics.ShallowScanCount);
            Assert.True(ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(scopes));
            Assert.Equal(1, metrics.ShallowScanCount);

            await ChapterMergeJournal.UpdatePhaseAsync(
                journalPath,
                ChapterMergeJournalPhase.DbCommitted,
                cancellationToken: ct
            );

            Assert.True(ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(scopes));
            Assert.Equal(1, metrics.ShallowScanCount);

            ChapterMergeJournal.Delete(journalPath);

            Assert.False(ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(scopes));
            Assert.Equal(1, metrics.ShallowScanCount);
            Assert.False(ChapterMergePendingRecovery.HasPendingJournalInDirectoryScopes(scopes));
            Assert.Equal(1, metrics.ShallowScanCount);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task JournalCache_DirectoryGenerationPrune_InvalidatesCachedEmptyProbeAndStaysBounded()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterMergeJournal.SetDirectoryGenerationForTest(_root, 1);

        var metrics = new ChapterMergeJournalWalkMetrics();
        using (ChapterMergeJournal.BeginWalkMetricsScope(metrics))
        {
            Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.Equal(1, metrics.RecursiveWalkCount);
            Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
            Assert.Equal(1, metrics.RecursiveWalkCount);
        }

        Assert.True(ChapterMergeJournal.HasCachedJournalEnumerationForTest(_root));

        // Prune resets the generation map and evicts the cached probe.
        ChapterMergeJournal.PruneDirectoryGenerationsForTest();
        Assert.False(ChapterMergeJournal.HasCachedJournalEnumerationForTest(_root));

        // Simulate reuse of generation 1 after the prune while an empty scan is in flight. If the
        // prune did not advance the invalidation epoch, the completed empty scan would validate
        // against the re-used generation and be cached as an empty result over the raw journal.
        string rawJournal = ChapterMergeJournal.GetJournalPath(TargetPath, "rawpruned");
        ChapterMergeJournal.SetDirectoryGenerationForTest(_root, 1);
        bool pruneInjected = false;
        using (
            ChapterMergeJournal.BeginJournalCacheAfterScanHookForTest(_ =>
            {
                if (pruneInjected)
                {
                    return;
                }

                pruneInjected = true;
                ChapterMergeJournal.PruneDirectoryGenerationsForTest();
                ChapterMergeJournal.SetDirectoryGenerationForTest(_root, 1);
                File.WriteAllText(rawJournal, "{}");
            })
        )
        {
            Assert.True(ChapterMergePendingRecovery.HasPendingJournals([_root]));
        }

        Assert.True(pruneInjected);
        Assert.Contains(
            Path.GetFullPath(rawJournal),
            ChapterMergePendingRecovery.EnumerateJournalPaths([_root])
        );

        for (int i = 0; i < 40; i++)
        {
            ChapterMergeJournal.AdvanceJournalFilesGenerationForTest(
                Path.Combine(_root, $"prune-series-{i}", "journal.json"),
                maxTrackedGenerations: 8
            );
        }

        Assert.InRange(ChapterMergeJournal.TrackedDirectoryGenerationCount, 1, 32);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void JournalPathPatch_UsesPlatformPathComparerForCaseVariantPaths()
    {
        string existing = Path.Combine(_seriesDir, "Chapter 1.cbz");
        string variant = ToggleAsciiCase(existing);
        Assert.NotEqual(existing, variant);

        IReadOnlyList<string> removed = ChapterMergeJournal.PatchJournalPathsForTest(
            [existing],
            variant,
            added: false
        );
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(removed);
        }
        else
        {
            Assert.Equal([existing], removed);
        }

        IReadOnlyList<string> added = ChapterMergeJournal.PatchJournalPathsForTest(
            [existing],
            variant,
            added: true
        );
        if (OperatingSystem.IsWindows())
        {
            Assert.Single(added);
        }
        else
        {
            Assert.Equal(2, added.Count);
            Assert.Contains(existing, added);
            Assert.Contains(variant, added);
        }
    }

    private static string ToggleAsciiCase(string value) =>
        string.Concat(
            value.Select(c =>
                char.IsLetter(c)
                    ? (char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c))
                    : c
            )
        );

    [Fact]
    [Trait("Category", "Unit")]
    public async Task JournalMutation_AdvancesGenerationBeforeFilesystemChange_InvalidatesRacingCacheHit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterMergeJournal.SetDirectoryGenerationForTest(_root, 1);
        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));

        string target = TargetPath;
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "prebump");
        ChapterMergeJournalRecord record = Record(
            "prebump",
            target,
            targetPreExisted: false,
            preHash: null,
            postHash: Hash("new")
        );

        bool? pendingDuringWrite = null;
        using (
            ChapterMergeJournal.BeginJournalMutationAfterFilesystemChangeHookForTest(() =>
                pendingDuringWrite = ChapterMergePendingRecovery.HasPendingJournals([_root])
            )
        )
        {
            await ChapterMergeJournal.WriteAsync(journalPath, record, ct);
        }

        Assert.True(pendingDuringWrite);
        Assert.True(ChapterMergePendingRecovery.HasPendingJournals([_root]));

        bool? pendingDuringDelete = null;
        using (
            ChapterMergeJournal.BeginJournalMutationAfterFilesystemChangeHookForTest(() =>
                pendingDuringDelete = ChapterMergePendingRecovery.HasPendingJournals([_root])
            )
        )
        {
            ChapterMergeJournal.Delete(journalPath);
        }

        Assert.False(pendingDuringDelete);
        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task JournalMutation_AdvancesGenerationAfterFilesystemChange_DiscardsScanStartedBeforeMove()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterMergeJournal.SetDirectoryGenerationForTest(_root, 1);
        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));

        string target = TargetPath;
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "postbump");
        ChapterMergeJournalRecord record = Record(
            "postbump",
            target,
            targetPreExisted: false,
            preHash: null,
            postHash: Hash("new")
        );

        bool? pendingBeforeMove = null;
        using (
            ChapterMergeJournal.BeginJournalMutationBeforeFilesystemChangeHookForTest(() =>
                pendingBeforeMove = ChapterMergePendingRecovery.HasPendingJournals([_root])
            )
        )
        {
            await ChapterMergeJournal.WriteAsync(journalPath, record, ct);
        }

        Assert.False(pendingBeforeMove);
        Assert.True(ChapterMergePendingRecovery.HasPendingJournals([_root]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task JournalMutation_DeleteAdvancesGenerationAfterFilesystemChange_DiscardsRacingCacheHit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterMergeJournal.SetDirectoryGenerationForTest(_root, 1);

        string target = TargetPath;
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "deletebump");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            Record(
                "deletebump",
                target,
                targetPreExisted: false,
                preHash: null,
                postHash: Hash("new")
            ),
            ct
        );
        Assert.True(ChapterMergePendingRecovery.HasPendingJournals([_root]));

        // A reader that probes while Delete sits between its pre-mutation generation bump and
        // File.Delete still sees the journal file and caches a non-empty result at that generation.
        // Only the post-mutation bump can invalidate that entry once the file is gone.
        bool? pendingDuringDelete = null;
        using (
            ChapterMergeJournal.BeginJournalMutationBeforeFilesystemChangeHookForTest(() =>
                pendingDuringDelete = ChapterMergePendingRecovery.HasPendingJournals([_root])
            )
        )
        {
            ChapterMergeJournal.Delete(journalPath);
        }

        Assert.True(pendingDuringDelete);
        Assert.False(File.Exists(journalPath));
        Assert.False(ChapterMergePendingRecovery.HasPendingJournals([_root]));
    }
}
