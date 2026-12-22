using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins the recovery mutation guard's root identity, containment and target-ownership rules:
///     case-variant roots on case-sensitive filesystems, symlinked directory escapes, volume roots
///     and tampered journal ownership must all fail closed while legitimate recovery still works.
/// </summary>
public class ChapterMergeRecoveryGuardHardeningTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeRecoveryGuardHardeningTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("merge-recovery-guard-hardening-").FullName;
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
    public async Task Guard_CaseVariantAdditionalRoot_OnCaseSensitiveFileSystem_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configuredRoot = Path.Combine(_root, "ingestcase");
        string variantRoot = Path.Combine(_root, "IngestCase");
        Directory.CreateDirectory(configuredRoot);
        Directory.CreateDirectory(variantRoot);
        if (!IsCaseSensitiveDirectory(_root, "ingestcase", "IngestCase"))
        {
            Assert.Skip("A case-sensitive filesystem is required for this test.");
        }

        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(
                setup,
                ct,
                ingestPaths: [configuredRoot]
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string victimPath = Path.Combine(variantRoot, "victim.cbz");
        await WriteTextAndHashAsync(victimPath, "victim-bytes", ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                loadedLibrary,
                heldBatch: null,
                NullLogger.Instance
            );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "casevariantguard",
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = target.Id,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            AdditionalRoots = [variantRoot],
            TargetFullPath = targetPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = false,
            Phase = ChapterMergeJournalPhase.DbCommitted,
        };

        ArchiveDecision decision = await guard.DeleteAsync(record, victimPath, ct);

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("not strictly inside any recorded root", decision.Reason);
        Assert.Equal("victim-bytes", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_CaseVariantAdditionalRoot_OnCaseSensitiveFileSystem_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string configuredRoot = Path.Combine(_root, "ingestcase");
        string variantRoot = Path.Combine(_root, "IngestCase");
        Directory.CreateDirectory(configuredRoot);
        Directory.CreateDirectory(variantRoot);
        if (!IsCaseSensitiveDirectory(_root, "ingestcase", "IngestCase"))
        {
            Assert.Skip("A case-sensitive filesystem is required for this test.");
        }

        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(
                setup,
                ct,
                ingestPaths: [configuredRoot],
                addMergedInfo: true,
                mergedOperationId: "casevariantrec"
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string victimPath = Path.Combine(variantRoot, "victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "victim-bytes", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "casevariantrec");
        await WriteCommittedJournalAsync(
            journalPath,
            library,
            manga,
            target.Id,
            "casevariantrec",
            targetPath,
            targetHash,
            [variantRoot],
            victimPath,
            victimHash,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(
            summary.ConflictReason!.Contains(
                "not strictly inside any recorded root",
                StringComparison.Ordinal
            ),
            summary.ConflictReason
        );
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-bytes", await File.ReadAllTextAsync(victimPath, ct));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Guard_SymlinkedSubdirectoryEscapingAllowedRoot_RefusesDeleteAndWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (!TryCreateDirectoryLink(out string outsideRoot, out string aliasDir))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string victimPath = Path.Combine(outsideRoot, "victim.cbz");
        await WriteTextAndHashAsync(victimPath, "outside-victim", ct);
        string aliasedPath = Path.Combine(aliasDir, "victim.cbz");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                library,
                heldBatch: null,
                NullLogger.Instance
            );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "symlinkescape",
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = target.Id,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = false,
            Phase = ChapterMergeJournalPhase.DbCommitted,
        };

        ArchiveDecision deleteDecision = await guard.DeleteAsync(record, aliasedPath, ct);
        bool wrote = false;
        ArchiveDecision writeDecision = await guard.WriteFileAsync(
            record,
            aliasedPath,
            _ =>
            {
                wrote = true;
                return Task.CompletedTask;
            },
            ct
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, deleteDecision.Action);
        Assert.Equal(ArchiveMutationDecision.Refuse, writeDecision.Action);
        Assert.False(wrote);
        Assert.Equal("outside-victim", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_SymlinkedSubdirectoryEscapingAllowedRoot_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (!TryCreateDirectoryLink(out string outsideRoot, out string aliasDir))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(
                setup,
                ct,
                addMergedInfo: true,
                mergedOperationId: "symlinkrec"
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string victimPath = Path.Combine(outsideRoot, "victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "outside-victim", ct);
        string aliasedPath = Path.Combine(aliasDir, "victim.cbz");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "symlinkrec");
        await WriteCommittedJournalAsync(
            journalPath,
            library,
            manga,
            target.Id,
            "symlinkrec",
            targetPath,
            targetHash,
            [],
            aliasedPath,
            victimHash,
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
        Assert.True(File.Exists(journalPath));
        Assert.Equal("outside-victim", await File.ReadAllTextAsync(victimPath, ct));
        Assert.True(File.Exists(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Guard_VolumeRootAdditionalRoot_IsRejectedAndVictimPreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
        }

        string volumeRoot = Path.GetPathRoot(_root)!;
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string victimPath = Path.Combine(_root, "guard-volume-victim.cbz");
        await WriteTextAndHashAsync(victimPath, "guard-volume-victim", ct);

        var guard = new ChapterMergeRecoveryMutationGuard(
            (requiredRoots, _) =>
                Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(target.Id, targetPath)],
                        libraryRoots: requiredRoots
                    )
                ),
            heldBatch: null,
            logger: NullLogger.Instance,
            allowedLibraryRoots: [_notUpscaledRoot],
            allowedAdditionalRoots: [volumeRoot],
            allowedUpscaledRoots: [_upscaledRoot]
        );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "guardvolumeroot",
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = target.Id,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            AdditionalRoots = [volumeRoot],
            TargetFullPath = targetPath,
            TargetPreExisted = false,
            Phase = ChapterMergeJournalPhase.DbCommitted,
        };

        ArchiveDecision decision = await guard.DeleteAsync(record, victimPath, ct);

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("not strictly inside any recorded root", decision.Reason);
        Assert.Equal("guard-volume-victim", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Guard_SymlinkedConfiguredIngestRoot_AllowsLegitimateConsumedDelete()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string realIngestRoot = Path.Combine(_root, "ingest-real");
        string linkedIngestRoot = Path.Combine(_root, "ingest-link");
        Directory.CreateDirectory(realIngestRoot);
        try
        {
            Directory.CreateSymbolicLink(linkedIngestRoot, realIngestRoot);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(
                setup,
                ct,
                ingestPaths: [linkedIngestRoot]
            );
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string consumedPath = Path.Combine(linkedIngestRoot, "Test Manga", "Chapter 20.1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(consumedPath)!);
        string consumedHash = await WriteTextAndHashAsync(consumedPath, "ingest-input", ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                loadedLibrary,
                heldBatch: null,
                NullLogger.Instance
            );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "symlinkedroot",
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = target.Id,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            AdditionalRoots = [linkedIngestRoot],
            TargetFullPath = targetPath,
            TargetPreExisted = false,
            Phase = ChapterMergeJournalPhase.DbCommitted,
        };

        ArchiveDecision decision = await guard.DeleteAsync(record, consumedPath, ct);

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.False(File.Exists(consumedPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedNewTargetOwnedByVictimChapter_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "victim-original", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgednewtarget");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgednewtarget",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = false,
                TargetPostHash = victimHash,
                Phase = ChapterMergeJournalPhase.Published,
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
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-original", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedPreExistingTargetWithoutMergeEvidence_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        string postHash = await WriteTextAndHashAsync(victimPath, "victim-original", ct);
        string backupPath = Path.Combine(seriesDir, ".miwu-backup-forgedpre.cbz");
        string preHash = await WriteTextAndHashAsync(backupPath, "forged-backup", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgedpre");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedpre",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                Phase = ChapterMergeJournalPhase.Published,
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
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-original", await File.ReadAllTextAsync(victimPath, ct));
        Assert.Equal("forged-backup", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedOwnOriginalRestoreAndWriteOverOtherChapterOriginal_Refuses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
            victim = new Chapter
            {
                FileName = "Victim.cbz",
                RelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                Manga = manga,
                MangaId = manga.Id,
            };
            setup.Chapters.Add(victim);
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "merged-target", ct);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        string postHash = await WriteTextAndHashAsync(victimPath, "victim-original", ct);
        string backupPath = Path.Combine(seriesDir, ".miwu-backup-otherchapter.cbz");
        string preHash = await WriteTextAndHashAsync(backupPath, "forged-backup", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgedother");
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "forgedother",
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = target.Id,
            LibraryRoot = _notUpscaledRoot,
            TargetFullPath = victimPath,
            TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
            TargetPreExisted = true,
            BackupPath = backupPath,
            TargetPreHash = preHash,
            TargetPostHash = postHash,
            Phase = ChapterMergeJournalPhase.Published,
        };
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                library,
                heldBatch: null,
                NullLogger.Instance
            );
        bool wrote = false;
        ArchiveDecision writeDecision = await guard.WriteFileAsync(
            record,
            victimPath,
            _ =>
            {
                wrote = true;
                return Task.CompletedTask;
            },
            ct
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, writeDecision.Action);
        Assert.False(wrote);

        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-original", await File.ReadAllTextAsync(victimPath, ct));
        Assert.Equal("forged-backup", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_LegitimatePreExistingMergedTargetRollback_RestoresBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct, addMergedInfo: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "published-target", ct);
        string backupPath = Path.Combine(seriesDir, ".miwu-backup-legitpre.cbz");
        string preHash = await WriteTextAndHashAsync(backupPath, "previous-merged", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "legitpre");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "legitpre",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        OperationId = "seedoperation",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        OriginalChapterId = 11,
                        ContentHash = "seed-part-hash",
                        PageNames = ["0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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
        Assert.False(File.Exists(backupPath));
        Assert.Equal("previous-merged", await File.ReadAllTextAsync(targetPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedUpscaledPreExistingTargetWithoutMergeEvidence_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalVictimPath = Path.Combine(seriesDir, "Victim.cbz");
        string upscaledVictimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string postHash = await WriteTextAndHashAsync(upscaledVictimPath, "victim-published", ct);
        string backupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedupscaled.cbz"
        );
        string preHash = await WriteTextAndHashAsync(backupPath, "forged-backup", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(normalVictimPath, "forgedupscaled");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedupscaled",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = normalVictimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = false,
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = true,
                    TargetFullPath = upscaledVictimPath,
                    BackupPath = backupPath,
                    TargetPreHash = preHash,
                    TargetPostHash = postHash,
                    ConsumedFiles = [],
                },
                Phase = ChapterMergeJournalPhase.Published,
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
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-published", await File.ReadAllTextAsync(upscaledVictimPath, ct));
        Assert.Equal("forged-backup", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedUpscaledTargetEvidenceWithWrongBinding_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalVictimPath = Path.Combine(seriesDir, "Victim.cbz");
        string upscaledVictimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string postHash = await WriteTextAndHashAsync(upscaledVictimPath, "victim-published", ct);
        string backupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedbinding.cbz"
        );
        string preHash = await WriteTextAndHashAsync(backupPath, "forged-backup", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(normalVictimPath, "forgedbinding");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedbinding",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = normalVictimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = false,
                TargetPreHash = "normal-target-pre-hash",
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = true,
                    TargetFullPath = upscaledVictimPath,
                    BackupPath = backupPath,
                    TargetPreHash = preHash,
                    TargetPostHash = postHash,
                    ConsumedFiles = [],
                },
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Victim.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = victim.Id,
                        OriginalRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                        ContentHash = "forged-part-hash-not-the-target-pre-hash",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-published", await File.ReadAllTextAsync(upscaledVictimPath, ct));
        Assert.Equal("forged-backup", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Guard_MoveFile_WhenSourceIsNotRecordedBackup_RefusesAndPreserves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct, addMergedInfo: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "current-target", ct);
        string sourcePath = Path.Combine(seriesDir, "unrecorded-move-source.cbz");
        await WriteTextAndHashAsync(sourcePath, "unrecorded-source-bytes", ct);
        string recordedBackupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "different-backup.cbz"
        );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "unrecordedbackup",
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = target.Id,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = true,
            BackupPath = recordedBackupPath,
            TargetPreHash = targetHash,
            TargetPostHash = targetHash,
            Phase = ChapterMergeJournalPhase.Published,
        };

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                library,
                heldBatch: null,
                NullLogger.Instance
            );
        bool moved = false;
        ArchiveDecision decision = await guard.MoveFileAsync(
            record,
            sourcePath,
            targetPath,
            _ =>
            {
                moved = true;
                return Task.CompletedTask;
            },
            ct
        );

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("not a backup path recorded in the journal", decision.Reason);
        Assert.False(moved);
        Assert.Equal("unrecorded-source-bytes", await File.ReadAllTextAsync(sourcePath, ct));
        Assert.Equal("current-target", await File.ReadAllTextAsync(targetPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedSelfConsistentBaseInPlaceJournal_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        string postHash = await WriteTextAndHashAsync(victimPath, "victim-original", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedself.cbz"
        );
        string preHash = await WriteTextAndHashAsync(backupPath, "forged-backup", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgedself");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedself",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Victim.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = victim.Id,
                        OriginalRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                        ContentHash = preHash,
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalChapterId = 424242,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = "fabricated-part-hash",
                        PageNames = ["0001.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-original", await File.ReadAllTextAsync(victimPath, ct));
        Assert.Equal("forged-backup", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedExistingMergedJournalWithInconsistentParts_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct, addMergedInfo: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "published-victim", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "inconsistentparts.cbz"
        );
        string preHash = await WriteTextAndHashAsync(backupPath, "previous-merged", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "inconsistentparts");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "inconsistentparts",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        OperationId = "seedoperation",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        OriginalChapterId = 11,
                        ContentHash = "tampered-part-hash",
                        PageNames = ["0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("published-victim", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("previous-merged", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedUpscaledJournalWithOmittedHash_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalVictimPath = Path.Combine(seriesDir, "Victim.cbz");
        string upscaledVictimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string postHash = await WriteTextAndHashAsync(upscaledVictimPath, "victim-upscaled", ct);
        string backupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "omittedhash.cbz"
        );
        string backupHash = await WriteTextAndHashAsync(backupPath, "forged-backup", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(normalVictimPath, "omittedhash");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "omittedhash",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = normalVictimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = false,
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = true,
                    TargetFullPath = upscaledVictimPath,
                    BackupPath = backupPath,
                    TargetPreHash = null,
                    TargetPostHash = postHash,
                    ConsumedFiles = [],
                },
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-upscaled", await File.ReadAllTextAsync(upscaledVictimPath, ct));
        Assert.Equal("forged-backup", await File.ReadAllTextAsync(backupPath, ct));
        Assert.Equal(
            backupHash,
            ContentHash.ComputeSha256Hex(await File.ReadAllBytesAsync(backupPath, ct))
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedNewUpscaledTargetWithoutPersistedMemberRows_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string normalTargetPath = Path.Combine(seriesDir, "Chapter 30.cbz");
        string upscaledVictimPath = Path.Combine(upscaledSeriesDir, "Chapter 30.cbz");
        string postHash = await WriteTextAndHashAsync(upscaledVictimPath, "upscaled-victim", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(normalTargetPath, "forgednewup");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgednewup",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = normalTargetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 30.cbz"),
                TargetPreExisted = false,
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = false,
                    TargetFullPath = upscaledVictimPath,
                    TargetPostHash = postHash,
                    ConsumedFiles = [],
                },
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        OriginalChapterId = 777777,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        ContentHash = "fabricated",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("upscaled-victim", await File.ReadAllTextAsync(upscaledVictimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_LegitimateUpscaledExistingMergeRollback_RestoresBothBackups()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct, addMergedInfo: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string episodeHash = await WriteTextAndHashAsync(targetPath, "published-normal", ct);
        string normalBackupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "legitupscaled-normal.cbz"
        );
        string preHash = await WriteTextAndHashAsync(normalBackupPath, "previous-normal", ct);
        string upscaledPostHash = await WriteTextAndHashAsync(
            upscaledTargetPath,
            "published-upscaled",
            ct
        );
        string upscaledBackupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "legitupscaled-up.cbz"
        );
        string upscaledPreHash = await WriteTextAndHashAsync(
            upscaledBackupPath,
            "previous-upscaled",
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "legitupscaled");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "legitupscaled",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = normalBackupPath,
                TargetPreHash = preHash,
                TargetPostHash = episodeHash,
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = true,
                    TargetFullPath = upscaledTargetPath,
                    BackupPath = upscaledBackupPath,
                    TargetPreHash = upscaledPreHash,
                    TargetPostHash = upscaledPostHash,
                    ConsumedFiles = [],
                },
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        OperationId = "seedoperation",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        OriginalChapterId = 11,
                        ContentHash = "seed-part-hash",
                        PageNames = ["0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.False(File.Exists(journalPath));
        Assert.Equal("previous-normal", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("previous-upscaled", await File.ReadAllTextAsync(upscaledTargetPath, ct));
        Assert.False(File.Exists(normalBackupPath));
        Assert.False(File.Exists(upscaledBackupPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_LegitimateFirstBaseInPlaceMergeRollbackNormalAndUpscaled_RestoresBackups()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int baseId;
        int partId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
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
            var baseRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            var partRow = new Chapter
            {
                FileName = "Chapter 20.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                Manga = manga,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(baseRow, partRow);
            await setup.SaveChangesAsync(ct);
            baseId = baseRow.Id;
            partId = partRow.Id;
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string normalPost = await WriteTextAndHashAsync(targetPath, "published-normal", ct);
        string normalBackupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "baseinplace-normal.cbz"
        );
        string normalPre = await WriteTextAndHashAsync(normalBackupPath, "previous-normal", ct);
        string partHash = await WriteTextAndHashAsync(partPath, "part-bytes", ct);
        string upscaledPost = await WriteTextAndHashAsync(
            upscaledTargetPath,
            "published-upscaled",
            ct
        );
        string upscaledBackupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "baseinplace-up.cbz"
        );
        string upscaledPre = await WriteTextAndHashAsync(
            upscaledBackupPath,
            "previous-upscaled",
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "baseinplaceboth");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "baseinplaceboth",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = baseId,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = normalBackupPath,
                TargetPreHash = normalPre,
                TargetPostHash = normalPost,
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = true,
                    TargetFullPath = upscaledTargetPath,
                    BackupPath = upscaledBackupPath,
                    TargetPreHash = upscaledPre,
                    TargetPostHash = upscaledPost,
                    ConsumedFiles = [],
                },
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = baseId,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = normalPre,
                        PageNames = ["0000.png", "0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalChapterId = partId,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = partHash,
                        PageNames = ["0002.png"],
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.False(File.Exists(journalPath));
        Assert.Equal("previous-normal", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("previous-upscaled", await File.ReadAllTextAsync(upscaledTargetPath, ct));
        Assert.Equal("part-bytes", await File.ReadAllTextAsync(partPath, ct));
        Assert.False(File.Exists(normalBackupPath));
        Assert.False(File.Exists(upscaledBackupPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedRevertRollbackWithArbitraryUpscaledBackup_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string victimUpscaledPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string victimBackupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "wrongprefixrevert.cbz"
        );
        string mergedHash = await WriteTextAndHashAsync(targetPath, "merged", ct);
        string victimHash = await WriteTextAndHashAsync(victimUpscaledPath, "victim-up", ct);
        string victimBackupHash = await WriteTextAndHashAsync(
            victimBackupPath,
            "victim-backup",
            ct
        );
        _ = upscaledMergedPath;
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "forgedrevertup");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedrevertup",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                Revert = new ChapterMergeJournalRevertFiles
                {
                    UpscaledMergedArchivePath = victimUpscaledPath,
                    UpscaledMergedArchiveHash = victimHash,
                    UpscaledMergedArchiveBackupPath = victimBackupPath,
                    UpscaledRestoredInPlacePartHash = victimBackupHash,
                },
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-up", await File.ReadAllTextAsync(victimUpscaledPath, ct));
        Assert.Equal("victim-backup", await File.ReadAllTextAsync(victimBackupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedRevertRollbackOnUnmergedTarget_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "restored-base", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedrevertunmerged.cbz"
        );
        string mergedHash = await WriteTextAndHashAsync(backupPath, "merged-archive", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "forgedrevertunmerged");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedrevertunmerged",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                Revert = new ChapterMergeJournalRevertFiles { RestoredInPlacePartHash = postHash },
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedRevertForwardTargetStillOwned_RefusesAndPreservesArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        string hash = await WriteTextAndHashAsync(victimPath, "victim-merged", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgedforwardown");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedforwardown",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = true,
                TargetPreHash = hash,
                TargetPostHash = hash,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-merged", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedRevertForwardWithArbitraryUpscaledArchivePath_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string victimUpscaledPath = Path.Combine(upscaledSeriesDir, "Other.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "merged", ct);
        string victimHash = await WriteTextAndHashAsync(victimUpscaledPath, "victim-upscaled", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "forgedforwardup");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedforwardup",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                TargetPreHash = targetHash,
                TargetPostHash = targetHash,
                Revert = new ChapterMergeJournalRevertFiles
                {
                    UpscaledMergedArchivePath = victimUpscaledPath,
                    UpscaledMergedArchiveHash = victimHash,
                },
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("merged", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("victim-upscaled", await File.ReadAllTextAsync(victimUpscaledPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_LegitimateUpscaledBaseInPlaceRevertRollback_RestoresBackupsAndRemovesRestoredPart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int targetChapterId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedMergedChapterAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string normalBackupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "revertup-normal.cbz"
        );
        string upscaledBackupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "revertup-up.cbz"
        );
        string restoredNormalHash = await WriteTextAndHashAsync(targetPath, "restored-base", ct);
        string restoredPartHash = await WriteTextAndHashAsync(
            restoredPartPath,
            "restored-part",
            ct
        );
        string mergedNormalHash = await WriteTextAndHashAsync(
            normalBackupPath,
            "merged-normal",
            ct
        );
        string restoredUpscaledHash = await WriteTextAndHashAsync(
            upscaledTargetPath,
            "restored-upscaled",
            ct
        );
        string mergedUpscaledHash = await WriteTextAndHashAsync(
            upscaledBackupPath,
            "merged-upscaled",
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "legitrevertup");
        ChapterMergeJournalRecord record = CreateRevertJournalRecord(
            library,
            manga,
            targetChapterId,
            targetPath,
            restoredPartPath,
            upscaledTargetPath,
            normalBackupPath,
            upscaledBackupPath,
            "legitrevertup",
            mergedNormalHash,
            restoredNormalHash,
            mergedUpscaledHash,
            restoredUpscaledHash,
            restoredPartHash,
            ChapterMergeJournalPhase.Published
        );
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                library,
                heldBatch: null,
                NullLogger.Instance
            );
        ChapterMergeRecoveryResult result = await ChapterMergeJournalRecovery.RecoverAsync(
            journalPath,
            (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
            heldBatch: null,
            NullLogger.Instance,
            ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledBack, result.Outcome);
        Assert.False(File.Exists(journalPath));
        Assert.Equal("merged-normal", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("merged-upscaled", await File.ReadAllTextAsync(upscaledTargetPath, ct));
        Assert.False(File.Exists(restoredPartPath));
        Assert.False(File.Exists(normalBackupPath));
        Assert.False(File.Exists(upscaledBackupPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_LegitimateUpscaledBaseInPlaceRevertForward_KeepsRestoredPartsAndDeletesBackups()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int targetChapterId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedMergedChapterAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string normalBackupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "revertupfwd-normal.cbz"
        );
        string upscaledBackupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "revertupfwd-up.cbz"
        );
        string restoredNormalHash = await WriteTextAndHashAsync(targetPath, "restored-base", ct);
        string restoredPartHash = await WriteTextAndHashAsync(
            restoredPartPath,
            "restored-part",
            ct
        );
        string mergedNormalHash = await WriteTextAndHashAsync(
            normalBackupPath,
            "merged-normal",
            ct
        );
        string restoredUpscaledHash = await WriteTextAndHashAsync(
            upscaledTargetPath,
            "restored-upscaled",
            ct
        );
        string mergedUpscaledHash = await WriteTextAndHashAsync(
            upscaledBackupPath,
            "merged-upscaled",
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "legitrevertupfwd");
        ChapterMergeJournalRecord record = CreateRevertJournalRecord(
            library,
            manga,
            targetChapterId,
            targetPath,
            restoredPartPath,
            upscaledTargetPath,
            normalBackupPath,
            upscaledBackupPath,
            "legitrevertupfwd",
            mergedNormalHash,
            restoredNormalHash,
            mergedUpscaledHash,
            restoredUpscaledHash,
            restoredPartHash,
            ChapterMergeJournalPhase.DbCommitted
        );
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        await using (ApplicationDbContext deleteRow = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await deleteRow.Chapters.SingleAsync(
                c => c.Id == targetChapterId,
                ct
            );
            deleteRow.Chapters.Remove(mergedRow);
            Manga restoredManga = await deleteRow.MangaSeries.SingleAsync(
                m => m.Id == manga.Id,
                ct
            );
            deleteRow.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = restoredManga,
                }
            );
            deleteRow.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    Manga = restoredManga,
                }
            );
            await deleteRow.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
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
            heldBatch: null,
            NullLogger.Instance,
            ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.False(File.Exists(journalPath));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("restored-upscaled", await File.ReadAllTextAsync(upscaledTargetPath, ct));
        Assert.Equal("restored-part", await File.ReadAllTextAsync(restoredPartPath, ct));
        Assert.False(File.Exists(normalBackupPath));
        Assert.False(File.Exists(upscaledBackupPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_ContainedSymlinkSeriesDirectory_FindsAndRecoversCrashJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (!TryCreateContainedSeriesSymlink(out string realSeriesDir, out string seriesDir))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        int baseId;
        int partId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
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
            var baseRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            var partRow = new Chapter
            {
                FileName = "Chapter 20.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                Manga = manga,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(baseRow, partRow);
            await setup.SaveChangesAsync(ct);
            baseId = baseRow.Id;
            partId = partRow.Id;
        }

        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "symlinkcrash.cbz"
        );
        string stagingPath = TempSiblingPath.For(targetPath, "merge");
        string postHash = await WriteTextAndHashAsync(targetPath, "published", ct);
        string preHash = await WriteTextAndHashAsync(backupPath, "previous", ct);
        await File.WriteAllTextAsync(stagingPath, "staging", ct);
        string partHash = await WriteTextAndHashAsync(partPath, "part-bytes", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "symlinkcrash");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "symlinkcrash",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = baseId,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                StagingTempPath = stagingPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = baseId,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = preHash,
                        PageNames = ["0000.png", "0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalChapterId = partId,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = partHash,
                        PageNames = ["0002.png"],
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );

        IReadOnlyList<string> journals = ChapterMergeJournal.EnumerateJournalFiles(
            _notUpscaledRoot
        );
        Assert.Single(journals);
        Assert.Contains(
            journalPath,
            ChapterMergeJournal.EnumerateJournalFilesInDirectory(seriesDir, _notUpscaledRoot)
        );
        Assert.True(ChapterMergePendingRecovery.HasPendingJournals([_notUpscaledRoot]));
        Assert.True(File.Exists(Path.Combine(realSeriesDir, Path.GetFileName(journalPath))));

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.Equal("previous", await File.ReadAllTextAsync(targetPath, ct));
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(backupPath));
        Assert.False(File.Exists(stagingPath));
        Assert.Equal("part-bytes", await File.ReadAllTextAsync(partPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EnumerateJournalFiles_SkipsEscapingSymlinkedDirectory()
    {
        if (!TryCreateEscapingDirectoryLink(out string outsideDir, out string aliasDir))
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        string outsideJournal = Path.Combine(
            outsideDir,
            TempSiblingPath.MergeJournalFileName("escaped")
        );
        File.WriteAllText(outsideJournal, "{}");

        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Empty(
            ChapterMergeJournal.EnumerateJournalFilesInDirectory(aliasDir, _notUpscaledRoot)
        );
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("prefix")]
    [InlineData("directory")]
    public async Task RecoverAsync_ForgedRevertRollbackWithInvalidBackupLocation_RefusesAndPreservesVictim(
        string invalidLocation
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int targetChapterId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedMergedChapterAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string otherDir = Path.Combine(_notUpscaledRoot, "Other");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(otherDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredHash = await WriteTextAndHashAsync(targetPath, "restored-base", ct);
        string backupPath =
            invalidLocation == "prefix"
                ? Path.Combine(seriesDir, ".miwu-wrongprefix.cbz")
                : Path.Combine(otherDir, TempSiblingPath.BackupSafetyPrefix + "wrongdir.cbz");
        string mergedHash = await WriteTextAndHashAsync(backupPath, "merged-archive", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(
            targetPath,
            "badrevertbackup" + invalidLocation
        );
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "badrevertbackup" + invalidLocation,
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = targetChapterId,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = "persisted-base-hash",
                        PageNames = ["0000.png", "0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = "persisted-part-hash",
                        PageNames = ["0002.png"],
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredInPlacePartHash = restoredHash,
                },
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedRevertForwardWithBackupHashMismatch_RefusesAndPreservesAll()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int targetChapterId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedMergedChapterAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string normalBackupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "reverthash-normal.cbz"
        );
        string upscaledBackupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "reverthash-up.cbz"
        );
        string restoredNormalHash = await WriteTextAndHashAsync(targetPath, "restored-base", ct);
        string restoredPartHash = await WriteTextAndHashAsync(
            restoredPartPath,
            "restored-part",
            ct
        );
        string mergedNormalHash = await WriteTextAndHashAsync(
            normalBackupPath,
            "merged-normal",
            ct
        );
        string restoredUpscaledHash = await WriteTextAndHashAsync(
            upscaledTargetPath,
            "restored-upscaled",
            ct
        );
        await File.WriteAllTextAsync(upscaledBackupPath, "tampered-upscaled-backup", ct);
        string mergedUpscaledHash = ContentHash.ComputeSha256Hex(
            Encoding.UTF8.GetBytes("merged-upscaled")
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "reverthashmismatch");
        ChapterMergeJournalRecord record = CreateRevertJournalRecord(
            library,
            manga,
            targetChapterId,
            targetPath,
            restoredPartPath,
            upscaledTargetPath,
            normalBackupPath,
            upscaledBackupPath,
            "reverthashmismatch",
            mergedNormalHash,
            restoredNormalHash,
            mergedUpscaledHash,
            restoredUpscaledHash,
            restoredPartHash,
            ChapterMergeJournalPhase.DbCommitted
        );
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        await using (ApplicationDbContext deleteRow = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await deleteRow.Chapters.SingleAsync(
                c => c.Id == targetChapterId,
                ct
            );
            deleteRow.Chapters.Remove(mergedRow);
            await deleteRow.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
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
            heldBatch: null,
            NullLogger.Instance,
            ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("restored-upscaled", await File.ReadAllTextAsync(upscaledTargetPath, ct));
        Assert.True(File.Exists(normalBackupPath));
        Assert.True(File.Exists(upscaledBackupPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedInPlaceRevertForwardWithoutMatchingResultingPart_RefusesAndPreservesBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int targetChapterId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, targetChapterId) = await SeedMergedChapterAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string normalBackupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedforwardmember-normal.cbz"
        );
        string upscaledBackupPath = Path.Combine(
            upscaledSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedforwardmember-up.cbz"
        );
        string restoredNormalHash = await WriteTextAndHashAsync(targetPath, "restored-base", ct);
        string restoredPartHash = await WriteTextAndHashAsync(
            restoredPartPath,
            "restored-part",
            ct
        );
        string mergedNormalHash = await WriteTextAndHashAsync(
            normalBackupPath,
            "merged-normal",
            ct
        );
        string restoredUpscaledHash = await WriteTextAndHashAsync(
            upscaledTargetPath,
            "restored-upscaled",
            ct
        );
        string mergedUpscaledHash = await WriteTextAndHashAsync(
            upscaledBackupPath,
            "merged-upscaled",
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "forgedforwardmember");
        ChapterMergeJournalRecord record = CreateRevertJournalRecord(
            library,
            manga,
            targetChapterId,
            targetPath,
            restoredPartPath,
            upscaledTargetPath,
            normalBackupPath,
            upscaledBackupPath,
            "forgedforwardmember",
            mergedNormalHash,
            restoredNormalHash,
            mergedUpscaledHash,
            restoredUpscaledHash,
            restoredPartHash,
            ChapterMergeJournalPhase.DbCommitted
        );
        record.ResultingOriginalParts![0].ContentHash = string.Empty;
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        await using (ApplicationDbContext rows = await _database.CreateContextAsync(ct))
        {
            Chapter mergedRow = await rows.Chapters.SingleAsync(c => c.Id == targetChapterId, ct);
            Manga restoredManga = await rows.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            rows.Chapters.Remove(mergedRow);
            rows.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    Manga = restoredManga,
                }
            );
            await rows.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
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
            heldBatch: null,
            NullLogger.Instance,
            ct,
            mutationGuard: guard
        );

        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, result.Outcome);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(targetPath, ct));
        Assert.True(File.Exists(normalBackupPath));
        Assert.True(File.Exists(upscaledBackupPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_ForgedRevertJournalUsingUpscaledRootAsLibraryRoot_RefusesAndPreservesUpscaledArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedLibraryAsync(setup, ct);
        }

        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string victimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "victim-upscaled", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgeduprevertroot");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgeduprevertroot",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 424242,
                LibraryRoot = _upscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = true,
                TargetPreHash = victimHash,
                TargetPostHash = victimHash,
                Revert = new ChapterMergeJournalRevertFiles(),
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.Contains("upscaled", summary.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-upscaled", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_ForgedMergeJournalUsingUpscaledRootAsLibraryRoot_RefusesAndPreservesUpscaledArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedLibraryAsync(setup, ct);
        }

        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesDir);
        string victimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "victim-upscaled", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgedupmergeroot");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedupmergeroot",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 424242,
                LibraryRoot = _upscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = false,
                TargetPostHash = victimHash,
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.Contains("upscaled", summary.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-upscaled", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_UpscaledTargetDeclaredUnderNormalLibraryRoot_IsForeignAndPreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string victimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string victimHash = await WriteTextAndHashAsync(victimPath, "victim-upscaled", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(
            Path.Combine(seriesDir, "Chapter 30.cbz"),
            "forgedupscaleddeclarednormal"
        );
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedupscaleddeclarednormal",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 424242,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = false,
                TargetPostHash = victimHash,
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-upscaled", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedMergeStagingTempPointingAnotherArchiveOrOutsideSibling_RefusesAndPreserves(
        bool anotherArchive
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string otherDir = Path.Combine(_notUpscaledRoot, "Other");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(otherDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postingHash = await WriteTextAndHashAsync(targetPath, "published", ct);
        string stagingName = Path.GetFileName(TempSiblingPath.For(targetPath, "merge"));
        string victimPath = anotherArchive
            ? Path.Combine(seriesDir, "Victim.cbz")
            : Path.Combine(otherDir, stagingName);
        await WriteTextAndHashAsync(victimPath, "victim-bytes", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(
            targetPath,
            anotherArchive ? "forgedstagingarchive" : "forgedstagingsibling"
        );
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = anotherArchive ? "forgedstagingarchive" : "forgedstagingsibling",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 424242,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = postingHash,
                StagingTempPath = victimPath,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.Contains("staging", summary.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-bytes", await File.ReadAllTextAsync(victimPath, ct));
        Assert.Equal("published", await File.ReadAllTextAsync(targetPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Guard_ForgedStagingTempPaths_RefusesDeleteAndPreservesArchives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "target", ct);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        await WriteTextAndHashAsync(victimPath, "victim-normal", ct);
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(upscaledTargetPath, "up-target", ct);
        string upscaledVictimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        await WriteTextAndHashAsync(upscaledVictimPath, "victim-upscaled", ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeRecoveryMutationGuard guard =
            ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                db,
                library,
                heldBatch: null,
                NullLogger.Instance
            );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "guardforgedstaging",
            Kind = ChapterMergeJournalKind.Merge,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = target.Id,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = false,
            StagingTempPath = victimPath,
            Upscaled = new ChapterMergeJournalUpscaledFiles
            {
                TargetFullPath = upscaledTargetPath,
                StagingTempPath = upscaledVictimPath,
            },
            Phase = ChapterMergeJournalPhase.Published,
        };

        ArchiveDecision normalDecision = await guard.DeleteAsync(record, victimPath, ct);
        ArchiveDecision upscaledDecision = await guard.DeleteAsync(record, upscaledVictimPath, ct);

        Assert.Equal(ArchiveMutationDecision.Refuse, normalDecision.Action);
        Assert.Contains("staging", normalDecision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ArchiveMutationDecision.Refuse, upscaledDecision.Action);
        Assert.Contains("staging", upscaledDecision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("victim-normal", await File.ReadAllTextAsync(victimPath, ct));
        Assert.Equal("victim-upscaled", await File.ReadAllTextAsync(upscaledVictimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedBaseInPlaceEvidenceWithUnconfiguredAdditionalRoot_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string outsideRoot = Path.Combine(_root, "outside-ingest");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(outsideRoot);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "published-merged", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedaddroot.cbz"
        );
        string preHash = await WriteTextAndHashAsync(backupPath, "previous-merged", ct);
        string consumedPath = Path.Combine(outsideRoot, "Chapter 20.2.cbz");
        string consumedHash = await WriteTextAndHashAsync(consumedPath, "ingest-part-bytes", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "forgedaddroot");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedaddroot",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                AdditionalRoots = [outsideRoot],
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = target.Id,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = preHash,
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalRelativePath = "Chapter 20.2.cbz",
                        ContentHash = consumedHash,
                        PageNames = ["0001.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                    },
                ],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedPath,
                        RelativePath = "Chapter 20.2.cbz",
                        ContentHash = consumedHash,
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("published-merged", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("previous-merged", await File.ReadAllTextAsync(backupPath, ct));
        Assert.Equal("ingest-part-bytes", await File.ReadAllTextAsync(consumedPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedBaseInPlaceEvidenceWithWrongSiblingFileHash_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int baseId;
        int partId;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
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
            var baseRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            var partRow = new Chapter
            {
                FileName = "Chapter 20.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                Manga = manga,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            setup.Chapters.AddRange(baseRow, partRow);
            await setup.SaveChangesAsync(ct);
            baseId = baseRow.Id;
            partId = partRow.Id;
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string partPath = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "published-merged", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "wrongsiblinghash.cbz"
        );
        string preHash = await WriteTextAndHashAsync(backupPath, "previous-merged", ct);
        await WriteTextAndHashAsync(partPath, "tampered-sibling-bytes", ct);
        string expectedPartHash = ContentHash.ComputeSha256Hex(
            Encoding.UTF8.GetBytes("expected-sibling-bytes")
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "wrongsiblinghash");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "wrongsiblinghash",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = baseId,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = baseId,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = preHash,
                        PageNames = ["0000.png", "0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalChapterId = partId,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = expectedPartHash,
                        PageNames = ["0002.png"],
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("published-merged", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("previous-merged", await File.ReadAllTextAsync(backupPath, ct));
        Assert.Equal("tampered-sibling-bytes", await File.ReadAllTextAsync(partPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_ForgedUpscaledStagingTempPointingUpscaledArchive_RefusesAndPreserves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, _) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string upscaledTargetPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string victimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        string targetHash = await WriteTextAndHashAsync(targetPath, "published", ct);
        string upscaledTargetHash = await WriteTextAndHashAsync(
            upscaledTargetPath,
            "upscaled-published",
            ct
        );
        await WriteTextAndHashAsync(victimPath, "victim-upscaled", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "forgedupstaging");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedupstaging",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 424242,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = targetHash,
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = false,
                    TargetFullPath = upscaledTargetPath,
                    StagingTempPath = victimPath,
                    TargetPostHash = upscaledTargetHash,
                    ConsumedFiles = [],
                },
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.Contains("staging", summary.ConflictReason!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("published", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("upscaled-published", await File.ReadAllTextAsync(upscaledTargetPath, ct));
        Assert.Equal("victim-upscaled", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedBaseInPlaceNormalPartUsingUpscaledConsumedEvidence_RefusesAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        string victimPostHash = await WriteTextAndHashAsync(victimPath, "victim-original", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "crossrole.cbz"
        );
        string backupHash = await WriteTextAndHashAsync(backupPath, "forged-backup", ct);
        string upscaledPartPath = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        string upscaledPartHash = await WriteTextAndHashAsync(
            upscaledPartPath,
            "upscaled-part-bytes",
            ct
        );
        string relativePartPath = Path.Combine("Test Manga", "Chapter 20.2.cbz");
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "crossrolenormal");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "crossrolenormal",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = victim.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = backupHash,
                TargetPostHash = victimPostHash,
                Upscaled = new ChapterMergeJournalUpscaledFiles
                {
                    TargetPreExisted = false,
                    ConsumedFiles =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = upscaledPartPath,
                            RelativePath = relativePartPath,
                            ContentHash = upscaledPartHash,
                            ChapterId = 424242,
                            IsUpscaled = true,
                            Role = "UpscaledPart",
                        },
                    ],
                },
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Victim.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = victim.Id,
                        OriginalRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                        ContentHash = backupHash,
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalChapterId = 424242,
                        OriginalRelativePath = relativePartPath,
                        ContentHash = upscaledPartHash,
                        PageNames = ["0001.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("victim-original", await File.ReadAllTextAsync(victimPath, ct));
        Assert.Equal("forged-backup", await File.ReadAllTextAsync(backupPath, ct));
        Assert.Equal("upscaled-part-bytes", await File.ReadAllTextAsync(upscaledPartPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_LegitimateBaseInPlaceRollbackWithNormalIngestConsumedSibling_RestoresBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ingestRoot = Path.Combine(_root, "ingest-legit-consume");
        Directory.CreateDirectory(ingestRoot);
        Library library;
        Manga manga;
        Chapter target;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, target) = await SeedLibraryAsync(setup, ct, ingestPaths: [ingestRoot]);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string ingestSeriesDir = Path.Combine(ingestRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(ingestSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string postHash = await WriteTextAndHashAsync(targetPath, "published-merged", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "legitconsume.cbz"
        );
        string preHash = await WriteTextAndHashAsync(backupPath, "previous-target", ct);
        string consumedPath = Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz");
        string consumedHash = await WriteTextAndHashAsync(consumedPath, "ingest-part-bytes", ct);
        string relativePartPath = Path.Combine("Test Manga", "Chapter 20.2.cbz");
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "legitconsume");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "legitconsume",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = target.Id,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                AdditionalRoots = [ingestRoot],
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = preHash,
                TargetPostHash = postHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalChapterId = target.Id,
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = preHash,
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalRelativePath = relativePartPath,
                        ContentHash = consumedHash,
                        PageNames = ["0001.png"],
                        StartPageIndex = 1,
                        EndPageIndex = 1,
                    },
                ],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedPath,
                        RelativePath = relativePartPath,
                        ContentHash = consumedHash,
                        IsUpscaled = false,
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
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

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.False(File.Exists(journalPath));
        Assert.Equal("previous-target", await File.ReadAllTextAsync(targetPath, ct));
        Assert.False(File.Exists(backupPath));
        Assert.Equal("ingest-part-bytes", await File.ReadAllTextAsync(consumedPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverAsync_ForgedForwardRevertPointingAtOldUnrelatedUnmergedRow_RefusesAndPreservesBackup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter victim;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga, victim) = await SeedLibraryAsync(setup, ct, addVictimChapter: true);
        }

        await using (ApplicationDbContext age = await _database.CreateContextAsync(ct))
        {
            Chapter row = await age.Chapters.SingleAsync(c => c.Id == victim.Id, ct);
            row.CreatedAt = DateTime.UtcNow - TimeSpan.FromDays(2);
            await age.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string victimPath = Path.Combine(seriesDir, "Victim.cbz");
        string restoredHash = await WriteTextAndHashAsync(victimPath, "restored-victim", ct);
        string backupPath = Path.Combine(
            seriesDir,
            TempSiblingPath.BackupSafetyPrefix + "forgedforwardold.cbz"
        );
        string mergedHash = await WriteTextAndHashAsync(backupPath, "merged-archive", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(victimPath, "forgedforwardold");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "forgedforwardold",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = victimPath,
                TargetRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = mergedHash,
                TargetPostHash = restoredHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Victim.cbz",
                        ChapterNumber = "20",
                        OriginalRelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                        ContentHash = restoredHash,
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredInPlacePartHash = restoredHash,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
                CreatedAtUtc = DateTime.UtcNow,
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

        Assert.True(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(File.Exists(journalPath));
        Assert.Equal("restored-victim", await File.ReadAllTextAsync(victimPath, ct));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(backupPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Guard_AdditionalRootAliasingUpscaledRoot_IsRejectedAndPreservesVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "target", ct);
        string victimPath = Path.Combine(upscaledSeriesDir, "Victim.cbz");
        await WriteTextAndHashAsync(victimPath, "victim-bytes", ct);

        var guard = new ChapterMergeRecoveryMutationGuard(
            (requiredRoots, _) =>
                Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(1, targetPath)],
                        libraryRoots: requiredRoots
                    )
                ),
            heldBatch: null,
            logger: NullLogger.Instance,
            allowedLibraryRoots: [_notUpscaledRoot],
            allowedAdditionalRoots: [_upscaledRoot],
            allowedUpscaledRoots: [_upscaledRoot]
        );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "additionalaliasupscaled",
            Kind = ChapterMergeJournalKind.Merge,
            TargetChapterId = 1,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            AdditionalRoots = [_upscaledRoot],
            TargetFullPath = targetPath,
            TargetPreExisted = false,
            Phase = ChapterMergeJournalPhase.Published,
        };

        ArchiveDecision decision = await guard.DeleteAsync(record, victimPath, ct);

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("aliases the upscaled library root", decision.Reason);
        Assert.Equal("victim-bytes", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Guard_DuplicateAdditionalRootAliases_AreRejectedAndPreserveVictim()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ingestRoot = Path.Combine(_root, "duplicate-roots");
        Directory.CreateDirectory(ingestRoot);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        await WriteTextAndHashAsync(targetPath, "target", ct);
        string victimPath = Path.Combine(ingestRoot, "victim.cbz");
        await WriteTextAndHashAsync(victimPath, "victim-bytes", ct);

        var guard = new ChapterMergeRecoveryMutationGuard(
            (requiredRoots, _) =>
                Task.FromResult(
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(1, targetPath)],
                        libraryRoots: requiredRoots
                    )
                ),
            heldBatch: null,
            logger: NullLogger.Instance,
            allowedLibraryRoots: [_notUpscaledRoot],
            allowedAdditionalRoots: [ingestRoot],
            allowedUpscaledRoots: [_upscaledRoot]
        );
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "additionalaliasduplicate",
            Kind = ChapterMergeJournalKind.Merge,
            TargetChapterId = 1,
            LibraryRoot = _notUpscaledRoot,
            UpscaledLibraryRoot = _upscaledRoot,
            AdditionalRoots = [ingestRoot, Path.Combine(ingestRoot, ".")],
            TargetFullPath = targetPath,
            TargetPreExisted = false,
            Phase = ChapterMergeJournalPhase.Published,
        };

        ArchiveDecision decision = await guard.DeleteAsync(record, victimPath, ct);

        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("repeats or aliases another journal additional root", decision.Reason);
        Assert.Equal("victim-bytes", await File.ReadAllTextAsync(victimPath, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Guard_HasIngestConsumedEvidence_IsRoleAndRootScoped()
    {
        string normalRoot = Path.Combine(_root, "scope-normal");
        string upscaledRoot = Path.Combine(_root, "scope-upscaled");
        Directory.CreateDirectory(Path.Combine(normalRoot, "Test Manga"));
        Directory.CreateDirectory(Path.Combine(upscaledRoot, "Test Manga"));
        string normalFile = Path.Combine(normalRoot, "Test Manga", "Chapter 20.2.cbz");
        string upscaledFile = Path.Combine(upscaledRoot, "Test Manga", "Chapter 20.2.cbz");
        File.WriteAllText(normalFile, "normal-part-bytes");
        File.WriteAllText(upscaledFile, "upscaled-part-bytes");
        string normalHash = ContentHash.ComputeSha256Hex(
            System.Text.Encoding.UTF8.GetBytes("normal-part-bytes")
        );
        string upscaledHash = ContentHash.ComputeSha256Hex(
            System.Text.Encoding.UTF8.GetBytes("upscaled-part-bytes")
        );
        string relativePartPath = Path.Combine("Test Manga", "Chapter 20.2.cbz");

        static OriginalChapterPart Part(string relativePath, string hash) =>
            new()
            {
                FileName = "Chapter 20.2.cbz",
                ChapterNumber = "20.2",
                OriginalRelativePath = relativePath,
                ContentHash = hash,
                PageNames = ["0001.png"],
                StartPageIndex = 0,
                EndPageIndex = 0,
            };

        var normalEntry = new ChapterMergeJournalConsumedFile
        {
            FullPath = normalFile,
            RelativePath = relativePartPath,
            ContentHash = normalHash,
            IsUpscaled = false,
            Role = "OriginalPart",
        };
        var upscaledEntry = new ChapterMergeJournalConsumedFile
        {
            FullPath = upscaledFile,
            RelativePath = relativePartPath,
            ContentHash = upscaledHash,
            IsUpscaled = true,
            Role = "UpscaledPart",
        };
        ChapterMergeJournalRecord Record(
            List<ChapterMergeJournalConsumedFile> normal,
            List<ChapterMergeJournalConsumedFile>? upscaled = null
        ) =>
            new()
            {
                OperationId = "scopecheck",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = normalRoot,
                UpscaledLibraryRoot = upscaledRoot,
                TargetFullPath = Path.Combine(normalRoot, "Test Manga", "Chapter 20.cbz"),
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                ConsumedFiles = normal,
                Upscaled = upscaled is null
                    ? null
                    : new ChapterMergeJournalUpscaledFiles { ConsumedFiles = upscaled },
            };

        ChapterMergeRecoveryMutationGuard guard = new(
            (requiredRoots, _) =>
                Task.FromResult(OriginalArchiveIndex.FromEntries([], libraryRoots: requiredRoots)),
            heldBatch: null,
            allowedLibraryRoots: [normalRoot],
            allowedUpscaledRoots: [upscaledRoot]
        );

        ChapterMergeJournalRecord roleScoped = Record([normalEntry], [upscaledEntry]);
        Assert.True(
            guard.HasIngestConsumedEvidence(
                roleScoped,
                Part(relativePartPath, normalHash),
                isUpscaled: false,
                out string normalFailure
            ),
            normalFailure
        );
        Assert.True(
            guard.HasIngestConsumedEvidence(
                roleScoped,
                Part(relativePartPath, upscaledHash),
                isUpscaled: true,
                out string upscaledFailure
            ),
            upscaledFailure
        );
        Assert.False(
            guard.HasIngestConsumedEvidence(
                roleScoped,
                Part(relativePartPath, upscaledHash),
                isUpscaled: false,
                out _
            )
        );
        Assert.False(
            guard.HasIngestConsumedEvidence(
                roleScoped,
                Part(relativePartPath, normalHash),
                isUpscaled: true,
                out _
            )
        );

        ChapterMergeJournalRecord wrongNormalRoot = Record([
            new ChapterMergeJournalConsumedFile
            {
                FullPath = upscaledFile,
                RelativePath = relativePartPath,
                ContentHash = upscaledHash,
                IsUpscaled = false,
                Role = "OriginalPart",
            },
        ]);
        Assert.False(
            guard.HasIngestConsumedEvidence(
                wrongNormalRoot,
                Part(relativePartPath, upscaledHash),
                isUpscaled: false,
                out _
            )
        );
        ChapterMergeJournalRecord wrongUpscaledRoot = Record(
            [],
            [
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = normalFile,
                    RelativePath = relativePartPath,
                    ContentHash = normalHash,
                    IsUpscaled = true,
                    Role = "UpscaledPart",
                },
            ]
        );
        Assert.False(
            guard.HasIngestConsumedEvidence(
                wrongUpscaledRoot,
                Part(relativePartPath, normalHash),
                isUpscaled: true,
                out _
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Guard_HasIngestConsumedEvidence_BindsRenamedSourceRelativePathAndRejectsForgery()
    {
        string normalRoot = Path.Combine(_root, "renamed-normal");
        string upscaledRoot = Path.Combine(_root, "renamed-upscaled");
        string ingestRoot = Path.Combine(_root, "renamed-ingest");
        string otherRoot = Path.Combine(_root, "renamed-other");
        Directory.CreateDirectory(Path.Combine(normalRoot, "Test Manga"));
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(otherRoot);
        string sourceRelative = Path.Combine("Original Series", "Chapter 20.2.cbz");
        string sourcePath = Path.Combine(ingestRoot, sourceRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        byte[] sourceBytes = Encoding.UTF8.GetBytes("renamed-ingest-part-bytes");
        File.WriteAllBytes(sourcePath, sourceBytes);
        string otherPath = Path.Combine(otherRoot, sourceRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(otherPath)!);
        File.WriteAllBytes(otherPath, sourceBytes);
        string hash = ContentHash.ComputeSha256Hex(sourceBytes);
        string renamedRelative = Path.Combine("Test Manga", "Chapter 20.2 [Digital].cbz");

        var part = new OriginalChapterPart
        {
            FileName = "Chapter 20.2 [Digital].cbz",
            ChapterNumber = "20.2",
            OriginalRelativePath = renamedRelative,
            ContentHash = hash,
            PageNames = ["0001.png"],
            StartPageIndex = 0,
            EndPageIndex = 0,
        };

        ChapterMergeJournalConsumedFile Entry(
            string fullPath = "",
            string? relativePath = null,
            string? sourceRelativePath = null
        ) =>
            new()
            {
                FullPath = string.IsNullOrEmpty(fullPath) ? sourcePath : fullPath,
                RelativePath = relativePath ?? renamedRelative,
                SourceRelativePath = sourceRelativePath ?? sourceRelative,
                ContentHash = hash,
                IsUpscaled = false,
                Role = "OriginalPart",
            };
        ChapterMergeJournalRecord Record(
            ChapterMergeJournalConsumedFile consumed,
            string additionalRoot
        ) =>
            new()
            {
                OperationId = "renamedevidence",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = normalRoot,
                UpscaledLibraryRoot = upscaledRoot,
                AdditionalRoots = [additionalRoot],
                TargetFullPath = Path.Combine(normalRoot, "Test Manga", "Chapter 20.cbz"),
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                ConsumedFiles = [consumed],
            };

        var guard = new ChapterMergeRecoveryMutationGuard(
            (requiredRoots, _) =>
                Task.FromResult(OriginalArchiveIndex.FromEntries([], libraryRoots: requiredRoots)),
            heldBatch: null,
            logger: NullLogger.Instance,
            allowedLibraryRoots: [normalRoot],
            allowedAdditionalRoots: [ingestRoot],
            allowedUpscaledRoots: [upscaledRoot]
        );

        ChapterMergeJournalRecord valid = Record(Entry(), ingestRoot);
        Assert.True(
            guard.HasIngestConsumedEvidence(valid, part, isUpscaled: false, out string failure),
            failure
        );

        ChapterMergeJournalRecord mismatchedSource = Record(
            Entry(sourceRelativePath: Path.Combine("Original Series", "Chapter 20.3.cbz")),
            ingestRoot
        );
        Assert.False(
            guard.HasIngestConsumedEvidence(mismatchedSource, part, isUpscaled: false, out _)
        );

        ChapterMergeJournalRecord mismatchedRenamedRelative = Record(
            Entry(relativePath: Path.Combine("Test Manga", "Chapter 20.2.cbz")),
            ingestRoot
        );
        Assert.False(
            guard.HasIngestConsumedEvidence(
                mismatchedRenamedRelative,
                part,
                isUpscaled: false,
                out _
            )
        );

        ChapterMergeJournalRecord wrongRootFile = Record(Entry(fullPath: otherPath), ingestRoot);
        Assert.False(
            guard.HasIngestConsumedEvidence(wrongRootFile, part, isUpscaled: false, out _)
        );

        ChapterMergeJournalRecord unconfiguredAdditionalRoot = Record(Entry(), otherRoot);
        Assert.False(
            guard.HasIngestConsumedEvidence(
                unconfiguredAdditionalRoot,
                part,
                isUpscaled: false,
                out _
            )
        );

        ChapterMergeJournalConsumedFile legacyNoSourceRelative = Entry();
        legacyNoSourceRelative.SourceRelativePath = null;
        Assert.False(
            guard.HasIngestConsumedEvidence(
                Record(legacyNoSourceRelative, ingestRoot),
                part,
                isUpscaled: false,
                out _
            )
        );
    }

    private async Task<(Library Library, Manga Manga, int ChapterId)> SeedMergedChapterAsync(
        ApplicationDbContext setup,
        CancellationToken ct
    )
    {
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = _upscaledRoot,
            MergeChapterParts = true,
        };
        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            MergeChapterParts = true,
        };
        var chapter = new Chapter
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            Manga = manga,
        };
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        setup.Chapters.Add(chapter);
        await setup.SaveChangesAsync(ct);
        setup.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                ChapterId = chapter.Id,
                MergedChapterNumber = "20",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                        ContentHash = "persisted-base-hash",
                        PageNames = ["0000.png", "0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = "persisted-part-hash",
                        PageNames = ["0002.png"],
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                    },
                ],
            }
        );
        await setup.SaveChangesAsync(ct);
        return (library, manga, chapter.Id);
    }

    private static ChapterMergeJournalRecord CreateRevertJournalRecord(
        Library library,
        Manga manga,
        int targetChapterId,
        string targetPath,
        string restoredPartPath,
        string upscaledTargetPath,
        string normalBackupPath,
        string upscaledBackupPath,
        string operationId,
        string mergedNormalHash,
        string restoredNormalHash,
        string mergedUpscaledHash,
        string restoredUpscaledHash,
        string restoredPartHash,
        ChapterMergeJournalPhase phase
    )
    {
        string upscaledRestoredPartPath = Path.Combine(
            Path.GetDirectoryName(upscaledTargetPath)!,
            "Chapter 20.2.cbz"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledRestoredPartPath)!);
        File.WriteAllText(upscaledRestoredPartPath, "restored-upscaled-part");
        string upscaledRestoredPartHash = ContentHash.ComputeSha256Hex(
            Encoding.UTF8.GetBytes("restored-upscaled-part")
        );
        return new ChapterMergeJournalRecord
        {
            OperationId = operationId,
            Kind = ChapterMergeJournalKind.Revert,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = targetChapterId,
            LibraryRoot = library.NotUpscaledLibraryPath,
            UpscaledLibraryRoot = library.UpscaledLibraryPath,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = true,
            BackupPath = normalBackupPath,
            TargetPreHash = mergedNormalHash,
            TargetPostHash = mergedNormalHash,
            ResultingOriginalParts =
            [
                new OriginalChapterPart
                {
                    FileName = "Chapter 20.cbz",
                    ChapterNumber = "20",
                    OriginalChapterId = targetChapterId,
                    OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                    ContentHash = "persisted-base-hash",
                    PageNames = ["0000.png", "0001.png"],
                    StartPageIndex = 0,
                    EndPageIndex = 1,
                },
                new OriginalChapterPart
                {
                    FileName = "Chapter 20.2.cbz",
                    ChapterNumber = "20.2",
                    OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                    ContentHash = "persisted-part-hash",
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
                        RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = restoredPartHash,
                        Role = "RestoredPart",
                    },
                ],
                RestoredUpscaledParts =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = upscaledRestoredPartPath,
                        RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        ContentHash = upscaledRestoredPartHash,
                        Role = "RestoredUpscaledPart",
                        IsUpscaled = true,
                    },
                ],
                StagingTempPaths = [],
                UpscaledMergedArchivePath = upscaledTargetPath,
                UpscaledMergedArchiveHash = mergedUpscaledHash,
                UpscaledMergedArchiveBackupPath = upscaledBackupPath,
                RestoredInPlacePartHash = restoredNormalHash,
                UpscaledRestoredInPlacePartHash = restoredUpscaledHash,
            },
            Phase = phase,
        };
    }

    private bool TryCreateContainedSeriesSymlink(out string realSeriesDir, out string seriesDir)
    {
        realSeriesDir = Path.Combine(_notUpscaledRoot, "real-series");
        seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(realSeriesDir);
        try
        {
            Directory.CreateSymbolicLink(seriesDir, realSeriesDir);
            return true;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private bool TryCreateEscapingDirectoryLink(out string outsideDir, out string aliasDir)
    {
        outsideDir = Path.Combine(_root, "outside-" + Guid.NewGuid().ToString("N"));
        aliasDir = Path.Combine(_notUpscaledRoot, "escape-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            Directory.CreateSymbolicLink(aliasDir, outsideDir);
            return true;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private async Task<(Library Library, Manga Manga, Chapter Target)> SeedLibraryAsync(
        ApplicationDbContext setup,
        CancellationToken ct,
        IReadOnlyList<string>? ingestPaths = null,
        bool addVictimChapter = false,
        bool addMergedInfo = false,
        string? mergedOperationId = null
    )
    {
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = _upscaledRoot,
            MergeChapterParts = true,
            IngestPaths = ingestPaths is null
                ? []
                : ingestPaths
                    .Select(
                        (path, index) => new LibraryIngestPath { Path = path, SortOrder = index }
                    )
                    .ToList(),
        };
        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            MergeChapterParts = true,
        };
        var target = new Chapter
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            Manga = manga,
            MangaId = 0,
        };
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        setup.Chapters.Add(target);
        if (addVictimChapter)
        {
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Victim.cbz",
                    RelativePath = Path.Combine("Test Manga", "Victim.cbz"),
                    Manga = manga,
                }
            );
        }

        await setup.SaveChangesAsync(ct);
        target.MangaId = manga.Id;
        if (addMergedInfo)
        {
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
                            OperationId = mergedOperationId ?? "seedoperation",
                            OriginalRelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            OriginalChapterId = 11,
                            ContentHash = "seed-part-hash",
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        if (addVictimChapter)
        {
            Chapter victim = await setup.Chapters.SingleAsync(
                c => c.MangaId == manga.Id && c.FileName == "Victim.cbz",
                ct
            );
            return (library, manga, victim);
        }

        return (library, manga, target);
    }

    private async Task WriteCommittedJournalAsync(
        string journalPath,
        Library library,
        Manga manga,
        int targetChapterId,
        string operationId,
        string targetPath,
        string targetHash,
        IReadOnlyList<string> additionalRoots,
        string consumedPath,
        string consumedHash,
        CancellationToken ct
    )
    {
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = targetChapterId,
                LibraryRoot = _notUpscaledRoot,
                UpscaledLibraryRoot = _upscaledRoot,
                AdditionalRoots = additionalRoots.Count > 0 ? additionalRoots.ToList() : null,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = false,
                TargetPostHash = targetHash,
                ExpectedPageCount = 1,
                ExpectedPageNames = ["0000.png"],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumedPath,
                        RelativePath = Path.GetFileName(consumedPath),
                        ContentHash = consumedHash,
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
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

    private bool IsCaseSensitiveDirectory(string parent, string first, string second)
    {
        string[] names = Directory
            .EnumerateDirectories(parent)
            .Select(directory => Path.GetFileName(directory))
            .Where(name => name is not null)
            .Select(name => name!)
            .ToArray();
        return names.Contains(first, StringComparer.Ordinal)
            && names.Contains(second, StringComparer.Ordinal);
    }

    private bool TryCreateDirectoryLink(out string outsideRoot, out string aliasDir)
    {
        outsideRoot = Path.Combine(_root, "outside-" + Guid.NewGuid().ToString("N"));
        aliasDir = Path.Combine(_notUpscaledRoot, "alias-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideRoot);
        try
        {
            Directory.CreateSymbolicLink(aliasDir, outsideRoot);
            return true;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
