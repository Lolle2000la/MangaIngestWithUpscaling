using System.Data.Common;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenOriginalMoveIsAmbiguous_RollsBackWithDerivedSnapshotAndDoesNotEnqueueRecovery()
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
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        var fileSystem = new FailingMoveFileSystem
        {
            // The original move physically moves the archive and then fails: an ambiguous outcome
            // the working snapshot no longer describes.
            FailAfterMove = (_, destination, _) => PathEquals(destination, newOriginal),
        };
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        MangaMetadataChanger changer = CreateChanger(db, fileSystem, taskQueue: taskQueue);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(chapter, newFileName, ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ChapterRenameStatus.OriginalMoveFailed, result.Status);
        Assert.True(result.OriginalMoved);
        Assert.True(result.RolledBack);
        Assert.False(result.RollbackFailed);
        // The rollback derived a snapshot for the ambiguous state and moved the archive back.
        Assert.True(File.Exists(oldOriginal));
        Assert.False(File.Exists(newOriginal));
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

        // A verified rollback restored the pre-rename file system: no integrity recovery needed.
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenRollbackMoveAlsoFails_EnqueuesIntegrityRecoveryAndPreservesArchive()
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
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        var fileSystem = new FailingMoveFileSystem
        {
            FailAfterMove = (_, destination, _) => PathEquals(destination, newOriginal),
            // The rollback move back to the source path also fails.
            ShouldFailMove = (_, destination, _) => PathEquals(destination, oldOriginal),
        };
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        MangaMetadataChanger changer = CreateChanger(db, fileSystem, taskQueue: taskQueue);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(chapter, newFileName, ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ChapterRenameStatus.OriginalMoveFailed, result.Status);
        Assert.True(result.OriginalMoved);
        Assert.False(result.RolledBack);
        Assert.True(result.RollbackFailed);
        // Fail closed: the archive is preserved at the target and absent from the source.
        Assert.True(File.Exists(newOriginal));
        Assert.False(File.Exists(oldOriginal));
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

        // The rollback could not restore the pre-rename state: integrity recovery is enqueued once.
        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenCancelledDuringUpscaledMoveAndRollbackFails_EnqueuesIntegrityRecoveryOnceAndPreservesArchives()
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

        using CancellationTokenSource cts = new();
        var fileSystem = new FailingMoveFileSystem
        {
            // The rollback move of the original archive back to the source path fails.
            ShouldFailMove = (_, destination, _) => PathEquals(destination, oldOriginal),
        };
        // The upscaled reconciliation reads a differing series, so the boundary takes the write
        // path; the metadata write hook cancels the rename token and throws OCE after the
        // original archive has moved and before the upscaled archive has moved.
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata("Old Series", "Chapter 1", "1")));
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        MangaMetadataChanger changer = CreateChanger(
            db,
            fileSystem,
            taskQueue: taskQueue,
            metadata: metadata
        );

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            changer.RenameChapterFileAsync(chapter, newFileName, cts.Token)
        );

        // The rollback could not restore the moved original archive: recovery is enqueued once.
        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
        // Fail closed: the moved original is preserved at the target and the upscaled archive,
        // which never moved, is preserved at the source. Nothing was deleted.
        Assert.False(File.Exists(oldOriginal));
        Assert.True(File.Exists(newOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(newUpscaled));
        // The cancellation escaped before the row save: the row is untouched and fail-closed.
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

        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.NotUpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenCancelledDuringRowSaveAndRollbackFails_EnqueuesIntegrityRecoveryOnceAndPreservesArchives()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter chapter;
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);

        using CancellationTokenSource cts = new();
        var interceptor = new FailingChapterUpdateInterceptor
        {
            // The chapter row UPDATE cancels the rename token and throws OCE after both moves.
            ExceptionFactory = () =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            },
        };
        var fileSystem = new FailingMoveFileSystem
        {
            // Both rollback moves back to the source paths fail.
            ShouldFailMove = (_, destination, _) =>
                PathEquals(destination, oldOriginal) || PathEquals(destination, oldUpscaled),
        };
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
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
        MangaMetadataChanger changer = CreateChanger(db, fileSystem, taskQueue: taskQueue);
        interceptor.Enabled = true;

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            changer.RenameChapterFileAsync(trackedChapter, newFileName, cts.Token)
        );

        Assert.Equal(1, interceptor.TriggerCount);
        // The rollback could not restore either moved archive: recovery is enqueued once.
        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
        // Fail closed: both moved archives are preserved at the targets. Nothing was deleted.
        Assert.True(File.Exists(newOriginal));
        Assert.False(File.Exists(oldOriginal));
        Assert.True(File.Exists(newUpscaled));
        Assert.False(File.Exists(oldUpscaled));
        // The cancelled UPDATE never reached the database: the stored row is unchanged.
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(oldRelative, stored.RelativePath);
        }

        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.NotUpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenCancelledDuringRowSaveAndRollbackSucceeds_RestoresArchivesWithoutEnqueueingRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter chapter;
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);

        using CancellationTokenSource cts = new();
        var interceptor = new FailingChapterUpdateInterceptor
        {
            // The chapter row UPDATE cancels the rename token and throws OCE after both moves.
            ExceptionFactory = () =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            },
        };
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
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
        MangaMetadataChanger changer = CreateChanger(db, taskQueue: taskQueue);
        interceptor.Enabled = true;

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            changer.RenameChapterFileAsync(trackedChapter, newFileName, cts.Token)
        );

        Assert.Equal(1, interceptor.TriggerCount);
        // The rollback restored both archives: the file system is back to the pre-rename state,
        // so no integrity recovery may be enqueued.
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(newOriginal));
        Assert.False(File.Exists(newUpscaled));
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(oldRelative, stored.RelativePath);
        }

        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.NotUpscaledLibraryPath));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenCancelledDuringOwnedTitleLoadAndRollbackSucceeds_RestoresOriginalWithoutEnqueueingRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(fixture.Library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(fixture.Library.UpscaledLibraryPath!, newRelative);

        using CancellationTokenSource cts = new();
        bool originalMoved = false;
        var fileSystem = new FailingMoveFileSystem
        {
            // The gate opens once the original archive has physically moved to the target.
            AfterMove = (_, destination) =>
            {
                if (PathEquals(destination, newOriginal))
                {
                    originalMoved = true;
                }
            },
        };
        var interceptor = new CancelOnOwnedTitlesQueryInterceptor(() => originalMoved, cts);
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        MangaMetadataChanger changer = CreateChanger(db, fileSystem, taskQueue: taskQueue);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            changer.RenameChapterFileAsync(trackedChapter, newFileName, cts.Token)
        );

        // The cancellation escaped from the owned-title query after the original move. The
        // rollback restored the archive, so the file system is back to its pre-rename state and
        // no integrity recovery may be enqueued.
        Assert.True(originalMoved);
        Assert.True(interceptor.Triggered);
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        Assert.True(File.Exists(fixture.OldOriginal));
        Assert.False(File.Exists(newOriginal));
        // The upscaled archive never moved: it is preserved at its source.
        Assert.True(File.Exists(fixture.OldUpscaled));
        Assert.False(File.Exists(newUpscaled));
        // The cancellation escaped before the row save: the row is untouched.
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(fixture.OldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == fixture.Chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(fixture.OldRelative, stored.RelativePath);
        }

        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.UpscaledLibraryPath));
        Assert.Equal(
            0,
            LibraryArchiveMutationGate.ReferencesFor(fixture.Library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            0,
            LibraryArchiveMutationGate.ReferencesFor(fixture.Library.UpscaledLibraryPath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenCancelledDuringOwnedTitleLoadAndRollbackFails_EnqueuesIntegrityRecoveryOnceAndPreservesOriginal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(fixture.Library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(fixture.Library.UpscaledLibraryPath!, newRelative);

        using CancellationTokenSource cts = new();
        bool originalMoved = false;
        var fileSystem = new FailingMoveFileSystem
        {
            // The gate opens once the original archive has physically moved to the target.
            AfterMove = (_, destination) =>
            {
                if (PathEquals(destination, newOriginal))
                {
                    originalMoved = true;
                }
            },
            // The rollback move of the original archive back to the source path fails.
            ShouldFailMove = (_, destination, _) => PathEquals(destination, fixture.OldOriginal),
        };
        var interceptor = new CancelOnOwnedTitlesQueryInterceptor(() => originalMoved, cts);
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        MangaMetadataChanger changer = CreateChanger(db, fileSystem, taskQueue: taskQueue);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            changer.RenameChapterFileAsync(trackedChapter, newFileName, cts.Token)
        );

        // The rollback could not restore the moved original archive: recovery is enqueued exactly
        // once and the archive is preserved fail-closed at the target.
        Assert.True(originalMoved);
        Assert.True(interceptor.Triggered);
        await AssertPendingRecoveryCountAsync(fixture.Library.Id, 1, ct);
        Assert.True(File.Exists(newOriginal));
        Assert.False(File.Exists(fixture.OldOriginal));
        // The upscaled archive never moved: it is preserved at its source.
        Assert.True(File.Exists(fixture.OldUpscaled));
        Assert.False(File.Exists(newUpscaled));
        // The cancellation escaped before the row save: the row is untouched.
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(fixture.OldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == fixture.Chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(fixture.OldRelative, stored.RelativePath);
        }

        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.UpscaledLibraryPath));
        Assert.Equal(
            0,
            LibraryArchiveMutationGate.ReferencesFor(fixture.Library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            0,
            LibraryArchiveMutationGate.ReferencesFor(fixture.Library.UpscaledLibraryPath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenChapterIsDetached_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter chapter;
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);

        var detachedLibrary = new Library
        {
            Id = library.Id,
            Name = library.Name,
            NotUpscaledLibraryPath = library.NotUpscaledLibraryPath,
            UpscaledLibraryPath = library.UpscaledLibraryPath,
        };
        var detachedManga = new Manga
        {
            Id = manga.Id,
            LibraryId = detachedLibrary.Id,
            PrimaryTitle = "Test Title",
            Library = detachedLibrary,
            Chapters = [],
            OtherTitles = [],
        };
        var detachedChapter = new Chapter
        {
            Id = chapter.Id,
            MangaId = detachedManga.Id,
            Manga = detachedManga,
            FileName = "old.cbz",
            RelativePath = oldRelative,
            IsUpscaled = true,
        };

        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Assert.Equal(EntityState.Detached, db.Entry(detachedChapter).State);
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            detachedChapter,
            newFileName,
            ct
        );

        Assert.Equal(ChapterRenameStatus.DetachedEntity, result.Status);
        Assert.False(result.Succeeded);
        Assert.False(result.OriginalMoved);
        Assert.False(result.UpscaledMoved);
        Assert.False(result.RowUpdated);
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(newOriginal));
        Assert.False(File.Exists(newUpscaled));
        Assert.Equal("old.cbz", detachedChapter.FileName);
        Assert.Equal(oldRelative, detachedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(oldRelative, stored.RelativePath);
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
    public async Task RenameChapterFileAsync_WhenMangaGraphIsDetached_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter chapter;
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db.Chapters.FirstAsync(c => c.Id == chapter.Id, ct);
        var detachedLibrary = new Library
        {
            Id = library.Id,
            Name = library.Name,
            NotUpscaledLibraryPath = library.NotUpscaledLibraryPath,
            UpscaledLibraryPath = library.UpscaledLibraryPath,
        };
        var detachedManga = new Manga
        {
            Id = manga.Id,
            LibraryId = detachedLibrary.Id,
            PrimaryTitle = "Test Title",
            Library = detachedLibrary,
            Chapters = [],
            OtherTitles = [],
        };
        Assert.Equal(EntityState.Detached, db.Entry(detachedManga).State);
        trackedChapter.Manga = detachedManga;

        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            newFileName,
            ct
        );

        Assert.Equal(ChapterRenameStatus.DetachedEntity, result.Status);
        Assert.False(result.Succeeded);
        Assert.False(result.OriginalMoved);
        Assert.False(result.UpscaledMoved);
        Assert.False(result.RowUpdated);
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(newOriginal));
        Assert.False(File.Exists(newUpscaled));
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(oldRelative, stored.RelativePath);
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
    public async Task RenameChapterFileAsync_WhenChapterIsTrackedAsDeleted_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        long versionBefore = MutationGateTestSupport.Version(
            fixture.Library.NotUpscaledLibraryPath,
            fixture.Library.UpscaledLibraryPath
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db.Chapters.FirstAsync(c => c.Id == fixture.Chapter.Id, ct);
        db.Chapters.Remove(trackedChapter);
        Assert.Equal(EntityState.Deleted, db.Entry(trackedChapter).State);
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            "renamed.cbz",
            ct
        );

        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        await AssertRefusalTouchesNothingAsync(fixture, result, "renamed.cbz", versionBefore, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenMangaIsTrackedAsDeleted_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        long versionBefore = MutationGateTestSupport.Version(
            fixture.Library.NotUpscaledLibraryPath,
            fixture.Library.UpscaledLibraryPath
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        db.Entry(trackedManga).State = EntityState.Deleted;
        // Marking the principal deleted cascades to its tracked chapter; restore the chapter to
        // an existing state so the manga guard itself is exercised.
        db.Entry(trackedChapter).State = EntityState.Unchanged;
        Assert.Equal(EntityState.Deleted, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            "renamed.cbz",
            ct
        );

        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        await AssertRefusalTouchesNothingAsync(fixture, result, "renamed.cbz", versionBefore, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenLibraryIsTrackedAsDeleted_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        long versionBefore = MutationGateTestSupport.Version(
            fixture.Library.NotUpscaledLibraryPath,
            fixture.Library.UpscaledLibraryPath
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        Library trackedLibrary = trackedManga.Library!;
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        db.Entry(trackedLibrary).State = EntityState.Deleted;
        // Marking the principal deleted cascades to the tracked manga and chapter; restore both
        // to existing states so the library guard itself is exercised.
        db.Entry(trackedManga).State = EntityState.Unchanged;
        db.Entry(trackedChapter).State = EntityState.Unchanged;
        Assert.Equal(EntityState.Deleted, db.Entry(trackedLibrary).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            "renamed.cbz",
            ct
        );

        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        await AssertRefusalTouchesNothingAsync(fixture, result, "renamed.cbz", versionBefore, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenLibraryNavigationIsDetached_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        long versionBefore = MutationGateTestSupport.Version(
            fixture.Library.NotUpscaledLibraryPath,
            fixture.Library.UpscaledLibraryPath
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var detachedLibrary = new Library
        {
            Id = fixture.Library.Id,
            Name = fixture.Library.Name,
            NotUpscaledLibraryPath = fixture.Library.NotUpscaledLibraryPath,
            UpscaledLibraryPath = fixture.Library.UpscaledLibraryPath,
        };
        Assert.Equal(EntityState.Detached, db.Entry(detachedLibrary).State);
        trackedManga.Library = detachedLibrary;
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            "renamed.cbz",
            ct
        );

        Assert.Equal(ChapterRenameStatus.DetachedEntity, result.Status);
        await AssertRefusalTouchesNothingAsync(fixture, result, "renamed.cbz", versionBefore, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenChapterMangaIdMismatchesNavigation_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        Manga otherManga = new()
        {
            PrimaryTitle = "Other Title",
            LibraryId = fixture.Library.Id,
            Chapters = [],
            OtherTitles = [],
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.MangaSeries.Add(otherManga);
            await seed.SaveChangesAsync(ct);
        }

        long versionBefore = MutationGateTestSupport.Version(
            fixture.Library.NotUpscaledLibraryPath,
            fixture.Library.UpscaledLibraryPath
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        Manga otherTrackedManga = await db.MangaSeries.FirstAsync(m => m.Id == otherManga.Id, ct);
        trackedChapter.Manga = otherTrackedManga;
        Assert.Equal(fixture.Manga.Id, trackedChapter.MangaId);
        Assert.Equal(otherManga.Id, trackedChapter.Manga!.Id);
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            "renamed.cbz",
            ct
        );

        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        await AssertRefusalTouchesNothingAsync(fixture, result, "renamed.cbz", versionBefore, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenMangaLibraryIdMismatchesNavigation_RefusesBeforeAnyFileOrRowChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        Library otherLibrary = CreateLibrary();
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(otherLibrary);
            await seed.SaveChangesAsync(ct);
        }

        long versionBefore = MutationGateTestSupport.Version(
            fixture.Library.NotUpscaledLibraryPath,
            fixture.Library.UpscaledLibraryPath
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        Library otherTrackedLibrary = await db.Libraries.FirstAsync(
            l => l.Id == otherLibrary.Id,
            ct
        );
        trackedManga.Library = otherTrackedLibrary;
        Assert.Equal(fixture.Library.Id, trackedManga.LibraryId);
        Assert.Equal(otherLibrary.Id, trackedManga.Library!.Id);
        MangaMetadataChanger changer = CreateChanger(db);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            "renamed.cbz",
            ct
        );

        Assert.Equal(ChapterRenameStatus.Refused, result.Status);
        await AssertRefusalTouchesNothingAsync(fixture, result, "renamed.cbz", versionBefore, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenChapterBecomesDeletedAfterMoves_RollsBackBothFilesAndKeepsRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RenameFixture fixture = await SeedRenameFixtureAsync(ct);
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(fixture.Library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(fixture.Library.UpscaledLibraryPath!, newRelative);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == fixture.Manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var fileSystem = new FailingMoveFileSystem();
        bool markedDeleted = false;
        fileSystem.AfterMove = (_, destination) =>
        {
            if (!markedDeleted && PathEquals(destination, newOriginal))
            {
                markedDeleted = true;
                db.Entry(trackedChapter).State = EntityState.Deleted;
            }
        };
        MangaMetadataChanger changer = CreateChanger(db, fileSystem: fileSystem);

        ChapterRenameResult result = await changer.RenameChapterFileAsync(
            trackedChapter,
            newFileName,
            ct
        );

        Assert.True(markedDeleted);
        Assert.Equal(ChapterRenameStatus.Failed, result.Status);
        Assert.False(result.Succeeded);
        Assert.False(result.RowUpdated);
        Assert.True(result.OriginalMoved);
        Assert.True(result.UpscaledMoved);
        Assert.True(result.RolledBack);
        Assert.False(result.RollbackFailed);
        Assert.True(result.UpscaledRolledBack);
        Assert.False(result.UpscaledRollbackFailed);
        Assert.True(File.Exists(fixture.OldOriginal));
        Assert.True(File.Exists(fixture.OldUpscaled));
        Assert.False(File.Exists(newOriginal));
        Assert.False(File.Exists(newUpscaled));
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(fixture.OldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == fixture.Chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(fixture.OldRelative, stored.RelativePath);
        }

        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenRowSaveFails_RollsBackBothFilesAndReleasesGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter chapter;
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        var interceptor = new FailingChapterUpdateInterceptor();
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
            newFileName,
            ct
        );

        Assert.Equal(1, interceptor.TriggerCount);
        Assert.Equal(ChapterRenameStatus.Failed, result.Status);
        Assert.False(result.Succeeded);
        Assert.False(result.RowUpdated);
        Assert.True(result.OriginalMoved);
        Assert.True(result.UpscaledMoved);
        Assert.True(result.RolledBack);
        Assert.False(result.RollbackFailed);
        Assert.True(result.UpscaledRolledBack);
        Assert.False(result.UpscaledRollbackFailed);
        Assert.True(File.Exists(oldOriginal));
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(newOriginal));
        Assert.False(File.Exists(newUpscaled));
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(oldRelative, stored.RelativePath);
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenRollbackIsRefused_ReportsBothRollbackFailuresHonestly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library;
        Manga manga;
        Chapter chapter;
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        byte[] oldOriginalBytes = CreateCbzAndRead(
            oldOriginal,
            ["001.png"],
            ComicInfoXml("Test Title", "Chapter 1", "1")
        );
        byte[] oldUpscaledBytes = CreateCbzAndRead(
            oldUpscaled,
            ["001.png"],
            ComicInfoXml("Test Title", "Chapter 1", "1")
        );
        const string newFileName = "renamed.cbz";
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        byte[] conflictOriginalBytes = [7, 7, 7];
        byte[] conflictUpscaledBytes = [8, 8, 8];
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        var interceptor = new FailingChapterUpdateInterceptor
        {
            BeforeThrow = () =>
            {
                File.WriteAllBytes(oldOriginal, conflictOriginalBytes);
                File.WriteAllBytes(oldUpscaled, conflictUpscaledBytes);
            },
        };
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
            newFileName,
            ct
        );

        Assert.Equal(1, interceptor.TriggerCount);
        Assert.Equal(ChapterRenameStatus.Failed, result.Status);
        Assert.False(result.Succeeded);
        Assert.False(result.RowUpdated);
        Assert.True(result.OriginalMoved);
        Assert.True(result.UpscaledMoved);
        Assert.False(result.RolledBack);
        Assert.True(result.RollbackFailed);
        Assert.False(result.UpscaledRolledBack);
        Assert.True(result.UpscaledRollbackFailed);
        Assert.Equal(conflictOriginalBytes, await File.ReadAllBytesAsync(oldOriginal, ct));
        Assert.Equal(conflictUpscaledBytes, await File.ReadAllBytesAsync(oldUpscaled, ct));
        Assert.True(File.Exists(newOriginal));
        Assert.True(File.Exists(newUpscaled));
        Assert.NotEqual(oldOriginalBytes, await File.ReadAllBytesAsync(oldOriginal, ct));
        Assert.NotEqual(oldUpscaledBytes, await File.ReadAllBytesAsync(oldUpscaled, ct));
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(oldRelative, stored.RelativePath);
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenNotUpscaled_MovesOnlyOriginalAndPersistsRow()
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string untouchedUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        byte[] untouchedUpscaledBytes = CreateCbzAndRead(
            untouchedUpscaled,
            ["001.png"],
            ComicInfoXml("Test Title", "Chapter 1", "1")
        );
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

        Assert.Equal(ChapterRenameStatus.Succeeded, result.Status);
        Assert.True(result.Succeeded);
        Assert.True(result.OriginalMoved);
        Assert.False(result.UpscaledMoved);
        Assert.True(result.RowUpdated);
        Assert.False(result.RolledBack);
        Assert.False(result.RollbackFailed);
        Assert.False(result.UpscaledRolledBack);
        Assert.False(result.UpscaledRollbackFailed);
        Assert.Equal(oldOriginal, result.OriginalPath);
        Assert.Equal(newOriginal, result.TargetPath);
        Assert.Null(result.UpscaledOriginalPath);
        Assert.Null(result.UpscaledTargetPath);
        Assert.False(File.Exists(oldOriginal));
        Assert.True(File.Exists(newOriginal));
        Assert.False(File.Exists(newUpscaled));
        Assert.True(File.Exists(untouchedUpscaled));
        Assert.Equal(untouchedUpscaledBytes, await File.ReadAllBytesAsync(untouchedUpscaled, ct));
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
        await notifier.DidNotReceive().Notify(chapter, true);
    }

    private MangaMetadataChanger CreateChanger(
        ApplicationDbContext db,
        IFileSystem? fileSystem = null,
        IChapterChangedNotifier? notifier = null,
        ITaskQueue? taskQueue = null,
        IMetadataHandlingService? metadata = null
    )
    {
        IFileSystem effectiveFileSystem = fileSystem ?? new GenericFileSystem();
        IMetadataHandlingService effectiveMetadata = metadata
            ?? new MetadataHandlingService(
                Substitute.For<ILogger<MetadataHandlingService>>(),
                new GenericFileSystem()
            );
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddTestUnifiedTaskScheduler();
        return new MangaMetadataChanger(
            effectiveMetadata,
            db,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            taskQueue ?? Substitute.For<ITaskQueue>(),
            effectiveFileSystem,
            notifier ?? Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.Create(services.BuildServiceProvider())
        );
    }

    private async Task AssertPendingRecoveryCountAsync(
        int libraryId,
        int expectedCount,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<PersistedTask> pending = await verify
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.TaskType == nameof(LibraryIntegrityCheckTask)
                && t.Status == PersistedTaskStatus.Pending
            )
            .ToListAsync(ct);
        int count = pending.Count(t =>
            t.Data is LibraryIntegrityCheckTask task && task.LibraryId == libraryId
        );
        Assert.Equal(expectedCount, count);
    }

    private async Task<RenameFixture> SeedRenameFixtureAsync(CancellationToken ct)
    {
        Library library;
        Manga manga;
        Chapter chapter;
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

        string oldRelative = Path.Combine("Test Title", "old.cbz");
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldOriginal, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        CreateCbz(oldUpscaled, ["001.png"], ComicInfoXml("Test Title", "Chapter 1", "1"));
        return new RenameFixture(library, manga, chapter, oldRelative, oldOriginal, oldUpscaled);
    }

    private async Task AssertRefusalTouchesNothingAsync(
        RenameFixture fixture,
        ChapterRenameResult result,
        string newFileName,
        long versionBefore,
        CancellationToken ct
    )
    {
        Assert.False(result.Succeeded);
        Assert.False(result.OriginalMoved);
        Assert.False(result.UpscaledMoved);
        Assert.False(result.RowUpdated);
        string newRelative = ChapterArchivePath.Relative("Test Title", newFileName);
        string newOriginal = Path.Combine(fixture.Library.NotUpscaledLibraryPath, newRelative);
        string newUpscaled = Path.Combine(fixture.Library.UpscaledLibraryPath!, newRelative);
        Assert.True(File.Exists(fixture.OldOriginal));
        Assert.True(File.Exists(fixture.OldUpscaled));
        Assert.False(File.Exists(newOriginal));
        Assert.False(File.Exists(newUpscaled));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == fixture.Chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(fixture.OldRelative, stored.RelativePath);
        }

        Assert.Equal(
            versionBefore,
            MutationGateTestSupport.Version(
                fixture.Library.NotUpscaledLibraryPath,
                fixture.Library.UpscaledLibraryPath
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(fixture.Library.UpscaledLibraryPath));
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

    private static byte[] CreateCbzAndRead(
        string path,
        IReadOnlyList<string> pages,
        string? comicInfoXml
    )
    {
        CreateCbz(path, pages, comicInfoXml);
        return File.ReadAllBytes(path);
    }

    private static bool PathEquals(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );

    private sealed class FailingChapterUpdateInterceptor : DbCommandInterceptor
    {
        public bool Enabled { get; set; }
        public Action? BeforeThrow { get; set; }

        /// <summary>
        ///     Supplies the exception thrown when a chapter UPDATE fires; defaults to
        ///     <see cref="InvalidOperationException" />. A factory that cancels a token and
        ///     returns <see cref="OperationCanceledException" /> drives the cancellation paths.
        /// </summary>
        public Func<Exception>? ExceptionFactory { get; set; }
        public int TriggerCount { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            FailIfChapterUpdate(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            FailIfChapterUpdate(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            FailIfChapterUpdate(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            FailIfChapterUpdate(command);
            return result;
        }

        private void FailIfChapterUpdate(DbCommand command)
        {
            if (
                !Enabled
                || !command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
            )
            {
                return;
            }

            TriggerCount++;
            BeforeThrow?.Invoke();
            throw ExceptionFactory?.Invoke()
                ?? new InvalidOperationException("injected save failure");
        }
    }

    /// <summary>
    ///     Cancels the rename token and throws <see cref="OperationCanceledException" /> on the
    ///     first <c>MangaAlternativeTitles</c> select once <c>afterOriginalMove</c> reports true,
    ///     so the cancellation lands on the owned-title query that follows the original move.
    /// </summary>
    private sealed class CancelOnOwnedTitlesQueryInterceptor(
        Func<bool> afterOriginalMove,
        CancellationTokenSource cts
    ) : DbCommandInterceptor
    {
        private int _triggered;

        public bool Triggered => Volatile.Read(ref _triggered) != 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            CancelIfOwnedTitlesSelect(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            CancelIfOwnedTitlesSelect(command);
            return result;
        }

        private void CancelIfOwnedTitlesSelect(DbCommand command)
        {
            if (
                !afterOriginalMove()
                || command.CommandText.IndexOf(
                    "MangaAlternativeTitles",
                    StringComparison.OrdinalIgnoreCase
                ) < 0
                || Interlocked.Exchange(ref _triggered, 1) != 0
            )
            {
                return;
            }

            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
    }

    private sealed record RenameFixture(
        Library Library,
        Manga Manga,
        Chapter Chapter,
        string OldRelative,
        string OldOriginal,
        string OldUpscaled
    );

    private sealed class FailingMoveFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Func<string, string, bool, bool>? ShouldFailMove { get; set; }
        public Action<string, string>? AfterMove { get; set; }

        /// <summary>
        ///     When set, the move is performed for real and an <see cref="IOException" /> is thrown
        ///     afterwards: an ambiguous outcome where the file system changed but the boundary did
        ///     not verify it.
        /// </summary>
        public Func<string, string, bool, bool>? FailAfterMove { get; set; }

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

            if (FailAfterMove?.Invoke(sourceFileName, destFileName, overwrite) == true)
            {
                throw new IOException("injected move failure after moving");
            }

            AfterMove?.Invoke(sourceFileName, destFileName);
        }
    }
}
