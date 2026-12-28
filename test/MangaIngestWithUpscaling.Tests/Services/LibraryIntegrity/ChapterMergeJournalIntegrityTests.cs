using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

public class ChapterMergeJournalIntegrityTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly IMetadataHandlingService _metadata;
    private readonly IChapterInIngestRecognitionService _chapterRecognition;
    private readonly IUpscalerJsonHandlingService _upscalerJsonHandling;
    private readonly IFileSystem _fileSystem;
    private readonly ITaskQueue _taskQueue;
    private readonly ICbzConverter _cbzConverter;
    private readonly ISplitProcessingCoordinator _splitCoordinator;
    private readonly IOptions<IntegrityCheckerConfig> _options;

    public ChapterMergeJournalIntegrityTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("journal-integrity-").FullName;
        _notUpscaledRoot = Path.Combine(_root, "not-upscaled");
        Directory.CreateDirectory(_notUpscaledRoot);
        _metadata = Substitute.For<IMetadataHandlingService>();
        _chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        _upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        _fileSystem = Substitute.For<IFileSystem>();
        _taskQueue = Substitute.For<ITaskQueue>();
        _cbzConverter = Substitute.For<ICbzConverter>();
        _splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        _cbzConverter.FixImageExtensionsInCbz(Arg.Any<string>()).Returns(false);
        _options = Options.Create(new IntegrityCheckerConfig { MaxParallelism = 1 });
        StubMetadata();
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
    public async Task OrphanScan_StrayMergedOutputWithSiblingParts_IsNotAdoptedAsPlainChapter_OrdinaryOrphanStillAdopts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
        };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);

        string mergedTarget = Path.Combine(_notUpscaledRoot, "Chapter 20.cbz");
        string part1 = Path.Combine(_notUpscaledRoot, "Chapter 20.1.cbz");
        string part2 = Path.Combine(_notUpscaledRoot, "Chapter 20.2.cbz");
        string ordinary = Path.Combine(_notUpscaledRoot, "Test Series", "Chapter 5.cbz");
        CreateCbz(mergedTarget, [("p1.png", "M1"u8.ToArray())]);
        CreateCbz(part1, [("p1.png", "A"u8.ToArray())]);
        CreateCbz(part2, [("p2.png", "B"u8.ToArray())]);
        CreateCbz(ordinary, [("c.png", "C"u8.ToArray())]);

        SetupFoundChapters(
            _notUpscaledRoot,
            Found("Chapter 20.cbz", "Chapter 20.cbz", "20"),
            Found("Chapter 20.1.cbz", "Chapter 20.1.cbz", "20.1"),
            Found("Chapter 20.2.cbz", "Chapter 20.2.cbz", "20.2"),
            Found("Chapter 5.cbz", Path.Combine("Test Series", "Chapter 5.cbz"), "5")
        );
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);
        bool changed = await checker.CheckForOrphanedFiles(
            library,
            new Progress<IntegrityProgress>(_ => { }),
            baseProgressCount: 0,
            ct
        );

        Assert.True(changed);
        List<Chapter> rows = ctx.Chapters.AsNoTracking().ToList();
        Chapter adopted = Assert.Single(rows, row => row.FileName == "Chapter 5.cbz");
        Assert.Equal(manga.Id, adopted.MangaId);
        Assert.DoesNotContain(rows, row => row.FileName == "Chapter 20.cbz");
        Assert.True(File.Exists(mergedTarget));
        Assert.True(
            File.Exists(part1)
                || File.Exists(Path.Combine(_notUpscaledRoot, "Test Series", "Chapter 20.1.cbz"))
        );
        Assert.True(
            File.Exists(part2)
                || File.Exists(Path.Combine(_notUpscaledRoot, "Test Series", "Chapter 20.2.cbz"))
        );
        Assert.True(File.Exists(ordinary));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("merged chapter output", StringComparison.OrdinalIgnoreCase)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OrphanScan_TrackedSiblingPartInAnotherManga_DoesNotBlockAdoptingUnrelatedOrphan()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
        };
        var mangaA = new Manga { PrimaryTitle = "Series A", Library = library };
        var mangaB = new Manga { PrimaryTitle = "Series B", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.AddRange(mangaA, mangaB);
        await seed.SaveChangesAsync(ct);
        seed.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 5.1.cbz",
                RelativePath = Path.Combine("Series A", "Chapter 5.1.cbz"),
                Manga = mangaA,
            }
        );
        await seed.SaveChangesAsync(ct);

        string orphanPath = Path.Combine(_notUpscaledRoot, "Series B", "Chapter 5.cbz");
        CreateCbz(orphanPath, [("c.png", "C"u8.ToArray())]);
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata("Series B", "Chapter 5", "5")));
        _metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("Series B", "Chapter 5", "5")
                    )
                )
            );
        _chapterRecognition
            .FindAllChaptersAt(_notUpscaledRoot, null, Arg.Any<CancellationToken>())
            .Returns(
                new[]
                {
                    new FoundChapter(
                        "Chapter 5.cbz",
                        Path.Combine("Series B", "Chapter 5.cbz"),
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Series B", "Chapter 5", "5")
                    ),
                }.ToAsyncEnumerable()
            );
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);

        bool changed = await checker.CheckForOrphanedFiles(
            library,
            new Progress<IntegrityProgress>(_ => { }),
            baseProgressCount: 0,
            ct
        );

        Assert.True(changed);
        List<Chapter> rows = ctx.Chapters.AsNoTracking().ToList();
        Chapter adopted = Assert.Single(rows, row =>
            row.FileName == "Chapter 5.cbz" && row.RelativePath.StartsWith("Series B")
        );
        Assert.Equal(mangaB.Id, adopted.MangaId);
        Assert.True(File.Exists(orphanPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IntegrityScan_PreCommitJournal_RollsBackTargetRestoresBackupCleansTempsAndDoesNotAdoptTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
        };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        Chapter mergedRow = new()
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Series", "Chapter 20.cbz"),
            Manga = manga,
        };
        seed.Chapters.Add(mergedRow);
        await seed.SaveChangesAsync(ct);
        seed.MergedChapterInfos.Add(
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
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
            }
        );
        await seed.SaveChangesAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 20.cbz");
        string backup = Path.Combine(seriesDir, ".miwu-backup-precommit.cbz");
        string staging = TempSiblingPath.For(target, "merge");
        string consumed = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string newTarget = Path.Combine(seriesDir, "Chapter 25.cbz");
        byte[] consumedBytes = "part-two"u8.ToArray();
        byte[] orphanNewBytes = "brand-new-merged"u8.ToArray();
        CreateCbz(backup, [("old.png", "OLD"u8.ToArray())]);
        byte[] oldBytes = await File.ReadAllBytesAsync(backup, ct);
        CreateCbz(target, [("new.png", "NEW"u8.ToArray())]);
        byte[] newBytes = await File.ReadAllBytesAsync(target, ct);
        await File.WriteAllBytesAsync(staging, "staging"u8.ToArray(), ct);
        await File.WriteAllBytesAsync(consumed, consumedBytes, ct);
        await File.WriteAllBytesAsync(newTarget, orphanNewBytes, ct);
        string journal1 = ChapterMergeJournal.GetJournalPath(target, "integrity-precommit");
        await ChapterMergeJournal.WriteAsync(
            journal1,
            new ChapterMergeJournalRecord
            {
                OperationId = "integrity-precommit",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                MangaId = manga.Id,
                TargetChapterId = mergedRow.Id,
                TargetFullPath = target,
                TargetPreExisted = true,
                BackupPath = backup,
                StagingTempPath = staging,
                TargetPreHash = ContentHash.ComputeSha256Hex(oldBytes),
                TargetPostHash = ContentHash.ComputeSha256Hex(newBytes),
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                    },
                ],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = consumed,
                        ContentHash = ContentHash.ComputeSha256Hex(consumedBytes),
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );
        string journal2 = ChapterMergeJournal.GetJournalPath(newTarget, "integrity-precommit-new");
        await ChapterMergeJournal.WriteAsync(
            journal2,
            new ChapterMergeJournalRecord
            {
                OperationId = "integrity-precommit-new",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                MangaId = manga.Id,
                TargetFullPath = newTarget,
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(orphanNewBytes),
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );

        SetupFoundChapters(
            _notUpscaledRoot,
            Found("Chapter 20.cbz", Path.Combine("Test Series", "Chapter 20.cbz"), "20")
        );
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);
        bool changed = await checker.CheckIntegrity(library, ct);

        Assert.True(changed);
        Assert.Equal(oldBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.False(File.Exists(backup));
        Assert.False(File.Exists(staging));
        Assert.False(File.Exists(newTarget));
        Assert.Equal(consumedBytes, await File.ReadAllBytesAsync(consumed, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Equal(1, await ctx.Chapters.CountAsync(ct));
        Assert.False(await ctx.Chapters.AnyAsync(c => c.FileName == "Chapter 25.cbz", ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IntegrityScan_CommittedJournal_CleansVerifiedConsumedAndBackup_LeavesChangedConsumedAndJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
        };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        Chapter okRow = new()
        {
            FileName = "Chapter 20.cbz",
            RelativePath = Path.Combine("Test Series", "Chapter 20.cbz"),
            Manga = manga,
        };
        Chapter changedRow = new()
        {
            FileName = "Chapter 25.cbz",
            RelativePath = Path.Combine("Test Series", "Chapter 25.cbz"),
            Manga = manga,
        };
        seed.Chapters.AddRange(okRow, changedRow);
        await seed.SaveChangesAsync(ct);
        seed.MergedChapterInfos.AddRange(
            new MergedChapterInfo
            {
                ChapterId = okRow.Id,
                MergedChapterNumber = "20",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        OperationId = "commit-ok",
                    },
                ],
            },
            new MergedChapterInfo
            {
                ChapterId = changedRow.Id,
                MergedChapterNumber = "25",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 25.1.cbz",
                        ChapterNumber = "25.1",
                        OperationId = "commit-changed",
                    },
                ],
            }
        );
        await seed.SaveChangesAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string targetOk = Path.Combine(seriesDir, "Chapter 20.cbz");
        string targetChanged = Path.Combine(seriesDir, "Chapter 25.cbz");
        byte[] targetOkBytes = "merged-ok"u8.ToArray();
        byte[] targetChangedBytes = "merged-changed"u8.ToArray();
        await File.WriteAllBytesAsync(targetOk, targetOkBytes, ct);
        await File.WriteAllBytesAsync(targetChanged, targetChangedBytes, ct);
        string verifiedConsumed = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string backupOk = Path.Combine(seriesDir, ".miwu-backup-commit-ok.cbz");
        byte[] verifiedBytes = "verified-part"u8.ToArray();
        await File.WriteAllBytesAsync(verifiedConsumed, verifiedBytes, ct);
        await File.WriteAllBytesAsync(backupOk, "old"u8.ToArray(), ct);
        string changedConsumed = Path.Combine(seriesDir, "Chapter 25.1.cbz");
        await File.WriteAllBytesAsync(changedConsumed, "changed-later"u8.ToArray(), ct);

        string journalOk = ChapterMergeJournal.GetJournalPath(targetOk, "commit-ok");
        await ChapterMergeJournal.WriteAsync(
            journalOk,
            new ChapterMergeJournalRecord
            {
                OperationId = "commit-ok",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                MangaId = manga.Id,
                TargetChapterId = okRow.Id,
                TargetFullPath = targetOk,
                TargetPreExisted = true,
                BackupPath = backupOk,
                TargetPreHash = ContentHash.ComputeSha256Hex("old"u8.ToArray()),
                TargetPostHash = ContentHash.ComputeSha256Hex(targetOkBytes),
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = verifiedConsumed,
                        ContentHash = ContentHash.ComputeSha256Hex(verifiedBytes),
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        string journalChanged = ChapterMergeJournal.GetJournalPath(targetChanged, "commit-changed");
        await ChapterMergeJournal.WriteAsync(
            journalChanged,
            new ChapterMergeJournalRecord
            {
                OperationId = "commit-changed",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                MangaId = manga.Id,
                TargetChapterId = changedRow.Id,
                TargetFullPath = targetChanged,
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(targetChangedBytes),
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = changedConsumed,
                        ContentHash = ContentHash.ComputeSha256Hex("original-part"u8.ToArray()),
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        SetupFoundChapters(
            _notUpscaledRoot,
            Found("Chapter 20.cbz", Path.Combine("Test Series", "Chapter 20.cbz"), "20"),
            Found("Chapter 25.cbz", Path.Combine("Test Series", "Chapter 25.cbz"), "25")
        );
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);
        await checker.CheckForOrphanedFiles(
            library,
            new Progress<IntegrityProgress>(_ => { }),
            baseProgressCount: 0,
            ct
        );

        Assert.False(File.Exists(verifiedConsumed));
        Assert.False(File.Exists(backupOk));
        Assert.False(File.Exists(journalOk));
        Assert.True(File.Exists(changedConsumed));
        Assert.Equal("changed-later", await File.ReadAllTextAsync(changedConsumed, ct));
        Assert.True(File.Exists(journalChanged));
        Assert.Equal(2, await ctx.Chapters.CountAsync(ct));
        Assert.True(File.Exists(targetOk));
        Assert.True(File.Exists(targetChanged));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("changed or has no recorded hash", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OrphanScan_MalformedJournalAndSafetyArtifacts_AreReportedUntouchedAndNeverAdopted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
        };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);

        string malformedJournal = Path.Combine(
            _notUpscaledRoot,
            ".miwu-merge-journal-malformed.json"
        );
        await File.WriteAllTextAsync(malformedJournal, "{ not json", ct);
        string backup = Path.Combine(_notUpscaledRoot, ".miwu-backup-artifact.cbz");
        string quarantine = Path.Combine(_notUpscaledRoot, ".miwu-quarantine-artifact.cbz");
        string staged = Path.Combine(_notUpscaledRoot, ".miwu-staged-artifact.cbz");
        byte[] artifactBytes = "safety-artifact"u8.ToArray();
        await File.WriteAllBytesAsync(backup, artifactBytes, ct);
        await File.WriteAllBytesAsync(quarantine, artifactBytes, ct);
        await File.WriteAllBytesAsync(staged, artifactBytes, ct);

        SetupFoundChapters(
            _notUpscaledRoot,
            Found(".miwu-backup-artifact.cbz", ".miwu-backup-artifact.cbz", "1"),
            Found(".miwu-quarantine-artifact.cbz", ".miwu-quarantine-artifact.cbz", "2"),
            Found(".miwu-staged-artifact.cbz", ".miwu-staged-artifact.cbz", "3")
        );
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);
        bool changed = await checker.CheckForOrphanedFiles(
            library,
            new Progress<IntegrityProgress>(_ => { }),
            baseProgressCount: 0,
            ct
        );

        Assert.False(changed);
        Assert.Equal(0, await ctx.Chapters.CountAsync(ct));
        Assert.Equal("{ not json", await File.ReadAllTextAsync(malformedJournal, ct));
        Assert.Equal(artifactBytes, await File.ReadAllBytesAsync(backup, ct));
        Assert.Equal(artifactBytes, await File.ReadAllBytesAsync(quarantine, ct));
        Assert.Equal(artifactBytes, await File.ReadAllBytesAsync(staged, ct));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "merge/revert recovery journal",
                StringComparison.OrdinalIgnoreCase
            )
        );
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("untouched", StringComparison.OrdinalIgnoreCase)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StartupRecoveryHook_RecoversPendingJournalAndIgnoresMalformedWithoutThrowing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library { Name = "Lib", NotUpscaledLibraryPath = _notUpscaledRoot };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 30.cbz");
        byte[] targetBytes = "orphan-target"u8.ToArray();
        await File.WriteAllBytesAsync(target, targetBytes, ct);
        string journal = ChapterMergeJournal.GetJournalPath(target, "startup-precommit");
        await ChapterMergeJournal.WriteAsync(
            journal,
            new ChapterMergeJournalRecord
            {
                OperationId = "startup-precommit",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = target,
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(targetBytes),
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );
        string malformed = Path.Combine(seriesDir, ".miwu-merge-journal-malformed.json");
        await File.WriteAllTextAsync(malformed, "not json", ct);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _database.CreateContext());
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
            // A second call with no recoverable journals is a no-op and also does not throw.
            await recovery.RecoverPendingJournalsAsync(ct);
        }

        Assert.False(File.Exists(target));
        Assert.False(File.Exists(journal));
        Assert.Equal("not json", await File.ReadAllTextAsync(malformed, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task IntegrityRecovery_WaitsForHeldLibraryGateThenPublishesOneVersionAndReleasesGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library { Name = "Lib", NotUpscaledLibraryPath = _notUpscaledRoot };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 40.cbz");
        byte[] targetBytes = "held-gate-target"u8.ToArray();
        await File.WriteAllBytesAsync(target, targetBytes, ct);
        string journal = ChapterMergeJournal.GetJournalPath(target, "held-gate-precommit");
        await ChapterMergeJournal.WriteAsync(
            journal,
            new ChapterMergeJournalRecord
            {
                OperationId = "held-gate-precommit",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = target,
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(targetBytes),
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );
        SetupFoundChapters(_notUpscaledRoot);

        string?[] roots = [_notUpscaledRoot];
        long versionBefore = MutationGateTestSupport.Version(roots);
        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);
        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task<bool> scanTask;
        try
        {
            scanTask = Task.Run(
                () =>
                    checker.CheckForOrphanedFiles(
                        library,
                        new Progress<IntegrityProgress>(_ => { }),
                        baseProgressCount: 0,
                        ct
                    ),
                ct
            );
            await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
            Assert.False(scanTask.IsCompleted);
            Assert.True(File.Exists(target));
        }
        finally
        {
            held.Dispose();
        }

        await scanTask.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(journal));
        Assert.Equal(
            versionBefore + LibraryArchiveMutationGate.GetGateKeysForRoots(roots).Count,
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OrphanScan_RefusedRoots_DoesNotRecoverJournalOrMutateFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = _notUpscaledRoot,
            MergeChapterParts = true,
        };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 50.cbz");
        byte[] targetBytes = "refused-root-target"u8.ToArray();
        await File.WriteAllBytesAsync(target, targetBytes, ct);
        string hash = ContentHash.ComputeSha256Hex(targetBytes);
        string journal = ChapterMergeJournal.GetJournalPath(target, "refusedroot");
        await ChapterMergeJournal.WriteAsync(
            journal,
            new ChapterMergeJournalRecord
            {
                OperationId = "refusedroot",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = target,
                TargetPreExisted = true,
                TargetPreHash = hash,
                TargetPostHash = hash,
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        SetupFoundChapters(_notUpscaledRoot);

        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);
        bool changed = await checker.CheckForOrphanedFiles(
            library,
            new Progress<IntegrityProgress>(_ => { }),
            baseProgressCount: 0,
            ct
        );

        Assert.False(changed);
        Assert.True(File.Exists(target));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
        Assert.True(File.Exists(journal));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Refusing to scan for orphaned files",
                StringComparison.OrdinalIgnoreCase
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Library_WithNeedsAttentionJournal_SkipsLegacyPartialCleanupAndReturnsEarly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
        };
        var manga = new Manga { PrimaryTitle = "Test Series", Library = library };
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string canonical = Path.Combine(seriesDir, "Ch1.cbz");
        CreateCbz(canonical, [("0001.png", "page"u8.ToArray())]);
        byte[] canonicalBytes = await File.ReadAllBytesAsync(canonical, ct);
        string legacyPartial = Path.Combine(
            seriesDir,
            "Ch1.part-39118daa238c46e1a56fd368d89d1a76.cbz"
        );
        byte[] brokenBytes = [0x50, 0x4B, 0x03, 0x04, 0x00];
        await File.WriteAllBytesAsync(legacyPartial, brokenBytes, ct);
        string target = Path.Combine(seriesDir, "Chapter 30.cbz");
        string journal = await WriteUnresolvedMergeJournalAsync(target, ct);

        SetupFoundChapters(_notUpscaledRoot);
        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);
        bool changed = await checker.CheckIntegrity(library, ct);

        Assert.False(changed);
        Assert.True(File.Exists(legacyPartial));
        Assert.Equal(brokenBytes, await File.ReadAllBytesAsync(legacyPartial, ct));
        Assert.Equal(canonicalBytes, await File.ReadAllBytesAsync(canonical, ct));
        Assert.True(File.Exists(target));
        Assert.True(File.Exists(journal));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("needs attention", StringComparison.OrdinalIgnoreCase)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Manga_WithNeedsAttentionJournal_PreservesMissingChapterRowAndJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int mangaId;
        int chapterId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
            };
            var manga = new Manga
            {
                PrimaryTitle = "Test Series",
                Library = library,
                MergeChapterParts = true,
            };
            var missingChapter = new Chapter
            {
                FileName = "Chapter 99.cbz",
                RelativePath = Path.Combine("Test Series", "Chapter 99.cbz"),
                Manga = manga,
            };
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            seed.Chapters.Add(missingChapter);
            await seed.SaveChangesAsync(ct);
            mangaId = manga.Id;
            chapterId = missingChapter.Id;
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 30.cbz");
        byte[] targetBytes = "unresolved-target"u8.ToArray();
        await File.WriteAllBytesAsync(target, targetBytes, ct);
        string journal = await WriteUnresolvedMergeJournalAsync(target, ct);

        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        Manga loaded = await ctx
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == mangaId, ct);
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);

        bool changed = await checker.CheckIntegrity(loaded, ct);

        Assert.False(changed);
        Assert.True(await ctx.Chapters.AnyAsync(c => c.Id == chapterId, ct));
        Assert.True(File.Exists(journal));
        Assert.True(File.Exists(target));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CheckIntegrity_Chapter_WithNeedsAttentionJournal_PreservesMissingChapterRowAndFileState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int chapterId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                IngestPaths = [new LibraryIngestPath { Path = _notUpscaledRoot }],
            };
            var manga = new Manga
            {
                PrimaryTitle = "Test Series",
                Library = library,
                MergeChapterParts = true,
            };
            var missingChapter = new Chapter
            {
                FileName = "Chapter 99.cbz",
                RelativePath = Path.Combine("Test Series", "Chapter 99.cbz"),
                Manga = manga,
            };
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            seed.Chapters.Add(missingChapter);
            await seed.SaveChangesAsync(ct);
            chapterId = missingChapter.Id;
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Series");
        Directory.CreateDirectory(seriesDir);
        string target = Path.Combine(seriesDir, "Chapter 30.cbz");
        byte[] targetBytes = "unresolved-target"u8.ToArray();
        await File.WriteAllBytesAsync(target, targetBytes, ct);
        string journal = await WriteUnresolvedMergeJournalAsync(target, ct);

        await using ApplicationDbContext ctx = await _database.CreateContextAsync(ct);
        Chapter loaded = await ctx
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == chapterId, ct);
        var logger = new RecordingLogger<LibraryIntegrityChecker>();
        LibraryIntegrityChecker checker = CreateChecker(ctx, logger);

        bool changed = await checker.CheckIntegrity(loaded, ct);

        Assert.False(changed);
        Assert.True(await ctx.Chapters.AnyAsync(c => c.Id == chapterId, ct));
        Assert.True(File.Exists(journal));
        Assert.True(File.Exists(target));
        Assert.Equal(targetBytes, await File.ReadAllBytesAsync(target, ct));
    }

    private async Task<string> WriteUnresolvedMergeJournalAsync(
        string targetPath,
        CancellationToken ct
    )
    {
        byte[] targetBytes = "unresolved-target"u8.ToArray();
        await File.WriteAllBytesAsync(targetPath, targetBytes, ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "unresolvedscan");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "unresolvedscan",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.GetRelativePath(_notUpscaledRoot, targetPath),
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(
                    Encoding.UTF8.GetBytes("different-published-content")
                ),
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );
        return journalPath;
    }

    private static FoundChapter Found(string fileName, string relativePath, string number) =>
        new(
            fileName,
            relativePath,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Series", $"Chapter {number}", number)
        );

    private void SetupFoundChapters(string root, params FoundChapter[] chapters)
    {
        _chapterRecognition
            .FindAllChaptersAt(root, null, Arg.Any<CancellationToken>())
            .Returns(chapters.ToAsyncEnumerable());
    }

    private static void CreateCbz(string path, IReadOnlyList<(string Name, byte[] Bytes)> pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] bytes) in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream pageStream = entry.Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(name, bytes);
            pageStream.Write(pageBytes, 0, pageBytes.Length);
        }
    }

    private void StubMetadata()
    {
        _metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata("Test Series", "Chapter", null)));
        _metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
                Task.FromResult(
                    new ComicInfoReadResult(
                        true,
                        new ExtractedMetadata("Test Series", "Chapter", null)
                    )
                )
            );
        _metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(Task.CompletedTask);
        _metadata
            .WriteComicInfoAsync(Arg.Any<ZipArchive>(), Arg.Any<ExtractedMetadata>())
            .Returns(Task.CompletedTask);
        _metadata
            .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(Task.FromResult(true));
        _upscalerJsonHandling
            .ReadUpscalerJsonAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<UpscalerProfileJsonDto?>(null));
    }

    private LibraryIntegrityChecker CreateChecker(
        ApplicationDbContext ctx,
        RecordingLogger<LibraryIntegrityChecker> logger
    ) =>
        new(
            ctx,
            new TestDbContextFactory(_database),
            _metadata,
            _chapterRecognition,
            new ChapterProcessingService(
                ctx,
                _upscalerJsonHandling,
                _fileSystem,
                Substitute.For<IStringLocalizer<ChapterProcessingService>>(),
                NullLogger<ChapterProcessingService>.Instance
            ),
            _taskQueue,
            _cbzConverter,
            logger,
            _options,
            _splitCoordinator,
            new SplitProcessingStateManager(
                new TestDbContextFactory(_database),
                NullLogger<SplitProcessingStateManager>.Instance
            ),
            Substitute.For<IStringLocalizer<LibraryIntegrityChecker>>(),
            TestSchedulerFactory.CreateSubstitute()
        );

    private sealed class TestDbContextFactory(TestDatabase database)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => database.CreateContext();

        public Task<ApplicationDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(database.CreateContext());
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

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
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
