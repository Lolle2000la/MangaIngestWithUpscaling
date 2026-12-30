using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Kind-dispatched post-commit recovery handler shared by every production journal recovery entry
///     point (startup, integrity scan, rename, move, ingest merge, coordinator and revert). It performs
///     the outstanding task scheduling or upscaler metadata work recorded in the journal and throws when
///     an action cannot be completed so recovery keeps the journal for retry instead of silently
///     finalizing a committed operation.
/// </summary>
public interface IChapterMergePostCommitRecoveryService
{
    Task HandleAsync(
        ChapterMergeRecoveryPostCommitRequest request,
        CancellationToken cancellationToken = default
    );
}

[RegisterScoped]
public sealed class ChapterMergePostCommitRecoveryService(
    ApplicationDbContext dbContext,
    IChapterMergeUpscaleTaskManager upscaleTaskManager,
    ITaskQueue taskQueue,
    IUpscalerJsonHandlingService upscalerJsonHandlingService,
    UnifiedTaskScheduler taskScheduler
) : IChapterMergePostCommitRecoveryService
{
    public Task HandleAsync(
        ChapterMergeRecoveryPostCommitRequest request,
        CancellationToken cancellationToken = default
    ) =>
        ChapterMergePostCommitRecoveryCore.HandleAsync(
            dbContext,
            upscaleTaskManager,
            taskQueue,
            upscalerJsonHandlingService,
            request,
            cancellationToken,
            taskScheduler
        );
}

/// <summary>
///     Shared implementation of the post-commit recovery actions, also used by the optional fallback
///     handlers when DI/tests do not supply <see cref="IChapterMergePostCommitRecoveryService" />.
///     Fallbacks pass null for actions they cannot satisfy, which still fails closed instead of
///     silently finalizing the journal.
/// </summary>
internal static class ChapterMergePostCommitRecoveryCore
{
    public static async Task HandleAsync(
        ApplicationDbContext dbContext,
        IChapterMergeUpscaleTaskManager? upscaleTaskManager,
        ITaskQueue taskQueue,
        IUpscalerJsonHandlingService? upscalerJsonHandlingService,
        ChapterMergeRecoveryPostCommitRequest request,
        CancellationToken cancellationToken,
        UnifiedTaskScheduler taskScheduler
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ChapterMergeJournalRecord record = request.Record;
        ChapterMergeJournalPostCommitActions? postCommit = record.PostCommit;
        if (postCommit is null)
        {
            return;
        }

        switch (record.Kind)
        {
            case ChapterMergeJournalKind.Merge:
                await HandleMergeAsync(
                    dbContext,
                    upscaleTaskManager,
                    request,
                    record,
                    postCommit,
                    cancellationToken,
                    taskScheduler
                );
                return;
            case ChapterMergeJournalKind.Revert:
                await HandleRevertAsync(
                    dbContext,
                    upscalerJsonHandlingService,
                    taskQueue,
                    request,
                    record,
                    postCommit,
                    cancellationToken,
                    taskScheduler
                );
                return;
            default:
                throw new InvalidOperationException(
                    $"Journal '{request.JournalPath}' has unsupported kind '{record.Kind}'."
                );
        }
    }

