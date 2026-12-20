using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

public class MangaMetadataChangerChapterRenameTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempDir;

    public MangaMetadataChangerChapterRenameTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempDir = Directory.CreateTempSubdirectory("metadata-chapter-rename-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WithUpscaled_MovesBothFilesUpdatesRowAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = CreateLibrary();
        Manga manga = CreateManga(library, "Test Title");
        Chapter chapter = CreateChapter(manga, "old.cbz", isUpscaled: true);
        manga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        var notifier = Substitute.For<IChapterChangedNotifier>();
        notifier.Notify(Arg.Any<Chapter>(), Arg.Any<bool>()).Returns(Task.CompletedTask);
        MangaMetadataChanger changer = CreateChanger(db, notifier: notifier);
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        ChapterRenameResult result = await changer.RenameChapterFileAsync(chapter, newFileName, ct);

        Assert.True(result.Succeeded, result.Reason);
        Assert.True(result.OriginalMoved);
        Assert.True(result.UpscaledMoved);
        Assert.True(result.RowUpdated);
        Assert.False(File.Exists(oldOriginal));
        Assert.False(File.Exists(oldUpscaled));
        Assert.True(File.Exists(newOriginal));
        Assert.True(File.Exists(newUpscaled));
        Assert.Equal(newFileName, chapter.FileName);
        Assert.Equal(newRelative, chapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(newFileName, stored.FileName);
            Assert.Equal(newRelative, stored.RelativePath);
        }

        Assert.True(
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            ) > versionBefore
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        await notifier.Received(1).Notify(chapter, false);
        await notifier.Received(1).Notify(chapter, true);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WithTargetConflict_RefusesPreservesFilesAndRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = CreateLibrary();
        Manga manga = CreateManga(library, "Test Title");
        Chapter chapter = CreateChapter(manga, "old.cbz", isUpscaled: true);
        manga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "conflict.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        CreateCbz(newOriginal, ["001.png"], ComicInfoXml("Test Title", "Existing", "1"));
        byte[] existingTargetBytes = await File.ReadAllBytesAsync(newOriginal, ct);
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(chapter, newFileName, ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.Equal(existingTargetBytes, await File.ReadAllBytesAsync(newOriginal, ct));
        Assert.Equal("old.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("Test Title", "old.cbz"), chapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(Path.Combine("Test Title", "old.cbz"), stored.RelativePath);
        }

        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenTargetIsAliasOfSource_RefusesWithoutMutation()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = CreateLibrary();
        Manga manga = CreateManga(library, "Test Title");
        Chapter chapter = CreateChapter(manga, "old.cbz", isUpscaled: false);
        manga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "alias.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        try
        {
            File.CreateSymbolicLink(newOriginal, oldOriginal);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(chapter, newFileName, ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(newOriginal));
        Assert.Equal("old.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("Test Title", "old.cbz"), chapter.RelativePath);
        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenFreshSnapshotIsStale_RefusesPreservesFilesAndRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter chapter;
        string oldOriginal;
        string oldUpscaled;
        string?[] roots = [];
        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            library = CreateLibrary();
            manga = CreateManga(library, "Test Title");
            chapter = CreateChapter(manga, "old.cbz", isUpscaled: true);
            manga.Chapters.Add(chapter);
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            seed.Chapters.Add(chapter);
            await seed.SaveChangesAsync(ct);
        }

        roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));

        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        MangaMetadataChanger changer = CreateChanger(db);
        interceptor.Enabled = true;

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            "renamed.cbz",
            ct
        );

        Assert.True(interceptor.TriggerCount >= 1);
        Assert.False(result.Succeeded);
        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(
            File.Exists(
                Path.Combine(
                    library.NotUpscaledLibraryPath,
                    ChapterArchivePath.Relative("Test Title", "renamed.cbz")
                )
            )
        );
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(Path.Combine("Test Title", "old.cbz"), trackedChapter.RelativePath);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal("old.cbz", stored.FileName);
        Assert.Equal(Path.Combine("Test Title", "old.cbz"), stored.RelativePath);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad/name.cbz")]
    [InlineData("bad\\name.cbz")]
    [Trait("Category", "Unit")]
    public async Task RenameChapterFileAsync_WithInvalidFileName_ReturnsInvalidFileNameWithoutMutation(
        string newFileName
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = CreateLibrary();
        Manga manga = CreateManga(library, "Test Title");
        Chapter chapter = CreateChapter(manga, "old.cbz", isUpscaled: false);
        manga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(chapter, newFileName, ct);

        Assert.Equal(ChapterRenameStatus.InvalidFileName, result.Status);
        Assert.False(result.Succeeded);
        Assert.True(File.Exists(oldOriginal));
        Assert.Equal("old.cbz", chapter.FileName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenUpscaledMoveFails_RollsBackOriginalAndKeepsRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library library = CreateLibrary();
        Manga manga = CreateManga(library, "Test Title");
        Chapter chapter = CreateChapter(manga, "old.cbz", isUpscaled: true);
        manga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "failupscale.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        var fileSystem = new FailingMoveFileSystem
        {
            ShouldFailMove = (_, destination, _) => PathEquals(destination, newUpscaled),
        };
        MangaMetadataChanger changer = CreateChanger(db, fileSystem: fileSystem);
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        ChapterRenameResult result = await changer.RenameChapterFileAsync(chapter, newFileName, ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ChapterRenameStatus.UpscaledMoveFailed, result.Status);
        Assert.True(result.OriginalMoved);
        Assert.True(result.RolledBack);
        Assert.False(result.RollbackFailed);
        Assert.True(File.Exists(oldOriginal));
        Assert.False(File.Exists(newOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(newUpscaled));
        Assert.Equal("old.cbz", chapter.FileName);
        Assert.Equal(Path.Combine("Test Title", "old.cbz"), chapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(Path.Combine("Test Title", "old.cbz"), stored.RelativePath);
        }

        Assert.True(
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            ) > versionBefore
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    private MangaMetadataChanger CreateChanger(
        ApplicationDbContext db,
        IFileSystem? fileSystem = null,
        IChapterChangedNotifier? notifier = null
    )
    {
        IFileSystem effectiveFileSystem = fileSystem ?? new GenericFileSystem();
        var metadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        return new MangaMetadataChanger(
            metadata,
            db,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            Substitute.For<ITaskQueue>(),
            effectiveFileSystem,
            notifier ?? Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>()
        );
    }

    private Library CreateLibrary()
    {
        string notUpscaledPath = Path.Combine(_tempDir, $"not_{Guid.NewGuid():N}");
        string upscaledPath = Path.Combine(_tempDir, $"up_{Guid.NewGuid():N}");
        Directory.CreateDirectory(notUpscaledPath);
        Directory.CreateDirectory(upscaledPath);
        return new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = notUpscaledPath,
            UpscaledLibraryPath = upscaledPath,
        };
    }

    private static Manga CreateManga(Library library, string title) =>
        new()
        {
            PrimaryTitle = title,
            Library = library,
            Chapters = [],
            OtherTitles = [],
        };

    private static Chapter CreateChapter(Manga manga, string fileName, bool isUpscaled)
    {
        return new Chapter
        {
            FileName = fileName,
            RelativePath = Path.Combine(manga.PrimaryTitle, fileName),
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
    }

    private static string ComicInfoXml(string? series, string? title, string? number)
    {
        var root = new XElement("ComicInfo");
        if (series is not null)
        {
            root.Add(new XElement("Series", series));
        }

        if (title is not null)
        {
            root.Add(new XElement("Title", title));
        }

        if (number is not null)
        {
            root.Add(new XElement("Number", number));
        }

        return new XDocument(root).ToString(SaveOptions.DisableFormatting);
    }

    private static void CreateCbz(string path, IReadOnlyList<string> pages, string? comicInfoXml)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (string page in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(page);
            using Stream entryStream = entry.Open();
            entryStream.Write([1, 2, 3]);
        }

        if (comicInfoXml is not null)
        {
            ZipArchiveEntry entry = archive.CreateEntry("ComicInfo.xml");
            using Stream entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(comicInfoXml));
        }
    }

    private static bool PathEquals(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );

    private sealed class FailingMoveFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Func<string, string, bool, bool>? ShouldFailMove { get; set; }

        public void Move(string sourceFileName, string destFileName) =>
            MoveCore(sourceFileName, destFileName, overwrite: false, twoArgument: true);

        public void Move(string sourceFileName, string destFileName, bool overwrite) =>
            MoveCore(sourceFileName, destFileName, overwrite, twoArgument: false);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);

        private void MoveCore(
            string sourceFileName,
            string destFileName,
            bool overwrite,
            bool twoArgument
        )
        {
            if (ShouldFailMove?.Invoke(sourceFileName, destFileName, overwrite) == true)
            {
                throw new IOException("injected move failure");
            }

            if (twoArgument)
            {
                _inner.Move(sourceFileName, destFileName);
            }
            else
            {
                _inner.Move(sourceFileName, destFileName, overwrite);
            }
        }
    }
}
