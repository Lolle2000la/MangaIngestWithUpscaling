using System.Globalization;
using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.RepairServices;

public sealed record LocalChapterRepairRequest(
    int ChapterId,
    int UpscalerProfileId,
    string FriendlyEntryName = ""
);

public interface ILocalChapterRepairExecutor
{
    Task ExecuteAsync(
        LocalChapterRepairRequest request,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Upscales only the missing pages described by a durable <see cref="DurableRepairManifest" />
    ///     into <see cref="DurableRepairManifest.UpscaledMissingCbz" /> and extracts them into
    ///     <see cref="DurableRepairManifest.UpscaledDirectory" /> without merging into the final
    ///     chapter archive or disposing <see cref="DurableRepairManifest.WorkDirectory" />.
    /// </summary>
    Task ExecuteMissingPagesToStageAsync(
        DurableRepairManifest manifest,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    );
}

public sealed class LocalChapterRepairExecutor(IServiceProvider services)
    : ILocalChapterRepairExecutor
{
    public async Task ExecuteAsync(
        LocalChapterRepairRequest request,
        ProgressInfo? progress,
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
            .FirstOrDefaultAsync(c => c.Id == request.ChapterId, cancellationToken);
        UpscalerProfile? upscalerProfile = chapter?.UpscalerProfile
            ?? await dbContext
                .UpscalerProfiles.IgnoreQueryFilters()
                .FirstOrDefaultAsync(c => c.Id == request.UpscalerProfileId, cancellationToken);

        if (chapter == null || upscalerProfile == null)
        {
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            if (string.IsNullOrEmpty(previousUiCulture.Name))
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            }
            string message;
            try
            {
                message = localizer[
                    "Error_ChapterOrProfileNotFound",
                    chapter?.RelativePath ?? "Not found",
                    upscalerProfile?.Name ?? "Not found",
                    request.UpscalerProfileId
                ].Value;
            }
            finally
            {
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
            throw new InvalidOperationException(message);
        }

        // A rename, merge or library move can commit while the preflight waits for the mutation
        // gate. The preflight reloads the tracked chapter graph on each attempt and recomputes
        // paths, root/identity checks and protection decisions from those refreshed rows; the
        // refreshed values below are what the rest of the repair uses.
        IOriginalArchiveIndexCache? indexCache = services.GetService<IOriginalArchiveIndexCache>();
        OriginalArchivePreflightEvaluation<RepairPreflightResult> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                dbContext,
                token =>
                    OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                        dbContext,
                        chapter,
                        token
                    ),
                logger,
                EvaluatePreflightAsync,
                cancellationToken,
                indexCache: indexCache
            );