    public static async Task HandleMergeAsync(
        ApplicationDbContext dbContext,
        IChapterMergeUpscaleTaskManager? upscaleTaskManager,
        ChapterMergeRecoveryPostCommitRequest request,
        ChapterMergeJournalRecord record,
        ChapterMergeJournalPostCommitActions postCommit,
        CancellationToken cancellationToken,
        UnifiedTaskScheduler taskScheduler
    )
    {
        if (
            postCommit.UpscalerMetadataPaths.Count > 0
            || postCommit.MissingUpscalePartFileNames.Count > 0
            || postCommit.PreserveUpscaledMergedArchive
        )
        {
            throw new InvalidOperationException(
                $"Merge journal '{request.JournalPath}' carries revert-only post-commit actions that cannot be satisfied."
            );
        }

        if (!postCommit.RequiresFullUpscale)
        {
            return;
        }

        if (upscaleTaskManager is null)
        {
            throw new InvalidOperationException(
                $"Merge journal '{request.JournalPath}' requires the shared post-commit recovery handler to queue the full upscale task."
            );
        }

        Chapter? target = null;
        if (record.TargetChapterId is int targetChapterId)
        {
            target = await dbContext
                .Chapters.Include(chapter => chapter.Manga)
                    .ThenInclude(manga => manga!.Library)
                        .ThenInclude(library => library!.UpscalerProfile)
                .FirstOrDefaultAsync(chapter => chapter.Id == targetChapterId, cancellationToken);
        }

        if (
            target is null
            && record.MangaId is int recordMangaId
            && !string.IsNullOrWhiteSpace(record.TargetRelativePath)
        )
        {
            target = await dbContext
                .Chapters.Include(chapter => chapter.Manga)
                    .ThenInclude(manga => manga!.Library)
                        .ThenInclude(library => library!.UpscalerProfile)
                .FirstOrDefaultAsync(
                    chapter =>
                        chapter.MangaId == recordMangaId
                        && chapter.RelativePath == record.TargetRelativePath,
                    cancellationToken
                );
        }

        if (target?.Manga?.Library is not Library targetLibrary)
        {
            throw new InvalidOperationException(
                $"Merge post-commit full upscale could not resolve the merged target chapter for journal '{request.JournalPath}'."
            );
        }

        List<OriginalChapterPart> parts = await dbContext
            .MergedChapterInfos.AsNoTracking()
            .Where(info => info.ChapterId == target.Id)
            .Select(info => info.OriginalParts)
            .FirstOrDefaultAsync(cancellationToken)
            ?? record.ResultingOriginalParts?.ToList()
            ?? [];
        string baseNumber = "";
        string? firstNumber = parts.FirstOrDefault()?.ChapterNumber;
        if (
            !string.IsNullOrWhiteSpace(firstNumber)
            && ChapterNumberHelper.TryGetBaseChapterNumber(firstNumber, out string parsedBase)
        )
        {
            baseNumber = parsedBase;
        }

        var mergedFound = new FoundChapter(
            target.FileName,
            target.RelativePath,
            ChapterStorageType.Cbz,
            new ExtractedMetadata(target.Manga.PrimaryTitle ?? string.Empty, null, baseNumber)
        );
        var mergeInfo = new MergeInfo(mergedFound, parts, baseNumber)
        {
            TargetChapterId = target.Id,
        };
        await upscaleTaskManager.HandleUpscaleTaskManagementAsync(
            [target],
            mergeInfo,
            targetLibrary,
            UpscaledMergeResult.NoUpscaledContent(),
            cancellationToken
        );
    }

    public static async Task HandleRevertAsync(
        ApplicationDbContext dbContext,
        IUpscalerJsonHandlingService? upscalerJsonHandlingService,
        ITaskQueue taskQueue,
        ChapterMergeRecoveryPostCommitRequest request,
        ChapterMergeJournalRecord record,
        ChapterMergeJournalPostCommitActions postCommit,
        CancellationToken cancellationToken,
        UnifiedTaskScheduler taskScheduler
    )
    {
        if (postCommit.RequiresFullUpscale)
        {
            throw new InvalidOperationException(
                $"Revert journal '{request.JournalPath}' carries a merge-only full upscale requirement."
            );
        }

        if (
            postCommit.UpscalerMetadataPaths.Count == 0
            && postCommit.MissingUpscalePartFileNames.Count == 0
        )
        {
            return;
        }

        UpscalerProfile? profile = null;
        if (postCommit.UpscalerProfileId is int profileId)
        {
            profile = await dbContext
                .UpscalerProfiles.IgnoreQueryFilters()
                .FirstOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);
        }

