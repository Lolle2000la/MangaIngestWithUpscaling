using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.LibraryIntegrity;

public class LibraryScanCacheJournalTests : IDisposable
{
    private readonly string _root = Directory
        .CreateTempSubdirectory("scan-cache-journal-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetJournalFilesForRoot_InvalidatesNegativeAndStalePositiveCacheOnMutationVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var cache = new LibraryScanCache();
        Assert.Empty(cache.GetJournalFilesForRoot(_root));

        string journalPath = Path.Combine(_root, TempSiblingPath.MergeJournalFileName("cacheop"));
        using (
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [_root],
                ct
            )
        )
        {
            await File.WriteAllTextAsync(journalPath, "{}", ct);
            batch.MarkMutationStarting();
            batch.PublishMutationVersion();
        }

        IReadOnlyList<string> afterCreate = cache.GetJournalFilesForRoot(_root);
        Assert.Contains(Path.GetFullPath(journalPath), afterCreate);
        Assert.True(cache.HasJournalFilesUnderAnyRoot([_root]));

        File.Delete(journalPath);
        using (
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [_root],
                ct
            )
        )
        {
            batch.MarkMutationStarting();
            batch.PublishMutationVersion();
        }

        Assert.Empty(cache.GetJournalFilesForRoot(_root));
        Assert.False(cache.HasJournalFilesUnderAnyRoot([_root]));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoveryLibraryAsync_JournalOnlyCleanup_InvalidatesCachedJournalList()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        Library library;
        await using (ApplicationDbContext setup = await database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _root,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            await setup.SaveChangesAsync(ct);
        }

        string target = Path.Combine(_root, "Series", "Chapter 20.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "missing-target", ct);
        string restoredPath = Path.Combine(_root, "Series", "Chapter 20.1.cbz");
        const string restoredContent = "restored-part";
        await File.WriteAllTextAsync(restoredPath, restoredContent, ct);
        string restoredHash = ContentHash.ComputeSha256Hex(Encoding.UTF8.GetBytes(restoredContent));
        string journalPath = ChapterMergeJournal.GetJournalPath(target, "cachejournal");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "cachejournal",
                Kind = ChapterMergeJournalKind.Revert,
                LibraryId = library.Id,
                TargetChapterId = 999999,
                LibraryRoot = _root,
                TargetFullPath = target,
                TargetRelativePath = Path.Combine("Series", "Chapter 20.cbz"),
                TargetPreExisted = true,
                TargetPreHash = "missing",
                TargetPostHash = "missing",
                ResultingOriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 20.1.cbz",
                        ChapterNumber = "20.1",
                        PageNames = ["0000.png"],
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        OriginalRelativePath = Path.Combine("Series", "Chapter 20.1.cbz"),
                    },
                ],
                Revert = new ChapterMergeJournalRevertFiles
                {
                    RestoredParts =
                    [
                        new ChapterMergeJournalConsumedFile
                        {
                            FullPath = restoredPath,
                            RelativePath = Path.Combine("Series", "Chapter 20.1.cbz"),
                            ContentHash = restoredHash,
                            Role = "RestoredPart",
                        },
                    ],
                },
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );
        await using (ApplicationDbContext restoredRows = await database.CreateContextAsync(ct))
        {
            Library trackedLibrary = await restoredRows.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            Manga restoredManga = new() { PrimaryTitle = "Series", Library = trackedLibrary };
            restoredRows.MangaSeries.Add(restoredManga);
            restoredRows.Chapters.Add(
                new Chapter
                {
                    FileName = "Chapter 20.1.cbz",
                    RelativePath = Path.Combine("Series", "Chapter 20.1.cbz"),
                    Manga = restoredManga,
                }
            );
            await restoredRows.SaveChangesAsync(ct);
        }
        // No file actions are planned (the recorded archive path does not exist), so recovery only
        // removes the journal; that cleanup alone must still advance the mutation version.
        File.Delete(target);

        await using var cache = new LibraryScanCache();
        Assert.Contains(Path.GetFullPath(journalPath), cache.GetJournalFilesForRoot(_root));

        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        ChapterMergePendingRecoverySummary summary =
            await ChapterMergePendingRecovery.RecoverLibraryAsync(
                db,
                library,
                NullLogger.Instance,
                ct
            );

        Assert.True(summary.Changed);
        Assert.False(summary.NeedsAttention);
        Assert.False(File.Exists(journalPath));
        Assert.Empty(cache.GetJournalFilesForRoot(_root));
        Assert.False(cache.HasJournalFilesUnderAnyRoot([_root]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetJournalFilesForRoot_ResolvesGateKeysOnceAndLaterLookupsNeverProbe()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var cache = new LibraryScanCache();

        // The first lookup resolves the root's gate keys once; that is the only probe allowed.
        Assert.Empty(cache.GetJournalFilesForRoot(_root));

        using (
            PhysicalPathResolver.GateKeyResolutionProbeScope probe =
                PhysicalPathResolver.BeginGateKeyResolutionProbe()
        )
        {
            // Cached negative entry: repeated lookups compare generations without probing.
            for (int i = 0; i < 5; i++)
            {
                Assert.Empty(cache.GetJournalFilesForRoot(_root));
            }

            Assert.Equal(0, probe.Count);
        }

        string journalPath = Path.Combine(_root, TempSiblingPath.MergeJournalFileName("probe"));
        await File.WriteAllTextAsync(journalPath, "{}", ct);
        using (
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [_root],
                ct
            )
        )
        {
            batch.MarkMutationStarting();
            batch.PublishMutationVersion();
        }

        using (
            PhysicalPathResolver.GateKeyResolutionProbeScope probe =
                PhysicalPathResolver.BeginGateKeyResolutionProbe()
        )
        {
            // The published version advance invalidates the negative entry; re-enumeration
            // finds the journal without resolving gate keys again.
            IReadOnlyList<string> files = cache.GetJournalFilesForRoot(_root);
            Assert.Contains(Path.GetFullPath(journalPath), files);
            Assert.Equal(0, probe.Count);

            // A further lookup on the positive entry stays probe-free.
            Assert.Contains(Path.GetFullPath(journalPath), cache.GetJournalFilesForRoot(_root));
            Assert.Equal(0, probe.Count);
        }

        File.Delete(journalPath);
        using (
            LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [_root],
                ct
            )
        )
        {
            batch.MarkMutationStarting();
            batch.PublishMutationVersion();
        }

        using (
            PhysicalPathResolver.GateKeyResolutionProbeScope probe =
                PhysicalPathResolver.BeginGateKeyResolutionProbe()
        )
        {
            // The next published version invalidates the positive entry back to negative,
            // still without a single gate-key resolution probe.
            Assert.Empty(cache.GetJournalFilesForRoot(_root));
            Assert.False(cache.HasJournalFilesUnderAnyRoot([_root]));
            Assert.Equal(0, probe.Count);
        }
    }
}
