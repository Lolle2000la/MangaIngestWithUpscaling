using System.Linq.Expressions;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>
///     Finishes deletions that a crash or a refused file deletion left half-done. An active
///     <see cref="DeletionMarker" /> blocks publish for its chapter/manga (see
///     <see cref="ChapterPublishGuard" />); recovery retries the file deletion from the marker
///     snapshot — even after the manga/chapter rows are gone — and removes the marker only once
///     every flagged file is verified absent and the rows are absent. Idempotent and retry safe:
///     a marker that cannot be finished stays in place (publish stays blocked for it) and is
///     logged critically.
/// </summary>
public interface IDeletionMarkerRecovery
{
    /// <summary>Recovers every active deletion marker. Used by the startup hosted service.</summary>
    Task RecoverAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Recovers every active marker of one library.</summary>
    Task RecoverLibraryAsync(int libraryId, CancellationToken cancellationToken = default);

    /// <summary>Recovers one marker; a missing marker is a successful no-op (idempotent).</summary>
    Task RecoverAsync(int markerId, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
[RegisterScoped]
public class DeletionMarkerRecovery(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    IChapterDeletion chapterDeletion,
    ChapterTaskCoordinator chapterTaskCoordinator,
    ILogger<DeletionMarkerRecovery> logger
) : IDeletionMarkerRecovery
{
    /// <inheritdoc />
    public Task RecoverAllAsync(CancellationToken cancellationToken = default) =>
        RecoverMarkersAsync(m => true, cancellationToken);

    /// <inheritdoc />
    public Task RecoverLibraryAsync(int libraryId, CancellationToken cancellationToken = default) =>
        RecoverMarkersAsync(m => m.LibraryId == libraryId, cancellationToken);

    /// <inheritdoc />
    public Task RecoverAsync(int markerId, CancellationToken cancellationToken = default) =>
        RecoverMarkersAsync(m => m.Id == markerId, cancellationToken);

    private async Task RecoverMarkersAsync(
        Expression<Func<DeletionMarker, bool>> predicate,
        CancellationToken cancellationToken
    )
    {
        List<DeletionMarker> markers;
        await using (
            ApplicationDbContext db = await dbContextFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false)
        )
        {
            markers = await db
                .DeletionMarkers.AsNoTracking()
                .Where(predicate)
                .OrderBy(m => m.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (DeletionMarker marker in markers)
        {
            try
            {
                await RecoverMarkerAsync(marker, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Fail closed: the marker stays (publish stays blocked for its chapter/manga) and
                // the ambiguity is logged loudly for the operator.
                logger.LogError(
                    ex,
                    "Deletion marker {MarkerId} could not be recovered; it is kept in place, publish stays blocked for it and the next recovery run retries.",
                    marker.Id
                );
            }
        }
    }

    private async Task RecoverMarkerAsync(
        DeletionMarker marker,
        CancellationToken cancellationToken
    )
    {
        logger.LogInformation(
            "Recovering deletion marker {MarkerId} (manga {MangaId}, chapter {ChapterId}, library {LibraryId}): original files requested: {DeleteOriginalFiles}, upscaled files requested: {DeleteUpscaledFiles}.",
            marker.Id,
            marker.MangaId,
            marker.ChapterId,
            marker.LibraryId,
            marker.DeleteOriginalFiles,
            marker.DeleteUpscaledFiles
        );

        // Coordinate chapter-scoped queue tasks first so a pending upscale cannot publish over the
        // deletion. Best effort only: an active upscale is not awaited (the publish-time
        // deletion-marker guard is the safety net).
        HashSet<int> chapterIds = [];
        IReadOnlyList<DeletionMarkerChapterSnapshot>? snapshot = ParseSnapshot(marker);
        if (snapshot is not null)
        {
            foreach (DeletionMarkerChapterSnapshot entry in snapshot)
            {
                chapterIds.Add(entry.ChapterId);
            }
        }

        if (marker.ChapterId is int scopedChapterId)
        {
            chapterIds.Add(scopedChapterId);
        }

        if (chapterIds.Count > 0)
        {
            await chapterTaskCoordinator
                .CancelChapterTasksAsync(chapterIds, cancellationToken)
                .ConfigureAwait(false);
        }

        // Delegate to IChapterDeletion: marker presence plus absent rows triggers its
        // marker-recovery mode (snapshot paths under the library roots); live rows take the normal
        // path, which re-commits the same marker idempotently and finishes the deletion.
        if (marker.ChapterId is int chapterId)
        {
            ChapterDeletionResult result = await chapterDeletion
                .DeleteChapterAsync(
                    new Chapter
                    {
                        Id = chapterId,
                        MangaId = marker.MangaId ?? 0,
                        // The wrapper only reads Chapter.Id; the fresh row (if any) is reloaded by
                        // id inside the deletion service.
                        Manga = null!,
                    },
                    marker.DeleteOriginalFiles,
                    marker.DeleteUpscaledFiles,
                    cancellationToken
                )
                .ConfigureAwait(false);
            logger.LogInformation(
                "Deletion-marker recovery for chapter {ChapterId} (marker {MarkerId}) finished with row removed: {RowRemoved}, succeeded: {Succeeded}{Error}.",
                chapterId,
                marker.Id,
                result.RowRemoved,
                result.Succeeded,
                result.Error is null ? "" : $", error: {result.Error}"
            );
        }
        else if (marker.MangaId is int mangaId)
        {
            MangaDeletionResult result = await chapterDeletion
                .DeleteMangaAsync(
                    new Manga { Id = mangaId },
                    marker.DeleteOriginalFiles,
                    marker.DeleteUpscaledFiles,
                    cancellationToken
                )
                .ConfigureAwait(false);
            logger.LogInformation(
                "Deletion-marker recovery for manga {MangaId} (marker {MarkerId}) finished with rows removed: {RowRemoved}, succeeded: {Succeeded}{Error}.",
                mangaId,
                marker.Id,
                result.RowRemoved,
                result.Succeeded,
                result.Error is null ? "" : $", error: {result.Error}"
            );
        }
        else
        {
            const string reason =
                "the marker references neither a manga nor a chapter, so there is nothing to recover";
            logger.LogError(
                "Deletion marker {MarkerId} kept in place: {Reason} It must be resolved manually.",
                marker.Id,
                reason
            );
            return;
        }

        // Verify the marker is gone; if the deletion left it in place (refused/failed files) the
        // marker stays and the next recovery run retries — idempotent by design.
        await using (
            ApplicationDbContext verifyDb = await dbContextFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false)
        )
        {
            bool stillMarked = await verifyDb
                .DeletionMarkers.AsNoTracking()
                .AnyAsync(m => m.Id == marker.Id, cancellationToken)
                .ConfigureAwait(false);
            if (stillMarked)
            {
                logger.LogWarning(
                    "Deletion marker {MarkerId} is still active after the recovery pass: the deletion could not be completed (refused or failed files). Publish stays blocked for it until a later recovery succeeds.",
                    marker.Id
                );
            }
        }
    }

    private static IReadOnlyList<DeletionMarkerChapterSnapshot>? ParseSnapshot(
        DeletionMarker marker
    )
    {
        if (string.IsNullOrWhiteSpace(marker.RelativePathsJson))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<DeletionMarkerChapterSnapshot>>(
                marker.RelativePathsJson
            );
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>
///     Blocks application startup until every pending deletion marker has been recovered, so a
///     restarted server never serves publishes against files a previous run was mid-deletion on.
///     Per-marker ambiguity is logged critically and the marker kept (publish stays blocked for
///     it); an infrastructure failure while loading markers propagates and fails startup loudly.
///     <para>
///         Single-process assumption: recovery coordinates through the in-process library mutation
///         gate and task queue; multiple app replicas sharing one database are not covered.
///     </para>
/// </summary>
public class DeletionMarkerStartupRecoveryHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<DeletionMarkerStartupRecoveryHostedService> logger
) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        IDeletionMarkerRecovery recovery =
            scope.ServiceProvider.GetRequiredService<IDeletionMarkerRecovery>();

        logger.LogInformation(
            "Recovering pending deletion markers before startup completes; publishes stay blocked for unrecovered markers."
        );
        // CancellationToken.None: the startup recovery must not be tied to the host stopping
        // token, and every step inside is best effort per marker.
        await recovery.RecoverAllAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
