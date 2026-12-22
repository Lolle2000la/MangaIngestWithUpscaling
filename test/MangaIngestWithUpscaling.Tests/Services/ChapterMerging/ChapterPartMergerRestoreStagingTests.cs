using System.IO.Compression;
using System.Text;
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
///     Pins the classic part merger's restored-part staging: every part archive is built into a
///     private sibling temp under the chapter write gate only (no library mutation gate, no target
///     write), then the publish phase revalidates the merged source, target pre-state, staged
///     temps, path identities and protected-original snapshot under both gates before marking the
///     mutation and publishing. Refusals and staging failures leave zero target, journal, backup or
///     mutation-version change and reclaim every staging temp.
/// </summary>
public class ChapterPartMergerRestoreStagingTests : IDisposable
{
    private readonly string _root;
    private readonly string _seriesDir;
    private readonly ChapterPartMerger _merger;

    public ChapterPartMergerRestoreStagingTests()
    {
        _root = Directory.CreateTempSubdirectory("restore-part-staging-").FullName;
        _seriesDir = Path.Combine(_root, "Series");
        Directory.CreateDirectory(_seriesDir);
        _merger = new ChapterPartMerger(
            new NoOpMetadataService(),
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
    public async Task RestoreStagingRunsWithLibraryGateUnheld_AndWritesNoTargetBeforePublish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        string firstPartPath = Path.Combine(_seriesDir, "Chapter 5.1.cbz");
        string secondPartPath = Path.Combine(_seriesDir, "Chapter 5.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "page-0"),
            ("0001.jpg", "page-1"),
            ("0002.jpg", "page-2"),
            ("0003.jpg", "page-3")
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);

        bool hookInvoked = false;
        bool? libraryGateWasFree = null;
        bool? chapterGateWasHeld = null;
        bool? finalsAbsentDuringStaging = null;
        bool? tempsPresentDuringStaging = null;
        bool? replacesFlagsFalse = null;
        bool? contextPathsMatch = null;
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                using LibraryMutationBatch? batch = LibraryArchiveMutationGate.TryAcquireBatch(
                    roots
                );
                libraryGateWasFree = batch is not null;
                chapterGateWasHeld =
                    ChapterArchiveWriteGate.IsTracked(firstPartPath)
                    && ChapterArchiveWriteGate.IsTracked(secondPartPath);
                finalsAbsentDuringStaging =
                    !File.Exists(firstPartPath) && !File.Exists(secondPartPath);
                tempsPresentDuringStaging =
                    context.Parts.Count == 2
                    && context.Parts.All(part => File.Exists(part.TempPath));
                replacesFlagsFalse = context.Parts.All(part => !part.ReplacesMergedArchive);
                contextPathsMatch =
                    context.MergedChapterPath == mergedPath
                    && context.MergedArchivePath == mergedPath
                    && context.FinalPaths.SequenceEqual([firstPartPath, secondPartPath])
                    && context.StagedTempPaths.SequenceEqual(
                        context.Parts.Select(part => part.TempPath)
                    );
            })
        )
        {
            List<FoundChapter> restored = await _merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(),
                _seriesDir,
                ct,
                guard
            );
            Assert.Equal(2, restored.Count);
        }

        Assert.True(hookInvoked);
        Assert.True(libraryGateWasFree);
        Assert.True(chapterGateWasHeld);
        Assert.True(finalsAbsentDuringStaging);
        Assert.True(tempsPresentDuringStaging);
        Assert.True(replacesFlagsFalse);
        Assert.True(contextPathsMatch);
        Assert.True(File.Exists(firstPartPath));
        Assert.True(File.Exists(secondPartPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Empty(Directory.GetFiles(_seriesDir, "*.tmp"));
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
        Assert.False(ChapterArchiveWriteGate.IsTracked(firstPartPath));
        Assert.False(ChapterArchiveWriteGate.IsTracked(secondPartPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergedArchiveSwappedDuringRestoreStaging_RefusesWithZeroTargetTempAndVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        string firstPartPath = Path.Combine(_seriesDir, "Chapter 5.1.cbz");
        string secondPartPath = Path.Combine(_seriesDir, "Chapter 5.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "page-0"),
            ("0001.jpg", "page-1"),
            ("0002.jpg", "page-2"),
            ("0003.jpg", "page-3")
        );
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);
        bool hookInvoked = false;
        byte[] swappedBytes = [];
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                CreateCbz(
                    context.MergedArchivePath,
                    ("0000.jpg", "swapped-0"),
                    ("0001.jpg", "swapped-1"),
                    ("0002.jpg", "swapped-2"),
                    ("0003.jpg", "swapped-3")
                );
                swappedBytes = File.ReadAllBytes(context.MergedArchivePath);
            })
        )
        {
            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    _merger.RestoreChapterPartsAsync(
                        mergedPath,
                        CreateParts(),
                        _seriesDir,
                        ct,
                        guard
                    )
                );
            Assert.Contains("changed after staging", exception.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(swappedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(firstPartPath));
        Assert.False(File.Exists(secondPartPath));
        Assert.Empty(Directory.GetFiles(_seriesDir, "*.tmp"));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StagedTempTamperedAfterRestoreStaging_RefusesWithZeroTargetVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        string firstPartPath = Path.Combine(_seriesDir, "Chapter 5.1.cbz");
        string secondPartPath = Path.Combine(_seriesDir, "Chapter 5.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "page-0"),
            ("0001.jpg", "page-1"),
            ("0002.jpg", "page-2"),
            ("0003.jpg", "page-3")
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);
        bool hookInvoked = false;
        string? tamperedTemp = null;
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                tamperedTemp = context.Parts[0].TempPath;
                File.WriteAllBytes(tamperedTemp, "tampered staged bytes"u8.ToArray());
            })
        )
        {
            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    _merger.RestoreChapterPartsAsync(
                        mergedPath,
                        CreateParts(),
                        _seriesDir,
                        ct,
                        guard
                    )
                );
            Assert.Contains("changed after staging", exception.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.NotNull(tamperedTemp);
        Assert.False(File.Exists(tamperedTemp));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(firstPartPath));
        Assert.False(File.Exists(secondPartPath));
        Assert.Empty(Directory.GetFiles(_seriesDir, "*.tmp"));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TargetAppearedDuringRestoreStaging_RefusesWithoutOverwrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        string firstPartPath = Path.Combine(_seriesDir, "Chapter 5.1.cbz");
        string secondPartPath = Path.Combine(_seriesDir, "Chapter 5.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "page-0"),
            ("0001.jpg", "page-1"),
            ("0002.jpg", "page-2"),
            ("0003.jpg", "page-3")
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);
        bool hookInvoked = false;
        byte[] intruderBytes = "target appeared during staging"u8.ToArray();
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                if (hookInvoked)
                {
                    return;
                }

                hookInvoked = true;
                File.WriteAllBytes(context.Parts[0].FinalPath, intruderBytes);
            })
        )
        {
            IOException exception = await Assert.ThrowsAsync<IOException>(() =>
                _merger.RestoreChapterPartsAsync(mergedPath, CreateParts(), _seriesDir, ct, guard)
            );
            Assert.Contains("already exists", exception.Message, StringComparison.Ordinal);
        }

        Assert.True(hookInvoked);
        Assert.Equal(intruderBytes, await File.ReadAllBytesAsync(firstPartPath, ct));
        Assert.False(File.Exists(secondPartPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Empty(Directory.GetFiles(_seriesDir, "*.tmp"));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProtectedOriginalRestoreDestination_RefusesWithZeroTargetVersionChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        string firstPartPath = Path.Combine(_seriesDir, "Chapter 5.1.cbz");
        string secondPartPath = Path.Combine(_seriesDir, "Chapter 5.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "page-0"),
            ("0001.jpg", "page-1"),
            ("0002.jpg", "page-2"),
            ("0003.jpg", "page-3")
        );
        string?[] roots = [_root];
        OriginalArchiveIndex protectedIndex = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(42, firstPartPath)],
            isComplete: true,
            libraryRoots: roots
        );
        var guard = new MergePublishGuard(
            _root,
            protectedIndex,
            OwnerChapterId: 7,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: roots
        );
        long versionBefore = MutationGateTestSupport.Version(roots);
        bool hookInvoked = false;
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                hookInvoked =
                    context.Parts.Count == 2
                    && context.Parts.All(part => File.Exists(part.TempPath));
            })
        )
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _merger.RestoreChapterPartsAsync(mergedPath, CreateParts(), _seriesDir, ct, guard)
            );
        }

        Assert.True(hookInvoked);
        Assert.False(File.Exists(firstPartPath));
        Assert.False(File.Exists(secondPartPath));
        Assert.Empty(Directory.GetFiles(_seriesDir, "*.tmp"));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancellationDuringRestoreStaging_ReclaimsTempsAndLeavesTargetsUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        string firstPartPath = Path.Combine(_seriesDir, "Chapter 5.1.cbz");
        string secondPartPath = Path.Combine(_seriesDir, "Chapter 5.2.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "page-0"),
            ("0001.jpg", "page-1"),
            ("0002.jpg", "page-2"),
            ("0003.jpg", "page-3")
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool hookInvoked = false;
        bool tempsExistedInHook = false;
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                hookInvoked = true;
                tempsExistedInHook =
                    context.Parts.Count == 2
                    && context.Parts.All(part => File.Exists(part.TempPath));
                cancellation.Cancel();
            })
        )
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _merger.RestoreChapterPartsAsync(
                    mergedPath,
                    CreateParts(),
                    _seriesDir,
                    cancellation.Token,
                    guard
                )
            );
        }

        Assert.True(hookInvoked);
        Assert.True(tempsExistedInHook);
        Assert.False(File.Exists(firstPartPath));
        Assert.False(File.Exists(secondPartPath));
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Empty(Directory.GetFiles(_seriesDir, "*.tmp"));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CallerHeldBatch_IsNotMarkedOrPublishedUntilPublishPhase_ThenAdvancesExactlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "page-0"),
            ("0001.jpg", "page-1"),
            ("0002.jpg", "page-2"),
            ("0003.jpg", "page-3")
        );
        string?[] roots = [_root];
        OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
        var guard = new MergePublishGuard(
            _root,
            index,
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: roots
        );
        long versionBefore = MutationGateTestSupport.Version(roots);
        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            ct
        );
        bool? unmarkedDuringStaging = null;
        bool? versionUntouchedDuringStaging = null;
        bool? markedDuringPublish = null;
        bool? versionNotPublishedDuringPublish = null;

        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(_ =>
            {
                unmarkedDuringStaging = !held.MutationStarted && !held.MutationVersionPublished;
                versionUntouchedDuringStaging =
                    MutationGateTestSupport.Version(roots) == versionBefore;
            })
        )
        {
            await _merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(),
                _seriesDir,
                ct,
                guard,
                heldLibraryBatch: held,
                heldOriginals: index,
                onPartPublishedAsync: (_, _) =>
                {
                    markedDuringPublish = held.MutationStarted && !held.MutationVersionPublished;
                    versionNotPublishedDuringPublish =
                        MutationGateTestSupport.Version(roots) == versionBefore;
                    return Task.CompletedTask;
                }
            );
        }

        Assert.True(unmarkedDuringStaging);
        Assert.True(versionUntouchedDuringStaging);
        Assert.True(markedDuringPublish);
        Assert.True(versionNotPublishedDuringPublish);
        Assert.True(held.MutationStarted);
        Assert.False(held.MutationVersionPublished);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));

        await held.DisposeAsync();

        Assert.True(held.MutationVersionPublished);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BaseInPlaceRestore_PublishesOrdinaryPartFirstAndBaseLast_WithInPlaceCallbackOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = Path.Combine(_seriesDir, "Chapter 5.cbz");
        string otherPartPath = Path.Combine(_seriesDir, "Chapter 5.1.cbz");
        CreateCbz(
            mergedPath,
            ("0000.jpg", "base-0"),
            ("0001.jpg", "base-1"),
            ("0002.jpg", "part-2"),
            ("0003.jpg", "part-3")
        );
        byte[] mergedBefore = await File.ReadAllBytesAsync(mergedPath, ct);
        string?[] roots = [_root];
        var guard = CreateGuard(roots);
        long versionBefore = MutationGateTestSupport.Version(roots);
        var events = new List<string>();
        string backupPath = Path.Combine(_seriesDir, "merged-backup.cbz");
        RestoredChapterPartPublication? preparedPublication = null;
        RestoredChapterPartPublication? publishedPublication = null;
        bool? hookFlagsCorrect = null;
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                hookFlagsCorrect =
                    context.Parts.Count == 2
                    && context
                        .Parts.Single(part => part.FileName == "Chapter 5.cbz")
                        .ReplacesMergedArchive
                    && !context
                        .Parts.Single(part => part.FileName == "Chapter 5.1.cbz")
                        .ReplacesMergedArchive;
            })
        )
        {
            List<FoundChapter> restored = await _merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateBaseInPlaceParts(),
                _seriesDir,
                ct,
                guard,
                onPartPublishedAsync: (publication, _) =>
                {
                    events.Add($"published:{publication.FileName}");
                    publishedPublication = publication;
                    return Task.CompletedTask;
                },
                prepareArchiveReplacementAsync: (publication, stagedTempPath, _) =>
                {
                    events.Add($"prepare:{publication.FileName}");
                    preparedPublication = publication;
                    Assert.True(File.Exists(stagedTempPath));
                    File.Move(mergedPath, backupPath);
                    return Task.CompletedTask;
                }
            );
            Assert.Equal(
                ["Chapter 5.cbz", "Chapter 5.1.cbz"],
                restored.Select(chapter => chapter.FileName).ToArray()
            );
        }

        Assert.True(hookFlagsCorrect);
        Assert.Equal(["published:Chapter 5.1.cbz", "prepare:Chapter 5.cbz"], events);
        Assert.NotNull(preparedPublication);
        Assert.NotNull(publishedPublication);
        Assert.Equal(mergedPath, preparedPublication!.FullPath);
        Assert.Equal(otherPartPath, publishedPublication!.FullPath);
        Assert.Equal(mergedBefore, await File.ReadAllBytesAsync(backupPath, ct));
        Assert.True(File.Exists(mergedPath));
        Assert.True(File.Exists(otherPartPath));
        Assert.Equal(
            await ContentHash.ComputeSha256HexAsync(mergedPath, ct),
            preparedPublication.ContentHash
        );
        Assert.Equal(
            await ContentHash.ComputeSha256HexAsync(otherPartPath, ct),
            publishedPublication.ContentHash
        );
        using (ZipArchive restoredBase = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                2,
                restoredBase
                    .Entries.Where(entry => entry.Name.EndsWith(".jpg", StringComparison.Ordinal))
                    .Count()
            );
        }
        Assert.DoesNotContain(events, item => item == "published:Chapter 5.cbz");
        Assert.Empty(Directory.GetFiles(_seriesDir, "*.tmp"));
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

    private static List<OriginalChapterPart> CreateParts() =>
        [
            new OriginalChapterPart
            {
                FileName = "Chapter 5.1.cbz",
                ChapterNumber = "5.1",
                PageNames = ["0000.jpg", "0001.jpg"],
                StartPageIndex = 0,
                EndPageIndex = 1,
                Metadata = new ExtractedMetadata("Series", "Chapter 5.1", "5.1"),
                OriginalComicInfoXml =
                    "<ComicInfo><Series>Series</Series><Number>5.1</Number></ComicInfo>",
            },
            new OriginalChapterPart
            {
                FileName = "Chapter 5.2.cbz",
                ChapterNumber = "5.2",
                PageNames = ["0002.jpg", "0003.jpg"],
                StartPageIndex = 2,
                EndPageIndex = 3,
                Metadata = new ExtractedMetadata("Series", "Chapter 5.2", "5.2"),
                OriginalComicInfoXml =
                    "<ComicInfo><Series>Series</Series><Number>5.2</Number></ComicInfo>",
            },
        ];

    private static List<OriginalChapterPart> CreateBaseInPlaceParts() =>
        [
            new OriginalChapterPart
            {
                FileName = "Chapter 5.cbz",
                ChapterNumber = "5",
                PageNames = ["0000.jpg", "0001.jpg"],
                StartPageIndex = 0,
                EndPageIndex = 1,
                Metadata = new ExtractedMetadata("Series", "Chapter 5", "5"),
                OriginalComicInfoXml =
                    "<ComicInfo><Series>Series</Series><Number>5</Number></ComicInfo>",
            },
            new OriginalChapterPart
            {
                FileName = "Chapter 5.1.cbz",
                ChapterNumber = "5.1",
                PageNames = ["0002.jpg", "0003.jpg"],
                StartPageIndex = 2,
                EndPageIndex = 3,
                Metadata = new ExtractedMetadata("Series", "Chapter 5.1", "5.1"),
                OriginalComicInfoXml =
                    "<ComicInfo><Series>Series</Series><Number>5.1</Number></ComicInfo>",
            },
        ];

    private static void CreateCbz(string path, params (string Name, string Content)[] entries)
    {
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, string content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            byte[] bytes = MergeTestPageFixtures.FromPayload(
                Path.GetExtension(name),
                Encoding.UTF8.GetBytes(content)
            );
            entryStream.Write(bytes, 0, bytes.Length);
        }
    }

    private sealed class NoOpMetadataService : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            throw new NotSupportedException();

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
    }
}
