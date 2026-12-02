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

        var libraryPath = chapter.Manga.Library.NotUpscaledLibraryPath;
        var originalCbzPath = Path.Combine(libraryPath, chapter.RelativePath);

        if (!File.Exists(originalCbzPath))
        {
            throw new FileNotFoundException(
                localizer["Error_OriginalChapterFileNotFound", originalCbzPath]
            );
        }

        // Create temp directories
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "mangaingest_split_apply",
            Guid.NewGuid().ToString()
        );
        var originalExtractDir = Path.Combine(tempRoot, "original");
        var newOriginalDir = Path.Combine(tempRoot, "new_original");

        // These directories hold the chapter's private page bytes; create them owner-only rather than
        // letting Directory.CreateDirectory honour the process umask.
        DirectoryPermissions.CreateDirectoryRestricted(originalExtractDir, logger);
        DirectoryPermissions.CreateDirectoryRestricted(newOriginalDir, logger);

        // The replacement is built beside the file it replaces and moved onto it, so the swap is a
        // rename. The chapter gate is held as long as the replacement is, because a copy-rename publish
        // does not lock the chapter.
        AtomicFileReplacement? originalReplacement = null;
        IDisposable? originalGate = null;

        try
        {
            originalGate = await ChapterArchiveWriteGate.AcquireAsync(
                originalCbzPath,
                cancellationToken
            );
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
            originalReplacement?.Dispose();
            originalGate?.Dispose();

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, true);
            }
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
