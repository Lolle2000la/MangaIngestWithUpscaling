using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins the classic part merger's two-phase packing: staging runs under the chapter write gate
///     only (no library mutation gate, no target write), and publish revalidates the source/target
///     facts and protected-original snapshot under the library gate before marking the mutation and
///     publishing. Refusals, cancellations and staging failures leave zero target, journal, backup or
///     mutation-version change and reclaim every staging temp.
/// </summary>
public class ChapterPartMergerStagingTests : IDisposable
{
    private readonly string _root;
    private readonly string _seriesDir;
    private readonly IMetadataHandlingService _metadata;
    private readonly ChapterPartMerger _merger;

    public ChapterPartMergerStagingTests()
    {
        _root = Directory.CreateTempSubdirectory("classic-part-staging-").FullName;
        _seriesDir = Path.Combine(_root, "Series");
        Directory.CreateDirectory(_seriesDir);
        _metadata = Substitute.For<IMetadataHandlingService>();
        _merger = new ChapterPartMerger(
            _metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PackingRunsWithLibraryGateUnheld_AndWritesNoTargetBeforePublish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(_seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        byte[] firstBefore = await File.ReadAllBytesAsync(firstSource, ct);
        byte[] secondBefore = await File.ReadAllBytesAsync(secondSource, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        bool hookInvoked = false;
        bool? libraryGateWasFree = null;
        bool? chapterGateWasHeld = null;
        bool? targetAbsentDuringPacking = null;
        bool? stagingTempPresentDuringPacking = null;
        using (
            ChapterPartMerger.BeginAfterStagingHookForTest(() =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch(roots);
                libraryGateWasFree = batch is not null;
                batch?.Dispose();
                chapterGateWasHeld = ChapterArchiveWriteGate.IsTracked(targetPath);
                targetAbsentDuringPacking = !File.Exists(targetPath);
                stagingTempPresentDuringPacking = Directory
                    .GetFiles(_seriesDir)
                    .Any(path => path.EndsWith(".tmp", StringComparison.Ordinal));
            })
        )
        {
            await _merger.MergeChapterPartsAsync(
                CreateParts(),
                _seriesDir,
                _seriesDir,
                "20",
                new ExtractedMetadata("Series", "Chapter 20", "20"),
                null,
                ct,
                guard
            );
        }

        Assert.True(hookInvoked);
        Assert.True(libraryGateWasFree);
        Assert.True(chapterGateWasHeld);
        Assert.True(targetAbsentDuringPacking);
        Assert.True(stagingTempPresentDuringPacking);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(firstBefore, await File.ReadAllBytesAsync(firstSource, ct));
        Assert.Equal(secondBefore, await File.ReadAllBytesAsync(secondSource, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupSiblings(_seriesDir);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SourceSwappedDuringStaging_RefusesWithZeroTargetJournalBackupDbAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(_seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        byte[] secondBefore = await File.ReadAllBytesAsync(secondSource, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterPartMerger.BeginAfterStagingHookForTest(() =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(firstSource, ("01.png", "swapped source during staging window"));
                swappedBytes = File.ReadAllBytes(firstSource);
            })
        )
        {
            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    _merger.MergeChapterPartsAsync(
                        CreateParts(),
                        _seriesDir,
                        _seriesDir,
                        "20",
                        new ExtractedMetadata("Series", "Chapter 20", "20"),
                        null,
                        ct,
                        guard
                    )
                );
            Assert.Contains("source archive", exception.Message, StringComparison.Ordinal);
            Assert.Contains("changed after staging", exception.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(firstSource, ct));
        Assert.Equal(secondBefore, await File.ReadAllBytesAsync(secondSource, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupSiblings(_seriesDir);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
        Assert.False(ChapterArchiveWriteGate.IsTracked(targetPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TargetAppearedDuringStaging_RefusesWithoutOverwriteOrVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(_seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        byte[] firstBefore = await File.ReadAllBytesAsync(firstSource, ct);
        byte[] secondBefore = await File.ReadAllBytesAsync(secondSource, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        bool hookInvoked = false;
        byte[] appearedBytes = [];
        using (
            ChapterPartMerger.BeginAfterStagingHookForTest(() =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(targetPath, ("0000.png", "target appeared during staging"));
                appearedBytes = File.ReadAllBytes(targetPath);
            })
        )
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _merger.MergeChapterPartsAsync(
                    CreateParts(),
                    _seriesDir,
                    _seriesDir,
                    "20",
                    new ExtractedMetadata("Series", "Chapter 20", "20"),
                    null,
                    ct,
                    guard
                )
            );
        }

        Assert.True(hookInvoked);
        Assert.Equal(firstBefore, await File.ReadAllBytesAsync(firstSource, ct));
        Assert.Equal(secondBefore, await File.ReadAllBytesAsync(secondSource, ct));
        Assert.Equal(appearedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupSiblings(_seriesDir);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExceptionDuringStaging_ReclaimsStagingTempsAndLeavesTargetAndVersionUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(_seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        byte[] firstBefore = await File.ReadAllBytesAsync(firstSource, ct);
        byte[] secondBefore = await File.ReadAllBytesAsync(secondSource, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        bool hookInvoked = false;
        using (
            ChapterPartMerger.BeginAfterStagingHookForTest(() =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                throw new InvalidOperationException("injected staging failure");
            })
        )
        {
            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    _merger.MergeChapterPartsAsync(
                        CreateParts(),
                        _seriesDir,
                        _seriesDir,
                        "20",
                        new ExtractedMetadata("Series", "Chapter 20", "20"),
                        null,
                        ct,
                        guard
                    )
                );
            Assert.Equal("injected staging failure", exception.Message);
        }

        Assert.True(hookInvoked);
        Assert.Equal(firstBefore, await File.ReadAllBytesAsync(firstSource, ct));
        Assert.Equal(secondBefore, await File.ReadAllBytesAsync(secondSource, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupSiblings(_seriesDir);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MetadataWriteFailureDuringStaging_ReclaimsStagingTempsAndLeavesTargetAndVersionUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(_seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        byte[] firstBefore = await File.ReadAllBytesAsync(firstSource, ct);
        byte[] secondBefore = await File.ReadAllBytesAsync(secondSource, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);
        _metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(Task.FromException(new IOException("injected metadata write failure")));

        IOException exception = await Assert.ThrowsAsync<IOException>(() =>
            _merger.MergeChapterPartsAsync(
                CreateParts(),
                _seriesDir,
                _seriesDir,
                "20",
                new ExtractedMetadata("Series", "Chapter 20", "20"),
                null,
                ct,
                guard
            )
        );

        Assert.Equal("injected metadata write failure", exception.Message);
        Assert.Equal(firstBefore, await File.ReadAllBytesAsync(firstSource, ct));
        Assert.Equal(secondBefore, await File.ReadAllBytesAsync(secondSource, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupSiblings(_seriesDir);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancellationDuringStaging_ReclaimsStagingTempsAndLeavesTargetAndVersionUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(_seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        byte[] firstBefore = await File.ReadAllBytesAsync(firstSource, ct);
        byte[] secondBefore = await File.ReadAllBytesAsync(secondSource, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool hookInvoked = false;
        using (
            ChapterPartMerger.BeginAfterStagingHookForTest(() =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                cancellation.Cancel();
            })
        )
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _merger.MergeChapterPartsAsync(
                    CreateParts(),
                    _seriesDir,
                    _seriesDir,
                    "20",
                    new ExtractedMetadata("Series", "Chapter 20", "20"),
                    null,
                    cancellation.Token,
                    guard
                )
            );
        }

        Assert.True(hookInvoked);
        Assert.Equal(firstBefore, await File.ReadAllBytesAsync(firstSource, ct));
        Assert.Equal(secondBefore, await File.ReadAllBytesAsync(secondSource, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupSiblings(_seriesDir);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PreEpochGuard_RefusesAfterStaging_ReclaimsTempAndBumpsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        string targetPath = Path.Combine(_seriesDir, "Chapter 20.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        string?[] roots = [_root];
        OriginalArchiveIndex stale = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
        using (LibraryMutationBatch epoch = LibraryArchiveMutationGate.AcquireBatch(roots))
        {
            epoch.MarkMutationStarting();
        }

        var guard = new MergePublishGuard(
            _root,
            stale,
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: roots
        );
        long versionAfterEpoch = MutationGateTestSupport.Version(roots);
        bool hookInvoked = false;
        using (
            ChapterPartMerger.BeginAfterStagingHookForTest(() =>
            {
                hookInvoked = true;
            })
        )
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _merger.MergeChapterPartsAsync(
                    CreateParts(),
                    _seriesDir,
                    _seriesDir,
                    "20",
                    new ExtractedMetadata("Series", "Chapter 20", "20"),
                    null,
                    ct,
                    guard
                )
            );
        }

        Assert.True(hookInvoked);
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupSiblings(_seriesDir);
        Assert.Equal(versionAfterEpoch, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MissingOutputDirectory_UnderGateRefusal_RemovesCreatedDestinationDirectories()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        string newSeriesDir = Path.Combine(_root, "New Series");
        string nestedOutputDir = Path.Combine(newSeriesDir, "Nested");
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        bool hookInvoked = false;
        using (
            ChapterPartMerger.BeginAfterStagingHookForTest(() =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(firstSource, ("01.png", "swapped source during staging"));
            })
        )
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _merger.MergeChapterPartsAsync(
                    CreateParts(),
                    _seriesDir,
                    nestedOutputDir,
                    "20",
                    new ExtractedMetadata("Series", "Chapter 20", "20"),
                    null,
                    ct,
                    guard
                )
            );
        }

        Assert.True(hookInvoked);
        Assert.False(Directory.Exists(nestedOutputDir));
        Assert.False(Directory.Exists(newSeriesDir));
        Assert.True(Directory.Exists(_seriesDir));
        Assert.True(Directory.Exists(_root));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MissingOutputDirectory_SuccessfulPublish_KeepsCreatedDestinationDirectory()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string firstSource = Path.Combine(_seriesDir, "Chapter 20.1.cbz");
        string secondSource = Path.Combine(_seriesDir, "Chapter 20.2.cbz");
        CreateCbz(firstSource, ("01.png", "first page"));
        CreateCbz(secondSource, ("02.png", "second page"));
        string newSeriesDir = Path.Combine(_root, "New Series");
        string targetPath = Path.Combine(newSeriesDir, "Chapter 20.cbz");
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        await _merger.MergeChapterPartsAsync(
            CreateParts(),
            _seriesDir,
            newSeriesDir,
            "20",
            new ExtractedMetadata("Series", "Chapter 20", "20"),
            null,
            ct,
            guard
        );

        Assert.True(Directory.Exists(newSeriesDir));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    private MergePublishGuard CreateGuard(string?[] roots) =>
        new(
            _root,
            ChapterMergeMutationTestSupport.VersionedIndex([], roots),
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: roots
        );

    private static List<FoundChapter> CreateParts() =>
        [
            new(
                "Chapter 20.1.cbz",
                "Chapter 20.1.cbz",
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Series", "Chapter 20.1", "20.1")
            ),
            new(
                "Chapter 20.2.cbz",
                "Chapter 20.2.cbz",
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Series", "Chapter 20.2", "20.2")
            ),
        ];

    private static void AssertNoTempOrBackupSiblings(string directory)
    {
        Assert.DoesNotContain(Directory.GetFiles(directory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
    }

    private static void CreateCbz(string path, params (string Name, string Payload)[] pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string pageName, string payload) in pages)
        {
            using Stream stream = archive.CreateEntry(pageName).Open();
            byte[] pageBytes = MergeTestPageFixtures.FromText(pageName, payload);
            stream.Write(pageBytes);
        }
    }
}