        if (!evaluation.Succeeded || evaluation.Index is null)
        {
            string refusalReason = evaluation.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: original archive protection refused the source or upscaled path: {refusalReason}. No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        RepairPreflightResult preflight = evaluation.Value;
        OriginalArchiveIndex protectedOriginals = evaluation.Index;
        string upscaleTargetPath = preflight.UpscaleTargetPath;
        string currentStoragePath = preflight.CurrentStoragePath;
        ArchiveDecision sourceProtection = preflight.SourceProtection;
        ArchiveDecision targetProtection = preflight.TargetProtection;

        if (preflight.RootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: {preflight.RootDecision.Reason}. No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        // A symlinked directory/file inside a distinct upscaled root can still make the target
        // resolve to the original archive; refuse before analysis or repair can touch either path.
        if (preflight.ChapterIdentity != PathIdentity.Different)
        {
            string message =
                $"Refusing to repair chapter \"{chapter.FileName}\" of {chapter.Manga!.PrimaryTitle}: the upscaled path '{upscaleTargetPath}' is not verified as physically distinct from the original archive '{currentStoragePath}' ({preflight.ChapterIdentity}). No files were modified.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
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

        async Task<RepairPreflightResult> EvaluatePreflightAsync(
            OriginalArchiveIndex index,
            Library refreshedLibrary,
            CancellationToken token
        )
        {
            token.ThrowIfCancellationRequested();
            Library currentLibrary = chapter.Manga?.Library ?? refreshedLibrary;
            string? currentTargetPath = chapter.UpscaledFullPath;
            if (currentTargetPath is null)
            {
                throw new InvalidOperationException(
                    localizer[
                        "Error_UpscaledLibraryPathNotSet",
                        currentLibrary.Name ?? "Unknown",
                        currentLibrary.Id
                    ]
                );
            }

            string currentSourcePath = chapter.NotUpscaledFullPath;
            ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                currentLibrary.NotUpscaledLibraryPath,
                currentLibrary.UpscaledLibraryPath,
                logger,
                token
            );
            PathIdentity chapterIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                currentSourcePath,
                currentTargetPath
            );
            ArchiveDecision sourceDecision;
            ArchiveDecision targetDecision;
            if (
                rootDecision.Action != ArchiveMutationDecision.Proceed
                || chapterIdentity != PathIdentity.Different
            )
            {
                sourceDecision = new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    rootDecision.Action != ArchiveMutationDecision.Proceed
                        ? rootDecision.Reason
                        : "source and target paths are not verified as physically distinct"
                );
                targetDecision = sourceDecision;
            }
            else
            {
                sourceDecision = index.Evaluate(
                    currentSourcePath,
                    chapter.Id,
                    operationTargetsOwnOriginal: true,
                    logger
                );
                targetDecision =
                    sourceDecision.Action == ArchiveMutationDecision.Proceed
                        ? index.Evaluate(
                            currentTargetPath,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            logger
                        )
                        : sourceDecision;
            }

            return new RepairPreflightResult(
                currentLibrary,
                currentSourcePath,
                currentTargetPath,
                rootDecision,
                chapterIdentity,
                sourceDecision,
                targetDecision
            );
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
                (
                    indexCache is not null
                        ? indexCache.GetOrLoadAsync(dbContext, library, CancellationToken.None)
                        : OriginalArchiveIndex.LoadForLibraryAsync(
                            dbContext,
                            library,
                            CancellationToken.None
                        )
                )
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
                freshOriginalsLoader,
                progress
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

        // Reload chapter, manga and library from db in case the row, title or library changed.
        await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
            dbContext,
            chapter,
            cancellationToken
        );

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
                UnifiedTaskScheduler taskScheduler =
                    services.GetRequiredService<UnifiedTaskScheduler>();
                await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
                    taskScheduler,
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

    private sealed record RepairPreflightResult(
        Library OriginalLibrary,
        string CurrentStoragePath,
        string UpscaleTargetPath,
        ArchiveDecision RootDecision,
        PathIdentity ChapterIdentity,
        ArchiveDecision SourceProtection,
        ArchiveDecision TargetProtection
    );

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
        Func<OriginalArchiveIndex?> freshOriginalsLoader,
        ProgressInfo? progress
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
                if (progress is not null)
                {
                    progress.Total = differences.MissingPages.Count;
                    progress.Current = 0;
                }
                // Progress.ProgressUnit = "pages";
                // Progress.StatusMessage = "Upscaling missing pages";

