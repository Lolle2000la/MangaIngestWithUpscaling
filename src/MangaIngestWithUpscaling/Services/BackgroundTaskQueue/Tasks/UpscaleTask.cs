using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

public class UpscaleTask : BaseTask, IChapterTask
{
    public UpscaleTask() { }

    public UpscaleTask(Chapter chapter)
    {
        if (chapter.Manga == null)
        {
            throw new InvalidOperationException(
                $"Chapter {chapter.FileName} has no associated manga."
            );
        }

        if (chapter.Manga.EffectiveUpscalerProfile == null)
        {
            throw new InvalidOperationException(
                $"Chapter {chapter.FileName} of {chapter.Manga?.PrimaryTitle ?? "Unknown"} has no effective upscaler profile set."
            );
        }

        ChapterId = chapter.Id;
        UpscalerProfileId = chapter.Manga.EffectiveUpscalerProfile.Id;
    }

    public UpscaleTask(Chapter chapter, UpscalerProfile profile)
    {
        ChapterId = chapter.Id;
        UpscalerProfileId = profile.Id;
    }

    public int UpscalerProfileId { get; set; }
    public int ChapterId { get; set; }

    public string FriendlyEntryName { get; set; } = string.Empty;

    public bool UpdateIfProfileNew { get; set; } = false;

