using System.Data.Common;
using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Configuration;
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

/// <summary>
///     The durable deletion marker lifecycle: committed before any file deletion or row removal,
///     removed only after every requested file is verified absent and the rows are gone, kept on
///     every refusal so publish stays blocked, and honoured by recovery when the rows are already
///     gone but the flagged files are not. The ordering tests observe the actual SQL command
///     sequence so "marker first, marker last" cannot silently regress into a publish race.
/// </summary>
public class ChapterDeletionMarkerTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TaskQueue _queue;
    private readonly string _tempRoot;

    public ChapterDeletionMarkerTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        _tempRoot = Directory.CreateTempSubdirectory("deletion-marker-").FullName;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        _provider = services.BuildServiceProvider();
        _scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        _queue = new TaskQueue(_scopeFactory, NullLogger<TaskQueue>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        _provider.Dispose();
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private ChapterDeletion CreateDeletion(params IInterceptor[] interceptors) =>
        new(
            new TestDbContextFactory(_database, interceptors),
            CreateCoordinator(interceptors),
            NullLogger<ChapterDeletion>.Instance
        );

    private ChapterTaskCoordinator CreateCoordinator(params IInterceptor[] interceptors) =>
        new(
            new TestDbContextFactory(_database, interceptors),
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

    private Library CreateLibrary(string name, bool aliasUpscaledToNotUpscaled = false)
    {
        string notUpscaledRoot = Path.Combine(_tempRoot, $"{name}_not");
        string upscaledRoot = aliasUpscaledToNotUpscaled
            ? notUpscaledRoot
            : Path.Combine(_tempRoot, $"{name}_up");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        return new Library
        {
            Name = name,
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
    }

    private async Task<(Library Library, Manga Manga, Chapter Chapter)> SeedChapterAsync(
        Library library,
        string mangaTitle,
        string fileName,
        bool isUpscaled,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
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
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        await db.SaveChangesAsync(cancellationToken);
        return (library, manga, chapter);
    }

    private static async Task WriteFileAsync(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, TestContext.Current.CancellationToken);
    }

    private async Task InsertMarkerAsync(DeletionMarker marker, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        db.DeletionMarkers.Add(marker);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<DeletionMarker?> LoadMarkerAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        return await db.DeletionMarkers.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
    }

    private static string SnapshotJson(params DeletionMarkerChapterSnapshot[] snapshots) =>
        JsonSerializer.Serialize(snapshots);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_Success_CommitsMarkerBeforeRemovalAndRemovesItAfterwards()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("success");
        (_, _, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");

        DeletionEventRecorder recorder = new();
        ChapterDeletionResult result = await CreateDeletion(recorder)
            .DeleteChapterAsync(chapter, deleteNormal: true, deleteUpscaled: false, ct);

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(ChapterFileDeletionStatus.Deleted, Assert.Single(result.Files).Status);
        Assert.False(File.Exists(originalPath));
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Assert.False(await db.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
            Assert.Null(await db.DeletionMarkers.AsNoTracking().SingleOrDefaultAsync(ct));
        }

        // The marker must be committed before the row removal starts (a concurrent publish reads
        // it under the gate) and removed only after the removal committed.
        int markerInsert = recorder.Events.IndexOf("marker-insert");
        int chapterDelete = recorder.Events.IndexOf("chapter-delete");
        int markerDelete = recorder.Events.IndexOf("marker-delete");
        Assert.True(markerInsert >= 0, "the deletion marker was never committed");
        Assert.True(chapterDelete >= 0, "the chapter row was never removed");
        Assert.True(markerDelete >= 0, "the deletion marker was never removed");
        Assert.True(
            markerInsert < chapterDelete,
            $"the marker must be committed before the row removal: {string.Join(" -> ", recorder.Events)}"
        );
        Assert.True(
            chapterDelete < markerDelete,
            $"the marker may only be removed after the row removal: {string.Join(" -> ", recorder.Events)}"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenNoFilesRequested_StillCommitsAndClearsTheMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("nofiles");
        (_, _, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );

        DeletionEventRecorder recorder = new();
        ChapterDeletionResult result = await CreateDeletion(recorder)
            .DeleteChapterAsync(chapter, deleteNormal: false, deleteUpscaled: false, ct);

        // Even a no-file deletion writes the marker while the row is removed (publish stays
        // blocked until the row is verified gone) and clears it once the removal committed.
        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Empty(result.Files);
        int markerInsert = recorder.Events.IndexOf("marker-insert");
        int chapterDelete = recorder.Events.IndexOf("chapter-delete");
        int markerDelete = recorder.Events.IndexOf("marker-delete");
        Assert.True(
            markerInsert >= 0 && chapterDelete >= 0 && markerDelete >= 0,
            string.Join(" -> ", recorder.Events)
        );
        Assert.True(markerInsert < chapterDelete);
        Assert.True(chapterDelete < markerDelete);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Assert.False(await db.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
        Assert.Null(await db.DeletionMarkers.AsNoTracking().SingleOrDefaultAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenFileRefused_KeepsMarkerWithFlagsAndSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("refused");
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
            RelativePath = Path.Combine("..", "outside.cbz"), // escapes the root: refused
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            db.Libraries.Add(library);
            db.MangaSeries.Add(manga);
            db.Chapters.Add(chapter);
            await db.SaveChangesAsync(ct);
        }

        DeletionEventRecorder recorder = new();
        ChapterDeletionResult result = await CreateDeletion(recorder)
            .DeleteChapterAsync(chapter, deleteNormal: true, deleteUpscaled: false, ct);

        // The row is still removed but the file is preserved: the marker must stay so publish
        // stays blocked and recovery retries.
        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.Equal(
            ChapterFileDeletionStatus.PreservedRefused,
            Assert.Single(result.Files).Status
        );
        Assert.Equal("outside-bytes", await File.ReadAllTextAsync(outsidePath, ct));

        DeletionMarker? marker = await LoadMarkerAsync(ct);
        Assert.NotNull(marker);
        Assert.Equal(manga.Id, marker!.MangaId);
        Assert.Equal(chapter.Id, marker.ChapterId);
        Assert.Equal(library.Id, marker.LibraryId);
        Assert.True(marker.DeleteOriginalFiles);
        Assert.False(marker.DeleteUpscaledFiles);
        Assert.NotNull(marker.RelativePathsJson);
        IReadOnlyList<DeletionMarkerChapterSnapshot>? snapshot = JsonSerializer.Deserialize<
            List<DeletionMarkerChapterSnapshot>
        >(marker.RelativePathsJson);
        DeletionMarkerChapterSnapshot entry = Assert.Single(snapshot!);
        Assert.Equal(chapter.Id, entry.ChapterId);
        Assert.Equal(chapter.RelativePath, entry.RelativePath);
        Assert.Equal(chapter.FileName, entry.FileName);
        Assert.False(entry.IsUpscaled);

        // No marker removal may have been attempted: the deletion did not verify the file absent.
        Assert.DoesNotContain("marker-delete", recorder.Events);
        Assert.True(
            recorder.Events.IndexOf("marker-insert") < recorder.Events.IndexOf("chapter-delete")
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenRowAlreadyAbsentAndMarkerActive_RecoversFlaggedFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("recover-chapter");
        (_, Manga manga, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await InsertMarkerAsync(
            new DeletionMarker
            {
                MangaId = manga.Id,
                ChapterId = chapter.Id,
                LibraryId = library.Id,
                DeleteOriginalFiles = true,
                DeleteUpscaledFiles = false,
                RelativePathsJson = SnapshotJson(
                    new DeletionMarkerChapterSnapshot(
                        chapter.Id,
                        chapter.RelativePath,
                        chapter.FileName,
                        chapter.IsUpscaled
                    )
                ),
            },
            ct
        );
        // Simulate the interrupted deletion: the row is already gone.
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            db.Chapters.Remove(tracked);
            await db.SaveChangesAsync(ct);
        }

        ChapterDeletionResult result = await CreateDeletion()
            .DeleteChapterAsync(
                new Chapter
                {
                    Id = chapter.Id,
                    Manga = new Manga { Id = manga.Id },
                },
                deleteNormal: true,
                deleteUpscaled: false,
                ct
            );

        // Recovery deletes the flagged file from the marker snapshot and clears the marker.
        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(ChapterFileDeletionStatus.Deleted, Assert.Single(result.Files).Status);
        Assert.False(File.Exists(originalPath));
        Assert.Null(await LoadMarkerAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenRowAlreadyAbsentAndNoMarker_PreservesFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("absent-nomarker");
        (_, _, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            db.Chapters.Remove(tracked);
            await db.SaveChangesAsync(ct);
        }

        ChapterDeletionResult result = await CreateDeletion()
            .DeleteChapterAsync(
                new Chapter
                {
                    Id = chapter.Id,
                    Manga = new Manga { Id = chapter.MangaId },
                },
                deleteNormal: true,
                deleteUpscaled: false,
                ct
            );

        // Without a marker the file cannot be attributed to a live row: preserve it.
        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        ChapterFileDeletionResult file = Assert.Single(result.Files);
        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.Null(await LoadMarkerAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_Success_RemovesMarkerAndEveryChapterFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("manga-success");
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                OtherTitles = [],
                Chapters = [],
            };
            foreach (string fileName in new[] { "chapter1.cbz", "chapter2.cbz" })
            {
                var chapter = new Chapter
                {
                    FileName = fileName,
                    RelativePath = Path.Combine("Test Manga", fileName),
                    Manga = manga,
                    IsUpscaled = false,
                };
                manga.Chapters.Add(chapter);
                await WriteFileAsync(
                    Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath),
                    "bytes-" + fileName
                );
            }

            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
        }

        // Reload the persisted graph so the caller's manga carries real chapter ids.
        Manga callerManga;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            callerManga = await db
                .MangaSeries.Include(m => m.Chapters)
                .FirstAsync(m => m.PrimaryTitle == "Test Manga", ct);
        }

        MangaDeletionResult result = await CreateDeletion()
            .DeleteMangaAsync(callerManga, deleteNormal: true, deleteUpscaled: false, ct);

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        Assert.All(result.Chapters, chapter =>
        {
            Assert.True(chapter.Succeeded);
            Assert.Equal(ChapterFileDeletionStatus.Deleted, Assert.Single(chapter.Files).Status);
        });
        foreach (string fileName in new[] { "chapter1.cbz", "chapter2.cbz" })
        {
            Assert.False(
                File.Exists(Path.Combine(library.NotUpscaledLibraryPath, "Test Manga", fileName))
            );
        }
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Assert.False(await db.MangaSeries.AnyAsync(m => m.Id == callerManga.Id, ct));
            Assert.False(await db.Chapters.AnyAsync(c => c.MangaId == callerManga.Id, ct));
            // The manga-scoped marker is gone: every flagged file verified absent.
            Assert.Null(await db.DeletionMarkers.AsNoTracking().SingleOrDefaultAsync(ct));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_WhenUpscaledFileRefused_KeepsMangaScopedMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Aliased roots cannot be proven distinct, so the upscaled deletion is refused and the
        // marker must stay: publish stays blocked and recovery retries.
        Library library = CreateLibrary("manga-refused", aliasUpscaledToNotUpscaled: true);
        (_, _, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: true,
            ct
        );
        string sharedPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(sharedPath, "shared-bytes");

        Manga callerManga;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            callerManga = await db
                .MangaSeries.Include(m => m.Chapters)
                .FirstAsync(m => m.Id == chapter.MangaId, ct);
        }

        MangaDeletionResult result = await CreateDeletion()
            .DeleteMangaAsync(callerManga, deleteNormal: false, deleteUpscaled: true, ct);

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.Equal(
            ChapterFileDeletionStatus.PreservedRefused,
            Assert.Single(Assert.Single(result.Chapters).Files).Status
        );
        Assert.Equal("shared-bytes", await File.ReadAllTextAsync(sharedPath, ct));

        DeletionMarker? marker = await LoadMarkerAsync(ct);
        Assert.NotNull(marker);
        Assert.Equal(callerManga.Id, marker!.MangaId);
        Assert.Null(marker.ChapterId); // manga-scoped
        Assert.False(marker.DeleteOriginalFiles);
        Assert.True(marker.DeleteUpscaledFiles);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_WhenMangaRowAlreadyAbsentAndMarkerActive_RecoversFromSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("recover-manga");
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            var manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                OtherTitles = [],
                Chapters = [],
            };
            foreach (string fileName in new[] { "chapter1.cbz", "chapter2.cbz" })
            {
                var chapter = new Chapter
                {
                    FileName = fileName,
                    RelativePath = Path.Combine("Test Manga", fileName),
                    Manga = manga,
                    IsUpscaled = false,
                };
                manga.Chapters.Add(chapter);
                await WriteFileAsync(
                    Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath),
                    "bytes-" + fileName
                );
            }

            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
        }

        int mangaId;
        var snapshotEntries = new List<DeletionMarkerChapterSnapshot>();
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Manga manga = await db
                .MangaSeries.Include(m => m.Chapters)
                .FirstAsync(m => m.PrimaryTitle == "Test Manga", ct);
            mangaId = manga.Id;
            snapshotEntries.AddRange(
                manga.Chapters.Select(c => new DeletionMarkerChapterSnapshot(
                    c.Id,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled
                ))
            );
            db.DeletionMarkers.Add(
                new DeletionMarker
                {
                    MangaId = manga.Id,
                    ChapterId = null,
                    LibraryId = library.Id,
                    DeleteOriginalFiles = true,
                    DeleteUpscaledFiles = false,
                    RelativePathsJson = SnapshotJson([.. snapshotEntries]),
                }
            );
            // Simulate the interrupted deletion: every row is already gone.
            db.Chapters.RemoveRange(manga.Chapters);
            db.MangaSeries.Remove(manga);
            await db.SaveChangesAsync(ct);
        }

        Manga callerManga = new()
        {
            Id = mangaId,
            Chapters = snapshotEntries
                .Select(entry => new Chapter
                {
                    Id = entry.ChapterId,
                    Manga = new Manga { Id = mangaId },
                })
                .ToList(),
        };

        MangaDeletionResult result = await CreateDeletion()
            .DeleteMangaAsync(callerManga, deleteNormal: true, deleteUpscaled: false, ct);

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Chapters.Count);
        foreach (string fileName in new[] { "chapter1.cbz", "chapter2.cbz" })
        {
            Assert.False(
                File.Exists(Path.Combine(library.NotUpscaledLibraryPath, "Test Manga", fileName))
            );
        }
        Assert.Null(await LoadMarkerAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_WhenRowAlreadyAbsentAndMarkerSnapshotMalformed_KeepsMarkerAndPreservesFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("recover-malformed");
        (_, Manga manga, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await InsertMarkerAsync(
            new DeletionMarker
            {
                MangaId = manga.Id,
                ChapterId = null,
                LibraryId = library.Id,
                DeleteOriginalFiles = true,
                DeleteUpscaledFiles = false,
                // Not parsable as a chapter snapshot list: the flagged files cannot be
                // attributed to a path, so recovery must fail closed.
                RelativePathsJson = "{ this is not json",
            },
            ct
        );
        // Simulate the interrupted deletion: every row is already gone.
        await DeleteRowsLeavingOrphansAsync(manga.Id, ct);

        MangaDeletionResult result = await CreateDeletion()
            .DeleteMangaAsync(
                new Manga { Id = manga.Id, Chapters = [] },
                deleteNormal: true,
                deleteUpscaled: false,
                ct
            );

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.Contains("no parsable chapter snapshot", result.Error, StringComparison.Ordinal);
        // The file cannot be attributed to a path under the roots: it must be preserved.
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));
        // The marker stays: publish remains blocked until the marker is resolved.
        Assert.NotNull(await LoadMarkerAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_WhenRowAlreadyAbsentAndMarkerLibraryMissing_KeepsMarkerAndPreservesFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("recover-nolib");
        (_, Manga manga, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await InsertMarkerAsync(
            new DeletionMarker
            {
                MangaId = manga.Id,
                ChapterId = null,
                // No library with this id exists: the flagged files cannot be resolved under
                // a configured root.
                LibraryId = library.Id + 999_999,
                DeleteOriginalFiles = true,
                DeleteUpscaledFiles = false,
                RelativePathsJson = SnapshotJson(
                    new DeletionMarkerChapterSnapshot(
                        chapter.Id,
                        chapter.RelativePath,
                        chapter.FileName,
                        chapter.IsUpscaled
                    )
                ),
            },
            ct
        );
        await DeleteRowsLeavingOrphansAsync(manga.Id, ct);

        MangaDeletionResult result = await CreateDeletion()
            .DeleteMangaAsync(
                new Manga { Id = manga.Id, Chapters = [] },
                deleteNormal: true,
                deleteUpscaled: false,
                ct
            );

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.Contains("no longer exists", result.Error, StringComparison.Ordinal);
        Assert.Equal("original-bytes", await File.ReadAllTextAsync(originalPath, ct));
        Assert.NotNull(await LoadMarkerAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_WhenMarkerRecoveryHasSurvivingChapterRows_RemovesRowsBeforeMarker()
    {
        // The orphan state (chapter rows whose manga row is gone) can only be produced where the
        // provider does not enforce the cascade; PostgreSQL always enforces it, so the setup
        // is skipped there rather than weakened into a different outcome.
        Assert.SkipWhen(
            TestDatabaseFactory.Backend == TestDatabaseBackend.Postgres,
            "PostgreSQL enforces the chapter->manga foreign key, so surviving chapter rows cannot exist."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("recover-survivors");
        (_, Manga manga, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await InsertMarkerAsync(
            new DeletionMarker
            {
                MangaId = manga.Id,
                ChapterId = null,
                LibraryId = library.Id,
                DeleteOriginalFiles = true,
                DeleteUpscaledFiles = false,
                RelativePathsJson = SnapshotJson(
                    new DeletionMarkerChapterSnapshot(
                        chapter.Id,
                        chapter.RelativePath,
                        chapter.FileName,
                        chapter.IsUpscaled
                    )
                ),
            },
            ct
        );
        // Simulate the interrupted deletion on a database that did not enforce the cascade:
        // the manga row is gone but the chapter row survives.
        await DeleteRowsLeavingOrphansAsync(manga.Id, ct);

        DeletionEventRecorder recorder = new();
        Manga staleGraph = new() { Id = manga.Id };
        staleGraph.Chapters.Add(new Chapter { Id = chapter.Id, Manga = staleGraph });
        MangaDeletionResult result = await CreateDeletion(recorder)
            .DeleteMangaAsync(staleGraph, deleteNormal: true, deleteUpscaled: false, ct);

        Assert.True(result.RowRemoved);
        Assert.True(result.Succeeded);
        // The flagged file was recovered from the snapshot ...
        Assert.False(File.Exists(originalPath));
        // ... the surviving chapter row was removed ...
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.False(await verify.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
            // ... and only then was the marker removed.
            Assert.Null(await verify.DeletionMarkers.AsNoTracking().SingleOrDefaultAsync(ct));
        }

        // The manga-scoped marker also gates publish for the surviving chapter row, so it may
        // only be removed after that row's removal committed.
        int chapterDelete = recorder.Events.IndexOf("chapter-delete");
        int markerDelete = recorder.Events.IndexOf("marker-delete");
        Assert.True(
            chapterDelete >= 0,
            $"the surviving row was never removed: {string.Join(" -> ", recorder.Events)}"
        );
        Assert.True(
            markerDelete >= 0,
            $"the marker was never removed: {string.Join(" -> ", recorder.Events)}"
        );
        Assert.True(
            chapterDelete < markerDelete,
            $"the marker may only be removed after the surviving row removal: {string.Join(" -> ", recorder.Events)}"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteManga_WhenSurvivingChapterRowRemovalFails_KeepsMarkerAndReportsError()
    {
        Assert.SkipWhen(
            TestDatabaseFactory.Backend == TestDatabaseBackend.Postgres,
            "PostgreSQL enforces the chapter->manga foreign key, so surviving chapter rows cannot exist."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("recover-rowfail");
        (_, Manga manga, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await InsertMarkerAsync(
            new DeletionMarker
            {
                MangaId = manga.Id,
                ChapterId = null,
                LibraryId = library.Id,
                DeleteOriginalFiles = true,
                DeleteUpscaledFiles = false,
                RelativePathsJson = SnapshotJson(
                    new DeletionMarkerChapterSnapshot(
                        chapter.Id,
                        chapter.RelativePath,
                        chapter.FileName,
                        chapter.IsUpscaled
                    )
                ),
            },
            ct
        );
        await DeleteRowsLeavingOrphansAsync(manga.Id, ct);

        // The row removal fails: every marker must stay (publish stays blocked) and the error
        // must be reported.
        FailingChapterDeleteInterceptor interceptor = new() { Enabled = true };
        Manga staleGraph = new() { Id = manga.Id };
        staleGraph.Chapters.Add(new Chapter { Id = chapter.Id, Manga = staleGraph });
        MangaDeletionResult result = await CreateDeletion(interceptor)
            .DeleteMangaAsync(staleGraph, deleteNormal: true, deleteUpscaled: false, ct);

        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        Assert.Contains("could not be removed", result.Error, StringComparison.Ordinal);
        // The failing DELETE never ran: the surviving row is still there ...
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.True(await verify.Chapters.AnyAsync(c => c.Id == chapter.Id, ct));
            // ... and so is the marker.
            Assert.NotNull(await verify.DeletionMarkers.AsNoTracking().SingleOrDefaultAsync(ct));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeleteChapter_WhenRowAlreadyAbsentAndMarkerSnapshotPathIsAnotherChaptersLiveOriginal_RefusesAndKeepsMarker()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("recover-collision");
        // The unique chapter index is (RelativePath, MangaId), so two different mangas of one
        // library may legitimately share a relative path. The deleted chapter's snapshot points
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
        await InsertMarkerAsync(
            new DeletionMarker
            {
                MangaId = deletedManga.Id,
                ChapterId = deletedChapter.Id,
                LibraryId = library.Id,
                DeleteOriginalFiles = true,
                DeleteUpscaledFiles = false,
                RelativePathsJson = SnapshotJson(
                    new DeletionMarkerChapterSnapshot(
                        deletedChapter.Id,
                        sharedRelativePath,
                        deletedChapter.FileName,
                        deletedChapter.IsUpscaled
                    )
                ),
            },
            ct
        );
        // Simulate the interrupted deletion: the deleted chapter's row is gone.
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == deletedChapter.Id, ct);
            db.Chapters.Remove(tracked);
            await db.SaveChangesAsync(ct);
        }

        ChapterDeletionResult result = await CreateDeletion()
            .DeleteChapterAsync(
                new Chapter
                {
                    Id = deletedChapter.Id,
                    Manga = new Manga { Id = deletedManga.Id },
                },
                deleteNormal: true,
                deleteUpscaled: false,
                ct
            );

        // Recovery must refuse to delete the file: it is another (live) chapter's recorded
        // original, and the snapshot deletion does not target its owner's original.
        Assert.True(result.RowRemoved);
        Assert.False(result.Succeeded);
        ChapterFileDeletionResult file = Assert.Single(result.Files);
        Assert.Equal(ChapterFileDeletionStatus.PreservedRefused, file.Status);
        Assert.Equal("live-original-bytes", await File.ReadAllTextAsync(liveOriginalPath, ct));
        // The marker stays so publish remains blocked and recovery retries.
        Assert.NotNull(await LoadMarkerAsync(ct));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Assert.True(await verify.Chapters.AnyAsync(c => c.Id == liveChapter.Id, ct));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StartupRecovery_WhenChapterMarkerActive_FinishesFlaggedDeletionBeforeStartupCompletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("startup-recovery");
        (_, Manga manga, Chapter chapter) = await SeedChapterAsync(
            library,
            "Test Manga",
            "chapter1.cbz",
            isUpscaled: false,
            ct
        );
        string originalPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        await WriteFileAsync(originalPath, "original-bytes");
        await InsertMarkerAsync(
            new DeletionMarker
            {
                MangaId = manga.Id,
                ChapterId = chapter.Id,
                LibraryId = library.Id,
                DeleteOriginalFiles = true,
                DeleteUpscaledFiles = false,
                RelativePathsJson = SnapshotJson(
                    new DeletionMarkerChapterSnapshot(
                        chapter.Id,
                        chapter.RelativePath,
                        chapter.FileName,
                        chapter.IsUpscaled
                    )
                ),
            },
            ct
        );
        // Simulate the interrupted deletion: the row is already gone.
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            db.Chapters.Remove(tracked);
            await db.SaveChangesAsync(ct);
        }

        // Resolve IDeletionMarkerRecovery the same way the host does, then run the startup
        // hosted service: startup must not complete while a pending marker is unrecovered.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestDbContextFactory(_database)
        );
        services.AddSingleton<IChapterDeletion>(CreateDeletion());
        services.AddSingleton(CreateCoordinator());
        services.AddSingleton<ILogger<DeletionMarkerRecovery>>(
            NullLogger<DeletionMarkerRecovery>.Instance
        );
        services.AddScoped<IDeletionMarkerRecovery, DeletionMarkerRecovery>();
        await using ServiceProvider provider = services.BuildServiceProvider();
        DeletionMarkerStartupRecoveryHostedService hosted = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DeletionMarkerStartupRecoveryHostedService>.Instance
        );

        await hosted.StartAsync(ct);

        Assert.False(File.Exists(originalPath));
        Assert.Null(await LoadMarkerAsync(ct));
    }

    /// <summary>
    ///     Removes the manga row so the deletion under test sees an already-absent row. On SQLite the
    ///     chapter rows are left behind as orphans — the state a database that does not enforce the
    ///     cascade can produce after an interrupted deletion: Microsoft.Data.Sqlite enforces foreign
    ///     keys by default and the model cascades manga -&gt; chapter, so enforcement is turned off on
    ///     the open connection for the duration of the delete. PostgreSQL has no such pragma; there the
    ///     cascade removes the chapter rows with the manga, which callers that do not depend on the
    ///     orphan state accept (the ones that do skip on PostgreSQL).
    /// </summary>
    private async Task DeleteRowsLeavingOrphansAsync(
        int mangaId,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            if (TestDatabaseFactory.Backend == TestDatabaseBackend.Sqlite)
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF", cancellationToken);
            }

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM \"MangaSeries\" WHERE \"Id\" = {mangaId}",
                cancellationToken
            );
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    ///     Fails every DELETE against the Chapters table before it runs, simulating a row-removal
    ///     failure during marker recovery.
    /// </summary>
    private sealed class FailingChapterDeleteInterceptor : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            MaybeThrow(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            MaybeThrow(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            MaybeThrow(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            MaybeThrow(command);
            return ValueTask.FromResult(result);
        }

        private void MaybeThrow(DbCommand command)
        {
            if (!Enabled)
            {
                return;
            }

            string sql = command.CommandText;
            if (
                sql.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("\"Chapters\"", StringComparison.Ordinal)
            )
            {
                throw new InvalidOperationException("Simulated chapter row removal failure.");
            }
        }
    }

    /// <summary>
    ///     Records the write commands the deletion issues against the marker/chapter/manga tables
    ///     so tests can pin the commit ordering (marker before removal, marker removal last).
    ///     <para>
    ///         EF Core 10 routes the INSERT/DELETE statements SaveChanges generates through the
    ///         reader pipeline (they carry <c>RETURNING</c> clauses), so the reader callbacks must
    ///         be recorded too; the non-query pair is kept for relational <c>ExecuteDelete</c>-style
    ///         statements.
    ///     </para>
    /// </summary>
    private sealed class DeletionEventRecorder : DbCommandInterceptor
    {
        public List<string> Events { get; } = [];

        public override int NonQueryExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result
        )
        {
            Record(command);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            Record(command);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            string sql = command.CommandText;
            bool isInsert = sql.TrimStart()
                .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase);
            bool isDelete = sql.TrimStart()
                .StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
            if (!isInsert && !isDelete)
            {
                return;
            }

            if (sql.Contains("\"DeletionMarkers\"", StringComparison.Ordinal))
            {
                Events.Add(isInsert ? "marker-insert" : "marker-delete");
            }
            else if (sql.Contains("\"Chapters\"", StringComparison.Ordinal) && isDelete)
            {
                Events.Add("chapter-delete");
            }
            else if (sql.Contains("\"MangaSeries\"", StringComparison.Ordinal) && isDelete)
            {
                Events.Add("manga-delete");
            }
        }
    }
}