                var reporter = new Progress<UpscaleProgress>(p =>
                {
                    if (progress is null)
                    {
                        return;
                    }

                    if (p.Total.HasValue)
                    {
                        progress.Total = p.Total.Value;
                    }

                    if (p.Current.HasValue)
                    {
                        progress.Current = p.Current.Value;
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
                    ownerChapterId,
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
                freshOriginalsLoader,
                profile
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

    public async Task ExecuteMissingPagesToStageAsync(
        DurableRepairManifest manifest,
        ProgressInfo? progress,
        CancellationToken cancellationToken
    )
    {
        if (manifest.MissingPages.Count == 0)
        {
            return;
        }

        var logger = services.GetRequiredService<ILogger<RepairUpscaleTask>>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var upscaler = services.GetRequiredService<IUpscaler>();
        var repairService = services.GetRequiredService<IRepairService>();

        UpscalerProfile? upscalerProfile = await dbContext
            .UpscalerProfiles.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == manifest.UpscalerProfileId, cancellationToken);
        if (upscalerProfile is null)
        {
            throw new InvalidOperationException(
                $"Upscaler profile {manifest.UpscalerProfileId} not found for repair stage of chapter {manifest.ChapterId}."
            );
        }

        string missingDir = Path.Combine(manifest.WorkDirectory, "missing");
        string missingPagesCbz = Path.Combine(manifest.WorkDirectory, "missing_pages.cbz");
        if (
            !File.Exists(missingPagesCbz)
            && Directory.Exists(missingDir)
            && Directory.EnumerateFiles(missingDir).Any()
        )
        {
            ZipFile.CreateFromDirectory(missingDir, missingPagesCbz);
        }

        if (!File.Exists(missingPagesCbz))
        {
            throw new FileNotFoundException(
                $"Missing pages archive not found for repair stage of chapter {manifest.ChapterId}: {missingPagesCbz}"
            );
        }

        // Do not dispose: CommitRepairHandler owns cleanup of WorkDirectory.
        var repairContext = new RepairContext
        {
            WorkDirectory = manifest.WorkDirectory,
            UpscaledDirectory = manifest.UpscaledDirectory,
            MissingPagesCbz = missingPagesCbz,
            UpscaledMissingCbz = manifest.UpscaledMissingCbz,
            HasMissingPages = true,
        };

        if (progress is not null)
        {
            progress.Total = manifest.MissingPages.Count;
            progress.Current = 0;
        }

        var reporter = new Progress<UpscaleProgress>(p =>
        {
            if (progress is null)
            {
                return;
            }

            if (p.Total.HasValue)
            {
                progress.Total = p.Total.Value;
            }

            if (p.Current.HasValue)
            {
                progress.Current = p.Current.Value;
            }
        });

        await UpscaleFolderContents(
            upscaler,
            repairService,
            repairContext,
            upscalerProfile,
            reporter,
            logger,
            manifest.ChapterId,
            cancellationToken
        );
    }

    private async Task UpscaleFolderContents(
        IUpscaler upscaler,
        IRepairService repairService,
        RepairContext repairContext,
        UpscalerProfile profile,
        IProgress<UpscaleProgress> progress,
        ILogger logger,
        int chapterId,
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
            if (upscaler is IUpscalerWithMetadata metadataUpscaler)
            {
                // The metadata overload writes the same output archive and additionally stamps
                // the per-page marker write the repair merge reads back. A deterministic spool task
                // key lets a crashed or retried repair resume from PageSpoolStore instead of
                // restarting from page 0; the fingerprint pins the batch's source bytes.
                string sourceFingerprint = await ContentHash.ComputeSha256HexAsync(
                    repairContext.MissingPagesCbz,
                    cancellationToken
                );
                string fingerprintPrefix =
                    sourceFingerprint.Length > 16 ? sourceFingerprint[..16] : sourceFingerprint;
                string spoolTaskKey = $"repair-{chapterId}-{fingerprintPrefix}";
                await metadataUpscaler.UpscaleWithMetadataAsync(
                    repairContext.MissingPagesCbz,
                    repairContext.UpscaledMissingCbz,
                    profile,
                    progress,
                    new PageUpscaleSpoolContext(
                        spoolTaskKey,
                        sourceFingerprint,
                        DestinationIdentity: repairContext.UpscaledMissingCbz,
                        SourcePath: repairContext.MissingPagesCbz
                    ),
                    cancellationToken
                );
            }
            else
            {
                // Use the repair service method which handles CBZ creation internally
                await upscaler.Upscale(
                    repairContext.MissingPagesCbz,
                    repairContext.UpscaledMissingCbz,
                    profile,
                    cancellationToken
                );
            }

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
