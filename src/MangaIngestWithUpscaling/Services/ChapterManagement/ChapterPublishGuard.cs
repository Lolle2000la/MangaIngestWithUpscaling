using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>
///     Outcome of validating a chapter right before an upscaled artifact is published into the
///     library. <see cref="Ok" /> means the publish may proceed against the fresh row; every other
///     outcome means the staged artifact must not be published into the library.
/// </summary>
public enum ChapterPublishValidationOutcome
{
    /// <summary>The fresh chapter row still matches the expected identity and no marker is active.</summary>
    Ok,

    /// <summary>The chapter row no longer exists.</summary>
    ChapterMissing,

    /// <summary>The chapter's manga (or its library) no longer exists.</summary>
    MangaMissing,

    /// <summary>An active <see cref="DeletionMarker" /> covers this chapter or its manga.</summary>
    DeletionMarked,

    /// <summary>
    ///     The row exists but its identity changed (rename/move/merge): never publish against the
    ///     old path; re-resolve from the fresh snapshot or fail safely.
    /// </summary>
    ChapterChanged,
}

/// <summary>
///     The fresh chapter/library identity returned with a guard result so callers can re-resolve a
///     publish destination after a rename/merge without re-querying.
/// </summary>
public sealed record ChapterPublishGuardSnapshot(
    int ChapterId,
    int MangaId,
    string RelativePath,
    string FileName,
    bool IsUpscaled,
    int LibraryId,
    string? NotUpscaledLibraryPath,
    string? UpscaledLibraryPath
);

/// <summary>
///     Result of <see cref="ChapterPublishGuard.TryValidateChapterPublishAsync" />.
///     <see cref="FreshChapter" /> is non-null whenever a fresh chapter row could be read
///     (including <see cref="ChapterPublishValidationOutcome.ChapterChanged" />).
/// </summary>
public sealed record ChapterPublishGuardResult(
    ChapterPublishValidationOutcome Outcome,
    ChapterPublishGuardSnapshot? FreshChapter,
    string? Reason
);

/// <summary>
///     Orphan-free publish invariant: validates, on a fresh (untracked) read, that a chapter's
///     upscaled output may still be published into the library.
///     <para>
///         Callers must invoke this after acquiring the library mutation gate/session for the
///         chapter's library roots and before moving any staged artifact into a destination, using
///         a context that reads fresh rows. The active <see cref="DeletionMarker" /> rows are the
///         source of truth for "this chapter is being deleted": a deletion acquires the same
///         library gate first and commits its marker under it, and the publish validates under
///         that same gate, so any marker visible here was committed before this publish took the
///         gate and wins the race — the publish must discard its own output instead of recreating
///         files for a deleted chapter.
///     </para>
///     <para>
///         Single-process assumption: the gate is an in-process library mutation gate; multiple
///         app replicas sharing one database are not covered.
///     </para>
/// </summary>
public static class ChapterPublishGuard
{
    /// <summary>
    ///     Validates the chapter <paramref name="chapterId" /> against the expected identity the
    ///     publish was planned from. Returns <see cref="ChapterPublishValidationOutcome.DeletionMarked" />
    ///     when any marker covers the chapter or its manga, <see cref="ChapterPublishValidationOutcome.ChapterMissing" />
    ///     / <see cref="ChapterPublishValidationOutcome.MangaMissing" /> when the rows are gone and
    ///     <see cref="ChapterPublishValidationOutcome.ChapterChanged" /> when the row exists but its
    ///     manga/path/file name differs from the expectation (only non-null expectations are compared).
    /// </summary>
    public static async Task<ChapterPublishGuardResult> TryValidateChapterPublishAsync(
        ApplicationDbContext freshDb,
        int chapterId,
        int expectedMangaId,
        string? expectedRelativePath,
        string? expectedFileName,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(freshDb);

        Chapter? chapter = await freshDb
            .Chapters.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken)
            .ConfigureAwait(false);
        if (chapter is null)
        {
            return new ChapterPublishGuardResult(
                ChapterPublishValidationOutcome.ChapterMissing,
                null,
                $"the chapter row {chapterId} no longer exists"
            );
        }

        Manga? manga = await freshDb
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .FirstOrDefaultAsync(m => m.Id == chapter.MangaId, cancellationToken)
            .ConfigureAwait(false);
        if (manga?.Library is null)
        {
            return new ChapterPublishGuardResult(
                ChapterPublishValidationOutcome.MangaMissing,
                null,
                $"the manga row {chapter.MangaId} (or its library) of chapter {chapterId} no longer exists"
            );
        }

        // Markers are the source of truth: a manga-scoped marker (ChapterId null) covers every
        // chapter of the manga; a chapter-scoped marker covers exactly that chapter.
        bool deletionMarked = await freshDb
            .DeletionMarkers.AsNoTracking()
            .AnyAsync(
                m =>
                    (m.ChapterId != null && m.ChapterId == chapterId)
                    || (m.MangaId != null && m.MangaId == chapter.MangaId),
                cancellationToken
            )
            .ConfigureAwait(false);
        if (deletionMarked)
        {
            return new ChapterPublishGuardResult(
                ChapterPublishValidationOutcome.DeletionMarked,
                new ChapterPublishGuardSnapshot(
                    chapter.Id,
                    chapter.MangaId,
                    chapter.RelativePath,
                    chapter.FileName,
                    chapter.IsUpscaled,
                    manga.Id,
                    manga.Library.NotUpscaledLibraryPath,
                    manga.Library.UpscaledLibraryPath
                ),
                $"an active deletion marker covers chapter {chapterId} or its manga {chapter.MangaId}"
            );
        }

        ChapterPublishGuardSnapshot snapshot = new(
            chapter.Id,
            chapter.MangaId,
            chapter.RelativePath,
            chapter.FileName,
            chapter.IsUpscaled,
            manga.Id,
            manga.Library.NotUpscaledLibraryPath,
            manga.Library.UpscaledLibraryPath
        );

        if (
            chapter.MangaId != expectedMangaId
            || (
                expectedRelativePath is not null
                && !string.Equals(
                    chapter.RelativePath,
                    expectedRelativePath,
                    StringComparison.Ordinal
                )
            )
            || (
                expectedFileName is not null
                && !string.Equals(chapter.FileName, expectedFileName, StringComparison.Ordinal)
            )
        )
        {
            return new ChapterPublishGuardResult(
                ChapterPublishValidationOutcome.ChapterChanged,
                snapshot,
                $"the chapter row {chapterId} changed while the output was computed (manga {expectedMangaId} -> {chapter.MangaId}, path '{expectedRelativePath ?? "(unchanged)"}' -> '{chapter.RelativePath}')"
            );
        }

        return new ChapterPublishGuardResult(ChapterPublishValidationOutcome.Ok, snapshot, null);
    }
}
