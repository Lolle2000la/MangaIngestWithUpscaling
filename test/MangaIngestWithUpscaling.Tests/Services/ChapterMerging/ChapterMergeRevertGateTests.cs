using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins that a revert holds the chapter gate across the whole read-restore-delete, so a merge
///     cannot append pages to the archive between the restore and the delete.
/// </summary>
public class ChapterMergeRevertGateTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly string _notUpscaledDir;
    private readonly string _upscaledDir;

    public ChapterMergeRevertGateTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        string root = Path.Combine(
            Path.GetTempPath(),
            "revert_gate_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        _notUpscaledDir = Path.Combine(root, "not-upscaled");
        _upscaledDir = Path.Combine(root, "upscaled");
        Directory.CreateDirectory(Path.Combine(_notUpscaledDir, "Test Manga"));
        Directory.CreateDirectory(Path.Combine(_upscaledDir, "Test Manga"));
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        string? root = Path.GetDirectoryName(_notUpscaledDir);
        if (root is not null && Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        (Chapter chapter, string mergedPath, ChapterMergeRevertService service) =
            await ArrangeAsync(upscaled: false);
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            mergedPath,
            TestContext.Current.CancellationToken
        );

        Task<List<Chapter>> revert = Task.Run(
            () => service.RevertMergedChapterAsync(chapter, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        // The revert reads the merged archive before it deletes it, so it must not start reading while
        // another writer holds the chapter.
        Assert.False(revert.IsCompleted);
        Assert.True(File.Exists(mergedPath));
        // The parts are restored from the archive this revert then deletes, so the restore itself must
        // wait: a gate around the delete alone would let it read the parts list and the archive first.
        Assert.False(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));

        held.Dispose();
        List<Chapter> restored = await revert.WaitAsync(
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, restored.Count);
        Assert.False(File.Exists(mergedPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithAnUpscaledPart_WhileAnotherRewriteHoldsIt_WaitsForTheGate()
    {
        (Chapter chapter, _, ChapterMergeRevertService service) = await ArrangeAsync(
            upscaled: true
        );
        string upscaledMergedPath = Path.Combine(_upscaledDir, "Test Manga", "Chapter 5.cbz");
        Assert.True(File.Exists(upscaledMergedPath));
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            upscaledMergedPath,
            TestContext.Current.CancellationToken
        );

        Task<List<Chapter>> revert = Task.Run(
            () => service.RevertMergedChapterAsync(chapter, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.False(revert.IsCompleted);
        Assert.True(File.Exists(upscaledMergedPath));
        // The upscaled parts come out of the upscaled archive, so its restore must wait too.
        Assert.False(File.Exists(Path.Combine(_upscaledDir, "Test Manga", "Chapter 5.1.cbz")));

        held.Dispose();
        await revert.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(upscaledMergedPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_SerializesWithLibraryGateAndAdvancesVersion()
    {
        (Chapter chapter, string mergedPath, ChapterMergeRevertService service) =
            await ArrangeAsync(upscaled: false);
        string?[] roots = [_notUpscaledDir, _upscaledDir];
        long versionBefore = MutationGateTestSupport.Version(roots);
        using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        Task<List<Chapter>> revert = Task.Run(
            () => service.RevertMergedChapterAsync(chapter, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken
        );
        await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
            _notUpscaledDir,
            expected: 2,
            TestContext.Current.CancellationToken
        );

        Assert.False(revert.IsCompleted);
        Assert.True(File.Exists(mergedPath));
        Assert.False(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));

        held.Dispose();
        List<Chapter> restored = await revert.WaitAsync(
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, restored.Count);
        Assert.False(File.Exists(mergedPath));
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WhenPreEpochIndexWaitsOnLibraryGate_ReloadsFreshIndexAndSucceeds()
    {
        (Chapter chapter, string mergedPath, ChapterMergeRevertService service) =
            await ArrangeAsync(upscaled: false);
        string?[] roots = [_notUpscaledDir, _upscaledDir];
        long versionBefore = MutationGateTestSupport.Version(roots);
        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            TestContext.Current.CancellationToken
        );

        Task<List<Chapter>> revert = Task.Run(
            () => service.RevertMergedChapterAsync(chapter, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken
        );
        await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
            _notUpscaledDir,
            expected: 2,
            TestContext.Current.CancellationToken
        );

        // Another cooperating writer completes a mutation epoch while revert waits: the snapshot
        // revert loaded before waiting is pre-epoch and must be reloaded under the held gate.
        held.MarkMutationStarting();
        held.Dispose();
        List<Chapter> restored = await revert.WaitAsync(
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, restored.Count);
        Assert.False(File.Exists(mergedPath));
        Assert.True(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));
        // One bump from the simulated completed writer epoch and one from revert's own mutation.
        Assert.Equal(
            versionBefore + (2 * ChapterMergeMutationTestSupport.VersionIncrement(roots)),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithFlatChapterRelativePath_RefusesWithoutDeletingRootOrArchive()
    {
        (Chapter chapter, string mergedPath, ChapterMergeRevertService service) =
            await ArrangeAsync(upscaled: false, flatLayout: true);
        CancellationToken ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevertMergedChapterAsync(chapter, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.True(File.Exists(mergedPath));
        Assert.True(Directory.Exists(_notUpscaledDir));
        Assert.True(Directory.Exists(_upscaledDir));
    }

    private async Task<(
        Chapter Chapter,
        string MergedPath,
        ChapterMergeRevertService Service
    )> ArrangeAsync(bool upscaled, bool flatLayout = false)
    {
        ApplicationDbContext context = _testDb.Context;

        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = _notUpscaledDir,
            UpscaledLibraryPath = _upscaledDir,
        };
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(profile);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        string relativePath = flatLayout
            ? "Chapter 5.cbz"
            : Path.Combine("Test Manga", "Chapter 5.cbz");
        string mergedPath = Path.Combine(_notUpscaledDir, relativePath);
        CreateMergedChapter(mergedPath, pageCount: 6);
        if (upscaled)
        {
            CreateMergedChapter(Path.Combine(_upscaledDir, relativePath), 6);
        }

        var chapter = new Chapter
        {
            FileName = "Chapter 5.cbz",
            RelativePath = relativePath,
            Manga = manga,
            IsUpscaled = upscaled,
            UpscalerProfile = upscaled ? profile : null,
        };
        context.Chapters.Add(chapter);
        context.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                Chapter = chapter,
                MergedChapterNumber = "5",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 5.1.cbz",
                        StartPageIndex = 0,
                        EndPageIndex = 2,
                        PageNames = ["0000.jpg", "0001.jpg", "0002.jpg"],
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 5.2.cbz",
                        StartPageIndex = 3,
                        EndPageIndex = 5,
                        PageNames = ["0003.jpg", "0004.jpg", "0005.jpg"],
                    },
                ],
            }
        );
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var partMerger = new ChapterPartMerger(
            Substitute.For<IMetadataHandlingService>(),
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            Substitute.For<ILogger<ChapterPartMerger>>()
        );
        var service = new ChapterMergeRevertService(
            context,
            partMerger,
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IUpscalerJsonHandlingService>(),
            Substitute.For<ITaskQueue>(),
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            Substitute.For<ILogger<ChapterMergeRevertService>>(),
            TestSchedulerFactory.CreateSubstitute()
        );

        return (chapter, mergedPath, service);
    }

    private static void CreateMergedChapter(string path, int pageCount)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < pageCount; i++)
        {
            using Stream stream = archive.CreateEntry($"{i:D4}.jpg").Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(".jpg", [(byte)i]);
            stream.Write(pageBytes, 0, pageBytes.Length);
        }
    }
}

