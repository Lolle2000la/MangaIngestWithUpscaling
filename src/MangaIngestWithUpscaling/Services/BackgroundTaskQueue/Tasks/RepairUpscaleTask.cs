using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Task for repairing partially corrupted upscaled chapters by upscaling only missing pages
/// and removing extra pages, then merging them back into the existing CBZ.
/// </summary>
public class RepairUpscaleTask : BaseTask, IChapterTask
{
    public RepairUpscaleTask() { }

    public RepairUpscaleTask(Chapter chapter)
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

    public RepairUpscaleTask(Chapter chapter, UpscalerProfile profile)
    {
        ChapterId = chapter.Id;
        UpscalerProfileId = profile.Id;
    }

    public int UpscalerProfileId { get; set; }
    public int ChapterId { get; set; }

    public string FriendlyEntryName { get; set; } = string.Empty;

    public override int RetryFor { get; set; } = 3;

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var logger = services.GetRequiredService<ILogger<RepairUpscaleTask>>();
        var localizer = services.GetRequiredService<IStringLocalizer<RepairUpscaleTask>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var metadataChanger = services.GetRequiredService<IMangaMetadataChanger>();
        var metadataHandling = services.GetRequiredService<IMetadataHandlingService>();
        var chapterChangedNotifier = services.GetRequiredService<IChapterChangedNotifier>();

        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == ChapterId, cancellationToken);
        UpscalerProfile? upscalerProfile = chapter?.UpscalerProfile
            ?? await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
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

        if (chapter.UpscaledFullPath == null)
        {
            throw new InvalidOperationException(
                localizer[
                    "Error_UpscaledLibraryPathNotSet",
                    chapter.Manga?.Library?.Name ?? "Unknown",
                    chapter.Manga?.Library?.Id ?? -1
                ]
            );
        }

        string upscaleTargetPath = chapter.UpscaledFullPath;
        string currentStoragePath = chapter.NotUpscaledFullPath;

        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            chapter.Manga?.Library?.NotUpscaledLibraryPath,
            chapter.Manga?.Library?.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: {rootDecision.Reason}. No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        // A symlinked directory/file inside a distinct upscaled root can still make the target
        // resolve to the original archive; refuse before analysis or repair can touch either path.
        PathIdentity chapterIdentity = ArchiveFileSafety.ClassifyPathIdentity(
            currentStoragePath,
            upscaleTargetPath
        );
        if (chapterIdentity != PathIdentity.Different)
        {
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: the upscaled path '{upscaleTargetPath}' is not verified as physically distinct from the original archive '{currentStoragePath}' ({chapterIdentity}). No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        // Load and evaluate the preflight protection index under the held library mutation gate so a
        // completed mutation cannot stale it between capture and evaluation; the read-only session is
        // disposed before page analysis and inference, and MergeRepairResults re-validates/reloads
        // the passed snapshot under its own gate.
        OriginalArchiveIndex? protectedOriginals = null;
        ArchiveDecision sourceProtection;
        ArchiveDecision targetProtection;
        await using (
            LibraryMutationSession? protectionSession =
                await OriginalArchiveProtectionPreflight.TryAcquireAsync(
                    dbContext,
                    chapter.Manga!.Library,
                    logger,
                    cancellationToken
                )
        )
        {
            if (protectionSession is null)
            {
                sourceProtection = new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason
                );
                targetProtection = sourceProtection;
            }
            else
            {
                protectedOriginals = protectionSession.Index;
                sourceProtection = protectedOriginals.Evaluate(
                    currentStoragePath,
                    chapter.Id,
                    operationTargetsOwnOriginal: true,
                    logger
                );
                targetProtection =
                    sourceProtection.Action == ArchiveMutationDecision.Proceed
                        ? protectedOriginals.Evaluate(
                            upscaleTargetPath,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            logger
                        )
                        : sourceProtection;
            }
        }

        if (
            sourceProtection.Action != ArchiveMutationDecision.Proceed
            || targetProtection.Action != ArchiveMutationDecision.Proceed
        )
        {
            string refusalReason =
                sourceProtection.Action != ArchiveMutationDecision.Proceed
                    ? sourceProtection.Reason
                    : targetProtection.Reason;
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: original archive protection refused the source or upscaled path: {refusalReason}. No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        if (!File.Exists(currentStoragePath))
        {
            // A missing source cannot be repaired. AnalyzePageDifferencesAsync treats it as an empty
            // archive, so every upscaled page would look like an extra page and the repair would
            // rebuild the upscaled CBZ from nothing. Fail terminally without touching that file.
            throw new FileNotFoundException(
                $"The source archive for chapter \"{chapter.FileName}\" is missing: {currentStoragePath}"
            );
        }

        logger.LogInformation(
            "Starting repair of chapter \"{chapterFileName}\" of {seriesTitle}",
            chapter.FileName,
            chapter.Manga!.PrimaryTitle
        );

        // Analyze what pages need repair
        PageDifferenceResult differences = await metadataHandling.AnalyzePageDifferencesAsync(
            currentStoragePath,
            upscaleTargetPath
        );

        if (differences.Corrupt)
        {
            // A malformed archive reports no missing pages; returning here would mark a corrupt source
            // as successfully repaired. Fail terminally instead.
            throw new InvalidDataException(
                $"The source archive for chapter \"{chapter.FileName}\" is corrupt."
            );
        }

        if (differences.ReadFailed)
        {
            // The local path has no requeue signal; fail rather than silently completing the repair.
            throw new IOException(
                $"Could not read the source archive for chapter \"{chapter.FileName}\"."
            );
        }

        if (differences.AreEqual)
        {
            logger.LogInformation(
                "Chapter \"{chapterFileName}\" of {seriesTitle} no longer needs repair",
                chapter.FileName,
                chapter.Manga.PrimaryTitle
            );
            return;
        }

        var upscaler = services.GetRequiredService<IUpscaler>();
        var repairService = services.GetRequiredService<IRepairService>();
        // Hand the pre-flight protectedOriginals index to the merge instead of reloading here:
        // everything between the pre-flight load and the merge is read-only analysis, and the
        // merge session re-validates the snapshot under the held library gate, reloading fresh
        // through freshOriginalsLoader when it went stale, incomplete or unversioned meanwhile.
        try
        {
            Library library = chapter.Manga!.Library;
            string?[] libraryRoots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
            Func<OriginalArchiveIndex?> freshOriginalsLoader = () =>
                OriginalArchiveIndex
                    .LoadForLibraryAsync(dbContext, library, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            await PerformRepair(
                upscaler,
                repairService,
                currentStoragePath,
                upscaleTargetPath,
                upscalerProfile,
                differences,
                logger,
                cancellationToken,
                protectedOriginals!,
                chapter.Id,
                libraryRoots,
                freshOriginalsLoader
            );
            _ = chapterChangedNotifier.Notify(chapter, true);
        }
        catch (Exception ex)
        {
            // Do not delete the upscaled file. The final merge is atomic, so the destination is
            // either the fully repaired archive or the untouched original; deleting it here would
            // destroy the user's only copy. Let the integrity checker decide what to do.
            logger.LogError(
                ex,
                "Repair of chapter \"{chapterFileName}\" of {seriesTitle} failed",
                chapter.FileName,
                chapter.Manga.PrimaryTitle
            );

            throw;
        }

        // Reload chapter and manga from db in case title changed
        await dbContext.Entry(chapter).ReloadAsync();
        await dbContext.Entry(chapter.Manga).ReloadAsync();

        // Apply any title changes
        try
        {
            await metadataChanger.ApplyMangaTitleToUpscaledAsync(
                chapter,
                chapter.Manga.PrimaryTitle,
                upscaleTargetPath
            );
        }
        catch (Exception ex)
        {
            // The repair itself already committed the repaired archive; metadata application failing
            // must not delete or roll back those files. Leave them for integrity recovery instead.
            logger.LogError(
                ex,
                "Repair of chapter \"{chapterFileName}\" of {seriesTitle} succeeded but applying the upscaled title metadata failed; preserving the repaired archive for integrity recovery.",
                chapter.FileName,
                chapter.Manga.PrimaryTitle
            );
            try
            {
                ITaskQueue? taskQueue = services.GetService<ITaskQueue>();
                await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                    dbContext,
                    taskQueue,
                    chapter.Manga.Library,
                    logger
                );
            }
            catch (Exception recoveryEx)
            {
                logger.LogWarning(
                    recoveryEx,
                    "Could not schedule library integrity recovery for library {LibraryId} after metadata application failed for chapter {ChapterId}.",
                    chapter.Manga.Library.Id,
                    chapter.Id
                );
            }
        }
    }

    private async Task PerformRepair(
        IUpscaler upscaler,
        IRepairService repairService,
        string originalPath,
        string upscaledPath,
        UpscalerProfile profile,
        PageDifferenceResult differences,
        ILogger logger,
        CancellationToken cancellationToken,
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        IReadOnlyCollection<string?> libraryRoots,
        Func<OriginalArchiveIndex?> freshOriginalsLoader
    )
    {
        var repairContext = repairService.PrepareRepairContext(
            differences,
            originalPath,
            upscaledPath,
            logger
        );

        try
        {
            // Only upscale if there are missing pages
            if (differences.MissingPages.Count > 0)
            {
                // Update progress for missing pages upscaling
                Progress.Total = differences.MissingPages.Count;
                Progress.Current = 0;
                // Progress.ProgressUnit = "pages";
                // Progress.StatusMessage = "Upscaling missing pages";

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
                });

                // Use the repair service for batch processing
                await UpscaleFolderContents(
                    upscaler,
                    repairService,
                    repairContext,
                    profile,
                    reporter,
                    logger,
                    cancellationToken
                );
            }

            // Update progress for final packaging
            // Progress.StatusMessage = "Packaging repaired CBZ";

            // Use the repair service to merge results
            repairService.MergeRepairResults(
                repairContext,
                upscaledPath,
                logger,
                protectedOriginals,
                ownerChapterId,
                libraryRoots,
                freshOriginalsLoader
            );

            logger.LogInformation(
                "Successfully repaired chapter with {missingCount} missing pages and {extraCount} extra pages removed",
                differences.MissingPages.Count,
                differences.ExtraPages.Count
            );
        }
        finally
        {
            repairContext.Dispose();
        }
    }

    private async Task UpscaleFolderContents(
        IUpscaler upscaler,
        IRepairService repairService,
        RepairContext repairContext,
        UpscalerProfile profile,
        IProgress<UpscaleProgress> progress,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        // Get all missing pages directory for batch processing
        string tempMissingDir = Path.Combine(repairContext.WorkDirectory, "missing");

        // Basic progress info before starting batch upscale
        progress.Report(
            new UpscaleProgress(
                null,
                0,
                "Upscaling missing pages (batch)",
                "Preparing batch upscale"
            )
        );

        // Create batch CBZ using the repair service
        if (repairContext.HasMissingPages)
        {
            // Use the repair service method which handles CBZ creation internally
            await upscaler.Upscale(
                repairContext.MissingPagesCbz,
                repairContext.UpscaledMissingCbz,
                profile,
                cancellationToken
            );

            // Process results using the repair service
            string tempUpscaledMissingDir = Path.Combine(
                repairContext.WorkDirectory,
                "upscaled_missing"
            );
            await repairService.ProcessBatchUpscaleResults(
                repairContext.UpscaledMissingCbz,
                tempUpscaledMissingDir,
                Directory.GetFiles(tempMissingDir).Length,
                progress,
                logger,
                cancellationToken
            );

            // Copy the extracted files to the upscaled directory
            foreach (var upscaledFile in Directory.GetFiles(tempUpscaledMissingDir))
            {
                var destFile = Path.Combine(
                    repairContext.UpscaledDirectory,
                    Path.GetFileName(upscaledFile)
                );
                File.Copy(upscaledFile, destFile, true);
                logger.LogDebug("Added repaired page: {fileName}", Path.GetFileName(upscaledFile));
            }
        }
    }
}
