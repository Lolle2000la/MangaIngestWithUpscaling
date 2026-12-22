using System.IO.Compression;
using System.Text.Json;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.Analysis;

[RegisterScoped]
public class SplitApplicationService(
    ApplicationDbContext dbContext,
    ISplitProcessingCoordinator splitProcessingCoordinator,
    ISplitApplier splitApplier,
    ITaskQueue taskQueue,
    IFileSystem fileSystem,
    ILogger<SplitApplicationService> logger,
    IStringLocalizer<SplitApplicationService> localizer
) : ISplitApplicationService
{
    public async Task ApplySplitsAsync(
        int chapterId,
        int detectorVersion,
        CancellationToken cancellationToken
    )
    {
        var chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.Manga)
                .ThenInclude(m => m.UpscalerProfilePreference)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter == null)
        {
            throw new InvalidOperationException(localizer["Error_ChapterNotFound", chapterId]);
        }

        var findings = await dbContext
            .StripSplitFindings.Where(f =>
                f.ChapterId == chapterId && f.DetectorVersion == detectorVersion
            )
            .ToListAsync(cancellationToken);

        if (findings.Count == 0)
        {
            logger.LogInformation(
                "No splits found for chapter {ChapterId} (version {Version}), nothing to apply.",
                chapterId,
                detectorVersion
            );
            await splitProcessingCoordinator.OnSplitsAppliedAsync(
                chapterId,
                detectorVersion,
                cancellationToken
            );
            return;
        }

        var library = chapter.Manga.Library;
        var libraryPath = library.NotUpscaledLibraryPath;
        var originalCbzPath = Path.Combine(libraryPath, chapter.RelativePath);

        if (!File.Exists(originalCbzPath))
        {
            throw new FileNotFoundException(
                localizer["Error_OriginalChapterFileNotFound", originalCbzPath]
            );
        }

        string?[] libraryRoots = new[]
        {
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
        }
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .ToArray();

        // Create temp directories under system temp later, only after validation/evaluation
        // succeeds and the mutation is marked, so a refusal leaves no stray directory behind.
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "mangaingest_split_apply",
            Guid.NewGuid().ToString()
        );
        var originalExtractDir = Path.Combine(tempRoot, "original");
        var newOriginalDir = Path.Combine(tempRoot, "new_original");

        // The replacement is built beside the file it replaces and moved onto it, so the swap is a
        // rename. Lock order is library roots (session) -> chapter path gate/permit; the library
        // mutation session loads and validates a fresh complete versioned original archive index
        // under the held library gate and publishes the mutation version while still holding it,
        // including on partial failures after the mutation starts.
        LibraryMutationSession? librarySession = null;
        IDisposable? originalGate = null;
        IDisposable? originalPermit = null;
        AtomicFileReplacement? originalReplacement = null;

        try
        {
            librarySession = await LibraryMutationSession.TryAcquireAsync(
                libraryRoots,
                snapshot: null,
                freshOriginalsLoader: ct =>
                    OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct),
                logger,
                cancellationToken
            );
            if (librarySession is null)
            {
                const string reason =
                    "a current complete versioned original archive index could not be loaded under the library mutation gate";
                logger.LogWarning(
                    "Refusing to apply splits to chapter {ChapterId}: {Reason}. The original archive was preserved.",
                    chapterId,
                    reason
                );
                throw new InvalidOperationException(
                    $"Refusing to apply splits to chapter {chapterId}: {reason}. The original archive was preserved."
                );
            }

            ApproveOriginalArchivePath(
                librarySession.Index,
                chapter,
                originalCbzPath,
                "under the library mutation gate"
            );

            // The exclusive alias-aware chapter gate plus a permit for nested writes is held while
            // the replacement is prepared and published, because a copy-rename publish does not
            // lock the chapter.
            originalGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [originalCbzPath],
                cancellationToken
            );
            originalPermit = ArchiveMutationPermit.CreateScope([originalCbzPath]);

            // Re-evaluate under the held library + chapter gates/permit immediately before the
            // first filesystem write/temp cleanup; a race that changed the indexed original path
            // must refuse without overwriting a protected archive.
            ApproveOriginalArchivePath(
                librarySession.Index,
                chapter,
                originalCbzPath,
                "under the held library and chapter gates"
            );

            librarySession.MarkMutationStarting();
            librarySession.Index.Invalidate();

            // These directories hold the chapter's private page bytes; create them owner-only rather
            // than letting Directory.CreateDirectory honour the process umask.
            DirectoryPermissions.CreateDirectoryRestricted(originalExtractDir, logger);
            DirectoryPermissions.CreateDirectoryRestricted(newOriginalDir, logger);
            originalReplacement = AtomicFileReplacement.Begin(originalCbzPath, "splits", logger);

            // 1. Process Original
            logger.LogInformation("Applying splits to original chapter {ChapterId}", chapterId);
            cancellationToken.ThrowIfCancellationRequested();
            ZipFile.ExtractToDirectory(originalCbzPath, originalExtractDir);

            var originalImages = Directory
                .GetFiles(originalExtractDir)
                .Where(f => ImageConstants.SupportedImageExtensions.Contains(Path.GetExtension(f)))
                .ToList();

            var splitPagesMap = new Dictionary<string, List<string>>(
                StringComparer.OrdinalIgnoreCase
            ); // OriginalFileName -> List<NewFilePaths>

            foreach (var imagePath in originalImages)
            {
                var fileNameWithoutExt = Path.GetFileNameWithoutExtension(imagePath);
                var finding = findings.FirstOrDefault(f =>
                    f.PageFileName.Equals(fileNameWithoutExt, StringComparison.OrdinalIgnoreCase)
                );

                if (finding != null)
                {
                    var result = JsonSerializer.Deserialize<SplitDetectionResult>(
                        finding.SplitJson
                    );
                    if (result != null && result.Splits.Count > 0)
                    {
                        var newParts = splitApplier.ApplySplitsToImage(
                            imagePath,
                            result.Splits,
                            newOriginalDir
                        );
                        splitPagesMap[fileNameWithoutExt] = newParts;
                        continue;
                    }
                }

                // Copy unsplit image
                var destPath = Path.Combine(newOriginalDir, Path.GetFileName(imagePath));
                File.Copy(imagePath, destPath);
            }

            // Update ComicInfo in newOriginalDir
            await UpdateComicInfoAsync(originalExtractDir, newOriginalDir);

            // Repack Original
            ZipFile.CreateFromDirectory(newOriginalDir, originalReplacement.TempPath);

            cancellationToken.ThrowIfCancellationRequested();
            originalReplacement.Commit(fileSystem);

            // Every file modification is complete. Publish the mutation version while the library
            // gate is still held, then release the replacement (a committed replacement has nothing
            // left to clean up), the chapter gate/permit and the library session before the
            // post-commit work below (repair enqueue and OnSplitsAppliedAsync), so a slow or
            // failing queue or coordinator cannot hold the library gate. Session disposal remains
            // the publication fallback for failures before this point.
            librarySession.PublishMutationVersion();
            originalReplacement = null;
            originalPermit?.Dispose();
            originalPermit = null;
            originalGate?.Dispose();
            originalGate = null;
            librarySession.Dispose();
            librarySession = null;

            // 2. An already-upscaled chapter is repaired by a RepairUpscaleTask, never upscaled here.
            // This apply runs on the standard task processor, concurrently with the ML loop
            // (UpscaleTaskProcessor) that owns the engine; upscaling the split pages inline would be a
            // second copy of the repair algorithm racing that loop for the same engine. The repair
            // instead diffs the page names: it upscales exactly the pages the split renamed (from this
            // now-committed original), drops the renamed-away page and reuses every other page.
            //
            // Resolve the effective profile: a chapter can be upscaled with an inherited library/manga
            // profile and no explicit FK (e.g. LibraryIntegrityChecker sets IsUpscaled without one), and
            // the repair needs a profile to upscale the new pages with.
            var effectiveProfile = chapter.UpscalerProfile
                ?? chapter.Manga?.EffectiveUpscalerProfile;
            if (
                effectiveProfile is not null
                && chapter.IsUpscaled
                && chapter.UpscaledFullPath != null
                && File.Exists(chapter.UpscaledFullPath)
            )
            {
                // OnSplitsAppliedAsync (below) enqueues a repair of its own when the library upscales on
                // ingest; only enqueue one here when it will not, so the upscaled CBZ is never left
                // stale and no chapter is repaired twice.
                bool repairedOnApplied =
                    chapter.Manga?.Library?.UpscaleOnIngest == true
                    && chapter.Manga.ShouldUpscale != false
                    && chapter.Manga.Library.UpscalerProfileId != null;
                if (!repairedOnApplied)
                {
                    logger.LogInformation(
                        "Enqueuing a repair of the split pages of upscaled chapter {ChapterId}.",
                        chapterId
                    );
                    await taskQueue.EnqueueAsync(new RepairUpscaleTask(chapter, effectiveProfile));
                }
            }

            await splitProcessingCoordinator.OnSplitsAppliedAsync(
                chapterId,
                detectorVersion,
                cancellationToken
            );
        }
        finally
        {
            // Release chapter path scope before the library mutation session; session disposal
            // publishes the mutation version while the library gate is still held.
            originalReplacement?.Dispose();
            originalPermit?.Dispose();
            originalGate?.Dispose();
            librarySession?.Dispose();

            TryDeleteTempRoot(tempRoot);
        }
    }

    private void ApproveOriginalArchivePath(
        OriginalArchiveIndex index,
        Chapter chapter,
        string originalCbzPath,
        string stage
    )
    {
        ArchiveDecision decision = index.Evaluate(
            originalCbzPath,
            chapter.Id,
            operationTargetsOwnOriginal: true,
            logger
        );
        if (decision.Action == ArchiveMutationDecision.Proceed)
        {
            return;
        }

        string refusal =
            $"the original archive '{originalCbzPath}' was refused {stage}: {decision.Reason}";
        logger.LogWarning(
            "Refusing to apply splits to chapter {ChapterId}: {Reason}. The original archive was preserved.",
            chapter.Id,
            refusal
        );
        throw new InvalidOperationException(
            $"Refusing to apply splits to chapter {chapter.Id}: {refusal}. The original archive was preserved."
        );
    }

    private void TryDeleteTempRoot(string tempRoot)
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, true);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to delete split apply temp directory {TempRoot}.",
                tempRoot
            );
        }
    }

    private async Task UpdateComicInfoAsync(string sourceDir, string destDir)
    {
        // Try to find ComicInfo.xml in source
        var sourceXml = Path.Combine(sourceDir, "ComicInfo.xml");
        if (File.Exists(sourceXml))
        {
            var destXml = Path.Combine(destDir, "ComicInfo.xml");
            File.Copy(sourceXml, destXml, true);

            // We could update metadata here if needed.
            // Since the file now exists, WriteComicInfoAsync would work if we wanted to ensure consistency.
            // For now, simply copying preserves the original metadata including fields we don't track.
        }
    }
}
