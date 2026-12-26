using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.ChapterMerging;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     Pins the planner/journal/held-session ingest-time merge contract against real files, a real
///     database, the real chapter-part merger/coordinator and the shared merge journal.
/// </summary>
[Collection(JournalCacheTestCollection.Name)]
public class IngestMergeReliabilityTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;
    private readonly string _ingestRoot;

    public IngestMergeReliabilityTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory("ingest-merge-reliability-").FullName;
        _notUpscaledRoot = Path.Combine(_root, "regular");
        _upscaledRoot = Path.Combine(_root, "upscaled");
        _ingestRoot = Path.Combine(_root, "ingest");
        Directory.CreateDirectory(_notUpscaledRoot);
        Directory.CreateDirectory(_upscaledRoot);
        Directory.CreateDirectory(_ingestRoot);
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
    public async Task MergeIngestedChapterParts_WhenIngestRootIsVolumeRoot_IsRefusedWithoutMergeJournalOrGateWidening()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 2.cbz", "2", ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        string part1Path = Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz");
        string part2Path = Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz");
        WriteCbz(part1Path, "01.png", "02.png");
        WriteCbz(part2Path, "03.png");
        byte[] part1Before = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2Path, ct);
        string volumeRoot = Path.GetPathRoot(_root)!;
        long versionBefore = MutationGateTestSupport.Version([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, [], ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await db.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergeIngestMergeResult result =
            await harness.Coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                [
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.1.cbz",
                        Path.Combine("Test Manga", "Chapter 1.1.cbz"),
                        part1Path,
                        "1.1",
                        new ExtractedMetadata("Test Manga", "Chapter 1.1", "1.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.2.cbz",
                        Path.Combine("Test Manga", "Chapter 1.2.cbz"),
                        part2Path,
                        "1.2",
                        new ExtractedMetadata("Test Manga", "Chapter 1.2", "1.2")
                    ),
                ],
                [volumeRoot],
                ct
            );

        Assert.Empty(result.Merges);
        Assert.False(result.ExecutionAttempted);
        Assert.Empty(result.HandledSourcePaths);
        Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1Path, ct));
        Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2Path, ct));
        Assert.False(File.Exists(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(volumeRoot));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_notUpscaledRoot]));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(
            ["Chapter 2.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeIngestedChapterParts_WhenConfiguredIngestPathIsVolumeRoot_RefusesEvenWithValidRequestRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string volumeRoot = Path.GetPathRoot(_root)!;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            setup.LibraryIngestPaths.Add(
                new LibraryIngestPath
                {
                    LibraryId = library.Id,
                    Path = volumeRoot,
                    SortOrder = 1,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        string part1Path = Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz");
        string part2Path = Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz");
        WriteCbz(part1Path, "01.png");
        WriteCbz(part2Path, "02.png");
        byte[] part1Before = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2Path, ct);
        long versionBefore = MutationGateTestSupport.Version([_notUpscaledRoot]);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, [], ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await db.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergeIngestMergeResult result =
            await harness.Coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                [
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.1.cbz",
                        Path.Combine("Test Manga", "Chapter 1.1.cbz"),
                        part1Path,
                        "1.1",
                        new ExtractedMetadata("Test Manga", "Chapter 1.1", "1.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.2.cbz",
                        Path.Combine("Test Manga", "Chapter 1.2.cbz"),
                        part2Path,
                        "1.2",
                        new ExtractedMetadata("Test Manga", "Chapter 1.2", "1.2")
                    ),
                ],
                [_ingestRoot],
                ct
            );

        Assert.Empty(result.Merges);
        Assert.False(result.ExecutionAttempted);
        Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1Path, ct));
        Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2Path, ct));
        Assert.False(File.Exists(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(volumeRoot));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_notUpscaledRoot]));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenConfiguredIngestPathsIncludeVolumeRoot_RefusesBeforeScanningValidRoot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string volumeRoot = Path.GetPathRoot(_root)!;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            setup.LibraryIngestPaths.Add(
                new LibraryIngestPath
                {
                    LibraryId = library.Id,
                    Path = volumeRoot,
                    SortOrder = 1,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        string part1Path = Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz");
        string part2Path = Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz");
        WriteCbz(part1Path, "01.png");
        WriteCbz(part2Path, "02.png");
        byte[] part1Before = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2Path, ct);
        long versionBefore = MutationGateTestSupport.Version([_notUpscaledRoot]);

        var logger = new CapturingLogger<IngestProcessor>();
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [],
            ct,
            processorLogger: logger
        );

        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1Path, ct));
        Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2Path, ct));
        Assert.False(File.Exists(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledRoot));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains("Refusing to ingest library", StringComparison.Ordinal)
            && entry.Message.Contains("filesystem/volume root", StringComparison.Ordinal)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(volumeRoot));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_notUpscaledRoot]));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenIngestRootEqualsLibraryRootWithFilenameChangingRenameRule_RefusesBeforeMergeJournalAndPreservesInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync(
            "Test Manga",
            ct,
            ingestRoot: _notUpscaledRoot,
            upscaledLibraryPath: _upscaledRoot
        );
        await SeedFilenameChangingRenameRuleAsync(library.Id, ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string part1Path = Path.Combine(seriesDir, "Chapter 1.1.cbz");
        string part2Path = Path.Combine(seriesDir, "Chapter 1.2.cbz");
        WriteCbz(part1Path, "01.png");
        WriteCbz(part2Path, "02.png");
        byte[] part1Before = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2Path, ct);
        long versionBefore = MutationGateTestSupport.Version([_notUpscaledRoot, _upscaledRoot]);
        var logger = new CapturingLogger<IngestProcessor>();

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
                Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            ],
            ct,
            renamingOverride: new LibraryRenamingService(
                NullLogger<LibraryRenamingService>.Instance
            ),
            processorLogger: logger
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1Path, ct));
        Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2Path, ct));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.False(
            ChapterMergePendingRecovery.HasPendingJournals([_notUpscaledRoot, _upscaledRoot])
        );
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains("Refusing to ingest library", StringComparison.Ordinal)
            && entry.Message.Contains("aliases", StringComparison.Ordinal)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_upscaledRoot));
        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version([_notUpscaledRoot, _upscaledRoot])
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenIngestRootIsSymlinkAliasOfLibraryRoot_RefusesBeforeMergeJournalAndPreservesInputs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string aliasIngestRoot = Path.Combine(_root, "ingest-alias");
        try
        {
            Directory.CreateSymbolicLink(aliasIngestRoot, _notUpscaledRoot);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        (Library library, Manga manga) = await SeedLibraryAsync(
            "Test Manga",
            ct,
            ingestRoot: aliasIngestRoot,
            upscaledLibraryPath: _upscaledRoot
        );
        await SeedFilenameChangingRenameRuleAsync(library.Id, ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string part1Path = Path.Combine(seriesDir, "Chapter 1.1.cbz");
        string part2Path = Path.Combine(seriesDir, "Chapter 1.2.cbz");
        WriteCbz(part1Path, "01.png");
        WriteCbz(part2Path, "02.png");
        byte[] part1Before = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2Path, ct);
        long versionBefore = MutationGateTestSupport.Version([_notUpscaledRoot, _upscaledRoot]);
        var logger = new CapturingLogger<IngestProcessor>();

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
                Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            ],
            ct,
            renamingOverride: new LibraryRenamingService(
                NullLogger<LibraryRenamingService>.Instance
            ),
            processorLogger: logger
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1Path, ct));
        Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2Path, ct));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.False(
            ChapterMergePendingRecovery.HasPendingJournals([_notUpscaledRoot, _upscaledRoot])
        );
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains("Refusing to ingest library", StringComparison.Ordinal)
            && entry.Message.Contains("aliases", StringComparison.Ordinal)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_upscaledRoot));
        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version([_notUpscaledRoot, _upscaledRoot])
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeIngestedChapterParts_WhenIngestRootEqualsLibraryOrUpscaledRoot_IsRefusedBeforePlanningSessionOrJournal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync(
            "Test Manga",
            ct,
            upscaledLibraryPath: _upscaledRoot
        );
        string regularSeriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string upscaledSeriesDir = Path.Combine(_upscaledRoot, "Test Manga");
        string regularPartPath = Path.Combine(regularSeriesDir, "Chapter 1.2.cbz");
        string upscaledPartPath = Path.Combine(upscaledSeriesDir, "Chapter 1.2.cbz");
        WriteCbz(regularPartPath, "01.png");
        WriteCbz(upscaledPartPath, "02.png");
        byte[] regularBefore = await File.ReadAllBytesAsync(regularPartPath, ct);
        byte[] upscaledBefore = await File.ReadAllBytesAsync(upscaledPartPath, ct);
        long versionBefore = MutationGateTestSupport.Version([_notUpscaledRoot, _upscaledRoot]);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, [], ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await db.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        ChapterMergeIngestCandidate candidate = new(
            "Chapter 1.2.cbz",
            Path.Combine("Test Manga", "Chapter 1.2.cbz"),
            regularPartPath,
            "1.2",
            new ExtractedMetadata("Test Manga", "Chapter 1.2", "1.2")
        );

        foreach (string ingestRoot in new[] { _notUpscaledRoot, _upscaledRoot })
        {
            ChapterMergeIngestCandidate current = candidate with
            {
                SourceFullPath = Path.Combine(ingestRoot, "Test Manga", "Chapter 1.2.cbz"),
            };
            ChapterMergeIngestMergeResult result =
                await harness.Coordinator.MergeIngestedChapterPartsAsync(
                    loadedLibrary,
                    loadedManga,
                    [current],
                    [ingestRoot],
                    ct
                );

            Assert.Empty(result.Merges);
            Assert.False(result.ExecutionAttempted);
            Assert.Empty(result.HandledSourcePaths);
        }

        Assert.Equal(regularBefore, await File.ReadAllBytesAsync(regularPartPath, ct));
        Assert.Equal(upscaledBefore, await File.ReadAllBytesAsync(upscaledPartPath, ct));
        Assert.False(File.Exists(Path.Combine(regularSeriesDir, "Chapter 1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.False(
            ChapterMergePendingRecovery.HasPendingJournals([_notUpscaledRoot, _upscaledRoot])
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledRoot));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_upscaledRoot));
        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version([_notUpscaledRoot, _upscaledRoot])
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(0, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_IngestThreeParts_MergesValidArchiveDeletesConsumedInputsAndIsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png", "02.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.3.cbz"), "01.png", "02.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 2.cbz"), "01.png");

        FoundChapter[] found =
        [
            Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
            Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            Part("Test Manga", "Chapter 1.3.cbz", "1.3"),
            Part("Test Manga", "Chapter 2.cbz", "2"),
        ];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, found, ct);
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 1.cbz");
        Assert.True(File.Exists(mergedPath));
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.png", "0001.png", "0002.png", "0003.png", "0004.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        foreach (string consumed in new[] { "1.1", "1.2", "1.3" })
        {
            Assert.False(File.Exists(Path.Combine(ingestSeriesDir, $"Chapter {consumed}.cbz")));
        }

        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 2.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(seriesDir);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(["Chapter 1.cbz", "Chapter 2.cbz"], rows.Select(r => r.FileName));
        Chapter mergedRow = rows[0];
        Assert.Equal(Path.Combine("Test Manga", "Chapter 1.cbz"), mergedRow.RelativePath);
        Assert.False(mergedRow.IsUpscaled);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.ChapterId == mergedRow.Id, ct);
        Assert.Equal("1", info.MergedChapterNumber);
        Assert.Equal(["1.1", "1.2", "1.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 1), (2, 2), (3, 4)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
        Assert.Equal(["01.png", "02.png"], info.OriginalParts[0].PageNames);
        Assert.All(info.OriginalParts, part =>
        {
            Assert.False(string.IsNullOrWhiteSpace(part.OperationId));
            Assert.False(string.IsNullOrWhiteSpace(part.ContentHash));
            Assert.False(string.IsNullOrWhiteSpace(part.OriginalRelativePath));
            Assert.Null(part.OriginalChapterId);
            Assert.NotNull(part.Metadata);
        });
        Assert.Single(info.OriginalParts.Select(p => p.OperationId).Distinct());

        OriginalArchiveIndex index = await OriginalArchiveIndex.LoadForLibraryAsync(
            verify,
            await verify.Libraries.SingleAsync(l => l.Id == library.Id, ct),
            ct
        );
        Assert.True(index.IsComplete);
        Assert.Null(index.GetMutationStaleReason());
        Assert.Contains(index.Entries, entry =>
            entry.ChapterId == mergedRow.Id
            && string.Equals(
                Path.GetFullPath(entry.Path),
                Path.GetFullPath(mergedPath),
                StringComparison.Ordinal
            )
        );

        // A rerun with the same ingest candidates already consumed is a no-op.
        byte[] mergedBytes = await File.ReadAllBytesAsync(mergedPath, ct);
        await using ApplicationDbContext rerunDb = await _database.CreateContextAsync(ct);
        IngestHarness rerun = await CreateHarnessAsync(rerunDb, library.Id, manga.Id, [], ct);
        await rerun.Processor.ProcessAsync(rerun.Library, ct);
        Assert.Equal(mergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenSourceArchiveIsMissing_ReportsConflictAndLeavesNoPartialMerge()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 2.cbz"), "01.png");
        // Chapter 1.1 is missing on disk.

        FoundChapter[] found =
        [
            Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
            Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            Part("Test Manga", "Chapter 2.cbz", "2"),
        ];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, found, ct);
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));

        // The planner reports the missing source and marks the whole affected group handled so a
        // healthy sibling is never merged partially; all source files stay untouched.
        Library loadedLibrary = await verify.Libraries.SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await verify.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        string missingSource = Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz");
        string siblingSource = Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz");
        ChapterMergeIngestMergeResult result =
            await harness.Coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                [
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.1.cbz",
                        Path.Combine("Test Manga", "Chapter 1.1.cbz"),
                        missingSource,
                        "1.1",
                        new ExtractedMetadata("Test Manga", "Chapter 1.1", "1.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.2.cbz",
                        Path.Combine("Test Manga", "Chapter 1.2.cbz"),
                        siblingSource,
                        "1.2",
                        new ExtractedMetadata("Test Manga", "Chapter 1.2", "1.2")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 2.cbz",
                        Path.Combine("Test Manga", "Chapter 2.cbz"),
                        Path.Combine(ingestSeriesDir, "Chapter 2.cbz"),
                        "2",
                        new ExtractedMetadata("Test Manga", "Chapter 2", "2")
                    ),
                ],
                [_ingestRoot],
                ct
            );
        Assert.Contains(result.Conflicts, c =>
            c.Kind == "source_problem"
            && c.Reason.Contains("source_missing", StringComparison.Ordinal)
        );
        Assert.Empty(result.Merges);
        Assert.Contains(Path.GetFullPath(missingSource), result.HandledSourcePaths);
        Assert.Contains(Path.GetFullPath(siblingSource), result.HandledSourcePaths);
        Assert.Equal(2, result.HandledSourcePaths.Count);
        Assert.True(File.Exists(siblingSource));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_IngestAdditionToExistingMergedChapter_ExtendsInOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        WriteCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        WriteCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz"), "03.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Library seededLibrary = await setup.Libraries.SingleAsync(l => l.Id == library.Id, ct);
            var mergedRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                MangaId = manga.Id,
                Manga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct),
            };
            var laterRow = new Chapter
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                MangaId = manga.Id,
                Manga = mergedRow.Manga,
            };
            setup.Chapters.AddRange(mergedRow, laterRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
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
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 20.3.cbz", "20.3")],
            ct
        );
        // The seeded Chapter 21 row already exists; recognition of Chapter 21 would skip placement.
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["20.1", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 0), (1, 1), (2, 2)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_IngestMergePublishFailsAfterBackup_RollsBackRestoresTargetAndRetrySucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string storedDir = Path.Combine(_notUpscaledRoot, "Stored");
        string basePath = Path.Combine(storedDir, "Chapter 20.cbz");
        CreateCbz(basePath, "base.png");
        CreateCbz(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 21.cbz"), "later.png");
        byte[] originalBase = await File.ReadAllBytesAsync(basePath, ct);
        string ingestDir = Path.Combine(_ingestRoot, "Stored");
        string ingestPartPath = Path.Combine(ingestDir, "Chapter 20.2.cbz");
        WriteCbz(ingestPartPath, "part.png");
        byte[] originalPart = await File.ReadAllBytesAsync(ingestPartPath, ct);

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Stored", "Chapter 20.cbz"),
                    Manga = setupManga,
                    MangaId = setupManga.Id,
                },
                new Chapter
                {
                    FileName = "Chapter 21.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                    Manga = setupManga,
                    MangaId = setupManga.Id,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        var failingFileSystem = Substitute.For<IFileSystem>();
        failingFileSystem
            .When(f => f.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
            {
                string source = call.ArgAt<string>(0);
                string destination = call.ArgAt<string>(1);
                if (
                    string.Equals(destination, basePath, StringComparison.Ordinal)
                    && source.Contains(".merge.", StringComparison.Ordinal)
                )
                {
                    throw new IOException("injected publish failure after backup");
                }

                File.Move(source, destination, call.ArgAt<bool>(2));
            });

        FoundChapter part = new(
            "Chapter 20.2.cbz",
            Path.Combine("Stored", "Chapter 20.2.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2")
        );
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            IngestHarness harness = await CreateHarnessAsync(
                db,
                library.Id,
                manga.Id,
                [part],
                ct,
                fileSystemOverride: failingFileSystem
            );
            await harness.Processor.ProcessAsync(harness.Library, ct);
        }

        Assert.Equal(originalBase, await File.ReadAllBytesAsync(basePath, ct));
        Assert.Equal(originalPart, await File.ReadAllBytesAsync(ingestPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(storedDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
            Assert.Equal(2, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        }

        await using (ApplicationDbContext retryDb = await _database.CreateContextAsync(ct))
        {
            IngestHarness retry = await CreateHarnessAsync(
                retryDb,
                library.Id,
                manga.Id,
                [part],
                ct
            );
            await retry.Processor.ProcessAsync(retry.Library, ct);
        }

        using (ZipArchive archive = ZipFile.OpenRead(basePath))
        {
            Assert.Equal(
                ["0000.png", "0001.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(ingestPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await verify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_IngestRenameRuleChangesFileName_PublishFailsAfterBackup_RollsBackWithConsumedEvidenceAndLaterMergesWork(
        bool configureUpscaledLibraryRoot
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync(
            "Test Manga",
            ct,
            upscaledLibraryPath: configureUpscaledLibraryRoot ? _upscaledRoot : null
        );
        string storedDir = Path.Combine(_notUpscaledRoot, "Stored");
        string basePath = Path.Combine(storedDir, "Chapter 20.cbz");
        CreateCbz(basePath, "base.png");
        CreateCbz(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 21.cbz"), "later.png");
        byte[] originalBase = await File.ReadAllBytesAsync(basePath, ct);
        string ingestDir = Path.Combine(_ingestRoot, "Stored");
        string ingestPartPath = Path.Combine(ingestDir, "Chapter 20.2.cbz");
        WriteCbz(ingestPartPath, "part.png");
        byte[] originalPart = await File.ReadAllBytesAsync(ingestPartPath, ct);

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            setup.Chapters.AddRange(
                new Chapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = Path.Combine("Stored", "Chapter 20.cbz"),
                    Manga = setupManga,
                    MangaId = setupManga.Id,
                },
                new Chapter
                {
                    FileName = "Chapter 21.cbz",
                    RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                    Manga = setupManga,
                    MangaId = setupManga.Id,
                }
            );
            setup.LibraryRenameRules.Add(
                new LibraryRenameRule
                {
                    LibraryId = library.Id,
                    Pattern = @"Chapter 20\.2",
                    Replacement = "Chapter 20.2 [Digital]",
                    PatternType = LibraryRenamePatternType.Regex,
                    TargetField = LibraryRenameTargetField.FileName,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        var failingFileSystem = Substitute.For<IFileSystem>();
        failingFileSystem
            .When(f => f.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
            {
                string source = call.ArgAt<string>(0);
                string destination = call.ArgAt<string>(1);
                if (
                    string.Equals(destination, basePath, StringComparison.Ordinal)
                    && source.Contains(".merge.", StringComparison.Ordinal)
                )
                {
                    throw new IOException("injected publish failure after backup");
                }

                File.Move(source, destination, call.ArgAt<bool>(2));
            });

        FoundChapter part = new(
            "Chapter 20.2.cbz",
            Path.Combine("Stored", "Chapter 20.2.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2")
        );
        var renaming = new LibraryRenamingService(NullLogger<LibraryRenamingService>.Instance);
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            IngestHarness harness = await CreateHarnessAsync(
                db,
                library.Id,
                manga.Id,
                [part],
                ct,
                renamingOverride: renaming,
                fileSystemOverride: failingFileSystem
            );
            await harness.Processor.ProcessAsync(harness.Library, ct);
        }

        Assert.Equal(originalBase, await File.ReadAllBytesAsync(basePath, ct));
        Assert.Equal(originalPart, await File.ReadAllBytesAsync(ingestPartPath, ct));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(storedDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
            Assert.Equal(2, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        }

        await using (ApplicationDbContext retryDb = await _database.CreateContextAsync(ct))
        {
            IngestHarness retry = await CreateHarnessAsync(
                retryDb,
                library.Id,
                manga.Id,
                [part],
                ct,
                renamingOverride: renaming
            );
            await retry.Processor.ProcessAsync(retry.Library, ct);
        }

        using (ZipArchive archive = ZipFile.OpenRead(basePath))
        {
            Assert.Equal(
                ["0000.png", "0001.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(ingestPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await verify
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
            Assert.Equal("Chapter 20.2 [Digital].cbz", info.OriginalParts[1].FileName);
            Assert.Equal(
                Path.Combine("Stored", "Chapter 20.2 [Digital].cbz"),
                info.OriginalParts[1].OriginalRelativePath
            );
        }

        string laterPartPath = Path.Combine(ingestDir, "Chapter 20.3.cbz");
        WriteCbz(laterPartPath, "part3.png");
        FoundChapter laterPart = new(
            "Chapter 20.3.cbz",
            Path.Combine("Stored", "Chapter 20.3.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Manga", "Chapter 20.3", "20.3")
        );
        await using (ApplicationDbContext laterDb = await _database.CreateContextAsync(ct))
        {
            IngestHarness later = await CreateHarnessAsync(
                laterDb,
                library.Id,
                manga.Id,
                [laterPart],
                ct,
                renamingOverride: renaming
            );
            await later.Processor.ProcessAsync(later.Library, ct);
        }

        using (ZipArchive archive = ZipFile.OpenRead(basePath))
        {
            Assert.Equal(
                ["0000.png", "0001.png", "0002.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(laterPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using (ApplicationDbContext final = await _database.CreateContextAsync(ct))
        {
            MergedChapterInfo info = await final
                .MergedChapterInfos.Include(m => m.Chapter)
                .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
            Assert.Equal(["20", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPublishMetadataWriteFails_LeavesNoTargetJournalOrTempAndPreservesParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");

        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(Task.FromException(new IOException("injected metadata failure")));

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
                Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            ],
            ct,
            metadataOverride: metadata
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(seriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenStagedPageSetChanges_RefusesBeforePublishAndPreservesParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");

        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(callInfo =>
            {
                string staging = callInfo.ArgAt<string>(0);
                using ZipArchive archive = ZipFile.Open(staging, ZipArchiveMode.Update);
                using Stream stream = archive.CreateEntry("unexpected.png").Open();
                stream.Write(Encoding.UTF8.GetBytes("unexpected"));
                return Task.CompletedTask;
            });

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
                Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            ],
            ct,
            metadataOverride: metadata
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(seriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenSaveChangesFails_RollsBackAndRetrySucceedsOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");
        FoundChapter[] found =
        [
            Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
            Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
        ];

        await using (var failingDb = new ThrowingSaveContext(_database.CreateOptions()))
        {
            IngestHarness harness = await CreateHarnessAsync(
                failingDb,
                library.Id,
                manga.Id,
                found,
                ct
            );
            await Assert.ThrowsAsync<IOException>(() =>
                harness.Processor.ProcessAsync(harness.Library, ct)
            );
        }

        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(seriesDir);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(1, await verify.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
            Assert.False(
                await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
            );
        }

        await using ApplicationDbContext retryDb = await _database.CreateContextAsync(ct);
        IngestHarness retry = await CreateHarnessAsync(retryDb, library.Id, manga.Id, found, ct);
        await retry.Processor.ProcessAsync(retry.Library, ct);

        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using ApplicationDbContext verifyRetry = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verifyRetry
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["1.1", "1.2"], info.OriginalParts.Select(p => p.ChapterNumber));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_OutOfOrderPart_RebuildsExistingMergedInNumericOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        byte[] oldFirstPage = ReadEntryBytes(mergedPath, "0001.png");
        byte[] oldSecondPage = ReadEntryBytes(mergedPath, "0002.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        CreateCbz(Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz"), "mid.png");

        int targetId;
        int laterId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            var target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            var later = new Chapter
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            setup.Chapters.AddRange(target, later);
            await setup.SaveChangesAsync(ct);
            targetId = target.Id;
            laterId = later.Id;
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = targetId,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.3.cbz",
                            ChapterNumber = "20.3",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.3", "20.3"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 20.2.cbz", "20.2")],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.png", "0001.png", "0002.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.Equal(oldFirstPage, ReadEntryBytes(mergedPath, "0000.png"));
        Assert.Equal(oldSecondPage, ReadEntryBytes(mergedPath, "0002.png"));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz")));
        AssertNoTempOrBackupFiles(seriesDir);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.ChapterId == targetId, ct);
        Assert.Equal(["20.1", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 0), (1, 1), (2, 2)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
        Assert.Equal(
            [targetId, laterId],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .OrderBy(c => c.Id)
                .Select(c => c.Id)
                .ToListAsync(ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_BaseChapterArrivesInPlace_RebuildsExistingMergedWithoutDuplicatePages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        CreateCbz(Path.Combine(ingestSeriesDir, "Chapter 20.cbz"), "base.png");
        byte[] basePage = ReadEntryBytes(
            Path.Combine(ingestSeriesDir, "Chapter 20.cbz"),
            "base.png"
        );

        int targetId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            var target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            var later = new Chapter
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            setup.Chapters.AddRange(target, later);
            await setup.SaveChangesAsync(ct);
            targetId = target.Id;
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = targetId,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 20.cbz", "20")],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.png", "0001.png", "0002.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.Equal(basePage, ReadEntryBytes(mergedPath, "0000.png"));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.cbz")));
        AssertNoTempOrBackupFiles(seriesDir);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.ChapterId == targetId, ct);
        Assert.Equal(["20", "20.1", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 0), (1, 1), (2, 2)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_MalformedExistingMergedRow_IsReportedAndExistingMergedFileNotDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        CreateCbz(mergedPath, "0001.png", "0002.png");
        byte[] originalMergedBytes = await File.ReadAllBytesAsync(mergedPath, ct);
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz"), "p3.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            var target = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            var later = new Chapter
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            setup.Chapters.AddRange(target, later);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = target.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png", "extra.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 20.3.cbz", "20.3")],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.Equal(originalMergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz")));
        AssertNoTempOrBackupFiles(seriesDir);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["20.1", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_PrimaryAndAlternateTitleGroups_MergeTogetherIntoCanonicalTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Primary", ct);
        await SeedAlternativeTitleAsync(manga, "Alternate", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 2.cbz", "2", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Primary");
        CreateCbz(Path.Combine(seriesDir, "Chapter 2.cbz"), "later.png");
        string ingestRoot = _ingestRoot;
        WriteCbz(Path.Combine(ingestRoot, "Alternate", "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestRoot, "Primary", "Chapter 1.2.cbz"), "02.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Alternate", "Chapter 1.1.cbz", "1.1"),
                Part("Primary", "Chapter 1.2.cbz", "1.2"),
            ],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 1.cbz");
        Assert.True(File.Exists(mergedPath));
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.png", "0001.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(Path.Combine(ingestRoot, "Alternate", "Chapter 1.1.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestRoot, "Primary", "Chapter 1.2.cbz")));
        Assert.False(Directory.Exists(Path.Combine(_notUpscaledRoot, "Alternate")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(Path.Combine("Primary", "Chapter 1.cbz"), info.Chapter.RelativePath);
        Assert.Equal(["1.1", "1.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [
                Path.Combine("Alternate", "Chapter 1.1.cbz"),
                Path.Combine("Primary", "Chapter 1.2.cbz"),
            ],
            info.OriginalParts.Select(p => p.OriginalRelativePath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_RenameRuleBeforeGrouping_MergesIntoCanonicalPrimaryTitleTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Primary", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 2.cbz", "2", ct);
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            setup.LibraryRenameRules.Add(
                new LibraryRenameRule
                {
                    LibraryId = library.Id,
                    Pattern = "Wrong",
                    Replacement = "Primary",
                    PatternType = LibraryRenamePatternType.Contains,
                    TargetField = LibraryRenameTargetField.SeriesTitle,
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Primary");
        CreateCbz(Path.Combine(seriesDir, "Chapter 2.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Wrong");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Wrong", "Chapter 1.1.cbz", "1.1"), Part("Wrong", "Chapter 1.2.cbz", "1.2")],
            ct,
            renamingOverride: new LibraryRenamingService(
                NullLogger<LibraryRenamingService>.Instance
            )
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 1.cbz");
        Assert.True(File.Exists(mergedPath));
        Assert.False(Directory.Exists(Path.Combine(_notUpscaledRoot, "Wrong")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(Path.Combine("Primary", "Chapter 1.cbz"), info.Chapter.RelativePath);
        Assert.Equal(["1.1", "1.2"], info.OriginalParts.Select(p => p.ChapterNumber));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_PendingUncommittedJournal_IsRolledBackBeforePlanningThenMergeSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string mergedPath = Path.Combine(seriesDir, "Chapter 1.cbz");
        byte[] staleTargetBytes = Encoding.UTF8.GetBytes("stale published target");
        await File.WriteAllBytesAsync(mergedPath, staleTargetBytes, ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");

        string operationId = "pendingrollback" + Guid.NewGuid().ToString("N");
        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, operationId);
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                LibraryRoot = _notUpscaledRoot,
                AdditionalRoots = [_ingestRoot],
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 1.cbz"),
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(staleTargetBytes),
                ExpectedPageCount = 2,
                ExpectedPageNames = ["0000.png", "0001.png"],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"),
                        RelativePath = Path.Combine("Test Manga", "Chapter 1.1.cbz"),
                        ContentHash = await ContentHash.ComputeSha256HexAsync(
                            Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"),
                            ct
                        ),
                        Role = "OriginalPart",
                    },
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"),
                        RelativePath = Path.Combine("Test Manga", "Chapter 1.2.cbz"),
                        ContentHash = await ContentHash.ComputeSha256HexAsync(
                            Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"),
                            ct
                        ),
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.Published,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
                Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            ],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.True(File.Exists(mergedPath));
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0000.png", "0001.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(seriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["1.1", "1.2"], info.OriginalParts.Select(p => p.ChapterNumber));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_PendingCommittedJournal_IsRecoveredAndDeletesLeftoverIngestInput()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string mergedPath = Path.Combine(seriesDir, "Chapter 1.cbz");
        CreateCbz(mergedPath, "0000.png", "0001.png");
        byte[] mergedBytes = await File.ReadAllBytesAsync(mergedPath, ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png");
        string leftoverPath = Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz");
        byte[] leftoverBytes = await File.ReadAllBytesAsync(leftoverPath, ct);

        string operationId = "pendingcommit" + Guid.NewGuid().ToString("N");
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            var target = new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 1.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            setup.Chapters.Add(target);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = target.Id,
                    MergedChapterNumber = "1",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 1.1.cbz",
                            ChapterNumber = "1.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 1.1", "1.1"),
                            OriginalRelativePath = Path.Combine("Test Manga", "Chapter 1.1.cbz"),
                            PageNames = ["0000.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OperationId = operationId,
                            ContentHash = ContentHash.ComputeSha256Hex(leftoverBytes),
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 1.2.cbz",
                            ChapterNumber = "1.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 1.2", "1.2"),
                            OriginalRelativePath = Path.Combine("Test Manga", "Chapter 1.2.cbz"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OperationId = operationId,
                            ContentHash = "otherhash",
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string journalPath = ChapterMergeJournal.GetJournalPath(mergedPath, operationId);
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = operationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = library.Id,
                MangaId = manga.Id,
                LibraryRoot = _notUpscaledRoot,
                AdditionalRoots = [_ingestRoot],
                TargetFullPath = mergedPath,
                TargetRelativePath = Path.Combine("Test Manga", "Chapter 1.cbz"),
                TargetPreExisted = false,
                TargetPostHash = ContentHash.ComputeSha256Hex(mergedBytes),
                ExpectedPageCount = 2,
                ExpectedPageNames = ["0000.png", "0001.png"],
                ConsumedFiles =
                [
                    new ChapterMergeJournalConsumedFile
                    {
                        FullPath = leftoverPath,
                        RelativePath = Path.Combine("Test Manga", "Chapter 1.1.cbz"),
                        ContentHash = ContentHash.ComputeSha256Hex(leftoverBytes),
                        Role = "OriginalPart",
                    },
                ],
                Phase = ChapterMergeJournalPhase.DbCommitted,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 1.1.cbz", "1.1")],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.Equal(mergedBytes, await File.ReadAllBytesAsync(mergedPath, ct));
        Assert.False(File.Exists(leftoverPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(seriesDir);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WaitsForHeldLibraryMutationGateWithoutDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
                Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            ],
            ct
        );

        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [_notUpscaledRoot],
            ct
        );
        Task processTask;
        try
        {
            processTask = harness.Processor.ProcessAsync(harness.Library, ct);
            await Task.Delay(150, ct);
            Assert.False(processTask.IsCompleted);
            Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        }
        finally
        {
            held.Dispose();
        }

        await processTask.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_BaseStoredRowPlusIngestPart_MergesInPlaceAtStoredPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string storedDir = Path.Combine(_notUpscaledRoot, "Stored");
        Directory.CreateDirectory(storedDir);
        string basePath = Path.Combine(storedDir, "Chapter 20.cbz");
        CreateCbz(basePath, "base.png");
        string laterDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(laterDir);
        CreateCbz(Path.Combine(laterDir, "Chapter 21.cbz"), "later.png");
        string ingestStoredDir = Path.Combine(_ingestRoot, "Stored");
        WriteCbz(Path.Combine(ingestStoredDir, "Chapter 20.2.cbz"), "part.png");

        int baseRowId;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            var baseRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Stored", "Chapter 20.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            var laterRow = new Chapter
            {
                FileName = "Chapter 21.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 21.cbz"),
                Manga = setupManga,
                MangaId = setupManga.Id,
            };
            setup.Chapters.AddRange(baseRow, laterRow);
            await setup.SaveChangesAsync(ct);
            baseRowId = baseRow.Id;
        }

        FoundChapter part = new(
            "Chapter 20.2.cbz",
            Path.Combine("Stored", "Chapter 20.2.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2")
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, [part], ct);
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.True(File.Exists(basePath));
        using (ZipArchive archive = ZipFile.OpenRead(basePath))
        {
            Assert.Equal(
                ["0000.png", "0001.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(Path.Combine(ingestStoredDir, "Chapter 20.2.cbz")));
        AssertNoTempOrBackupFiles(storedDir);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter row = await verify.Chapters.SingleAsync(c => c.Id == baseRowId, ct);
        Assert.Equal("Chapter 20.cbz", row.FileName);
        Assert.Equal(Path.Combine("Stored", "Chapter 20.cbz"), row.RelativePath);
        MergedChapterInfo info = await verify.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == baseRowId,
            ct
        );
        Assert.Equal(["20", "20.2"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Equal(
            [(0, 0), (1, 1)],
            info.OriginalParts.Select(p => (p.StartPageIndex, p.EndPageIndex))
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenSourceArchiveIsInvalid_ReportsConflictAndPreservesAllParts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        CreateCbz(Path.Combine(seriesDir, "Chapter 21.cbz"), "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        Directory.CreateDirectory(ingestSeriesDir);
        await File.WriteAllTextAsync(
            Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz"),
            "not a zip archive",
            ct
        );
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 1.1.cbz", "1.1"),
                Part("Test Manga", "Chapter 1.2.cbz", "1.2"),
            ],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeIngestedChapterParts_WhenCandidateIsStructurallyInvalid_RefusesBeforeJournalAndBoundsProbes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        string nonCandidatePath = Path.Combine(seriesDir, "Chapter 21.cbz");
        WriteCbz(nonCandidatePath, "later.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        string part1Path = Path.Combine(ingestSeriesDir, "Chapter 20.1.cbz");
        string part2Path = Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz");
        string lonePartPath = Path.Combine(ingestSeriesDir, "Chapter 22.1.cbz");
        CreateStructurallyInvalidCbz(part1Path);
        WriteCbz(part2Path, "02.png");
        WriteCbz(lonePartPath, "22.png");
        byte[] part1Before = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2Path, ct);
        byte[] loneBefore = await File.ReadAllBytesAsync(lonePartPath, ct);
        string targetPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.GetFullPath(part1Path),
            Path.GetFullPath(part2Path),
            Path.GetFullPath(lonePartPath),
            Path.GetFullPath(targetPath),
        };

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, [], ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await db.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        var metrics = new ChapterMergeProbeMetrics();
        ChapterMergeIngestMergeResult result;
        using (ChapterMergeFileProbe.BeginMetricsScope(metrics))
        {
            result = await harness.Coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                [
                    new ChapterMergeIngestCandidate(
                        "Chapter 20.1.cbz",
                        Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                        part1Path,
                        "20.1",
                        new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 20.2.cbz",
                        Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                        part2Path,
                        "20.2",
                        new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 22.1.cbz",
                        Path.Combine("Test Manga", "Chapter 22.1.cbz"),
                        lonePartPath,
                        "22.1",
                        new ExtractedMetadata("Test Manga", "Chapter 22.1", "22.1")
                    ),
                ],
                [_ingestRoot],
                ct
            );
        }

        Assert.Empty(result.Merges);
        Assert.False(result.ExecutionAttempted);
        Assert.Contains(result.Conflicts, conflict => conflict.Kind == "source_problem");
        Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1Path, ct));
        Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2Path, ct));
        Assert.Equal(loneBefore, await File.ReadAllBytesAsync(lonePartPath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        var observedPaths = metrics
            .FullProbePaths.Concat(metrics.LightProbePaths)
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains(Path.GetFullPath(part1Path), observedPaths);
        Assert.Contains(Path.GetFullPath(part2Path), observedPaths);
        Assert.DoesNotContain(Path.GetFullPath(nonCandidatePath), observedPaths);
        Assert.DoesNotContain(Path.GetFullPath(lonePartPath), observedPaths);
        Assert.All(observedPaths, path => Assert.Contains(path, allowed));
        Assert.Equal(3, metrics.FullProbeCount);
        Assert.Equal(6, metrics.LightProbeCount);
        Assert.Equal(2, metrics.HashCount);
        Assert.Equal(2, metrics.StructuralValidationCount);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_OrphanLibraryTargetSameRelativePathAsIngestCandidate_IsRefusedAndPreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 21.cbz", "21", ct);
        string librarySeriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(librarySeriesDir);
        WriteCbz(Path.Combine(librarySeriesDir, "Chapter 21.cbz"), "later.png");
        string orphanPath = Path.Combine(librarySeriesDir, "Chapter 20.cbz");
        WriteCbz(orphanPath, "orphan.png");
        byte[] orphanBytes = await File.ReadAllBytesAsync(orphanPath, ct);

        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 20.cbz"), "base.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz"), "part.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 20.cbz", "20"),
                Part("Test Manga", "Chapter 20.2.cbz", "20.2"),
            ],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(orphanPath, ct));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.cbz")));
        Assert.True(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        AssertNoTempOrBackupFiles(librarySeriesDir);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(
            ["Chapter 21.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_IngestPartIntoLatestExistingMergedBase_ExtendsInsteadOfStandalone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        WriteCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz"), "0003.png");

        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            var mergedRow = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                MangaId = setupManga.Id,
                Manga = setupManga,
            };
            setup.Chapters.Add(mergedRow);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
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
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 20.3.cbz", "20.3")],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz")));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 20.3.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            ["Chapter 20.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.Chapter.MangaId == manga.Id, ct);
        Assert.Equal(["20.1", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_NewLatestPartGroup_IsNotMerged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 30.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 30.2.cbz"), "02.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [
                Part("Test Manga", "Chapter 30.1.cbz", "30.1"),
                Part("Test Manga", "Chapter 30.2.cbz", "30.2"),
            ],
            ct
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 30.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 30.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 30.2.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Equal(
            ["Chapter 30.1.cbz", "Chapter 30.2.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .OrderBy(c => c.FileName)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_FolderFormatIngestPart_IsConvertedAndPlacedNotDropped()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        string folderPath = Path.Combine(ingestSeriesDir, "Chapter 1.1");
        Directory.CreateDirectory(folderPath);
        byte[] imageHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];
        await File.WriteAllBytesAsync(Path.Combine(folderPath, "001.png"), imageHeader, ct);
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz"), "02.png");

        var folderChapter = new FoundChapter(
            "Chapter 1.1.cbz",
            Path.Combine("Test Manga", "Chapter 1.1"),
            ChapterStorageType.Folder,
            new ExtractedMetadata("Test Manga", "Chapter 1.1", "1.1")
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [folderChapter, Part("Test Manga", "Chapter 1.2.cbz", "1.2")],
            ct,
            cbzOverride: new CbzConverter(
                Substitute.For<IStringLocalizer<CbzConverter>>(),
                new GenericFileSystem(),
                NullLogger<CbzConverter>.Instance,
                new UpscalerJsonHandlingService(
                    NullLogger<UpscalerJsonHandlingService>.Instance,
                    new GenericFileSystem()
                )
            )
        );
        await harness.Processor.ProcessAsync(harness.Library, ct);

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 1.1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesDir, "Chapter 1.2.cbz")));
        Assert.False(File.Exists(Path.Combine(seriesDir, "Chapter 1.cbz")));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(
            ["Chapter 1.1.cbz", "Chapter 1.2.cbz"],
            await verify
                .Chapters.Where(c => c.MangaId == manga.Id)
                .OrderBy(c => c.FileName)
                .Select(c => c.FileName)
                .ToListAsync(ct)
        );
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(m => m.Chapter.MangaId == manga.Id, ct)
        );
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeIngestedChapterParts_OrphanTargetWithJournal_NeedsRecoveryAndPreservesTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 30.cbz", "30", ct);
        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        WriteCbz(Path.Combine(seriesDir, "Chapter 30.cbz"), "later.png");
        string orphanPath = Path.Combine(seriesDir, "Chapter 7.cbz");
        WriteCbz(orphanPath, "orphan.png");
        byte[] orphanBytes = await File.ReadAllBytesAsync(orphanPath, ct);

        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        string part71 = Path.Combine(ingestSeriesDir, "Chapter 7.1.cbz");
        string part72 = Path.Combine(ingestSeriesDir, "Chapter 7.2.cbz");
        WriteCbz(part71, "01.png");
        WriteCbz(part72, "02.png");
        var candidates = new List<ChapterMergeIngestCandidate>
        {
            new(
                "Chapter 7.1.cbz",
                Path.Combine("Test Manga", "Chapter 7.1.cbz"),
                part71,
                "7.1",
                new ExtractedMetadata("Test Manga", "Chapter 7.1", "7.1")
            ),
            new(
                "Chapter 7.2.cbz",
                Path.Combine("Test Manga", "Chapter 7.2.cbz"),
                part72,
                "7.2",
                new ExtractedMetadata("Test Manga", "Chapter 7.2", "7.2")
            ),
        };

        string journalPath = ChapterMergeJournal.GetJournalPath(orphanPath, "orphanjournal");
        await ChapterMergeJournal.WriteAsync(
            journalPath,
            new ChapterMergeJournalRecord
            {
                OperationId = "orphanjournal",
                Kind = ChapterMergeJournalKind.Merge,
                LibraryRoot = _notUpscaledRoot,
                TargetFullPath = orphanPath,
                TargetPreExisted = true,
                TargetPreHash = "0000000000000000000000000000000000000000000000000000000000000000",
                Phase = ChapterMergeJournalPhase.Prepared,
            },
            ct
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, [], ct);
        Library loadedLibrary = await db.Libraries.SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await db.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);

        ChapterMergeIngestMergeResult withJournal =
            await harness.Coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                candidates,
                [_ingestRoot],
                ct
            );

        Assert.Contains(withJournal.Conflicts, c => c.Kind == "orphan_target_journal");
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(orphanPath, ct));
        Assert.True(File.Exists(journalPath));
        Assert.True(File.Exists(part71));
        Assert.True(File.Exists(part72));

        ChapterMergeJournal.Delete(journalPath);
        ChapterMergeIngestMergeResult withoutJournal =
            await harness.Coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                candidates,
                [_ingestRoot],
                ct
            );

        Assert.Contains(withoutJournal.Conflicts, c => c.Kind == "orphan_target");
        Assert.DoesNotContain(withoutJournal.Conflicts, c => c.Kind == "orphan_target_journal");
        Assert.Equal(orphanBytes, await File.ReadAllBytesAsync(orphanPath, ct));
        Assert.True(File.Exists(part71));
        Assert.True(File.Exists(part72));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_MultipleSeries_FirstTriggersIngestMerge_SecondPlainSeriesStillPersists()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga seriesA;
        Manga seriesB;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            library = new Library
            {
                Name = "Merge Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
                UpscaleOnIngest = false,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
                IngestPaths = [new LibraryIngestPath { Path = _ingestRoot, SortOrder = 0 }],
            };
            seriesA = new Manga
            {
                PrimaryTitle = "Series A",
                Library = library,
                MergeChapterParts = true,
            };
            seriesB = new Manga
            {
                PrimaryTitle = "Series B",
                Library = library,
                MergeChapterParts = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.AddRange(seriesA, seriesB);
            await setup.SaveChangesAsync(ct);
        }

        string ingestSeriesA = Path.Combine(_ingestRoot, "Series A");
        string ingestSeriesB = Path.Combine(_ingestRoot, "Series B");
        WriteCbz(Path.Combine(ingestSeriesA, "Chapter 1.1.cbz"), "01.png");
        WriteCbz(Path.Combine(ingestSeriesA, "Chapter 1.2.cbz"), "02.png");
        WriteCbz(Path.Combine(ingestSeriesA, "Chapter 2.cbz"), "03.png");
        WriteCbz(Path.Combine(ingestSeriesB, "Chapter 1.cbz"), "b1.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            seriesA.Id,
            [
                Part("Series A", "Chapter 1.1.cbz", "1.1"),
                Part("Series A", "Chapter 1.2.cbz", "1.2"),
                Part("Series A", "Chapter 2.cbz", "2"),
                Part("Series B", "Chapter 1.cbz", "1"),
            ],
            ct,
            mangaByTitle: new Dictionary<string, Manga>
            {
                ["Series A"] = seriesA,
                ["Series B"] = seriesB,
            }
        );

        await harness.Processor.ProcessAsync(harness.Library, ct);

        string seriesADir = Path.Combine(_notUpscaledRoot, "Series A");
        string seriesBDir = Path.Combine(_notUpscaledRoot, "Series B");
        Assert.True(File.Exists(Path.Combine(seriesADir, "Chapter 1.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesADir, "Chapter 2.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesA, "Chapter 1.1.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesA, "Chapter 1.2.cbz")));
        Assert.True(File.Exists(Path.Combine(seriesBDir, "Chapter 1.cbz")));
        Assert.False(File.Exists(Path.Combine(ingestSeriesB, "Chapter 1.cbz")));

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.Equal(
                ["Chapter 1.cbz", "Chapter 2.cbz"],
                await verify
                    .Chapters.Where(c => c.MangaId == seriesA.Id)
                    .OrderBy(c => c.FileName)
                    .Select(c => c.FileName)
                    .ToListAsync(ct)
            );
            Assert.Equal(
                ["Chapter 1.cbz"],
                await verify
                    .Chapters.Where(c => c.MangaId == seriesB.Id)
                    .Select(c => c.FileName)
                    .ToListAsync(ct)
            );
            Assert.Equal(3, await verify.Chapters.CountAsync(ct));
        }

        await using ApplicationDbContext rerunDb = await _database.CreateContextAsync(ct);
        IngestHarness rerun = await CreateHarnessAsync(
            rerunDb,
            library.Id,
            seriesA.Id,
            [],
            ct,
            mangaByTitle: new Dictionary<string, Manga>
            {
                ["Series A"] = seriesA,
                ["Series B"] = seriesB,
            }
        );
        await rerun.Processor.ProcessAsync(rerun.Library, ct);
        await using ApplicationDbContext verifyRerun = await _database.CreateContextAsync(ct);
        Assert.Equal(3, await verifyRerun.Chapters.CountAsync(ct));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 1)]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 0)]
    public async Task ProcessAsync_IngestedPartIntoUpscaledMerged_LeavesExactlyOneFullUpscaleTaskOrHonorsShouldUpscale(
        bool upscaleOnIngest,
        bool shouldUpscale,
        int expectedTasks
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter merged;
        Chapter part1Row;
        Chapter part2Row;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = upscaleOnIngest,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.None,
                IngestPaths = [new LibraryIngestPath { Path = _ingestRoot, SortOrder = 0 }],
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = shouldUpscale,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            merged = new Chapter
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            part1Row = new Chapter
            {
                FileName = "Chapter 20.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            part2Row = new Chapter
            {
                FileName = "Chapter 20.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            setup.Chapters.AddRange(merged, part1Row, part2Row);
            await setup.SaveChangesAsync(ct);
            setup.PersistedTasks.AddRange(
                new PersistedTask { Data = new UpscaleTask(part1Row, profile), Order = 1 },
                new PersistedTask { Data = new UpscaleTask(part2Row, profile), Order = 2 }
            );
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OriginalChapterId = part1Row.Id,
                            OriginalRelativePath = part1Row.RelativePath,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OriginalChapterId = part2Row.Id,
                            OriginalRelativePath = part2Row.RelativePath,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        WriteCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz"), "0003.png");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 20.3.cbz", "20.3")],
            ct,
            wireProductionUpscalePipeline: true
        );

        await harness.Processor.ProcessAsync(harness.Library, ct);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.False(target.IsUpscaled);
        Assert.Null(target.UpscalerProfileId);
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz")));
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        Assert.True(File.Exists(mergedPath));
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        MergedChapterInfo info = await verify
            .MergedChapterInfos.Include(m => m.Chapter)
            .SingleAsync(m => m.ChapterId == target.Id, ct);
        Assert.Equal(["20.1", "20.2", "20.3"], info.OriginalParts.Select(p => p.ChapterNumber));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));

        List<PersistedTask> tasks = await verify
            .PersistedTasks.Where(t => t.Status == PersistedTaskStatus.Pending)
            .ToListAsync(ct);
        List<PersistedTask> targetTasks = tasks
            .Where(t => t.Data is UpscaleTask upscale && upscale.ChapterId == target.Id)
            .ToList();
        Assert.Equal(expectedTasks, targetTasks.Count);
        Assert.Equal(expectedTasks, tasks.Count);
        Assert.DoesNotContain(tasks, task =>
            task.Data is UpscaleTask upscale
            && (upscale.ChapterId == part1Row.Id || upscale.ChapterId == part2Row.Id)
        );
        Assert.False(
            await verify.Chapters.AnyAsync(c => c.Id == part1Row.Id || c.Id == part2Row.Id, ct)
        );
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(true, 1, 0)]
    [InlineData(false, 0, 1)]
    public async Task ProcessAsync_IngestedPartIntoUpscaledMerged_WithStripDetection_SchedulesExactlyOneTask(
        bool plausible,
        int expectedDetectionTasks,
        int expectedUpscaleTasks
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter part1Row;
        Chapter part2Row;
        await using (ApplicationDbContext setup = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = _upscaledRoot,
                UpscalerProfile = profile,
                UpscaleOnIngest = false,
                MergeChapterParts = true,
                StripDetectionMode = StripDetectionMode.DetectAndApply,
                IngestPaths = [new LibraryIngestPath { Path = _ingestRoot, SortOrder = 0 }],
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
                ShouldUpscale = true,
            };
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            Chapter merged = new()
            {
                FileName = "Chapter 20.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            part1Row = new Chapter
            {
                FileName = "Chapter 20.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.1.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            part2Row = new Chapter
            {
                FileName = "Chapter 20.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 20.2.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            setup.Chapters.AddRange(merged, part1Row, part2Row);
            await setup.SaveChangesAsync(ct);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = merged.Id,
                    MergedChapterNumber = "20",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.1.cbz",
                            ChapterNumber = "20.1",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.1", "20.1"),
                            PageNames = ["0001.png"],
                            StartPageIndex = 0,
                            EndPageIndex = 0,
                            OriginalChapterId = part1Row.Id,
                            OriginalRelativePath = part1Row.RelativePath,
                        },
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 20.2.cbz",
                            ChapterNumber = "20.2",
                            Metadata = new ExtractedMetadata("Test Manga", "Chapter 20.2", "20.2"),
                            PageNames = ["0002.png"],
                            StartPageIndex = 1,
                            EndPageIndex = 1,
                            OriginalChapterId = part2Row.Id,
                            OriginalRelativePath = part2Row.RelativePath,
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(ct);
        }

        string seriesDir = Path.Combine(_notUpscaledRoot, "Test Manga");
        Directory.CreateDirectory(seriesDir);
        WriteCbz(Path.Combine(seriesDir, "Chapter 20.cbz"), "0001.png", "0002.png");
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        WriteCbz(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz"), "0003.png");

        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(
            db,
            library.Id,
            manga.Id,
            [Part("Test Manga", "Chapter 20.3.cbz", "20.3")],
            ct,
            wireProductionUpscalePipeline: true,
            splitCoordinatorOverride: splitCoordinator
        );
        var detectionCalls = new List<int>();
        splitCoordinator
            .EnqueueDetectionIfPlausibleAsync(
                Arg.Any<int>(),
                Arg.Any<ApplicationDbContext?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async callInfo =>
            {
                int chapterId = callInfo.ArgAt<int>(0);
                detectionCalls.Add(chapterId);
                if (plausible)
                {
                    await harness.TaskQueue.EnqueueAsync(
                        new DetectSplitCandidatesTask(
                            chapterId,
                            SplitDetectionService.CURRENT_DETECTOR_VERSION
                        )
                    );
                }

                return plausible;
            });

        await harness.Processor.ProcessAsync(harness.Library, ct);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter target = await verify.Chapters.SingleAsync(
            c => c.MangaId == manga.Id && c.FileName == "Chapter 20.cbz",
            ct
        );
        Assert.False(target.IsUpscaled);
        Assert.Equal(new[] { target.Id }, detectionCalls);
        List<PersistedTask> tasks = await verify
            .PersistedTasks.Where(t => t.Status == PersistedTaskStatus.Pending)
            .ToListAsync(ct);
        Assert.Equal(
            expectedDetectionTasks,
            tasks.Count(t =>
                t.Data is DetectSplitCandidatesTask detection && detection.ChapterId == target.Id
            )
        );
        List<PersistedTask> upscaleTasks = tasks
            .Where(t => t.Data is UpscaleTask upscale && upscale.ChapterId == target.Id)
            .ToList();
        Assert.Equal(expectedUpscaleTasks, upscaleTasks.Count);
        Assert.Equal(expectedDetectionTasks + expectedUpscaleTasks, tasks.Count);
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
        Assert.False(File.Exists(Path.Combine(ingestSeriesDir, "Chapter 20.3.cbz")));
        string mergedPath = Path.Combine(seriesDir, "Chapter 20.cbz");
        using (ZipArchive archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png", "0003.png"],
                archive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.Ordinal)
            );
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeIngestedChapterParts_WhenAnotherWriterHoldsIngestSourceGate_MergeWaitsForSourceGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga) = await SeedLibraryAsync("Test Manga", ct);
        await SeedExistingChapterAsync(library, manga, "Chapter 2.cbz", "2", ct);
        string ingestSeriesDir = Path.Combine(_ingestRoot, "Test Manga");
        string part1Path = Path.Combine(ingestSeriesDir, "Chapter 1.1.cbz");
        string part2Path = Path.Combine(ingestSeriesDir, "Chapter 1.2.cbz");
        WriteCbz(part1Path, "01.png");
        WriteCbz(part2Path, "02.png");
        byte[] part1Before = await File.ReadAllBytesAsync(part1Path, ct);
        byte[] part2Before = await File.ReadAllBytesAsync(part2Path, ct);
        string targetPath = Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 1.cbz");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        IngestHarness harness = await CreateHarnessAsync(db, library.Id, manga.Id, [], ct);
        Library loadedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        Manga loadedManga = await db.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);

        IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync([part1Path], ct);
        Task<ChapterMergeIngestMergeResult> mergeTask;
        try
        {
            mergeTask = harness.Coordinator.MergeIngestedChapterPartsAsync(
                loadedLibrary,
                loadedManga,
                [
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.1.cbz",
                        Path.Combine("Test Manga", "Chapter 1.1.cbz"),
                        part1Path,
                        "1.1",
                        new ExtractedMetadata("Test Manga", "Chapter 1.1", "1.1")
                    ),
                    new ChapterMergeIngestCandidate(
                        "Chapter 1.2.cbz",
                        Path.Combine("Test Manga", "Chapter 1.2.cbz"),
                        part2Path,
                        "1.2",
                        new ExtractedMetadata("Test Manga", "Chapter 1.2", "1.2")
                    ),
                ],
                [_ingestRoot],
                ct
            );
            await ChapterArchiveWriteGate
                .WaitForReferencesAtLeastAsync([part1Path], expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(mergeTask.IsCompleted);
            Assert.False(File.Exists(targetPath));
            Assert.Equal(part1Before, await File.ReadAllBytesAsync(part1Path, ct));
            Assert.Equal(part2Before, await File.ReadAllBytesAsync(part2Path, ct));
        }
        finally
        {
            held.Dispose();
        }

        ChapterMergeIngestMergeResult result = await mergeTask.WaitAsync(
            TimeSpan.FromSeconds(30),
            ct
        );
        Assert.NotEmpty(result.Merges);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(part1Path));
        Assert.False(File.Exists(part2Path));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_root));
    }

    private async Task<(Library Library, Manga Manga)> SeedLibraryAsync(
        string title,
        CancellationToken ct,
        string? ingestRoot = null,
        string? upscaledLibraryPath = null
    )
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
        var library = new Library
        {
            Name = "Merge Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = upscaledLibraryPath,
            UpscaleOnIngest = false,
            MergeChapterParts = true,
            StripDetectionMode = StripDetectionMode.None,
            IngestPaths =
            [
                new LibraryIngestPath { Path = ingestRoot ?? _ingestRoot, SortOrder = 0 },
            ],
        };
        var manga = new Manga
        {
            PrimaryTitle = title,
            Library = library,
            MergeChapterParts = true,
        };
        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        await setup.SaveChangesAsync(ct);
        return (library, manga);
    }

    private async Task SeedFilenameChangingRenameRuleAsync(int libraryId, CancellationToken ct)
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
        setup.LibraryRenameRules.Add(
            new LibraryRenameRule
            {
                LibraryId = libraryId,
                Pattern = @"Chapter 1\.2",
                Replacement = "Chapter 1.2 [Digital]",
                PatternType = LibraryRenamePatternType.Regex,
                TargetField = LibraryRenameTargetField.FileName,
            }
        );
        await setup.SaveChangesAsync(ct);
    }

    private async Task SeedExistingChapterAsync(
        Library library,
        Manga manga,
        string fileName,
        string chapterNumber,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
        Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        setup.Chapters.Add(
            new Chapter
            {
                FileName = fileName,
                RelativePath = Path.Combine(setupManga.PrimaryTitle ?? "Test Manga", fileName),
                Manga = setupManga,
                MangaId = setupManga.Id,
            }
        );
        await setup.SaveChangesAsync(ct);
    }

    private async Task SeedAlternativeTitleAsync(Manga manga, string title, CancellationToken ct)
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(ct);
        Manga setupManga = await setup.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
        setup.MangaAlternativeTitles.Add(
            new MangaAlternativeTitle
            {
                Manga = setupManga,
                MangaId = setupManga.Id,
                Title = title,
            }
        );
        await setup.SaveChangesAsync(ct);
    }

    private static byte[] ReadEntryBytes(string archivePath, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        ZipArchiveEntry entry = archive.GetEntry(entryName)
            ?? throw new InvalidOperationException($"entry '{entryName}' not found");
        using Stream stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private async Task<IngestHarness> CreateHarnessAsync(
        ApplicationDbContext db,
        int libraryId,
        int mangaId,
        FoundChapter[] found,
        CancellationToken ct,
        IMetadataHandlingService? metadataOverride = null,
        ILibraryRenamingService? renamingOverride = null,
        ICbzConverter? cbzOverride = null,
        bool wireProductionUpscalePipeline = false,
        IReadOnlyDictionary<string, Manga>? mangaByTitle = null,
        ISplitProcessingCoordinator? splitCoordinatorOverride = null,
        IFileSystem? fileSystemOverride = null,
        ILogger<IngestProcessor>? processorLogger = null
    )
    {
        Library library = await db
            .Libraries.Include(l => l.IngestPaths)
            .Include(l => l.FilterRules)
            .Include(l => l.RenameRules)
            .Include(l => l.FilteredImages)
            .Include(l => l.UpscalerProfile)
            .SingleAsync(l => l.Id == libraryId, ct);
        Manga manga = await db.MangaSeries.SingleAsync(m => m.Id == mangaId, ct);

        var metadata = metadataOverride
            ?? new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            );
        var fileSystem = fileSystemOverride ?? new GenericFileSystem();
        var merger = new ChapterPartMerger(
            metadata,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            NullLogger<ChapterPartMerger>.Instance
        );

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddScoped<IQueueCleanup, QueueCleanup>();
        ServiceProvider provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var taskQueue = new TaskQueue(scopeFactory, Substitute.For<ILogger<TaskQueue>>());
        var upscaleProcessor = new UpscaleTaskProcessor(
            taskQueue,
            scopeFactory,
            Options.Create(new UpscalerConfig { RemoteOnly = true }),
            Substitute.For<ILogger<UpscaleTaskProcessor>>(),
            Substitute.For<ITaskPersistenceService>(),
            new PreprocessedInputCache(),
            Substitute.For<IQuietHoursGate>()
        );
        var distributedProcessor = Substitute.For<DistributedUpscaleTaskProcessor>(
            taskQueue,
            scopeFactory,
            Options.Create(new UpscalerConfig { RemoteOnly = true }),
            Substitute.For<ILogger<DistributedUpscaleTaskProcessor>>(),
            Substitute.For<ITaskPersistenceService>()
        );
        var upscaleManager = wireProductionUpscalePipeline
            ? CreateRealUpscaleTaskManager(db, taskQueue, splitCoordinatorOverride)
            : Substitute.For<IChapterMergeUpscaleTaskManager>();
        ISplitProcessingCoordinator coordinatorSplitCoordinator = splitCoordinatorOverride
            ?? Substitute.For<ISplitProcessingCoordinator>();
        IChapterMergePostCommitRecoveryService? sharedPostCommitRecovery =
            wireProductionUpscalePipeline
                ? new ChapterMergePostCommitRecoveryService(
                    db,
                    upscaleManager,
                    taskQueue,
                    Substitute.For<IUpscalerJsonHandlingService>()
                )
                : null;
        var coordinator = new ChapterMergeCoordinator(
            db,
            merger,
            upscaleManager,
            wireProductionUpscalePipeline ? taskQueue : Substitute.For<ITaskQueue>(),
            metadata,
            fileSystem,
            coordinatorSplitCoordinator,
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            NullLogger<ChapterMergeCoordinator>.Instance,
            sharedPostCommitRecovery
        );

        var recognition = Substitute.For<IChapterInIngestRecognitionService>();
        recognition
            .FindAllChaptersAt(
                library.IngestPaths[0].Path,
                library.FilterRules,
                Arg.Any<CancellationToken>()
            )
            .Returns(found.ToAsyncEnumerable());
        var renaming = Substitute.For<ILibraryRenamingService>();
        if (renamingOverride is null)
        {
            renaming
                .ApplyRenameRules(Arg.Any<FoundChapter>(), library.RenameRules)
                .Returns(ci => (FoundChapter)ci[0]!);
        }
        else
        {
            renaming
                .ApplyRenameRules(
                    Arg.Any<FoundChapter>(),
                    Arg.Any<IReadOnlyList<LibraryRenameRule>>()
                )
                .Returns(ci =>
                    renamingOverride.ApplyRenameRules(
                        (FoundChapter)ci[0]!,
                        (IReadOnlyList<LibraryRenameRule>)ci[1]!
                    )
                );
        }
        ICbzConverter cbz = cbzOverride ?? Substitute.For<ICbzConverter>();
        if (cbzOverride is null)
        {
            cbz.ConvertToCbz(Arg.Any<FoundChapter>(), Arg.Any<string>())
                .Returns(ci => (FoundChapter)ci[0]!);
            cbz.FixImageExtensionsInCbz(Arg.Any<string>()).Returns(false);
        }
        var processing = Substitute.For<IChapterProcessingService>();
        processing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        processing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                if (mangaByTitle is not null)
                {
                    string title = (string)ci[1]!;
                    if (mangaByTitle.TryGetValue(title, out Manga? mapped))
                    {
                        return Task.FromResult(mapped);
                    }
                }

                return Task.FromResult(manga);
            });
        var notifier = Substitute.For<IChapterChangedNotifier>();
        notifier.Notify(Arg.Any<Chapter>(), Arg.Any<bool>()).Returns(Task.CompletedTask);

        var processor = new IngestProcessor(
            db,
            recognition,
            renaming,
            cbz,
            processorLogger ?? NullLogger<IngestProcessor>.Instance,
            taskQueue,
            metadata,
            fileSystem,
            notifier,
            merger,
            coordinator,
            upscaleProcessor,
            distributedProcessor,
            Substitute.For<IImageFilterService>(),
            processing,
            splitCoordinatorOverride ?? Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<IngestProcessor>>()
        );

        return new IngestHarness(processor, library, coordinator, taskQueue);
    }

    private ChapterMergeUpscaleTaskManager CreateRealUpscaleTaskManager(
        ApplicationDbContext db,
        ITaskQueue taskQueue,
        ISplitProcessingCoordinator? splitCoordinatorOverride = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        using ServiceProvider provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var processorQueue = new TaskQueue(scopeFactory, NullLogger<TaskQueue>.Instance);
        ITaskPersistenceService persistence = Substitute.For<ITaskPersistenceService>();
        var upscaleProcessor = Substitute.For<UpscaleTaskProcessor>(
            processorQueue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<UpscaleTaskProcessor>.Instance,
            persistence,
            new PreprocessedInputCache(),
            Substitute.For<IQuietHoursGate>()
        );
        var standardProcessor = Substitute.For<StandardTaskProcessor>(
            processorQueue,
            scopeFactory,
            NullLogger<StandardTaskProcessor>.Instance,
            persistence
        );
        var distributedProcessor = Substitute.For<DistributedUpscaleTaskProcessor>(
            processorQueue,
            scopeFactory,
            Options.Create(new UpscalerConfig()),
            NullLogger<DistributedUpscaleTaskProcessor>.Instance,
            persistence
        );
        return new ChapterMergeUpscaleTaskManager(
            db,
            taskQueue,
            upscaleProcessor,
            distributedProcessor,
            standardProcessor,
            splitCoordinatorOverride ?? Substitute.For<ISplitProcessingCoordinator>(),
            NullLogger<ChapterMergeUpscaleTaskManager>.Instance
        );
    }

    private static FoundChapter Part(string series, string fileName, string number) =>
        new(
            fileName,
            Path.Combine(series, fileName),
            ChapterStorageType.Cbz,
            new ExtractedMetadata(series, $"Chapter {number}", number)
        );

    private static void CreateCbz(string path, params string[] pageNames) =>
        WriteCbz(path, pageNames);

    private static void WriteCbz(string path, params string[] pageNames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string pageName in pageNames)
        {
            using Stream stream = archive.CreateEntry(pageName).Open();
            stream.Write(MergeTestPageFixtures.FromText(pageName, $"page bytes for {pageName}"));
        }
    }

    private static void CreateStructurallyInvalidCbz(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using Stream stream = archive.CreateEntry("0001.png").Open();
        byte[] invalidImage = Encoding.UTF8.GetBytes("not a structurally valid image");
        stream.Write(invalidImage);
    }

    private static void AssertNoTempOrBackupFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        Assert.DoesNotContain(Directory.GetFiles(directory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
            || Path.GetFileName(path)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        );
    }

    private sealed record IngestHarness(
        IngestProcessor Processor,
        Library Library,
        ChapterMergeCoordinator Coordinator,
        ITaskQueue TaskQueue
    );

    private sealed class ThrowingSaveContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("simulated save failure");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _sync = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToList();
                }
            }
        }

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
            lock (_sync)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