        if (postCommit.UpscalerMetadataPaths.Count > 0)
        {
            if (upscalerJsonHandlingService is null)
            {
                throw new InvalidOperationException(
                    $"Revert post-commit upscaler metadata writes for journal '{request.JournalPath}' require the shared post-commit recovery handler."
                );
            }

            if (profile is null)
            {
                throw new InvalidOperationException(
                    $"Cannot complete revert post-commit metadata for journal '{request.JournalPath}': the upscaler profile is unavailable."
                );
            }

            foreach (string path in postCommit.UpscalerMetadataPaths.ToList())
            {
                if (!File.Exists(path))
                {
                    throw new FileNotFoundException(
                        $"Cannot complete revert post-commit metadata: restored upscaled part '{path}' is missing.",
                        path
                    );
                }

                if (request.MutationGuard is null)
                {
                    throw new InvalidOperationException(
                        $"Cannot complete revert post-commit metadata for journal '{request.JournalPath}': a recovery mutation guard is required to validate '{path}' against the protected original archive index."
                    );
                }

                ArchiveDecision decision = await request.MutationGuard.WriteFileAsync(
                    record,
                    path,
                    ct =>
                        upscalerJsonHandlingService.WriteUpscalerJsonToChapterAsync(
                            path,
                            profile,
                            ct
                        ),
                    cancellationToken
                );
                if (decision.Action != ArchiveMutationDecision.Proceed)
                {
                    throw new InvalidOperationException(
                        $"Cannot complete revert post-commit metadata for journal '{request.JournalPath}': {decision.Reason}"
                    );
                }

                // The metadata write rewrites the archive bytes. Record the final hash and clear
                // the completed path in the durable journal before returning so a crash before the
                // journal is deleted cannot leave the verified restored-part hash stale.
                string finalHash = await ContentHash.ComputeSha256HexAsync(path, cancellationToken);
                ChapterMergeJournalRevertFiles? revert = record.Revert;
                if (revert is not null)
                {
                    foreach (
                        ChapterMergeJournalConsumedFile entry in revert.RestoredUpscaledParts.Where(
                            entry =>
                                string.Equals(
                                    entry.FullPath,
                                    path,
                                    StringComparison.OrdinalIgnoreCase
                                )
                        )
                    )
                    {
                        entry.ContentHash = finalHash;
                    }

                    if (
                        !string.IsNullOrWhiteSpace(revert.UpscaledRestoredInPlacePartHash)
                        && string.Equals(
                            revert.UpscaledMergedArchivePath,
                            path,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        revert.UpscaledRestoredInPlacePartHash = finalHash;
                    }
                }

                postCommit.UpscalerMetadataPaths.Remove(path);
                record.UpdatedAtUtc = DateTime.UtcNow;
                await ChapterMergeJournal.WriteAsync(
                    request.JournalPath,
                    record,
                    cancellationToken
                );
            }
        }

        if (postCommit.MissingUpscalePartFileNames.Count > 0)
        {
            if (profile is null)
            {
                throw new InvalidOperationException(
                    $"Cannot schedule revert post-commit upscale tasks for journal '{request.JournalPath}': the upscaler profile is unavailable."
                );
            }

            if (record.MangaId is not int mangaId)
            {
                throw new InvalidOperationException(
                    $"Cannot schedule revert post-commit upscale tasks for journal '{request.JournalPath}': the manga id is missing."
                );
            }

            HashSet<string> missingNames = postCommit.MissingUpscalePartFileNames.ToHashSet(
                StringComparer.OrdinalIgnoreCase
            );
            List<Chapter> restoredParts = await dbContext
                .Chapters.Where(chapter =>
                    chapter.MangaId == mangaId && missingNames.Contains(chapter.FileName)
                )
                .ToListAsync(cancellationToken);
            if (restoredParts.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Cannot schedule revert post-commit upscale tasks for journal '{request.JournalPath}': no restored chapter rows were found for the missing upscaled parts."
                );
            }

            foreach (Chapter partChapter in restoredParts)
            {
                await EnqueueUpscaleTaskIfAbsentAsync(
                    dbContext,
                    taskQueue,
                    partChapter,
                    profile,
                    cancellationToken,
                    taskScheduler
                );
            }
        }
    }

    /// <summary>
    ///     Enqueues a full upscale task for <paramref name="chapter" /> with
    ///     <paramref name="profile" /> only when no pending/processing task already exists for that
    ///     chapter and profile. Makes replay of a partially failed post-commit handler idempotent.
    /// </summary>
    public static async Task<bool> EnqueueUpscaleTaskIfAbsentAsync(
        ApplicationDbContext dbContext,
        ITaskQueue taskQueue,
        Chapter chapter,
        UpscalerProfile profile,
        CancellationToken cancellationToken,
        UnifiedTaskScheduler scheduler
    )
    {
        List<PersistedTask> existing = await PersistedTaskQueries
            .ForTaskTypeAndChapter<UpscaleTask>(
                dbContext,
                chapter.Id,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .ToListAsync(cancellationToken);
        if (
            existing.Any(task =>
                task.Data is UpscaleTask upscale && upscale.UpscalerProfileId == profile.Id
            )
        )
        {
            return false;
        }

        await scheduler.EnqueueUpscaleJobAsync(
            chapter.Id,
            profile.Id,
            origin: "ChapterMergeRecovery",
            cancellationToken: cancellationToken
        );

        return true;
    }
}
