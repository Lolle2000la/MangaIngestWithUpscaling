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
    private readonly string _tempRoot;
    private readonly ChapterDeletion _deletion;

    public ChapterDeletionTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _tempRoot = Directory.CreateTempSubdirectory().FullName;
        _deletion = new ChapterDeletion(_dbContext, Substitute.For<ILogger<ChapterDeletion>>());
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

        var deletion = new ChapterDeletion(db, Substitute.For<ILogger<ChapterDeletion>>());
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

        var deletion = new ChapterDeletion(db, Substitute.For<ILogger<ChapterDeletion>>());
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
                command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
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

        var deletion = new ChapterDeletion(db, Substitute.For<ILogger<ChapterDeletion>>());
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
        var deletion = new ChapterDeletion(db, Substitute.For<ILogger<ChapterDeletion>>());

        MangaDeletionResult result = await deletion.DeleteMangaAsync(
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
        var deletion = new ChapterDeletion(db, Substitute.For<ILogger<ChapterDeletion>>());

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