/// <summary>
/// Pins that a revert never deletes the merged archive before the database save succeeds, and
/// never deletes an archive that resolves to a protected original through an alias/symlink.
/// </summary>
public class ChapterMergeRevertSaveAndSafetyTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledDir;
    private readonly string _upscaledDir;

    public ChapterMergeRevertSaveAndSafetyTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory().FullName;
        _notUpscaledDir = Path.Combine(_root, "not-upscaled");
        _upscaledDir = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(Path.Combine(_notUpscaledDir, "Test Manga"));
        Directory.CreateDirectory(Path.Combine(_upscaledDir, "Test Manga"));
        using ApplicationDbContext schema = _database.CreateContext();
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
    public async Task RevertMergedChapter_WhenSaveChangesFails_RollsBackRestoredPartsAndPreservesMergedArchive()
    {
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            _notUpscaledDir,
            _upscaledDir
        );
        string mergedPath = Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.cbz");
        CreateMergedChapter(mergedPath, pageCount: 6);
        byte[] mergedBefore = await File.ReadAllBytesAsync(
            mergedPath,
            TestContext.Current.CancellationToken
        );

        await using var failingContext = new ThrowingSaveContext(_database.CreateOptions());
        Chapter loadedChapter = await failingContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        ChapterMergeRevertService service = CreateService(failingContext);

        string?[] roots = [_notUpscaledDir, _upscaledDir];
        long versionBefore = MutationGateTestSupport.Version(roots);
        await Assert.ThrowsAsync<IOException>(() =>
            service.RevertMergedChapterAsync(loadedChapter, TestContext.Current.CancellationToken)
        );

        // The restored-part writes already mutated the library, so the failed revert must still
        // advance the mutation version and release the library gate.
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_notUpscaledDir));
        Assert.True(File.Exists(mergedPath));
        Assert.Equal(
            mergedBefore,
            await File.ReadAllBytesAsync(mergedPath, TestContext.Current.CancellationToken)
        );
        // Deliberate change: a pre-commit failure rolls back every part file published by this
        // attempt so the retry is not blocked by an already-existing restored part.
        Assert.False(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));
        Assert.False(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.2.cbz")));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledDir));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.Combine(_notUpscaledDir, "Test Manga")),
            path => path.EndsWith(".tmp", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = _database.CreateContext();
        Assert.True(
            await verify.Chapters.AnyAsync(
                c => c.Id == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.True(
            await verify.MergedChapterInfos.AnyAsync(
                m => m.ChapterId == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            1,
            await verify.Chapters.CountAsync(
                c => c.MangaId == manga.Id,
                TestContext.Current.CancellationToken
            )
        );

        // Retry after the failed save must succeed and produce the expected part files/rows.
        ApplicationDbContext retryContext = _database.CreateContext();
        Chapter retryChapter = await retryContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        ChapterMergeRevertService retryService = CreateService(retryContext);
        List<Chapter> restored = await retryService.RevertMergedChapterAsync(
            retryChapter,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, restored.Count);
        Assert.True(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));
        Assert.True(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.2.cbz")));
        Assert.False(File.Exists(mergedPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_notUpscaledDir));
        await retryContext.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WhenMergedArchiveIsSymlinkToAnotherChapterOriginal_PreservesOriginal()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            _notUpscaledDir,
            _upscaledDir,
            includeOtherChapter: true
        );
        string otherOriginalPath = Path.Combine(_notUpscaledDir, "Test Manga", "Other.cbz");
        CreateMergedChapter(otherOriginalPath, pageCount: 6);
        byte[] otherOriginalBefore = await File.ReadAllBytesAsync(
            otherOriginalPath,
            TestContext.Current.CancellationToken
        );
        string mergedPath = Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.cbz");
        try
        {
            File.CreateSymbolicLink(mergedPath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        ApplicationDbContext context = _database.CreateContext();
        Chapter loadedChapter = await context
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        ChapterMergeRevertService service = CreateService(context);

        await service.RevertMergedChapterAsync(
            loadedChapter,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            otherOriginalBefore,
            await File.ReadAllBytesAsync(otherOriginalPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(mergedPath));
        await context.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WhenLibraryRootsAreAliased_RefusesAndPreservesArchive()
    {
        (_, _, Chapter chapter) = await SeedAsync(_notUpscaledDir, _notUpscaledDir);
        string mergedPath = Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.cbz");
        CreateMergedChapter(mergedPath, pageCount: 6);

        ApplicationDbContext context = _database.CreateContext();
        Chapter loadedChapter = await context
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .SingleAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        ChapterMergeRevertService service = CreateService(context);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevertMergedChapterAsync(loadedChapter, TestContext.Current.CancellationToken)
        );

        Assert.True(File.Exists(mergedPath));
        Assert.False(File.Exists(Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));
        await context.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WhenUpscaledPartSymlinksToNewlyRestoredOriginal_PreservesRestoredOriginalAndMergedArchive()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            _notUpscaledDir,
            _upscaledDir,
            upscaled: true
        );
        string mergedPath = Path.Combine(_notUpscaledDir, "Test Manga", "Chapter 5.cbz");
        CreateMergedChapter(mergedPath, pageCount: 6, marker: 0);
        string upscaledMergedPath = Path.Combine(_upscaledDir, "Test Manga", "Chapter 5.cbz");
        CreateMergedChapter(upscaledMergedPath, pageCount: 6, marker: 100);

        string restoredOriginalPath = Path.Combine(
            _notUpscaledDir,
            "Test Manga",
            "Chapter 5.1.cbz"
        );
        string upscaledPartPath = Path.Combine(_upscaledDir, "Test Manga", "Chapter 5.1.cbz");
        try
        {
            File.CreateSymbolicLink(upscaledPartPath, restoredOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        ApplicationDbContext context = _database.CreateContext();
        Chapter loadedChapter = await context
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .SingleAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        ChapterMergeRevertService service = CreateService(context);

        await service.RevertMergedChapterAsync(
            loadedChapter,
            TestContext.Current.CancellationToken
        );

        // The guard must see the freshly persisted restored original rows and refuse to write the
        // upscaled part through the internal symlink, preserving the restored original bytes.
        Assert.True(File.Exists(restoredOriginalPath));
        byte[] firstRestoredPage = ReadFirstPageBytes(restoredOriginalPath);
        Assert.Equal((byte)0, MergeTestPageFixtures.ReadPayload(firstRestoredPage)[^1]);
        Assert.True(File.Exists(upscaledMergedPath));
        Assert.True(File.Exists(upscaledPartPath));
        await context.DisposeAsync();
    }

    private static byte[] ReadFirstPageBytes(string archivePath)
    {
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        ZipArchiveEntry entry = archive.Entries.Single(e => e.FullName == "0000.jpg");
        using Stream stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static ChapterMergeRevertService CreateService(ApplicationDbContext context)
    {
        var partMerger = new ChapterPartMerger(
            Substitute.For<IMetadataHandlingService>(),
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            Substitute.For<ILogger<ChapterPartMerger>>()
        );
        var services = new ServiceCollection();
        services.AddSingleton(context);
        services.AddTestUnifiedTaskScheduler();
        ServiceProvider provider = services.BuildServiceProvider();
        return new ChapterMergeRevertService(
            context,
            partMerger,
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IUpscalerJsonHandlingService>(),
            Substitute.For<ITaskQueue>(),
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            Substitute.For<ILogger<ChapterMergeRevertService>>(),
            TestSchedulerFactory.Create(provider)
        );
    }

    private async Task<(Library Library, Manga Manga, Chapter Chapter)> SeedAsync(
        string notUpscaledRoot,
        string upscaledRoot,
        bool includeOtherChapter = false,
        bool upscaled = false
    )
    {
        await using ApplicationDbContext setup = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        UpscalerProfile? profile = null;
        if (upscaled)
        {
            profile = new UpscalerProfile
            {
                Name = "Test Profile",
                UpscalerMethod = UpscalerMethod.MangaJaNai,
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 85,
            };
            setup.UpscalerProfiles.Add(profile);
        }

        setup.Libraries.Add(library);
        setup.MangaSeries.Add(manga);
        await setup.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "Chapter 5.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 5.cbz"),
            Manga = manga,
            IsUpscaled = upscaled,
            UpscalerProfile = profile,
        };
        setup.Chapters.Add(chapter);
        setup.MergedChapterInfos.Add(
            new MergedChapterInfo
            {
                Chapter = chapter,
                MergedChapterNumber = "5",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 5.1.cbz",
                        StartPageIndex = 0,
                        EndPageIndex = 2,
                        PageNames = ["0000.jpg", "0001.jpg", "0002.jpg"],
                    },
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 5.2.cbz",
                        StartPageIndex = 3,
                        EndPageIndex = 5,
                        PageNames = ["0003.jpg", "0004.jpg", "0005.jpg"],
                    },
                ],
            }
        );
        if (includeOtherChapter)
        {
            setup.Chapters.Add(
                new Chapter
                {
                    FileName = "Other.cbz",
                    RelativePath = Path.Combine("Test Manga", "Other.cbz"),
                    Manga = manga,
                }
            );
        }

        await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (library, manga, chapter);
    }

    private static void CreateMergedChapter(string path, int pageCount, byte marker = 0)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        for (int i = 0; i < pageCount; i++)
        {
            using Stream stream = archive.CreateEntry($"{i:D4}.jpg").Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(".jpg", [(byte)(marker + i)]);
            stream.Write(pageBytes, 0, pageBytes.Length);
        }
    }

    private sealed class ThrowingSaveContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("simulated save failure");
    }
}
