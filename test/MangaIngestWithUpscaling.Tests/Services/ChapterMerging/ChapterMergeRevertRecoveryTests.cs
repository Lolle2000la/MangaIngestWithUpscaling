using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

public class ChapterMergeRevertRecoveryTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public ChapterMergeRevertRecoveryTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("revert-recovery-").FullName;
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

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("missing")]
    [InlineData("tampered")]
    [InlineData("noHash")]
    public async Task RecoverLibraryAsync_CommittedRevertRestoredPartIncomplete_PreservesMergedArchiveAndJournal(
        string defect
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string mergedHash = await WriteAndHashAsync(mergedPath, "merged-archive", ct);
        string restoredHash = await WriteAndHashAsync(restoredPath, "restored-part", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertdefect");
        await WriteRevertJournalAsync(
            "revertdefect",
            journalPath,
            library,
            manga,
            targetChapterId: 999999,
            targetPath: mergedPath,
            targetRelativePath: Path.Combine("Test Manga", "Chapter 20.cbz"),
            mergedHash: mergedHash,
            resultingParts:
            [
                ResultingPart(
                    "Chapter 20.1.cbz",
                    "20.1",
                    0,
                    0,
                    Path.Combine("Test Manga", "Chapter 20.1.cbz")
                ),
            ],
            restoredParts:
            [
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = restoredPath,
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    ContentHash = defect == "noHash" ? null : restoredHash,
                    Role = "RestoredPart",
                },
            ],
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", seriesDir, ct);

        if (defect == "missing")
        {
            File.Delete(restoredPath);
        }
        else if (defect == "tampered")
        {
            await File.WriteAllTextAsync(restoredPath, "tampered-restored-part", ct);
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
        Assert.False(summary.Changed);
        ChapterMergeRecoveryResult recovery = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, recovery.Outcome);
        // Prove recovery reached the committed forward verification branch instead of stopping at
        // the unknown-witness conflict (which is also NeedsAttention/Changed false).
        Assert.True(recovery.DbCommitted);
        string expectedReason = defect switch
        {
            "missing" => "is missing after the database commit",
            "tampered" =>
                "does not match the recorded restored-part hash after the database commit",
            "noHash" => "has no recorded content hash",
            _ => throw new InvalidOperationException($"unexpected defect '{defect}'"),
        };
        Assert.Contains(expectedReason, recovery.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "database commit witness is unavailable",
            recovery.Reason,
            StringComparison.Ordinal
        );
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(mergedPath, ct));
        if (defect == "missing")
        {
            Assert.False(File.Exists(restoredPath));
        }
        else if (defect == "tampered")
        {
            Assert.Equal("tampered-restored-part", await File.ReadAllTextAsync(restoredPath, ct));
        }
        else
        {
            Assert.Equal("restored-part", await File.ReadAllTextAsync(restoredPath, ct));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_CommittedRevertMissingRestoredEntryCoverage_PreservesMergedArchiveAndJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1Path = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2Path = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string mergedHash = await WriteAndHashAsync(mergedPath, "merged-archive", ct);
        string restored1Hash = await WriteAndHashAsync(restored1Path, "restored-part-1", ct);
        await WriteAndHashAsync(restored2Path, "restored-part-2", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertmissingentry");
        await WriteRevertJournalAsync(
            "revertmissingentry",
            journalPath,
            library,
            manga,
            targetChapterId: 999999,
            targetPath: mergedPath,
            targetRelativePath: Path.Combine("Test Manga", "Chapter 20.cbz"),
            mergedHash: mergedHash,
            resultingParts:
            [
                ResultingPart(
                    "Chapter 20.1.cbz",
                    "20.1",
                    0,
                    0,
                    Path.Combine("Test Manga", "Chapter 20.1.cbz")
                ),
                ResultingPart(
                    "Chapter 20.2.cbz",
                    "20.2",
                    1,
                    1,
                    Path.Combine("Test Manga", "Chapter 20.2.cbz")
                ),
            ],
            restoredParts:
            [
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = restored1Path,
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    ContentHash = restored1Hash,
                    Role = "RestoredPart",
                },
            ],
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", seriesDir, ct);
        await AddRestoredRowAsync(manga.Id, "Chapter 20.2.cbz", seriesDir, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.False(summary.Changed);
        ChapterMergeRecoveryResult recovery = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, recovery.Outcome);
        Assert.True(recovery.DbCommitted);
        Assert.Contains(
            "no recorded restored part entry with a content hash for 'Chapter 20.2.cbz'",
            recovery.Reason,
            StringComparison.Ordinal
        );
        Assert.True(File.Exists(journalPath));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(mergedPath, ct));
        Assert.Equal("restored-part-1", await File.ReadAllTextAsync(restored1Path, ct));
        Assert.Equal("restored-part-2", await File.ReadAllTextAsync(restored2Path, ct));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("missing")]
    [InlineData("tampered")]
    [InlineData("noHash")]
    public async Task RecoverLibraryAsync_CommittedRevertRestoredUpscaledPartDefect_PreservesArchivesAndJournal(
        string defect
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredNormalPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string restoredUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string mergedHash = await WriteAndHashAsync(mergedPath, "merged-archive", ct);
        string restoredNormalHash = await WriteAndHashAsync(
            restoredNormalPath,
            "restored-normal",
            ct
        );
        string upscaledMergedHash = await WriteAndHashAsync(
            upscaledMergedPath,
            "upscaled-merged-archive",
            ct
        );
        string restoredUpscaledHash = await WriteAndHashAsync(
            restoredUpscaledPath,
            "restored-upscaled-part",
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertupscaleddefect");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertupscaleddefect",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = library.NotUpscaledLibraryPath,
                UpscaledLibraryRoot = library.UpscaledLibraryPath,
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts =
                [
                    ResultingPart(
                        "Chapter 20.1.cbz",
                        "20.1",
                        0,
                        0,
                        Path.Combine("Test Manga", "Chapter 20.1.cbz")
                    ),
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredNormalPath,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredNormalHash,
                            Role = "RestoredPart",
                        },
                    ],
                    RestoredUpscaledParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredUpscaledPath,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = defect == "noHash" ? null : restoredUpscaledHash,
                            Role = "RestoredUpscaledPart",
                            IsUpscaled = true,
                        },
                    ],
                    UpscaledMergedArchivePath = upscaledMergedPath,
                    UpscaledMergedArchiveHash = upscaledMergedHash,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", seriesDir, ct);

        if (defect == "missing")
        {
            File.Delete(restoredUpscaledPath);
        }
        else if (defect == "tampered")
        {
            await File.WriteAllTextAsync(restoredUpscaledPath, "tampered-upscaled-part", ct);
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
        Assert.False(summary.Changed);
        ChapterMergeRecoveryResult recovery = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, recovery.Outcome);
        Assert.True(recovery.DbCommitted);
        string expectedReason = defect switch
        {
            "missing" => "restored upscaled part",
            "tampered" => "does not match the recorded restored-part hash",
            "noHash" => "has no recorded content hash",
            _ => throw new InvalidOperationException($"unexpected defect '{defect}'"),
        };
        Assert.Contains(expectedReason, recovery.Reason, StringComparison.Ordinal);
        if (defect == "missing")
        {
            Assert.Contains("is missing after the database commit", recovery.Reason);
        }

        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(mergedPath, ct));
        Assert.True(File.Exists(upscaledMergedPath));
        Assert.Equal(
            "upscaled-merged-archive",
            await File.ReadAllTextAsync(upscaledMergedPath, ct)
        );
        Assert.Equal("restored-normal", await File.ReadAllTextAsync(restoredNormalPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_CommittedRevertMissingUpscaledCoverage_PreservesArchivesAndJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restored1Path = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string restored2Path = Path.Combine(seriesDir, "Chapter 20.2.cbz");
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string restoredUpscaled1Path = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string restoredUpscaled2Path = Path.Combine(upscaledSeriesDir, "Chapter 20.2.cbz");
        string mergedHash = await WriteAndHashAsync(mergedPath, "merged-archive", ct);
        string upscaledMergedHash = await WriteAndHashAsync(
            upscaledMergedPath,
            "upscaled-merged-archive",
            ct
        );
        string restored1Hash = await WriteAndHashAsync(restored1Path, "restored-1", ct);
        string restored2Hash = await WriteAndHashAsync(restored2Path, "restored-2", ct);
        string restoredUpscaled1Hash = await WriteAndHashAsync(
            restoredUpscaled1Path,
            "upscaled-1",
            ct
        );
        await WriteAndHashAsync(restoredUpscaled2Path, "upscaled-2", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(
            mergedPath,
            "revertupcaledcoverage"
        );
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertupcaledcoverage",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = library.NotUpscaledLibraryPath,
                UpscaledLibraryRoot = library.UpscaledLibraryPath,
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts =
                [
                    ResultingPart(
                        "Chapter 20.1.cbz",
                        "20.1",
                        0,
                        0,
                        Path.Combine("Test Manga", "Chapter 20.1.cbz")
                    ),
                    ResultingPart(
                        "Chapter 20.2.cbz",
                        "20.2",
                        1,
                        1,
                        Path.Combine("Test Manga", "Chapter 20.2.cbz")
                    ),
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restored1Path,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restored1Hash,
                            Role = "RestoredPart",
                        },
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restored2Path,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                            ContentHash = restored2Hash,
                            Role = "RestoredPart",
                        },
                    ],
                    RestoredUpscaledParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredUpscaled1Path,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredUpscaled1Hash,
                            Role = "RestoredUpscaledPart",
                            IsUpscaled = true,
                        },
                    ],
                    UpscaledMergedArchivePath = upscaledMergedPath,
                    UpscaledMergedArchiveHash = upscaledMergedHash,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", seriesDir, ct);
        await AddRestoredRowAsync(manga.Id, "Chapter 20.2.cbz", seriesDir, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.False(summary.Changed);
        ChapterMergeRecoveryResult recovery = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.NeedsAttention, recovery.Outcome);
        Assert.True(recovery.DbCommitted);
        Assert.Contains(
            "no recorded restored upscaled part entry with a content hash for 'Chapter 20.2.cbz'",
            recovery.Reason,
            StringComparison.Ordinal
        );
        Assert.True(File.Exists(journalPath));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(mergedPath, ct));
        Assert.Equal(
            "upscaled-merged-archive",
            await File.ReadAllTextAsync(upscaledMergedPath, ct)
        );
        Assert.Equal("upscaled-2", await File.ReadAllTextAsync(restoredUpscaled2Path, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_CommittedRevertWithRestoredUpscaledMetadataFinalHashes_RollsForward()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        Directory.CreateDirectory(upscaledSeriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredNormalPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string upscaledMergedPath = Path.Combine(upscaledSeriesDir, "Chapter 20.cbz");
        string restoredUpscaledPath = Path.Combine(upscaledSeriesDir, "Chapter 20.1.cbz");
        string mergedHash = await WriteAndHashAsync(mergedPath, "merged-archive", ct);
        string restoredNormalHash = await WriteAndHashAsync(
            restoredNormalPath,
            "restored-normal",
            ct
        );
        string upscaledMergedHash = await WriteAndHashAsync(
            upscaledMergedPath,
            "upscaled-merged-archive",
            ct
        );
        Directory.CreateDirectory(upscaledSeriesDir);
        using (ZipArchive archive = ZipFile.Open(restoredUpscaledPath, ZipArchiveMode.Create))
        {
            using Stream stream = archive.CreateEntry("upscaler.json").Open();
            await stream.WriteAsync("""{"Name":"Profile"}"""u8.ToArray(), ct);
        }

        // The journal records the final restored bytes (after upscaler.json was written).
        string finalUpscaledHash = await ContentHash.ComputeSha256HexAsync(
            restoredUpscaledPath,
            ct
        );
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertfinalmeta");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "revertfinalmeta",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = library.NotUpscaledLibraryPath,
                UpscaledLibraryRoot = library.UpscaledLibraryPath,
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts =
                [
                    ResultingPart(
                        "Chapter 20.1.cbz",
                        "20.1",
                        0,
                        0,
                        Path.Combine("Test Manga", "Chapter 20.1.cbz")
                    ),
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredNormalPath,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = restoredNormalHash,
                            Role = "RestoredPart",
                        },
                    ],
                    RestoredUpscaledParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredUpscaledPath,
                            RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                            ContentHash = finalUpscaledHash,
                            Role = "RestoredUpscaledPart",
                            IsUpscaled = true,
                        },
                    ],
                    UpscaledMergedArchivePath = upscaledMergedPath,
                    UpscaledMergedArchiveHash = upscaledMergedHash,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", seriesDir, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(summary.Changed);
        ChapterMergeRecoveryResult result = Assert.Single(summary.Results);
        Assert.Equal(ChapterMergeRecoveryOutcome.RolledForward, result.Outcome);
        Assert.True(result.DbCommitted);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(mergedPath));
        Assert.False(File.Exists(upscaledMergedPath));
        Assert.True(File.Exists(restoredNormalPath));
        using (ZipArchive archive = ZipFile.OpenRead(restoredUpscaledPath))
        {
            Assert.NotNull(archive.GetEntry("upscaler.json"));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_CommittedRevertFaithfulRestoredPart_RollsForwardAndDeletesMergedArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string mergedHash = await WriteAndHashAsync(mergedPath, "merged-archive", ct);
        string restoredHash = await WriteAndHashAsync(restoredPath, "restored-part", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertfaithful");
        await WriteRevertJournalAsync(
            "revertfaithful",
            journalPath,
            library,
            manga,
            targetChapterId: 999999,
            targetPath: mergedPath,
            targetRelativePath: Path.Combine("Test Manga", "Chapter 20.cbz"),
            mergedHash: mergedHash,
            resultingParts:
            [
                ResultingPart(
                    "Chapter 20.1.cbz",
                    "20.1",
                    0,
                    0,
                    Path.Combine("Test Manga", "Chapter 20.1.cbz")
                ),
            ],
            restoredParts:
            [
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = restoredPath,
                    RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                    ContentHash = restoredHash,
                    Role = "RestoredPart",
                },
            ],
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", seriesDir, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(summary.Changed);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(mergedPath));
        Assert.Equal("restored-part", await File.ReadAllTextAsync(restoredPath, ct));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            1,
            await verify.Chapters.CountAsync(
                c => c.MangaId == manga.Id && c.FileName == "Chapter 20.1.cbz",
                ct
            )
        );
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_RevertJournalWithExternallyDeletedMergedRowAndNoRestoredRows_ReportsUnknownAndPreservesArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int mergedRowId;
        int mangaId;
        Library library;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga manga;
            (library, manga) = await SeedLibraryAsync(setup, ct);
            var mergedRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
            };
            setup.Chapters.Add(mergedRow);
            await setup.SaveChangesAsync(ct);
            mergedRowId = mergedRow.Id;
            mangaId = manga.Id;
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        string restoredPath = Path.Combine(seriesDir, "Chapter 20.1.cbz");
        string mergedHash = await WriteAndHashAsync(mergedPath, "merged-archive", ct);
        string restoredHash = await WriteAndHashAsync(restoredPath, "restored-part", ct);
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "revertdeletedrow",
            Kind = ChapterMergeJournalKind.Revert,
            LibraryId = library.Id,
            MangaId = mangaId,
            TargetChapterId = mergedRowId,
            LibraryRoot = _notUpscaledRoot,
            TargetFullPath = mergedPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = true,
            TargetPreHash = mergedHash,
            TargetPostHash = mergedHash,
            ResultingOriginalParts =
            [
                ResultingPart(
                    "Chapter 20.1.cbz",
                    "20.1",
                    0,
                    0,
                    Path.Combine("Test Manga", "Chapter 20.1.cbz")
                ),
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
            Phase = ChapterMergeJournalPhase.Published,
        };
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, "revertdeletedrow");
        await ChapterMergeJournal.WriteAsync(journalPath, record, ct);

        // Simulate an external cleanup deleting the merged chapter row while the revert journal
        // was never committed and no restored rows exist.
        await using (ApplicationDbContext deleteDb = await _database.CreateContextAsync(ct))
        {
            Chapter row = await deleteDb.Chapters.SingleAsync(c => c.Id == mergedRowId, ct);
            deleteDb.Chapters.Remove(row);
            await deleteDb.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeDbCommitState witness = await ChapterMergePendingRecovery.GetDbCommitStateAsync(
            db,
            record,
            ct
        );
        Assert.Equal(ChapterMergeDbCommitState.Unknown, witness);

        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.NeedsAttention);
        Assert.False(summary.Changed);
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(mergedPath, ct));
        Assert.True(File.Exists(restoredPath));
        Assert.Equal("restored-part", await File.ReadAllTextAsync(restoredPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_CommittedInPlaceRevertAfterRename_WithStaleOriginalPath_RollsForward()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string oldSeriesDir = Path.Combine(_notUpscaledRoot, "Old Title");
        string newSeriesDir = Path.Combine(_notUpscaledRoot, "New Title");
        Directory.CreateDirectory(newSeriesDir);
        string targetPath = Path.Combine(newSeriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(newSeriesDir, "Chapter 20.2.cbz");
        string backupPath = Path.Combine(
            newSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "renamed-inplace.cbz"
        );
        string baseHash = await WriteAndHashAsync(targetPath, "restored-base", ct);
        string restoredPartHash = await WriteAndHashAsync(restoredPartPath, "restored-part", ct);
        string backupHash = await WriteAndHashAsync(backupPath, "merged-archive", ct);
        Assert.False(Directory.Exists(oldSeriesDir));

        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "renamedrevert");
        await WriteInPlaceRevertJournalAsync(
            "renamedrevert",
            journalPath,
            library,
            manga,
            targetPath,
            backupPath,
            backupHash,
            baseHash,
            restoredPartPath,
            restoredPartHash,
            staleOldRelativePath: Path.Combine("Old Title", "Chapter 20.cbz"),
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.cbz", newSeriesDir, ct);
        await AddRestoredRowAsync(manga.Id, "Chapter 20.2.cbz", newSeriesDir, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(summary.Changed);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(backupPath));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(targetPath, ct));
        Assert.Equal("restored-part", await File.ReadAllTextAsync(restoredPartPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetDbCommitStateAsync_RevertWithoutTargetChapterId_RequiresPhaseAndRestoredRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "nolegacytargetid",
            Kind = ChapterMergeJournalKind.Revert,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = null,
            LibraryRoot = _notUpscaledRoot,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = true,
            Phase = ChapterMergeJournalPhase.DbCommitted,
            ResultingOriginalParts =
            [
                ResultingPart(
                    "Chapter 20.1.cbz",
                    "20.1",
                    0,
                    0,
                    Path.Combine("Test Manga", "Chapter 20.1.cbz")
                ),
            ],
        };

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(
                ChapterMergeDbCommitState.Unknown,
                await ChapterMergePendingRecovery.GetDbCommitStateAsync(db, record, ct)
            );
        }

        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", seriesDir, ct);
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(
                ChapterMergeDbCommitState.Committed,
                await ChapterMergePendingRecovery.GetDbCommitStateAsync(db, record, ct)
            );
        }

        record.Phase = ChapterMergeJournalPhase.Published;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(
                ChapterMergeDbCommitState.Unknown,
                await ChapterMergePendingRecovery.GetDbCommitStateAsync(db, record, ct)
            );
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("wrongManga")]
    [InlineData("wrongLibrary")]
    [InlineData("wrongRelativePath")]
    [InlineData("createdAtBeforeJournal")]
    [InlineData("extraRow")]
    [InlineData("missingRow")]
    public async Task GetDbCommitStateAsync_RevertRestoredRowIdentityMismatch_ReturnsUnknown(
        string defect
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Manga? otherManga = null;
        Library? otherLibrary = null;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
            if (defect == "wrongManga")
            {
                otherManga = new Manga
                {
                    PrimaryTitle = "Other Manga",
                    Library = library,
                    MergeChapterParts = true,
                };
                setup.MangaSeries.Add(otherManga);
            }
            else if (defect == "wrongLibrary")
            {
                otherLibrary = new Library
                {
                    Name = "Other Library",
                    NotUpscaledLibraryPath = Path.Combine(_root, "other-not-upscaled"),
                    UpscaledLibraryPath = Path.Combine(_root, "other-upscaled"),
                };
                otherManga = new Manga
                {
                    PrimaryTitle = "Other Library Manga",
                    Library = otherLibrary,
                    MergeChapterParts = true,
                };
                setup.Libraries.Add(otherLibrary);
                setup.MangaSeries.Add(otherManga);
            }

            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string currentSeriesDir =
            defect == "wrongLibrary"
                ? Path.Combine(otherLibrary!.NotUpscaledLibraryPath, "Test Manga")
                : seriesDir;
        Directory.CreateDirectory(currentSeriesDir);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        DateTime journalCreatedAt = DateTime.UtcNow;
        var record = new ChapterMergeJournalRecord
        {
            OperationId = "revertrowidentity",
            Kind = ChapterMergeJournalKind.Revert,
            LibraryId = library.Id,
            MangaId = manga.Id,
            TargetChapterId = null,
            LibraryRoot = library.NotUpscaledLibraryPath,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
            TargetPreExisted = true,
            Phase = ChapterMergeJournalPhase.DbCommitted,
            CreatedAtUtc = journalCreatedAt,
            ResultingOriginalParts =
            [
                ResultingPart(
                    "Chapter 20.1.cbz",
                    "20.1",
                    0,
                    0,
                    Path.Combine("Test Manga", "Chapter 20.1.cbz")
                ),
            ],
        };

        if (defect != "missingRow")
        {
            int rowMangaId = defect is "wrongManga" or "wrongLibrary" ? otherManga!.Id : manga.Id;
            string relativePath =
                defect == "wrongRelativePath"
                    ? Path.Combine("Other Series", "Chapter 20.1.cbz")
                    : Path.Combine("Test Manga", "Chapter 20.1.cbz");
            await AddRestoredRowAsync(
                rowMangaId,
                "Chapter 20.1.cbz",
                currentSeriesDir,
                ct,
                relativePathOverride: relativePath
            );
            if (defect == "createdAtBeforeJournal")
            {
                await using ApplicationDbContext ageDb = await _database.CreateContextAsync(ct);
                Chapter row = await ageDb.Chapters.SingleAsync(
                    c => c.MangaId == manga.Id && c.FileName == "Chapter 20.1.cbz",
                    ct
                );
                row.CreatedAt = journalCreatedAt.AddMinutes(-5);
                await ageDb.SaveChangesAsync(ct);
            }

            if (defect == "extraRow")
            {
                await AddRestoredRowAsync(
                    manga.Id,
                    "Chapter 20.1.cbz",
                    seriesDir,
                    ct,
                    relativePathOverride: Path.Combine("Test Manga", "Chapter 20.1.extra.cbz")
                );
            }
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergeDbCommitState state = await ChapterMergePendingRecovery.GetDbCommitStateAsync(
            db,
            record,
            ct
        );

        Assert.Equal(ChapterMergeDbCommitState.Unknown, state);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_CommittedNonInPlaceRevertAfterRename_WithStaleOriginalPaths_RollsForward()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
        }

        string newSeriesDir = Path.Combine(_notUpscaledRoot, "New Title");
        Directory.CreateDirectory(newSeriesDir);
        string targetPath = Path.Combine(newSeriesDir, "Chapter 20.cbz");
        string restored1Path = Path.Combine(newSeriesDir, "Chapter 20.1.cbz");
        string restored2Path = Path.Combine(newSeriesDir, "Chapter 20.2.cbz");
        string mergedHash = await WriteAndHashAsync(targetPath, "merged-archive", ct);
        string restored1Hash = await WriteAndHashAsync(restored1Path, "restored-1", ct);
        string restored2Hash = await WriteAndHashAsync(restored2Path, "restored-2", ct);
        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "renamednoninplace");
        await WriteRevertJournalAsync(
            "renamednoninplace",
            journalPath,
            library,
            manga,
            targetChapterId: 999999,
            targetPath: targetPath,
            targetRelativePath: Path.Combine("New Title", "Chapter 20.cbz"),
            mergedHash: mergedHash,
            resultingParts:
            [
                ResultingPart(
                    "Chapter 20.1.cbz",
                    "20.1",
                    0,
                    0,
                    Path.Combine("Old Title", "Chapter 20.1.cbz")
                ),
                ResultingPart(
                    "Chapter 20.2.cbz",
                    "20.2",
                    1,
                    1,
                    Path.Combine("Old Title", "Chapter 20.2.cbz")
                ),
            ],
            restoredParts:
            [
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = restored1Path,
                    RelativePath = Path.Combine("New Title", "Chapter 20.1.cbz"),
                    ContentHash = restored1Hash,
                    Role = "RestoredPart",
                },
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = restored2Path,
                    RelativePath = Path.Combine("New Title", "Chapter 20.2.cbz"),
                    ContentHash = restored2Hash,
                    Role = "RestoredPart",
                },
            ],
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.1.cbz", newSeriesDir, ct);
        await AddRestoredRowAsync(manga.Id, "Chapter 20.2.cbz", newSeriesDir, ct);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.False(summary.NeedsAttention, summary.ConflictReason);
        Assert.True(summary.Changed);
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal("restored-1", await File.ReadAllTextAsync(restored1Path, ct));
        Assert.Equal("restored-2", await File.ReadAllTextAsync(restored2Path, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverLibraryAsync_InPlaceRevertStalePathOwnedByAnotherChapter_PreservesBackupAndJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Manga otherManga;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            (library, manga) = await SeedLibraryAsync(setup, ct);
            otherManga = new Manga
            {
                PrimaryTitle = "Other Manga",
                Library = library,
                MergeChapterParts = true,
            };
            setup.MangaSeries.Add(otherManga);
            await setup.SaveChangesAsync(ct);
        }

        string oldSeriesDir = Path.Combine(_notUpscaledRoot, "Old Title");
        string newSeriesDir = Path.Combine(_notUpscaledRoot, "New Title");
        Directory.CreateDirectory(newSeriesDir);
        string oldTargetPath = Path.Combine(oldSeriesDir, "Chapter 20.cbz");
        await WriteAndHashAsync(oldTargetPath, "other-chapter-original", ct);
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga loadedOther = await setup.MangaSeries.SingleAsync(m => m.Id == otherManga.Id, ct);
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Old Title", "Chapter 20.cbz"),
                    Manga = loadedOther,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string targetPath = Path.Combine(newSeriesDir, "Chapter 20.cbz");
        string restoredPartPath = Path.Combine(newSeriesDir, "Chapter 20.2.cbz");
        string backupPath = Path.Combine(
            newSeriesDir,
            TempSiblingPath.BackupSafetyPrefix + "renamed-alias.cbz"
        );
        string baseHash = await WriteAndHashAsync(targetPath, "restored-base", ct);
        string restoredPartHash = await WriteAndHashAsync(restoredPartPath, "restored-part", ct);
        string backupHash = await WriteAndHashAsync(backupPath, "merged-archive", ct);

        string journalPath = ChapterMergeJournal.GetJournalPath(targetPath, "renamedalias");
        await WriteInPlaceRevertJournalAsync(
            "renamedalias",
            journalPath,
            library,
            manga,
            targetPath,
            backupPath,
            backupHash,
            baseHash,
            restoredPartPath,
            restoredPartHash,
            staleOldRelativePath: Path.Combine("Old Title", "Chapter 20.cbz"),
            ct
        );
        await AddRestoredRowAsync(manga.Id, "Chapter 20.cbz", newSeriesDir, ct);
        await AddRestoredRowAsync(manga.Id, "Chapter 20.2.cbz", newSeriesDir, ct);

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
        Assert.True(File.Exists(backupPath));
        Assert.Equal("merged-archive", await File.ReadAllTextAsync(backupPath, ct));
        Assert.Equal("restored-base", await File.ReadAllTextAsync(targetPath, ct));
    }

    private async Task<(Library Library, Manga Manga)> SeedLibraryAsync(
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
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        await setup.SaveChangesAsync(ct);
        return (library, manga);
    }

    private async Task WriteRevertJournalAsync(
        string operationId,
        string journalPath,
        Library library,
        Manga manga,
        int targetChapterId,
        string targetPath,
        string targetRelativePath,
        string mergedHash,
        IReadOnlyList<OriginalChapterPart> resultingParts,
        IReadOnlyList<ChapterMergeJournalConsumedFile> restoredParts,
        CancellationToken ct
    )
    {
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = targetChapterId,
                LibraryRoot = library.NotUpscaledLibraryPath,
                UpscaledLibraryRoot = library.UpscaledLibraryPath,
                TargetFullPath = targetPath,
                TargetRelativePath = targetRelativePath,
                TargetPreExisted = true,
                TargetPreHash = mergedHash,
                TargetPostHash = mergedHash,
                ResultingOriginalParts = resultingParts.ToList(),
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts = restoredParts.ToList(),
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
    }

    private async Task WriteInPlaceRevertJournalAsync(
        string operationId,
        string journalPath,
        Library library,
        Manga manga,
        string targetPath,
        string backupPath,
        string backupHash,
        string baseHash,
        string restoredPartPath,
        string restoredPartHash,
        string staleOldRelativePath,
        CancellationToken ct
    )
    {
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                MangaId = manga.Id,
                TargetChapterId = 999999,
                LibraryRoot = library.NotUpscaledLibraryPath,
                UpscaledLibraryRoot = library.UpscaledLibraryPath,
                TargetFullPath = targetPath,
                TargetRelativePath = Path.Combine("New Title", "Chapter 20.cbz"),
                TargetPreExisted = true,
                BackupPath = backupPath,
                TargetPreHash = backupHash,
                TargetPostHash = backupHash,
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.cbz",
                        ChapterNumber = "20",
                        PageNames = ["0000.png", "0001.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 1,
                        OriginalRelativePath = staleOldRelativePath,
                        ContentHash = "original-base-hash",
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.2.cbz",
                        ChapterNumber = "20.2",
                        PageNames = ["0002.png"],
                        StartPageIndex = 2,
                        EndPageIndex = 2,
                        OriginalRelativePath = Path.Combine("New Title", "Chapter 20.2.cbz"),
                        ContentHash = "original-part-hash",
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredPartPath,
                            RelativePath = Path.Combine("New Title", "Chapter 20.2.cbz"),
                            ContentHash = restoredPartHash,
                            Role = "RestoredPart",
                        },
                    ],
                    RestoredInPlacePartHash = baseHash,
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
    }

    private static OriginalChapterPart ResultingPart(
        string fileName,
        string chapterNumber,
        int start,
        int end,
        string relativePath
    ) =>
        new()
        {
            FileName = fileName,
            ChapterNumber = chapterNumber,
            PageNames = Enumerable.Repeat("page.png", end - start + 1).ToList(),
            StartPageIndex = start,
            EndPageIndex = end,
            OriginalRelativePath = relativePath,
            ContentHash = "original-hash-" + fileName,
        };

    private async Task AddRestoredRowAsync(
        int mangaId,
        string fileName,
        string seriesDirectory,
        CancellationToken ct,
        string? relativePathOverride = null,
        DateTime? createdAt = null
    )
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
        Manga manga = await setup.MangaSeries.SingleAsync(m => m.Id == mangaId, ct);
        setup.Chapters.Add(
            new Chapter
            {
                FileName = fileName,
                RelativePath = relativePathOverride
                    ?? Path.Combine(
                        Path.GetRelativePath(_notUpscaledRoot, seriesDirectory),
                        fileName
                    ),
                Manga = manga,
                CreatedAt = createdAt ?? DateTime.UtcNow,
            }
        );
        await setup.SaveChangesAsync(ct);
    }

    private static async Task<string> WriteAndHashAsync(
        string path,
        string content,
        CancellationToken ct
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, ct);
        return ContentHash.ComputeSha256Hex(Encoding.UTF8.GetBytes(content));
    }
}
