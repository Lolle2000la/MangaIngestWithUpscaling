using System.Collections.Concurrent;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

public class ChapterDeletionTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ApplicationDbContext _dbContext;
    private readonly TestDbContextFactory _factory;
    private readonly string _tempRoot;
    private readonly DeletionMarkerService _markers = new();
    private readonly ChapterDeletion _deletion;
    private readonly ServiceProvider _provider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TaskQueue _queue;
    private readonly ChapterTaskCoordinator _coordinator;

    public ChapterDeletionTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _factory = new TestDbContextFactory(_database);
        _tempRoot = Directory.CreateTempSubdirectory().FullName;

        // The coordinator only coordinates chapter-scoped queue tasks before a deletion; these
        // tests never enqueue any, so a real queue over the test database plus inert processor
        // substitutes are enough (same pattern as ChapterTaskCoordinatorTests).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        _provider = services.BuildServiceProvider();
        _scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        _queue = new TaskQueue(_scopeFactory, NullLogger<TaskQueue>.Instance);
        _coordinator = new ChapterTaskCoordinator(
            _factory,
            _queue,
            Substitute.For<UpscaleTaskProcessor>(
                _queue,
                _scopeFactory,
                Options.Create(new UpscalerConfig()),
                NullLogger<UpscaleTaskProcessor>.Instance,
                Substitute.For<ITaskPersistenceService>(),
                new PreprocessedInputCache(),
                Substitute.For<IQuietHoursGate>()
            ),
            Substitute.For<DistributedUpscaleTaskProcessor>(
                _queue,
                _scopeFactory,
                Options.Create(new UpscalerConfig()),
                NullLogger<DistributedUpscaleTaskProcessor>.Instance,
                Substitute.For<ITaskPersistenceService>()
            ),
            Substitute.For<StandardTaskProcessor>(
                _queue,
                _scopeFactory,
                NullLogger<StandardTaskProcessor>.Instance,
                Substitute.For<ITaskPersistenceService>()
            ),
            NullLogger<ChapterTaskCoordinator>.Instance
        );
        _deletion = new ChapterDeletion(
            _factory,
            _markers,
            _coordinator,
            Substitute.For<ILogger<ChapterDeletion>>()
        );
    }

    public async ValueTask DisposeAsync()
    {
        _provider.Dispose();
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    private ChapterDeletion CreateDeletion(
        IDbContextFactory<ApplicationDbContext> dbContextFactory
    ) => new(dbContextFactory, _markers, _coordinator, Substitute.For<ILogger<ChapterDeletion>>());

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenRootsAreEqualAndDeleteUpscaled_Only_PreservesOriginal()
    {
        Library library = CreateLibrary("library", upscaledAliasOfNotUpscaled: true);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        long before = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: false,
            deleteUpscaled: true,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        ChapterFileDeletionResult file = Assert.Single(result.Files);
        Assert.Equal(ChapterDeletionFileKind.Upscaled, file.Kind);
        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
        Assert.Equal(
            "original-bytes",
            await File.ReadAllTextAsync(originalPath, TestContext.Current.CancellationToken)
        );
        Assert.False(
            await _dbContext.Chapters.AnyAsync(
                c => c.Id == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(before + 1, MutationGateTestSupport.Version(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenUpscaledRootIsSymlinkToOriginalRoot_Only_PreservesOriginal()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        string notUpscaledRoot = Path.Combine(_tempRoot, "library_not");
        string upscaledRoot = Path.Combine(_tempRoot, "library_up");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        string linkRoot = Path.Combine(_tempRoot, "upscaled-link");
        try
        {
            Directory.CreateSymbolicLink(linkRoot, notUpscaledRoot);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        var library = new Library
        {
            Name = "Linked Library",
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = linkRoot,
        };
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(notUpscaledRoot, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: false,
            deleteUpscaled: true,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.Equal(
            ChapterFileDeletionStatus.PreservedRefused,
            Assert.Single(result.Files).Status
        );
        Assert.Equal(
            "original-bytes",
            await File.ReadAllTextAsync(originalPath, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WithNormalAndUpscaled_DeletesBothValidatedFiles()
    {
        Library library = CreateLibrary("library", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: true,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Files.Count);
        Assert.All(result.Files, file =>
            Assert.Equal(ChapterFileDeletionStatus.Deleted, file.Status)
        );
        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.False(
            await _dbContext.Chapters.AnyAsync(
                c => c.Id == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenCleared_ClearsTheChapterPageMetadataRows()
    {
        Library library = CreateLibrary("metadata-library", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");

        // Per-page rows and a sync state describing the archive about to be deleted.
        _dbContext.ChapterPageUpscales.AddRange(
            new ChapterPageUpscale
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                Quality = 90,
            },
            new ChapterPageUpscale
            {
                ChapterId = chapter.Id,
                PageIndex = 1,
                Quality = 80,
            }
        );
        _dbContext.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(
            chapter,
            TestContext.Current.CancellationToken
        );

        // This flow keeps the chapter row: the flag is cleared, and the metadata describing the
        // deleted archive goes with it — the chapter's FK cascade cannot help here, because the
        // chapter row survives.
        Assert.Equal(ChapterFileDeletionStatus.Deleted, result.Status);
        Assert.True(result.IsUpscaledCleared);
        Assert.False(File.Exists(upscaledPath));

        Chapter reloaded = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, TestContext.Current.CancellationToken);
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(
            0,
            await _dbContext.ChapterPageUpscales.CountAsync(
                p => p.ChapterId == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            0,
            await _dbContext.ChapterUpscaleSyncStates.CountAsync(
                s => s.ChapterId == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenChapterAlreadyNotUpscaled_ClearsStalePageRows()
    {
        Library library = CreateLibrary(
            "stale-metadata-library",
            upscaledAliasOfNotUpscaled: false
        );
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );

        // The chapter is already not upscaled, but stale per-page rows and a sync state survive
        // from a transition that failed halfway through: there is no upscaled archive for them
        // to describe.
        _dbContext.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                Quality = 90,
            }
        );
        _dbContext.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(
            chapter,
            TestContext.Current.CancellationToken
        );

        // Nothing to delete: the result stays AlreadyAbsent, but the stale metadata must not
        // survive the call.
        Assert.Equal(ChapterFileDeletionStatus.AlreadyAbsent, result.Status);
        Assert.Equal(
            0,
            await _dbContext.ChapterPageUpscales.CountAsync(
                p => p.ChapterId == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            0,
            await _dbContext.ChapterUpscaleSyncStates.CountAsync(
                s => s.ChapterId == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );

        // The chapter row itself is kept: this flow never removes it.
        Assert.Equal(
            1,
            await _dbContext.Chapters.CountAsync(
                c => c.Id == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenRefused_LeavesTheChapterPageMetadataRowsAlone()
    {
        // Alias roots: deleting the "upscaled" archive would delete the chapter's own original,
        // so the deletion is refused — the chapter is still upscaled and its per-page metadata
        // must survive untouched.
        Library library = CreateLibrary("metadata-library", upscaledAliasOfNotUpscaled: true);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        _dbContext.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                Quality = 90,
            }
        );
        _dbContext.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
        );
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(
            chapter,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, result.Status);
        Assert.False(result.IsUpscaledCleared);
        Assert.Equal(
            "original-bytes",
            await File.ReadAllTextAsync(originalPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            1,
            await _dbContext.ChapterPageUpscales.CountAsync(
                p => p.ChapterId == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            1,
            await _dbContext.ChapterUpscaleSyncStates.CountAsync(
                s => s.ChapterId == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenStoredRelativePathEscapesRoot_RefusesAndPreservesOutsideFile()
    {
        Library library = CreateLibrary("library", upscaledAliasOfNotUpscaled: false);
        const string title = "Test Manga";
        string outsidePath = Path.Combine(_tempRoot, "outside.cbz");
        await WriteFileAsync(outsidePath, "outside-bytes");

        var manga = new Manga
        {
            PrimaryTitle = title,
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine("..", "outside.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: false,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.Equal(
            ChapterFileDeletionStatus.PreservedRefused,
            Assert.Single(result.Files).Status
        );
        Assert.Equal(
            "outside-bytes",
            await File.ReadAllTextAsync(outsidePath, TestContext.Current.CancellationToken)
        );
        Assert.False(
            await _dbContext.Chapters.AnyAsync(
                c => c.Id == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenUpscaledPathIsSymlinkToAnotherChapterOriginal_PreservesThatOriginal()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        Library library = CreateLibrary("library", upscaledAliasOfNotUpscaled: false);
        string mangaTitle = "Test Manga";
        var manga = new Manga
        {
            PrimaryTitle = mangaTitle,
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        var otherChapter = new Chapter
        {
            FileName = "other.cbz",
            RelativePath = Path.Combine(mangaTitle, "other.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        manga.Chapters.Add(otherChapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.AddRange(chapter, otherChapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string otherOriginalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            otherChapter.RelativePath
        );
        await WriteFileAsync(otherOriginalPath, "other-original-bytes");

        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        try
        {
            File.CreateSymbolicLink(upscaledPath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: false,
            deleteUpscaled: true,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.True(Assert.Single(result.Files).Preserved);
        Assert.Equal(
            "other-original-bytes",
            await File.ReadAllTextAsync(otherOriginalPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(upscaledPath));
        Assert.False(
            await _dbContext.Chapters.AnyAsync(
                c => c.Id == chapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.True(
            await _dbContext.Chapters.AnyAsync(
                c => c.Id == otherChapter.Id,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_LoopsSafelyAndDeletesValidatedFiles()
    {
        Library library = CreateLibrary("library", upscaledAliasOfNotUpscaled: false);
        string mangaTitle = "Test Manga";
        var manga = new Manga
        {
            PrimaryTitle = mangaTitle,
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter1 = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        var chapter2 = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter1);
        manga.Chapters.Add(chapter2);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.AddRange(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        string original1 = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        string original2 = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        string upscaled1 = Path.Combine(library.UpscaledLibraryPath!, chapter1.RelativePath);
        string upscaled2 = Path.Combine(library.UpscaledLibraryPath!, chapter2.RelativePath);
        await WriteFileAsync(original1, "one");
        await WriteFileAsync(original2, "two");
        await WriteFileAsync(upscaled1, "one-up");
        await WriteFileAsync(upscaled2, "two-up");

        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: true,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        Assert.All(result.Chapters, chapterResult => Assert.True(chapterResult.Succeeded));
        Assert.False(File.Exists(original1));
        Assert.False(File.Exists(original2));
        Assert.False(File.Exists(upscaled1));
        Assert.False(File.Exists(upscaled2));
        Assert.False(
            await _dbContext.Chapters.AnyAsync(
                c => c.MangaId == manga.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(
            await _dbContext.MangaSeries.AnyAsync(
                m => m.Id == manga.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenRootAliasProbeFails_RefusesUpscaledDeletionAndPreservesFiles()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix directory permissions are required for the probe failure.");
            return;
        }

        Library library = CreateLibrary("library", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        ChapterDeletionResult result;
        UnixFileMode originalMode = File.GetUnixFileMode(library.NotUpscaledLibraryPath);
        try
        {
            File.SetUnixFileMode(
                library.NotUpscaledLibraryPath,
                UnixFileMode.UserRead
                    | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead
                    | UnixFileMode.OtherExecute
            );

            // A privileged account (for example root) can still write into a read-only directory, so
            // prove the write is actually blocked before relying on the probe failure.
            string probePath = Path.Combine(
                library.NotUpscaledLibraryPath,
                $".write-probe-{Guid.NewGuid():N}.tmp"
            );
            bool couldWriteProbe = false;
            try
            {
                await File.WriteAllTextAsync(
                    probePath,
                    string.Empty,
                    TestContext.Current.CancellationToken
                );
                couldWriteProbe = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // The directory is read-only for this account as intended.
            }
            finally
            {
                try
                {
                    if (File.Exists(probePath))
                    {
                        File.Delete(probePath);
                    }
                }
                catch
                {
                    // Best-effort cleanup of the permission probe.
                }
            }

            Assert.SkipWhen(
                couldWriteProbe,
                "This account can still write into a read-only directory (for example when running as root); the root-alias probe failure cannot be exercised."
            );

            result = await _deletion.DeleteChapterAsync(
                chapter,
                deleteNormal: false,
                deleteUpscaled: true,
                TestContext.Current.CancellationToken
            );
        }
        finally
        {
            File.SetUnixFileMode(library.NotUpscaledLibraryPath, originalMode);
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.True(Assert.Single(result.Files).Preserved);
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(upscaledPath, ct));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenUpscaledRootIsUnavailable_RefusesUpscaledDeletionAndPreservesOriginal()
    {
        Library library = CreateLibrary("library", upscaledAliasOfNotUpscaled: false);
        library.UpscaledLibraryPath = Path.Combine(_tempRoot, "missing_upscaled_root");
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: false,
            deleteUpscaled: true,
            TestContext.Current.CancellationToken
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.True(Assert.Single(result.Files).Preserved);
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_UnderBlockedSynchronizationContext_DeletesBothFilesWithoutDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = CreateYieldingContext();
        Library library = CreateLibrary("sync_chapter", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true,
            dbContext: db
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");

        var deletion = CreateDeletion(
            new TestDbContextFactory(_database, new YieldingCommandInterceptor())
        );
        RunUnderBlockingSynchronizationContext(
            () =>
                deletion
                    .DeleteChapterAsync(chapter, deleteNormal: true, deleteUpscaled: true, ct)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult(),
            "DeleteChapterAsync"
        );

        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.False(await db.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_UnderBlockedSynchronizationContext_CompletesWithoutDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = CreateYieldingContext();
        Library library = CreateLibrary("sync_manga", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter1) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true,
            dbContext: db
        );
        Manga manga = chapter1.Manga!;
        var chapter2 = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine("Test Manga", "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter2);
        db.Chapters.Add(chapter2);
        await db.SaveChangesAsync(ct);
        await db.Entry(manga).Collection(m => m.Chapters).LoadAsync(ct);

        string original1 = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        string upscaled1 = Path.Combine(library.UpscaledLibraryPath!, chapter1.RelativePath);
        string original2 = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        await WriteFileAsync(original1, "one");
        await WriteFileAsync(upscaled1, "one-up");
        await WriteFileAsync(original2, "two");

        var deletion = CreateDeletion(
            new TestDbContextFactory(_database, new YieldingCommandInterceptor())
        );
        RunUnderBlockingSynchronizationContext(
            () =>
                deletion
                    .DeleteMangaAsync(manga, deleteNormal: true, deleteUpscaled: true, ct)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult(),
            "DeleteMangaAsync"
        );

        Assert.False(File.Exists(original1));
        Assert.False(File.Exists(upscaled1));
        Assert.False(File.Exists(original2));
        Assert.False(await db.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(await db.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenLibraryGateIsHeld_WaitsForGateThenDeletesVersioned()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("busy", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string originalDirectory = Path.GetDirectoryName(originalPath)!;
        await WriteFileAsync(originalPath, "original-bytes");
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task<ChapterDeletionResult> deletionTask;
        try
        {
            deletionTask = _deletion.DeleteChapterAsync(
                chapter,
                deleteNormal: true,
                deleteUpscaled: false,
                ct
            );
            Assert.False(deletionTask.IsCompleted);
            Assert.True(File.Exists(originalPath));
            Assert.True(Directory.Exists(originalDirectory));
            Assert.Equal(
                beforeNotUpscaled,
                MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
            );
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );
            Assert.True(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        }
        finally
        {
            holder.Dispose();
        }

        ChapterDeletionResult result = await deletionTask;

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.False(File.Exists(originalPath));
        Assert.False(Directory.Exists(originalDirectory));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(holder.MutationVersionPublished);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenLibraryGateIsHeld_ReloadsFreshUnderGateAndDeletesConcurrentlyRenamedChapterFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("gate-fresh", upscaledAliasOfNotUpscaled: false);
        const string mangaTitle = "Test Manga";
        var manga = new Manga
        {
            PrimaryTitle = mangaTitle,
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter1 = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        var chapter2 = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter1);
        manga.Chapters.Add(chapter2);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.AddRange(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(ct);

        string original1 = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        string original2 = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        string renamed2 = Path.Combine(
            library.NotUpscaledLibraryPath,
            mangaTitle,
            "chapter2-renamed.cbz"
        );
        await WriteFileAsync(original1, "one");
        await WriteFileAsync(original2, "two");
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task<MangaDeletionResult> deletionTask;
        try
        {
            deletionTask = _deletion.DeleteMangaAsync(
                manga,
                deleteNormal: true,
                deleteUpscaled: false,
                ct
            );
            // Wait until the deletion blocks on the gate acquisition: its pre-load (the only
            // read before the gate) has already run, so the rename below lands between the
            // pre-load and the fresh reload under the gate.
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(deletionTask.IsCompleted);
            // Nothing may be deleted or version-bumped while the gate is held.
            Assert.True(File.Exists(original1));
            Assert.True(File.Exists(original2));
            Assert.Equal(
                beforeNotUpscaled,
                MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
            );
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );

            // A concurrent rename commits while the deletion waits for the gate: chapter2 moves
            // to a new relative path and its file moves with it.
            await using (ApplicationDbContext renameDb = await _database.CreateContextAsync(ct))
            {
                Chapter chapter2Row = await renameDb.Chapters.SingleAsync(
                    c => c.Id == chapter2.Id,
                    ct
                );
                chapter2Row.RelativePath = Path.Combine(mangaTitle, "chapter2-renamed.cbz");
                await renameDb.SaveChangesAsync(ct);
            }

            File.Move(original2, renamed2);
        }
        finally
        {
            holder.Dispose();
        }

        MangaDeletionResult result = await deletionTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        // chapter1's path never changed: deleted.
        Assert.False(File.Exists(original1));
        // chapter2 must be deleted at the path the fresh under-gate reload saw (the renamed
        // path): a flow that kept using the pre-gate snapshot would target the stale original
        // path and leave the renamed file behind.
        Assert.False(File.Exists(renamed2));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(await _dbContext.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenLibraryGateIsHeld_ReloadsFreshUnderGateAndDeletesRenamedPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("gate-fresh-upscaled", upscaledAliasOfNotUpscaled: false);
        const string mangaTitle = "Test Manga";
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            mangaTitle,
            "chapter1.cbz",
            isUpscaled: true
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        string renamedPath = Path.Combine(library.UpscaledLibraryPath!, mangaTitle, "moved.cbz");
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task<UpscaledFileDeletionResult> deletionTask;
        try
        {
            deletionTask = _deletion.DeleteUpscaledFileAsync(chapter, ct);
            // Wait until the deletion blocks on the gate acquisition: its pre-load (the only read
            // before the gate) has already run, so the rename below lands between the pre-load and
            // the fresh reload under the gate.
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(deletionTask.IsCompleted);
            // Nothing may be deleted or version-bumped while the gate is held.
            Assert.True(File.Exists(upscaledPath));
            Assert.Equal(
                beforeNotUpscaled,
                MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
            );
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );

            // A concurrent rename commits while the deletion waits for the gate: the chapter
            // moves to a new relative path and its upscaled file moves with it.
            await using (ApplicationDbContext renameDb = await _database.CreateContextAsync(ct))
            {
                Chapter chapterRow = await renameDb.Chapters.SingleAsync(
                    c => c.Id == chapter.Id,
                    ct
                );
                chapterRow.RelativePath = Path.Combine(mangaTitle, "moved.cbz");
                await renameDb.SaveChangesAsync(ct);
            }

            File.Move(upscaledPath, renamedPath);
        }
        finally
        {
            holder.Dispose();
        }

        UpscaledFileDeletionResult result = await deletionTask.WaitAsync(
            TimeSpan.FromSeconds(30),
            ct
        );

        Assert.True(result.Succeeded);
        Assert.True(result.IsUpscaledCleared);
        Assert.Equal(ChapterFileDeletionStatus.Deleted, result.Status);
        // The deletion must target the path the fresh under-gate reload saw (the renamed path): a
        // flow that kept using the pre-gate snapshot would target the stale original path and
        // leave the renamed file behind.
        Assert.False(File.Exists(renamedPath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.False(stored.IsUpscaled);
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenFreshSnapshotIsStale_RefusesBeforeWriteAndLeavesDirectoryIntact()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("stale", upscaledAliasOfNotUpscaled: false);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains(
                    "MangaAlternativeTitles",
                    StringComparison.OrdinalIgnoreCase
                )
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            dbContext: db
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string originalDirectory = Path.GetDirectoryName(originalPath)!;
        await WriteFileAsync(originalPath, "original-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        // The deletion reloads the chapter on a fresh context, so the stale-snapshot bump must
        // land inside the versioned index load under the library gate (not on the fresh row query
        // that runs before the gate is acquired). The snapshot loader queries
        // MangaAlternativeTitles, which the fresh chapter load does not.
        var deletion = CreateDeletion(new TestDbContextFactory(_database, interceptor));
        interceptor.Enabled = true;
        ChapterDeletionResult result = await deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: false,
            ct
        );

        Assert.True(interceptor.TriggerCount >= 1);
        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.True(Assert.Single(result.Files).Preserved);
        Assert.True(File.Exists(originalPath));
        Assert.True(Directory.Exists(originalDirectory));
        Assert.Equal(
            beforeNotUpscaled + 2,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 2,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WithNormalAndUpscaled_PublishesVersionAndRemovesEmptyDirectories()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("versions", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        string originalDirectory = Path.GetDirectoryName(originalPath)!;
        string upscaledDirectory = Path.GetDirectoryName(upscaledPath)!;
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.False(Directory.Exists(originalDirectory));
        Assert.False(Directory.Exists(upscaledDirectory));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WithFlatRelativePath_PreservesConfiguredLibraryRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("flat_layout", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        chapter.RelativePath = "chapter1.cbz";
        await _dbContext.SaveChangesAsync(ct);

        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, "chapter1.cbz");
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, "chapter1.cbz");
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.True(Directory.Exists(library.NotUpscaledLibraryPath));
        Assert.True(Directory.Exists(library.UpscaledLibraryPath));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WithNormalAndUpscaled_DeletesBothFilesRemovesRowAndPublishesVersionOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("async_both", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.True(
            result.Succeeded,
            string.Join(
                "; ",
                result.Files.Select(file => $"{file.Kind}:{file.Status}:{file.Reason}")
            )
        );
        Assert.Equal(2, result.Files.Count);
        Assert.All(result.Files, file =>
            Assert.Equal(ChapterFileDeletionStatus.Deleted, file.Status)
        );
        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenFileRefused_PreservesFileAndStillRemovesRowVersioned()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("async_refusal", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        chapter.RelativePath = Path.Combine("..", "outside.cbz");
        await _dbContext.SaveChangesAsync(ct);
        string outsidePath = Path.Combine(_tempRoot, "outside.cbz");
        await WriteFileAsync(outsidePath, "outside-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: false,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        ChapterFileDeletionResult file = Assert.Single(result.Files);
        Assert.Equal(ChapterDeletionFileKind.Normal, file.Kind);
        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
        Assert.Equal("outside-bytes", await File.ReadAllTextAsync(outsidePath, ct));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_OnSuccess_ClearsFlagAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("async_upscaled_ok", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.True(result.Succeeded);
        Assert.True(result.IsUpscaledCleared);
        Assert.Equal(ChapterFileDeletionStatus.Deleted, result.Status);
        Assert.False(File.Exists(upscaledPath));
        Assert.True(File.Exists(originalPath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.False(stored.IsUpscaled);
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenChapterIsNotUpscaled_ReturnsSuccessNoOpWithoutChangeOrVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("async_upscaled_noop", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "leftover-upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.True(result.Succeeded);
        Assert.True(result.IsUpscaledCleared);
        Assert.False(result.Preserved);
        Assert.Equal(ChapterFileDeletionStatus.AlreadyAbsent, result.Status);
        Assert.True(File.Exists(originalPath));
        Assert.True(File.Exists(upscaledPath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.False(stored.IsUpscaled);
        Assert.Equal(
            beforeNotUpscaled,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenLibraryRootsAlias_RefusesPreservesFileAndKeepsFlag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("async_upscaled_alias", upscaledAliasOfNotUpscaled: true);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string archivePath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(archivePath, "original-bytes");
        long before = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.True(result.Preserved);
        Assert.False(result.IsUpscaledCleared);
        Assert.False(result.Succeeded);
        Assert.True(File.Exists(archivePath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.True(stored.IsUpscaled);
        Assert.Equal(before, MutationGateTestSupport.Version(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenUpscaledAliasesAnotherOriginal_RefusesAndKeepsFlag()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "async_upscaled_protected",
            upscaledAliasOfNotUpscaled: false
        );
        string mangaTitle = "Test Manga";
        var manga = new Manga
        {
            PrimaryTitle = mangaTitle,
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        var otherChapter = new Chapter
        {
            FileName = "other.cbz",
            RelativePath = Path.Combine(mangaTitle, "other.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        manga.Chapters.Add(otherChapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.AddRange(chapter, otherChapter);
        await _dbContext.SaveChangesAsync(ct);

        string otherOriginalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            otherChapter.RelativePath
        );
        await WriteFileAsync(otherOriginalPath, "other-original-bytes");
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        try
        {
            File.CreateSymbolicLink(upscaledPath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.True(result.Preserved);
        Assert.False(result.IsUpscaledCleared);
        Assert.Equal("other-original-bytes", await File.ReadAllTextAsync(otherOriginalPath, ct));
        Assert.True(File.Exists(upscaledPath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.True(stored.IsUpscaled);
        Assert.Equal(
            beforeNotUpscaled,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_LoadsUnloadedChaptersDeletesFilesAndRowsVersioned()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("async_manga", upscaledAliasOfNotUpscaled: false);
        string mangaTitle = "Test Manga";
        var manga = new Manga
        {
            PrimaryTitle = mangaTitle,
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter1 = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        var chapter2 = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine(mangaTitle, "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter1);
        manga.Chapters.Add(chapter2);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.AddRange(chapter1, chapter2);
        await _dbContext.SaveChangesAsync(ct);

        string original1 = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        string original2 = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        string upscaled1 = Path.Combine(library.UpscaledLibraryPath!, chapter1.RelativePath);
        await WriteFileAsync(original1, "one");
        await WriteFileAsync(original2, "two");
        await WriteFileAsync(upscaled1, "one-up");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Assert.False(db.Entry(trackedManga).Collection(m => m.Chapters).IsLoaded);

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            trackedManga,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Equal(2, result.Chapters.Count);
        Assert.All(result.Chapters, chapterResult => Assert.True(chapterResult.RowRemoved));
        Assert.False(File.Exists(original1));
        Assert.False(File.Exists(original2));
        Assert.False(File.Exists(upscaled1));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
        Assert.False(await _dbContext.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_UnderBlockingSynchronizationContext_CompletesWithoutDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = CreateYieldingContext();
        Library library = CreateLibrary("async_sync", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            dbContext: db
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        var deletion = CreateDeletion(
            new TestDbContextFactory(_database, new YieldingCommandInterceptor())
        );

        RunUnderBlockingSynchronizationContext(
            () =>
                deletion
                    .DeleteChapterAsync(chapter, deleteNormal: true, deleteUpscaled: false, ct)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult(),
            "DeleteChapterAsync"
        );

        Assert.False(File.Exists(originalPath));
        Assert.False(await db.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenRowDeletedByAnotherContext_PreservesRequestedFilesAndReportsRowRemoved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("stale_chapter", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        // A background worker removes the row after the caller loaded its stale graph.
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            Chapter? row = await other.Chapters.FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
            Assert.NotNull(row);
            other.Chapters.Remove(row);
            await other.SaveChangesAsync(ct);
        }

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Files.Count);
        Assert.All(result.Files, file =>
        {
            Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
            Assert.True(file.Preserved);
            Assert.False(string.IsNullOrWhiteSpace(file.Reason));
        });
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(upscaledPath, ct));
        Assert.Equal(
            beforeNotUpscaled,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenRowDeletedByAnotherContextAndNoFilesRequested_SucceedsIdempotently()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("stale_chapter_noop", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            Chapter? row = await other.Chapters.FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
            Assert.NotNull(row);
            other.Chapters.Remove(row);
            await other.SaveChangesAsync(ct);
        }

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: false,
            deleteUpscaled: false,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.Empty(result.Files);
        Assert.True(result.Succeeded);
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenRowsDeletedByAnotherContext_PreservesRequestedFilesPerRequestedChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("stale_manga", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter1) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        var chapter2 = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine("Test Manga", "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter2);
        _dbContext.Chapters.Add(chapter2);
        await _dbContext.SaveChangesAsync(ct);
        string original1 = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        string upscaled1 = Path.Combine(library.UpscaledLibraryPath!, chapter1.RelativePath);
        string original2 = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        await WriteFileAsync(original1, "one");
        await WriteFileAsync(upscaled1, "one-up");
        await WriteFileAsync(original2, "two");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            List<Chapter> rows = await other
                .Chapters.Where(c => c.MangaId == manga.Id)
                .ToListAsync(ct);
            Assert.Equal(2, rows.Count);
            other.Chapters.RemoveRange(rows);
            Manga? row = await other.MangaSeries.FirstOrDefaultAsync(m => m.Id == manga.Id, ct);
            Assert.NotNull(row);
            other.MangaSeries.Remove(row);
            await other.SaveChangesAsync(ct);
        }

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        Assert.All(result.Chapters, chapterResult =>
        {
            Assert.True(chapterResult.RowRemoved);
            Assert.Null(chapterResult.Error);
            Assert.False(chapterResult.Succeeded);
            Assert.Equal(2, chapterResult.Files.Count);
            Assert.All(chapterResult.Files, file =>
            {
                Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
                Assert.False(string.IsNullOrWhiteSpace(file.Reason));
            });
        });
        Assert.Equal("one", await File.ReadAllTextAsync(original1, ct));
        Assert.Equal("one-up", await File.ReadAllTextAsync(upscaled1, ct));
        Assert.Equal("two", await File.ReadAllTextAsync(original2, ct));
        Assert.Equal(
            beforeNotUpscaled,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.False(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenRowsDeletedByAnotherContextAndNoFilesRequested_SucceedsIdempotently()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("stale_manga_noop", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            List<Chapter> rows = await other
                .Chapters.Where(c => c.MangaId == manga.Id)
                .ToListAsync(ct);
            other.Chapters.RemoveRange(rows);
            Manga? row = await other.MangaSeries.FirstOrDefaultAsync(m => m.Id == manga.Id, ct);
            Assert.NotNull(row);
            other.MangaSeries.Remove(row);
            await other.SaveChangesAsync(ct);
        }

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            manga,
            deleteNormal: false,
            deleteUpscaled: false,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.True(result.Succeeded);
        ChapterDeletionResult chapterResult = Assert.Single(result.Chapters);
        Assert.Equal(chapter.Id, chapterResult.ChapterId);
        Assert.True(chapterResult.RowRemoved);
        Assert.Empty(chapterResult.Files);
        Assert.True(chapterResult.Succeeded);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenOneRequestedChapterDeletedConcurrently_RemovesRemainingRowsAndReportsPerRowState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("partial_stale_manga", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter survivingChapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        var racedChapter = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine("Test Manga", "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(racedChapter);
        _dbContext.Chapters.Add(racedChapter);
        await _dbContext.SaveChangesAsync(ct);
        string survivingOriginal = Path.Combine(
            library.NotUpscaledLibraryPath,
            survivingChapter.RelativePath
        );
        string survivingUpscaled = Path.Combine(
            library.UpscaledLibraryPath!,
            survivingChapter.RelativePath
        );
        string racedOriginal = Path.Combine(
            library.NotUpscaledLibraryPath,
            racedChapter.RelativePath
        );
        string racedUpscaled = Path.Combine(
            library.UpscaledLibraryPath!,
            racedChapter.RelativePath
        );
        await WriteFileAsync(survivingOriginal, "surviving-original");
        await WriteFileAsync(survivingUpscaled, "surviving-upscaled");
        await WriteFileAsync(racedOriginal, "raced-original");
        await WriteFileAsync(racedUpscaled, "raced-upscaled");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        // The row of the second chapter was removed after the caller's graph was loaded.
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            Chapter? row = await other.Chapters.FirstOrDefaultAsync(
                c => c.Id == racedChapter.Id,
                ct
            );
            Assert.NotNull(row);
            other.Chapters.Remove(row);
            await other.SaveChangesAsync(ct);
        }

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        ChapterDeletionResult survivingResult = Assert.Single(result.Chapters, chapterResult =>
            chapterResult.ChapterId == survivingChapter.Id
        );
        Assert.True(survivingResult.RowRemoved);
        Assert.True(survivingResult.Succeeded);
        Assert.All(survivingResult.Files, file =>
            Assert.Equal(ChapterFileDeletionStatus.Deleted, file.Status)
        );
        ChapterDeletionResult racedResult = Assert.Single(result.Chapters, chapterResult =>
            chapterResult.ChapterId == racedChapter.Id
        );
        Assert.True(racedResult.RowRemoved);
        Assert.Null(racedResult.Error);
        Assert.False(racedResult.Succeeded);
        Assert.Equal(2, racedResult.Files.Count);
        Assert.All(racedResult.Files, file =>
        {
            Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
            Assert.False(string.IsNullOrWhiteSpace(file.Reason));
        });
        Assert.False(File.Exists(survivingOriginal));
        Assert.False(File.Exists(survivingUpscaled));
        Assert.Equal("raced-original", await File.ReadAllTextAsync(racedOriginal, ct));
        Assert.Equal("raced-upscaled", await File.ReadAllTextAsync(racedUpscaled, ct));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.False(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenRowDeletedByAnotherContext_PreservesFileAndReportsRefusal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("stale_upscaled", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            Chapter? row = await other.Chapters.FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
            Assert.NotNull(row);
            other.Chapters.Remove(row);
            await other.SaveChangesAsync(ct);
        }

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, result.Status);
        Assert.True(result.Preserved);
        Assert.True(result.Refused);
        Assert.False(result.Succeeded);
        Assert.False(result.IsUpscaledCleared);
        Assert.Null(result.Path);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(upscaledPath, ct));
        Assert.Equal(
            beforeNotUpscaled,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_UsesFreshIsUpscaledFlagInsteadOfStaleRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("fresh_upscaled_flag", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "leftover-upscaled-bytes");
        // Stale caller graph claims the chapter is upscaled while the persisted row is not.
        chapter.IsUpscaled = true;
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        UpscaledFileDeletionResult result = await _deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.Equal(ChapterFileDeletionStatus.AlreadyAbsent, result.Status);
        Assert.True(result.IsUpscaledCleared);
        Assert.True(result.Succeeded);
        Assert.False(result.Preserved);
        Assert.Equal("the chapter is not marked as upscaled", result.Reason);
        Assert.Equal("leftover-upscaled-bytes", await File.ReadAllTextAsync(upscaledPath, ct));
        Assert.Equal(
            beforeNotUpscaled,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_UsesFreshPathAndUpscaledFlagInsteadOfStaleRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("fresh_chapter_path", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string staleOriginalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );
        await WriteFileAsync(staleOriginalPath, "stale-path-bytes");
        const string freshRelative = "Test Manga/moved.cbz";
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            Chapter? row = await other.Chapters.FirstOrDefaultAsync(c => c.Id == chapter.Id, ct);
            Assert.NotNull(row);
            row.RelativePath = freshRelative;
            row.IsUpscaled = true;
            await other.SaveChangesAsync(ct);
        }

        string freshOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, freshRelative);
        string freshUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, freshRelative);
        await WriteFileAsync(freshOriginalPath, "fresh-original-bytes");
        await WriteFileAsync(freshUpscaledPath, "fresh-upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        ChapterDeletionResult result = await _deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Files.Count);
        Assert.All(result.Files, file =>
            Assert.Equal(ChapterFileDeletionStatus.Deleted, file.Status)
        );
        Assert.False(File.Exists(freshOriginalPath));
        Assert.False(File.Exists(freshUpscaledPath));
        Assert.Equal("stale-path-bytes", await File.ReadAllTextAsync(staleOriginalPath, ct));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenRowDeletedBetweenFreshLoadAndSave_RetriesIdempotentlyWithFilesDeletedUnderGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("save_race_chapter", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        var interceptor = new DeleteBeforeSaveInterceptor { Enabled = true };
        interceptor.ChapterIdsToDelete.Add(chapter.Id);
        var deletion = CreateDeletion(new TestDbContextFactory(_database, interceptor));

        ChapterDeletionResult result = await deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.Equal(1, interceptor.TriggerCount);
        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Files.Count);
        Assert.All(result.Files, file =>
            Assert.Equal(ChapterFileDeletionStatus.Deleted, file.Status)
        );
        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenChapterDeletedBetweenFreshLoadAndSave_RemovesRemainingRowsVersionedOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("save_race_manga", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter1) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        var chapter2 = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine("Test Manga", "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter2);
        _dbContext.Chapters.Add(chapter2);
        await _dbContext.SaveChangesAsync(ct);
        string original1 = Path.Combine(library.NotUpscaledLibraryPath, chapter1.RelativePath);
        string upscaled1 = Path.Combine(library.UpscaledLibraryPath!, chapter1.RelativePath);
        string original2 = Path.Combine(library.NotUpscaledLibraryPath, chapter2.RelativePath);
        string upscaled2 = Path.Combine(library.UpscaledLibraryPath!, chapter2.RelativePath);
        await WriteFileAsync(original1, "one");
        await WriteFileAsync(upscaled1, "one-up");
        await WriteFileAsync(original2, "two");
        await WriteFileAsync(upscaled2, "two-up");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        var interceptor = new DeleteBeforeSaveInterceptor { Enabled = true };
        interceptor.ChapterIdsToDelete.Add(chapter2.Id);
        var deletion = CreateDeletion(new TestDbContextFactory(_database, interceptor));

        MangaDeletionResult result = await deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: true,
            ct
        );

        Assert.Equal(1, interceptor.TriggerCount);
        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        Assert.All(result.Chapters, chapterResult =>
        {
            Assert.True(chapterResult.RowRemoved);
            Assert.True(chapterResult.Succeeded);
        });
        Assert.False(File.Exists(original1));
        Assert.False(File.Exists(upscaled1));
        Assert.False(File.Exists(original2));
        Assert.False(File.Exists(upscaled2));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.False(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenConcurrencyConflictsKeepFailing_ReportsRowNotRemovedAndKeepsRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "force_conflict_chapter",
            upscaledAliasOfNotUpscaled: false
        );
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        var interceptor = new DeleteBeforeSaveInterceptor
        {
            Enabled = true,
            ThrowConcurrency = true,
        };
        RecordingDeletionMarkerManager recorder = new(_markers);
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            recorder,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        ChapterDeletionResult result = await deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: false,
            deleteUpscaled: false,
            ct
        );

        Assert.False(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.True(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));

        // The row survived, so the deletion did not verify complete: the scope was opened but
        // never disposed and the in-process marker is retained until the process restarts.
        Assert.Single(recorder.Begins);
        Assert.Empty(recorder.DisposedScopes);
        Assert.True(_markers.IsChapterMarkedForDeletion(chapter.Id));
        Assert.True(_markers.IsMangaMarkedForDeletion(manga.Id));
        Assert.True(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenFileDeletedButRowRemovalSaveFails_RetainsMarkerAndKeepsRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "force_conflict_after_file",
            upscaledAliasOfNotUpscaled: false
        );
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        var interceptor = new DeleteBeforeSaveInterceptor
        {
            Enabled = true,
            ThrowConcurrency = true,
        };
        RecordingDeletionMarkerManager recorder = new(_markers);
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            recorder,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        ChapterDeletionResult result = await deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: false,
            ct
        );

        // The file was deleted under the held gate, but the row-removal save never committed, so
        // the deletion did not verify complete and is reported as not removed.
        Assert.False(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.False(File.Exists(originalPath));
        Assert.True(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));

        // The incomplete deletion retains the in-process marker until the process restarts: the
        // scope was opened but never disposed.
        Assert.Single(recorder.Begins);
        Assert.Empty(recorder.DisposedScopes);
        Assert.True(_markers.IsChapterMarkedForDeletion(chapter.Id));
        Assert.True(_markers.IsMangaMarkedForDeletion(manga.Id));
        Assert.True(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenOneChapterAlreadyAbsentAndSaveFails_ReportsPerChapterRowRemoved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("mixed_row_state", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter survivingChapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        var racedChapter = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine("Test Manga", "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(racedChapter);
        _dbContext.Chapters.Add(racedChapter);
        await _dbContext.SaveChangesAsync(ct);
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            Chapter? row = await other.Chapters.FirstOrDefaultAsync(
                c => c.Id == racedChapter.Id,
                ct
            );
            Assert.NotNull(row);
            other.Chapters.Remove(row);
            await other.SaveChangesAsync(ct);
        }

        var interceptor = new DeleteBeforeSaveInterceptor
        {
            Enabled = true,
            ThrowConcurrency = true,
        };
        var deletion = CreateDeletion(new TestDbContextFactory(_database, interceptor));

        MangaDeletionResult result = await deletion.DeleteMangaAsync(
            manga,
            deleteNormal: false,
            deleteUpscaled: false,
            ct
        );

        Assert.False(result.RowRemoved);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.False(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        ChapterDeletionResult survivingResult = Assert.Single(result.Chapters, chapterResult =>
            chapterResult.ChapterId == survivingChapter.Id
        );
        Assert.False(survivingResult.RowRemoved);
        Assert.False(survivingResult.Succeeded);
        ChapterDeletionResult racedResult = Assert.Single(result.Chapters, chapterResult =>
            chapterResult.ChapterId == racedChapter.Id
        );
        Assert.True(racedResult.RowRemoved);
        Assert.Null(racedResult.Error);
        Assert.True(racedResult.Succeeded);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenConcurrencyConflictsKeepFailing_ReportsRowNotRemovedAndKeepsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("force_conflict_manga", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        var interceptor = new DeleteBeforeSaveInterceptor
        {
            Enabled = true,
            ThrowConcurrency = true,
        };
        var deletion = CreateDeletion(new TestDbContextFactory(_database, interceptor));

        MangaDeletionResult result = await deletion.DeleteMangaAsync(
            manga,
            deleteNormal: false,
            deleteUpscaled: false,
            ct
        );

        Assert.False(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        ChapterDeletionResult chapterResult = Assert.Single(result.Chapters);
        Assert.Equal(chapter.Id, chapterResult.ChapterId);
        Assert.False(chapterResult.RowRemoved);
        Assert.False(chapterResult.Succeeded);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenFlagClearConflictsAndRowStillExists_ReportsFailureAndKeepsFlag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "force_conflict_upscaled",
            upscaledAliasOfNotUpscaled: false
        );
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        var interceptor = new DeleteBeforeSaveInterceptor
        {
            Enabled = true,
            ThrowConcurrency = true,
        };
        var deletion = CreateDeletion(new TestDbContextFactory(_database, interceptor));

        UpscaledFileDeletionResult result = await deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.Equal(ChapterFileDeletionStatus.Failed, result.Status);
        Assert.True(result.Failed);
        Assert.False(result.Succeeded);
        Assert.False(result.IsUpscaledCleared);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.False(File.Exists(upscaledPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenRowRemovedBeforeFlagClear_ReportsClearedWithoutConcurrencyCrash()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("save_race_upscaled", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        var interceptor = new DeleteBeforeSaveInterceptor { Enabled = true };
        interceptor.ChapterIdsToDelete.Add(chapter.Id);
        var deletion = CreateDeletion(new TestDbContextFactory(_database, interceptor));

        UpscaledFileDeletionResult result = await deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.Equal(1, interceptor.TriggerCount);
        Assert.Equal(ChapterFileDeletionStatus.Deleted, result.Status);
        Assert.True(result.IsUpscaledCleared);
        Assert.True(result.Succeeded);
        Assert.False(File.Exists(upscaledPath));
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_OpensTransientChapterMarkerScopeAndDisposesIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("upscaled_marker_scope", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "upscaled-bytes");

        // The scope must OPEN while the archive is still on disk (the file deletion happens
        // inside the scope) and DISPOSE while the library gate is still held (the session
        // releases it in the finally AFTER the scope), so the publish/rename/merge guards see
        // the deletion for the whole mutation and the marker never outlives the gate.
        RecordingDeletionMarkerManager recorder = new(_markers)
        {
            OnScopeBeginning = (_, _, _) =>
            {
                Assert.True(File.Exists(upscaledPath));
            },
            OnScopeDisposing = (_, _, _) =>
            {
                Assert.True(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
                Assert.True(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
                Assert.True(_markers.IsChapterMarkedForDeletion(chapter.Id));
                Assert.True(_markers.IsMangaMarkedForDeletion(manga.Id));
            },
        };

        // Observe every SaveChanges the deletion runs: the flag-clear save must happen while the
        // markers are live and the gate is held, i.e. the whole file+metadata mutation stays
        // inside the marker scope and under the held gate.
        SaveObservationInterceptor interceptor = new(
            _markers,
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        ChapterDeletion deletion = new(
            new TestDbContextFactory(_database, interceptor),
            recorder,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        UpscaledFileDeletionResult result = await deletion.DeleteUpscaledFileAsync(chapter, ct);

        Assert.True(result.Succeeded);
        // The scope was opened before the file work, with the chapter's manga/chapter/library
        // identity, and the marker (the chapter and its parent manga) was live for its duration.
        (int MangaId, int ChapterId, int LibraryId, bool ChapterMarked, bool MangaMarked) begin =
            Assert.Single(recorder.Begins);
        Assert.Equal(manga.Id, begin.MangaId);
        Assert.Equal(chapter.Id, begin.ChapterId);
        Assert.Equal(library.Id, begin.LibraryId);
        Assert.True(begin.ChapterMarked);
        Assert.True(begin.MangaMarked);

        // The flag-clear save is the flow's only SaveChanges, and it ran with the flag already
        // cleared in the tracker, the markers live and the gate held.
        SaveObservation flagClear = Assert.Single(interceptor.Observations);
        Assert.Equal(chapter.Id, flagClear.ChapterId);
        Assert.False(flagClear.ChapterIsUpscaled);
        Assert.True(flagClear.ChapterMarked);
        Assert.True(flagClear.MangaMarked);
        Assert.True(flagClear.GateHeld);

        // Unlike DeleteChapter, this flow keeps the chapter row (it stays upscaled-eligible), so
        // the transient scope is disposed exactly once on success instead of being retained — and
        // it would be disposed on a refusal or failure too, never retained.
        (int MangaId, int ChapterId, int LibraryId) disposed = Assert.Single(
            recorder.DisposedScopes
        );
        Assert.Equal(manga.Id, disposed.MangaId);
        Assert.Equal(chapter.Id, disposed.ChapterId);
        Assert.Equal(library.Id, disposed.LibraryId);

        // Disposed: no stale in-memory marker survives the operation.
        Assert.False(_markers.IsChapterMarkedForDeletion(chapter.Id));
        Assert.False(_markers.IsMangaMarkedForDeletion(manga.Id));
        Assert.False(_markers.HasAnyActiveMarker);

        // A refused attempt (alias roots) refuses before the scope is opened and leaves no
        // lingering marker: nothing stays blocked for a chapter that remains upscaled-eligible.
        Library aliasLibrary = CreateLibrary(
            "upscaled_marker_refused",
            upscaledAliasOfNotUpscaled: true
        );
        (_, Chapter refusedChapter) = await SeedMangaAndChapterAsync(
            aliasLibrary,
            "Refused Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string archivePath = Path.Combine(
            aliasLibrary.NotUpscaledLibraryPath,
            refusedChapter.RelativePath
        );
        await WriteFileAsync(archivePath, "original-bytes");

        RecordingDeletionMarkerManager refusedRecorder = new(_markers);
        ChapterDeletion refusedDeletion = new(
            _factory,
            refusedRecorder,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        UpscaledFileDeletionResult refusedResult = await refusedDeletion.DeleteUpscaledFileAsync(
            refusedChapter,
            ct
        );

        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, refusedResult.Status);
        Assert.Empty(refusedRecorder.Begins);
        Assert.Empty(refusedRecorder.DisposedScopes);
        Assert.False(_markers.IsChapterMarkedForDeletion(refusedChapter.Id));
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_CancelsPendingChapterTasksBeforeDeleting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("task_cancel_upscaled", upscaledAliasOfNotUpscaled: false);
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "upscaled-bytes");

        // A pending upscale task for the deleted chapter and one for another chapter: the
        // deletion's pre-gate coordination must remove only the target chapter's row.
        PersistedTask targetTask = new()
        {
            Data = new UpscaleTask { ChapterId = chapter.Id, UpscalerProfileId = 1 },
            Status = PersistedTaskStatus.Pending,
            Order = 1,
        };
        PersistedTask otherTask = new()
        {
            Data = new UpscaleTask { ChapterId = chapter.Id + 1000, UpscalerProfileId = 1 },
            Status = PersistedTaskStatus.Pending,
            Order = 2,
        };
        _dbContext.PersistedTasks.AddRange(targetTask, otherTask);
        await _dbContext.SaveChangesAsync(ct);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        // Hold the library gate while the deletion runs: the task coordination happens BEFORE
        // the gate acquisition, so the target chapter's pending task must already be gone while
        // the deletion waits for the gate, and nothing (file, flag, versions) may change until
        // the gate is released and the deletion proceeds under it.
        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task<UpscaledFileDeletionResult> deletionTask;
        try
        {
            deletionTask = _deletion.DeleteUpscaledFileAsync(chapter, ct);
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(deletionTask.IsCompleted);
            // The pre-gate coordination already removed the target chapter's pending task; the
            // other chapter's task is untouched.
            List<int> remainingTaskIds = await _dbContext
                .PersistedTasks.AsNoTracking()
                .Select(t => t.Id)
                .ToListAsync(ct);
            Assert.Equal(new[] { otherTask.Id }, remainingTaskIds);
            // Nothing was deleted or version-bumped while the gate is held.
            Assert.True(File.Exists(upscaledPath));
            Chapter stored = await _dbContext
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.True(stored.IsUpscaled);
            Assert.Equal(
                beforeNotUpscaled,
                MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
            );
            Assert.Equal(
                beforeUpscaled,
                MutationGateTestSupport.Version(library.UpscaledLibraryPath)
            );
        }
        finally
        {
            holder.Dispose();
        }

        UpscaledFileDeletionResult result = await deletionTask.WaitAsync(
            TimeSpan.FromSeconds(30),
            ct
        );

        Assert.True(result.Succeeded);
        Assert.Equal(ChapterFileDeletionStatus.Deleted, result.Status);
        Assert.True(result.IsUpscaledCleared);
        Assert.False(File.Exists(upscaledPath));
        Chapter cleared = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.False(cleared.IsUpscaled);
        // The deleted chapter's pending task was removed through the queue's conditional cancel;
        // the other chapter's task is untouched.
        List<int> finalTaskIds = await _dbContext
            .PersistedTasks.AsNoTracking()
            .Select(t => t.Id)
            .ToListAsync(ct);
        Assert.Equal(new[] { otherTask.Id }, finalTaskIds);
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteUpscaledFileAsync_WhenLibraryChangesWhileWaitingForGate_RefusesAndPreservesFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("stale_roots_gate_wait", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(upscaledPath, "upscaled-bytes");

        // A second library with its own roots: the chapter moves into it while the deletion
        // waits for the gate, so the fresh under-gate reload sees roots the waiting session
        // never acquired.
        Library otherLibrary = CreateLibrary(
            "stale_roots_gate_wait_other",
            upscaledAliasOfNotUpscaled: false
        );
        var otherManga = new Manga
        {
            PrimaryTitle = "Other Manga",
            Library = otherLibrary,
            OtherTitles = [],
            Chapters = [],
        };
        _dbContext.Libraries.Add(otherLibrary);
        _dbContext.MangaSeries.Add(otherManga);
        await _dbContext.SaveChangesAsync(ct);

        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);

        RecordingDeletionMarkerManager recorder = new(_markers);
        ChapterDeletion deletion = new(
            _factory,
            recorder,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task<UpscaledFileDeletionResult> deletionTask;
        try
        {
            deletionTask = deletion.DeleteUpscaledFileAsync(chapter, ct);
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(deletionTask.IsCompleted);
            // Move the chapter to the other library while the deletion waits for the gate.
            await using (ApplicationDbContext moveDb = await _database.CreateContextAsync(ct))
            {
                Chapter chapterRow = await moveDb.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
                chapterRow.MangaId = otherManga.Id;
                await moveDb.SaveChangesAsync(ct);
            }
        }
        finally
        {
            holder.Dispose();
        }

        UpscaledFileDeletionResult result = await deletionTask.WaitAsync(
            TimeSpan.FromSeconds(30),
            ct
        );

        // Fail closed: the session's batch covers the pre-wait roots only, so instead of
        // deleting under roots the held gate does not cover, the deletion refuses.
        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, result.Status);
        Assert.True(result.Preserved);
        Assert.False(result.IsUpscaledCleared);
        Assert.NotNull(result.Reason);
        Assert.Contains("changed", result.Reason, StringComparison.Ordinal);
        Assert.Contains("roots", result.Reason, StringComparison.Ordinal);
        // The file and the flag are untouched, and the move itself committed.
        Assert.True(File.Exists(upscaledPath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.True(stored.IsUpscaled);
        Assert.Equal(otherManga.Id, stored.MangaId);
        // The refusal happens before the marker scope opens: nothing stays blocked.
        Assert.Empty(recorder.Begins);
        Assert.Empty(recorder.DisposedScopes);
        Assert.False(_markers.HasAnyActiveMarker);
        // Nothing was mutated: no version was published for either root.
        Assert.Equal(
            beforeNotUpscaled,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_LoaderInSaveGap_ObservesCommittedRemovalAndIsInvalidatedByPublish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("save_gap", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapterToDelete) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        var remainingChapter = new Chapter
        {
            FileName = "chapter2.cbz",
            RelativePath = Path.Combine("Test Manga", "chapter2.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(remainingChapter);
        _dbContext.Chapters.Add(remainingChapter);
        await _dbContext.SaveChangesAsync(ct);
        string originalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            chapterToDelete.RelativePath
        );
        string remainingOriginalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            remainingChapter.RelativePath
        );
        await WriteFileAsync(originalPath, "original-bytes");
        long beforeNotUpscaled = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        var observer = new LibrarySaveGapObserver(_database, () => library);
        var deletion = CreateDeletion(new TestDbContextFactory(_database, observer));

        ChapterDeletionResult result = await deletion.DeleteChapterAsync(
            chapterToDelete,
            deleteNormal: true,
            deleteUpscaled: false,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        OriginalArchiveIndex gapSnapshot = Assert.Single(observer.Snapshots);
        Assert.Contains(gapSnapshot.Entries, entry => entry.ChapterId == remainingChapter.Id);
        Assert.DoesNotContain(gapSnapshot.Entries, entry => entry.ChapterId == chapterToDelete.Id);
        GraphVersionAssertions.AssertSnapshotStale(gapSnapshot, remainingOriginalPath);
        Assert.Equal(
            beforeNotUpscaled + 1,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 1,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        await GraphVersionAssertions.AssertFreshIndexConsistentAsync(
            _database,
            library,
            fresh =>
                fresh.Entries.Any(entry => entry.ChapterId == remainingChapter.Id)
                && fresh.Entries.All(entry => entry.ChapterId != chapterToDelete.Id),
            ct
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_OpensChapterMarkerScopeForTheOperationAndDisposesItAfterSuccess()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("marker_scope", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        RecordingDeletionMarkerManager recorder = new(_markers);
        ChapterDeletion deletion = new(
            _factory,
            recorder,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        ChapterDeletionResult result = await deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: false,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);

        // The scope was opened before the file work, with the chapter's manga/chapter/library
        // identity, and the marker (the chapter and its parent manga) was live for its duration.
        (int MangaId, int ChapterId, int LibraryId, bool ChapterMarked, bool MangaMarked) begin =
            Assert.Single(recorder.Begins);
        Assert.Equal(manga.Id, begin.MangaId);
        Assert.Equal(chapter.Id, begin.ChapterId);
        Assert.Equal(library.Id, begin.LibraryId);
        Assert.True(begin.ChapterMarked);
        Assert.True(begin.MangaMarked);

        // The scope was disposed exactly once, with the same identity, after the verified-complete
        // deletion.
        (int MangaId, int ChapterId, int LibraryId) disposed = Assert.Single(
            recorder.DisposedScopes
        );
        Assert.Equal(manga.Id, disposed.MangaId);
        Assert.Equal(chapter.Id, disposed.ChapterId);
        Assert.Equal(library.Id, disposed.LibraryId);

        // Disposed after success: no stale in-memory marker survives the operation.
        Assert.False(_markers.IsChapterMarkedForDeletion(chapter.Id));
        Assert.False(_markers.IsMangaMarkedForDeletion(manga.Id));
        Assert.False(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapterAsync_WhenFileRefused_StillRemovesRowAndRetainsMarkerUntilProcessRestart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("marker_refusal", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        chapter.RelativePath = Path.Combine("..", "outside.cbz");
        await _dbContext.SaveChangesAsync(ct);
        string outsidePath = Path.Combine(_tempRoot, "outside.cbz");
        await WriteFileAsync(outsidePath, "outside-bytes");

        RecordingDeletionMarkerManager recorder = new(_markers);
        ChapterDeletion deletion = new(
            _factory,
            recorder,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        ChapterDeletionResult result = await deletion.DeleteChapterAsync(
            chapter,
            deleteNormal: true,
            deleteUpscaled: false,
            ct
        );

        // The refused-file path still removes the row, but the deletion did not verify complete:
        // the in-process marker scope is retained (publish/rename/merge stay blocked) until the
        // process restarts, because inline deletion has no durable marker to recover through.
        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        ChapterFileDeletionResult file = Assert.Single(result.Files);
        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
        Assert.Equal("outside-bytes", await File.ReadAllTextAsync(outsidePath, ct));
        Assert.False(await _dbContext.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        Assert.Single(recorder.Begins);
        Assert.Empty(recorder.DisposedScopes);
        Assert.True(_markers.IsChapterMarkedForDeletion(chapter.Id));
        Assert.True(_markers.IsMangaMarkedForDeletion(manga.Id));
        Assert.True(_markers.HasAnyActiveMarker);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenMangaRowAbsentAndSnapshotPresent_RecoversFlaggedFilesAndSurvivingRows()
    {
        // The orphan state (a chapter row whose manga row is gone) can only be produced where the
        // provider does not enforce the foreign key; PostgreSQL always enforces it (cascading the
        // chapters with the manga), so the setup is skipped there rather than weakened into a
        // different outcome.
        Assert.SkipWhen(
            TestDatabaseFactory.Backend == TestDatabaseBackend.Postgres,
            "PostgreSQL enforces the manga->chapter foreign key, so the orphan setup cannot exist."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("snapshot_recovery", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        // A second manga in the same library (already tracked by the seeding context): seeded
        // directly so the library is not added twice.
        var otherManga = new Manga
        {
            PrimaryTitle = "Other Manga",
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var otherChapter = new Chapter
        {
            FileName = "other1.cbz",
            RelativePath = Path.Combine("Other Manga", "other1.cbz"),
            Manga = otherManga,
            IsUpscaled = false,
        };
        otherManga.Chapters.Add(otherChapter);
        _dbContext.MangaSeries.Add(otherManga);
        _dbContext.Chapters.Add(otherChapter);
        await _dbContext.SaveChangesAsync(ct);
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        string otherOriginalPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            otherChapter.RelativePath
        );
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");
        await WriteFileAsync(otherOriginalPath, "other-original-bytes");

        MangaDeletionRecoverySnapshot snapshot = new(
            library.Id,
            [
                new MangaDeletionRecoveryChapter(
                    chapter.Id,
                    chapter.RelativePath,
                    chapter.FileName,
                    chapter.IsUpscaled
                ),
            ]
        );

        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            // Microsoft.Data.Sqlite enforces foreign keys by default and the model cascades
            // manga -> chapter, so a plain DELETE would wipe the chapter row too. Turn
            // enforcement off on the open connection for the duration of the delete so the manga
            // row goes and the chapter row survives as an orphan the recovery must remove.
            await other.Database.OpenConnectionAsync(ct);
            await other.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF", ct);
            await other.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"MangaSeries\" WHERE \"Id\" = {manga.Id}",
                ct
            );
            await other.Database.CloseConnectionAsync();
        }

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: true,
            snapshot,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.True(result.Succeeded);
        ChapterDeletionResult chapterResult = Assert.Single(result.Chapters);
        Assert.Equal(chapter.Id, chapterResult.ChapterId);
        Assert.True(chapterResult.RowRemoved);
        Assert.Null(chapterResult.Error);
        Assert.True(chapterResult.Succeeded);
        Assert.Equal(2, chapterResult.Files.Count);
        Assert.All(chapterResult.Files, file =>
            Assert.Equal(ChapterFileDeletionStatus.Deleted, file.Status)
        );

        // The flagged files under the snapshot roots are gone; the other manga's files are not.
        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(upscaledPath));
        Assert.Equal("other-original-bytes", await File.ReadAllTextAsync(otherOriginalPath, ct));

        // The surviving chapter row of the deleted manga is removed; the other manga is untouched.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.False(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == otherChapter.Id, ct));
        Assert.True(await verify.MangaSeries.AnyAsync(m => m.Id == otherManga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenSnapshotLibraryIsMissing_FailsClosedPreservingFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "snapshot_missing_library",
            upscaledAliasOfNotUpscaled: false
        );
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await WriteFileAsync(upscaledPath, "upscaled-bytes");

        MangaDeletionRecoverySnapshot snapshot = new(
            library.Id,
            [
                new MangaDeletionRecoveryChapter(
                    chapter.Id,
                    chapter.RelativePath,
                    chapter.FileName,
                    chapter.IsUpscaled
                ),
            ]
        );

        // The snapshot's library is gone by the time the recovery runs: remove the whole library
        // tree (the cascade takes the manga and chapter rows) after capturing the snapshot.
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            Library? libraryRow = await other.Libraries.FirstOrDefaultAsync(
                l => l.Id == library.Id,
                ct
            );
            Assert.NotNull(libraryRow);
            other.Libraries.Remove(libraryRow);
            await other.SaveChangesAsync(ct);
        }

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: true,
            snapshot,
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.NotNull(result.Error);
        Assert.Contains("library", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no longer exists", result.Error, StringComparison.Ordinal);
        Assert.Contains(library.Id.ToString(), result.Error, StringComparison.Ordinal);

        // Fail closed: every snapshot entry reports its requested file kinds as preserved and no
        // file on disk is touched.
        ChapterDeletionResult chapterResult = Assert.Single(result.Chapters);
        Assert.Equal(chapter.Id, chapterResult.ChapterId);
        Assert.True(chapterResult.RowRemoved);
        Assert.Equal(2, chapterResult.Files.Count);
        Assert.All(chapterResult.Files, file =>
            Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status)
        );
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.Equal("upscaled-bytes", await File.ReadAllTextAsync(upscaledPath, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenSnapshotHasNoChapters_CompletesIdempotentlyWithoutTouchingFiles()
    {
        // The orphan state (a chapter row whose manga row is gone) can only be produced where the
        // provider does not enforce the cascade; PostgreSQL always cascades the chapters with the
        // manga, so the setup is skipped there rather than weakened into a different outcome.
        Assert.SkipWhen(
            TestDatabaseFactory.Backend == TestDatabaseBackend.Postgres,
            "PostgreSQL enforces the manga->chapter foreign key, so the orphan setup cannot exist."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("snapshot_empty", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        // The manga row is gone and the snapshot knows no chapter files: nothing can be attributed
        // to it, so no file is touched. But the chapter row survived the manga removal (the
        // foreign keys were off for the raw delete), so the recovery still removes it and reports
        // the row removal as complete.
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            // Microsoft.Data.Sqlite enforces foreign keys by default and the model cascades
            // manga -> chapter, so a plain DELETE would wipe the chapter row too. Turn
            // enforcement off on the open connection for the duration of the delete so the manga
            // row goes and the chapter row survives as an orphan the recovery must remove.
            await other.Database.OpenConnectionAsync(ct);
            await other.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF", ct);
            await other.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"MangaSeries\" WHERE \"Id\" = {manga.Id}",
                ct
            );
            await other.Database.CloseConnectionAsync();
        }

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: true,
            new MangaDeletionRecoverySnapshot(library.Id, []),
            ct
        );

        Assert.True(result.RowRemoved);
        Assert.Null(result.Error);
        Assert.True(result.Succeeded);
        Assert.Empty(result.Chapters);
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));

        // The surviving chapter row of the absent manga was removed; the file was untouched.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.False(await verify.Chapters.AnyAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenSnapshotRecoveryRowRemovalSaveFails_ReportsRowNotRemovedAndKeepsOrphan()
    {
        // The orphan state (a chapter row whose manga row is gone) can only be produced where the
        // provider does not enforce the cascade; PostgreSQL always cascades the chapters with the
        // manga, so the setup is skipped there rather than weakened into a different outcome.
        Assert.SkipWhen(
            TestDatabaseFactory.Backend == TestDatabaseBackend.Postgres,
            "PostgreSQL enforces the manga->chapter foreign key, so the orphan setup cannot exist."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("snapshot_rowfail", upscaledAliasOfNotUpscaled: false);
        (Manga manga, Chapter chapter) = await SeedMangaAndChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        MangaDeletionRecoverySnapshot snapshot = new(
            library.Id,
            [
                new MangaDeletionRecoveryChapter(
                    chapter.Id,
                    chapter.RelativePath,
                    chapter.FileName,
                    chapter.IsUpscaled
                ),
            ]
        );

        // The manga row is gone but the chapter row survived: turn foreign-key enforcement off
        // for the raw delete so the orphan survives for the recovery to remove.
        await using (ApplicationDbContext other = await _database.CreateContextAsync(ct))
        {
            await other.Database.OpenConnectionAsync(ct);
            await other.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF", ct);
            await other.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"MangaSeries\" WHERE \"Id\" = {manga.Id}",
                ct
            );
            await other.Database.CloseConnectionAsync();
        }

        // Every save throws: the flagged file is still deleted from disk (the orphan row is not
        // in the original archive index because its manga is gone), but the surviving-row removal
        // cannot commit, so the recovery must report the row removal as incomplete.
        var interceptor = new DeleteBeforeSaveInterceptor
        {
            Enabled = true,
            ThrowConcurrency = true,
        };
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            _markers,
            _coordinator,
            NullLogger<ChapterDeletion>.Instance
        );

        MangaDeletionResult result = await deletion.DeleteMangaAsync(
            manga,
            deleteNormal: true,
            deleteUpscaled: false,
            snapshot,
            ct
        );

        Assert.False(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.Contains("could not be removed", result.Error, StringComparison.Ordinal);

        // The flagged file was deleted under the snapshot library's roots ...
        Assert.False(File.Exists(originalPath));
        ChapterDeletionResult chapterResult = Assert.Single(result.Chapters);
        Assert.Equal(chapter.Id, chapterResult.ChapterId);
        ChapterFileDeletionResult file = Assert.Single(chapterResult.Files);
        Assert.Equal(ChapterDeletionFileKind.Normal, file.Kind);
        Assert.Equal(ChapterFileDeletionStatus.Deleted, file.Status);

        // ... but the failing row-removal save left the orphan chapter row behind.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == manga.Id, ct));
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteMangaAsync_WhenSnapshotPathIsAnotherChaptersLiveOriginal_RefusesAndPreservesFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("snapshot_collision", upscaledAliasOfNotUpscaled: false);
        // The unique chapter index is (RelativePath, MangaId), so two different mangas of one
        // library may legitimately share a relative path. The deleted manga's snapshot points
        // at the same path another live chapter's original occupies.
        string sharedRelativePath = Path.Combine("Test Manga", "chapter1.cbz");

        var otherManga = new Manga
        {
            PrimaryTitle = "Other Manga",
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var liveChapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = sharedRelativePath,
            Manga = otherManga,
            IsUpscaled = false,
        };
        otherManga.Chapters.Add(liveChapter);
        var deletedManga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var deletedChapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = sharedRelativePath,
            Manga = deletedManga,
            IsUpscaled = false,
        };
        deletedManga.Chapters.Add(deletedChapter);
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            db.Libraries.Add(library);
            db.MangaSeries.AddRange(otherManga, deletedManga);
            db.Chapters.AddRange(liveChapter, deletedChapter);
            await db.SaveChangesAsync(ct);
        }

        string liveOriginalPath = Path.Combine(library.NotUpscaledLibraryPath, sharedRelativePath);
        await WriteFileAsync(liveOriginalPath, "live-original-bytes");

        // The captured DeleteMangaTask payload snapshot: the file identities the interrupted
        // deletion left behind (the source of truth for recovery, not a marker table).
        MangaDeletionRecoverySnapshot snapshot = new(
            library.Id,
            [
                new MangaDeletionRecoveryChapter(
                    deletedChapter.Id,
                    sharedRelativePath,
                    deletedChapter.FileName,
                    deletedChapter.IsUpscaled
                ),
            ]
        );

        // Simulate the interrupted deletion: the deleted manga's row and its chapter row are
        // gone (children first so the removal is valid under enforced foreign keys).
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Manga? row = await db
                .MangaSeries.Include(m => m.Chapters)
                .FirstOrDefaultAsync(m => m.Id == deletedManga.Id, ct);
            Assert.NotNull(row);
            db.Chapters.RemoveRange(row.Chapters);
            db.MangaSeries.Remove(row);
            await db.SaveChangesAsync(ct);
        }

        MangaDeletionResult result = await _deletion.DeleteMangaAsync(
            new Manga { Id = deletedManga.Id },
            deleteNormal: true,
            deleteUpscaled: false,
            snapshot,
            ct
        );

        // Recovery must refuse to delete the file: it is another (live) chapter's recorded
        // original, and the snapshot deletion does not target its owner's original.
        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        ChapterDeletionResult chapterResult = Assert.Single(result.Chapters);
        Assert.Equal(deletedChapter.Id, chapterResult.ChapterId);
        ChapterFileDeletionResult file = Assert.Single(chapterResult.Files);
        Assert.Equal(ChapterDeletionFileKind.Normal, file.Kind);
        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
        Assert.Equal("live-original-bytes", await File.ReadAllTextAsync(liveOriginalPath, ct));

        // The live chapter is untouched; the deleted manga's rows are gone.
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.True(await verify.Chapters.AnyAsync(c => c.Id == liveChapter.Id, ct));
        Assert.False(await verify.MangaSeries.AnyAsync(m => m.Id == deletedManga.Id, ct));
    }

    private ApplicationDbContext CreateYieldingContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _database.Configure(optionsBuilder);
        optionsBuilder.AddInterceptors(new YieldingCommandInterceptor());
        return new ApplicationDbContext(optionsBuilder.Options);
    }

    /// <summary>
    /// Runs a synchronous deletion on a dedicated thread whose SynchronizationContext never pumps,
    /// mirroring a Blazor renderer dispatcher thread blocked inside a synchronous UI handler. Any
    /// async continuation posted back to that context cannot run, so the call only completes when
    /// the deletion runs its async database work off the caller's synchronization context.
    /// </summary>
    private static void RunUnderBlockingSynchronizationContext(Action action, string operation)
    {
        var syncContext = new NonPumpingSynchronizationContext();
        Exception? failure = null;
        using var completed = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
                completed.Set();
            }
        })
        {
            IsBackground = true,
            Name = $"BlockingSyncContext-{operation}",
        };
        thread.Start();

        Assert.True(
            completed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
            $"{operation} deadlocked on the caller's SynchronizationContext and did not complete within 10 seconds."
        );
        Assert.Null(failure);
    }

    private sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _posted =
            new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            // Queue without executing: the owning thread is blocked inside the synchronous call,
            // so this models a UI dispatcher that cannot pump until the handler returns.
            _posted.Enqueue((d, state));
        }
    }

    private sealed class YieldingCommandInterceptor : DbCommandInterceptor
    {
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            // Force a genuine async continuation so it must be posted to the current
            // SynchronizationContext; SQLite otherwise completes some commands synchronously.
            await Task.Yield();
            return result;
        }
    }

    /// <summary>
    ///     Deletes requested chapter or manga rows with raw provider-neutral SQL right before a
    ///     <c>SaveChanges</c> runs, reproducing the "row vanished after the fresh load" race that
    ///     makes EF throw <see cref="DbUpdateConcurrencyException" />. With
    ///     <see cref="ThrowConcurrency" /> every save throws without deleting anything, which models
    ///     a conflict that can never make progress.
    /// </summary>
    private sealed class DeleteBeforeSaveInterceptor : SaveChangesInterceptor
    {
        private int _triggered;

        public bool Enabled { get; set; }

        public bool ThrowConcurrency { get; set; }

        public int TriggerCount => Volatile.Read(ref _triggered);

        public List<int> ChapterIdsToDelete { get; } = [];

        public List<int> MangaIdsToDelete { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Enabled && ThrowConcurrency)
            {
                throw new DbUpdateConcurrencyException("Simulated concurrency conflict.");
            }

            if (
                Enabled
                && eventData.Context is { } context
                && Interlocked.Exchange(ref _triggered, 1) == 0
            )
            {
                foreach (int id in ChapterIdsToDelete)
                {
                    await context.Database.ExecuteSqlRawAsync(
                        "DELETE FROM \"Chapters\" WHERE \"Id\" = {0}",
                        new object[] { id },
                        cancellationToken
                    );
                }

                foreach (int id in MangaIdsToDelete)
                {
                    await context.Database.ExecuteSqlRawAsync(
                        "DELETE FROM \"MangaSeries\" WHERE \"Id\" = {0}",
                        new object[] { id },
                        cancellationToken
                    );
                }
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    ///     One observed <c>SaveChanges</c>: the tracked chapter's id and IsUpscaled value at save
    ///     time, whether the deletion markers were live and whether the library gate was held.
    /// </summary>
    /// <param name="ChapterId">Id of the modified chapter entry, when one was tracked.</param>
    /// <param name="ChapterIsUpscaled">
    ///     The chapter's IsUpscaled value as tracked at save time — the flag clear must already be
    ///     reflected here for the flag-clear save.
    /// </param>
    /// <param name="ChapterMarked">True when the chapter had a live deletion marker.</param>
    /// <param name="MangaMarked">True when the chapter's manga had a live deletion marker.</param>
    /// <param name="GateHeld">
    ///     True when both library roots were gate-tracked (a mutation session held the gate).
    /// </param>
    private sealed record SaveObservation(
        int? ChapterId,
        bool? ChapterIsUpscaled,
        bool ChapterMarked,
        bool MangaMarked,
        bool GateHeld
    );

    /// <summary>
    ///     Records a <see cref="SaveObservation" /> for every <c>SaveChanges</c> the deletion
    ///     service runs, so a test can pin WHEN the flag-clear save happens relative to the
    ///     deletion marker scope and the library mutation gate: it must run while the markers are
    ///     live and the gate is held, i.e. the whole file+metadata mutation stays inside both.
    /// </summary>
    private sealed class SaveObservationInterceptor(
        DeletionMarkerService markers,
        string? notUpscaledRoot,
        string? upscaledRoot
    ) : SaveChangesInterceptor
    {
        public List<SaveObservation> Observations { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Chapter? modified = eventData
                .Context?.ChangeTracker.Entries<Chapter>()
                .Where(entry => entry.State == EntityState.Modified)
                .Select(entry => entry.Entity)
                .SingleOrDefault();
            int mangaId = modified?.Manga?.Id ?? -1;
            Observations.Add(
                new SaveObservation(
                    modified?.Id,
                    modified?.IsUpscaled,
                    markers.IsChapterMarkedForDeletion(modified?.Id ?? -1),
                    markers.IsMangaMarkedForDeletion(mangaId),
                    LibraryArchiveMutationGate.IsTracked(notUpscaledRoot)
                        && LibraryArchiveMutationGate.IsTracked(upscaledRoot)
                )
            );
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    ///     An <see cref="IDeletionMarkerManager" /> that delegates to a real
    ///     <see cref="DeletionMarkerService" /> while recording the arguments (and the marker
    ///     visibility right after opening) of every <see cref="BeginChapterDeletion" /> call and
    ///     the identity of every scope disposal, so a test can assert the inline chapter-deletion
    ///     scope was opened with the right identity and either disposed again or retained. The
    ///     optional lifecycle hooks let a test observe the live state (markers, library gate,
    ///     files) at the exact moment the scope opens and at the moment it starts disposing.
    /// </summary>
    private sealed class RecordingDeletionMarkerManager(DeletionMarkerService inner)
        : IDeletionMarkerManager
    {
        public List<(
            int MangaId,
            int ChapterId,
            int LibraryId,
            bool ChapterMarked,
            bool MangaMarked
        )> Begins { get; } = [];

        /// <summary>
        ///     The identity of every scope disposal, in disposal order. A retained scope (an
        ///     incomplete deletion) never appears here; a scope disposed twice appears twice.
        /// </summary>
        public List<(int MangaId, int ChapterId, int LibraryId)> DisposedScopes { get; } = [];

        /// <summary>
        ///     Invoked right after a marker scope was opened, while the markers it activated are
        ///     still live, so a test can observe the surrounding state at scope-open time.
        /// </summary>
        public Action<int, int, int>? OnScopeBeginning { get; set; }

        /// <summary>
        ///     Invoked at the start of every scope disposal, BEFORE the inner marker is removed,
        ///     so a test can observe the still-live markers and the surrounding state (e.g. the
        ///     library gate still held) at scope-dispose time.
        /// </summary>
        public Action<int, int, int>? OnScopeDisposing { get; set; }

        public void MarkMangaForDeletion(
            int taskId,
            int mangaId,
            int? libraryId = null,
            IReadOnlyCollection<int>? chapterIds = null
        ) => inner.MarkMangaForDeletion(taskId, mangaId, libraryId, chapterIds);

        public void UnmarkMangaForDeletion(int taskId) => inner.UnmarkMangaForDeletion(taskId);

        public void SeedMangaDeletionTasks(IEnumerable<MangaDeletionTaskMarkerSeed> activeTasks) =>
            inner.SeedMangaDeletionTasks(activeTasks);

        public IDisposable BeginChapterDeletion(int mangaId, int chapterId, int libraryId)
        {
            IDisposable scope = inner.BeginChapterDeletion(mangaId, chapterId, libraryId);
            Begins.Add(
                (
                    mangaId,
                    chapterId,
                    libraryId,
                    inner.IsChapterMarkedForDeletion(chapterId),
                    inner.IsMangaMarkedForDeletion(mangaId)
                )
            );
            OnScopeBeginning?.Invoke(mangaId, chapterId, libraryId);
            return new RecordingScope(scope, mangaId, chapterId, libraryId, DisposedScopes, this);
        }

        public void Clear() => inner.Clear();

        /// <summary>
        ///     Records the scope identity on every disposal and disposes the inner scope exactly
        ///     once, so a double disposal stays visible in <see cref="DisposedScopes" /> while the
        ///     inner marker removal is never repeated. <see cref="OnScopeDisposing" /> fires at
        ///     the start of every disposal, before the inner marker is removed.
        /// </summary>
        private sealed class RecordingScope(
            IDisposable inner,
            int mangaId,
            int chapterId,
            int libraryId,
            List<(int MangaId, int ChapterId, int LibraryId)> disposedScopes,
            RecordingDeletionMarkerManager owner
        ) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                owner.OnScopeDisposing?.Invoke(mangaId, chapterId, libraryId);
                disposedScopes.Add((mangaId, chapterId, libraryId));
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    inner.Dispose();
                }
            }
        }
    }

    private Library CreateLibrary(string name, bool upscaledAliasOfNotUpscaled)
    {
        string notUpscaledRoot = Path.Combine(_tempRoot, $"{name}_not_{Guid.NewGuid():N}");
        string upscaledRoot = upscaledAliasOfNotUpscaled
            ? notUpscaledRoot
            : Path.Combine(_tempRoot, $"{name}_up_{Guid.NewGuid():N}");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        return new Library
        {
            Name = name,
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
    }

    private async Task<(Manga Manga, Chapter Chapter)> SeedMangaAndChapterAsync(
        Library library,
        string mangaTitle,
        string fileName,
        bool isUpscaled,
        ApplicationDbContext? dbContext = null
    )
    {
        dbContext ??= _dbContext;
        var manga = new Manga
        {
            PrimaryTitle = mangaTitle,
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter = new Chapter
        {
            FileName = fileName,
            RelativePath = Path.Combine(mangaTitle, fileName),
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
        manga.Chapters.Add(chapter);
        dbContext.Libraries.Add(library);
        dbContext.MangaSeries.Add(manga);
        dbContext.Chapters.Add(chapter);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (manga, chapter);
    }

    private static async Task WriteFileAsync(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
    }
}
