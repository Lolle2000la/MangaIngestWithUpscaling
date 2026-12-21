using System.Reflection;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins the writer's fail-closed preflight: a stale, incomplete, uncovered or non-held snapshot
///     refuses before the journal or any target/temp/backup file is created.
/// </summary>
public class ChapterMergeJournaledWriterGuardTests : IDisposable
{
    private readonly string _root = Directory
        .CreateTempSubdirectory("merge-writer-guard-")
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
    public async Task WriteAsync_WhenSnapshotIsStale_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "stale");
        Directory.CreateDirectory(root);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([], libraryRoots: [root]);
        index.Invalidate();
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("no complete fresh original archive index", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenSnapshotIsIncomplete_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "incomplete");
        Directory.CreateDirectory(root);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: false,
            failureReason: "test incomplete index",
            libraryRoots: [root]
        );
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("no complete fresh original archive index", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenSnapshotDoesNotCoverRequestRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sessionRoot = Path.Combine(_root, "covered");
        string requestRoot = Path.Combine(_root, "uncovered");
        Directory.CreateDirectory(sessionRoot);
        Directory.CreateDirectory(requestRoot);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [sessionRoot]
        );
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [sessionRoot],
            sessionRoots: [sessionRoot]
        );
        string target = Path.Combine(requestRoot, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(requestRoot, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("no complete fresh original archive index", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(requestRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenHeldBatchDoesNotCoverSessionRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string coveredRoot = Path.Combine(_root, "held-covered");
        string unheldRoot = Path.Combine(_root, "held-uncovered");
        Directory.CreateDirectory(coveredRoot);
        Directory.CreateDirectory(unheldRoot);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [coveredRoot, unheldRoot]
        );
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [coveredRoot],
            sessionRoots: [coveredRoot, unheldRoot]
        );
        string target = Path.Combine(coveredRoot, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(coveredRoot, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("does not cover root", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(coveredRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenAdditionalRootIsVolumeRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "volumeroot");
        Directory.CreateDirectory(root);
        string volumeRoot = Path.GetPathRoot(_root)!;
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([], libraryRoots: [root]);
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session, [volumeRoot]),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("filesystem root", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenAdditionalRootAliasesLibraryRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "aliasroot");
        Directory.CreateDirectory(root);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([], libraryRoots: [root]);
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session, [root]),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("aliases", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    private static LibraryMutationSession CreateSession(
        OriginalArchiveIndex index,
        string[] batchRoots,
        string[] sessionRoots
    )
    {
        LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(batchRoots);
        ConstructorInfo constructor = typeof(LibraryMutationSession).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(LibraryMutationBatch), typeof(OriginalArchiveIndex), typeof(string[])],
            modifiers: null
        )
            ?? throw new InvalidOperationException(
                "LibraryMutationSession private constructor was not found."
            );
        try
        {
            return (LibraryMutationSession)constructor.Invoke([batch, index, sessionRoots]);
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    private static ChapterMergeWriteRequest CreateRequest(
        string libraryRoot,
        string targetPath,
        LibraryMutationSession session,
        IReadOnlyList<string>? additionalRoots = null
    ) =>
        new()
        {
            AdditionalSourceRoots = additionalRoots,
            Plan = new ChapterMergePlan
            {
                BaseChapterNumber = "1",
                BaseNumber = 1m,
                Action = ChapterMergePlanAction.CreateNewMerge,
                Members = [],
                NewMembers = [],
                ResultingOriginalParts = [],
                TargetFileName = Path.GetFileName(targetPath),
                TargetRelativePath = Path.GetRelativePath(libraryRoot, targetPath),
                TargetFullPath = targetPath,
                TargetPreExistsOnDisk = false,
                ExpectedPageCount = 1,
                ExpectedMergedPageNames = ["0000.png"],
            },
            OperationId = "writerguard1",
            LibraryRoot = libraryRoot,
            LibraryId = 1,
            MangaId = 2,
            TargetChapterId = 3,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.GetRelativePath(libraryRoot, targetPath),
            TargetFileName = Path.GetFileName(targetPath),
            TargetMetadata = new ExtractedMetadata("Test Manga", "Chapter 1", "1"),
            Session = session,
            WriteMetadata = false,
        };
}
