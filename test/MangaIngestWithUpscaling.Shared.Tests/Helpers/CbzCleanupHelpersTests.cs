using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Testing;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Shared.Tests.Helpers;

public class CbzCleanupHelpersTests : IDisposable
{
    private readonly string _chapterDir;
    private readonly string _libraryRoot;
    private readonly string _cbzPath;
    private readonly RecordingFileSystem _fileSystem = new();
    private readonly CbzCleanupMutationScope _scratchScope;

    private static readonly byte[] FirstPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
    private static readonly byte[] SecondPageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 5, 6, 7, 8];

    public CbzCleanupHelpersTests()
    {
        _chapterDir = Path.Combine(
            Path.GetTempPath(),
            "cbz_cleanup_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_chapterDir);
        _libraryRoot = Path.Combine(_chapterDir, "library-root");
        Directory.CreateDirectory(_libraryRoot);
        _scratchScope = CbzCleanupMutationScope.ForScratchOutsideLibraryRoots([_libraryRoot]);
        _cbzPath = Path.Combine(_chapterDir, "Chapter 1.cbz");
    }

    public void Dispose()
    {
        if (Directory.Exists(_chapterDir))
        {
            Directory.Delete(_chapterDir, true);
        }
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_RemovesOnlyTheNamedEntryAndKeepsTheRestIntact()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        ScratchObservation scratchBefore = StartCleanupScratchObservation();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.True(removed);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page002.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
        // The surviving page keeps its exact bytes: the rewrite must not re-encode or drop pages.
        Assert.Equal(SecondPageBytes, ReadEntry(archive.Entries.Single()));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhenTheImageIsMissing_LeavesTheArchiveUnchanged()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] before = File.ReadAllBytes(_cbzPath);
        ScratchObservation scratchBefore = StartCleanupScratchObservation();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page999.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.False(removed);
        // A miss must not publish a rebuilt archive: nothing changed, so the chapter on disk is the
        // same file, byte for byte.
        Assert.Equal(before, File.ReadAllBytes(_cbzPath));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithDuplicateNamesInArchive_RemovesOnlyTheFirstMatch()
    {
        // Parity pin: a duplicate entry name (a broken writer can store two page001.jpg entries)
        // resolves to archive.GetEntry's first match, exactly as the batch helper does below.
        CreateChapter(
            ("page001.jpg", FirstPageBytes),
            ("page001.jpg", SecondPageBytes),
            ("page002.jpg", FirstPageBytes)
        );

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.True(removed);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(
            ["page001.jpg", "page002.jpg"],
            archive.Entries.Select(e => e.FullName).OrderBy(n => n)
        );
        // GetEntry resolves the first duplicate and Delete removes only that one, so the second
        // duplicate's bytes survive.
        Assert.Equal(
            SecondPageBytes,
            ReadEntry(archive.Entries.First(e => e.FullName == "page001.jpg"))
        );
    }

    [Fact]
    public async Task RemoveImagesByNameAsync_WithDuplicateNamesInArchive_RemovesOnlyTheFirstMatchLikeTheSingleHelper()
    {
        CreateChapter(
            ("page001.jpg", FirstPageBytes),
            ("page001.jpg", SecondPageBytes),
            ("page002.jpg", FirstPageBytes)
        );

        CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByNameAsync(
            _cbzPath,
            ["page001.jpg"],
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.Equal(["page001.jpg"], outcome.Removed);
        Assert.Empty(outcome.Missing);
        using var archive = ZipFile.OpenRead(_cbzPath);
        // Same single-entry removal as the single helper: one duplicate survives untouched.
        Assert.Equal(
            ["page001.jpg", "page002.jpg"],
            archive.Entries.Select(e => e.FullName).OrderBy(n => n)
        );
        Assert.Equal(
            SecondPageBytes,
            ReadEntry(archive.Entries.First(e => e.FullName == "page001.jpg"))
        );
    }

    [Fact]
    public async Task RemoveImagesByNameAsync_WithDuplicateRequestNames_ReportsEachRequestNameOnceLikeTheSingleHelper()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));

        CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByNameAsync(
            _cbzPath,
            ["page001.jpg", "page001.jpg"],
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        // The first request removes the entry; the repeated request finds no entry and is
        // reported missing, matching two sequential single-helper calls.
        Assert.Equal(["page001.jpg"], outcome.Removed);
        Assert.Equal(["page001.jpg"], outcome.Missing);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page002.jpg"], archive.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task RemoveImagesByNameAsync_WithHeldDisposedBatch_RefusesEveryNameWithoutWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        string?[] roots = [_chapterDir];
        long before = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        batch.Dispose();
        long afterDispose = Version(roots);

        CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByNameAsync(
            _cbzPath,
            ["page001.jpg", "page002.jpg"],
            _fileSystem,
            CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
            NullLogger.Instance
        );

        // Same refusal contract as the single helper: refused names are all reported missing and
        // nothing is written, marked or moved.
        Assert.Empty(outcome.Removed);
        Assert.Equal(["page001.jpg", "page002.jpg"], outcome.Missing);
        Assert.Equal(afterDispose, Version(roots));
        Assert.Equal(before, afterDispose);
        Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
        Assert.Empty(_fileSystem.Moves);
        AssertNoTempSibling();
        Assert.False(ChapterArchiveWriteGate.IsTracked(_cbzPath));
    }

    [Fact]
    public async Task RemoveImagesByBaseNameAsync_WithLibraryScopeOutsideRoot_RefusesEveryNameWithoutMarkOrWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        string?[] roots = [_libraryRoot];
        long before = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByBaseNameAsync(
                _cbzPath,
                ["page001.jpg", "page002.jpg"],
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            Assert.Empty(outcome.Removed);
            Assert.Equal(["page001.jpg", "page002.jpg"], outcome.Missing);
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            Assert.Empty(_fileSystem.Moves);
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(before, Version(roots));
    }

    [Fact]
    public async Task RemoveImagesByBaseNameAsync_WithHeldBatchWhenPublishFails_StillMarksAndPublishesOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(
            ("page003.jpg", FirstPageBytes),
            ("page004.jpg", SecondPageBytes),
            ("page005.jpg", FirstPageBytes)
        );
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        _fileSystem.FailOnMove = true;
        string?[] roots = [_chapterDir];
        long beforeVersion = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByBaseNameAsync(
                _cbzPath,
                ["page003.jpg", "page004.png"],
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            // Matches the single helper's publish-failure contract: the scratch rewrite changed
            // the archive, so the partial failure stays marked and the disposal publishes one
            // version while the chapter and its bytes remain the originals.
            Assert.Empty(outcome.Removed);
            Assert.Equal(["page003.jpg", "page004.png"], outcome.Missing);
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeVersion, Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(beforeVersion + 1, Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    [Fact]
    public async Task RemoveImagesByBaseNameAsync_WithDuplicateRequestNames_ReportsEachRequestNameOnce()
    {
        CreateChapter(("page003.jpg", FirstPageBytes), ("page004.jpg", SecondPageBytes));

        CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByBaseNameAsync(
            _cbzPath,
            ["page003.jpg", "page003.png"],
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        // Both requests share the base name page003; the first removes it and the second finds no
        // entry, so it is reported missing rather than removed twice.
        Assert.Equal(["page003.jpg"], outcome.Removed);
        Assert.Equal(["page003.png"], outcome.Missing);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page004.jpg"], archive.Entries.Select(e => e.FullName));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhenTheArchiveCannotBeOpened_KeepsTheOriginalAndNoTemp()
    {
        byte[] notAZip = "not a zip archive"u8.ToArray();
        await File.WriteAllBytesAsync(_cbzPath, notAZip, TestContext.Current.CancellationToken);
        ScratchObservation scratchBefore = StartCleanupScratchObservation();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.False(removed);
        // The doomed rewrite ran against a copy, so the chapter still holds the bytes that were there.
        Assert.Equal(notAZip, File.ReadAllBytes(_cbzPath));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByBaseNameAsync_RemovesTheEntryWhoseExtensionChanged()
    {
        CreateChapter(("page003.jpg", FirstPageBytes), ("page004.jpg", SecondPageBytes));
        ScratchObservation scratchBefore = StartCleanupScratchObservation();

        bool removed = await CbzCleanupHelpers.TryRemoveImageByBaseNameAsync(
            _cbzPath,
            "page003.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.True(removed);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page004.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
        Assert.Equal(SecondPageBytes, ReadEntry(archive.Entries.Single()));
        AssertNoTempSibling();
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_PublishesTheCopyThroughTheFileSystem()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        // Publishing through IFileSystem is what keeps the chapter's configured owner/group: a bare
        // File.Move hands it to whoever wrote the copy.
        Assert.True(removed);
        RecordingFileSystem.MoveCall move = Assert.Single(_fileSystem.Moves);
        Assert.Equal(_cbzPath, move.Destination);
        Assert.Equal(_chapterDir, Path.GetDirectoryName(move.Source));
        Assert.StartsWith(".Chapter 1.cleanup.", Path.GetFileName(move.Source));
        Assert.True(move.Overwrite);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhenPublishingFails_KeepsTheChapterAndDeletesTheTemp()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] before = File.ReadAllBytes(_cbzPath);
        ScratchObservation scratchBefore = StartCleanupScratchObservation();
        _fileSystem.FailOnMove = true;

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.False(removed);
        // The swap never happened, so the chapter still holds the page that was to be removed...
        Assert.Equal(before, File.ReadAllBytes(_cbzPath));
        // ...and neither the copy nor a gate reference is left behind.
        AssertNoTempSibling();
        Assert.False(ChapterArchiveWriteGate.IsTracked(_cbzPath));
        AssertNoNewCleanupScratchDirectories(scratchBefore);
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_ReclaimsAStaleTempBesideTheChapter()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        string stale = Path.Combine(_chapterDir, ".Chapter 1.splits.abcd0123.cbz.tmp");
        await File.WriteAllTextAsync(
            stale,
            "half a chapter",
            TestContext.Current.CancellationToken
        );
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        // A hard kill during any rewrite of this chapter leaves a chapter-sized temp in this folder;
        // the next rewrite there is what reclaims it.
        Assert.True(removed);
        Assert.False(File.Exists(stale));
        AssertNoTempSibling();
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] before = File.ReadAllBytes(_cbzPath);
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            _cbzPath,
            TestContext.Current.CancellationToken
        );

        Task<bool> rewrite = Task.Run(
            () =>
                CbzCleanupHelpers.TryRemoveImageByNameAsync(
                    _cbzPath,
                    "page001.jpg",
                    _fileSystem,
                    _scratchScope,
                    NullLogger.Instance
                ),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        // It must sit behind the gate rather than building and publishing its own copy.
        Assert.False(rewrite.IsCompleted);
        Assert.Equal(before, File.ReadAllBytes(_cbzPath));

        held.Dispose();
        Assert.True(
            await rewrite.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
        );
        AssertNoTempSibling();
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithHeldLibraryBatch_MarksAndPublishesOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        string?[] roots = [_chapterDir];
        long before = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
                _cbzPath,
                "page001.jpg",
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            Assert.True(removed);
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            // The batch publishes only while its gate is still held, on dispose.
            Assert.Equal(before, Version(roots));
            using var archive = ZipFile.OpenRead(_cbzPath);
            Assert.Equal(["page002.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(before + 1, Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithHeldBatchAndMissingImage_DoesNotMarkOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        string?[] roots = [_chapterDir];
        long beforeVersion = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
                _cbzPath,
                "page999.jpg",
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            // Scratch copy/mutation happened outside the library; no library mutation was marked.
            Assert.False(removed);
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeVersion, Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(beforeVersion, Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithHeldBatchWhenPublishFails_StillMarksAndPublishesOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        _fileSystem.FailOnMove = true;
        string?[] roots = [_chapterDir];
        long beforeVersion = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
                _cbzPath,
                "page001.jpg",
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            // The library temp was created and the publish failed: the partial failure stays marked
            // so disposing the held batch advances the version and invalidates stale snapshots.
            Assert.False(removed);
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeVersion, Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(beforeVersion + 1, Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithLibraryScopeOutsideRoot_RefusesWithoutMarkOrWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        string?[] roots = [_libraryRoot];
        long before = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
                _cbzPath,
                "page001.jpg",
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            Assert.False(removed);
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            Assert.Empty(_fileSystem.Moves);
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(before, Version(roots));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithScratchScopeInsideLibraryRoot_RefusesWithoutWrite()
    {
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        long before = Version([_chapterDir]);

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            CbzCleanupMutationScope.ForScratchOutsideLibraryRoots([_chapterDir]),
            NullLogger.Instance
        );

        Assert.False(removed);
        Assert.Equal(before, Version([_chapterDir]));
        Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
        Assert.Empty(_fileSystem.Moves);
        AssertNoTempSibling();
        Assert.False(ChapterArchiveWriteGate.IsTracked(_cbzPath));
    }

    [Fact]
    public async Task TryRemoveImageByNameAsync_WithDisposedLibraryBatch_RefusesWithoutWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        string?[] roots = [_chapterDir];
        long before = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        batch.Dispose();
        long afterDispose = Version(roots);

        bool removed = await CbzCleanupHelpers.TryRemoveImageByNameAsync(
            _cbzPath,
            "page001.jpg",
            _fileSystem,
            CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
            NullLogger.Instance
        );

        Assert.False(removed);
        Assert.Equal(afterDispose, Version(roots));
        Assert.Equal(before, afterDispose);
        Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
        Assert.Empty(_fileSystem.Moves);
        AssertNoTempSibling();
        Assert.False(ChapterArchiveWriteGate.IsTracked(_cbzPath));
    }

    [Fact]
    public async Task RemoveImagesByNameAsync_MultipleMatches_RewritesAndPublishesOnce()
    {
        CreateChapter(
            ("page001.jpg", FirstPageBytes),
            ("page002.jpg", SecondPageBytes),
            ("page003.jpg", FirstPageBytes)
        );
        ScratchObservation scratchBefore = StartCleanupScratchObservation();

        CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByNameAsync(
            _cbzPath,
            ["page001.jpg", "page999.jpg", "page003.jpg"],
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.Equal(["page001.jpg", "page003.jpg"], outcome.Removed);
        Assert.Equal(["page999.jpg"], outcome.Missing);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page002.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
        // The surviving page keeps its exact bytes: the batched rewrite must not re-encode or
        // drop pages.
        Assert.Equal(SecondPageBytes, ReadEntry(archive.Entries.Single()));
        // One scratch copy and one publish for the whole batch, not one per matched image.
        AssertNoNewCleanupScratchDirectories(scratchBefore);
        AssertNoTempSibling();
        RecordingFileSystem.MoveCall move = Assert.Single(_fileSystem.Moves);
        Assert.Equal(_cbzPath, move.Destination);
        Assert.Equal(_chapterDir, Path.GetDirectoryName(move.Source));
        Assert.StartsWith(".Chapter 1.cleanup.", Path.GetFileName(move.Source));
        Assert.True(move.Overwrite);
    }

    [Fact]
    public async Task RemoveImagesByBaseNameAsync_MultipleMatches_RewritesAndPublishesOnce()
    {
        CreateChapter(
            ("page003.jpg", FirstPageBytes),
            ("page004.jpg", SecondPageBytes),
            ("page005.jpg", FirstPageBytes)
        );
        ScratchObservation scratchBefore = StartCleanupScratchObservation();

        CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByBaseNameAsync(
            _cbzPath,
            // page004.png has no entry with that extension; the base-name match must still
            // find page004.jpg, exactly as the single-image helper does.
            ["page003.jpg", "page004.png", "page999.jpg"],
            _fileSystem,
            _scratchScope,
            NullLogger.Instance
        );

        Assert.Equal(["page003.jpg", "page004.png"], outcome.Removed);
        Assert.Equal(["page999.jpg"], outcome.Missing);
        using var archive = ZipFile.OpenRead(_cbzPath);
        Assert.Equal(["page005.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
        Assert.Equal(FirstPageBytes, ReadEntry(archive.Entries.Single()));
        AssertNoNewCleanupScratchDirectories(scratchBefore);
        AssertNoTempSibling();
        Assert.Single(_fileSystem.Moves);
    }

    [Fact]
    public async Task RemoveImagesByNameAsync_WithHeldBatch_MarksOnceAndPublishesOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(
            ("page001.jpg", FirstPageBytes),
            ("page002.jpg", SecondPageBytes),
            ("page003.jpg", FirstPageBytes)
        );
        string?[] roots = [_chapterDir];
        long before = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByNameAsync(
                _cbzPath,
                ["page001.jpg", "page003.jpg"],
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            Assert.Equal(["page001.jpg", "page003.jpg"], outcome.Removed);
            Assert.Empty(outcome.Missing);
            // The whole batch marks the held batch once and publishes nothing while the gate is
            // still held.
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, Version(roots));
            using var archive = ZipFile.OpenRead(_cbzPath);
            Assert.Equal(["page002.jpg"], archive.Entries.Select(e => e.FullName).OrderBy(n => n));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(before + 1, Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    [Fact]
    public async Task RemoveImagesByNameAsync_WithHeldBatchAndNoMatches_DoesNotMarkOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(("page001.jpg", FirstPageBytes), ("page002.jpg", SecondPageBytes));
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        string?[] roots = [_chapterDir];
        long beforeVersion = Version(roots);
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            CbzCleanupRemovalOutcome outcome = await CbzCleanupHelpers.RemoveImagesByNameAsync(
                _cbzPath,
                ["page998.jpg", "page999.jpg"],
                _fileSystem,
                CbzCleanupMutationScope.ForLibraryMutation(roots, batch),
                NullLogger.Instance
            );

            // Scratch copy/mutation happened outside the library; no library mutation was marked.
            Assert.Empty(outcome.Removed);
            Assert.Equal(["page998.jpg", "page999.jpg"], outcome.Missing);
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeVersion, Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSibling();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(beforeVersion, Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_chapterDir));
    }

    private static long Version(IEnumerable<string?> roots) =>
        LibraryArchiveMutationGate.GetMutationVersions(roots).Values.Sum();

    private void CreateChapter(params (string Name, byte[] Data)[] entries)
    {
        using var archive = ZipFile.Open(_cbzPath, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private void AssertNoTempSibling()
    {
        string[] strays = Directory
            .GetFiles(_chapterDir)
            .Where(p => p.EndsWith(".tmp", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(strays);
        Assert.Single(Directory.GetFiles(_chapterDir));
    }

    private static ScratchObservation StartCleanupScratchObservation() => new();

    private static void AssertNoNewCleanupScratchDirectories(ScratchObservation observation)
    {
        try
        {
            observation.AssertCleaned();
        }
        finally
        {
            observation.Dispose();
        }
    }

    /// <summary>
    ///     Observes scratch directories created by the rewrite under test through the helper's
    ///     AsyncLocal test seam instead of snapshotting the shared temp directory. Other tests (or
    ///     test processes) creating and deleting their own miwu-cbz-cleanup-* directories therefore
    ///     cannot turn the leak assertion flaky, while the exact scratch directory created by this
    ///     call must still be gone after success, failure and no-op outcomes.
    /// </summary>
    private sealed class ScratchObservation : IDisposable
    {
        private readonly List<string> _created = [];
        private readonly Action<string>? _previousObserver;

        public ScratchObservation()
        {
            _previousObserver = SharedTestSeams.ScratchDirectoryObserver;
            SharedTestSeams.ScratchDirectoryObserver = path =>
            {
                lock (_created)
                {
                    _created.Add(path);
                }
            };
        }

        public void AssertCleaned()
        {
            string scratch;
            lock (_created)
            {
                scratch = Assert.Single(_created);
            }

            Assert.StartsWith(
                "miwu-cbz-cleanup-",
                Path.GetFileName(scratch),
                StringComparison.Ordinal
            );
            Assert.False(
                Directory.Exists(scratch),
                $"cleanup scratch directory was not deleted: '{scratch}'"
            );
        }

        public void Dispose() => SharedTestSeams.ScratchDirectoryObserver = _previousObserver;
    }
}
