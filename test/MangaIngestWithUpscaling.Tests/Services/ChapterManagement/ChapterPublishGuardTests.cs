using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     The orphan-free publish invariant: the guard is the last check before a staged upscaled
///     artifact is moved into the library, so every outcome it can return — including the
///     deletion-marker race it exists to win — is pinned here against a fresh read of real rows.
///     Markers come from the in-memory <see cref="DeletionMarkerService" />: chapter scopes are
///     opened with <c>BeginChapterDeletion</c> and stay open across the guard call, manga markers
///     are planted with <c>MarkMangaForDeletion</c>.
/// </summary>
public class ChapterPublishGuardTests : IAsyncDisposable
{
    private readonly TestDatabase _database;

    public ChapterPublishGuardTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private async Task<(Library Library, Manga Manga, Chapter Chapter)> SeedAsync(
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(cancellationToken);
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "guard-not-" + Guid.NewGuid()
            ),
            UpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "guard-up-" + Guid.NewGuid()),
        };
        Directory.CreateDirectory(library.NotUpscaledLibraryPath);
        Directory.CreateDirectory(library.UpscaledLibraryPath!);
        var manga = new Manga
        {
            PrimaryTitle = "Series",
            Library = library,
            OtherTitles = [],
            Chapters = [],
        };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        await db.SaveChangesAsync(cancellationToken);
        return (library, manga, chapter);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenIdentityMatchesAndNoMarker_ReturnsOkWithFreshSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(ct);
        DeletionMarkerService markers = new();

        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            manga.Id,
            chapter.RelativePath,
            chapter.FileName,
            ct
        );

        Assert.Equal(ChapterPublishValidationOutcome.Ok, result.Outcome);
        Assert.Null(result.Reason);
        ChapterPublishGuardSnapshot snapshot = result.FreshChapter!;
        Assert.Equal(chapter.Id, snapshot.ChapterId);
        Assert.Equal(manga.Id, snapshot.MangaId);
        Assert.Equal(chapter.RelativePath, snapshot.RelativePath);
        Assert.Equal(chapter.FileName, snapshot.FileName);
        Assert.True(snapshot.IsUpscaled);
        Assert.Equal(library.Id, snapshot.LibraryId);
        Assert.Equal(library.NotUpscaledLibraryPath, snapshot.NotUpscaledLibraryPath);
        Assert.Equal(library.UpscaledLibraryPath, snapshot.UpscaledLibraryPath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenChapterRowIsGone_ReturnsChapterMissingWithoutSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedAsync(ct);
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            db.Chapters.Remove(tracked);
            await db.SaveChangesAsync(ct);
        }

        DeletionMarkerService markers = new();
        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            manga.Id,
            null,
            null,
            ct
        );

        Assert.Equal(ChapterPublishValidationOutcome.ChapterMissing, result.Outcome);
        Assert.Null(result.FreshChapter);
        Assert.Contains(chapter.Id.ToString(), result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenMangaRowIsGone_ReturnsMangaMissing()
    {
        // The orphan state (a chapter row whose manga row is gone) can only be produced where the
        // provider does not enforce the foreign key; PostgreSQL always enforces it, so the setup
        // is skipped there rather than weakened into a different outcome.
        Assert.SkipWhen(
            TestDatabaseFactory.Backend == TestDatabaseBackend.Postgres,
            "PostgreSQL enforces the chapter->manga foreign key, so the orphan setup cannot exist."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, _, Chapter chapter) = await SeedAsync(ct);
        int mangaId = chapter.MangaId;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            int libraryId = await db
                .MangaSeries.AsNoTracking()
                .Where(m => m.Id == mangaId)
                .Select(m => m.LibraryId)
                .SingleAsync(ct);
            try
            {
                // Microsoft.Data.Sqlite enforces foreign keys by default and the model cascades
                // library -> manga -> chapter, so a plain DELETE would wipe the chapter rows too.
                // Turn enforcement off on the open connection for the duration of the delete so
                // only the library row goes and the manga/chapter rows survive as orphans.
                await db.Database.OpenConnectionAsync(ct);
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF", ct);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM \"Libraries\" WHERE \"Id\" = {libraryId}",
                    ct
                );
            }
            catch (Exception ex) when (ReferencesForeignKey(ex))
            {
                Assert.Skip("Foreign key enforcement blocks the orphan setup on this provider.");
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        DeletionMarkerService markers = new();
        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            mangaId,
            null,
            null,
            ct
        );

        Assert.Equal(ChapterPublishValidationOutcome.MangaMissing, result.Outcome);
        Assert.Null(result.FreshChapter);
        Assert.Contains(mangaId.ToString(), result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenChapterScopedMarkerActive_ReturnsDeletionMarkedWithSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(ct);
        DeletionMarkerService markers = new();
        // The chapter-deletion scope is alive across the guard call, exactly like the inline
        // chapter-deletion flow that owns the marker while it deletes.
        using IDisposable scope = markers.BeginChapterDeletion(manga.Id, chapter.Id, library.Id);

        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            manga.Id,
            chapter.RelativePath,
            chapter.FileName,
            ct
        );

        Assert.Equal(ChapterPublishValidationOutcome.DeletionMarked, result.Outcome);
        // The marker wins even though the identity expectations still match: the publish must
        // discard its output, and the snapshot lets the caller re-resolve afterwards.
        ChapterPublishGuardSnapshot snapshot = result.FreshChapter!;
        Assert.Equal(chapter.Id, snapshot.ChapterId);
        Assert.Equal(manga.Id, snapshot.MangaId);
        Assert.Equal(library.Id, snapshot.LibraryId);
        Assert.Contains("deletion marker", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenMangaScopedMarkerActive_ReturnsDeletionMarked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(ct);
        // A manga-scoped marker (planted without chapter ids) covers every chapter of the manga.
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(1, manga.Id, library.Id);

        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            manga.Id,
            chapter.RelativePath,
            chapter.FileName,
            ct
        );

        Assert.Equal(ChapterPublishValidationOutcome.DeletionMarked, result.Outcome);
        Assert.NotNull(result.FreshChapter);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenMarkersTargetOtherChaptersOrManga_ReturnsOk()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(ct);
        // Markers referencing neither this chapter nor its manga must not collide: the
        // chapter-scoped clause matches the chapter id exactly and the manga-scoped clause the
        // manga id exactly. (Any marker referencing this manga — even a chapter-scoped marker
        // for a sibling chapter — covers this chapter's publish by the manga clause.)
        DeletionMarkerService markers = new();
        using IDisposable scope = markers.BeginChapterDeletion(
            manga.Id + 1000,
            chapter.Id + 1000,
            library.Id
        );
        markers.MarkMangaForDeletion(2, manga.Id + 2000, library.Id);

        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            manga.Id,
            chapter.RelativePath,
            chapter.FileName,
            ct
        );

        Assert.Equal(ChapterPublishValidationOutcome.Ok, result.Outcome);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenIdentityChanged_ReturnsChapterChangedWithFreshSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(ct);
        // The chapter moved under the publish: the stored row now lives at a new path.
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            tracked.RelativePath = Path.Combine("Moved Series", "Chapter 1.cbz");
            await db.SaveChangesAsync(ct);
        }

        DeletionMarkerService markers = new();
        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            manga.Id,
            chapter.RelativePath, // the stale expectation
            chapter.FileName,
            ct
        );

        Assert.Equal(ChapterPublishValidationOutcome.ChapterChanged, result.Outcome);
        // The caller gets the fresh snapshot so it can re-resolve the destination instead of
        // publishing against the stale path.
        ChapterPublishGuardSnapshot snapshot = result.FreshChapter!;
        Assert.Equal(Path.Combine("Moved Series", "Chapter 1.cbz"), snapshot.RelativePath);
        Assert.Equal(manga.Id, snapshot.MangaId);
        Assert.Contains(
            "changed while the output was computed",
            result.Reason,
            StringComparison.Ordinal
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenFileNameOrMangaExpectationDiffers_ReturnsChapterChanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedAsync(ct);
        DeletionMarkerService markers = new();

        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult fileNameMismatch =
            await ChapterPublishGuard.TryValidateChapterPublishAsync(
                freshDb,
                markers,
                chapter.Id,
                manga.Id,
                null,
                "Different Name.cbz",
                ct
            );
        Assert.Equal(ChapterPublishValidationOutcome.ChapterChanged, fileNameMismatch.Outcome);

        // A different manga expectation means the chapter moved between series: never publish.
        ChapterPublishGuardResult mangaMismatch =
            await ChapterPublishGuard.TryValidateChapterPublishAsync(
                freshDb,
                markers,
                chapter.Id,
                expectedMangaId: manga.Id + 1000,
                null,
                null,
                ct
            );
        Assert.Equal(ChapterPublishValidationOutcome.ChapterChanged, mangaMismatch.Outcome);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryValidate_WhenMarkerAndIdentityBothChanged_MarkerWins()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(ct);
        DeletionMarkerService markers = new();
        using IDisposable scope = markers.BeginChapterDeletion(manga.Id, chapter.Id, library.Id);
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            tracked.FileName = "Renamed.cbz";
            await db.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext freshDb = await _database.CreateContextAsync(ct);
        ChapterPublishGuardResult result = await ChapterPublishGuard.TryValidateChapterPublishAsync(
            freshDb,
            markers,
            chapter.Id,
            manga.Id,
            null,
            "Chapter 1.cbz", // the stale expectation
            ct
        );

        // The deletion marker is the source of truth and is checked before the identity
        // comparison: a marked chapter must never be published, however it changed.
        Assert.Equal(ChapterPublishValidationOutcome.DeletionMarked, result.Outcome);
    }

    private static bool ReferencesForeignKey(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
