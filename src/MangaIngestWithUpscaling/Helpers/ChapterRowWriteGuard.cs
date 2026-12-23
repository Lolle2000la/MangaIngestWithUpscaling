using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Outcome of <see cref="ChapterRowWriteGuard.TryMarkUpscaledAsync" /> when the guarded row
///     was no longer in the state the caller last observed.
/// </summary>
internal enum ChapterMarkUpscaledOutcome
{
    Updated,
    Deleted,
    Changed,
}

/// <summary>
///     Deferred fresh-row guards for long-lived tracked chapter writes: work that stages or
///     publishes files before a database save must prove the live chapter row still matches the
///     tracked snapshot it was planned from.
/// </summary>
/// <remarks>
///     <para>
///         Background workers and long-lived scoped contexts load chapter rows, then spend
///         seconds packing/publishing archives before saving. A concurrent UI delete or rename or
///         another worker can remove or rewrite those rows in that window; a plain
///         <c>SaveChanges</c> then silently overwrites the newer row (or misses it and throws an
///         opaque 0-row concurrency error only after files were already published).
///     </para>
///     <para>
///         All validation here is fail-closed and reads fresh <c>AsNoTracking</c> rows under the
///         caller's held library mutation gate, so it runs before any database write and never
///         mutates the change tracker on failure. Callers keep their existing journal/recovery
///         witness semantics: the save failure is reported through the channel each flow already
///         understands (recovery + rethrow for merge plans, pre-commit rollback/unknown-witness
///         preservation for reverts), and no outer transaction is introduced that would change
///         EF's <c>SaveChanges</c> commit semantics or the existing commit-then-throw witness tests.
///     </para>
/// </remarks>
internal static class ChapterRowWriteGuard
{
    /// <summary>
    ///     Atomically marks <paramref name="expected" />'s chapter row upscaled with
    ///     <paramref name="upscalerProfileId" /> using a single conditional update guarded on every
    ///     mutable field of the snapshot the caller last committed. Returns
    ///     <see cref="ChapterMarkUpscaledOutcome.Deleted" /> when the row no longer exists and
    ///     <see cref="ChapterMarkUpscaledOutcome.Changed" /> when it exists but any guarded field
    ///     changed; on a conflict the tracked entity and database are untouched. On success the
    ///     tracked chapter is synchronised with the committed values and left <c>Unchanged</c> so
    ///     no pending <c>Modified</c> entry remains for a later save to write stale values.
    /// </summary>
    public static async Task<ChapterMarkUpscaledOutcome> TryMarkUpscaledAsync(
        ApplicationDbContext dbContext,
        Chapter expected,
        int? upscalerProfileId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(expected);

        // Capture the guard state into locals so the predicate is translatable by every provider.
        int guardId = expected.Id;
        int guardMangaId = expected.MangaId;
        string guardFileName = expected.FileName;
        string guardRelativePath = expected.RelativePath;
        bool guardIsUpscaled = expected.IsUpscaled;
        int? guardUpscalerProfileId = expected.UpscalerProfileId;

        // Nullable profile predicates must be separate branches: equality against a captured null
        // does not translate to IS NULL reliably across SQLite and PostgreSQL.
        IQueryable<Chapter> guardedRows;
        if (guardUpscalerProfileId is { } guardProfileId)
        {
            guardedRows = dbContext.Chapters.Where(c =>
                c.Id == guardId
                && c.MangaId == guardMangaId
                && c.FileName == guardFileName
                && c.RelativePath == guardRelativePath
                && c.IsUpscaled == guardIsUpscaled
                && c.UpscalerProfileId == guardProfileId
            );
        }
        else
        {
            guardedRows = dbContext.Chapters.Where(c =>
                c.Id == guardId
                && c.MangaId == guardMangaId
                && c.FileName == guardFileName
                && c.RelativePath == guardRelativePath
                && c.IsUpscaled == guardIsUpscaled
                && c.UpscalerProfileId == null
            );
        }

        bool alreadyMatchesTarget = guardIsUpscaled && guardUpscalerProfileId == upscalerProfileId;
        if (alreadyMatchesTarget)
        {
            // No column would change (so ModifiedAt must not be bumped), but the row must still
            // exist and still match the guarded snapshot.
            if (!await guardedRows.AnyAsync(cancellationToken))
            {
                return await ClassifyConflictAsync(dbContext, guardId, cancellationToken);
            }

            SynchroniseTrackedChapter(
                dbContext,
                expected,
                targetIsUpscaled: true,
                targetUpscalerProfileId: upscalerProfileId,
                targetModifiedAt: null
            );
            return ChapterMarkUpscaledOutcome.Updated;
        }

        bool skipTimestampUpdates = dbContext.SkipTimestampUpdates;
        DateTime modifiedAt = DateTime.UtcNow;
        int affected = await guardedRows.ExecuteUpdateAsync(
            setters =>
            {
                setters.SetProperty(c => c.IsUpscaled, true);
                if (upscalerProfileId is { } targetProfileId)
                {
                    setters.SetProperty(c => c.UpscalerProfileId, targetProfileId);
                }
                else
                {
                    setters.SetProperty(c => c.UpscalerProfileId, (int?)null);
                }

                if (!skipTimestampUpdates)
                {
                    setters.SetProperty(c => c.ModifiedAt, modifiedAt);
                }
            },
            cancellationToken
        );

        if (affected != 1)
        {
            return await ClassifyConflictAsync(dbContext, guardId, cancellationToken);
        }

        SynchroniseTrackedChapter(
            dbContext,
            expected,
            targetIsUpscaled: true,
            targetUpscalerProfileId: upscalerProfileId,
            targetModifiedAt: skipTimestampUpdates ? null : modifiedAt
        );
        return ChapterMarkUpscaledOutcome.Updated;
    }