    public override int RetryFor { get; set; } = 3;

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var logger = services.GetRequiredService<ILogger<UpscaleTask>>();
        var localizer = services.GetRequiredService<IStringLocalizer<UpscaleTask>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();
        var fileSystem = services.GetService<IFileSystem>() ?? new GenericFileSystem();
        var chapterChangedNotifier = services.GetRequiredService<IChapterChangedNotifier>();

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);
        UpscalerProfile? upscalerProfile = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
            c => c.Id == UpscalerProfileId,
            cancellationToken
        );

        if (chapter == null || upscalerProfile == null)
        {
            throw new InvalidOperationException(
                localizer[
                    "Error_ChapterOrProfileNotFound",
                    chapter?.RelativePath ?? "Not found",
                    upscalerProfile?.Name ?? "Not found",
                    UpscalerProfileId
                ]
            );
        }

        if (string.IsNullOrWhiteSpace(chapter.Manga?.Library?.UpscaledLibraryPath))
        {
            throw new InvalidOperationException(
                localizer[
                    "Error_UpscaledLibraryPathNotSet",
                    chapter.Manga?.Library?.Name ?? "Unknown",
                    chapter.Manga?.Library?.Id ?? -1
                ]
            );
        }

        string upscaleTargetPath = Path.Combine(
            chapter.Manga.Library.UpscaledLibraryPath,
            chapter.RelativePath
        );
        string currentStoragePath = Path.Combine(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );

        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.Manga.Library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action == ArchiveMutationDecision.Refuse)
        {
            string message =
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: {rootDecision.Reason}. The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        if (
            ArchiveFileSafety.ClassifyPathIdentity(currentStoragePath, upscaleTargetPath)
            != PathIdentity.Different
        )
        {
            string message =
                $"Refusing to upscale chapter \"{chapter.FileName}\" of {chapter.Manga.PrimaryTitle}: source {currentStoragePath} and target {upscaleTargetPath} resolve to the same physical file (equal, aliased or unverifiable paths). The original archive must not be overwritten.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        // Await any preprocessed input the prefetch pipeline produced for this chapter.
        // Returns null (fall back to inline preprocessing) when no prefetch was started.
        var preprocessedCache = services.GetRequiredService<IPreprocessedInputCache>();
        using IPreprocessedInput? preprocessed = await preprocessedCache.TakeAsync(
            ChapterId,
            cancellationToken
        );

        if (
            chapter.IsUpscaled
            && (!UpdateIfProfileNew || chapter.UpscalerProfile?.Id == upscalerProfile.Id)
        )
        {
            if (await metadataHandling.PagesEqualAsync(currentStoragePath, upscaleTargetPath))
            {
                logger.LogInformation(
                    "Chapter \"{chapterFileName}\" of {seriesTitle} is already upscaled with {upscalerProfileName}",
                    chapter.FileName,
                    chapter.Manga.PrimaryTitle,
                    upscalerProfile.Name
                );
                return;
            }
        }

        // Check if splits are detected but not applied
        var splitState = await dbContext.ChapterSplitProcessingStates.FirstOrDefaultAsync(
            s => s.ChapterId == ChapterId,
            cancellationToken
        );

        // If splits were just applied, and we have an upscaled file, check if it's valid. The apply
        // itself never writes the upscaled file: it commits the split original and enqueues a
        // RepairUpscaleTask, which upscales only the pages the split renamed. When that repair has
        // already run the pages match, and upscaling the whole chapter here would redo all of it.
        if (
            splitState != null
            && splitState.Status == SplitProcessingStatus.Applied
            && splitState.LastAppliedDetectorVersion
                == SplitDetectionService.CURRENT_DETECTOR_VERSION
            && File.Exists(upscaleTargetPath)
        )
        {
            if (await metadataHandling.PagesEqualAsync(currentStoragePath, upscaleTargetPath))
            {
                logger.LogInformation(
                    "Skipping upscale for {Chapter} as splits were just applied and files match.",
                    chapter.FileName
                );
                return;
            }
        }

        if (
            splitState != null
            && splitState.Status == SplitProcessingStatus.Detected
            && splitState.LastAppliedDetectorVersion < splitState.LastProcessedDetectorVersion
        )
        {
            // Check if there are actually any findings
            var hasFindings = await dbContext.StripSplitFindings.AnyAsync(
                f =>
                    f.ChapterId == ChapterId
                    && f.DetectorVersion == splitState.LastProcessedDetectorVersion,
                cancellationToken
            );

            if (hasFindings)
            {
                throw new InvalidOperationException(
                    $"Chapter {chapter.FileName} has pending splits detected. Please apply splits before upscaling."
                );
            }
        }

        var upscaler = services.GetRequiredService<IUpscaler>();
        try
        {
            var reporter = new Progress<UpscaleProgress>(p =>
            {
                if (p.Total.HasValue)
                {
                    Progress.Total = p.Total.Value;
                }

                if (p.Current.HasValue)
                {
                    Progress.Current = p.Current.Value;
                }

                if (p.Phase is not null)
                {
                    Progress.Phase = p.Phase;
                }
            });

            if (preprocessed is not null)
            {
                await upscaler.UpscalePreprocessedAsync(
                    preprocessed,
                    upscaleTargetPath,
                    upscalerProfile,
                    reporter,
                    cancellationToken
                );
            }
            else
            {
                await upscaler.Upscale(
                    currentStoragePath,
                    upscaleTargetPath,
                    upscalerProfile,
                    reporter,
                    cancellationToken
                );
            }

            _ = chapterChangedNotifier.Notify(chapter, true);
        }
        catch (Exception)
        {
            if (
                File.Exists(upscaleTargetPath)
                && ArchiveFileSafety.ClassifyPathIdentity(currentStoragePath, upscaleTargetPath)
                    == PathIdentity.Different
            )
            {
                File.Delete(upscaleTargetPath);
            }

            throw;
        }

        // A rename may commit before/during/after the upscale. Reconcile the committed output
        // against the chapter's current row path and series, reloading to converge across a rename
        // that lands while reconciliation is running.
        IReadOnlyCollection<string> ownedSeriesTitles = await LoadOwnedSeriesTitlesAsync(
            dbContext,
            chapter,
            logger,
            cancellationToken
        );
        UpscaledChapterFileHelper.CommittedOutputReconciliationResult? reconciliation;
        try
        {
            reconciliation = await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                fileSystem,
                metadataHandling,
                logger,
                chapter,
                upscaleTargetPath,
                token => ReloadChapterContextAsync(dbContext, chapter, token),
                cancellationToken,
                ownedSeriesTitles
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Reconciling committed upscaled output for chapter {ChapterId} failed unexpectedly; preserving all files and leaving the chapter without marking it upscaled for integrity recovery.",
                chapter.Id
            );
            try
            {
                await ReloadChapterContextAsync(dbContext, chapter, cancellationToken);
            }
            catch (Exception reloadEx)
            {
                logger.LogWarning(
                    reloadEx,
                    "Could not reload chapter {ChapterId} after reconciliation failure; scheduling integrity recovery with the current tracked library.",
                    chapter.Id
                );
            }

            await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
            return;
        }

        if (reconciliation is { Reconciled: true })
        {
            chapter.IsUpscaled = true;
            chapter.UpscalerProfileId = upscalerProfile.Id;
            await dbContext.SaveChangesAsync();
            return;
        }

        // Never mark the chapter upscaled on an unverified/conflicting result. Reload the fresh row
        // (preserving whatever flags the database actually holds) and hand the preserved files to
        // integrity recovery.
        await ReloadChapterContextAsync(dbContext, chapter, cancellationToken);
        logger.LogWarning(
            "Upscaled chapter {ChapterId} was not marked upscaled after reconciliation failed: {Reason} All files were preserved for integrity recovery.",
            chapter.Id,
            reconciliation?.FailureReason ?? "the reconciliation helper returned no result"
        );
        await TryEnqueueIntegrityRecoveryAsync(services, chapter, logger);
    }

    private static async Task<IReadOnlyCollection<string>> LoadOwnedSeriesTitlesAsync(
        ApplicationDbContext dbContext,
        Chapter chapter,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var titles = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(chapter.Manga?.PrimaryTitle))
        {
            titles.Add(chapter.Manga.PrimaryTitle);
        }

        foreach (MangaAlternativeTitle alternative in chapter.Manga?.OtherTitles ?? [])
        {
            if (!string.IsNullOrWhiteSpace(alternative.Title))
            {
                titles.Add(alternative.Title);
            }
        }

        if (chapter.MangaId != 0)
        {
            try
            {
                List<string> storedTitles = await dbContext
                    .MangaAlternativeTitles.Where(t => t.MangaId == chapter.MangaId)
                    .Select(t => t.Title)
                    .ToListAsync(cancellationToken);
                foreach (string title in storedTitles)
                {
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        titles.Add(title);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not load stored alternative titles for manga {MangaId} while reconciling upscaled output; using loaded titles.",
                    chapter.MangaId
                );
            }
        }

        return titles;
    }

    private static async Task ReloadChapterContextAsync(
        ApplicationDbContext dbContext,
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        await dbContext.Entry(chapter).ReloadAsync(cancellationToken);
        if (chapter.Manga is null)
        {
            return;
        }

        if (dbContext.Entry(chapter.Manga).State != EntityState.Detached)
        {
            await dbContext.Entry(chapter.Manga).ReloadAsync(cancellationToken);
        }

        if (
            chapter.Manga.Library is not null
            && dbContext.Entry(chapter.Manga.Library).State != EntityState.Detached
        )
        {
            await dbContext.Entry(chapter.Manga.Library).ReloadAsync(cancellationToken);
        }
    }

    private static async Task TryEnqueueIntegrityRecoveryAsync(
        IServiceProvider services,
        Chapter chapter,
        ILogger logger
    )
    {
        Library? library = chapter.Manga?.Library;
        ApplicationDbContext dbContext = services.GetRequiredService<ApplicationDbContext>();
        ITaskQueue? taskQueue = services.GetService<ITaskQueue>();
        await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            dbContext,
            taskQueue,
            library,
            logger
        );
    }

    /// <summary>
    /// Preprocesses the chapter for upscaling without performing the business checks
    /// (already-upscaled / split state). Used by the prefetch pipeline to get a head start
    /// while another chapter is being upscaled. Returns <c>null</c> when the chapter or
    /// profile can no longer be resolved.
    /// </summary>
    public async Task<IPreprocessedInput?> PreprocessForPrefetchAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var dbContext = services.GetRequiredService<ApplicationDbContext>();

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);
        UpscalerProfile? profile = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
            c => c.Id == UpscalerProfileId,
            cancellationToken
        );

        if (chapter?.Manga?.Library is null || profile is null)
        {
            return null;
        }

        // Skip the speculative preprocess when the chapter already looks upscaled, so a
        // no-op task doesn't burn CPU and make the consumer wait on a result it will discard.
        // (The full pages-equal check still runs in ProcessAsync.)
        if (
            chapter.IsUpscaled && (!UpdateIfProfileNew || chapter.UpscalerProfile?.Id == profile.Id)
        )
        {
            return null;
        }

        string currentStoragePath = Path.Combine(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );

        var upscaler = services.GetRequiredService<IUpscaler>();
        return await upscaler.PreprocessAsync(currentStoragePath, profile, cancellationToken);
    }
}
