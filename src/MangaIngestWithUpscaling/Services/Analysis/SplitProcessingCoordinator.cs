using System.IO.Compression;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using NetVips;

namespace MangaIngestWithUpscaling.Services.Analysis;

[RegisterScoped]
public class SplitProcessingCoordinator(
    ApplicationDbContext dbContext,
    ITaskQueue taskQueue,
    IChapterChangedNotifier chapterChangedNotifier,
    IFileSystem fileSystem,
    ILogger<SplitProcessingCoordinator> logger,
    ISplitProcessingStateManager stateManager
) : ISplitProcessingCoordinator
{
    public async Task<bool> ShouldProcessAsync(
        int chapterId,
        StripDetectionMode mode,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        if (mode == StripDetectionMode.None)
        {
            return false;
        }

        var db = context ?? dbContext;
        var state = await db
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);

        // A failure recorded against the current detector version is a terminal decision for the bytes it
        // was made on, not a transient state: the integrity sweep runs ShouldProcessAsync every three
        // hours, and without this gate it re-enqueued detection for the same undecodable chapter forever.
        if (await IsSuppressedByRecordedFailureAsync(db, state, chapterId, cancellationToken))
        {
            return false;
        }

        // Process if no state exists or if the detector version is outdated
        if (
            state == null
            || state.LastProcessedDetectorVersion < SplitDetectionService.CURRENT_DETECTOR_VERSION
        )
        {
            // Check if there is already a pending detection task for this chapter
            if (await HasExistingDetectionTaskAsync(db, chapterId, cancellationToken))
            {
                return false;
            }

            // Check if the chapter actually needs splitting based on aspect ratio
            var chapter = await db
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

            if (chapter != null && File.Exists(chapter.NotUpscaledFullPath))
            {
                if (!HasImplausiblePages(chapter.NotUpscaledFullPath))
                {
                    // No implausible pages found, so we can skip detection
                    await stateManager.SetNoSplitsFoundAsync(
                        chapterId,
                        SplitDetectionService.CURRENT_DETECTOR_VERSION,
                        context,
                        cancellationToken
                    );
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// True when a recorded failure is still the answer for this chapter as it exists now: the row is
    /// still <see cref="SplitProcessingStatus.Failed"/>, the failure was recorded against the current
    /// detector version, and the file on disk is the same one that failed.
    /// <para>
    /// All three are required. The version alone outlived the bytes: a user who re-downloads a repaired
    /// chapter overwrites the file in place, and nothing else tracks it — <c>Chapter.ModifiedAt</c> only
    /// follows DB writes and no size or mtime is stored anywhere else — so the sweep would have skipped
    /// the repaired file forever. The status is redundant while every transition goes through this
    /// manager's clearing paths, but <see cref="ISplitProcessingStateManager.UpdateStatusAsync"/> can write
    /// any status and leave a marker behind, and a suppression decision should not depend on an invariant
    /// maintained somewhere else.
    /// </para>
    /// </summary>
    private static async Task<bool> IsSuppressedByRecordedFailureAsync(
        ApplicationDbContext db,
        ChapterSplitProcessingState? state,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        if (state is not { Status: SplitProcessingStatus.Failed })
        {
            return false;
        }

        if (state.FailedDetectorVersion != SplitDetectionService.CURRENT_DETECTOR_VERSION)
        {
            return false;
        }

        // No recorded signature (a row written before the signature existed) or a file whose metadata
        // cannot be read now: identity is unconfirmed, so the chapter runs again and re-records.
        if (state.FailedFileSignature is not { } failedSignature)
        {
            return false;
        }

        var chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        return ChapterFileSignature.TryCapture(chapter?.NotUpscaledFullPath) == failedSignature;
    }

    private bool HasImplausiblePages(string chapterPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(chapterPath);
            foreach (var entry in archive.Entries)
            {
                if (
                    !ImageConstants.SupportedImageExtensions.Contains(
                        Path.GetExtension(entry.Name).ToLower()
                    )
                )
                    continue;

                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                ms.Position = 0;

                // Use sequential access for better performance with streams
                using var image = Image.NewFromStream(ms, access: Enums.Access.Sequential);

                // Check aspect ratio: Height / Width > 2.4
                // This suggests a vertical strip (webtoon) that likely needs splitting
                if ((double)image.Height / image.Width > 2.4)
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check aspect ratio for {Path}", chapterPath);
            // If check fails, assume we should process to be safe
            return true;
        }
        return false;
    }

    public async Task<bool> EnqueueDetectionIfPlausibleAsync(
        int chapterId,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        var db = context ?? dbContext;
        var chapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter == null || !File.Exists(chapter.NotUpscaledFullPath))
        {
            logger.LogWarning(
                "Cannot check plausibility for chapter {ChapterId}: File not found.",
                chapterId
            );
            return false;
        }

        if (!HasImplausiblePages(chapter.NotUpscaledFullPath))
        {
            // Set no splits found and clear any existing findings
            await stateManager.SetNoSplitsFoundAsync(
                chapterId,
                SplitDetectionService.CURRENT_DETECTOR_VERSION,
                context,
                cancellationToken
            );

            // Clear any existing findings since we decided there are none
            var existingFindings = db.StripSplitFindings.Where(f => f.ChapterId == chapterId);
            db.StripSplitFindings.RemoveRange(existingFindings);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Skipping split detection for {Chapter} as no plausible pages were found.",
                chapter.FileName
            );
            return false;
        }

        await EnqueueDetectionAsync(chapterId, context, cancellationToken);
        return true;
    }

    public async Task EnqueueDetectionAsync(
        int chapterId,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        logger.LogInformation(
            "Enqueuing split detection for chapter {ChapterId} (Version {Version})",
            chapterId,
            SplitDetectionService.CURRENT_DETECTOR_VERSION
        );

        // Callers running in parallel (see LibraryIntegrityChecker) pass their own context; the
        // shared scoped context must not be used from multiple workers at once.
        var db = context ?? dbContext;
        var chapter = await db
            .Chapters.Include(c => c.Manga)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter != null)
        {
            await taskQueue.EnqueueAsync(
                new DetectSplitCandidatesTask(
                    chapter,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
        }
        else
        {
            await taskQueue.EnqueueAsync(
                new DetectSplitCandidatesTask(
                    chapterId,
                    SplitDetectionService.CURRENT_DETECTOR_VERSION
                )
            );
        }
    }

    public async Task EnqueueDetectionBatchAsync(
        IEnumerable<int> chapterIds,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        var ids = chapterIds.ToList();
        if (ids.Count == 0)
            return;

        logger.LogInformation(
            "Enqueuing split detection for {Count} chapters (Version {Version})",
            ids.Count,
            SplitDetectionService.CURRENT_DETECTOR_VERSION
        );

        var db = context ?? dbContext;
        var chapters = await db
            .Chapters.Include(c => c.Manga)
            .Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, cancellationToken);

        foreach (var id in ids)
        {
            if (chapters.TryGetValue(id, out var chapter))
            {
                await taskQueue.EnqueueAsync(
                    new DetectSplitCandidatesTask(
                        chapter,
                        SplitDetectionService.CURRENT_DETECTOR_VERSION
                    )
                );
            }
            else
            {
                await taskQueue.EnqueueAsync(
                    new DetectSplitCandidatesTask(
                        id,
                        SplitDetectionService.CURRENT_DETECTOR_VERSION
                    )
                );
            }
        }
    }

    private static async Task<bool> HasExistingDetectionTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<DetectSplitCandidatesTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    public async Task<bool> HasExistingApplyTaskAsync(
        int chapterId,
        ApplicationDbContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        var db = context ?? dbContext;
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<ApplySplitsTask>(
                db,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    public async Task OnSplitsAppliedAsync(
        int chapterId,
        int detectorVersion,
        CancellationToken cancellationToken = default
    )
    {
        // Update state to Applied
        await stateManager.SetAppliedAsync(chapterId, detectorVersion, null, cancellationToken);

        // Load chapter with all necessary navigation properties for upscale task creation
        // UpscalerProfilePreference is required for EffectiveUpscalerProfile to work correctly
        // Note: We need two separate .Include(c => c.Manga) calls because EF Core requires a new
        // Include statement for each branch when loading nested navigation properties
        var chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.Manga)
                .ThenInclude(m => m.UpscalerProfilePreference)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter == null)
            return;

        // Notify change
        await chapterChangedNotifier.Notify(chapter, false);

        // Schedule subsequent tasks
        if (
            chapter.Manga.Library.UpscaleOnIngest
            && chapter.Manga.ShouldUpscale != false
            && chapter.Manga.Library.UpscalerProfileId != null
        )
        {
            if (
                chapter.IsUpscaled
                || (
                    chapter.UpscaledFullPath != null
                    && fileSystem.FileExists(chapter.UpscaledFullPath)
                )
            )
            {
                await taskQueue.EnqueueAsync(new RepairUpscaleTask(chapter));
            }
            else
            {
                await taskQueue.EnqueueAsync(new UpscaleTask(chapter));
            }
        }
    }
}
