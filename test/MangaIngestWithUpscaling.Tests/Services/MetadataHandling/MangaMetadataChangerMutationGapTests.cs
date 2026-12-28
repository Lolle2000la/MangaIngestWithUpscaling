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
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

/// <summary>
///     Pins the post-mutation database/versioning, pre-flight freshness and empty-directory cleanup
///     semantics of <see cref="MangaMetadataChanger" />.
/// </summary>
public class MangaMetadataChangerMutationGapTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempDir;

    public MangaMetadataChangerMutationGapTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempDir = Directory.CreateTempSubdirectory("metadata-mutation-gap-").FullName;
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
    public async Task ApplyMangaTitleToUpscaled_WhileLoaderLoadsAfterRelativePathSave_InvalidatesSnapshotAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateTestLibrary();
        Manga manga = CreateTestManga(library, "Old Title");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string sourcePath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        CreateCbz(sourcePath, ["001.png"], ComicInfoXml("Old Title", "Chapter 1", "1"));
        const string newTitle = "New Title";
        string newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        string newUpscaledPath = Path.Combine(library.UpscaledLibraryPath!, newRelative);
        string newOriginalIndexPath = Path.Combine(library.NotUpscaledLibraryPath!, newRelative);

        var observer = new LibrarySaveGapObserver(_database, () => library);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            observer
        );
        Chapter tracked = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        var changer = CreateChanger(db);
        long versionBefore = MutationGateTestSupport.Version(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath
        );

        await changer
            .ApplyMangaTitleToUpscaledAsync(tracked, newTitle, sourcePath)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(newRelative, tracked.RelativePath);
        Assert.True(File.Exists(newUpscaledPath));
        Assert.False(File.Exists(sourcePath));
        OriginalArchiveIndex gapSnapshot = Assert.Single(observer.Snapshots);
        Assert.Contains(gapSnapshot.Entries, entry =>
            entry.ChapterId == tracked.Id && PathsEqual(entry.Path, newOriginalIndexPath)
        );
        GraphVersionAssertions.AssertSnapshotStale(gapSnapshot, newOriginalIndexPath);
        Assert.True(
            MutationGateTestSupport.Version(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            ) > versionBefore
        );
        await GraphVersionAssertions.AssertFreshIndexConsistentAsync(
            _database,
            library,
            fresh =>
                fresh.Entries.Any(entry =>
                    entry.ChapterId == tracked.Id && PathsEqual(entry.Path, newOriginalIndexPath)
                ),
            ct
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenVersionChangesBeforeGateLoad_LoadsFreshUnderGateAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateTestLibrary();
        Manga manga = CreateTestManga(library, "Old Title");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string oldPath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        CreateCbz(oldPath, ["001.png"], ComicInfoXml("Old Title", "Chapter 1", "1"));
        const string newTitle = "New Title";
        string newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        string newPath = Path.Combine(library.NotUpscaledLibraryPath!, newRelative);

        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        // Bump the mutation version during the pre-gate manga query: the single index load happens
        // under the held gate and must observe the bumped version as current and succeed.
        var preflightInterceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        )
        {
            Enabled = false,
        };
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            preflightInterceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var changer = CreateChanger(db);
        long versionBefore = MutationGateTestSupport.Version(roots);
        preflightInterceptor.Enabled = true;

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                newTitle,
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(preflightInterceptor.TriggerCount >= 1);
        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(newTitle, trackedManga.PrimaryTitle);
        Assert.Equal(newRelative, trackedChapter.RelativePath);
        Assert.True(File.Exists(newPath));
        Assert.False(File.Exists(oldPath));
        Assert.True(MutationGateTestSupport.Version(roots) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(newRelative, stored.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenFreshPreflightSnapshotIsStale_RefusesWithoutChangingAnything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateTestLibrary();
        Manga manga = CreateTestManga(library, "Old Title");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string oldPath = Path.Combine(library.NotUpscaledLibraryPath!, chapter.RelativePath);
        CreateCbz(oldPath, ["001.png"], ComicInfoXml("Old Title", "Chapter 1", "1"));
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        var interceptor = new EveryMatchVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("RelativePath", StringComparison.OrdinalIgnoreCase)
                && !command.CommandText.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase)
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        var changer = CreateChanger(db);
        long versionBefore = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                "New Title",
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Cancelled, result);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.Equal(chapter.RelativePath, trackedChapter.RelativePath);
        Assert.True(File.Exists(oldPath));
        // The index is loaded once under the gate now that the duplicate pre-gate load is gone, so
        // the single stale load refuses without a second attempt.
        Assert.True(interceptor.TriggerCount >= 1);
        Assert.Equal(
            versionBefore + interceptor.TriggerCount,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_CleanupRunsUnderGateBeforeConcurrentWriterAndVersionsDirectoryDeletion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateTestLibrary();
        Manga manga = CreateTestManga(library, "Original Title");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string oldSourceDirectory = Path.Combine(library.NotUpscaledLibraryPath!, "Original Title");
        string oldChapterPath = Path.Combine(oldSourceDirectory, "chapter1.cbz");
        CreateCbz(oldChapterPath, ["001.png"], ComicInfoXml("Original Title", "Chapter 1", "1"));
        // An unrelated empty directory elsewhere in the library must survive the bounded cleanup.
        string unrelatedEmptyDirectory = Path.Combine(
            library.NotUpscaledLibraryPath!,
            "Unrelated Empty Folder"
        );
        Directory.CreateDirectory(unrelatedEmptyDirectory);
        string root = library.NotUpscaledLibraryPath!;
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        Task<(
            long Version,
            bool OldSourceDirectoryExists,
            bool UnrelatedDirectoryExists
        )>? waiterTask = null;
        var transactionInterceptor = new TransactionStartWaiterInterceptor(async token =>
        {
            waiterTask = Task.Run(async () =>
            {
                await using LibraryMutationBatch batch =
                    await LibraryArchiveMutationGate.AcquireBatchAsync(roots, token);
                return (
                    MutationGateTestSupport.Version(roots),
                    Directory.Exists(oldSourceDirectory),
                    Directory.Exists(unrelatedEmptyDirectory)
                );
            });
            await MutationGateTestSupport.WaitForGateWaiterAsync(
                root,
                expectedReferences: 2,
                token
            );
        });
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            transactionInterceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db);
        long versionBefore = MutationGateTestSupport.Version(roots);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                "New Title",
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        Assert.NotNull(waiterTask);
        (
            long waiterVersion,
            bool oldSourceDirectoryExistedAfterGate,
            bool unrelatedDirectoryExistedAfterGate
        ) = await waiterTask!.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.False(oldSourceDirectoryExistedAfterGate);
        Assert.True(unrelatedDirectoryExistedAfterGate);
        Assert.False(Directory.Exists(oldSourceDirectory));
        Assert.True(Directory.Exists(unrelatedEmptyDirectory));
        Assert.True(waiterVersion > versionBefore);
        Assert.Equal(waiterVersion, MutationGateTestSupport.Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenNoGraphChangeAndNoEmptyDirectories_DoesNotBumpVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateTestLibrary();
        Manga manga = CreateTestManga(library, "Original Title");
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db);
        long versionBefore = MutationGateTestSupport.Version(roots);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                "Original Title",
                addOldToAlternative: false,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WithFlatChapterRelativePath_PreservesConfiguredLibraryRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateTestLibrary();
        Manga manga = CreateTestManga(library, "Old Title");
        Chapter chapter = CreateTestChapter(manga, "chapter1.cbz");
        chapter.RelativePath = "chapter1.cbz";
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string oldPath = Path.Combine(library.NotUpscaledLibraryPath!, "chapter1.cbz");
        CreateCbz(oldPath, ["001.png"], ComicInfoXml("Old Title", "Chapter 1", "1"));
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                "New Title",
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        string newPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            ChapterArchivePath.Relative("New Title", "chapter1.cbz")
        );
        Assert.True(File.Exists(newPath));
        Assert.False(File.Exists(oldPath));
        Assert.True(Directory.Exists(library.NotUpscaledLibraryPath));
        Assert.True(Directory.Exists(library.UpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    private MangaMetadataChanger CreateChanger(ApplicationDbContext db)
    {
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
            new GenericFileSystem(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.CreateSubstitute()
        );
    }

    private Library CreateTestLibrary()
    {
        string notUpscaledPath = Path.Combine(_tempDir, "not_upscaled");
        string upscaledPath = Path.Combine(_tempDir, "upscaled");
        Directory.CreateDirectory(notUpscaledPath);
        Directory.CreateDirectory(upscaledPath);
        return new Library
        {
            Id = TestIds.Next(),
            Name = "Test Library",
            NotUpscaledLibraryPath = notUpscaledPath,
            UpscaledLibraryPath = upscaledPath,
        };
    }

    private Manga CreateTestManga(Library library, string title) =>
        new()
        {
            Id = TestIds.Next(),
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
            Chapters = [],
            OtherTitles = [],
        };

    private Chapter CreateTestChapter(Manga manga, string fileName)
    {
        string relativePath = Path.Combine(manga.PrimaryTitle, fileName);
        return new Chapter
        {
            Id = TestIds.Next(),
            FileName = fileName,
            RelativePath = relativePath,
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = false,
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

    private static bool PathsEqual(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );

    private sealed class TransactionStartWaiterInterceptor(
        Func<CancellationToken, Task> onTransactionStarted
    ) : DbTransactionInterceptor
    {
        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            await onTransactionStarted(cancellationToken);
            return result;
        }
    }

    private sealed class EveryMatchVersionBumpInterceptor(
        Action bump,
        Func<DbCommand, bool> predicate
    ) : DbCommandInterceptor
    {
        public int TriggerCount { get; private set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            TryBump(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            TryBump(command);
            return result;
        }

        private void TryBump(DbCommand command)
        {
            if (!predicate(command))
            {
                return;
            }

            TriggerCount++;
            bump();
        }
    }
}
