using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

/// <summary>
///     Journal recovery for the whole-manga rename: the committed state is witnessed from the live
///     database (never from the journal phase alone), pre-commit journals are rolled back, and
///     every state that cannot be proven fails closed so startup cannot run on ambiguous state.
///     The startup hosted service then reconciles stranded rename tasks against the recovery
///     outcome: only an operation whose journal recorded a REQUESTED (user-cancelled) rollback is
///     cancelled; interrupted and journal-less tasks are requeued or left Pending for replay.
/// </summary>
public class MangaRenameServiceRecoveryTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly TestDbContextFactory _factory;

    public MangaRenameServiceRecoveryTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        _factory = new TestDbContextFactory(_database);
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private MangaRenameService CreateService() =>
        new(
            NullLogger<MangaRenameService>.Instance,
            new GenericFileSystem(),
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            new TaskLockService(_factory, NullLogger<TaskLockService>.Instance),
            _factory
        );

    private async Task<(Library Library, Manga Manga)> SeedLibraryAndMangaAsync(
        string notUpscaledRoot,
        string title,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        var library = new Library { Name = "Library", NotUpscaledLibraryPath = notUpscaledRoot };
        var manga = new Manga { PrimaryTitle = title, Library = library };
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        await db.SaveChangesAsync(cancellationToken);
        return (library, manga);
    }

    private static async Task<string> WriteJournalAsync(
        string notUpscaledRoot,
        string operationId,
        int mangaId,
        string oldTitle,
        string targetTitle,
        MangaRenameJournalPhase phase,
        bool rollbackRequested,
        params MangaRenameJournalChapterEntry[] chapters
    )
    {
        var record = new MangaRenameJournalRecord
        {
            OperationId = operationId,
            MangaId = mangaId,
            LibraryId = 1,
            NotUpscaledRoot = notUpscaledRoot,
            UpscaledRoot = null,
            OldTitle = oldTitle,
            TargetTitle = targetTitle,
            Phase = phase,
            RollbackRequested = rollbackRequested,
            Chapters = chapters.ToList(),
        };
        string journalPath = MangaRenameJournal.JournalPath(notUpscaledRoot, operationId);
        await MangaRenameJournal.WriteAsync(journalPath, record);
        return journalPath;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_FinalizesCommittedJournalAndReportsCompleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-committed-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(
                notRoot,
                "New Series", // the committed witness: the stored title is already the target
                ct
            );
            string newDirectory = Path.Combine(notRoot, "New Series");
            Directory.CreateDirectory(newDirectory);
            string newPath = Path.Combine(newDirectory, "Chapter 1.cbz");
            await File.WriteAllTextAsync(newPath, "moved-bytes", ct);
            string backupPath = Path.Combine(
                notRoot,
                MangaRenameJournal.BackupFileName("op-committed", 101, upscaled: false) + ".cbz"
            );
            await File.WriteAllTextAsync(backupPath, "original-bytes", ct);

            string journalPath = await WriteJournalAsync(
                notRoot,
                "op-committed",
                manga.Id,
                "Old Series",
                "New Series",
                // The phase is deliberately stale: recovery must witness the commit from the
                // database, not trust the journal.
                MangaRenameJournalPhase.Prepared,
                rollbackRequested: false,
                new MangaRenameJournalChapterEntry
                {
                    ChapterId = 101,
                    FileName = "Chapter 1.cbz",
                    OldRelativePath = Path.Combine("Old Series", "Chapter 1.cbz"),
                    NewRelativePath = Path.Combine("New Series", "Chapter 1.cbz"),
                    OldOriginalFullPath = Path.Combine(notRoot, "Old Series", "Chapter 1.cbz"),
                    NewOriginalFullPath = newPath,
                    OriginalBackupPath = backupPath,
                    Actions =
                    [
                        MangaRenameJournalAction.BackupCreated,
                        MangaRenameJournalAction.MetadataRewritten,
                        MangaRenameJournalAction.OriginalMoved,
                    ],
                }
            );

            MangaRenameService service = CreateService();
            await service.RecoverPendingJournalsAsync(ct);

            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            Assert.Equal(new[] { "op-committed" }, result.CompletedOperationIds);
            Assert.Empty(result.RolledBackRequestedOperationIds);
            Assert.Empty(result.RolledBackForRetryOperationIds);
            Assert.Empty(result.Failures);
            Assert.False(result.NeedsAttention);

            Assert.False(File.Exists(journalPath));
            Assert.False(File.Exists(backupPath));
            Assert.Equal("moved-bytes", await File.ReadAllTextAsync(newPath, ct));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_RollsBackPreCommitJournalAndRestoresOriginalBytes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-rollback-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(notRoot, "Old Series", ct);
            string oldDirectory = Path.Combine(notRoot, "Old Series");
            string newDirectory = Path.Combine(notRoot, "New Series");
            Directory.CreateDirectory(newDirectory);
            string oldPath = Path.Combine(oldDirectory, "Chapter 1.cbz");
            string newPath = Path.Combine(newDirectory, "Chapter 1.cbz");
            string backupPath = Path.Combine(
                notRoot,
                MangaRenameJournal.BackupFileName("op-rollback", 101, upscaled: false) + ".cbz"
            );

            byte[] originalBytes = "original-bytes"u8.ToArray();
            byte[] rewrittenBytes = "rewritten-bytes"u8.ToArray();
            await File.WriteAllBytesAsync(backupPath, originalBytes, ct);
            // The interrupted rename already moved the rewritten file to the new path.
            await File.WriteAllBytesAsync(newPath, rewrittenBytes, ct);

            MangaRenameJournalFingerprint backupFingerprint =
                await MangaRenameJournal.ComputeFingerprintAsync(backupPath, ct)
                ?? throw new InvalidOperationException("backup fingerprint");
            MangaRenameJournalFingerprint rewrittenFingerprint =
                await MangaRenameJournal.ComputeFingerprintAsync(newPath, ct)
                ?? throw new InvalidOperationException("rewritten fingerprint");

            string journalPath = await WriteJournalAsync(
                notRoot,
                "op-rollback",
                manga.Id,
                "Old Series",
                "New Series",
                MangaRenameJournalPhase.Committing,
                rollbackRequested: false,
                new MangaRenameJournalChapterEntry
                {
                    ChapterId = 101,
                    FileName = "Chapter 1.cbz",
                    OldRelativePath = Path.Combine("Old Series", "Chapter 1.cbz"),
                    NewRelativePath = Path.Combine("New Series", "Chapter 1.cbz"),
                    OldOriginalFullPath = oldPath,
                    NewOriginalFullPath = newPath,
                    OriginalBackupPath = backupPath,
                    OriginalBackupFingerprint = backupFingerprint,
                    OriginalRewrittenFingerprint = rewrittenFingerprint,
                    Actions =
                    [
                        MangaRenameJournalAction.BackupCreated,
                        MangaRenameJournalAction.MetadataRewritten,
                        MangaRenameJournalAction.OriginalMoved,
                    ],
                    CreatedDirectories = [newDirectory],
                }
            );

            MangaRenameService service = CreateService();
            await service.RecoverPendingJournalsAsync(ct);

            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            // The journal recorded NO requested rollback: this was a crash interruption, so the
            // operation is rolled back FOR RETRY (the task gets requeued), never cancelled.
            Assert.Equal(new[] { "op-rollback" }, result.RolledBackForRetryOperationIds);
            Assert.Empty(result.RolledBackRequestedOperationIds);
            Assert.Empty(result.CompletedOperationIds);
            Assert.Empty(result.Failures);

            // The move is undone and the backup bytes are restored over the rewritten file.
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(oldPath, ct));
            Assert.False(File.Exists(newPath));
            // The directory this operation created is gone again once empty.
            Assert.False(Directory.Exists(newDirectory));
            Assert.False(File.Exists(journalPath));
            Assert.False(File.Exists(backupPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_RollbackRequestedAgainstCommittedDatabase_FailsClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-ambiguous-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(notRoot, "New Series", ct);
            string backupPath = Path.Combine(
                notRoot,
                MangaRenameJournal.BackupFileName("op-ambiguous", 101, upscaled: false) + ".cbz"
            );
            await File.WriteAllTextAsync(backupPath, "original-bytes", ct);
            string journalPath = await WriteJournalAsync(
                notRoot,
                "op-ambiguous",
                manga.Id,
                "Old Series",
                "New Series",
                MangaRenameJournalPhase.Prepared,
                rollbackRequested: true
            );

            MangaRenameService service = CreateService();
            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    service.RecoverPendingJournalsAsync(ct)
                );

            Assert.Contains("op-ambiguous", exception.Message, StringComparison.Ordinal);
            Assert.True(service.LastRecoveryResult.NeedsAttention);
            MangaRenameRecoveryFailure failure = Assert.Single(service.LastRecoveryResult.Failures);
            Assert.Equal("op-ambiguous", failure.OperationId);
            Assert.Equal(journalPath, failure.JournalPath);
            // Ambiguous state is left untouched for an operator.
            Assert.True(File.Exists(journalPath));
            Assert.True(File.Exists(backupPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_MalformedJournal_IsSkippedWithoutBlocking()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-malformed-").FullName;
        try
        {
            await SeedLibraryAndMangaAsync(notRoot, "Old Series", ct);
            string journalPath = MangaRenameJournal.JournalPath(notRoot, "op-garbage");
            await File.WriteAllTextAsync(journalPath, "{ this is not a journal", ct);

            MangaRenameService service = CreateService();
            await service.RecoverPendingJournalsAsync(ct);

            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            Assert.Equal(new[] { journalPath }, result.SkippedJournalPaths);
            Assert.Empty(result.Failures);
            Assert.Empty(result.CompletedOperationIds);
            Assert.Empty(result.RolledBackRequestedOperationIds);
            Assert.Empty(result.RolledBackForRetryOperationIds);
            Assert.False(result.NeedsAttention);
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_MangaRowDeleted_FailsClosedAndLeavesJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-nomanga-").FullName;
        try
        {
            // A library rooted at notRoot so the journal is enumerated; its manga is a different
            // row than the journal's (999), which recovery must find deleted.
            await SeedLibraryAndMangaAsync(notRoot, "Unrelated Series", ct);
            string journalPath = await WriteJournalAsync(
                notRoot,
                "op-orphan",
                mangaId: 999,
                "Old Series",
                "New Series",
                MangaRenameJournalPhase.Committing,
                rollbackRequested: false
            );

            MangaRenameService service = CreateService();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RecoverPendingJournalsAsync(ct)
            );

            MangaRenameRecoveryFailure failure = Assert.Single(service.LastRecoveryResult.Failures);
            Assert.Equal("op-orphan", failure.OperationId);
            Assert.Contains("was deleted", failure.Reason, StringComparison.Ordinal);
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_LibraryRootsChanged_FailsClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-roots-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(notRoot, "Old Series", ct);
            // A journal recorded against a different (former) root of the same library.
            string mismatchedPath = MangaRenameJournal.JournalPath(notRoot, "op-mismatch");
            await MangaRenameJournal.WriteAsync(
                mismatchedPath,
                new MangaRenameJournalRecord
                {
                    OperationId = "op-mismatch",
                    MangaId = manga.Id,
                    LibraryId = 1,
                    NotUpscaledRoot = Path.Combine(notRoot, "other-root"),
                    OldTitle = "Old Series",
                    TargetTitle = "New Series",
                    Phase = MangaRenameJournalPhase.Committing,
                },
                ct
            );

            MangaRenameService service = CreateService();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RecoverPendingJournalsAsync(ct)
            );

            MangaRenameRecoveryFailure failure = Assert.Single(service.LastRecoveryResult.Failures);
            Assert.Equal("op-mismatch", failure.OperationId);
            Assert.Contains("roots changed", failure.Reason, StringComparison.Ordinal);
            Assert.True(File.Exists(mismatchedPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_UnexpectedStoredTitle_FailsClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-title-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(notRoot, "Something Else", ct);
            string journalPath = await WriteJournalAsync(
                notRoot,
                "op-title",
                manga.Id,
                "Old Series",
                "New Series",
                MangaRenameJournalPhase.Committing,
                rollbackRequested: false
            );

            MangaRenameService service = CreateService();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RecoverPendingJournalsAsync(ct)
            );

            MangaRenameRecoveryFailure failure = Assert.Single(service.LastRecoveryResult.Failures);
            Assert.Contains(
                "neither the journal's old title",
                failure.Reason,
                StringComparison.Ordinal
            );
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_ForeignPathOutsideRoot_FailsClosedWithoutTouchingFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-containment-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(notRoot, "Old Series", ct);

            // A foreign/corrupt journal whose chapter paths point OUTSIDE the configured library
            // root (a sibling of the root, not a descendant of it): recovery must refuse before
            // touching any file and leave the journal untouched.
            string outsideDirectory = Directory
                .CreateTempSubdirectory("rename-recover-outside-")
                .FullName;
            try
            {
                string outsidePath = Path.Combine(outsideDirectory, "Chapter 1.cbz");
                string backupPath = Path.Combine(
                    notRoot,
                    MangaRenameJournal.BackupFileName("op-foreign", 101, upscaled: false) + ".cbz"
                );
                await File.WriteAllTextAsync(outsidePath, "foreign-bytes", ct);
                await File.WriteAllTextAsync(backupPath, "backup-bytes", ct);

                string journalPath = await WriteJournalAsync(
                    notRoot,
                    "op-foreign",
                    manga.Id,
                    "Old Series",
                    "New Series",
                    MangaRenameJournalPhase.Committing,
                    rollbackRequested: false,
                    new MangaRenameJournalChapterEntry
                    {
                        ChapterId = 101,
                        FileName = "Chapter 1.cbz",
                        OldRelativePath = Path.Combine("Old Series", "Chapter 1.cbz"),
                        NewRelativePath = Path.Combine("New Series", "Chapter 1.cbz"),
                        OldOriginalFullPath = outsidePath,
                        NewOriginalFullPath = Path.Combine(notRoot, "New Series", "Chapter 1.cbz"),
                        OriginalBackupPath = backupPath,
                        Actions =
                        [
                            MangaRenameJournalAction.BackupCreated,
                            MangaRenameJournalAction.OriginalMoved,
                        ],
                    }
                );

                MangaRenameService service = CreateService();
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    service.RecoverPendingJournalsAsync(ct)
                );

                MangaRenameRecoveryFailure failure = Assert.Single(
                    service.LastRecoveryResult.Failures
                );
                Assert.Equal("op-foreign", failure.OperationId);
                Assert.Contains("strictly under", failure.Reason, StringComparison.Ordinal);

                // Nothing was touched: the foreign file, the backup and the journal all remain.
                Assert.Equal("foreign-bytes", await File.ReadAllTextAsync(outsidePath, ct));
                Assert.True(File.Exists(backupPath));
                Assert.True(File.Exists(journalPath));
            }
            finally
            {
                Directory.Delete(outsideDirectory, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibrary_ScopesRecoveryToOneLibrary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string rootA = Directory.CreateTempSubdirectory("rename-recover-libA-").FullName;
        string rootB = Directory.CreateTempSubdirectory("rename-recover-libB-").FullName;
        try
        {
            (Library libraryA, _) = await SeedLibraryAndMangaAsync(rootA, "Series A", ct);
            (_, Manga mangaB) = await SeedLibraryAndMangaAsync(rootB, "New Series", ct);
            string journalPath = await WriteJournalAsync(
                rootB,
                "op-libB",
                mangaB.Id,
                "Old Series",
                "New Series",
                MangaRenameJournalPhase.DbCommitted,
                rollbackRequested: false
            );

            MangaRenameService service = CreateService();

            // Recovery scoped to library A finds no journal and must not touch library B's.
            await service.RecoverLibraryAsync(libraryA.Id, ct);
            Assert.Empty(service.LastRecoveryResult.CompletedOperationIds);
            Assert.Empty(service.LastRecoveryResult.RolledBackRequestedOperationIds);
            Assert.Empty(service.LastRecoveryResult.RolledBackForRetryOperationIds);
            Assert.Empty(service.LastRecoveryResult.Failures);
            Assert.True(File.Exists(journalPath));

            await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
            int libraryBId = await db
                .Libraries.AsNoTracking()
                .Where(l => l.NotUpscaledLibraryPath == rootB)
                .Select(l => l.Id)
                .SingleAsync(ct);
            await service.RecoverLibraryAsync(libraryBId, ct);
            Assert.Equal(new[] { "op-libB" }, service.LastRecoveryResult.CompletedOperationIds);
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(rootA, recursive: true);
            Directory.Delete(rootB, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StartupRecovery_CancelsRolledBackRenameTasksAndRequeuesTheRest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-startup-").FullName;
        try
        {
            int oldMangaId;
            int committedMangaId;
            await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
            {
                var library = new Library { Name = "Library", NotUpscaledLibraryPath = notRoot };
                var oldManga = new Manga { PrimaryTitle = "Old Series", Library = library };
                var committedManga = new Manga
                {
                    PrimaryTitle = "Committed Series",
                    Library = library,
                };
                library.MangaSeries.AddRange(oldManga, committedManga);
                db.Libraries.Add(library);
                await db.SaveChangesAsync(ct);
                oldMangaId = oldManga.Id;
                committedMangaId = committedManga.Id;
            }

            // The cancel journal recorded a REQUESTED rollback (the user cancelled): its rollback
            // completes without touching the filesystem, and the reconciliation must CANCEL the
            // stranded task instead of re-running it.
            await WriteJournalAsync(
                notRoot,
                "op-cancel",
                oldMangaId,
                "Old Series",
                "Cancelled Series",
                MangaRenameJournalPhase.Committing,
                rollbackRequested: true
            );
            // The interrupted journal recorded NO rollback request: it was rolled back for retry,
            // so its task must be REQUEUED, never cancelled.
            await WriteJournalAsync(
                notRoot,
                "op-interrupted",
                oldMangaId,
                "Old Series",
                "Interrupted Series",
                MangaRenameJournalPhase.Committing,
                rollbackRequested: false
            );
            // The committed journal is witnessed committed from the stored title and finalized.
            await WriteJournalAsync(
                notRoot,
                "op-requeue",
                committedMangaId,
                "Whatever",
                "Committed Series",
                MangaRenameJournalPhase.DbCommitted,
                rollbackRequested: false
            );
            // A journal for a task that is still Pending: a requested rollback on a Pending row is
            // cancelled as well (Pending rows are reconciled, not just Processing ones).
            await WriteJournalAsync(
                notRoot,
                "op-cancel-pending",
                oldMangaId,
                "Old Series",
                "Cancelled Series",
                MangaRenameJournalPhase.Committing,
                rollbackRequested: true
            );

            await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
            {
                db.PersistedTasks.AddRange(
                    new PersistedTask
                    {
                        Data = new RenameMangaTask(
                            oldMangaId,
                            "Cancelled Series",
                            false,
                            "op-cancel"
                        ),
                        Status = PersistedTaskStatus.Processing,
                        Order = 1,
                    },
                    new PersistedTask
                    {
                        Data = new RenameMangaTask(
                            oldMangaId,
                            "Interrupted Series",
                            false,
                            "op-interrupted"
                        ),
                        Status = PersistedTaskStatus.Processing,
                        Order = 2,
                    },
                    new PersistedTask
                    {
                        Data = new RenameMangaTask(
                            committedMangaId,
                            "Committed Series",
                            false,
                            "op-requeue"
                        ),
                        Status = PersistedTaskStatus.Processing,
                        Order = 3,
                    },
                    new PersistedTask
                    {
                        // No journal exists for this operation: requeue for the idempotent replay.
                        Data = new RenameMangaTask(oldMangaId, "Never Ran", false, "op-missing"),
                        Status = PersistedTaskStatus.Processing,
                        Order = 4,
                    },
                    new PersistedTask
                    {
                        // A Pending task whose journal recorded a requested cancellation is
                        // cancelled too: Pending rows are reconciled, not just Processing ones.
                        Data = new RenameMangaTask(
                            oldMangaId,
                            "Cancelled Series",
                            false,
                            "op-cancel-pending"
                        ),
                        Status = PersistedTaskStatus.Pending,
                        Order = 5,
                    },
                    new PersistedTask
                    {
                        // A Pending rename task with no journal is left Pending: the queue replay
                        // claims it and the journaled service runs the rename.
                        Data = new RenameMangaTask(oldMangaId, "Queued", false, "op-pending"),
                        Status = PersistedTaskStatus.Pending,
                        Order = 6,
                    },
                    new PersistedTask
                    {
                        // Not a rename task: startup reconciliation must not touch it.
                        Data = new DeleteMangaTask(oldMangaId, true, true),
                        Status = PersistedTaskStatus.Processing,
                        Order = 7,
                    },
                    new PersistedTask
                    {
                        // Terminal row: never touched.
                        Data = new RenameMangaTask(oldMangaId, "Done", false, "op-done"),
                        Status = PersistedTaskStatus.Completed,
                        Order = 8,
                    }
                );
                await db.SaveChangesAsync(ct);
            }

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
            // AddDbContext does not register the factory; the hosted service resolves it from the
            // startup scope, so register the test factory explicitly.
            services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
                new TestDbContextFactory(_database)
            );
            MangaRenameService renameService = CreateService();
            services.AddSingleton<IMangaRenameService>(renameService);
            services.AddSingleton(renameService);
            services.AddSingleton<ITaskPersistenceService>(provider => new TaskPersistenceService(
                provider.GetRequiredService<IServiceScopeFactory>()
            ));
            await using ServiceProvider provider = services.BuildServiceProvider();

            var hostedService = new MangaRenameStartupRecoveryHostedService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<MangaRenameStartupRecoveryHostedService>.Instance
            );
            await hostedService.StartAsync(ct);

            await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
            List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
            PersistedTaskStatus StatusOf(string operationId) =>
                tasks
                    .Single(t => t.Data is RenameMangaTask r && r.OperationId == operationId)
                    .Status;

            // Requested-cancelled operations end Canceled — whether the row was Processing or
            // Pending when the app restarted.
            Assert.Equal(PersistedTaskStatus.Canceled, StatusOf("op-cancel"));
            Assert.Equal(PersistedTaskStatus.Canceled, StatusOf("op-cancel-pending"));

            // Merely interrupted (no requested rollback) and journal-less operations are requeued
            // for the idempotent replay; a Pending row with no journal stays Pending untouched.
            Assert.Equal(PersistedTaskStatus.Pending, StatusOf("op-interrupted"));
            Assert.Equal(PersistedTaskStatus.Pending, StatusOf("op-requeue"));
            Assert.Equal(PersistedTaskStatus.Pending, StatusOf("op-missing"));
            Assert.Equal(PersistedTaskStatus.Pending, StatusOf("op-pending"));

            // Terminal and non-rename rows are never touched.
            Assert.Equal(PersistedTaskStatus.Completed, StatusOf("op-done"));
            Assert.Equal(
                PersistedTaskStatus.Processing,
                tasks.Single(t => t.Data is DeleteMangaTask).Status
            );
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_RollbackCompletedWithBackupsAlreadyDeleted_CompletesCleanupRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-cleanup-retry-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(notRoot, "Old Series", ct);
            string oldDirectory = Path.Combine(notRoot, "Old Series");
            Directory.CreateDirectory(oldDirectory);
            string oldPath = Path.Combine(oldDirectory, "Chapter 1.cbz");
            string newPath = Path.Combine(notRoot, "New Series", "Chapter 1.cbz");
            string backupPath = Path.Combine(
                notRoot,
                MangaRenameJournal.BackupFileName("op-cleanup-retry", 101, upscaled: false) + ".cbz"
            );

            byte[] originalBytes = "original-bytes"u8.ToArray();
            // An earlier rollback pass restored the file, persisted RollbackCompleted, then
            // crashed after deleting the backups but before deleting the journal.
            await File.WriteAllBytesAsync(backupPath, originalBytes, ct);
            MangaRenameJournalFingerprint backupFingerprint =
                await MangaRenameJournal.ComputeFingerprintAsync(backupPath, ct)
                ?? throw new InvalidOperationException("backup fingerprint");
            File.Delete(backupPath);
            await File.WriteAllBytesAsync(oldPath, originalBytes, ct);

            var record = new MangaRenameJournalRecord
            {
                OperationId = "op-cleanup-retry",
                MangaId = manga.Id,
                LibraryId = 1,
                NotUpscaledRoot = notRoot,
                UpscaledRoot = null,
                OldTitle = "Old Series",
                TargetTitle = "New Series",
                Phase = MangaRenameJournalPhase.Committing,
                RollbackRequested = true,
                RollbackCompleted = true,
                Chapters =
                [
                    new MangaRenameJournalChapterEntry
                    {
                        ChapterId = 101,
                        FileName = "Chapter 1.cbz",
                        OldRelativePath = Path.Combine("Old Series", "Chapter 1.cbz"),
                        NewRelativePath = Path.Combine("New Series", "Chapter 1.cbz"),
                        OldOriginalFullPath = oldPath,
                        NewOriginalFullPath = newPath,
                        OriginalBackupPath = backupPath,
                        OriginalBackupFingerprint = backupFingerprint,
                        // Mutation intents are recorded: a rollback re-run over the now-missing
                        // backups would fail on them, which is exactly the crash this test pins.
                        Actions =
                        [
                            MangaRenameJournalAction.BackupCreated,
                            MangaRenameJournalAction.MetadataRewriteStarted,
                            MangaRenameJournalAction.MetadataRewritten,
                            MangaRenameJournalAction.OriginalMoved,
                        ],
                        CreatedDirectories = [Path.Combine(notRoot, "New Series")],
                    },
                ],
            };
            string journalPath = MangaRenameJournal.JournalPath(notRoot, "op-cleanup-retry");
            await MangaRenameJournal.WriteAsync(journalPath, record, ct);

            MangaRenameService service = CreateService();
            await service.RecoverPendingJournalsAsync(ct);

            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            // The journal recorded a REQUESTED rollback: it stays routed to the requested bucket.
            Assert.Equal(new[] { "op-cleanup-retry" }, result.RolledBackRequestedOperationIds);
            Assert.Empty(result.RolledBackForRetryOperationIds);
            Assert.Empty(result.Failures);

            // The cleanup retry succeeds without re-running the chapter rollback: the restored
            // file is untouched and the journal is deleted despite the backups being gone.
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(oldPath, ct));
            Assert.False(File.Exists(newPath));
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_BackupsDeletedWithoutCompletionState_DestinationMatchesBackup_CompletesRollback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notRoot = Directory.CreateTempSubdirectory("rename-recover-backups-gone-").FullName;
        try
        {
            (_, Manga manga) = await SeedLibraryAndMangaAsync(notRoot, "Old Series", ct);
            string oldDirectory = Path.Combine(notRoot, "Old Series");
            Directory.CreateDirectory(oldDirectory);
            string oldPath = Path.Combine(oldDirectory, "Chapter 1.cbz");
            string newPath = Path.Combine(notRoot, "New Series", "Chapter 1.cbz");
            string backupPath = Path.Combine(
                notRoot,
                MangaRenameJournal.BackupFileName("op-backups-gone", 101, upscaled: false) + ".cbz"
            );

            byte[] originalBytes = "original-bytes"u8.ToArray();
            // The backups were already deleted by an earlier pass, but the journal never recorded
            // RollbackCompleted. The file at the old path was restored and carries the recorded
            // pre-rewrite bytes, so the rollback must recognise that and complete the cleanup.
            await File.WriteAllBytesAsync(backupPath, originalBytes, ct);
            MangaRenameJournalFingerprint backupFingerprint =
                await MangaRenameJournal.ComputeFingerprintAsync(backupPath, ct)
                ?? throw new InvalidOperationException("backup fingerprint");
            File.Delete(backupPath);
            await File.WriteAllBytesAsync(oldPath, originalBytes, ct);

            var record = new MangaRenameJournalRecord
            {
                OperationId = "op-backups-gone",
                MangaId = manga.Id,
                LibraryId = 1,
                NotUpscaledRoot = notRoot,
                UpscaledRoot = null,
                OldTitle = "Old Series",
                TargetTitle = "New Series",
                Phase = MangaRenameJournalPhase.Committing,
                RollbackRequested = true,
                RollbackCompleted = false,
                Chapters =
                [
                    new MangaRenameJournalChapterEntry
                    {
                        ChapterId = 101,
                        FileName = "Chapter 1.cbz",
                        OldRelativePath = Path.Combine("Old Series", "Chapter 1.cbz"),
                        NewRelativePath = Path.Combine("New Series", "Chapter 1.cbz"),
                        OldOriginalFullPath = oldPath,
                        NewOriginalFullPath = newPath,
                        OriginalBackupPath = backupPath,
                        OriginalBackupFingerprint = backupFingerprint,
                        Actions =
                        [
                            MangaRenameJournalAction.BackupCreated,
                            MangaRenameJournalAction.MetadataRewriteStarted,
                            MangaRenameJournalAction.MetadataRewritten,
                            MangaRenameJournalAction.OriginalMoved,
                        ],
                        CreatedDirectories = [Path.Combine(notRoot, "New Series")],
                    },
                ],
            };
            string journalPath = MangaRenameJournal.JournalPath(notRoot, "op-backups-gone");
            await MangaRenameJournal.WriteAsync(journalPath, record, ct);

            MangaRenameService service = CreateService();
            await service.RecoverPendingJournalsAsync(ct);

            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            Assert.Equal(new[] { "op-backups-gone" }, result.RolledBackRequestedOperationIds);
            Assert.Empty(result.RolledBackForRetryOperationIds);
            Assert.Empty(result.Failures);

            // The restore is proven by the destination fingerprint even though the backup is gone,
            // and the journal is deleted.
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(oldPath, ct));
            Assert.False(File.Exists(newPath));
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            Directory.Delete(notRoot, recursive: true);
        }
    }
}
