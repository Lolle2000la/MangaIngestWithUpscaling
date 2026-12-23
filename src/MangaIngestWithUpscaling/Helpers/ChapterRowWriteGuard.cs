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
///         All validation here is fail-closed and reads fresh <c>AsNoTracking</c> rows, so it runs
///         before any database write and never mutates the change tracker on failure. The
///         conditional update in <see cref="TryMarkUpscaledAsync" /> and the validation in
///         <see cref="ValidateTrackedChapterRowsAsync" /> are only serialised against other
///         library writers while the caller holds the library mutation gate for the affected
///         library roots: <see cref="TryMarkUpscaledAsync" /> callers acquire that gate
///         themselves (for example a <see cref="LibraryMutationBatch" />), and guarded save
///         callers reach it through <see cref="LibraryGraphMutationVersioning.SaveGraphChangesAsync" />
///         (which acquires the gate whenever a guarded chapter field or row is pending). Callers
///         keep their existing journal/recovery witness semantics: the save failure is reported
///         through the channel each flow already understands (recovery + rethrow for merge plans,
///         pre-commit rollback/unknown-witness preservation for reverts), and no outer transaction
///         is introduced that would change EF's <c>SaveChanges</c> commit semantics or the
///         existing commit-then-throw witness tests.
///     </para>
///     <para>
///         The guarded snapshot is the six row-identity/upscale columns <see cref="Chapter.Id" />,
///         <see cref="Chapter.MangaId" />, <see cref="Chapter.FileName" />,
///         <see cref="Chapter.RelativePath" />, <see cref="Chapter.IsUpscaled" /> and
///         <see cref="Chapter.UpscalerProfileId" />. Timestamps (<see cref="Chapter.CreatedAt" />,
///         <see cref="Chapter.ModifiedAt" />) and navigation properties are deliberately not part
///         of the guard predicate. <see cref="TryMarkUpscaledAsync" /> resets the tracked chapter
///         entry to <c>Unchanged</c> with the committed guarded values, which discards any pending
///         edits on that tracked instance (including non-guarded columns); callers must not hold
///         unrelated pending edits on the same tracked chapter.
///     </para>
/// </remarks>
internal static class ChapterRowWriteGuard
{
    /// <summary>
    ///     Builds the equality query over the guarded chapter snapshot columns
    ///     (<see cref="Chapter.Id" />, <see cref="Chapter.MangaId" />,
    ///     <see cref="Chapter.FileName" />, <see cref="Chapter.RelativePath" />,
    ///     <see cref="Chapter.IsUpscaled" /> and <see cref="Chapter.UpscalerProfileId" />). This is
    ///     shared with <c>LibraryIntegrityChecker.PersistChapterMutationsAsync</c>, which keeps its
    ///     own tracked-state detachment, updated-column set and failure channel. Timestamps are not
    ///     guarded.
    /// </summary>
    internal static IQueryable<Chapter> BuildGuardedRowQuery(
        ApplicationDbContext dbContext,
        int guardId,
        int guardMangaId,
        string guardFileName,
        string guardRelativePath,
        bool guardIsUpscaled,
        int? guardUpscalerProfileId
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        // Nullable profile predicates must be separate branches: equality against a captured null
        // does not translate to IS NULL reliably across SQLite and PostgreSQL.
        if (guardUpscalerProfileId is { } guardProfileId)
        {
            return dbContext.Chapters.Where(c =>
                c.Id == guardId
                && c.MangaId == guardMangaId
                && c.FileName == guardFileName
                && c.RelativePath == guardRelativePath
                && c.IsUpscaled == guardIsUpscaled
                && c.UpscalerProfileId == guardProfileId
            );
        }

        return dbContext.Chapters.Where(c =>
            c.Id == guardId
            && c.MangaId == guardMangaId
            && c.FileName == guardFileName
            && c.RelativePath == guardRelativePath
            && c.IsUpscaled == guardIsUpscaled
            && c.UpscalerProfileId == null
        );
    }

    /// <summary>
    ///     Atomically marks <paramref name="expected" />'s chapter row upscaled with
    ///     <paramref name="upscalerProfileId" /> using a single conditional update guarded on the
    ///     guarded graph/upscale snapshot columns (<see cref="Chapter.Id" />,
    ///     <see cref="Chapter.MangaId" />, <see cref="Chapter.FileName" />,
    ///     <see cref="Chapter.RelativePath" />, <see cref="Chapter.IsUpscaled" /> and
    ///     <see cref="Chapter.UpscalerProfileId" />; timestamps are not part of the predicate).
    ///     The caller must hold the library mutation gate covering the chapter's library roots.
    ///     Returns <see cref="ChapterMarkUpscaledOutcome.Deleted" /> when the row no longer exists
    ///     and <see cref="ChapterMarkUpscaledOutcome.Changed" /> when it exists but any guarded field
    ///     changed; on a conflict the tracked entity and database are untouched. On success the
    ///     tracked chapter is synchronised with the committed values and left <c>Unchanged</c> so
    ///     no pending <c>Modified</c> entry remains for a later save to write stale values; any
    ///     other pending edits on that tracked chapter instance are discarded.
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

        IQueryable<Chapter> guardedRows = BuildGuardedRowQuery(
            dbContext,
            guardId,
            guardMangaId,
            guardFileName,
            guardRelativePath,
            guardIsUpscaled,
            guardUpscalerProfileId
        );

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
    ///     field differs from the values the tracked entity was loaded with. The guarded fields
    ///     are <see cref="Chapter.MangaId" />, <see cref="Chapter.FileName" />,
    ///     <see cref="Chapter.RelativePath" />, <see cref="Chapter.IsUpscaled" /> and
    ///     <see cref="Chapter.UpscalerProfileId" />; timestamps are not compared. The change tracker
    ///     is left untouched on failure.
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
    ///     committing a stale overwrite or a 0-row edge update. The caller must hold the library
    ///     mutation gate covering every library root whose guarded chapter rows are saved;
    ///     <see cref="LibraryGraphMutationVersioning.SaveGraphChangesAsync" /> establishes that
    ///     hold whenever a guarded chapter field or row is pending.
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