    /// <summary>
    ///     Validates every tracked <see cref="Chapter" /> that is about to be saved (<c>Modified</c>
    ///     or <c>Deleted</c>) against a fresh <c>AsNoTracking</c> row before any write. Throws
    ///     <see cref="DbUpdateConcurrencyException" /> when the live row was removed or any guarded
    ///     field differs from the values the tracked entity was loaded with. The change tracker is
    ///     left untouched on failure.
    /// </summary>
    public static async Task ValidateTrackedChapterRowsAsync(
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        dbContext.ChangeTracker.DetectChanges();
        foreach (
            EntityEntry<Chapter> entry in dbContext
                .ChangeTracker.Entries<Chapter>()
                .Where(entry => entry.State is EntityState.Modified or EntityState.Deleted)
                .ToList()
        )
        {
            PropertyValues original = entry.OriginalValues;
            int chapterId = (int)original[nameof(Chapter.Id)]!;
            int mangaId = (int)original[nameof(Chapter.MangaId)]!;
            string fileName = (string)original[nameof(Chapter.FileName)]!;
            string relativePath = (string)original[nameof(Chapter.RelativePath)]!;
            bool isUpscaled = (bool)original[nameof(Chapter.IsUpscaled)]!;
            int? upscalerProfileId = (int?)original[nameof(Chapter.UpscalerProfileId)];

            Chapter? fresh = await dbContext
                .Chapters.AsNoTracking()
                .FirstOrDefaultAsync(chapter => chapter.Id == chapterId, cancellationToken);
            if (fresh is null)
            {
                throw new DbUpdateConcurrencyException(
                    $"Refusing to save chapter row {chapterId} ('{fileName}', '{relativePath}'): the row was removed concurrently after it was loaded (current FileName: <missing>, current RelativePath: <missing>)."
                );
            }

            if (
                fresh.MangaId != mangaId
                || !string.Equals(fresh.FileName, fileName, StringComparison.Ordinal)
                || !string.Equals(fresh.RelativePath, relativePath, StringComparison.Ordinal)
                || fresh.IsUpscaled != isUpscaled
                || fresh.UpscalerProfileId != upscalerProfileId
            )
            {
                throw new DbUpdateConcurrencyException(
                    $"Refusing to save chapter row {chapterId} ('{fileName}', '{relativePath}'): the row changed concurrently after it was loaded (current FileName: '{fresh.FileName}', current RelativePath: '{fresh.RelativePath}')."
                );
            }
        }
    }

    /// <summary>
    ///     Runs <see cref="ValidateTrackedChapterRowsAsync" /> and only then saves. This is the
    ///     save callback for chapter-merging/revert flows whose files and journal are already
    ///     published: a concurrent row change fails closed before any database write rather than
    ///     committing a stale overwrite or a 0-row edge update.
    /// </summary>
    public static async Task GuardedSaveChangesAsync(
        ApplicationDbContext dbContext,
        CancellationToken cancellationToken = default
    )
    {
        await ValidateTrackedChapterRowsAsync(dbContext, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static async Task<ChapterMarkUpscaledOutcome> ClassifyConflictAsync(
        ApplicationDbContext dbContext,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        Chapter? fresh = await dbContext
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(chapter => chapter.Id == chapterId, cancellationToken);
        return fresh is null
            ? ChapterMarkUpscaledOutcome.Deleted
            : ChapterMarkUpscaledOutcome.Changed;
    }

    private static void SynchroniseTrackedChapter(
        ApplicationDbContext dbContext,
        Chapter expected,
        bool targetIsUpscaled,
        int? targetUpscalerProfileId,
        DateTime? targetModifiedAt
    )
    {
        EntityEntry<Chapter> entry = dbContext.Entry(expected);
        if (entry.State == EntityState.Detached)
        {
            expected.IsUpscaled = targetIsUpscaled;
            expected.UpscalerProfileId = targetUpscalerProfileId;
            if (targetModifiedAt is DateTime detachedModifiedAt)
            {
                expected.ModifiedAt = detachedModifiedAt;
            }

            return;
        }

        // The conditional update already wrote the row. Write the committed values through the
        // entry, adopt them as the new original snapshot, and leave the entry Unchanged so no
        // pending Modified entry can later write stale tracked columns over the live row.
        entry.CurrentValues[nameof(Chapter.IsUpscaled)] = targetIsUpscaled;
        entry.CurrentValues[nameof(Chapter.UpscalerProfileId)] = targetUpscalerProfileId;
        if (targetModifiedAt is DateTime modifiedAt)
        {
            entry.CurrentValues[nameof(Chapter.ModifiedAt)] = modifiedAt;
        }

        entry.OriginalValues.SetValues(entry.CurrentValues);
        entry.State = EntityState.Unchanged;
    }
}
