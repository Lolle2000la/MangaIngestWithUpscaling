using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AutoRegisterInject;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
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
    IStringLocalizer<SplitApplicationService> localizer,
    IServiceProvider? services = null
) : ISplitApplicationService
{
    private UnifiedTaskScheduler? Scheduler => services?.GetService<UnifiedTaskScheduler>();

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

        // The private temp directories are created during staging; the finally below reclaims the
        // temp root on every outcome, so a refusal or cancellation leaves no stray directory.
        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            "mangaingest_split_apply",
            Guid.NewGuid().ToString()
        );
        var originalExtractDir = Path.Combine(tempRoot, "original");
        var newOriginalDir = Path.Combine(tempRoot, "new_original");

        // The replacement is built beside the file it replaces and moved onto it, so the swap is a
        // rename. Staging (extract/split/repack) runs under the chapter path gate/permit only; the
        // library session is then acquired briefly to revalidate the source fingerprint and the
        // protected-original snapshot under the gates and to mark/commit/publish. Lock order stays
        // library roots (session) -> chapter path gate/permit, and every gate is released before
        // the post-commit work (repair enqueue and OnSplitsAppliedAsync) so a slow queue or
        // coordinator cannot hold the library gate.
        LibraryMutationSession? librarySession = null;
        IDisposable? originalGate = null;
        IDisposable? originalPermit = null;
        AtomicFileReplacement? originalReplacement = null;

        try
        {
            // Phase A: stage under the chapter gate only — no library gate is held while the
            // extraction, split, ComicInfo copy and repack run.
            originalGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [originalCbzPath],
                cancellationToken
            );
            originalPermit = ArchiveMutationPermit.CreateScope([originalCbzPath]);

            // The staged replacement is built from the source bytes as they are now; the publish
            // recheck below compares the source against this probe and fails closed if it changed.
            // The probe samples length, timestamps and a head+tail (≤ 8 KiB) hash — the same
            // sampled-fingerprint tradeoff the mutation boundary's staged publish accepts.
            if (
                !TryProbeSourceArchive(
                    originalCbzPath,
                    out SourceProbeState stagedSourceState,
                    out string probeReason
                )
            )
            {
                string refusal =
                    $"the original archive '{originalCbzPath}' could not be probed before staging: {probeReason}";
                logger.LogWarning(
                    "Refusing to apply splits to chapter {ChapterId}: {Reason}. The original archive was preserved.",
                    chapterId,
                    refusal
                );
                throw new InvalidOperationException(
                    $"Refusing to apply splits to chapter {chapterId}: {refusal}. The original archive was preserved."
                );
            }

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

            // A cancellation that landed during staging must not slip past the publish: nothing was
            // marked or committed, and the finally below reclaims the staged temp and the private
            // temp root without touching the archive or the version.
            cancellationToken.ThrowIfCancellationRequested();

            // Release the chapter gate/permit before the library session is acquired: the library
            // gate must never be taken while a chapter gate is held, and the publish below
            // re-acquires both in the library -> chapter -> permit order.
            originalPermit?.Dispose();
            originalPermit = null;
            originalGate?.Dispose();
            originalGate = null;

            // Phase B: acquire the library session briefly, revalidate the source fingerprint and
            // the protected-original snapshot under the gates, then mark/commit/publish. Session
            // disposal remains the publication fallback for failures after the mutation is marked.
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
            // the replacement is published, because a copy-rename publish does not lock the chapter.
            originalGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [originalCbzPath],
                cancellationToken
            );
            originalPermit = ArchiveMutationPermit.CreateScope([originalCbzPath]);

            // Re-evaluate under the held library + chapter gates/permit immediately before the
            // commit; a race that changed the indexed original path must refuse without
            // overwriting a protected archive.
            ApproveOriginalArchivePath(
                librarySession.Index,
                chapter,
                originalCbzPath,
                "under the held library and chapter gates"
            );

            // The source must still be exactly what staging saw; anything else fails closed rather
            // than publishing a split built from stale bytes over a concurrently rewritten
            // original.
            if (
                !TryProbeSourceArchive(
                    originalCbzPath,
                    out SourceProbeState publishState,
                    out string publishReason
                )
            )
            {
                string refusal =
                    $"the original archive '{originalCbzPath}' could not be revalidated before publishing the staged replacement: {publishReason}";
                logger.LogWarning(
                    "Refusing to apply splits to chapter {ChapterId}: {Reason}. The original archive was preserved.",
                    chapterId,
                    refusal
                );
                throw new InvalidOperationException(
                    $"Refusing to apply splits to chapter {chapterId}: {refusal}. The original archive was preserved."
                );
            }

            if (publishState != stagedSourceState)
            {
                string refusal =
                    $"the original archive '{originalCbzPath}' changed between staging and publishing; the staged replacement was not published";
                logger.LogWarning(
                    "Refusing to apply splits to chapter {ChapterId}: {Reason}. The original archive was preserved.",
                    chapterId,
                    refusal
                );
                throw new InvalidOperationException(
                    $"Refusing to apply splits to chapter {chapterId}: {refusal}. The original archive was preserved."
                );
            }

            cancellationToken.ThrowIfCancellationRequested();
            librarySession.MarkMutationStarting();
            librarySession.Index.Invalidate();
            originalReplacement.Commit(fileSystem);

            // Every file modification is complete. Publish the mutation version while the library
            // gate is still held, then release the replacement (a committed replacement has nothing
            // left to clean up), the chapter gate/permit and the library session before the
            // post-commit work below (repair enqueue and OnSplitsAppliedAsync), so a slow or
            // failing queue or coordinator cannot hold the library gate.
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
                    var repairTask = new RepairUpscaleTask(chapter, effectiveProfile);
                    if (Scheduler is { } scheduler)
                    {
                        await scheduler.EnqueueRepairJobAsync(
                            repairTask.ChapterId,
                            repairTask.UpscalerProfileId,
                            repairTask.FriendlyEntryName,
                            origin: "SplitApplication",
                            cancellationToken: cancellationToken
                        );
                    }
                    else
                    {
                        await taskQueue.EnqueueAsync(repairTask);
                    }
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

    /// <summary>
    ///     Sampled fingerprint of the source archive captured at staging time: length, write and
    ///     creation timestamps plus a head+tail (≤ 8 KiB) sample hash. The same sampling the
    ///     mutation boundary's staged-publish recheck uses: a same-length, same-timestamp mid-file
    ///     change could slip through, and the sampled tradeoff is accepted there and here alike.
    /// </summary>
    private readonly record struct SourceProbeState(
        long Length,
        DateTime LastWriteTimeUtc,
        DateTime CreationTimeUtc,
        string Fingerprint
    );

    private static bool TryProbeSourceArchive(
        string path,
        out SourceProbeState state,
        out string reason
    )
    {
        state = default;
        reason = string.Empty;
        try
        {
            if (Directory.Exists(path))
            {
                reason = "the path is a directory, not an archive file";
                return false;
            }

            if (!File.Exists(path))
            {
                reason = "the archive file does not exist";
                return false;
            }

            var info = new FileInfo(path);
            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan
            );
            long length = stream.Length;
            int sampleLength = (int)Math.Min(length, 8192);
            byte[] sample = new byte[sampleLength];
            if (sampleLength > 0)
            {
                int headLength = Math.Min(sampleLength, 4096);
                stream.ReadAtLeast(
                    sample.AsSpan(0, headLength),
                    headLength,
                    throwOnEndOfStream: false
                );
                int tailLength = sampleLength - headLength;
                if (tailLength > 0)
                {
                    stream.Seek(length - tailLength, SeekOrigin.Begin);
                    stream.ReadAtLeast(
                        sample.AsSpan(headLength, tailLength),
                        tailLength,
                        throwOnEndOfStream: false
                    );
                }
            }

            state = new SourceProbeState(
                length,
                info.LastWriteTimeUtc,
                info.CreationTimeUtc,
                Convert.ToHexString(SHA256.HashData(sample))
            );
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }
}
