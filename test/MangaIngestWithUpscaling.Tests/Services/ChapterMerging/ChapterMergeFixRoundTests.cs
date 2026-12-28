using System.Data.Common;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Regression coverage for the merge/revert recovery fixes: tri-state commit witness, preserved
///     revert archives with outstanding post-commit actions, merge clear-upscaled requeue, revert
///     range validation, unresolved-journal blocking and cancellation rollback.
/// </summary>
public class ChapterMergeFixRoundTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeFixRoundTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("merge-fix-round-").FullName;
        _notUpscaledRoot = Path.Combine(_root, "not-upscaled");
        _upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(_notUpscaledRoot);
        Directory.CreateDirectory(_upscaledRoot);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorRecovery_CommittedRevertJournal_DoesNotDeleteRestoredParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        await File.WriteAllTextAsync(restoredPath, "restored-part", ct);
        string mergedHash = await WriteTextAndHashAsync(mergedPath, "merged-archive", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertcommitted");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertcommitted",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 987654,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = mergedPath,
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredPath,
                            ContentHash = ContentHash.ComputeSha256Hex(
                                Encoding.UTF8.GetBytes("restored-part")
                            ),
                            Role = "RestoredPart",
                        },
                    ],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await using (ApplicationDbContext timestampDb = await _database.CreateContextAsync(ct))
        {
            Chapter restoredRow = await timestampDb.Chapters.SingleAsync(
                c => c.FileName == "Chapter 20.1.cbz" && c.MangaId == manga.Id,
                ct
            );
            restoredRow.CreatedAt = DateTime.UtcNow;
            await timestampDb.SaveChangesAsync(ct);
        }

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.True(File.Exists(restoredPath));
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_CommittedBaseInPlaceRevert_KeepsRestoredPartAndDeletesConsumedArchiveBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        int targetChapterId;
        int mangaId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            var chapter = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(chapter);
            await setup.SaveChangesAsync(ct);
            targetChapterId = chapter.Id;
            mangaId = manga.Id;
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string restoredBasePath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "committedbaseinplace.cbz"
        );
        string baseHash = await WriteTextAndHashAsync(restoredBasePath, "restored-base", ct);
        string partHash = await WriteTextAndHashAsync(restoredPartPath, "restored-part", ct);
        string consumedHash = await WriteTextAndHashAsync(backupPath, "consumed-merged", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(
            restoredBasePath,
            "committedrevertbase"
        );
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "committedrevertbase",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = targetChapterId,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = restoredBasePath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = consumedHash,
                TargetPostHash = consumedHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = targetChapterId,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = "original-base-hash",
                        PageNames = ["0000.png", "0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = "original-part-hash",
                        PageNames = ["0002.png"],
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredPartPath,
                            RelativePath = "Chapter 20.2.cbz",
                            ContentHash = partHash,
                            Role = "RestoredPart",
                        },
                    ],
                    RestoredInPlacePartHash = baseHash,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        // Simulate the committed revert: the merged chapter row was deleted and the restored base
        // chapter row was inserted at the merged archive's own relative path by the same save.
        Chapter committedTarget = await db.Chapters.SingleAsync(c => c.Id == targetChapterId, ct);
        db.Chapters.Remove(committedTarget);
        Manga restoredManga = await db.MangaSeries.SingleAsync(m => m.Id == mangaId, ct);
        db.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = restoredManga,
            }
        );
        db.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 20.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                Manga = restoredManga,
            }
        );
        await db.SaveChangesAsync(ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                library,
                heldBatch: null,
                NullLogger.Instance
            );
        ChapterMergeRecoveryResult recovery = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            heldBatch: null,
            NullLogger.Instance,
            ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, recovery.Outcome);
        Assert.True(recovery.DbCommitted);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(backupPath));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(restoredBasePath, ct));
        Assert.Equal("restored-part", await File.ReadAllTextAsync(restoredPartPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CommitWitness_UnavailableFreshDatabase_ReturnsUnknownInsteadOfNotCommitted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "missing-directory", "missing.db")}")
            .Options;
        await using var unavailable = new ApplicationDbContext(options);
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "unavailablewitness",
            Kind = ChapterMergeJournalKind.Revert,
            TargetChapterId = 42,
            LibraryRoot = _notUpscaledRoot,
            TargetFullPath = Path.Combine(_notUpscaledRoot, "Chapter 1.cbz"),
        };

        ChapterMergeDbCommitState state = await ChapterMergePendingRecovery.GetDbCommitStateAsync(
            unavailable,
            record,
            ct
        );

        Assert.Equal(ChapterMergeDbCommitState.Unknown, state);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_UnknownWitness_LeavesJournalTargetBackupAndRestoredPartsUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 20.cbz");
        string backup = Path.Combine(seriesDir, ".miwu-backup-unknown.cbz");
        string restored = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string postHash = await WriteTextAndHashAsync(target, "published-target", ct);
        string preHash = await WriteTextAndHashAsync(backup, "pre-target", ct);
        await File.WriteAllTextAsync(restored, "restored", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "unknownw");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "unknownw",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = target,
                TargetPreExisted = true,
                BackupPath = backup,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Unknown),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.False(result.DbCommitted);
        Assert.Empty(result.Actions);
        Assert.Equal("published-target", await File.ReadAllTextAsync(target, ct));
        Assert.Equal("pre-target", await File.ReadAllTextAsync(backup, ct));
        Assert.Equal("restored", await File.ReadAllTextAsync(restored, ct));
        Assert.True(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_CommittedRevertWithPreservedUpscaledArchive_RequiresHandlerBeforeFinalizing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string merged = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledMerged = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string restoredNormal1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restoredNormal2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string restoredUpscaled = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string mergedHash = await WriteTextAndHashAsync(merged, "merged", ct);
        string upscaledHash = await WriteTextAndHashAsync(upscaledMerged, "upscaled-merged", ct);
        string restoredNormal1Hash = await WriteTextAndHashAsync(
            restoredNormal1,
            "restored-normal-1",
            ct
        );
        string restoredNormal2Hash = await WriteTextAndHashAsync(
            restoredNormal2,
            "restored-normal-2",
            ct
        );
        await File.WriteAllTextAsync(restoredUpscaled, "upscaled-part", ct);
        string restoredUpscaledHash = ContentHash.ComputeSha256Hex(
            Encoding.UTF8.GetBytes("upscaled-part")
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(merged, "revertpreserve");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertpreserve",
                Kind = ChapterMergeJournalKind.Revert,
                MangaId = 1,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = merged,
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        PageNames = ["0001.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredNormal1,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredNormal1Hash,
                            Role = "RestoredPart",
                        },
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredNormal2,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                            ContentHash = restoredNormal2Hash,
                            Role = "RestoredPart",
                        },
                    ],
                    RestoredUpscaledParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredUpscaled,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredUpscaledHash,
                            Role = "RestoredUpscaledPart",
                            IsUpscaled = true,
                        },
                    ],
                    UpscaledMergedArchivePath = upscaledMerged,
                    UpscaledMergedArchiveHash = upscaledHash,
                },
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    PreserveUpscaledMergedArchive = true,
                    UpscalerProfileId = 7,
                    UpscalerMetadataPaths = [restoredUpscaled],
                    MissingUpscalePartFileNames = ["Chapter 20.2.cbz"],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        ChapterMergeRecoveryMutationGuard guard = CreatePermissiveGuard();
        ChapterMergeRecoveryResult pending = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, pending.Outcome);
        Assert.True(pending.DbCommitted);
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(upscaledMerged));
        Assert.True(File.Exists(restoredUpscaled));
        Assert.False(File.Exists(merged));

        ChapterMergeRecoveryPostCommitRequest? captured = null;
        ChapterMergeRecoveryResult finalized = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            postCommitHandler: (request, _) =>
            {
                captured = request;
                return Task.CompletedTask;
            },
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, finalized.Outcome);
        Assert.False(File.Exists(journalPath));
        Assert.True(File.Exists(upscaledMerged));
        Assert.NotNull(captured);
        Assert.Equal([restoredUpscaled], captured!.Record.PostCommit!.UpscalerMetadataPaths);
        Assert.Equal(["Chapter 20.2.cbz"], captured.Record.PostCommit.MissingUpscalePartFileNames);

        // Without the handler the journal stays and no metadata path is rewritten; the archive
        // itself is preserved in both cases.
        Assert.True(File.Exists(upscaledMerged));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RecoverAsync_CommittedMergeClearUpscaledRequeue_KeepsJournalUntilHandlerSchedules()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(target, "merged", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "clearrequeue");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "clearrequeue",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = target,
                TargetPreExisted = false,
                TargetPostHash = postHash,
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    RequiresFullUpscale = true,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        ChapterMergeRecoveryResult pending = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, pending.Outcome);
        Assert.True(pending.DbCommitted);
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(target));

        bool invoked = false;
        ChapterMergeRecoveryResult finalized = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            postCommitHandler: (request, _) =>
            {
                invoked = request.Record.PostCommit?.RequiresFullUpscale == true;
                return Task.CompletedTask;
            }
        );

        Assert.True(invoked);
        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, finalized.Outcome);
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_UnresolvedNeedsAttentionJournal_BlocksMergeWithoutMutatingParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string part1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string part2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string target = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            part1,
            [("p1.png", "A"u8.ToArray())],
            "<ComicInfo><Number>20.1</Number></ComicInfo>"
        );
        CreateCbz(
            part2,
            [("p2.png", "B"u8.ToArray())],
            "<ComicInfo><Number>20.2</Number></ComicInfo>"
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "blockedjournal");
        await File.WriteAllTextAsync(journalPath, "{ this is not valid json", ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(File.Exists(target));
        Assert.True(File.Exists(part1));
        Assert.True(File.Exists(part2));
        Assert.True(File.Exists(journalPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(2, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_CancellationDuringStaging_CleansJournalAndStagingWithNonCancelledToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string part1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string part2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string target = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            part1,
            [("p1.png", "A"u8.ToArray())],
            "<ComicInfo><Number>20.1</Number></ComicInfo>"
        );
        CreateCbz(
            part2,
            [("p2.png", "B"u8.ToArray())],
            "<ComicInfo><Number>20.2</Number></ComicInfo>"
        );

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var metadata = new CancelingMetadataService(
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            cts
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db, metadata);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, cts.Token);

        Assert.False(File.Exists(target));
        Assert.True(File.Exists(part1));
        Assert.True(File.Exists(part2));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
    }

    public static IEnumerable<object[]> InvalidRevertMetadataCases()
    {
        yield return ["gap", 3, new[] { (0, 0, "p1.png"), (2, 2, "p3.png") }];
        yield return ["overlap", 3, new[] { (0, 1, ""), (1, 2, "") }];
        yield return ["extra-page", 3, new[] { (0, 0, ""), (1, 1, "") }];
        yield return ["page-names-mismatch", 2, new[] { (0, 0, "one.png,two.png"), (1, 1, "") }];
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(InvalidRevertMetadataCases))]
    public async Task Revert_InvalidPartRangesOrPageMetadata_FailsClosedBeforeAnyWrite(
        string caseName,
        int archivePages,
        (int Start, int End, string PageNames)[] partSpecs
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter merged;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = false,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(merged);
            await setup.SaveChangesAsync(ct);
            var parts = new List<OriginalChapterPart>();
            for (int i = 0; i < partSpecs.Length; i++)
            {
                (int start, int end, string pageNames) = partSpecs[i];
                parts.Add(
                    new OriginalChapterPart
                    {
                        FileName = $"Chapter 20.{i + 1}.cbz",
                        ChapterNumber = $"20.{i + 1}",
                        StartPageIndex = start,
                        EndPageIndex = end,
                        PageNames = pageNames.Length == 0 ? [] : pageNames.Split(',').ToList(),
                    }
                );
            }

            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts = parts,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            Enumerable
                .Range(0, archivePages)
                .Select(i => ($"{i:D4}.png", Encoding.UTF8.GetBytes($"page{i}")))
                .ToList(),
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        byte[] before = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter row = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == merged.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(db);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                revertService.RevertMergedChapterAsync(row, ct)
        );
        Assert.True(
            failure.Message.Contains(
                "No files or database rows were changed",
                StringComparison.Ordinal
            ),
            caseName
        );

        Assert.Equal(before, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == merged.Id, ct));
        Assert.True(await verify.MergedChapterInfos.AnyAsync(m => m.ChapterId == merged.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_WhenMergedArchiveDeletionIsRefused_KeepsJournalAndPreservesArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter merged;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = false,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            var otherManga = new Manga { PrimaryTitle = "Other", Library = library };
            setup.MangaSeries.Add(otherManga);
            Chapter aliasingRow = new()
            {
                FileName = "Chapter 99.cbz",
                // Another manga's chapter row claims the merged archive path as its original, so
                // the post-commit boundary delete must refuse to delete it.
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = otherManga,
            };
            setup.Chapters.AddRange(merged, aliasingRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            PageNames = ["0000.png"],
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", Encoding.UTF8.GetBytes("merged"))],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter row = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == merged.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(db);

        List<Chapter> restored = await revertService.RevertMergedChapterAsync(row, ct);

        Assert.Single(restored);
        Assert.True(File.Exists(restoredPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.NotEmpty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_ExistingMergedArchiveWithExtraPage_IsRefusedUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            Chapter mergedRow = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(
                mergedRow,
                new Chapter
                {
                    FileName = "Chapter 20.3.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string newPartPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        CreateCbz(
            mergedPath,
            [
                ("0001.png", Encoding.UTF8.GetBytes("p1")),
                ("0002.png", Encoding.UTF8.GetBytes("p2")),
                ("0003.png", Encoding.UTF8.GetBytes("extra")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            newPartPath,
            [("new.png", Encoding.UTF8.GetBytes("new"))],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(newPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["20.1", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(2, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_SecondPlanApplyFailure_RollsBackFilesAndClearsTrackedChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        int secondTargetChapterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            foreach (
                string fileName in new[]
                {
                    "Chapter 20.1.cbz",
                    "Chapter 20.2.cbz",
                    "Chapter 21.1.cbz",
                    "Chapter 21.2.cbz",
                    "Chapter 30.cbz",
                }
            )
            {
                setup.Chapters.Add(
                    new Chapter
                    {
                        FileName = fileName,
                        RelativePath = Path.Combine("Test Manga", fileName),
                        Manga = manga,
                    }
                );
            }

            await setup.SaveChangesAsync(ct);
            secondTargetChapterId = await setup
                .Chapters.Where(c => c.MangaId == manga.Id && c.FileName == "Chapter 21.1.cbz")
                .Select(c => c.Id)
                .SingleAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        foreach (
            string fileName in new[]
            {
                "Chapter 20.1.cbz",
                "Chapter 20.2.cbz",
                "Chapter 21.1.cbz",
                "Chapter 21.2.cbz",
                "Chapter 30.cbz",
            }
        )
        {
            CreateCbz(
                Path.Combine(seriesDir, fileName),
                [("01.png", Encoding.UTF8.GetBytes(fileName))],
                $"<ComicInfo><Number>{ChapterNumberHelper.ExtractChapterNumber(fileName)}</Number></ComicInfo>"
            );
        }

        byte[] part211Before = await File.ReadAllBytesAsync(
            Path.Combine(seriesDir, "Chapter 21.1.cbz"),
            ct
        );

        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _database.Configure(builder);
        builder.AddInterceptors(new FailTargetApplyInterceptor(secondTargetChapterId));
        await using ApplicationDbContext db = new(builder.Options);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.False(db.ChangeTracker.HasChanges());
        Assert.DoesNotContain(db.ChangeTracker.Entries(), entry =>
            entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
        );
        Assert.Equal(0, await db.SaveChangesAsync(ct));

        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.cbz")));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 21.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.2.cbz")));
        Assert.Equal(
            part211Before,
            await File.ReadAllBytesAsync(Path.Combine(seriesDir, "Chapter 21.1.cbz"), ct)
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(5, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator retryCoordinator = CreateCoordinator(retryDb);
        Manga loadedForRetry = await retryDb
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        await retryCoordinator.ProcessExistingChapterPartsForMergingAsync(loadedForRetry, ct);

        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 21.cbz")));
        await using ApplicationDbContext retryVerify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            2,
            await retryVerify.MergedChapterInfos.CountAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_LegacyPartsKeepNullRelativePath_AndRemainMatchable()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            Chapter mergedRow = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(
                mergedRow,
                new Chapter
                {
                    FileName = "Chapter 20.3.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.jpg"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OriginalRelativePath = null,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.jpg"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OriginalRelativePath = null,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [
                ("0001.jpg", Encoding.UTF8.GetBytes("p1")),
                ("0002.jpg", Encoding.UTF8.GetBytes("p2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.3.cbz"),
            [("new.jpg", Encoding.UTF8.GetBytes("new"))],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(db);
            Manga loaded = await db
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await verify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(["20.1", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
            Assert.Null(info.OriginalParts[0].OriginalRelativePath);
            Assert.Null(info.OriginalParts[1].OriginalRelativePath);
            Assert.Equal(
                Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                info.OriginalParts[2].OriginalRelativePath
            );

            Manga setupManga = await verify.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            verify.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.4.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.4.cbz"),
                    Manga = setupManga,
                }
            );
            await verify.SaveChangesAsync(ct);
        }

        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.4.cbz"),
            [("new4.jpg", Encoding.UTF8.GetBytes("new4"))],
            "<ComicInfo><Number>20.4</Number></ComicInfo>"
        );

        await using (ApplicationDbContext secondDb = await _database.CreateContextAsync(ct))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(secondDb);
            Manga loaded = await secondDb
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        await using ApplicationDbContext finalVerify = await _database.CreateContextAsync(ct);
        MergedChapterInfo finalInfo = await finalVerify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(
            ["20.1", "20.2", "20.3", "20.4"],
            finalInfo.OriginalParts.Select(p => p.ChapterNumber)
        );
        Assert.Null(finalInfo.OriginalParts[0].OriginalRelativePath);
        Assert.Null(finalInfo.OriginalParts[1].OriginalRelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_NoOrLowercaseComicInfo_FallsBackMetadataAndRevertsSaneComicInfo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 21.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        CreateRawCbz(
            Path.Combine(seriesDir, "Chapter 20.1.cbz"),
            [("0001.jpg", Encoding.UTF8.GetBytes("p1"))]
        );
        CreateRawCbz(
            Path.Combine(seriesDir, "Chapter 20.2.cbz"),
            [
                ("0002.jpg", Encoding.UTF8.GetBytes("p2")),
                (
                    "comicinfo.xml",
                    Encoding.UTF8.GetBytes(
                        "<ComicInfo><Series>Other Series</Series><Title>Chapter 20.2</Title><Number>20.2</Number></ComicInfo>"
                    )
                ),
            ]
        );
        CreateRawCbz(
            Path.Combine(seriesDir, "Chapter 21.cbz"),
            [("later.jpg", Encoding.UTF8.GetBytes("later"))]
        );

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(db);
            Manga loaded = await db
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedPath));
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.jpg", "0001.jpg"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        XDocument mergedComicInfo = ReadZipEntryXml(mergedPath, "ComicInfo.xml");
        Assert.Equal("Test Manga", mergedComicInfo.Root!.Element("Series")!.Value);
        Assert.Equal("Chapter 20", mergedComicInfo.Root.Element("Title")!.Value);
        Assert.Equal("20", mergedComicInfo.Root.Element("Number")!.Value);

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await verify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(["20.1", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
            OriginalChapterPart first = info.OriginalParts[0];
            Assert.Equal("Test Manga", first.Metadata.Series);
            Assert.Equal("Chapter 20.1", first.Metadata.ChapterTitle);
            Assert.Equal("20.1", first.Metadata.Number);
            Assert.Null(first.OriginalComicInfoXml);
            OriginalChapterPart second = info.OriginalParts[1];
            Assert.Equal("Test Manga", second.Metadata.Series);
            Assert.Equal("Chapter 20.2", second.Metadata.ChapterTitle);
            Assert.Equal("20.2", second.Metadata.Number);
            Assert.Contains("Other Series", second.OriginalComicInfoXml);
        }

        await using (ApplicationDbContext revertDb = await _database.CreateContextAsync(ct))
        {
            Chapter merged = await revertDb
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);
            ChapterMergeRevertService revertService = CreateRevertService(revertDb);
            await revertService.RevertMergedChapterAsync(merged, ct);
        }

        string restoredFirst = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restoredSecond = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        Assert.True(File.Exists(restoredFirst));
        Assert.True(File.Exists(restoredSecond));
        XDocument firstComicInfo = ReadZipEntryXml(restoredFirst, "ComicInfo.xml");
        Assert.Equal("Test Manga", firstComicInfo.Root!.Element("Series")!.Value);
        Assert.Equal("Chapter 20.1", firstComicInfo.Root.Element("Title")!.Value);
        Assert.Equal("20.1", firstComicInfo.Root.Element("Number")!.Value);
        XDocument secondComicInfo = ReadZipEntryXml(restoredSecond, "ComicInfo.xml");
        Assert.Equal("Chapter 20.2", secondComicInfo.Root!.Element("Title")!.Value);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_SaveCommitsThenThrowsWithWitnessCommittedAndHandlerFailure_KeepsPublishedTargetAndJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, byte[] originalMergedBytes) =
            await SeedClearUpscaleMergeAsync(upscaleOnIngest: true, shouldUpscale: true, ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");

        IChapterMergeUpscaleTaskManager upscale = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscale
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException(new InvalidOperationException("handler failure")));

        await using var context = new CommitThenThrowContext(CreateOptions());
        ChapterMergeCoordinator coordinator = CreateCoordinator(context, upscale: upscale);
        Manga loaded = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.True(File.Exists(mergedPath));
        Assert.NotEqual(originalMergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        string journal = Assert.Single(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journal, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.Equal(ChapterMergeJournalKind.Merge, read.Record!.Kind);
        Assert.True(read.Record.PostCommit?.RequiresFullUpscale);
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(3, info.OriginalParts.Count);
        Assert.All(info.OriginalParts, part =>
            Assert.Equal(read.Record.OperationId, part.OperationId)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_UpscaledBaseInPlace_SaveFailure_RestoresBothPreviousTargetsAndCleansJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        UpscalerProfile profile;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = manga,
                    IsUpscaled = true,
                    UpscalerProfile = profile,
                },
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    Manga = manga,
                    IsUpscaled = true,
                    UpscalerProfile = profile,
                },
                new Chapter
                {
                    FileName = "Chapter 21.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string normalSeries = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeries = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(normalSeries);
        Directory.CreateDirectory(upscaledSeries);
        string normalBasePath = Path.Combine(normalSeries, "Chapter 20.cbz");
        string normalPartPath = Path.Combine(normalSeries, "Chapter 20.2.cbz");
        string upscaledBasePath = Path.Combine(upscaledSeries, "Chapter 20.cbz");
        string upscaledPartPath = Path.Combine(upscaledSeries, "Chapter 20.2.cbz");
        string comicBase = "<ComicInfo><Series>Test Manga</Series><Number>20</Number></ComicInfo>";
        string comicPart =
            "<ComicInfo><Series>Test Manga</Series><Number>20.2</Number></ComicInfo>";
        CreateCbz(
            normalBasePath,
            [
                ("n1.png", Encoding.UTF8.GetBytes("normal-base-1")),
                ("n2.png", Encoding.UTF8.GetBytes("normal-base-2")),
            ],
            comicBase
        );
        CreateCbz(normalPartPath, [("n3.png", Encoding.UTF8.GetBytes("normal-part"))], comicPart);
        CreateCbz(
            upscaledBasePath,
            [
                ("u1.png", Encoding.UTF8.GetBytes("upscaled-base-1")),
                ("u2.png", Encoding.UTF8.GetBytes("upscaled-base-2")),
            ],
            comicBase
        );
        CreateCbz(
            upscaledPartPath,
            [("u3.png", Encoding.UTF8.GetBytes("upscaled-part"))],
            comicPart
        );
        byte[] normalBaseBefore = await File.ReadAllBytesAsync(normalBasePath, ct);
        byte[] normalPartBefore = await File.ReadAllBytesAsync(normalPartPath, ct);
        byte[] upscaledBaseBefore = await File.ReadAllBytesAsync(upscaledBasePath, ct);
        byte[] upscaledPartBefore = await File.ReadAllBytesAsync(upscaledPartPath, ct);

        ChapterMergeJournalRecord? captured = null;
        await using (var context = new CapturingThrowingSaveContext(CreateOptions(), async () =>
            {
                string[] journals = ChapterMergeJournal
                    .EnumerateJournalFiles(_notUpscaledRoot)
                    .Concat(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot))
                    .ToArray();
                string journal = Assert.Single(journals);
                ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(
                    journal,
                    ct
                );
                Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
                captured = read.Record;
            }))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(context);
            Manga loaded = await context
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);

            // The coordinator logs and swallows the failed merge; the in-flight journal must still
            // roll both published targets back to their previous archives.
            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.NotNull(captured);
        Assert.True(captured!.TargetPreExisted);
        Assert.NotNull(captured.BackupPath);
        Assert.NotNull(captured.Upscaled);
        Assert.True(captured.Upscaled!.TargetPreExisted);
        Assert.NotNull(captured.Upscaled.BackupPath);
        Assert.True(
            ArchiveFileSafety.PathsAreExactlyEqual(
                captured.Upscaled.TargetFullPath,
                upscaledBasePath
            )
        );
        Assert.NotNull(captured.ResultingOriginalParts);
        Assert.Contains(captured.ResultingOriginalParts!, part =>
            part.OriginalChapterId is int id
            && id > 0
            && string.Equals(
                part.OriginalRelativePath,
                Path.Combine("Test Manga", "Chapter 20.cbz"),
                StringComparison.Ordinal
            )
            && !string.IsNullOrWhiteSpace(part.ContentHash)
        );
        Assert.DoesNotContain(captured.Upscaled.ConsumedFiles, file =>
            ArchiveFileSafety.PathsAreExactlyEqual(file.FullPath, upscaledBasePath)
        );
        Assert.DoesNotContain(captured.ConsumedFiles, file =>
            ArchiveFileSafety.PathsAreExactlyEqual(file.FullPath, normalBasePath)
        );

        Assert.Equal(normalBaseBefore, await File.ReadAllBytesAsync(normalBasePath, ct));
        Assert.Equal(upscaledBaseBefore, await File.ReadAllBytesAsync(upscaledBasePath, ct));
        Assert.Equal(normalPartBefore, await File.ReadAllBytesAsync(normalPartPath, ct));
        Assert.Equal(upscaledPartBefore, await File.ReadAllBytesAsync(upscaledPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        foreach (string directory in new[] { normalSeries, upscaledSeries })
        {
            Assert.DoesNotContain(Directory.GetFiles(directory), path =>
                path.EndsWith(".tmp", StringComparison.Ordinal)
                || Path.GetFileName(path)
                    .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
            );
        }

        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_upscaledRoot));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            ["Chapter 20.2.cbz", "Chapter 20.cbz", "Chapter 21.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .OrderBy(c => c.FileName)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorMerge_SaveThrowsBeforeCommitWithUnknownWitness_DoesNotRollbackPublishedTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, byte[] originalMergedBytes) =
            await SeedClearUpscaleMergeAsync(upscaleOnIngest: true, shouldUpscale: true, ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");

        var interceptor = new FailWitnessAfterSaveInterceptor();
        var options = CreateOptions(interceptor);
        await using (var context = new ThrowingSaveWithUnknownWitnessContext(options, interceptor))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(context);
            Manga loaded = await context
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);

            await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);
        }

        Assert.True(File.Exists(mergedPath));
        Assert.NotEqual(originalMergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.NotEmpty(Directory.GetFiles(seriesDir, TempSiblingPath.BackupSafetyPrefix + "*"));
        Assert.Single(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.All(info.OriginalParts, part => Assert.Null(part.OperationId));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_MissingDestinationDirectories_SaveFailure_RollsBackTargetAndRemovesCreatedDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(ingestRoot);
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
                IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            };
            manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesDir = Path.Combine(ingestRoot, "New Series");
        Directory.CreateDirectory(ingestSeriesDir);
        string part1 = Path.Combine(ingestSeriesDir, "Chapter 20.1.cbz");
        string part2 = Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz");
        string part3 = Path.Combine(ingestSeriesDir, "Chapter 21.cbz");
        CreateCbz(
            part1,
            [("0001.png", Encoding.UTF8.GetBytes("p1"))],
            "<ComicInfo><Series>New Series</Series><Number>20.1</Number></ComicInfo>"
        );
        CreateCbz(
            part2,
            [("0002.png", Encoding.UTF8.GetBytes("p2"))],
            "<ComicInfo><Series>New Series</Series><Number>20.2</Number></ComicInfo>"
        );
        CreateCbz(
            part3,
            [("0003.png", Encoding.UTF8.GetBytes("p3"))],
            "<ComicInfo><Series>New Series</Series><Number>21</Number></ComicInfo>"
        );
        byte[] part1Before = await File.ReadAllBytesAsync(part1, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2, ct);
        byte[] part3Before = await File.ReadAllBytesAsync(part3, ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "New Series");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string preExistingDir = Path.Combine(_notUpscaledRoot, "Existing Series");
        Directory.CreateDirectory(preExistingDir);
        string preExistingFile = Path.Combine(preExistingDir, "keep.txt");
        await File.WriteAllTextAsync(preExistingFile, "pre-existing", ct);

        ChapterMergeJournalRecord? capturedRecord = null;
        await using (var context = new CapturingThrowingSaveContext(CreateOptions(), async () =>
            {
                string journal = Assert.Single(
                    ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
                );
                ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(
                    journal,
                    ct
                );
                Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
                capturedRecord = read.Record;
            }))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(context);
            Library loadedLibrary = await context
                .Libraries.Include(l => l.IngestPaths)
                .Include(l => l.FilterRules)
                .Include(l => l.RenameRules)
                .SingleAsync(l => l.Id == library.Id, ct);
            Manga loadedManga = await context
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);

            ChapterMergeIngestMergeResult result = await coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                [
                    new ChapterMergeIngestCandidate(
                        "Chapter 20.1.cbz",
                        Path.Combine("New Series", "Chapter 20.1.cbz"),
                        part1,
                        "20.1",
                        new ExtractedMetadata("New Series", "Chapter 20.1", "20.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 20.2.cbz",
                        Path.Combine("New Series", "Chapter 20.2.cbz"),
                        part2,
                        "20.2",
                        new ExtractedMetadata("New Series", "Chapter 20.2", "20.2")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 21.cbz",
                        Path.Combine("New Series", "Chapter 21.cbz"),
                        part3,
                        "21",
                        new ExtractedMetadata("New Series", "Chapter 21", "21")
                    ),
                ],
                [ingestRoot],
                ct
            );

            Assert.True(
                result.ExecutionAttempted,
                $"Merges={result.Merges.Count}; Handled={string.Join(",", result.HandledSourcePaths)}; Conflicts={string.Join(" | ", result.Conflicts.Select(c => $"{c.Kind}:{c.Reason}"))}"
            );
            Assert.Empty(result.Merges);
        }

        Assert.NotNull(capturedRecord);
        Assert.NotNull(capturedRecord!.CreatedDirectories);
        Assert.Contains(
            Path.GetFullPath(seriesDir),
            capturedRecord.CreatedDirectories!.Select(Path.GetFullPath)
        );
        Assert.False(File.Exists(targetPath));
        Assert.False(Directory.Exists(seriesDir));
        Assert.True(Directory.Exists(preExistingDir));
        Assert.Equal("pre-existing", await File.ReadAllTextAsync(preExistingFile, ct));
        Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1, ct));
        Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2, ct));
        Assert.Equal(part3Before, await File.ReadAllBytesAsync(part3, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(ingestRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_MissingDestinationDirectories_SiblingPlansShareCreatedDirectory_SaveFailureRollsBackLastTargetAndCleansDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(ingestRoot);
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
                IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            };
            manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesDir = Path.Combine(ingestRoot, "New Series");
        Directory.CreateDirectory(ingestSeriesDir);
        string part201 = Path.Combine(ingestSeriesDir, "Chapter 20.1.cbz");
        string part202 = Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz");
        string part211 = Path.Combine(ingestSeriesDir, "Chapter 21.1.cbz");
        string part212 = Path.Combine(ingestSeriesDir, "Chapter 21.2.cbz");
        string latestPart = Path.Combine(ingestSeriesDir, "Chapter 30.cbz");
        CreateCbz(
            part201,
            [("0001.png", Encoding.UTF8.GetBytes("p201"))],
            "<ComicInfo><Series>New Series</Series><Number>20.1</Number></ComicInfo>"
        );
        CreateCbz(
            part202,
            [("0002.png", Encoding.UTF8.GetBytes("p202"))],
            "<ComicInfo><Series>New Series</Series><Number>20.2</Number></ComicInfo>"
        );
        CreateCbz(
            part211,
            [("0003.png", Encoding.UTF8.GetBytes("p211"))],
            "<ComicInfo><Series>New Series</Series><Number>21.1</Number></ComicInfo>"
        );
        CreateCbz(
            part212,
            [("0004.png", Encoding.UTF8.GetBytes("p212"))],
            "<ComicInfo><Series>New Series</Series><Number>21.2</Number></ComicInfo>"
        );
        CreateCbz(
            latestPart,
            [("0030.png", Encoding.UTF8.GetBytes("p30"))],
            "<ComicInfo><Series>New Series</Series><Number>30</Number></ComicInfo>"
        );
        byte[][] sourcesBefore = await Task.WhenAll(
            File.ReadAllBytesAsync(part201, ct),
            File.ReadAllBytesAsync(part202, ct),
            File.ReadAllBytesAsync(part211, ct),
            File.ReadAllBytesAsync(part212, ct),
            File.ReadAllBytesAsync(latestPart, ct)
        );
        string seriesDir = Path.Combine(_notUpscaledRoot, "New Series");
        string target20 = Path.Combine(seriesDir, "Chapter 20.cbz");
        string target21 = Path.Combine(seriesDir, "Chapter 21.cbz");
        string preExistingDir = Path.Combine(_notUpscaledRoot, "Existing Series");
        Directory.CreateDirectory(preExistingDir);
        string preExistingFile = Path.Combine(preExistingDir, "keep.txt");
        await File.WriteAllTextAsync(preExistingFile, "pre-existing", ct);

        var capturedRecords = new List<ChapterMergeJournalRecord>();
        await using (var context = new CapturingThrowingSaveContext(CreateOptions(), async () =>
            {
                IReadOnlyList<string> journals = ChapterMergeJournal.EnumerateJournalFiles(
                    _notUpscaledRoot
                );
                Assert.Equal(2, journals.Count);
                foreach (string journal in journals)
                {
                    ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(
                        journal,
                        ct
                    );
                    Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
                    capturedRecords.Add(read.Record!);
                }
            }))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(context);
            Library loadedLibrary = await context
                .Libraries.Include(l => l.IngestPaths)
                .Include(l => l.FilterRules)
                .Include(l => l.RenameRules)
                .SingleAsync(l => l.Id == library.Id, ct);
            Manga loadedManga = await context
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);

            ChapterMergeIngestMergeResult result = await coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                [
                    new ChapterMergeIngestCandidate(
                        "Chapter 20.1.cbz",
                        Path.Combine("New Series", "Chapter 20.1.cbz"),
                        part201,
                        "20.1",
                        new ExtractedMetadata("New Series", "Chapter 20.1", "20.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 20.2.cbz",
                        Path.Combine("New Series", "Chapter 20.2.cbz"),
                        part202,
                        "20.2",
                        new ExtractedMetadata("New Series", "Chapter 20.2", "20.2")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 21.1.cbz",
                        Path.Combine("New Series", "Chapter 21.1.cbz"),
                        part211,
                        "21.1",
                        new ExtractedMetadata("New Series", "Chapter 21.1", "21.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 21.2.cbz",
                        Path.Combine("New Series", "Chapter 21.2.cbz"),
                        part212,
                        "21.2",
                        new ExtractedMetadata("New Series", "Chapter 21.2", "21.2")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 30.cbz",
                        Path.Combine("New Series", "Chapter 30.cbz"),
                        latestPart,
                        "30",
                        new ExtractedMetadata("New Series", "Chapter 30", "30")
                    ),
                ],
                [ingestRoot],
                ct
            );

            Assert.True(
                result.ExecutionAttempted,
                $"Merges={result.Merges.Count}; Handled={string.Join(",", result.HandledSourcePaths)}; Conflicts={string.Join(" | ", result.Conflicts.Select(c => $"{c.Kind}:{c.Reason}"))}"
            );
            Assert.Empty(result.Merges);
        }

        Assert.Equal(2, capturedRecords.Count);
        // Both sibling journals record the shared new directory even though only the first staging
        // plan actually created it.
        Assert.All(capturedRecords, record =>
        {
            Assert.NotNull(record.CreatedDirectories);
            Assert.Contains(
                Path.GetFullPath(seriesDir),
                record.CreatedDirectories!.Select(Path.GetFullPath)
            );
        });
        Assert.False(File.Exists(target20));
        Assert.False(File.Exists(target21));
        Assert.False(Directory.Exists(seriesDir));
        Assert.True(Directory.Exists(preExistingDir));
        Assert.Equal("pre-existing", await File.ReadAllTextAsync(preExistingFile, ct));
        Assert.Equal(sourcesBefore[0], await File.ReadAllBytesAsync(part201, ct));
        Assert.Equal(sourcesBefore[1], await File.ReadAllBytesAsync(part202, ct));
        Assert.Equal(sourcesBefore[2], await File.ReadAllBytesAsync(part211, ct));
        Assert.Equal(sourcesBefore[3], await File.ReadAllBytesAsync(part212, ct));
        Assert.Equal(sourcesBefore[4], await File.ReadAllBytesAsync(latestPart, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(ingestRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_MissingDestinationDirectories_SecondPlanPublishFailsWhileThirdPlanStagingTempExists_CleansCreatedDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(ingestRoot);
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
                IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            };
            manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesDir = Path.Combine(ingestRoot, "New Series");
        Directory.CreateDirectory(ingestSeriesDir);
        string[] parts = new string[6];
        for (int group = 20; group <= 22; group++)
        {
            int index = (group - 20) * 2;
            parts[index] = Path.Combine(ingestSeriesDir, $"Chapter {group}.1.cbz");
            parts[index + 1] = Path.Combine(ingestSeriesDir, $"Chapter {group}.2.cbz");
            CreateCbz(
                parts[index],
                [($"000{index + 1}.png", Encoding.UTF8.GetBytes($"p{group}.1"))],
                $"<ComicInfo><Series>New Series</Series><Number>{group}.1</Number></ComicInfo>"
            );
            CreateCbz(
                parts[index + 1],
                [($"000{index + 2}.png", Encoding.UTF8.GetBytes($"p{group}.2"))],
                $"<ComicInfo><Series>New Series</Series><Number>{group}.2</Number></ComicInfo>"
            );
        }

        string latestPart = Path.Combine(ingestSeriesDir, "Chapter 30.cbz");
        CreateCbz(
            latestPart,
            [("0030.png", Encoding.UTF8.GetBytes("p30"))],
            "<ComicInfo><Series>New Series</Series><Number>30</Number></ComicInfo>"
        );
        string[] allParts = [.. parts, latestPart];
        byte[][] sourcesBefore = await Task.WhenAll(
            allParts.Select(part => File.ReadAllBytesAsync(part, ct))
        );
        string seriesDir = Path.Combine(_notUpscaledRoot, "New Series");

        int preflightInvocations = 0;
        bool thirdPlanStagingTempExisted = false;
        bool firstTargetExisted = false;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            ChapterMergeCoordinator coordinator = CreateCoordinator(db);
            Library loadedLibrary = await db
                .Libraries.Include(l => l.IngestPaths)
                .Include(l => l.FilterRules)
                .Include(l => l.RenameRules)
                .SingleAsync(l => l.Id == library.Id, ct);
            Manga loadedManga = await db
                .MangaSeries.Include(m => m.Library)
                .Include(m => m.Chapters)
                .SingleAsync(m => m.Id == manga.Id, ct);

            var candidates = new List<ChapterMergeIngestCandidate>();
            foreach (string part in allParts)
            {
                string fileName = Path.GetFileName(part);
                string number = fileName
                    .Replace("Chapter ", string.Empty)
                    .Replace(".cbz", string.Empty);
                candidates.Add(
                    new ChapterMergeIngestCandidate(
                        fileName,
                        Path.Combine("New Series", fileName),
                        part,
                        number,
                        new ExtractedMetadata("New Series", $"Chapter {number}", number)
                    )
                );
            }

            using (
                ChapterMergeJournaledWriter.BeginAfterJournaledSourcePreflightHookForTest(_ =>
                {
                    preflightInvocations++;
                    if (preflightInvocations != 2)
                    {
                        return;
                    }

                    thirdPlanStagingTempExisted =
                        Directory.Exists(seriesDir)
                        && Directory
                            .EnumerateFiles(seriesDir)
                            .Any(path =>
                                path.EndsWith(".tmp", StringComparison.Ordinal)
                                && Path.GetFileName(path)
                                    .StartsWith(".Chapter 22.", StringComparison.Ordinal)
                            );
                    firstTargetExisted = File.Exists(Path.Combine(seriesDir, "Chapter 20.cbz"));
                    throw new IOException("injected failure while publishing the second plan");
                })
            )
            {
                ChapterMergeIngestMergeResult result =
                    await coordinator.MergeIngestedChapterPartsAsync(
                        loadedLibrary,
                        loadedManga,
                        candidates,
                        [ingestRoot],
                        ct
                    );

                Assert.True(result.ExecutionAttempted);
                Assert.Empty(result.Merges);
            }
        }

        Assert.Equal(2, preflightInvocations);
        Assert.True(thirdPlanStagingTempExisted);
        Assert.True(firstTargetExisted);
        foreach (int group in new[] { 20, 21, 22 })
        {
            Assert.False(File.Exists(Path.Combine(seriesDir, $"Chapter {group}.cbz")));
        }

        Assert.False(Directory.Exists(seriesDir));
        for (int i = 0; i < allParts.Length; i++)
        {
            Assert.Equal(sourcesBefore[i], await File.ReadAllBytesAsync(allParts[i], ct));
        }

        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.True(Directory.Exists(_notUpscaledRoot));
        Assert.True(Directory.Exists(ingestRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_MissingDestinationDirectories_SuccessfulPublish_KeepsCreatedDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(ingestRoot);
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
                IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            };
            manga = new Manga
            {
                PrimaryTitle = "New Series",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesDir = Path.Combine(ingestRoot, "New Series");
        Directory.CreateDirectory(ingestSeriesDir);
        string part1 = Path.Combine(ingestSeriesDir, "Chapter 20.1.cbz");
        string part2 = Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz");
        string part3 = Path.Combine(ingestSeriesDir, "Chapter 21.cbz");
        CreateCbz(
            part1,
            [("0001.png", Encoding.UTF8.GetBytes("p1"))],
            "<ComicInfo><Series>New Series</Series><Number>20.1</Number></ComicInfo>"
        );
        CreateCbz(
            part2,
            [("0002.png", Encoding.UTF8.GetBytes("p2"))],
            "<ComicInfo><Series>New Series</Series><Number>20.2</Number></ComicInfo>"
        );
        CreateCbz(
            part3,
            [("0003.png", Encoding.UTF8.GetBytes("p3"))],
            "<ComicInfo><Series>New Series</Series><Number>21</Number></ComicInfo>"
        );
        string seriesDir = Path.Combine(_notUpscaledRoot, "New Series");
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .Include(l => l.FilterRules)
            .Include(l => l.RenameRules)
            .SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergeIngestMergeResult result = await coordinator.MergeIngestedChapterPartsAsync(
            loadedLibrary,
            loadedManga,
            [
                new ChapterMergeIngestCandidate(
                    "Chapter 20.1.cbz",
                    Path.Combine("New Series", "Chapter 20.1.cbz"),
                    part1,
                    "20.1",
                    new ExtractedMetadata("New Series", "Chapter 20.1", "20.1")
                ),
                new ChapterMergeIngestCandidate(
                    "Chapter 20.2.cbz",
                    Path.Combine("New Series", "Chapter 20.2.cbz"),
                    part2,
                    "20.2",
                    new ExtractedMetadata("New Series", "Chapter 20.2", "20.2")
                ),
                new ChapterMergeIngestCandidate(
                    "Chapter 21.cbz",
                    Path.Combine("New Series", "Chapter 21.cbz"),
                    part3,
                    "21",
                    new ExtractedMetadata("New Series", "Chapter 21", "21")
                ),
            ],
            [ingestRoot],
            ct
        );

        Assert.True(
            result.ExecutionAttempted,
            $"Merges={result.Merges.Count}; Handled={string.Join(",", result.HandledSourcePaths)}; Conflicts={string.Join(" | ", result.Conflicts.Select(c => $"{c.Kind}:{c.Reason}"))}"
        );
        Assert.Single(result.Merges);
        Assert.True(File.Exists(targetPath));
        Assert.True(Directory.Exists(seriesDir));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_SaveThrowsWithUnknownWitness_LeavesRestoredPartsJournalAndMergedArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Manga manga, Chapter merged, byte[] mergedBefore) = await SeedSimpleMergedChapterAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");

        var interceptor = new FailWitnessAfterSaveInterceptor();
        var options = CreateOptions(interceptor);
        await using (var context = new ThrowingSaveWithUnknownWitnessContext(options, interceptor))
        {
            Chapter row = await context
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .SingleAsync(c => c.Id == merged.Id, ct);
            ChapterMergeRevertService revertService = CreateRevertService(context);

            await Assert.ThrowsAsync<IOException>(() =>
                revertService.RevertMergedChapterAsync(row, ct)
            );
        }

        Assert.True(File.Exists(restoredPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Single(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == merged.Id, ct));
        Assert.False(await verify.Chapters.AnyAsync(c => c.FileName == "Chapter 20.1.cbz", ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_SaveCommitsThenThrowsWithWitnessCommitted_RollsForward()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Manga manga, Chapter merged, _) = await SeedSimpleMergedChapterAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");

        await using var context = new CommitThenThrowContext(CreateOptions());
        Chapter row = await context
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == merged.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(context);

        List<Chapter> restored = await revertService.RevertMergedChapterAsync(row, ct);

        Assert.Single(restored);
        Assert.True(File.Exists(restoredPath));
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == merged.Id, ct));
        Assert.True(await verify.Chapters.AnyAsync(c => c.FileName == "Chapter 20.1.cbz", ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlannerMerge_WhenTargetPathAliasesAnotherChaptersProtectedOriginal_RefusesWithoutWriteOrDbChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            var otherManga = new Manga { PrimaryTitle = "Other Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.AddRange(manga, otherManga);
            Chapter mergedRow = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(
                mergedRow,
                new Chapter
                {
                    FileName = "Chapter 20.3.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = otherManga,
                }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        CreateCbz(
            mergedPath,
            [
                ("0001.png", Encoding.UTF8.GetBytes("p1")),
                ("0002.png", Encoding.UTF8.GetBytes("p2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            partPath,
            [("new.png", Encoding.UTF8.GetBytes("new"))],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(partPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["20.1", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlannerMerge_WhenExistingMergedSeriesDirectoryIsSymlinkToAnotherSeries_RefusesAndPreserves()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            var otherManga = new Manga { PrimaryTitle = "Other Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.AddRange(manga, otherManga);
            Chapter mergedRow = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(
                mergedRow,
                new Chapter
                {
                    FileName = "Chapter 20.3.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Other Manga", "Chapter 20.cbz"),
                    Manga = otherManga,
                }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string realSeriesDir = Path.Combine(_notUpscaledRoot, "Other Manga");
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(realSeriesDir);
        string mergedPath = Path.Combine(realSeriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(realSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(
            mergedPath,
            [
                ("0001.png", Encoding.UTF8.GetBytes("p1")),
                ("0002.png", Encoding.UTF8.GetBytes("p2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            partPath,
            [("new.png", Encoding.UTF8.GetBytes("new"))],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );
        try
        {
            Directory.CreateSymbolicLink(seriesDir, realSeriesDir);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(partPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(realSeriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlannerMerge_WhenSeriesDirectoryIsContainedSymlink_MergesIntoTheSameLibrary()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 21.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string realSeriesDir = Path.Combine(_notUpscaledRoot, "real-series");
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(realSeriesDir);
        try
        {
            Directory.CreateSymbolicLink(seriesDir, realSeriesDir);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        CreateCbz(
            Path.Combine(realSeriesDir, "Chapter 20.cbz"),
            [
                ("base1.png", Encoding.UTF8.GetBytes("base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("base-2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(realSeriesDir, "Chapter 20.2.cbz"),
            [("part.png", Encoding.UTF8.GetBytes("part-1"))],
            "<ComicInfo><Number>20.2</Number></ComicInfo>"
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.cbz")));
        Assert.False(File.Exists(Path.Combine(realSeriesDir, "Chapter 20.2.cbz")));
        using (ZipArchive archive = ZipFile.OpenRead(Path.Combine(seriesDir, "Chapter 20.cbz")))
        {
            Assert.Equal(
                3,
                archive.Entries.Count(entry =>
                    !entry.FullName.EndsWith('/')
                    && ImageConstants.IsSupportedImageFileName(entry.Name)
                )
            );
        }

        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(realSeriesDir));
        foreach (string directory in new[] { realSeriesDir, seriesDir })
        {
            Assert.DoesNotContain(Directory.GetFiles(directory), path =>
                path.EndsWith(".tmp", StringComparison.Ordinal)
                || Path.GetFileName(path)
                    .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
            );
        }

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter kept = await verify
            .Chapters.Include(c => c.Manga)
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz", ct);
        Assert.Equal(Path.Combine("Test Manga", "Chapter 20.cbz"), kept.RelativePath);
        MergedChapterInfo info = await verify.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == kept.Id,
            ct
        );
        Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlannerMerge_WhenSeriesDirectorySymlinkEscapesLibraryRoot_RefusesAndPreservesOutsideFiles()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 21.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                    Manga = manga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string outsideSeriesDir = Path.Combine(_root, "outside-series");
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(outsideSeriesDir);
        try
        {
            Directory.CreateSymbolicLink(seriesDir, outsideSeriesDir);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string outsideTarget = Path.Combine(outsideSeriesDir, "Chapter 20.cbz");
        string outsidePart = Path.Combine(outsideSeriesDir, "Chapter 20.2.cbz");
        CreateCbz(
            outsideTarget,
            [
                ("base1.png", Encoding.UTF8.GetBytes("base-1")),
                ("base2.png", Encoding.UTF8.GetBytes("base-2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            outsidePart,
            [("part.png", Encoding.UTF8.GetBytes("part-1"))],
            "<ComicInfo><Number>20.2</Number></ComicInfo>"
        );
        byte[] targetBefore = await File.ReadAllBytesAsync(outsideTarget, ct);
        byte[] partBefore = await File.ReadAllBytesAsync(outsidePart, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(outsideTarget, ct));
        Assert.Equal(partBefore, await File.ReadAllBytesAsync(outsidePart, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(outsideSeriesDir));
        Assert.DoesNotContain(Directory.GetFiles(outsideSeriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PlannerMerge_WhenUpscaledTargetIsAnotherChaptersProtectedOriginal_RefusesWithoutWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            var otherManga = new Manga { PrimaryTitle = "Other Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.AddRange(manga, otherManga);
            Chapter mergedRow = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(
                mergedRow,
                new Chapter
                {
                    FileName = "Chapter 20.3.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                    Manga = manga,
                },
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("..", "upscaled", "Test Manga", "Chapter 20.cbz"),
                    Manga = otherManga,
                }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = mergedRow.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(seriesDir, "Chapter 20.3.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [
                ("0001.png", Encoding.UTF8.GetBytes("p1")),
                ("0002.png", Encoding.UTF8.GetBytes("p2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            partPath,
            [("new.png", Encoding.UTF8.GetBytes("new"))],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );
        CreateCbz(
            upscaledTargetPath,
            [("0001.png", Encoding.UTF8.GetBytes("protected-upscaled-original"))],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        byte[] upscaledBefore = await File.ReadAllBytesAsync(upscaledTargetPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(loaded, ct);

        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(upscaledBefore, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.True(File.Exists(partPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot));
        Assert.DoesNotContain(Directory.GetFiles(seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_BoundaryRefusedAliasedArchive_RecordsPreserveFlagAndRecoveryKeepsArchiveAndClearsJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter merged;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = false,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            var otherManga = new Manga { PrimaryTitle = "Other", Library = library };
            setup.MangaSeries.Add(otherManga);
            Chapter aliasingRow = new()
            {
                FileName = "Chapter 99.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = otherManga,
            };
            setup.Chapters.AddRange(merged, aliasingRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            PageNames = ["0000.png"],
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", Encoding.UTF8.GetBytes("merged"))],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter row = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == merged.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(db);
        await revertService.RevertMergedChapterAsync(row, ct);

        string journalPath = Assert.Single(
            ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
        );
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.True(read.Record!.PostCommit?.PreserveMergedArchive);
        Assert.True(read.Record.PostCommit?.MergedArchiveDeleteRefused);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        ChapterMergeRecoveryResult recovery = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (record, token) =>
                ChapterMergePendingRecovery.GetDbCommitStateAsync(verify, record, token),
            cancellationToken: ct
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, recovery.Outcome);
        Assert.False(File.Exists(journalPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.DoesNotContain(recovery.Actions, action =>
            action.Kind
                is ChapterMergeRecoveryActionKind.DeleteMergedArchive
                    or ChapterMergeRecoveryActionKind.DeleteUpscaledMergedArchive
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Revert_BoundaryRefusedAliasedArchive_WhenCallerTokenCancelledDuringRefusal_StillRecordsPreserveFlag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter merged;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = false,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            var otherManga = new Manga { PrimaryTitle = "Other", Library = library };
            setup.MangaSeries.Add(otherManga);
            Chapter aliasingRow = new()
            {
                FileName = "Chapter 99.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = otherManga,
            };
            setup.Chapters.AddRange(merged, aliasingRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            PageNames = ["0000.png"],
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", Encoding.UTF8.GetBytes("merged"))],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter row = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == merged.Id, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            logger: new CancelOnPreserveLogLogger(cts)
        );

        List<Chapter> restored = await revertService.RevertMergedChapterAsync(row, cts.Token);

        Assert.Single(restored);
        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        string journalPath = Assert.Single(
            ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
        );
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.True(read.Record!.PostCommit?.PreserveMergedArchive);
        Assert.True(read.Record.PostCommit?.MergedArchiveDeleteRefused);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SharedRecoveryHandler_CommittedMergeRequiresFullUpscale_QueuesFullUpscaleAndClearsJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(target);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = target.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "mergerequeue");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "mergerequeue",
                Kind = ChapterMergeJournalKind.Merge,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = postHash,
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    RequiresFullUpscale = true,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var manager = CreateRealUpscaleTaskManager(db, taskQueue);
        var shared = CreateSharedRecoveryService(db, manager, taskQueue);

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            postCommitHandler: shared.HandleAsync
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.False(File.Exists(journalPath));
        Assert.True(File.Exists(targetPath));
        await using (ApplicationDbContext verifyDb = await _database.CreateContextAsync(ct))
        {
            List<PersistedTask> tasks = await verifyDb
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            Assert.Contains(tasks, task =>
                task.Data is UpscalePagesTask pageTask
                && pageTask.ChapterId == target.Id
                && task.Status == PersistedTaskStatus.Pending
            );
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SharedRecoveryHandler_CommittedMergeRequiresFullUpscale_WithStripDetection_CallsDetectionOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.DetectAndApply,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(target);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = target.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "mergesplit");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "mergesplit",
                Kind = ChapterMergeJournalKind.Merge,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = postHash,
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    RequiresFullUpscale = true,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        splitCoordinator
            .EnqueueDetectionIfPlausibleAsync(
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                await taskQueue.EnqueueAsync(
                    new DetectSplitCandidatesTask(
                        callInfo.ArgAt<int>(0),
                        SplitDetectionService.CURRENT_DETECTOR_VERSION
                    )
                );
                return true;
            });
        var manager = CreateRealUpscaleTaskManager(db, taskQueue, splitCoordinator);
        var shared = CreateSharedRecoveryService(db, manager, taskQueue);

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            postCommitHandler: shared.HandleAsync
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.False(File.Exists(journalPath));
        await splitCoordinator
            .Received(1)
            .EnqueueDetectionIfPlausibleAsync(
                target.Id,
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            );
        await taskQueue
            .Received(1)
            .EnqueueAsync(Arg.Is<DetectSplitCandidatesTask>(task => task.ChapterId == target.Id));
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SharedRecoveryHandler_CommittedRevert_WritesUpscalerJsonQueuesMissingPartAndClearsJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter missingPart;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Revert Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.UpscalerProfiles.Add(profile);
            missingPart = new Chapter
            {
                FileName = "Chapter 20.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(missingPart);
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredNormalPath1 = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restoredNormalPath2 = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string restoredUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string restoredNormalHash1 = await WriteTextAndHashAsync(
            restoredNormalPath1,
            "normal-part-1",
            ct
        );
        string restoredNormalHash2 = await WriteTextAndHashAsync(
            restoredNormalPath2,
            "normal-part-2",
            ct
        );
        CreateCbz(
            restoredUpscaledPath,
            [("0001.png", Encoding.UTF8.GetBytes("upscaled-page"))],
            "<ComicInfo><Number>20.1</Number></ComicInfo>"
        );
        string restoredUpscaledHash = await ContentHash.ComputeSha256HexAsync(
            restoredUpscaledPath,
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "revertdispatch");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertdispatch",
                Kind = ChapterMergeJournalKind.Revert,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetPreExisted = true,
                TargetPreHash = "missing-before-revert",
                TargetPostHash = "missing-before-revert",
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        PageNames = ["0001.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredNormalPath1,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredNormalHash1,
                            Role = "RestoredPart",
                        },
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredNormalPath2,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                            ContentHash = restoredNormalHash2,
                            Role = "RestoredPart",
                        },
                    ],
                    RestoredUpscaledParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredUpscaledPath,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredUpscaledHash,
                            Role = "RestoredUpscaledPart",
                            IsUpscaled = true,
                        },
                    ],
                },
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    UpscalerProfileId = profile.Id,
                    UpscalerMetadataPaths = [restoredUpscaledPath],
                    MissingUpscalePartFileNames = ["Chapter 20.2.cbz"],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        IChapterMergeUpscaleTaskManager upscale = Substitute.For<IChapterMergeUpscaleTaskManager>();
        var shared = CreateSharedRecoveryService(db, upscale, taskQueue);

        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                library,
                heldBatch: null,
                NullLogger.Instance
            );

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            postCommitHandler: shared.HandleAsync,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.False(File.Exists(journalPath));
        using (ZipArchive archive = ZipFile.OpenRead(restoredUpscaledPath))
        {
            Assert.Contains(archive.Entries, entry => entry.FullName == "upscaler.json");
        }

        await using (ApplicationDbContext verifyDb = await _database.CreateContextAsync(ct))
        {
            List<PersistedTask> tasks = await verifyDb
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            Assert.Contains(tasks, task =>
                task.Data is UpscalePagesTask pageTask
                && pageTask.ChapterId == missingPart.Id
                && task.Status == PersistedTaskStatus.Pending
            );
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SharedRecoveryHandler_OutstandingActionFailure_KeepsJournalNeedsAttention()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Missing Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string missingMetadataPath = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "reverthandlerfail");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "reverthandlerfail",
                Kind = ChapterMergeJournalKind.Revert,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetPreExisted = false,
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    UpscalerProfileId = profile.Id,
                    UpscalerMetadataPaths = [missingMetadataPath],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        IChapterMergeUpscaleTaskManager upscale = Substitute.For<IChapterMergeUpscaleTaskManager>();
        var shared = CreateSharedRecoveryService(db, upscale, taskQueue);

        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.Committed),
            cancellationToken: ct,
            postCommitHandler: shared.HandleAsync
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.True(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StartupRecovery_CommittedMergeRequiresFullUpscale_DispatchesSharedHandlerAndClearsJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Startup Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(target);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = target.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            OperationId = "startuprequeue",
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "startup-merged", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "startuprequeue");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "startuprequeue",
                Kind = ChapterMergeJournalKind.Merge,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = postHash,
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    RequiresFullUpscale = true,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        IChapterMergeUpscaleTaskManager upscale = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscale
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _database.CreateContext());
        services.AddScoped(_ => upscale);
        services.AddScoped(_ => (ITaskQueue)Substitute.For<ITaskQueue>());
        services.AddScoped(_ => Substitute.For<IUpscalerJsonHandlingService>());
        services.AddTestUnifiedTaskScheduler();
        services.AddScoped<
            IChapterMergePostCommitRecoveryService,
            ChapterMergePostCommitRecoveryService
        >();
        services.AddScoped<
            IChapterMergeJournalStartupRecovery,
            ChapterMergeJournalStartupRecovery
        >();
        await using ServiceProvider provider = services.BuildServiceProvider();
        using (IServiceScope scope = provider.CreateScope())
        {
            IChapterMergeJournalStartupRecovery recovery =
                scope.ServiceProvider.GetRequiredService<IChapterMergeJournalStartupRecovery>();
            await recovery.RecoverPendingJournalsAsync(ct);
        }

        Assert.False(File.Exists(journalPath));
        Assert.True(File.Exists(targetPath));
        await upscale
            .Received(1)
            .HandleUpscaleTaskManagementAsync(
                Arg.Is<List<Chapter>>(chapters =>
                    chapters.Count == 1 && chapters[0].Id == target.Id
                ),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertRecovery_CommittedMergeRequiresFullUpscale_WithSharedHandlerSchedulesOnceAndDoesNotDropRequeue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter merged;
        Chapter extraTarget;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = true,
                MergeChapterParts = false,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            extraTarget = new Chapter
            {
                FileName = "Chapter 30.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 30.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(merged, extraTarget);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.AddRange(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            PageNames = ["0000.png"],
                        },
                    ],
                },
                new MergedChapterInfo
                {
                    ChapterId = extraTarget.Id,
                    MergedChapterNumber = "30",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 30.1.cbz",
                            ChapterNumber = "30.1",
                            OperationId = "revertmergejournal",
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            PageNames = ["0001.png"],
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", Encoding.UTF8.GetBytes("merged"))],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        string extraTargetPath = Path.Combine(seriesDir, "Chapter 30.cbz");
        string extraPostHash = await WriteTextAndHashAsync(extraTargetPath, "extra-merged", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(
            extraTargetPath,
            "revertmergejournal"
        );
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertmergejournal",
                Kind = ChapterMergeJournalKind.Merge,
                MangaId = manga.Id,
                TargetChapterId = extraTarget.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = extraTargetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 30.cbz"),
                TargetPreExisted = false,
                TargetPostHash = extraPostHash,
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    RequiresFullUpscale = true,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var manager = CreateRealUpscaleTaskManager(db, taskQueue);
        var shared = CreateSharedRecoveryService(db, manager, taskQueue);
        Chapter row = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == merged.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            postCommitRecovery: shared
        );

        await revertService.RevertMergedChapterAsync(row, ct);

        Assert.False(File.Exists(journalPath));
        await using (ApplicationDbContext verifyTasks = await _database.CreateContextAsync(ct))
        {
            List<PersistedTask> tasks = await verifyTasks
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            Assert.Contains(tasks, task =>
                task.Data is UpscalePagesTask pageTask
                && pageTask.ChapterId == extraTarget.Id
                && task.Status == PersistedTaskStatus.Pending
            );
        }
        Assert.False(File.Exists(mergedPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.Chapters.AnyAsync(c => c.FileName == "Chapter 20.1.cbz", ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertRecovery_OnCommittedMergeJournalWithoutSharedHandler_RefusesInsteadOfDroppingRequeue()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Manga manga, Chapter merged, _) = await SeedSimpleMergedChapterAsync(ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        // Tag the merged chapter's own record with the journal operation id so the merge witness
        // proves this journal committed.
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await setup.MergedChapterInfos.SingleAsync(
                m => m.ChapterId == merged.Id,
                ct
            );
            info.OriginalParts =
            [
                new OriginalChapterPart
                {
                    FileName = "Chapter 20.1.cbz",
                    ChapterNumber = "20.1",
                    OperationId = "revertdropmerge",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["0000.png"],
                },
            ];
            await setup.SaveChangesAsync(ct);
        }

        string postHash = ContentHash.ComputeSha256Hex(
            await File.ReadAllBytesAsync(mergedPath, ct)
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertdropmerge");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertdropmerge",
                Kind = ChapterMergeJournalKind.Merge,
                MangaId = manga.Id,
                TargetChapterId = merged.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = postHash,
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    RequiresFullUpscale = true,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter row = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == merged.Id, ct);
        ChapterMergeRevertService revertService = CreateRevertService(db);

        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                revertService.RevertMergedChapterAsync(row, ct)
        );
        Assert.Contains("needs attention", failure.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(journalPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_NonUpscaledPartIntoUpscaledMerged_RecordsRequiresFullUpscaleBeforeCommitAndRecoveryQueuesTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot) =
            await SeedIngestMergeIntoUpscaledMergedAsync(upscaleOnIngest: false, ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");

        IChapterMergeUpscaleTaskManager failingUpscale =
            Substitute.For<IChapterMergeUpscaleTaskManager>();
        failingUpscale
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException(new InvalidOperationException("handler failure")));
        bool observedRequiresFullUpscaleBeforeCommit = false;
        async Task ObserveJournalBeforeCommit()
        {
            foreach (
                string journal in ChapterMergeJournal
                    .EnumerateJournalFiles(_notUpscaledRoot)
                    .Concat(ChapterMergeJournal.EnumerateJournalFiles(_upscaledRoot))
            )
            {
                ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(
                    journal,
                    CancellationToken.None
                );
                if (
                    read.Status == ChapterMergeJournalReadStatus.Valid
                    && read.Record?.PostCommit?.RequiresFullUpscale == true
                )
                {
                    observedRequiresFullUpscaleBeforeCommit = true;
                }
            }
        }

        await using var context = new CommitThenThrowContext(
            CreateOptions(),
            ObserveJournalBeforeCommit
        );
        ChapterMergeCoordinator coordinator = CreateCoordinator(context, upscale: failingUpscale);
        Manga loaded = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergeIngestCandidate candidate = new(
            "Chapter 20.3.cbz",
            Path.Combine("Test Manga", "Chapter 20.3.cbz"),
            Path.Combine(ingestRoot, "Test Manga", "Chapter 20.3.cbz"),
            "20.3",
            new ExtractedMetadata("Test Manga", "Chapter 20.3", "20.3")
        );
        await coordinator.MergeIngestedChapterPartsAsync(
            loaded.Library,
            loaded,
            [candidate],
            [ingestRoot],
            ct
        );

        Assert.True(observedRequiresFullUpscaleBeforeCommit);
        string journalPath = Assert.Single(
            ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
        );
        ChapterMergeJournalReadResult journalRead = await ChapterMergeJournal.ReadAsync(
            journalPath,
            ct
        );
        Assert.True(journalRead.Record?.PostCommit?.RequiresFullUpscale);
        Assert.True(File.Exists(mergedPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var manager = CreateRealUpscaleTaskManager(verify, taskQueue);
        var shared = CreateSharedRecoveryService(verify, manager, taskQueue);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        ChapterMergeRecoveryResult recovered = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (record, token) =>
                ChapterMergePendingRecovery.GetDbCommitStateAsync(verify, record, token),
            cancellationToken: ct,
            postCommitHandler: shared.HandleAsync
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, recovered.Outcome);
        Assert.False(File.Exists(journalPath));
        await using (ApplicationDbContext verifyDb = await _database.CreateContextAsync(ct))
        {
            List<PersistedTask> tasks = await verifyDb
                .PersistedTasks.AsNoTracking()
                .ToListAsync(ct);
            Assert.Contains(tasks, task =>
                task.Data is UpscalePagesTask pageTask
                && pageTask.ChapterId == target.Id
                && task.Status == PersistedTaskStatus.Pending
            );
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IngestMerge_NonUpscaledPartIntoUpscaledMerged_LiveCleanupRequeuesOnceAndMarksCleared()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot) =
            await SeedIngestMergeIntoUpscaledMergedAsync(upscaleOnIngest: false, ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Chapter target = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
                ct
            );
            Assert.True(target.IsUpscaled);
        }

        IChapterMergeUpscaleTaskManager upscale = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscale
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(db, upscale: upscale);
        Manga loaded = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);
        ChapterMergeIngestCandidate candidate = new(
            "Chapter 20.3.cbz",
            Path.Combine("Test Manga", "Chapter 20.3.cbz"),
            Path.Combine(ingestRoot, "Test Manga", "Chapter 20.3.cbz"),
            "20.3",
            new ExtractedMetadata("Test Manga", "Chapter 20.3", "20.3")
        );

        ChapterMergeIngestMergeResult result = await coordinator.MergeIngestedChapterPartsAsync(
            loaded.Library,
            loaded,
            [candidate],
            [ingestRoot],
            ct
        );

        MergeInfo merge = Assert.Single(result.Merges);
        Assert.True(merge.UpscaledCleared);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.True(File.Exists(mergedPath));
        await upscale
            .Received(1)
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult?>(),
                Arg.Any<CancellationToken>()
            );
    }

    private async Task<(
        Library Library,
        Manga Manga,
        string IngestRoot
    )> SeedIngestMergeIntoUpscaledMergedAsync(bool upscaleOnIngest, CancellationToken ct)
    {
        Library library;
        Manga manga;
        string ingestRoot = Path.Combine(_root, "ingest");
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = upscaleOnIngest,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
                IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            Chapter merged = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            Chapter later = new()
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(merged, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string ingestSeriesDir = Path.Combine(ingestRoot, "Test Manga");
        Directory.CreateDirectory(ingestSeriesDir);
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [
                ("0001.png", Encoding.UTF8.GetBytes("p1")),
                ("0002.png", Encoding.UTF8.GetBytes("p2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 21.cbz"),
            [("later.png", Encoding.UTF8.GetBytes("later"))],
            "<ComicInfo><Number>21</Number></ComicInfo>"
        );
        string partPath = Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz");
        CreateCbz(
            partPath,
            [("new.png", Encoding.UTF8.GetBytes("new"))],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );
        return (library, manga, ingestRoot);
    }

    private async Task<(
        Library Library,
        Manga Manga,
        byte[] OriginalMergedBytes
    )> SeedClearUpscaleMergeAsync(bool upscaleOnIngest, bool shouldUpscale, CancellationToken ct)
    {
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = upscaleOnIngest,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = shouldUpscale,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            Chapter merged = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            Chapter newPart = new()
            {
                FileName = "Chapter 20.3.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.3.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };
            Chapter later = new()
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                Manga = manga,
            };
            setup.Chapters.AddRange(merged, newPart, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [
                ("0001.png", Encoding.UTF8.GetBytes("p1")),
                ("0002.png", Encoding.UTF8.GetBytes("p2")),
            ],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.3.cbz"),
            [("new.png", Encoding.UTF8.GetBytes("new"))],
            "<ComicInfo><Number>20.3</Number></ComicInfo>"
        );
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 21.cbz"),
            [("later.png", Encoding.UTF8.GetBytes("later"))],
            "<ComicInfo><Number>21</Number></ComicInfo>"
        );
        byte[] original = await File.ReadAllBytesAsync(mergedPath, ct);
        return (library, manga, original);
    }

    private async Task<(
        Manga Manga,
        Chapter Merged,
        byte[] MergedBefore
    )> SeedSimpleMergedChapterAsync(CancellationToken ct)
    {
        Manga manga;
        Chapter merged;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = false,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(merged);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            PageNames = ["0000.png"],
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(
            mergedPath,
            [("0000.png", Encoding.UTF8.GetBytes("merged"))],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        return (manga, merged, await File.ReadAllBytesAsync(mergedPath, ct));
    }

    private static void CreateRawCbz(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> entries
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] bytes) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            byte[] content = ImageConstants.IsSupportedImageFileName(name)
                ? MergeTestPageFixtures.FromPayload(name, bytes)
                : bytes;
            entryStream.Write(content, 0, content.Length);
        }
    }

    private static XDocument ReadZipEntryXml(string archivePath, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        ZipArchiveEntry entry = archive.GetEntry(entryName)
            ?? throw new InvalidOperationException($"entry '{entryName}' was not found");
        using Stream stream = entry.Open();
        return XDocument.Load(stream);
    }

    private sealed class FailTargetApplyInterceptor(int targetChapterId) : DbCommandInterceptor
    {
        private int _remaining = 1;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            ThrowIfMatching(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfMatching(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }

        private void ThrowIfMatching(DbCommand command)
        {
            if (Volatile.Read(ref _remaining) <= 0)
            {
                return;
            }

            if (
                !command.CommandText.Contains("Chapters", StringComparison.Ordinal)
                || !command.CommandText.Contains("LIMIT 1", StringComparison.OrdinalIgnoreCase)
            )
            {
                return;
            }

            foreach (DbParameter parameter in command.Parameters)
            {
                if (parameter.Value is int value && value == targetChapterId)
                {
                    if (Interlocked.Exchange(ref _remaining, 0) == 1)
                    {
                        throw new InvalidOperationException("simulated apply failure");
                    }
                }
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertRecovery_CommittedJournalMissingPreserveFlag_AliasedProtectedArchiveIsPreservedAndReported()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Manga otherManga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = false,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            otherManga = new Manga { PrimaryTitle = "Other", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.AddRange(manga, otherManga);
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = otherManga,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string mergedHash = await WriteTextAndHashAsync(mergedPath, "aliased-merged", ct);
        string restoredHash = await WriteTextAndHashAsync(restoredPath, "restored-part", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "missingpreserve");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "missingpreserve",
                Kind = ChapterMergeJournalKind.Revert,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredPath,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredHash,
                            Role = "RestoredPart",
                        },
                    ],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using (ApplicationDbContext restored = await _database.CreateContextAsync(ct))
        {
            Manga restoredManga = await restored.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            restored.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    Manga = restoredManga,
                }
            );
            await restored.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.NotNull(summary.ConflictReason);
        Assert.Contains("refused", summary.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal("aliased-merged", await File.ReadAllTextAsync(mergedPath, ct));
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.NotEqual(true, read.Record!.PostCommit?.PreserveMergedArchive);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revert_BoundaryRefusalPersistsPreserveBeforeLaterFailureOrCancellation(
        bool cancellation
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Manga manga;
        Chapter merged;
        UpscalerProfile profile;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                MergeChapterParts = true,
                UpscaleOnIngest = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            var otherManga = new Manga { PrimaryTitle = "Other", Library = library };
            setup.Libraries.Add(library);
            setup.MangaSeries.AddRange(manga, otherManga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            setup.Chapters.AddRange(
                merged,
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = otherManga,
                }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        CreateCbz(
            Path.Combine(seriesDir, "Chapter 20.cbz"),
            [("0001.png", "n1"u8.ToArray()), ("0002.png", "n2"u8.ToArray())],
            "<ComicInfo><Number>20</Number></ComicInfo>"
        );
        // Leave the merged upscaled archive absent with one pre-existing individual upscaled
        // part: its upscaler.json write remains a post-commit action, so the metadata failure
        // still happens after the boundary refusal has persisted its preserve decision.
        CreateCbz(
            Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz"),
            [("0001.png", "u1"u8.ToArray())],
            "<ComicInfo><Number>20.1</Number></ComicInfo>"
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter row = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.Id == merged.Id, ct);
        var upscalerJson = Substitute.For<IUpscalerJsonHandlingService>();
        upscalerJson
            .WriteUpscalerJsonToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromException(
                    cancellation
                        ? new OperationCanceledException("simulated cancellation")
                        : new IOException("simulated metadata failure")
                )
            );
        ChapterMergeRevertService revertService = CreateRevertService(
            db,
            Substitute.For<ITaskQueue>(),
            upscalerJson
        );

        await Assert.ThrowsAnyAsync<Exception>(() =>
            revertService.RevertMergedChapterAsync(row, ct)
        );

        string journalPath = Assert.Single(
            ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot)
        );
        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(journalPath, ct);
        Assert.Equal(ChapterMergeJournalReadStatus.Valid, read.Status);
        Assert.True(read.Record!.PostCommit?.PreserveMergedArchive);
        Assert.True(read.Record.PostCommit?.MergedArchiveDeleteRefused);
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 20.cbz")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeRecovery_ConsumedFileAliasingAnotherChapterOriginal_IsPreservedAndReported()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Manga otherManga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            otherManga = new Manga { PrimaryTitle = "Other", Library = library };
            target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.AddRange(manga, otherManga);
            setup.Chapters.AddRange(
                target,
                new Chapter
                {
                    FileName = "Chapter 25.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    Manga = otherManga,
                }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = target.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            OperationId = "consumedaliased",
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string convertedHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string consumedPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string consumedHash = await WriteTextAndHashAsync(consumedPath, "protected-original", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "consumedaliased");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "consumedaliased",
                Kind = ChapterMergeJournalKind.Merge,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetPreExisted = false,
                TargetPostHash = convertedHash,
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedPath,
                        RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        ContentHash = consumedHash,
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.Contains("refused", summary.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(consumedPath));
        Assert.Equal("protected-original", await File.ReadAllTextAsync(consumedPath, ct));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertRecovery_MetadataPathAliasingProtectedOriginal_IsRefusedWithoutOverwriting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        UpscalerProfile profile;
        Chapter protectedRow;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                MergeChapterParts = false,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            protectedRow = new Chapter
            {
                FileName = "Chapter 20.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                Manga = manga,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.Add(protectedRow);
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string protectedPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        await File.WriteAllTextAsync(protectedPath, "protected-original", ct);
        string aliasedMetadataPath = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        try
        {
            File.CreateSymbolicLink(aliasedMetadataPath, protectedPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string targetPath = Path.Combine(seriesDir, "Chapter 99.cbz");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "metadataguard");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "metadataguard",
                Kind = ChapterMergeJournalKind.Revert,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetPreExisted = true,
                TargetPreHash = "missing-before",
                TargetPostHash = "missing-before",
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    UpscalerProfileId = profile.Id,
                    UpscalerMetadataPaths = [aliasedMetadataPath],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var taskQueue = Substitute.For<ITaskQueue>();
        var upscalerJson = Substitute.For<IUpscalerJsonHandlingService>();
        var shared = CreateSharedRecoveryService(
            db,
            Substitute.For<IChapterMergeUpscaleTaskManager>(),
            taskQueue,
            upscalerJson
        );
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct,
                shared.HandleAsync
            );

        Assert.True(summary.NeedsAttention);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("protected-original", await File.ReadAllTextAsync(protectedPath, ct));
        await upscalerJson
            .DidNotReceive()
            .WriteUpscalerJsonToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeRecovery_CommittedConsumedFile_DeletesFileAndClearsJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.Add(target);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = target.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            OperationId = "normalconsume",
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string consumedPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string consumedHash = await WriteTextAndHashAsync(consumedPath, "part-content", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "normalconsume");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "normalconsume",
                Kind = ChapterMergeJournalKind.Merge,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetPreExisted = false,
                TargetPostHash = targetHash,
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedPath,
                        RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        ContentHash = consumedHash,
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.False(summary.NeedsAttention);
        Assert.Null(summary.ConflictReason);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(consumedPath));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertRecovery_ReplayAfterPartialSchedulingFailure_CreatesOnePendingTask()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        UpscalerProfile profile;
        Chapter missingPart;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            profile = new UpscalerProfile
            {
                Name = "Replay Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            missingPart = new Chapter
            {
                FileName = "Chapter 20.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                Manga = manga,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.UpscalerProfiles.Add(profile);
            setup.Chapters.Add(missingPart);
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restoredPartHash = await WriteTextAndHashAsync(
            restoredPartPath,
            "restored-missing-part",
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "replayrevert");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "replayrevert",
                Kind = ChapterMergeJournalKind.Revert,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetPreExisted = true,
                TargetPreHash = "missing-before",
                TargetPostHash = "missing-before",
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredPartPath,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredPartHash,
                            Role = "RestoredPart",
                        },
                    ],
                },
                PostCommit = new ChapterMergeJournalPostCommitActions
                {
                    UpscalerProfileId = profile.Id,
                    MissingUpscalePartFileNames = ["Chapter 20.1.cbz"],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        await using (ApplicationDbContext timestampDb = await _database.CreateContextAsync(ct))
        {
            Chapter row = await timestampDb.Chapters.SingleAsync(c => c.Id == missingPart.Id, ct);
            row.CreatedAt = DateTime.UtcNow;
            await timestampDb.SaveChangesAsync(ct);
        }

        var services = new ServiceCollection();
        services.AddSingleton(_database);
        services.AddScoped(_ => _database.CreateContext());
        services.AddTestUnifiedTaskScheduler();
        await using ServiceProvider provider = services.BuildServiceProvider();
        var realQueue = new TaskQueue(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TaskQueue>.Instance,
            TestSchedulerFactory.Create(provider)
        );
        var throwingQueue = new ThrowAfterFirstEnqueueQueue(realQueue);
        var upscale = Substitute.For<IChapterMergeUpscaleTaskManager>();

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var throwingScheduler = TestSchedulerFactory.Create(new ThrowingFirstScopeFactory());
        var firstShared = CreateSharedRecoveryService(
            db,
            upscale,
            throwingQueue,
            scheduler: throwingScheduler
        );
        ChapterMergeRecoveryResult first = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (record, token) => ChapterMergePendingRecovery.GetDbCommitStateAsync(db, record, token),
            cancellationToken: ct,
            postCommitHandler: firstShared.HandleAsync
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, first.Outcome);
        Assert.True(File.Exists(journalPath));

        var secondShared = CreateSharedRecoveryService(db, upscale, realQueue);
        ChapterMergeRecoveryResult second = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (record, token) => ChapterMergePendingRecovery.GetDbCommitStateAsync(db, record, token),
            cancellationToken: ct,
            postCommitHandler: secondShared.HandleAsync
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, second.Outcome);
        Assert.False(File.Exists(journalPath));
        Assert.Equal(1, await CountPendingUpscaleTasksAsync(missingPart.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoordinatorSaveFailure_WhenJournalDisappears_DoesNotTreatLeftUntouchedAsCommitted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        string ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(ingestRoot);
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                MergeChapterParts = true,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesDir = Path.Combine(ingestRoot, "Test Manga");
        Directory.CreateDirectory(ingestSeriesDir);
        string part1 = Path.Combine(ingestSeriesDir, "Chapter 20.1.cbz");
        string part2 = Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz");
        string part3 = Path.Combine(ingestSeriesDir, "Chapter 21.cbz");
        CreateCbz(
            part1,
            [("0001.png", "a"u8.ToArray())],
            "<ComicInfo><Number>20.1</Number></ComicInfo>"
        );
        CreateCbz(
            part2,
            [("0002.png", "b"u8.ToArray())],
            "<ComicInfo><Number>20.2</Number></ComicInfo>"
        );
        CreateCbz(
            part3,
            [("0003.png", "c"u8.ToArray())],
            "<ComicInfo><Number>21</Number></ComicInfo>"
        );

        await using var context = new DeleteJournalsThenThrowContext(
            CreateOptions(),
            [_notUpscaledRoot]
        );
        ChapterMergeCoordinator coordinator = CreateCoordinator(context);
        Library loadedLibrary = await context
            .Libraries.Include(l => l.IngestPaths)
            .Include(l => l.FilterRules)
            .Include(l => l.RenameRules)
            .SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergeIngestMergeResult result = await coordinator.MergeIngestedChapterPartsAsync(
            loadedLibrary,
            loadedManga,
            [
                new ChapterMergeIngestCandidate(
                    "Chapter 20.1.cbz",
                    Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    part1,
                    "20.1",
                    new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1")
                ),
                new ChapterMergeIngestCandidate(
                    "Chapter 20.2.cbz",
                    Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    part2,
                    "20.2",
                    new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2")
                ),
                new ChapterMergeIngestCandidate(
                    "Chapter 21.cbz",
                    Path.Combine("Test Manga", "Chapter 21.cbz"),
                    part3,
                    "21",
                    new ExtractedMetadata("Test Manga", "Chapter 21", "21")
                ),
            ],
            [ingestRoot],
            ct
        );

        Assert.True(result.ExecutionAttempted);
        Assert.Empty(result.Merges);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(c => c.Chapter.MangaId == manga.Id, ct)
        );
    }

    private async Task<int> CountPendingUpscaleTasksAsync(int chapterId, CancellationToken ct)
    {
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<PersistedTask> tasks = await PersistedTaskQueries
            .ForTaskTypeAndChapter<UpscalePagesTask>(
                verify,
                chapterId,
                [PersistedTaskStatus.Pending]
            )
            .ToListAsync(ct);
        return tasks.Count;
    }

    private sealed class ThrowingFirstScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() =>
            throw new InvalidOperationException("simulated post-scheduling handler failure");
    }

    private sealed class ThrowAfterFirstEnqueueQueue(ITaskQueue inner) : ITaskQueue
    {
        private int _thrown;

        public async Task EnqueueAsync<T>(T taskData)
            where T : BaseTask
        {
            await inner.EnqueueAsync(taskData);
            if (Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw new InvalidOperationException("simulated post-scheduling handler failure");
            }
        }

        public Task RetryAsync(PersistedTask task) => inner.RetryAsync(task);

        public Task ReorderTaskAsync(PersistedTask task, int newOrder) =>
            inner.ReorderTaskAsync(task, newOrder);

        public Task RemoveTaskAsync(PersistedTask task) => inner.RemoveTaskAsync(task);

        public Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks) =>
            inner.RemoveTasksAsync(tasks);

        public Task<PendingCancelOutcome> TryCancelPendingAsync(int taskId) =>
            inner.TryCancelPendingAsync(taskId);

        public Task<RunningCancelOutcome> TryCancelRunningAsync(int taskId) =>
            inner.TryCancelRunningAsync(taskId);

        public Task ReplayPendingOrFailed(CancellationToken cancellationToken = default) =>
            inner.ReplayPendingOrFailed(cancellationToken);

        public IReadOnlyList<PersistedTask> GetStandardSnapshot() => inner.GetStandardSnapshot();

        public IReadOnlyList<PersistedTask> GetUpscaleSnapshot() => inner.GetUpscaleSnapshot();

        public Task MoveToFrontAsync(
            PersistedTask task,
            CancellationToken cancellationToken = default
        ) => inner.MoveToFrontAsync(task, cancellationToken);
    }

    private sealed class DeleteJournalsThenThrowContext(
        DbContextOptions<ApplicationDbContext> options,
        IReadOnlyList<string> roots
    ) : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            foreach (string root in roots)
            {
                foreach (string journal in ChapterMergeJournal.EnumerateJournalFiles(root))
                {
                    File.Delete(journal);
                }
            }

            throw new IOException("simulated save failure after journal removal");
        }
    }

    private async Task<string> WriteTextAndHashAsync(
        string path,
        string content,
        CancellationToken ct
    )
    {
        await File.WriteAllTextAsync(path, content, ct);
        return ContentHash.ComputeSha256Hex(Encoding.UTF8.GetBytes(content));
    }

    private static void CreateCbz(
        string path,
        IReadOnlyList<(string Name, byte[] Bytes)> pages,
        string comicInfoXml
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        ZipArchiveEntry comic = archive.CreateEntry("ComicInfo.xml");
        using (Stream comicStream = comic.Open())
        {
            byte[] bytes = Encoding.UTF8.GetBytes(comicInfoXml);
            comicStream.Write(bytes, 0, bytes.Length);
        }

        foreach ((string name, byte[] bytes) in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream pageStream = entry.Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(name, bytes);
            pageStream.Write(pageBytes, 0, pageBytes.Length);
        }
    }

    private static ChapterMergeRecoveryMutationGuard CreatePermissiveGuard() =>
        new(
            (requiredRoots, _) =>
                Task.FromResult(OriginalArchiveIndex.FromEntries([], libraryRoots: requiredRoots)),
            heldBatch: null
        );

    private ChapterMergeCoordinator CreateCoordinator(
        ApplicationDbContext db,
        IMetadataHandlingService? metadata = null,
        IChapterMergeUpscaleTaskManager? upscale = null,
        ITaskQueue? taskQueue = null,
        IChapterMergePostCommitRecoveryService? postCommitRecovery = null
    )
    {
        metadata ??= new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var merger = new ChapterPartMerger(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );
        if (upscale is null)
        {
            var substitute = Substitute.For<IChapterMergeUpscaleTaskManager>();
            substitute
                .HandleUpscaleTaskManagementAsync(
                    Arg.Any<List<Chapter>>(),
                    Arg.Any<MergeInfo>(),
                    Arg.Any<Library>(),
                    Arg.Any<UpscaledMergeResult?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(Task.CompletedTask);
            upscale = substitute;
        }

        return new ChapterMergeCoordinator(
            db,
            merger,
            upscale,
            taskQueue ?? Substitute.For<ITaskQueue>(),
            metadata,
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            NullLogger<ChapterMergeCoordinator>.Instance,
            CreateScheduler(db),
            postCommitRecovery
        );
    }

    private ChapterMergeRevertService CreateRevertService(
        ApplicationDbContext db,
        ITaskQueue? taskQueue = null,
        IUpscalerJsonHandlingService? upscalerJson = null,
        IChapterMergePostCommitRecoveryService? postCommitRecovery = null,
        ILogger<ChapterMergeRevertService>? logger = null
    )
    {
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var merger = new ChapterPartMerger(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );
        return new ChapterMergeRevertService(
            db,
            merger,
            Substitute.For<IChapterChangedNotifier>(),
            upscalerJson ?? Substitute.For<IUpscalerJsonHandlingService>(),
            taskQueue ?? Substitute.For<ITaskQueue>(),
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger ?? NullLogger<ChapterMergeRevertService>.Instance,
            CreateScheduler(db),
            postCommitRecovery
        );
    }

    private sealed class CancelOnPreserveLogLogger(CancellationTokenSource cts)
        : ILogger<ChapterMergeRevertService>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            string message = formatter(state, exception);
            if (
                message.Contains(
                    "was preserved after revert because",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                cts.Cancel();
            }
        }
    }

    private static ChapterMergeUpscaleTaskManager CreateRealUpscaleTaskManager(
        ApplicationDbContext db,
        ITaskQueue taskQueue,
        ISplitProcessingCoordinator? splitCoordinator = null
    )
    {
        return new ChapterMergeUpscaleTaskManager(
            db,
            taskQueue,
            splitCoordinator ?? Substitute.For<ISplitProcessingCoordinator>(),
            NullLogger<ChapterMergeUpscaleTaskManager>.Instance,
            CreateScheduler(db)
        );
    }

    private ChapterMergePostCommitRecoveryService CreateSharedRecoveryService(
        ApplicationDbContext db,
        IChapterMergeUpscaleTaskManager upscale,
        ITaskQueue taskQueue,
        IUpscalerJsonHandlingService? upscalerJson = null,
        MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.UnifiedTaskScheduler? scheduler =
            null
    ) =>
        new(
            db,
            upscale,
            taskQueue,
            upscalerJson
                ?? new UpscalerJsonHandlingService(
                    NullLogger<UpscalerJsonHandlingService>.Instance,
                    new GenericFileSystem()
                ),
            scheduler ?? CreateScheduler(db)
        );

    private static MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.UnifiedTaskScheduler CreateScheduler(
        ApplicationDbContext db
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddTestUnifiedTaskScheduler();
        ServiceProvider provider = services.BuildServiceProvider();
        return TestSchedulerFactory.Create(provider);
    }

    private DbContextOptions<ApplicationDbContext> CreateOptions(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _database.Configure(builder);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        return builder.Options;
    }

    private sealed class CommitThenThrowContext(
        DbContextOptions<ApplicationDbContext> options,
        Func<Task>? beforeSave = null
    ) : ApplicationDbContext(options)
    {
        public override async Task<int> SaveChangesAsync(
            CancellationToken cancellationToken = default
        )
        {
            if (beforeSave is not null)
            {
                await beforeSave();
            }

            await base.SaveChangesAsync(cancellationToken);
            throw new IOException("simulated post-commit save failure");
        }
    }

    private sealed class ThrowingSaveContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("simulated save failure");
    }

    private sealed class CapturingThrowingSaveContext(
        DbContextOptions<ApplicationDbContext> options,
        Func<Task> onSave
    ) : ApplicationDbContext(options)
    {
        public override async Task<int> SaveChangesAsync(
            CancellationToken cancellationToken = default
        )
        {
            await onSave();
            throw new IOException("simulated save failure");
        }
    }

    private sealed class FailWitnessAfterSaveInterceptor : DbCommandInterceptor
    {
        public volatile bool Fail;

        private void ThrowIfFailing(DbCommand command)
        {
            if (
                Fail
                && (
                    command.CommandText.Contains("MergedChapterInfos", StringComparison.Ordinal)
                    || command.CommandText.Contains("Chapters", StringComparison.Ordinal)
                )
            )
            {
                throw new IOException("simulated commit witness failure");
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            ThrowIfFailing(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfFailing(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }

    private sealed class ThrowingSaveWithUnknownWitnessContext(
        DbContextOptions<ApplicationDbContext> options,
        FailWitnessAfterSaveInterceptor interceptor
    ) : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            interceptor.Fail = true;
            throw new IOException("simulated save failure");
        }
    }

    private sealed class CancelingMetadataService(
        IMetadataHandlingService inner,
        CancellationTokenSource cts
    ) : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            if (file.EndsWith(".tmp", StringComparison.Ordinal))
            {
                cts.Cancel();
                return Task.FromException(new OperationCanceledException(cts.Token));
            }

            return inner.WriteComicInfoAsync(file, metadata);
        }

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }
}
