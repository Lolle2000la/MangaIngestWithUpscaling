using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Covers the shared deferred chapter-row guard: atomic guarded upsert/mark of chapter rows,
///     fail-closed fresh-row validation of tracked chapter mutations, and the guarded save used by
///     merge/revert paths after files are published.
/// </summary>
public class ChapterRowWriteGuardTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _libraryRoot;

    public ChapterRowWriteGuardTests()
    {
        _database = TestDatabaseFactory.Create();
        _libraryRoot = Path.Combine(
            Directory.CreateTempSubdirectory("chapter-row-guard-").FullName,
            "library"
        );
        Directory.CreateDirectory(_libraryRoot);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        string? root = Path.GetDirectoryName(_libraryRoot);
        if (root is not null && Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryMarkUpscaledAsync_MatchingSnapshot_UpdatesRowSynchronisesTrackedValuesAndClearsModifiedState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int chapterId;
        int profileId;
        DateTime oldModifiedAt = DateTime.UtcNow.AddMinutes(-5);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            (Chapter chapter, UpscalerProfile profile) = await SeedChapterAsync(
                seed,
                oldModifiedAt,
                cancellationToken: ct
            );
            chapterId = chapter.Id;
            profileId = profile.Id;
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);
        // Make a real pending modification on a non-guarded property so the guard must clear the
        // stale Modified entry on success instead of leaving a pending write behind.
        tracked.CreatedAt = tracked.CreatedAt.AddDays(-1);
        Assert.True(db.ChangeTracker.HasChanges());

        ChapterMarkUpscaledOutcome outcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
            db,
            tracked,
            profileId,
            ct
        );

        Assert.Equal(ChapterMarkUpscaledOutcome.Updated, outcome);
        Assert.True(tracked.IsUpscaled);
        Assert.Equal(profileId, tracked.UpscalerProfileId);
        Assert.True(tracked.ModifiedAt > oldModifiedAt);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked).State);
        Assert.False(db.ChangeTracker.HasChanges());

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter fresh = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapterId, ct);
        Assert.True(fresh.IsUpscaled);
        Assert.Equal(profileId, fresh.UpscalerProfileId);
        AssertSameTimestamp(tracked.ModifiedAt, fresh.ModifiedAt);
        Assert.Equal(tracked.IsUpscaled, fresh.IsUpscaled);
        Assert.Equal(tracked.UpscalerProfileId, fresh.UpscalerProfileId);
        Assert.Equal(tracked.RelativePath, fresh.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryMarkUpscaledAsync_RowAlreadyAtTarget_DoesNotBumpTimestampAndDetectsConcurrentChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int chapterId;
        int profileId;
        DateTime oldModifiedAt = DateTime.UtcNow.AddMinutes(-5);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            (Chapter chapter, UpscalerProfile profile) = await SeedChapterAsync(
                seed,
                oldModifiedAt,
                upscaled: true,
                cancellationToken: ct
            );
            chapterId = chapter.Id;
            profileId = profile.Id;
        }

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            ChapterMarkUpscaledOutcome outcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                db,
                tracked,
                profileId,
                ct
            );
            Assert.Equal(ChapterMarkUpscaledOutcome.Updated, outcome);
            AssertSameTimestamp(oldModifiedAt, tracked.ModifiedAt);
        }

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter fresh = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapterId, ct);
            AssertSameTimestamp(oldModifiedAt, fresh.ModifiedAt);
        }

        // A row that already matched the target flags but was renamed concurrently is classified
        // Changed by the same guarded predicate, with no timestamp bump.
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            await using (ApplicationDbContext concurrent = await _database.CreateContextAsync(ct))
            {
                Chapter other = await concurrent.Chapters.SingleAsync(c => c.Id == chapterId, ct);
                other.FileName = "Chapter 1-renamed.cbz";
                other.RelativePath = Path.Combine("Series", "Chapter 1-renamed.cbz");
                await concurrent.SaveChangesAsync(ct);
            }

            ChapterMarkUpscaledOutcome outcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                db,
                tracked,
                profileId,
                ct
            );
            Assert.Equal(ChapterMarkUpscaledOutcome.Changed, outcome);
            Assert.Equal("Chapter 1.cbz", tracked.FileName);
            AssertSameTimestamp(oldModifiedAt, tracked.ModifiedAt);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryMarkUpscaledAsync_SkipTimestampUpdates_LeavesModifiedAtUnchanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int chapterId;
        int profileId;
        DateTime oldModifiedAt = DateTime.UtcNow.AddMinutes(-7);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            (Chapter chapter, UpscalerProfile profile) = await SeedChapterAsync(
                seed,
                oldModifiedAt,
                cancellationToken: ct
            );
            chapterId = chapter.Id;
            profileId = profile.Id;
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        db.SkipTimestampUpdates = true;
        Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);

        ChapterMarkUpscaledOutcome outcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
            db,
            tracked,
            profileId,
            ct
        );

        Assert.Equal(ChapterMarkUpscaledOutcome.Updated, outcome);
        AssertSameTimestamp(oldModifiedAt, tracked.ModifiedAt);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter fresh = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapterId, ct);
        Assert.True(fresh.IsUpscaled);
        Assert.Equal(profileId, fresh.UpscalerProfileId);
        AssertSameTimestamp(oldModifiedAt, fresh.ModifiedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryMarkUpscaledAsync_DeletedOrChangedRow_ReturnsOutcomeWithoutMutatingTrackedOrDb()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int deletedId;
        int changedId;
        int profileId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            (Chapter deletedChapter, UpscalerProfile profile) = await SeedChapterAsync(
                seed,
                DateTime.UtcNow.AddMinutes(-5),
                cancellationToken: ct
            );
            deletedId = deletedChapter.Id;
            profileId = profile.Id;
            var second = new Chapter
            {
                FileName = "Chapter 2.cbz",
                RelativePath = Path.Combine("Series", "Chapter 2.cbz"),
                Manga = deletedChapter.Manga,
                MangaId = deletedChapter.MangaId,
            };
            seed.Chapters.Add(second);
            await seed.SaveChangesAsync(ct);
            changedId = second.Id;
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedDeleted = await db.Chapters.SingleAsync(c => c.Id == deletedId, ct);
        Chapter trackedChanged = await db.Chapters.SingleAsync(c => c.Id == changedId, ct);
        await using (ApplicationDbContext concurrent = await _database.CreateContextAsync(ct))
        {
            Chapter rowToDelete = await concurrent.Chapters.SingleAsync(c => c.Id == deletedId, ct);
            concurrent.Chapters.Remove(rowToDelete);
            Chapter rowToRename = await concurrent.Chapters.SingleAsync(c => c.Id == changedId, ct);
            rowToRename.FileName = "Chapter 2-renamed.cbz";
            rowToRename.RelativePath = Path.Combine("Series", "Chapter 2-renamed.cbz");
            await concurrent.SaveChangesAsync(ct);
        }

        ChapterMarkUpscaledOutcome deletedOutcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
            db,
            trackedDeleted,
            profileId,
            ct
        );
        ChapterMarkUpscaledOutcome changedOutcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
            db,
            trackedChanged,
            profileId,
            ct
        );

        Assert.Equal(ChapterMarkUpscaledOutcome.Deleted, deletedOutcome);
        Assert.Equal(ChapterMarkUpscaledOutcome.Changed, changedOutcome);
        Assert.False(trackedDeleted.IsUpscaled);
        Assert.Null(trackedDeleted.UpscalerProfileId);
        Assert.False(trackedChanged.IsUpscaled);
        Assert.Null(trackedChanged.UpscalerProfileId);
        Assert.Equal("Chapter 2.cbz", trackedChanged.FileName);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChanged).State);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == deletedId, ct));
        Chapter freshChanged = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == changedId, ct);
        Assert.Equal("Chapter 2-renamed.cbz", freshChanged.FileName);
        Assert.False(freshChanged.IsUpscaled);
        Assert.Null(freshChanged.UpscalerProfileId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GuardedSaveChangesAsync_ConcurrentDeleteOrRenameOfTrackedChapter_ThrowsBeforeAnyWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int deletedId;
        int renamedId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var library = new Library { Name = "Library", NotUpscaledLibraryPath = _libraryRoot };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var deletedChapter = new Chapter
            {
                FileName = "Chapter 3.cbz",
                RelativePath = Path.Combine("Series", "Chapter 3.cbz"),
                Manga = manga,
            };
            var renamedChapter = new Chapter
            {
                FileName = "Chapter 4.cbz",
                RelativePath = Path.Combine("Series", "Chapter 4.cbz"),
                Manga = manga,
            };
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            seed.Chapters.AddRange(deletedChapter, renamedChapter);
            await seed.SaveChangesAsync(ct);
            deletedId = deletedChapter.Id;
            renamedId = renamedChapter.Id;
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedDeleted = await db.Chapters.SingleAsync(c => c.Id == deletedId, ct);
        Chapter trackedRenamed = await db.Chapters.SingleAsync(c => c.Id == renamedId, ct);
        await using (ApplicationDbContext concurrent = await _database.CreateContextAsync(ct))
        {
            Chapter rowToDelete = await concurrent.Chapters.SingleAsync(c => c.Id == deletedId, ct);
            concurrent.Chapters.Remove(rowToDelete);
            Chapter rowToRename = await concurrent.Chapters.SingleAsync(c => c.Id == renamedId, ct);
            rowToRename.FileName = "Chapter 4-renamed.cbz";
            rowToRename.RelativePath = Path.Combine("Series", "Chapter 4-renamed.cbz");
            await concurrent.SaveChangesAsync(ct);
        }

        trackedDeleted.FileName = "Chapter 3-merged.cbz";
        trackedDeleted.RelativePath = Path.Combine("Series", "Chapter 3-merged.cbz");
        trackedRenamed.FileName = "Chapter 4-merged.cbz";
        trackedRenamed.RelativePath = Path.Combine("Series", "Chapter 4-merged.cbz");

        DbUpdateConcurrencyException deletedError =
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                ChapterRowWriteGuard.GuardedSaveChangesAsync(db, ct)
            );
        Assert.Contains($"chapter row {deletedId}", deletedError.Message, StringComparison.Ordinal);
        Assert.Contains("Chapter 3.cbz", deletedError.Message, StringComparison.Ordinal);

        // Drop the deleted entry from this test's tracker so the second guarded save reaches the
        // renamed tracked entry (which was loaded before the concurrent rename, like a long-lived
        // worker) and rejects it with the current file name in the message.
        db.Entry(trackedDeleted).State = EntityState.Detached;
        DbUpdateConcurrencyException renamedError =
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                ChapterRowWriteGuard.GuardedSaveChangesAsync(db, ct)
            );
        Assert.Contains($"chapter row {renamedId}", renamedError.Message, StringComparison.Ordinal);
        Assert.Contains("Chapter 4-renamed.cbz", renamedError.Message, StringComparison.Ordinal);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == deletedId, ct));
        Chapter freshRenamed = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == renamedId, ct);
        Assert.Equal("Chapter 4-renamed.cbz", freshRenamed.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 4-renamed.cbz"), freshRenamed.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryMarkUpscaledAsync_TimestampOnlyConcurrentChange_IsNotPartOfGuardAndUpdatesNormally()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int chapterId;
        int profileId;
        DateTime originalCreatedAt;
        DateTime concurrentCreatedAt = new(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            (Chapter chapter, UpscalerProfile profile) = await SeedChapterAsync(
                seed,
                DateTime.UtcNow.AddMinutes(-5),
                cancellationToken: ct
            );
            chapterId = chapter.Id;
            profileId = profile.Id;
            originalCreatedAt = chapter.CreatedAt;
        }

        Assert.NotEqual(concurrentCreatedAt, originalCreatedAt);
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);
        await using (ApplicationDbContext concurrent = await _database.CreateContextAsync(ct))
        {
            Chapter row = await concurrent.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            row.CreatedAt = concurrentCreatedAt;
            await concurrent.SaveChangesAsync(ct);
        }

        ChapterMarkUpscaledOutcome outcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
            db,
            tracked,
            profileId,
            ct
        );

        Assert.Equal(ChapterMarkUpscaledOutcome.Updated, outcome);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter fresh = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapterId, ct);
        Assert.True(fresh.IsUpscaled);
        Assert.Equal(profileId, fresh.UpscalerProfileId);
        Assert.Equal(concurrentCreatedAt, fresh.CreatedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryMarkUpscaledAsync_NullTargetProfile_PreservesNullProfileAcrossPredicateAndSetter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int chapterId;
        DateTime oldModifiedAt = DateTime.UtcNow.AddMinutes(-5);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            (Chapter chapter, _) = await SeedChapterAsync(
                seed,
                oldModifiedAt,
                cancellationToken: ct
            );
            chapterId = chapter.Id;
        }

        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            ChapterMarkUpscaledOutcome outcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                db,
                tracked,
                (int?)null,
                ct
            );
            Assert.Equal(ChapterMarkUpscaledOutcome.Updated, outcome);
            Assert.True(tracked.IsUpscaled);
            Assert.Null(tracked.UpscalerProfileId);
            Assert.Equal(EntityState.Unchanged, db.Entry(tracked).State);
        }

        DateTime afterFirstMark;
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter fresh = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapterId, ct);
            Assert.True(fresh.IsUpscaled);
            Assert.Null(fresh.UpscalerProfileId);
            Assert.True(fresh.ModifiedAt > oldModifiedAt);
            afterFirstMark = fresh.ModifiedAt;
        }

        // The already-at-target null-profile branch must still detect the row and not bump the
        // timestamp, while a non-null target on a null-profile row is still guarded correctly.
        await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
        {
            Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);
            ChapterMarkUpscaledOutcome outcome = await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                db,
                tracked,
                (int?)null,
                ct
            );
            Assert.Equal(ChapterMarkUpscaledOutcome.Updated, outcome);
            Assert.Equal(afterFirstMark, tracked.ModifiedAt);
        }

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter fresh = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapterId, ct);
            Assert.Equal(afterFirstMark, fresh.ModifiedAt);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GuardedSaveChangesAsync_FreshTrackedChange_CommitsNormally()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int chapterId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            (Chapter chapter, _) = await SeedChapterAsync(
                seed,
                DateTime.UtcNow.AddMinutes(-5),
                cancellationToken: ct
            );
            chapterId = chapter.Id;
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter tracked = await db.Chapters.SingleAsync(c => c.Id == chapterId, ct);
        tracked.FileName = "Chapter 1-merged.cbz";
        tracked.RelativePath = Path.Combine("Series", "Chapter 1-merged.cbz");

        await ChapterRowWriteGuard.GuardedSaveChangesAsync(db, ct);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter fresh = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapterId, ct);
        Assert.Equal("Chapter 1-merged.cbz", fresh.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 1-merged.cbz"), fresh.RelativePath);
    }

    private static void AssertSameTimestamp(DateTime expected, DateTime actual)
    {
        // PostgreSQL timestamps have microsecond precision (10 ticks) while SQLite preserves
        // 100ns ticks; allow only the storage-rounding difference so a real timestamp bump fails.
        const long microsecondTicks = 10;
        long deltaTicks = Math.Abs(expected.Ticks - actual.Ticks);
        Assert.True(
            deltaTicks <= microsecondTicks,
            $"Expected timestamp {expected:O} but was {actual:O} (difference {deltaTicks} ticks)."
        );
    }

    private static async Task<(Chapter Chapter, UpscalerProfile Profile)> SeedChapterAsync(
        ApplicationDbContext context,
        DateTime modifiedAt,
        bool upscaled = false,
        CancellationToken cancellationToken = default
    )
    {
        var profile = new UpscalerProfile
        {
            Name = "Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 80,
        };
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "chapter-row-guard-library"),
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = upscaled,
            UpscalerProfile = upscaled ? profile : null,
            ModifiedAt = modifiedAt,
        };
        context.UpscalerProfiles.Add(profile);
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.Chapters.Add(chapter);
        context.SkipTimestampUpdates = true;
        await context.SaveChangesAsync(cancellationToken);
        return (chapter, profile);
    }
}
