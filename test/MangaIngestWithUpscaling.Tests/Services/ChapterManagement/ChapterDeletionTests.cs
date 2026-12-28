using System.Collections.Concurrent;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

public class ChapterDeletionTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ApplicationDbContext _dbContext;
    private readonly TestDbContextFactory _factory;
    private readonly string _tempRoot;
    private readonly ChapterDeletion _deletion;

    public ChapterDeletionTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _factory = new TestDbContextFactory(_database);
        _tempRoot = Directory.CreateTempSubdirectory().FullName;
        _deletion = new ChapterDeletion(_factory, Substitute.For<ILogger<ChapterDeletion>>());
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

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

        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, new YieldingCommandInterceptor()),
            Substitute.For<ILogger<ChapterDeletion>>()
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

        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, new YieldingCommandInterceptor()),
            Substitute.For<ILogger<ChapterDeletion>>()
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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
        );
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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, new YieldingCommandInterceptor()),
            Substitute.For<ILogger<ChapterDeletion>>()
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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
        );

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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
        );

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
        (_, Chapter chapter) = await SeedMangaAndChapterAsync(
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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
        );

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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
        );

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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
        );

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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, interceptor),
            Substitute.For<ILogger<ChapterDeletion>>()
        );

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
        var deletion = new ChapterDeletion(
            new TestDbContextFactory(_database, observer),
            Substitute.For<ILogger<ChapterDeletion>>()
        );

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
