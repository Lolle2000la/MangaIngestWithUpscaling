using System.Buffers.Binary;
using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins that the merge probe and journaled writer refuse structurally invalid archives with the
///     upstream strict validator before publishing, journaling or deleting parts, and that valid
///     real encoder fixtures still merge.
/// </summary>
public class ChapterMergeStrictStructuralValidationTests : IDisposable
{
    private readonly string _root = Directory
        .CreateTempSubdirectory("merge-strict-structural-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Theory]
    [InlineData("bad-magic")]
    [InlineData("truncated")]
    [InlineData("crc-mismatch")]
    [InlineData("no-pages")]
    [Trait("Category", "Unit")]
    public void Probe_WhenArchiveIsStructurallyInvalid_ReportsInvalidArchive(string kind)
    {
        string path = Path.Combine(_root, kind + ".cbz");
        CreateInvalidArchive(path, kind);

        ChapterMergeFileFacts facts = ChapterMergeFileProbe.Probe(path, Path.GetFileName(path));

        Assert.True(facts.Exists);
        Assert.False(facts.IsValidArchive);
        Assert.False(string.IsNullOrWhiteSpace(facts.Problem));
        Assert.Contains(
            kind == "no-pages" ? "no supported image pages" : "structural validation",
            facts.Problem,
            StringComparison.Ordinal
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Probe_WithValidRealImageFixture_ReportsValidArchive()
    {
        string source = CreateRealFixtureArchive(Path.Combine(_root, "valid-real.cbz"));

        ChapterMergeFileFacts facts = ChapterMergeFileProbe.Probe(source, "valid-real.cbz");

        Assert.True(facts.IsValidArchive);
        Assert.Null(facts.Problem);
        Assert.Equal(2, facts.PageCount);
        Assert.Equal(["0001.png", "0002.jpg"], facts.PageNames);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Probe_WithMislabeledSyntheticWebpPages_ReportsValidArchive()
    {
        // Merge planning must accept pages whose content format differs from the entry extension,
        // as long as the sniffed content passes its own structural validation.
        string path = Path.Combine(_root, "mislabeled-webp.cbz");
        CreateArchiveWithEntries(
            path,
            ("001.jpg", StructuralImageFixtures.Webp()),
            ("002.jpg", StructuralImageFixtures.Png())
        );

        ChapterMergeFileFacts facts = ChapterMergeFileProbe.Probe(path, "mislabeled-webp.cbz");

        Assert.True(facts.IsValidArchive);
        Assert.Null(facts.Problem);
        Assert.Equal(2, facts.PageCount);
        Assert.Equal(["001.jpg", "002.jpg"], facts.PageNames);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Writer_WhenSourceArchiveIsStructurallyInvalid_RefusesBeforeJournalTargetOrTempChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesDir = Path.Combine(_root, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string sourcePath = Path.Combine(seriesDir, "Chapter 1.1.cbz");
        CreateInvalidArchive(sourcePath, "bad-magic");
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string targetPath = Path.Combine(seriesDir, "Chapter 1.cbz");

        using LibraryMutationSession session = AcquireSession(_root);
        ChapterMergeWriteRequest request = CreateWriteRequest(
            _root,
            session,
            sourcePath,
            targetPath,
            expectedPageNames: ["0000.png", "0001.jpg"]
        );

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                request,
                new NoOpMetadataService(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("structural validation", error.Message, StringComparison.Ordinal);
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(seriesDir), entry =>
            Path.GetFileName(entry).EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(entry)
                .StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Writer_WhenStagedArchiveBecomesStructurallyInvalid_RollsBackJournalTempAndPreservesPart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesDir = Path.Combine(_root, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string sourcePath = CreateRealFixtureArchive(Path.Combine(seriesDir, "Chapter 1.1.cbz"));
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string targetPath = Path.Combine(seriesDir, "Chapter 1.cbz");

        using LibraryMutationSession session = AcquireSession(_root);
        ChapterMergeWriteRequest request = CreateWriteRequest(
            _root,
            session,
            sourcePath,
            targetPath,
            expectedPageNames: ["0000.png", "0001.jpg"],
            writeMetadata: true
        );

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                request,
                new CorruptingStagingMetadataService(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("structural validation", error.Message, StringComparison.Ordinal);
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(seriesDir), entry =>
            Path.GetFileName(entry).EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(entry)
                .StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Writer_WithValidRealImageFixture_PublishesStructurallyValidTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string seriesDir = Path.Combine(_root, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        string sourcePath = CreateRealFixtureArchive(Path.Combine(seriesDir, "Chapter 1.1.cbz"));
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        string targetPath = Path.Combine(seriesDir, "Chapter 1.cbz");
        using LibraryMutationSession session = AcquireSession(_root);
        ChapterMergeWriteRequest request = CreateWriteRequest(
            _root,
            session,
            sourcePath,
            targetPath,
            expectedPageNames: ["0000.png", "0001.jpg"]
        );

        ChapterMergeWriteResult result = await ChapterMergeJournaledWriter.WriteAsync(
            request,
            new NoOpMetadataService(),
            NullLogger.Instance,
            ct
        );

        Assert.True(File.Exists(targetPath));
        Assert.Equal(targetPath, result.TargetFullPath);
        Assert.True(
            ChapterArchiveValidator.TryValidateAllUsablePages(targetPath, out string failureReason),
            failureReason
        );
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Single(ChapterMergeJournal.EnumerateJournalFiles(_root));
        using ZipArchive published = ZipFile.OpenRead(targetPath);
        Assert.Equal(
            ["0000.png", "0001.jpg"],
            published
                .Entries.Where(entry => !entry.FullName.EndsWith('/'))
                .Select(entry => entry.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
        );
    }

    private static LibraryMutationSession AcquireSession(string root)
    {
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([], libraryRoots: [root]);
        return LibraryMutationSession.Acquire([root], index);
    }

    private static ChapterMergeWriteRequest CreateWriteRequest(
        string libraryRoot,
        LibraryMutationSession session,
        string sourcePath,
        string targetPath,
        string[] expectedPageNames,
        bool writeMetadata = false
    )
    {
        string sourceRelative = Path.GetRelativePath(libraryRoot, sourcePath);
        string targetRelative = Path.GetRelativePath(libraryRoot, targetPath);
        string[] sourcePages = ["0001.png", "0002.jpg"];
        var member = new ChapterMergePlannedMember
        {
            Identity = sourceRelative,
            FileName = Path.GetFileName(sourcePath),
            RelativePath = sourceRelative,
            ChapterNumber = "1.1",
            ParsedChapterNumber = 1.1m,
            StartPageIndex = 0,
            EndPageIndex = sourcePages.Length - 1,
            PageNames = sourcePages,
            ResultingPageNames = expectedPageNames,
        };
        var plannedPart = new OriginalChapterPart
        {
            FileName = Path.GetFileName(sourcePath),
            ChapterNumber = "1.1",
            StartPageIndex = 0,
            EndPageIndex = sourcePages.Length - 1,
            PageNames = sourcePages.ToList(),
        };
        var plan = new ChapterMergePlan
        {
            BaseChapterNumber = "1",
            BaseNumber = 1m,
            Action = ChapterMergePlanAction.CreateNewMerge,
            Members = [member],
            NewMembers = [member],
            ResultingOriginalParts = [plannedPart],
            TargetFileName = Path.GetFileName(targetPath),
            TargetRelativePath = targetRelative,
            TargetFullPath = targetPath,
            TargetPreExistsOnDisk = false,
            ExpectedPageCount = expectedPageNames.Length,
            ExpectedMergedPageNames = expectedPageNames,
        };
        return new ChapterMergeWriteRequest
        {
            Plan = plan,
            OperationId = "strictwriter1",
            LibraryRoot = libraryRoot,
            LibraryId = 1,
            MangaId = 2,
            TargetChapterId = 3,
            TargetFullPath = targetPath,
            TargetRelativePath = targetRelative,
            TargetFileName = Path.GetFileName(targetPath),
            TargetMetadata = new ExtractedMetadata("Test Manga", "Chapter 1", "1"),
            Session = session,
            WriteMetadata = writeMetadata,
        };
    }

    private static void CreateInvalidArchive(string path, string kind)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        switch (kind)
        {
            case "bad-magic":
                CreateArchiveWithEntries(
                    path,
                    ("0001.png", System.Text.Encoding.UTF8.GetBytes("not an image")),
                    ("0002.jpg", StructuralImageFixtures.Jpeg(2))
                );
                break;
            case "truncated":
                CreateArchiveWithEntries(
                    path,
                    ("0001.png", StructuralImageFixtures.TruncatedMidPayload(".png", 3))
                );
                break;
            case "crc-mismatch":
                CreateArchiveWithEntries(path, ("0001.png", StructuralImageFixtures.Png(7)));
                CorruptFirstEntryCrc(path);
                break;
            case "no-pages":
                CreateArchiveWithEntries(
                    path,
                    (
                        "ComicInfo.xml",
                        "<ComicInfo><Series>Test Manga</Series></ComicInfo>"u8.ToArray()
                    )
                );
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static void CorruptFirstEntryCrc(string archivePath)
    {
        byte[] bytes = File.ReadAllBytes(archivePath);
        FlipCrc(bytes, "PK\x03\x04", 14);
        FlipCrc(bytes, "PK\x01\x02", 16);
        File.WriteAllBytes(archivePath, bytes);

        static void FlipCrc(byte[] bytes, string signature, int crcOffset)
        {
            byte[] sig = System.Text.Encoding.ASCII.GetBytes(signature);
            for (int i = 0; i <= bytes.Length - sig.Length - crcOffset - 4; i++)
            {
                if (bytes.AsSpan(i, sig.Length).SequenceEqual(sig))
                {
                    int offset = i + crcOffset;
                    uint crc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), crc ^ 1u);
                    return;
                }
            }

            throw new InvalidOperationException("zip signature not found for CRC corruption");
        }
    }

    private static void CreateArchiveWithEntries(
        string path,
        params (string Name, byte[] Content)[] entries
    )
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(content, 0, content.Length);
        }
    }

    private static string CreateRealFixtureArchive(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string assets = Path.Combine(AppContext.BaseDirectory, "TestAssets", "RealImages");
        byte[] png = File.ReadAllBytes(Path.Combine(assets, "real.png"));
        byte[] jpg = File.ReadAllBytes(Path.Combine(assets, "real-baseline.jpg"));
        CreateArchiveWithEntries(path, ("0001.png", png), ("0002.jpg", jpg));
        return path;
    }

    private sealed class NoOpMetadataService : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            Task.CompletedTask;

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            throw new NotSupportedException();

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => throw new NotSupportedException();
    }

    private sealed class CorruptingStagingMetadataService : IMetadataHandlingService
    {
        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            throw new NotSupportedException();

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            File.WriteAllBytes(file, "corrupted staging archive"u8.ToArray());
            return Task.CompletedTask;
        }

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
