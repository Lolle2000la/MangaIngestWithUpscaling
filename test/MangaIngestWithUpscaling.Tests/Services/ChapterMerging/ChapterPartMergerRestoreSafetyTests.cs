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

public class ChapterPartMergerRestoreSafetyTests : IDisposable
{
    private readonly string _tempDir;

    public ChapterPartMergerRestoreSafetyTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("restore-safety-round6-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WhenDestinationAlreadyExists_PreservesExistingWithoutOverwrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        string existingPartPath = Path.Combine(_tempDir, "Chapter 5.1.cbz");
        byte[] existingBytes = "existing-part-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(existingPartPath, existingBytes, ct);
        ChapterPartMerger merger = CreateMerger(NoOpMetadataService());

        await Assert.ThrowsAsync<IOException>(() =>
            merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(includeOriginalComicInfo: true),
                _tempDir,
                ct
            )
        );

        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(existingPartPath, ct));
        Assert.False(File.Exists(Path.Combine(_tempDir, "Chapter 5.2.cbz")));
        Assert.DoesNotContain(Directory.GetFiles(_tempDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WhenMetadataFallbackThrows_DeletesStagingTempAndLeavesNoLivePart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        byte[] mergedBytes = await File.ReadAllBytesAsync(mergedPath, ct);
        ChapterPartMerger merger = CreateMerger(
            new ThrowingArchiveMetadataService(new IOException("injected restore write failure"))
        );

        await Assert.ThrowsAsync<IOException>(() =>
            merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(includeOriginalComicInfo: false),
                _tempDir,
                ct
            )
        );

        Assert.False(File.Exists(Path.Combine(_tempDir, "Chapter 5.1.cbz")));
        Assert.False(File.Exists(Path.Combine(_tempDir, "Chapter 5.2.cbz")));
        Assert.Equal(mergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Equal(
            [Path.GetFileName(mergedPath)],
            Directory.GetFiles(_tempDir).Select(Path.GetFileName).ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WithEscapingPartFileName_RefusesWithoutWriting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        ChapterPartMerger merger = CreateMerger(NoOpMetadataService());
        List<OriginalChapterPart> parts = CreateParts(includeOriginalComicInfo: true);
        parts[0].FileName = "../escape.cbz";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            merger.RestoreChapterPartsAsync(mergedPath, parts, _tempDir, ct)
        );

        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_tempDir)!, "escape.cbz")));
        Assert.Equal(
            [Path.GetFileName(mergedPath)],
            Directory.GetFiles(_tempDir).Select(Path.GetFileName).ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WhileAnotherWriterHoldsPartGate_WaitsThenRestoresCompleteArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        ChapterPartMerger merger = CreateMerger(NoOpMetadataService());
        List<OriginalChapterPart> parts = CreateParts(includeOriginalComicInfo: true);
        string firstPartPath = Path.Combine(_tempDir, parts[0].FileName);

        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [firstPartPath],
            ct
        );
        Task<List<FoundChapter>> restoreTask = Task.Run(
            () => merger.RestoreChapterPartsAsync(mergedPath, parts, _tempDir, ct),
            ct
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        Assert.False(restoreTask.IsCompleted);
        Assert.False(File.Exists(firstPartPath));
        Assert.DoesNotContain(Directory.GetFiles(_tempDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );

        held.Dispose();
        List<FoundChapter> restored = await restoreTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(2, restored.Count);
        foreach (OriginalChapterPart part in parts)
        {
            string partPath = Path.Combine(_tempDir, part.FileName);
            Assert.True(File.Exists(partPath));
            using ZipArchive archive = ZipFile.OpenRead(partPath);
            Assert.Equal(
                part.PageNames,
                archive
                    .Entries.Where(e => e.FullName.EndsWith(".jpg", StringComparison.Ordinal))
                    .Select(e => e.FullName)
                    .ToArray()
            );
        }

        Assert.DoesNotContain(Directory.GetFiles(_tempDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WithRestoreGuard_SerializesWithLibraryGateAndAdvancesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        string outputDir = Path.Combine(_tempDir, "Series");
        Directory.CreateDirectory(outputDir);
        List<OriginalChapterPart> parts = CreateParts(includeOriginalComicInfo: true);
        ChapterPartMerger merger = CreateMerger(NoOpMetadataService());
        string?[] roots = [_tempDir];
        OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
        var guard = new MergePublishGuard(
            _tempDir,
            index,
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: roots
        );
        long versionBefore = MutationGateTestSupport.Version(roots);
        using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            ct
        );

        Task<List<FoundChapter>> restoreTask = Task.Run(
            () => merger.RestoreChapterPartsAsync(mergedPath, parts, outputDir, ct, guard),
            ct
        );
        await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(_tempDir, expected: 2, ct);

        Assert.False(restoreTask.IsCompleted);
        Assert.False(File.Exists(Path.Combine(outputDir, parts[0].FileName)));
        Assert.False(File.Exists(Path.Combine(outputDir, parts[1].FileName)));
        string[] stagedTemps = Directory.GetFiles(outputDir, "*.tmp");
        Assert.Equal(2, stagedTemps.Length);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));

        held.Dispose();
        List<FoundChapter> restored = await restoreTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(2, restored.Count);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_tempDir));
        Assert.Empty(Directory.GetFiles(outputDir, "*.tmp"));
        foreach (OriginalChapterPart part in parts)
        {
            Assert.True(File.Exists(Path.Combine(outputDir, part.FileName)));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WithPreEpochGuard_RefusesAfterStagingReclaimingTemp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        string outputDir = Path.Combine(_tempDir, "Series");
        Directory.CreateDirectory(outputDir);
        List<OriginalChapterPart> parts = CreateParts(includeOriginalComicInfo: true);
        ChapterPartMerger merger = CreateMerger(NoOpMetadataService());
        string?[] roots = [_tempDir];
        OriginalArchiveIndex stale = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
        using (LibraryMutationBatch epoch = LibraryArchiveMutationGate.AcquireBatch(roots))
        {
            epoch.MarkMutationStarting();
        }

        var guard = new MergePublishGuard(
            _tempDir,
            stale,
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: roots
        );
        long versionAfterEpoch = MutationGateTestSupport.Version(roots);
        bool hookInvoked = false;
        bool stagedTempsPresentInHook = false;
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                hookInvoked = true;
                stagedTempsPresentInHook =
                    context.Parts.Count == 2
                    && context.Parts.All(part => File.Exists(part.TempPath))
                    && context.Parts.All(part => !File.Exists(part.FinalPath));
            })
        )
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                merger.RestoreChapterPartsAsync(mergedPath, parts, outputDir, ct, guard)
            );
        }

        Assert.True(hookInvoked);
        Assert.True(stagedTempsPresentInHook);
        Assert.Equal(versionAfterEpoch, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_tempDir));
        Assert.Empty(Directory.GetFiles(outputDir));
        Assert.Empty(Directory.GetFiles(outputDir, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WithRestoreGuardAndStagingMetadataFailure_DoesNotAdvanceVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        string outputDir = Path.Combine(_tempDir, "Series");
        Directory.CreateDirectory(outputDir);
        OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], [_tempDir]);
        var guard = new MergePublishGuard(
            _tempDir,
            index,
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: [_tempDir]
        );
        ChapterPartMerger merger = CreateMerger(
            new ThrowingArchiveMetadataService(new IOException("injected restore write failure"))
        );
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);

        await Assert.ThrowsAsync<IOException>(() =>
            merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(includeOriginalComicInfo: false),
                outputDir,
                ct,
                guard
            )
        );

        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_tempDir]));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_tempDir));
        Assert.Empty(Directory.GetFiles(outputDir));
        Assert.Empty(Directory.GetFiles(outputDir, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WithRestoreGuardAndPublishPhaseFailure_RollsBackAndAdvancesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        string outputDir = Path.Combine(_tempDir, "Series");
        Directory.CreateDirectory(outputDir);
        OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], [_tempDir]);
        var guard = new MergePublishGuard(
            _tempDir,
            index,
            OwnerChapterId: 0,
            OperationTargetsOwnOriginal: false,
            ReloadProtectedOriginals: null,
            LibraryRoots: [_tempDir]
        );
        ChapterPartMerger merger = CreateMerger(NoOpMetadataService());
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        bool callbackSawFirstPublished = false;

        IOException exception = await Assert.ThrowsAsync<IOException>(() =>
            merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(includeOriginalComicInfo: true),
                outputDir,
                ct,
                guard,
                onPartPublishedAsync: (publication, _) =>
                {
                    callbackSawFirstPublished = File.Exists(publication.FullPath);
                    return Task.FromException(new IOException("injected publish failure"));
                }
            )
        );

        Assert.Equal("injected publish failure", exception.Message);
        Assert.True(callbackSawFirstPublished);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement([_tempDir]),
            MutationGateTestSupport.Version([_tempDir])
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_tempDir));
        Assert.Empty(Directory.GetFiles(outputDir));
        Assert.Empty(Directory.GetFiles(outputDir, "*.tmp"));
    }

    private ChapterPartMerger CreateMerger(IMetadataHandlingService metadata) =>
        new(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );

    private static IMetadataHandlingService NoOpMetadataService() =>
        Substitute.For<IMetadataHandlingService>();

    private string CreateMergedChapter(string fileName, int pageCount)
    {
        string path = Path.Combine(_tempDir, fileName);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        for (int i = 0; i < pageCount; i++)
        {
            using Stream entry = archive.CreateEntry($"{i:D4}.jpg").Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(".jpg", [(byte)i]);
            entry.Write(pageBytes, 0, pageBytes.Length);
        }

        return path;
    }

    private static List<OriginalChapterPart> CreateParts(bool includeOriginalComicInfo) =>
        [
            new OriginalChapterPart
            {
                FileName = "Chapter 5.1.cbz",
                ChapterNumber = "5.1",
                PageNames = ["0001.jpg", "0002.jpg"],
                StartPageIndex = 0,
                EndPageIndex = 1,
                Metadata = new ExtractedMetadata("Series", "Chapter 5.1", "5.1"),
                OriginalComicInfoXml = includeOriginalComicInfo
                    ? "<ComicInfo><Series>Series</Series><Number>5.1</Number></ComicInfo>"
                    : null,
            },
            new OriginalChapterPart
            {
                FileName = "Chapter 5.2.cbz",
                ChapterNumber = "5.2",
                PageNames = ["0003.jpg", "0004.jpg"],
                StartPageIndex = 2,
                EndPageIndex = 3,
                Metadata = new ExtractedMetadata("Series", "Chapter 5.2", "5.2"),
                OriginalComicInfoXml = includeOriginalComicInfo
                    ? "<ComicInfo><Series>Series</Series><Number>5.2</Number></ComicInfo>"
                    : null,
            },
        ];

    private sealed class ThrowingArchiveMetadataService(IOException failure)
        : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            throw new NotSupportedException();

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            Task.FromException(failure);

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
    }
}
