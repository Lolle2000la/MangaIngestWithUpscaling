using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
/// Deterministic ordering checks for restoring chapter parts: the stale-temp sweep
/// (<see cref="AtomicFileReplacement.BeginWithTempPath" />) must run only after the chapter gate is
/// held and the held library mutation batch is marked, while a refusal before staging must leave
/// both the directory and the mutation version untouched.
/// </summary>
public class ChapterPartMergerRestoreGateOrderingTests : IDisposable
{
    private readonly string _tempDir;

    public ChapterPartMergerRestoreGateOrderingTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("restore-gate-ordering-").FullName;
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
    public async Task RestoreChapterPartsAsync_WhenDestinationExists_LeavesStaleTempAndVersionUntouched()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        string outputDir = Path.Combine(_tempDir, "Series");
        Directory.CreateDirectory(outputDir);
        string existingPartPath = Path.Combine(outputDir, "Chapter 5.1.cbz");
        byte[] existingBytes = "existing-part-bytes"u8.ToArray();
        await File.WriteAllBytesAsync(existingPartPath, existingBytes, ct);
        string staleTemp = CreateStaleTemp(outputDir, "Chapter 5.1.cbz");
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
        ChapterPartMerger merger = CreateMerger(new NoOpMetadataService());

        await Assert.ThrowsAsync<IOException>(() =>
            merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(includeOriginalComicInfo: true),
                outputDir,
                ct,
                guard
            )
        );

        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(existingPartPath, ct));
        Assert.True(File.Exists(staleTemp));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_tempDir));
        Assert.False(ChapterArchiveWriteGate.IsTracked(existingPartPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_StaleTempSweep_RunsAtPublishUnderChapterGateAfterBatchMarked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string mergedPath = CreateMergedChapter("Chapter 5.cbz", 4);
        string outputDir = Path.Combine(_tempDir, "Series");
        Directory.CreateDirectory(outputDir);
        string firstPartPath = Path.Combine(outputDir, "Chapter 5.1.cbz");
        string secondPartPath = Path.Combine(outputDir, "Chapter 5.2.cbz");
        string staleTemp = CreateStaleTemp(outputDir, "Chapter 5.1.cbz");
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
        bool staleTempPresentDuringStaging = false;
        bool batchUnmarkedDuringStaging = false;
        bool versionUntouchedDuringStaging = false;
        bool stagingTempsPresentDuringStaging = false;
        bool staleTempGoneDuringPublish = false;
        bool batchMarkedDuringPublish = false;
        bool chapterGateHeldDuringPublish = false;
        bool versionNotPublishedDuringPublish = false;
        int publishCallbacks = 0;

        await using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            ct
        );
        using (
            ChapterPartMerger.BeginAfterRestoreStagingHookForTest(context =>
            {
                staleTempPresentDuringStaging = File.Exists(staleTemp);
                batchUnmarkedDuringStaging = !held.MutationStarted;
                versionUntouchedDuringStaging =
                    !held.MutationVersionPublished
                    && MutationGateTestSupport.Version(roots) == versionBefore;
                stagingTempsPresentDuringStaging =
                    context.Parts.Count == 2
                    && context.Parts.All(part => File.Exists(part.TempPath))
                    && !File.Exists(firstPartPath)
                    && !File.Exists(secondPartPath);
            })
        )
        {
            ChapterPartMerger merger = CreateMerger(new NoOpMetadataService());
            await merger.RestoreChapterPartsAsync(
                mergedPath,
                CreateParts(includeOriginalComicInfo: false),
                outputDir,
                ct,
                guard,
                heldLibraryBatch: held,
                onPartPublishedAsync: (_, _) =>
                {
                    publishCallbacks++;
                    staleTempGoneDuringPublish = !File.Exists(staleTemp);
                    batchMarkedDuringPublish = held.MutationStarted;
                    chapterGateHeldDuringPublish = ChapterArchiveWriteGate.IsTracked(firstPartPath);
                    versionNotPublishedDuringPublish =
                        !held.MutationVersionPublished
                        && MutationGateTestSupport.Version(roots) == versionBefore;
                    return Task.CompletedTask;
                }
            );
        }

        Assert.True(staleTempPresentDuringStaging);
        Assert.True(batchUnmarkedDuringStaging);
        Assert.True(versionUntouchedDuringStaging);
        Assert.True(stagingTempsPresentDuringStaging);
        Assert.True(staleTempGoneDuringPublish);
        Assert.True(batchMarkedDuringPublish);
        Assert.True(chapterGateHeldDuringPublish);
        Assert.True(versionNotPublishedDuringPublish);
        Assert.Equal(2, publishCallbacks);
        Assert.False(File.Exists(staleTemp));
        Assert.True(File.Exists(firstPartPath));
        Assert.True(File.Exists(secondPartPath));
        Assert.Empty(Directory.GetFiles(outputDir, "*.tmp"));
        Assert.True(held.Covers(_tempDir));
        Assert.True(held.MutationStarted);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));

        await held.DisposeAsync();
        Assert.True(held.MutationVersionPublished);
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_tempDir));
        Assert.False(ChapterArchiveWriteGate.IsTracked(firstPartPath));
        Assert.False(ChapterArchiveWriteGate.IsTracked(secondPartPath));
    }

    private static string CreateStaleTemp(string directory, string destinationFileName)
    {
        string stem = Path.GetFileNameWithoutExtension(destinationFileName);
        string extension = Path.GetExtension(destinationFileName);
        string staleTemp = Path.Combine(
            directory,
            $".{stem}.restore.{Guid.NewGuid():N}{extension}.tmp"
        );
        File.WriteAllBytes(staleTemp, "stale"u8.ToArray());
        File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow.AddDays(-2));
        return staleTemp;
    }

    private static ChapterPartMerger CreateMerger(IMetadataHandlingService metadata) =>
        new(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );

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
