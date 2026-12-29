using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

public partial class LibraryIntegrityChecker
{
    private async Task<bool> ReconcileOrphansForChapterMangaAsync(
        Chapter chapter,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        int mangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
        if (mangaId == 0)
        {
            return false;
        }

        try
        {
            Manga? manga = await dbContext
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
            if (manga?.Library == null)
            {
                return false;
            }

            int chapterCount = await dbContext.Chapters.CountAsync(
                c => c.MangaId == mangaId,
                cancellationToken
            );
            return await CheckForOrphanedFiles(
                manga.Library,
                new Progress<IntegrityProgress>(_ => { }),
                chapterCount,
                cancellationToken,
                targetManga: manga,
                scanCache: scanCache
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not reconcile orphaned files for manga {MangaId}.",
                mangaId
            );
            return false;
        }
    }

    /// <summary>
    /// Checks for orphaned files in the library directories that don't have corresponding chapter entities.
    /// Creates missing chapter entities for valid chapter files found, properly handling original/upscaled file pairs.
    /// </summary>
    /// <param name="library">The library to check for orphaned files</param>
    /// <param name="progress">Progress reporter</param>
    /// <param name="baseProgressCount">Base count for progress reporting</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if any orphaned files were found and reconciled or removed</returns>
    internal async Task<bool> CheckForOrphanedFiles(
        Library library,
        IProgress<IntegrityProgress> progress,
        int baseProgressCount,
        CancellationToken cancellationToken,
        Manga? targetManga = null,
        LibraryScanCache? scanCache = null
    )
    {
        progress.Report(
            new IntegrityProgress(
                baseProgressCount,
                baseProgressCount,
                "library",
                $"Checking for orphaned files in {library.Name}"
            )
        );

        LibraryScanCache orphanScanCache = scanCache ?? new LibraryScanCache(_counters);
        orphanScanCache.AttachCounters(_counters);
        bool ownsOrphanScanCache = scanCache is null;
        try
        {
            // Surface durable safety artifacts before the root policy check, as upstream did: it is
            // read-only and warns operators even when the scan then refuses the root.
            SurfacePreservedSafetyArtifactsInLibraryRoots(
                library,
                targetManga is null
                    ? "orphan scan"
                    : $"orphan scan of '{targetManga.PrimaryTitle}'",
                cancellationToken,
                orphanScanCache
            );

            // Refuse unavailable/aliased roots before journal recovery mutates any files; the
            // recovery itself runs under the same root policy and must not act on a root the scan
            // has already refused.
            ArchiveDecision? rootDecision = await GetLibraryRootScanDecisionAsync(
                library,
                cancellationToken
            );
            if (rootDecision is { } rootFailure)
            {
                if (rootFailure.Action == ArchiveMutationDecision.Unavailable)
                {
                    logger.LogWarning(
                        "Skipping orphan scan for library {LibraryName} because a configured library root is unavailable (missing or inaccessible): {Reason}. Preserving all files and rows.",
                        library.Name,
                        rootFailure.Reason
                    );
                }
                else
                {
                    logger.LogError(
                        "Refusing to scan for orphaned files in library {LibraryName} because its configured roots were refused: {Reason}",
                        library.Name,
                        rootFailure.Reason
                    );
                }

                return false;
            }

            if (string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath))
            {
                logger.LogWarning(
                    "Skipping orphan scan for library {LibraryName} because the not-upscaled library root is not configured or the directory is missing or inaccessible. Preserving all files and rows.",
                    library.Name
                );
                return false;
            }

            if (!Directory.Exists(library.NotUpscaledLibraryPath))
            {
                logger.LogWarning(
                    "Skipping orphan scan for library {LibraryName} because the not-upscaled library root '{Root}' is missing or inaccessible. Preserving all files and rows.",
                    library.Name,
                    library.NotUpscaledLibraryPath
                );
                return false;
            }

            // An active deletion marker owns files in this library: the deletion flow removes
            // exactly those files and rows and only then clears the marker. Markers are in-memory
            // state derived from queued manga deletion tasks and inline chapter deletion scopes.
            // A target-scoped scan fails closed as well: a marker anywhere in the library (or on
            // the scoped manga) owns files this scan must not adopt or delete. Fail closed until
            // the marker clears; there is no deletion-marker recovery that finishes the deletion.
            bool deletionMarkersActive =
                _deletionMarkers is not null
                && (
                    _deletionMarkers.HasActiveDeletionMarkerInLibrary(library.Id)
                    || (
                        targetManga is not null
                        && _deletionMarkers.IsMangaMarkedForDeletion(targetManga.Id)
                    )
                );
            if (deletionMarkersActive)
            {
                logger.LogError(
                    "Refusing to scan for orphaned files in library {LibraryName} because active deletion markers (from queued manga deletion tasks or an inline chapter deletion scope) own files in it. Preserving all files and rows until the marker clears.",
                    library.Name
                );
                return false;
            }

            (bool mergeRecoveryChanged, bool journalNeedsAttention) =
                await RecoverPendingMergeJournalsForLibraryAsync(
                    library,
                    targetManga is null
                        ? "orphan scan"
                        : $"orphan scan of '{targetManga.PrimaryTitle}'",
                    cancellationToken,
                    orphanScanCache
                );
            if (journalNeedsAttention)
            {
                // An unresolved journal may own files this scan would otherwise adopt or delete.
                // Fail closed for every destructive action and report the conflict instead.
                logger.LogError(
                    "Refusing to scan for orphaned files in library {LibraryName} because pending merge/revert journal recovery needs attention. Preserving all files and rows.",
                    library.Name
                );
                return false;
            }

            bool anyChanges = mergeRecoveryChanged;

            await using ApplicationDbContext orphanContext =
                await dbContextFactory.CreateDbContextAsync(cancellationToken);

            // Collect all found chapters from both upscaled and non-upscaled paths
            var allFoundChapters = new List<(FoundChapter Chapter, bool IsFromUpscaledPath)>();
            bool originalScanComplete = false;

            // Check NotUpscaled library path
            if (Directory.Exists(library.NotUpscaledLibraryPath))
            {
                (List<FoundChapter> originalFound, bool originalScanFailed) =
                    await FindFoundChaptersSafeAsync(
                        library.NotUpscaledLibraryPath,
                        library,
                        cancellationToken
                    );
                foreach (FoundChapter foundChapter in originalFound)
                {
                    allFoundChapters.Add((foundChapter, false));
                }

                // Refuse destructive upscaled-only orphan cleanup if the original root threw
                // during enumeration or disappeared before the sweep finished.
                originalScanComplete =
                    !originalScanFailed && Directory.Exists(library.NotUpscaledLibraryPath);
            }

            // Check Upscaled library path if it exists
            if (
                !string.IsNullOrEmpty(library.UpscaledLibraryPath)
                && Directory.Exists(library.UpscaledLibraryPath)
            )
            {
                (List<FoundChapter> upscaledFound, _) = await FindFoundChaptersSafeAsync(
                    library.UpscaledLibraryPath,
                    library,
                    cancellationToken
                );
                foreach (FoundChapter foundChapter in upscaledFound)
                {
                    allFoundChapters.Add((foundChapter, true));
                }
            }

            List<Manga> libraryMangas = await GetLibraryGraphAsync(
                orphanContext,
                library,
                orphanScanCache,
                cancellationToken
            );

            Manga? scopedManga = null;
            if (targetManga != null)
            {
                scopedManga = libraryMangas.FirstOrDefault(m => m.Id == targetManga.Id);
                if (scopedManga == null)
                {
                    return false;
                }
            }

            OrphanScanSnapshot snapshot = await OrphanScanSnapshot.LoadAsync(
                orphanContext,
                library,
                libraryMangas,
                _counters,
                cancellationToken
            );

            // Materialize the journal target reservations once per orphan scan so each orphan does
            // not walk the whole library roots again (O(orphans x files) -> O(files + orphans)).
            OrphanJournalIndex journalIndex = await OrphanJournalIndex.LoadAsync(
                ChapterMergeLibraryMutation.Roots(library),
                orphanScanCache,
                cancellationToken
            );

            // Group files by their canonical path (treating original and upscaled as variants of the same chapter)
            var chapterGroups = await GroupChaptersByCanonicalPath(
                allFoundChapters,
                library,
                snapshot,
                cancellationToken
            );

            // Process each chapter group
            foreach (var group in chapterGroups)
            {
                try
                {
                    anyChanges =
                        await ProcessOrphanedChapterGroupAsync(
                            orphanContext,
                            library,
                            group,
                            snapshot,
                            cancellationToken,
                            scopedManga,
                            orphanScanCache,
                            journalIndex,
                            originalScanComplete
                        ) || anyChanges;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    DetachUncertainTrackedChapters(orphanContext);
                    snapshot.MarkDirty();
                    throw;
                }
                catch (Exception ex)
                {
                    DetachUncertainTrackedChapters(orphanContext);
                    try
                    {
                        Manga? catchManga = null;
                        try
                        {
                            List<Manga> catchMatches = snapshot.ResolveAssociation(group);
                            catchManga = catchMatches.Count == 1 ? catchMatches[0] : null;
                        }
                        catch
                        {
                            catchManga = null;
                        }

                        await snapshot.RefreshChapterKeysAsync(
                            orphanContext,
                            library,
                            group.CanonicalRelativePath,
                            catchManga?.Id,
                            group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName,
                            cancellationToken
                        );
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        snapshot.MarkDirty();
                        throw;
                    }
                    catch
                    {
                        snapshot.MarkDirty();
                    }

                    logger.LogError(
                        ex,
                        "Failed to process orphaned chapter group with canonical path '{CanonicalPath}'",
                        group.CanonicalRelativePath
                    );
                }
            }

            return anyChanges;
        }
        finally
        {
            // Callers or tests may invoke this method directly; release any epoch/gate it
            // acquired (and dispose a locally created cache) before returning.
            try
            {
                if (ownsOrphanScanCache)
                {
                    await orphanScanCache.DisposeAsync();
                }
                else
                {
                    await orphanScanCache.ReleaseMutationEpochsAsync();
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "Failed to release the orphan scan mutation epoch for library {LibraryName}.",
                    library.Name
                );
            }
        }
    }

    private async Task<(List<FoundChapter> Chapters, bool Failed)> FindFoundChaptersSafeAsync(
        string rootPath,
        Library library,
        CancellationToken cancellationToken
    )
    {
        var found = new List<FoundChapter>();
        bool failed = false;
        try
        {
            IAsyncEnumerable<FoundChapter>? foundChapters =
                chapterRecognitionService.FindAllChaptersAt(rootPath, null, cancellationToken);
            if (foundChapters is null)
            {
                return (found, false);
            }

            await foreach (FoundChapter foundChapter in foundChapters)
            {
                if (IsSafetyArtifactRelativePath(foundChapter.RelativePath))
                {
                    continue;
                }

                found.Add(foundChapter);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            failed = true;
            logger.LogError(
                ex,
                "Error checking for orphaned files in path {LibraryPath} for library {LibraryName}",
                rootPath,
                library.Name
            );
        }

        return (found, failed);
    }

    private static bool IsSafetyArtifactRelativePath(string relativePath) =>
        relativePath
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries
            )
            .Any(segment =>
                segment.StartsWith(TempSiblingPath.SafetyTempPrefix, StringComparison.Ordinal)
                || TempSiblingPath.IsReplacementName(segment)
                || TempSiblingPath.IsLegacyPartialName(segment)
            );

    private async Task EnsureDeferredUpscalerProfileDetectedAsync(
        Library library,
        ChapterGroup group,
        CancellationToken cancellationToken
    )
    {
        if (
            !group.DeferUpscalerProfileDetection
            || group.UpscaledChapter is null
            || string.IsNullOrEmpty(library.UpscaledLibraryPath)
        )
        {
            return;
        }

        string fullPath = Path.Combine(
            library.UpscaledLibraryPath,
            group.UpscaledChapter.RelativePath
        );
        var (_, upscalerProfile) = await chapterProcessingService.DetectUpscaledFileAsync(
            fullPath,
            group.UpscaledChapter.RelativePath,
            cancellationToken
        );
        group.UpscalerProfileDto = upscalerProfile;
    }

    private sealed class OrphanJournalIndex
    {
        private readonly List<string> _reservedPaths;
        private readonly Dictionary<string, IReadOnlyList<string>> _directoryFiles = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );

        public bool HasUnreadableJournal { get; }

        private OrphanJournalIndex(List<string> reservedPaths, bool hasUnreadableJournal)
        {
            _reservedPaths = reservedPaths;
            HasUnreadableJournal = hasUnreadableJournal;
        }

        public static async Task<OrphanJournalIndex> LoadAsync(
            IEnumerable<string?> roots,
            LibraryScanCache? scanCache,
            CancellationToken cancellationToken
        )
        {
            var reservedPaths = new List<string>();
            bool hasUnreadableJournal = false;
            var mergeJournalPaths = new HashSet<string>(StringComparer.Ordinal);
            var renameJournalPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (string? root in roots)
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                IReadOnlyList<string> files = scanCache is not null
                    ? scanCache.GetJournalFilesForRoot(root)
                    : ChapterMergeJournal.EnumerateJournalFiles(root);
                foreach (string journal in files)
                {
                    mergeJournalPaths.Add(journal);
                }

                try
                {
                    foreach (string journal in MangaRenameJournal.EnumerateJournalFiles(root))
                    {
                        renameJournalPaths.Add(journal);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    hasUnreadableJournal = true;
                }
            }

            foreach (
                string journal in mergeJournalPaths.OrderBy(path => path, StringComparer.Ordinal)
            )
            {
                try
                {
                    ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(
                        journal,
                        cancellationToken
                    );
                    if (read.Status != ChapterMergeJournalReadStatus.Valid || read.Record is null)
                    {
                        hasUnreadableJournal = true;
                        continue;
                    }

                    foreach (string? path in EnumerateJournalReferencedPaths(read.Record))
                    {
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            reservedPaths.Add(path);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    hasUnreadableJournal = true;
                }
            }

            foreach (
                string journal in renameJournalPaths.OrderBy(path => path, StringComparer.Ordinal)
            )
            {
                try
                {
                    MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(
                        journal,
                        cancellationToken
                    );
                    if (read.Status != MangaRenameJournalReadStatus.Valid || read.Record is null)
                    {
                        hasUnreadableJournal = true;
                        continue;
                    }

                    foreach (MangaRenameJournalChapterEntry entry in read.Record.Chapters)
                    {
                        foreach (
                            string? path in new[]
                            {
                                entry.OldOriginalFullPath,
                                entry.NewOriginalFullPath,
                                entry.OldUpscaledFullPath,
                                entry.NewUpscaledFullPath,
                                entry.OriginalBackupPath,
                                entry.UpscaledBackupPath,
                            }
                        )
                        {
                            if (!string.IsNullOrWhiteSpace(path))
                            {
                                reservedPaths.Add(path);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    hasUnreadableJournal = true;
                }
            }

            return new OrphanJournalIndex(reservedPaths, hasUnreadableJournal);
        }

        private static IEnumerable<string?> EnumerateJournalReferencedPaths(
            ChapterMergeJournalRecord record
        )
        {
            yield return record.TargetFullPath;
            yield return record.BackupPath;
            yield return record.StagingTempPath;
            foreach (ChapterMergeJournalConsumedFile consumed in record.ConsumedFiles)
            {
                yield return consumed.FullPath;
            }

            if (record.Upscaled is not null)
            {
                yield return record.Upscaled.TargetFullPath;
                yield return record.Upscaled.BackupPath;
                yield return record.Upscaled.StagingTempPath;
                foreach (ChapterMergeJournalConsumedFile consumed in record.Upscaled.ConsumedFiles)
                {
                    yield return consumed.FullPath;
                }
            }

            if (record.Revert is not null)
            {
                yield return record.Revert.UpscaledMergedArchivePath;
                yield return record.Revert.UpscaledMergedArchiveBackupPath;
                foreach (ChapterMergeJournalConsumedFile part in record.Revert.RestoredParts)
                {
                    yield return part.FullPath;
                }

                foreach (
                    ChapterMergeJournalConsumedFile part in record.Revert.RestoredUpscaledParts
                )
                {
                    yield return part.FullPath;
                }

                foreach (string? staging in record.Revert.StagingTempPaths)
                {
                    yield return staging;
                }
            }
        }

        public static OrphanJournalIndex Empty { get; } = new([], hasUnreadableJournal: false);

        public bool MatchesCandidatePaths(IReadOnlyList<string> candidatePaths) =>
            _reservedPaths.Any(reserved =>
                candidatePaths.Any(candidate =>
                    ArchiveFileSafety.PathsAreExactlyEqual(candidate, reserved)
                )
            );

        public IReadOnlyList<string> GetDirectoryFileNames(string directory)
        {
            if (!_directoryFiles.TryGetValue(directory, out IReadOnlyList<string>? files))
            {
                try
                {
                    files = Directory.Exists(directory)
                        ? Directory
                            .EnumerateFiles(directory)
                            .Select(Path.GetFileName)
                            .Where(name => !string.IsNullOrEmpty(name))
                            .Select(name => name!)
                            .ToList()
                        : [];
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    files = [];
                }

                _directoryFiles[directory] = files;
            }

            return files;
        }
    }

    private static bool IsLikelyMergeOutputOrphan(
        Library library,
        ChapterGroup group,
        Manga? associatedManga,
        OrphanScanSnapshot snapshot,
        OrphanJournalIndex journalIndex
    )
    {
        FoundChapter? source = group.OriginalChapter ?? group.UpscaledChapter;
        if (source is null)
        {
            return false;
        }

        string? chapterNumber = ChapterNumberHelper.ExtractChapterNumber(source.FileName);
        if (
            chapterNumber is null
            || !ChapterNumberHelper.TryParseChapterNumber(chapterNumber, out decimal numeric)
            || Math.Abs(numeric - Math.Floor(numeric)) > 0.0000001m
            || !ChapterNumberHelper.TryGetBaseChapterNumber(chapterNumber, out string baseNumber)
        )
        {
            return false;
        }

        string? canonicalRelativePath = group.CanonicalRelativePath;
        string? sourceRelativePath = source.RelativePath;
        string?[] roots = ChapterMergeLibraryMutation.Roots(library);
        var candidatePaths = new List<string>();
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            foreach (string? relative in new[] { canonicalRelativePath, sourceRelativePath })
            {
                if (!string.IsNullOrWhiteSpace(relative))
                {
                    candidatePaths.Add(Path.Combine(root, relative));
                }
            }
        }

        if (journalIndex.MatchesCandidatePaths(candidatePaths))
        {
            return true;
        }

        var checkedDirectories = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(sourceRelativePath))
            {
                continue;
            }

            string directory = Path.GetDirectoryName(Path.Combine(root, sourceRelativePath))
                ?? root;
            if (!checkedDirectories.Add(directory))
            {
                continue;
            }

            foreach (string fileName in journalIndex.GetDirectoryFileNames(directory))
            {
                if (string.Equals(fileName, source.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? siblingNumber = ChapterNumberHelper.ExtractChapterNumber(fileName);
                if (
                    siblingNumber is not null
                    && ChapterNumberHelper.IsChapterPartNumber(siblingNumber, baseNumber)
                )
                {
                    return true;
                }
            }
        }

        // Only tracked sibling-part chapters of the associated manga in the same directory count as
        // evidence that this orphan is a merge output; an unrelated manga's Chapter 5.1 must not
        // block adopting an orphan Chapter 5.cbz (and vice versa).
        if (
            associatedManga is not null
            && snapshot.HasSiblingPartChapterInSameSeries(
                associatedManga.Id,
                Path.GetDirectoryName(sourceRelativePath) ?? string.Empty,
                baseNumber,
                source.FileName
            )
        )
        {
            return true;
        }

        return false;
    }

    private async Task<bool> ProcessOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        OrphanScanSnapshot snapshot,
        CancellationToken cancellationToken,
        Manga? targetManga = null,
        LibraryScanCache? scanCache = null,
        OrphanJournalIndex? journalIndex = null,
        bool originalScanComplete = false
    )
    {
        await snapshot.EnsureFreshAsync(context, library, cancellationToken);
        List<Manga> matches = snapshot.ResolveAssociation(group);
        if (matches.Count > 1)
        {
            logger.LogWarning(
                "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') matches multiple manga series ({Matches}). Leaving everything untouched.",
                group.CanonicalRelativePath,
                group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName,
                string.Join(", ", matches.Select(m => $"{m.PrimaryTitle} (#{m.Id})"))
            );
            return false;
        }

        string? groupFileName = group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName;
        Manga? associatedManga;
        if (targetManga != null)
        {
            if (matches.Count == 0 || matches[0].Id != targetManga.Id)
            {
                if (matches.Count == 0)
                {
                    logger.LogWarning(
                        "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') could not be unambiguously associated with manga '{SeriesTitle}'. Leaving it untouched.",
                        group.CanonicalRelativePath,
                        groupFileName,
                        targetManga.PrimaryTitle
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') belongs to manga '{MatchedSeries}' rather than '{SeriesTitle}'. Leaving it untouched.",
                        group.CanonicalRelativePath,
                        groupFileName,
                        matches[0].PrimaryTitle,
                        targetManga.PrimaryTitle
                    );
                }

                return false;
            }

            associatedManga = matches[0];
        }
        else
        {
            associatedManga = matches.Count == 1 ? matches[0] : null;
        }

        OrphanChapterLookup lookup = snapshot.FindExistingChapter(
            group,
            associatedManga,
            groupFileName
        );
        if (lookup.Ambiguous)
        {
            logger.LogWarning(
                "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') was ambiguous. Leaving everything untouched.",
                group.CanonicalRelativePath,
                groupFileName
            );
            return false;
        }

        if (lookup.Snapshot != null)
        {
            ChapterSnapshot candidateSnapshot = lookup.Snapshot;
            Manga? resolvedManga = lookup.Manga ?? snapshot.FindManga(candidateSnapshot.MangaId);
            if (resolvedManga is null)
            {
                logger.LogWarning(
                    "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') could not resolve its manga. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            if (targetManga != null && resolvedManga.Id != targetManga.Id)
            {
                logger.LogWarning(
                    "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') resolved to another manga ('{ResolvedSeries}') instead of '{SeriesTitle}'. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName,
                    resolvedManga.PrimaryTitle,
                    targetManga.PrimaryTitle
                );
                return false;
            }

            if (
                await IsHealthyExistingOrphanChapterFastPathAsync(
                    context,
                    library,
                    group,
                    candidateSnapshot,
                    resolvedManga,
                    lookup.UniqueFileNameMatch,
                    scanCache,
                    cancellationToken
                )
            )
            {
                return false;
            }

            // Healthy fast path did not apply: perform any deferred profile detection before the
            // slow-path reconciliation consumes group.UpscalerProfileDto.
            await EnsureDeferredUpscalerProfileDetectedAsync(library, group, cancellationToken);

            Chapter? trackedChapter = await context
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .FirstOrDefaultAsync(c => c.Id == candidateSnapshot.Id, cancellationToken);
            if (
                trackedChapter is null
                || !ChapterMatchesSnapshot(trackedChapter, candidateSnapshot)
            )
            {
                DetachTrackedChapterIfUncertain(context, trackedChapter);
                await snapshot.RefreshChapterByIdAsync(
                    context,
                    library,
                    candidateSnapshot.Id,
                    cancellationToken
                );
                await snapshot.RefreshChapterKeysAsync(
                    context,
                    library,
                    group.CanonicalRelativePath,
                    resolvedManga.Id,
                    groupFileName,
                    cancellationToken
                );
                logger.LogWarning(
                    "Skipping orphaned chapter group '{CanonicalPath}' (file '{FileName}') because the existing chapter row changed or disappeared before reconciliation. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            SlowPathLookupCheck freshCheck = await VerifySlowPathChapterLookupAsync(
                context,
                library,
                group,
                lookup,
                snapshot,
                associatedManga,
                groupFileName,
                cancellationToken
            );
            if (freshCheck.StaleOrAmbiguous)
            {
                // VerifySlowPathChapterLookupAsync already applied the fresh rows it queried to
                // the snapshot delta; the group is skipped (fail closed) without a full reload.
                logger.LogWarning(
                    "Skipping orphaned chapter group '{CanonicalPath}' (file '{FileName}') because the chapter lookup changed or became ambiguous before mutation. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            Manga? trackedManga = await context
                .MangaSeries.Include(m => m.OtherTitles)
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == resolvedManga.Id, cancellationToken);
            if (trackedManga is null)
            {
                await snapshot.RefreshChapterKeysAsync(
                    context,
                    library,
                    group.CanonicalRelativePath,
                    resolvedManga.Id,
                    groupFileName,
                    cancellationToken
                );
                logger.LogWarning(
                    "Skipping orphaned chapter group '{CanonicalPath}' (file '{FileName}') because its manga row could not be tracked for mutation. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName
                );
                return false;
            }

            bool reconciled = await ReconcileExistingChapterForOrphanAsync(
                context,
                library,
                group,
                trackedChapter,
                trackedManga,
                freshCheck.UniqueFileNameMatch,
                associatedManga != null,
                scanCache,
                journalIndex,
                cancellationToken
            );
            await RememberReconciledChapterAsync(
                context,
                library,
                snapshot,
                trackedChapter,
                cancellationToken
            );

            return reconciled;
        }

        if (group.UpscaledChapter != null && group.OriginalChapter == null)
        {
            return await HandleUpscaledOnlyOrphanAsync(
                context,
                library,
                group,
                associatedManga,
                targetManga,
                snapshot,
                scanCache,
                journalIndex,
                originalScanComplete,
                cancellationToken
            );
        }

        if (group.OriginalChapter == null)
        {
            logger.LogWarning(
                "Chapter group with canonical path {CanonicalPath} has no chapters",
                group.CanonicalRelativePath
            );
            return false;
        }

        if (associatedManga == null)
        {
            logger.LogWarning(
                "Found orphaned original file '{FileName}' at '{RelativePath}' with series '{SeriesTitle}' that cannot be associated unambiguously with an existing manga in library '{LibraryName}'. Leaving it untouched and not creating a new series.",
                group.OriginalChapter.FileName,
                group.OriginalChapter.RelativePath,
                group.OriginalChapter.Metadata.Series,
                library.Name
            );
            return false;
        }

        SlowPathLookupCheck createCheck = await VerifySlowPathChapterLookupAsync(
            context,
            library,
            group,
            lookup,
            snapshot,
            associatedManga,
            groupFileName,
            cancellationToken
        );
        if (createCheck.StaleOrAmbiguous)
        {
            // VerifySlowPathChapterLookupAsync already applied the fresh rows it queried to the
            // snapshot delta; skip creation (fail closed) without a full reload.
            logger.LogWarning(
                "Skipping creation for orphaned chapter group '{CanonicalPath}' (file '{FileName}') because the chapter lookup changed or became ambiguous before creation. Leaving everything untouched.",
                group.CanonicalRelativePath,
                groupFileName
            );
            return false;
        }

        if (
            IsLikelyMergeOutputOrphan(
                library,
                group,
                associatedManga,
                snapshot,
                journalIndex ?? OrphanJournalIndex.Empty
            )
        )
        {
            logger.LogWarning(
                "Orphaned original file '{FileName}' at '{RelativePath}' appears to be a merged chapter output awaiting merge/revert recovery; leaving it untouched and not creating a plain chapter row.",
                group.OriginalChapter.FileName,
                group.OriginalChapter.RelativePath
            );
            return false;
        }

        Manga? createManga = await context
            .MangaSeries.Include(m => m.OtherTitles)
            .Include(m => m.Library)
            .FirstOrDefaultAsync(m => m.Id == associatedManga.Id, cancellationToken);
        if (createManga is null)
        {
            await snapshot.RefreshChapterKeysAsync(
                context,
                library,
                group.CanonicalRelativePath,
                associatedManga.Id,
                groupFileName,
                cancellationToken
            );
            logger.LogWarning(
                "Skipping creation for orphaned chapter group '{CanonicalPath}' (file '{FileName}') because its manga row could not be tracked. Leaving everything untouched.",
                group.CanonicalRelativePath,
                groupFileName
            );
            return false;
        }

        OrphanChapterCreationOutcome creation =
            await CreateChapterEntityForOrphanedChapterGroupAsync(
                context,
                library,
                group,
                createManga,
                scanCache,
                snapshot,
                cancellationToken
            );
        if (creation == OrphanChapterCreationOutcome.DbMutationUncertain)
        {
            DetachUncertainTrackedChapters(context);
            await snapshot.RefreshChapterKeysAsync(
                context,
                library,
                group.CanonicalRelativePath,
                associatedManga.Id,
                groupFileName,
                cancellationToken
            );
        }

        return creation == OrphanChapterCreationOutcome.Created;
    }

    private static bool ChapterMatchesSnapshot(Chapter chapter, ChapterSnapshot snapshot) =>
        chapter.Id == snapshot.Id
        && chapter.MangaId == snapshot.MangaId
        && string.Equals(chapter.RelativePath, snapshot.RelativePath, StringComparison.Ordinal)
        && string.Equals(chapter.FileName, snapshot.FileName, StringComparison.Ordinal);

    private static bool SnapshotRowMatches(ChapterSnapshot expected, ChapterSnapshot actual) =>
        expected.Id == actual.Id
        && expected.MangaId == actual.MangaId
        && string.Equals(expected.RelativePath, actual.RelativePath, StringComparison.Ordinal)
        && string.Equals(expected.FileName, actual.FileName, StringComparison.Ordinal);

    private static ChapterSnapshot ToChapterSnapshot(Chapter chapter) =>
        new(
            chapter.Id,
            chapter.MangaId,
            chapter.RelativePath,
            chapter.FileName,
            chapter.IsUpscaled,
            chapter.UpscalerProfileId
        );

    private static void DetachTrackedChapterIfUncertain(
        ApplicationDbContext context,
        Chapter? chapter
    )
    {
        if (chapter is null)
        {
            return;
        }

        try
        {
            EntityState state = context.Entry(chapter).State;
            if (state is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                context.Entry(chapter).State = EntityState.Detached;
            }
        }
        catch
        {
            // Best effort; the caller refreshes the snapshot from fresh database rows.
        }
    }

    private static void DetachAddedChapterBestEffort(
        ApplicationDbContext context,
        Chapter? addedChapter
    )
    {
        if (addedChapter is null)
        {
            return;
        }

        try
        {
            if (context.Entry(addedChapter).State != EntityState.Detached)
            {
                context.Entry(addedChapter).State = EntityState.Detached;
            }
        }
        catch
        {
            // Best effort; the caller also detaches uncertain tracked chapters and
            // refreshes the snapshot keys from fresh database rows.
        }
    }

    private static void DetachUncertainTrackedChapters(ApplicationDbContext context)
    {
        try
        {
            foreach (
                Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Chapter> entry in context
                    .ChangeTracker.Entries<Chapter>()
                    .ToList()
            )
            {
                if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                {
                    entry.State = EntityState.Detached;
                }
            }
        }
        catch
        {
            // Best effort; snapshot refresh and fail-closed checks still guard later groups.
        }
    }

    private static async Task RememberReconciledChapterAsync(
        ApplicationDbContext context,
        Library library,
        OrphanScanSnapshot snapshot,
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        try
        {
            EntityState state = context.Entry(chapter).State;
            if (state is EntityState.Unchanged or EntityState.Detached)
            {
                snapshot.Upsert(ToChapterSnapshot(chapter));
                return;
            }

            // Modified/Added/Deleted tracked state is uncertain: detach the entity so later
            // tracked queries and saves observe fresh database state, then refresh only this
            // chapter row instead of reloading the whole snapshot.
            context.Entry(chapter).State = EntityState.Detached;
            await snapshot.RefreshChapterByIdAsync(context, library, chapter.Id, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            snapshot.MarkDirty();
            throw;
        }
        catch
        {
            snapshot.MarkDirty();
        }
    }

    private async Task<SlowPathLookupCheck> VerifySlowPathChapterLookupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        OrphanChapterLookup lookup,
        OrphanScanSnapshot snapshot,
        Manga? associatedManga,
        string? groupFileName,
        CancellationToken cancellationToken
    )
    {
        var freshExactRows = await context
            .Chapters.AsNoTracking()
            .Where(c =>
                c.Manga.LibraryId == library.Id && c.RelativePath == group.CanonicalRelativePath
            )
            .Select(c => new
            {
                c.Id,
                c.MangaId,
                c.RelativePath,
                c.FileName,
                c.IsUpscaled,
                c.UpscalerProfileId,
            })
            .ToListAsync(cancellationToken);
        List<ChapterSnapshot> freshExact = freshExactRows
            .Select(row => new ChapterSnapshot(
                row.Id,
                row.MangaId,
                row.RelativePath,
                row.FileName,
                row.IsUpscaled,
                row.UpscalerProfileId
            ))
            .ToList();
        snapshot.ApplyTargetedRelativePathRefresh(group.CanonicalRelativePath, freshExact);
        if (freshExact.Count > 1)
        {
            return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
        }

        ChapterSnapshot? freshExactSingle = freshExact.Count == 1 ? freshExact[0] : null;
        if (lookup.Snapshot != null && lookup.ExactPathMatch)
        {
            if (freshExactSingle is null || !SnapshotRowMatches(lookup.Snapshot, freshExactSingle))
            {
                return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
            }
        }
        else if (lookup.Snapshot != null)
        {
            if (freshExactSingle is not null || associatedManga is null)
            {
                return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
            }
        }
        else if (freshExactSingle is not null)
        {
            return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
        }

        int? scopedMangaId = associatedManga?.Id
            ?? freshExactSingle?.MangaId
            ?? lookup.Snapshot?.MangaId;
        List<ChapterSnapshot> freshFileNameMatches = [];
        if (!string.IsNullOrEmpty(groupFileName) && scopedMangaId is int scopedId)
        {
            var freshFileRows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.MangaId == scopedId && c.FileName == groupFileName)
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    c.RelativePath,
                    c.FileName,
                    c.IsUpscaled,
                    c.UpscalerProfileId,
                })
                .ToListAsync(cancellationToken);
            freshFileNameMatches = freshFileRows
                .Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
            snapshot.ApplyTargetedMangaFileNameRefresh(
                scopedId,
                groupFileName!,
                freshFileNameMatches
            );
        }

        if (lookup.Snapshot != null && lookup.ExactPathMatch)
        {
            return new SlowPathLookupCheck(
                StaleOrAmbiguous: false,
                UniqueFileNameMatch: freshFileNameMatches.Count == 1
            );
        }

        if (lookup.Snapshot != null)
        {
            if (
                freshFileNameMatches.Count != 1
                || !SnapshotRowMatches(lookup.Snapshot, freshFileNameMatches[0])
            )
            {
                return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
            }

            return new SlowPathLookupCheck(StaleOrAmbiguous: false, UniqueFileNameMatch: true);
        }

        if (associatedManga != null && freshFileNameMatches.Count > 0)
        {
            return new SlowPathLookupCheck(StaleOrAmbiguous: true, UniqueFileNameMatch: false);
        }

        return new SlowPathLookupCheck(StaleOrAmbiguous: false, UniqueFileNameMatch: false);
    }

    private async Task<bool> IsHealthyExistingOrphanChapterFastPathAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        ChapterSnapshot snapshot,
        Manga manga,
        bool uniqueFileNameMatch,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (
                !string.Equals(
                    snapshot.RelativePath,
                    group.CanonicalRelativePath,
                    StringComparison.Ordinal
                )
            )
            {
                return false;
            }

            string computedCanonical = LibraryIntegrityFileOperations.ComputeCanonicalRelativePath(
                manga,
                snapshot.RelativePath,
                snapshot.FileName
            );
            if (!string.Equals(computedCanonical, snapshot.RelativePath, StringComparison.Ordinal))
            {
                return false;
            }

            string? groupFileName = group.OriginalChapter?.FileName
                ?? group.UpscaledChapter?.FileName;
            if (
                !uniqueFileNameMatch
                || string.IsNullOrEmpty(groupFileName)
                || !string.Equals(groupFileName, snapshot.FileName, StringComparison.Ordinal)
            )
            {
                return false;
            }

            if (group.OriginalChapter == null)
            {
                return false;
            }

            if (
                !string.Equals(
                    group.OriginalChapter.RelativePath,
                    snapshot.RelativePath,
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    group.OriginalChapter.FileName,
                    snapshot.FileName,
                    StringComparison.Ordinal
                )
            )
            {
                return false;
            }

            string notRoot = library.NotUpscaledLibraryPath;
            if (string.IsNullOrWhiteSpace(notRoot))
            {
                return false;
            }

            string originalPath = Path.Combine(notRoot, snapshot.RelativePath);
            if (
                !File.Exists(originalPath)
                || ArchiveFileSafety.IsUnresolvableLinkEntry(originalPath)
            )
            {
                return false;
            }

            if (group.SourcePath != null || group.RequiresFileMovement)
            {
                return false;
            }

            string? upscaledRoot = library.UpscaledLibraryPath;
            if (group.UpscaledChapter == null)
            {
                if (snapshot.IsUpscaled || group.UpscalerProfileDto != null)
                {
                    return false;
                }

                if (
                    !string.IsNullOrEmpty(upscaledRoot)
                    && File.Exists(Path.Combine(upscaledRoot, snapshot.RelativePath))
                )
                {
                    return false;
                }

                return true;
            }

            if (
                string.IsNullOrEmpty(upscaledRoot)
                || !snapshot.IsUpscaled
                || !string.Equals(
                    group.UpscaledChapter.RelativePath,
                    snapshot.RelativePath,
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    group.UpscaledChapter.FileName,
                    snapshot.FileName,
                    StringComparison.Ordinal
                )
                || (group.UpscalerProfileDto != null && snapshot.UpscalerProfileId == null)
            )
            {
                return false;
            }

            string canonicalUpscaledPath = Path.Combine(upscaledRoot, snapshot.RelativePath);
            if (!File.Exists(canonicalUpscaledPath))
            {
                return false;
            }

            string? orphanUpscaledSource = GetOrphanUpscaledSourcePath(library, group);
            if (
                !ArchiveFileSafety.PathsAreExactlyEqual(orphanUpscaledSource, canonicalUpscaledPath)
            )
            {
                return false;
            }

            if (
                await IsExistingChapterOriginalPathAsync(
                    context,
                    library,
                    snapshot.Id,
                    canonicalUpscaledPath,
                    cancellationToken,
                    scanCache
                )
            )
            {
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Falling back to the full orphan reconciliation path for '{CanonicalPath}'.",
                group.CanonicalRelativePath
            );
            return false;
        }
    }

    /// <summary>
    /// Returns true when <paramref name="candidatePath"/> is, or physically aliases, the original
    /// archive path of an existing chapter in the library (the chapter row's own path or its
    /// canonical title paths), using the shared original archive index. Such a file must never be
    /// verified, moved, adopted or deleted as an orphan upscale. Fails closed: empty/invalid paths,
    /// incomplete or stale indexes and evaluation errors all report true.
    /// </summary>
    private Task<bool> IsExistingChapterOriginalPathAsync(
        ApplicationDbContext context,
        Library library,
        Manga? manga,
        Chapter? chapter,
        string? candidatePath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    ) =>
        IsExistingChapterOriginalPathAsync(
            context,
            library,
            chapter?.Id ?? 0,
            candidatePath,
            cancellationToken,
            scanCache
        );

    private async Task<bool> IsExistingChapterOriginalPathAsync(
        ApplicationDbContext context,
        Library library,
        int ownerChapterId,
        string? candidatePath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        if (
            library is null
            || string.IsNullOrWhiteSpace(candidatePath)
            || string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
        )
        {
            return true;
        }

        try
        {
            OriginalArchiveIndex index = await GetOriginalArchiveIndexAsync(
                context,
                library,
                cancellationToken,
                scanCache
            );
            ArchiveDecision decision = index.Evaluate(
                candidatePath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            return decision.Action != ArchiveMutationDecision.Proceed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not verify whether '{CandidatePath}' is an existing chapter original path.",
                candidatePath
            );
            // Conservative: an unverifiable candidate must not be treated as a safe orphan upscale.
            return true;
        }
    }

    private async Task<string?> NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
        ApplicationDbContext context,
        Library library,
        Manga manga,
        Chapter chapter,
        string? orphanUpscaledSource,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        if (string.IsNullOrEmpty(orphanUpscaledSource))
        {
            return orphanUpscaledSource;
        }

        if (
            await IsExistingChapterOriginalPathAsync(
                context,
                library,
                manga,
                chapter,
                orphanUpscaledSource,
                cancellationToken,
                scanCache
            )
        )
        {
            logger.LogWarning(
                "Archive at existing chapter original path '{SourcePath}' was detected as upscaled; treating conservatively as the chapter's original; preserving it.",
                orphanUpscaledSource
            );
            return null;
        }

        return orphanUpscaledSource;
    }

    private async Task<bool> ReconcileExistingChapterForOrphanAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Chapter chapter,
        Manga manga,
        bool uniqueFileNameMatch,
        bool associationConfident,
        LibraryScanCache? scanCache,
        OrphanJournalIndex? journalIndex,
        CancellationToken cancellationToken
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        string? upscaledRoot = library.UpscaledLibraryPath;
        IReadOnlyCollection<string> mangaTitles = await GetOwnedSeriesTitlesAsync(
            context,
            manga,
            logger,
            cancellationToken,
            scanCache,
            library: library
        );
        string? groupFileName = group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName;
        string? orphanUpscaledSource = GetOrphanUpscaledSourcePath(library, group);
        orphanUpscaledSource = await NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
            context,
            library,
            manga,
            chapter,
            orphanUpscaledSource,
            cancellationToken,
            scanCache
        );

        var (originalOutcome, originalChanged) = await ReconcileChapterOriginalFileAsync(
            context,
            library,
            manga,
            chapter,
            mangaTitles,
            group.OriginalChapter?.RelativePath,
            orphanUpscaledSource,
            groupFileName,
            uniqueFileNameMatch,
            associationConfident,
            scanCache,
            cancellationToken
        );
        if (
            originalOutcome == OriginalFileOutcome.Ambiguous
            || originalOutcome == OriginalFileOutcome.Unverified
        )
        {
            if (originalOutcome == OriginalFileOutcome.Ambiguous)
            {
                logger.LogWarning(
                    "Original file candidates for chapter '{FileName}' ({ChapterId}) in series '{SeriesTitle}' are ambiguous. Leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle
                );
            }
            else
            {
                logger.LogWarning(
                    "Original file candidates for chapter '{FileName}' ({ChapterId}) in series '{SeriesTitle}' could not be verified as owned by this series. Leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle
                );
            }

            return true;
        }

        // The chapter's row path may have changed during original reconciliation (for example from
        // an old title directory to the canonical path); re-check so the original is never treated
        // as an orphan upscale.
        orphanUpscaledSource = await NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
            context,
            library,
            manga,
            chapter,
            orphanUpscaledSource,
            cancellationToken,
            scanCache
        );

        bool changed = originalChanged;
        // Set when an adoption branch marks the chapter upscaled: its marker is synced into
        // per-page rows once the row changes persist below.
        int adoptedUpscaleChapterId = 0;

        string canonicalRelative = LibraryIntegrityFileOperations.ComputeCanonicalRelativePath(
            manga,
            chapter
        );
        if (!string.Equals(chapter.RelativePath, canonicalRelative, StringComparison.Ordinal))
        {
            string oldRowOriginalPath = Path.Combine(notRoot, chapter.RelativePath);
            string canonicalOriginalPath = Path.Combine(notRoot, canonicalRelative);
            bool IsExcludedUpscaledSource(string path) =>
                orphanUpscaledSource != null
                && ArchiveFileSafety.MayReferToSamePath(path, orphanUpscaledSource)
                && !ArchiveFileSafety.MayReferToSamePath(path, oldRowOriginalPath)
                && !(
                    File.Exists(canonicalOriginalPath)
                    && ArchiveFileSafety.MayReferToSamePath(path, canonicalOriginalPath)
                );
            bool oldRowHasOriginal =
                File.Exists(oldRowOriginalPath) && !IsExcludedUpscaledSource(oldRowOriginalPath);
            bool canonicalOriginalExists =
                File.Exists(canonicalOriginalPath)
                && !IsExcludedUpscaledSource(canonicalOriginalPath);
            bool orphanRebindAllowed = false;
            LibraryScanCache.LibraryMutationCommitEpoch? orphanRebindEpoch = null;
            if (
                originalOutcome == OriginalFileOutcome.Ok
                && canonicalOriginalExists
                && !oldRowHasOriginal
            )
            {
                (
                    OriginalArchiveIndex? rebindIndex,
                    LibraryScanCache.LibraryMutationCommitEpoch? rebindEpoch
                ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
                if (rebindIndex is null || rebindEpoch is null)
                {
                    logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) on its current path because a fresh complete original archive index under the library mutation gate is unavailable for orphan original canonical path rebind.",
                        chapter.FileName,
                        chapter.Id
                    );
                }
                else
                {
                    ActivateMutationBatchContext(rebindEpoch);
                    bool handOffToOuterScope = false;
                    try
                    {
                        orphanRebindAllowed = EvaluateOriginalGuard(
                            rebindIndex,
                            canonicalOriginalPath,
                            chapter.Id,
                            operationTargetsOwnOriginal: true,
                            "orphan original canonical path rebind"
                        );
                        if (orphanRebindAllowed)
                        {
                            string? movedConflict = rebindEpoch.FindMovedOriginalConflict(
                                canonicalOriginalPath,
                                rebindIndex,
                                chapter.Id,
                                operationTargetsOwnOriginal: true
                            );
                            if (movedConflict is not null)
                            {
                                logger.LogWarning(
                                    "Preserving archive during orphan original canonical path rebind: {Reason}.",
                                    movedConflict
                                );
                                orphanRebindAllowed = false;
                            }
                        }

                        if (orphanRebindAllowed)
                        {
                            orphanRebindEpoch = rebindEpoch;
                            handOffToOuterScope = true;
                        }
                    }
                    finally
                    {
                        if (!handOffToOuterScope)
                        {
                            await DisposeTransientEpochAsync(rebindEpoch);
                        }
                    }
                }
            }

            try
            {
                if (orphanRebindAllowed)
                {
                    string oldRelative = chapter.RelativePath;
                    chapter.RelativePath = canonicalRelative;
                    UpdateActiveEpochRowPathForChapter(
                        library,
                        scanCache,
                        chapter.Id,
                        chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0,
                        chapter.RelativePath,
                        chapter.FileName
                    );
                    await RelocateUpscaledAfterOriginalPathChangeAsync(
                        context,
                        library,
                        scanCache,
                        chapter.Id,
                        oldRelative,
                        canonicalRelative,
                        cancellationToken
                    );
                    changed = true;
                }
                else
                {
                    canonicalRelative = chapter.RelativePath;
                }
            }
            finally
            {
                await DisposeTransientEpochAsync(orphanRebindEpoch);
            }
        }

        if (!string.IsNullOrEmpty(upscaledRoot))
        {
            string canonicalUpscaledPath = Path.Combine(upscaledRoot, canonicalRelative);
            bool targetExists = File.Exists(canonicalUpscaledPath);
            bool orphanSourceExists =
                orphanUpscaledSource != null && File.Exists(orphanUpscaledSource);
            bool orphanSourceDiffers =
                orphanSourceExists
                && !ArchiveFileSafety.MayReferToSamePath(
                    orphanUpscaledSource!,
                    canonicalUpscaledPath
                );
            bool orphanReservedByJournal =
                journalIndex is not null
                && journalIndex.MatchesCandidatePaths([
                    orphanUpscaledSource!,
                    canonicalUpscaledPath,
                ]);

            if (targetExists)
            {
                if (
                    orphanSourceExists
                    && !orphanSourceDiffers
                    && !string.Equals(
                        orphanUpscaledSource,
                        canonicalUpscaledPath,
                        StringComparison.Ordinal
                    )
                )
                {
                    logger.LogWarning(
                        "Orphaned upscaled file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) resolves to the same physical file as canonical upscale '{CanonicalPath}'. Treating them as a single file and preserving it.",
                        orphanUpscaledSource,
                        chapter.FileName,
                        chapter.Id,
                        canonicalUpscaledPath
                    );
                }

                bool identical = false;
                bool targetValid = false;
                if (orphanSourceDiffers)
                {
                    identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        orphanUpscaledSource!,
                        canonicalUpscaledPath
                    );
                    if (!identical || !chapter.IsUpscaled)
                    {
                        string originalForComparison = Path.Combine(
                            library.NotUpscaledLibraryPath,
                            chapter.RelativePath
                        );
                        targetValid = await PagesEqualSafeAsync(
                            originalForComparison,
                            canonicalUpscaledPath
                        );
                    }
                }
                else if (!chapter.IsUpscaled)
                {
                    // The only upscaled file is the canonical target itself; verify it against
                    // the original before marking the chapter upscaled.
                    string originalForComparison = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    targetValid = await PagesEqualSafeAsync(
                        originalForComparison,
                        canonicalUpscaledPath
                    );
                }

                if (chapter.IsUpscaled)
                {
                    if (orphanSourceDiffers)
                    {
                        // In this already-upscaled branch a byte-identical orphan is deleted
                        // through the duplicate protocol below; a differing-byte orphan is deleted
                        // only through the semantic path, which requires confident unique
                        // association, proven distinct path identity, and strong verification of
                        // the preserved canonical target before and after quarantining the source.
                        // Page-name equality alone authorizes a move, never either delete.
                        if (associationConfident && identical && !orphanReservedByJournal)
                        {
                            if (
                                await TryDeleteDuplicateFileGuardedAsync(
                                    orphanUpscaledSource!,
                                    canonicalUpscaledPath,
                                    context,
                                    library,
                                    scanCache,
                                    chapter.Id,
                                    sourceTargetsOwnOriginal: false,
                                    preservedTargetTargetsOwnOriginal: false,
                                    "duplicate upscaled archive cleanup",
                                    cancellationToken
                                )
                            )
                            {
                                logger.LogInformation(
                                    "Deleted stale duplicate upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) because the canonical upscale exists at '{CanonicalPath}' and the files are byte-identical.",
                                    orphanUpscaledSource,
                                    chapter.FileName,
                                    chapter.Id,
                                    canonicalUpscaledPath
                                );
                                changed = true;
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Could not delete stale duplicate upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) while canonical upscale '{CanonicalPath}' exists. Preserving both files.",
                                    orphanUpscaledSource,
                                    chapter.FileName,
                                    chapter.Id,
                                    canonicalUpscaledPath
                                );
                            }
                        }
                        else if (!identical)
                        {
                            PathIdentity orphanIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                                orphanUpscaledSource!,
                                canonicalUpscaledPath
                            );
                            if (
                                associationConfident
                                && uniqueFileNameMatch
                                && orphanIdentity == PathIdentity.Different
                                && !orphanReservedByJournal
                            )
                            {
                                // Differing metadata/zip bytes are historical drift; the canonical
                                // target is accepted only after strong verification, and the
                                // guarded helper verifies it again after quarantining the source.
                                string originalForComparison = Path.Combine(
                                    library.NotUpscaledLibraryPath,
                                    chapter.RelativePath
                                );
                                GuardedArchiveDeleteOutcome outcome =
                                    await TryDeleteSupersededUpscaledSourceGuardedAsync(
                                        orphanUpscaledSource!,
                                        canonicalUpscaledPath,
                                        context,
                                        library,
                                        scanCache,
                                        chapter,
                                        manga,
                                        mangaTitles,
                                        originalForComparison,
                                        "superseded upscaled orphan cleanup",
                                        cancellationToken
                                    );
                                if (outcome.Deleted)
                                {
                                    logger.LogInformation(
                                        "Deleted superseded upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) because canonical target '{CanonicalPath}' passed strong verification (differing metadata/zip bytes no longer block deletion).",
                                        orphanUpscaledSource,
                                        chapter.FileName,
                                        chapter.Id,
                                        canonicalUpscaledPath
                                    );
                                    changed = true;
                                }
                                else
                                {
                                    logger.LogWarning(
                                        "Preserving both upscaled archives for chapter '{FileName}' ({ChapterId}): orphan source '{SourcePath}' differs byte-wise from canonical target '{CanonicalPath}'; {Reason}.",
                                        chapter.FileName,
                                        chapter.Id,
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        outcome.Reason
                                            ?? "the guarded semantic deletion was refused without a reason"
                                    );
                                }
                            }
                            else
                            {
                                string ineligibleReason =
                                    !associationConfident
                                        ? "its series association is not unambiguous"
                                    : !uniqueFileNameMatch ? "the filename match is not unique"
                                    : orphanReservedByJournal
                                        ? "a pending merge/revert journal reserves it"
                                    : $"its path identity could not be proven distinct from the canonical target ({orphanIdentity})";
                                logger.LogWarning(
                                    "Preserving both upscaled archives for chapter '{FileName}' ({ChapterId}): orphan source '{SourcePath}' differs byte-wise from canonical target '{CanonicalPath}' and {IneligibleReason}. Deleting a duplicate requires byte-identical content or a strongly verified canonical target.",
                                    chapter.FileName,
                                    chapter.Id,
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath,
                                    ineligibleReason
                                );
                            }
                        }
                        else if (orphanReservedByJournal)
                        {
                            logger.LogWarning(
                                "Preserving orphaned upscaled source '{SourcePath}' for chapter '{FileName}' ({ChapterId}) because a pending merge/revert journal reserves it or its canonical target '{CanonicalPath}'.",
                                orphanUpscaledSource,
                                chapter.FileName,
                                chapter.Id,
                                canonicalUpscaledPath
                            );
                        }
                        else
                        {
                            logger.LogWarning(
                                "Preserving orphaned upscaled source '{SourcePath}' because its series association is not unambiguous.",
                                orphanUpscaledSource
                            );
                        }
                    }

                    if (group.UpscalerProfileDto != null && chapter.UpscalerProfileId == null)
                    {
                        await ApplyProfileFromDtoWithChapterServiceAsync(
                            chapter,
                            group.UpscalerProfileDto,
                            cancellationToken
                        );
                        if (chapter.UpscalerProfileId != null)
                        {
                            changed = true;
                        }
                    }
                }
                else
                {
                    if (!targetValid)
                    {
                        logger.LogWarning(
                            "Canonical upscaled archive '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive (orphan source: '{SourcePath}'). Preserving files untouched and not adopting the canonical target.",
                            canonicalUpscaledPath,
                            chapter.FileName,
                            chapter.Id,
                            orphanUpscaledSource
                        );
                    }
                    else
                    {
                        if (orphanSourceDiffers)
                        {
                            // Adopting a page-verified canonical target is safe, and this adoption
                            // branch deletes the orphan source only when it is byte-identical to
                            // that target. A differing-byte source is preserved here: adoption
                            // marks the chapter upscaled, so a later existing-upscaled scan can
                            // delete it through the semantic superseded-source path only after
                            // strong verification of the canonical target and a confident unique
                            // association.
                            if (associationConfident && identical && !orphanReservedByJournal)
                            {
                                if (
                                    await TryDeleteDuplicateFileGuardedAsync(
                                        orphanUpscaledSource!,
                                        canonicalUpscaledPath,
                                        context,
                                        library,
                                        scanCache,
                                        chapter.Id,
                                        sourceTargetsOwnOriginal: false,
                                        preservedTargetTargetsOwnOriginal: false,
                                        "duplicate upscaled archive cleanup",
                                        cancellationToken
                                    )
                                )
                                {
                                    logger.LogInformation(
                                        "Deleted stale duplicate upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because the files are byte-identical.",
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        chapter.FileName,
                                        chapter.Id
                                    );
                                    changed = true;
                                }
                                else
                                {
                                    logger.LogWarning(
                                        "Could not delete stale duplicate upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}). Preserving both files.",
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        chapter.FileName,
                                        chapter.Id
                                    );
                                }
                            }
                            else if (!identical)
                            {
                                logger.LogWarning(
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because the files are not byte-identical; this scan only removes byte-identical duplicates, and a later scan may remove this superseded source only after strong verification of the canonical target.",
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath,
                                    chapter.FileName,
                                    chapter.Id
                                );
                            }
                            else if (orphanReservedByJournal)
                            {
                                logger.LogWarning(
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because a pending merge/revert journal reserves it.",
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath,
                                    chapter.FileName,
                                    chapter.Id
                                );
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' because its series association is not unambiguous.",
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath
                                );
                            }
                        }

                        MetadataEnsureResult adoptionMetadata = await EnsureArchiveMetadataAsync(
                            canonicalUpscaledPath,
                            manga.PrimaryTitle,
                            context,
                            library,
                            scanCache,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            cancellationToken
                        );
                        if (!adoptionMetadata.IsSatisfied)
                        {
                            logger.LogWarning(
                                "Could not ensure metadata for canonical upscale '{CanonicalPath}' of chapter '{FileName}' ({ChapterId}): {Reason}. Preserving the archive, leaving IsUpscaled unchanged and reporting the chapter as needing attention.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                adoptionMetadata.Reason
                            );
                            changed = true;
                        }
                        else
                        {
                            if (
                                !string.Equals(
                                    chapter.RelativePath,
                                    canonicalRelative,
                                    StringComparison.Ordinal
                                )
                            )
                            {
                                string oldRelative = chapter.RelativePath;
                                chapter.RelativePath = canonicalRelative;
                                await RelocateUpscaledAfterOriginalPathChangeAsync(
                                    context,
                                    library,
                                    scanCache,
                                    chapter.Id,
                                    oldRelative,
                                    canonicalRelative,
                                    cancellationToken
                                );
                            }

                            chapter.IsUpscaled = true;
                            adoptedUpscaleChapterId = chapter.Id;
                            await ApplyProfileFromDtoWithChapterServiceAsync(
                                chapter,
                                group.UpscalerProfileDto,
                                cancellationToken
                            );
                            logger.LogInformation(
                                "Adopted canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                manga.PrimaryTitle
                            );
                            changed = true;
                        }
                    }
                }
            }
            else if (orphanSourceExists)
            {
                string originalForComparison = Path.Combine(
                    library.NotUpscaledLibraryPath,
                    chapter.RelativePath
                );
                bool sourceVerified = await PagesEqualSafeAsync(
                    originalForComparison,
                    orphanUpscaledSource!
                );
                if (!sourceVerified)
                {
                    logger.LogWarning(
                        "Orphaned upscale '{SourcePath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive '{OriginalPath}'. Leaving it untouched at its current path and leaving IsUpscaled unchanged.",
                        orphanUpscaledSource,
                        chapter.FileName,
                        chapter.Id,
                        originalForComparison
                    );
                }
                else
                {
                    bool moved = false;
                    if (
                        !ArchiveFileSafety.MayReferToSamePath(
                            orphanUpscaledSource!,
                            canonicalUpscaledPath
                        )
                    )
                    {
                        moved = await MoveUpscaledFileIntoLibraryAsync(
                            context,
                            library,
                            scanCache,
                            chapter.Id,
                            orphanUpscaledSource!,
                            canonicalRelative,
                            canonicalUpscaledPath,
                            cancellationToken
                        );
                        if (moved)
                        {
                            logger.LogInformation(
                                "Moved orphaned upscale '{SourcePath}' to canonical path '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}).",
                                orphanUpscaledSource,
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id
                            );
                            changed = true;
                        }
                        else
                        {
                            logger.LogWarning(
                                "Failed to move orphaned upscale '{SourcePath}' to canonical path '{CanonicalPath}'. Leaving it untouched.",
                                orphanUpscaledSource,
                                canonicalUpscaledPath
                            );
                        }
                    }

                    if (moved || File.Exists(canonicalUpscaledPath))
                    {
                        MetadataEnsureResult movedMetadata = await EnsureArchiveMetadataAsync(
                            canonicalUpscaledPath,
                            manga.PrimaryTitle,
                            context,
                            library,
                            scanCache,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            cancellationToken
                        );
                        if (!movedMetadata.IsSatisfied)
                        {
                            logger.LogWarning(
                                "Could not ensure metadata for moved upscale '{CanonicalPath}' of chapter '{FileName}' ({ChapterId}): {Reason}. Preserving the archive, leaving IsUpscaled unchanged and reporting the chapter as needing attention.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                movedMetadata.Reason
                            );
                            changed = true;
                        }
                        else
                        {
                            if (
                                !string.Equals(
                                    chapter.RelativePath,
                                    canonicalRelative,
                                    StringComparison.Ordinal
                                )
                            )
                            {
                                string oldRelative = chapter.RelativePath;
                                chapter.RelativePath = canonicalRelative;
                                await RelocateUpscaledAfterOriginalPathChangeAsync(
                                    context,
                                    library,
                                    scanCache,
                                    chapter.Id,
                                    oldRelative,
                                    canonicalRelative,
                                    cancellationToken
                                );
                            }

                            chapter.IsUpscaled = true;
                            adoptedUpscaleChapterId = chapter.Id;
                            await ApplyProfileFromDtoWithChapterServiceAsync(
                                chapter,
                                group.UpscalerProfileDto,
                                cancellationToken
                            );
                            logger.LogInformation(
                                "Adopted moved upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id,
                                manga.PrimaryTitle
                            );
                            changed = true;
                        }
                    }
                }
            }
        }

        if (changed)
        {
            (
                OriginalArchiveIndex? rowIndex,
                LibraryScanCache.LibraryMutationCommitEpoch? rowEpoch
            ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
            if (rowIndex is null || rowEpoch is null)
            {
                logger.LogWarning(
                    "Preserving chapter {chapterFileName} ({chapterId}) row changes because a fresh complete original archive index under the library mutation gate is unavailable.",
                    chapter.FileName,
                    chapter.Id
                );
                return changed;
            }

            ActivateMutationBatchContext(rowEpoch);
            try
            {
                int changedChapterId = chapter.Id;
                int changedMangaId =
                    chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
                rowEpoch.Batch.MarkMutationStarting();
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch
                {
                    InvalidateSharedOriginalIndex(library, scanCache);
                    rowEpoch.Poison();
                    throw;
                }

                // The adopted chapter's row is durable now: sync its marker into per-page rows
                // (best effort; the archive and marker are the source of truth).
                if (adoptedUpscaleChapterId > 0)
                {
                    await TrySyncChapterUpscaleRowsAsync(
                        adoptedUpscaleChapterId,
                        chapter.UpscaledFullPath,
                        cancellationToken
                    );
                }

                await PublishChapterOriginalIndexUpdateAsync(
                    context,
                    library,
                    scanCache,
                    changedChapterId,
                    changedMangaId,
                    chapter.RelativePath,
                    chapter.FileName,
                    cancellationToken
                );
            }
            finally
            {
                await DisposeTransientEpochAsync(rowEpoch);
            }
        }

        return changed;
    }

    private static string? GetOrphanUpscaledSourcePath(Library library, ChapterGroup group)
    {
        if (group.UpscaledChapter == null)
        {
            return null;
        }

        if (group.SourcePath != null)
        {
            // A file detected as upscaled inside the not-upscaled root (upscaler.json or a
            // "_upscaled" path segment) lives at its actual physical location. Returning a guessed
            // upscaled-root path would hide that it is an original-root file from callers that
            // must protect existing chapter originals.
            bool sourceUnderNotUpscaledRoot = false;
            if (!string.IsNullOrEmpty(library.NotUpscaledLibraryPath))
            {
                try
                {
                    sourceUnderNotUpscaledRoot = ArchiveFileSafety.IsSameOrUnderDirectory(
                        group.SourcePath,
                        library.NotUpscaledLibraryPath
                    );
                }
                catch
                {
                    sourceUnderNotUpscaledRoot = false;
                }
            }

            if (group.RequiresFileMovement || sourceUnderNotUpscaledRoot)
            {
                return group.SourcePath;
            }
        }

        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return group.SourcePath;
        }

        return Path.Combine(library.UpscaledLibraryPath, group.UpscaledChapter.RelativePath);
    }

    private async Task ApplyProfileFromDtoWithChapterServiceAsync(
        Chapter chapter,
        UpscalerProfileJsonDto? dto,
        CancellationToken cancellationToken
    )
    {
        if (dto == null)
        {
            return;
        }

        try
        {
            var upscalerProfile = await chapterProcessingService.FindOrCreateUpscalerProfileAsync(
                dto,
                cancellationToken
            );
            if (upscalerProfile != null)
            {
                chapter.UpscalerProfileId = upscalerProfile.Id;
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
                "Could not resolve upscaler profile '{ProfileName}' for chapter {chapterFileName} ({chapterId}).",
                dto.Name,
                chapter.FileName,
                chapter.Id
            );
        }
    }

    /// <summary>
    /// Groups found chapters by their canonical path, combining original and upscaled variants.
    /// Known healthy groups whose persisted snapshot already matches the found files skip archive
    /// detection/upscaler.json reads; all other groups use the existing detection logic.
    /// </summary>
    private async Task<List<ChapterGroup>> GroupChaptersByCanonicalPath(
        List<(FoundChapter Chapter, bool IsFromUpscaledPath)> allFoundChapters,
        Library library,
        OrphanScanSnapshot snapshot,
        CancellationToken cancellationToken
    )
    {
        var groupedEntries = new Dictionary<
            string,
            List<(FoundChapter Chapter, bool IsFromUpscaledPath)>
        >(StringComparer.Ordinal);
        var canonicalOrder = new List<string>();
        foreach (var found in allFoundChapters)
        {
            string canonicalPath = ChapterProcessingService.GetCanonicalPath(
                found.Chapter.RelativePath
            );
            if (!groupedEntries.TryGetValue(canonicalPath, out var entries))
            {
                entries = [];
                groupedEntries.Add(canonicalPath, entries);
                canonicalOrder.Add(canonicalPath);
            }

            entries.Add(found);
        }

        var groups = new List<ChapterGroup>(canonicalOrder.Count);
        foreach (string canonicalPath in canonicalOrder)
        {
            List<(FoundChapter Chapter, bool IsFromUpscaledPath)> entries = groupedEntries[
                canonicalPath
            ];
            var group = new ChapterGroup { CanonicalRelativePath = canonicalPath };
            ChapterSnapshot? knownSnapshot = snapshot.FindSingleExactChapter(canonicalPath);
            ChapterSnapshot? configuredSnapshot = null;
            if (
                TryConfigureKnownHealthyGroup(
                    group,
                    entries,
                    canonicalPath,
                    knownSnapshot,
                    out configuredSnapshot
                )
            )
            {
                if (
                    group.UpscaledChapter != null
                    && configuredSnapshot is { UpscalerProfileId: null }
                )
                {
                    // Intentional behavior change: a known healthy upscaled group whose row has no
                    // stored upscaler profile does not open the archive eagerly here for profile
                    // detection (`DetectUpscaledFileAsync` / `upscaler.json` probing). Profile
                    // detection is deferred until the slow path actually runs; archive enumeration
                    // and ComicInfo reads still happen in `FindAllChaptersAt` and metadata
                    // handling, so a healthy scan is not completely free of archive reads.
                    group.DeferUpscalerProfileDetection = true;
                }

                groups.Add(group);
                continue;
            }

            foreach (var (chapter, isFromUpscaledPath) in entries)
            {
                if (isFromUpscaledPath)
                {
                    group.UpscaledChapter = chapter;
                    // Try to extract upscaler profile from the upscaled file
                    string fullPath = Path.Combine(
                        library.UpscaledLibraryPath!,
                        chapter.RelativePath
                    );
                    var (_, upscalerProfile) =
                        await chapterProcessingService.DetectUpscaledFileAsync(
                            fullPath,
                            chapter.RelativePath,
                            cancellationToken
                        );
                    group.UpscalerProfileDto = upscalerProfile;
                }
                else
                {
                    // Use shared service to detect if this file is upscaled
                    string fullPath = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    var (isUpscaled, upscalerProfile) =
                        await chapterProcessingService.DetectUpscaledFileAsync(
                            fullPath,
                            chapter.RelativePath,
                            cancellationToken
                        );

                    if (isUpscaled)
                    {
                        // This is an upscaled file - it should be moved to upscaled folder if upscaler.json was found
                        group.UpscaledChapter = chapter;
                        group.UpscalerProfileDto = upscalerProfile;
                        group.RequiresFileMovement = upscalerProfile != null; // Only move files with upscaler.json
                        group.SourcePath = fullPath;
                    }
                    else
                    {
                        group.OriginalChapter = chapter;
                    }
                }
            }

            groups.Add(group);
        }

        return groups;
    }

    private static bool TryConfigureKnownHealthyGroup(
        ChapterGroup group,
        List<(FoundChapter Chapter, bool IsFromUpscaledPath)> entries,
        string canonicalPath,
        ChapterSnapshot? snapshot,
        out ChapterSnapshot? configuredSnapshot
    )
    {
        configuredSnapshot = null;
        if (snapshot is null || entries.Count == 0 || entries.Count > 2)
        {
            return false;
        }

        FoundChapter? originalChapter = null;
        FoundChapter? upscaledChapter = null;
        foreach (var (chapter, isFromUpscaledPath) in entries)
        {
            if (
                !string.Equals(chapter.RelativePath, canonicalPath, StringComparison.Ordinal)
                || !string.Equals(chapter.FileName, snapshot.FileName, StringComparison.Ordinal)
            )
            {
                return false;
            }

            if (isFromUpscaledPath)
            {
                if (upscaledChapter is not null)
                {
                    return false;
                }

                upscaledChapter = chapter;
            }
            else
            {
                if (originalChapter is not null)
                {
                    return false;
                }

                originalChapter = chapter;
            }
        }

        if (originalChapter is null && upscaledChapter is null)
        {
            return false;
        }

        if (upscaledChapter is null)
        {
            if (snapshot.IsUpscaled)
            {
                return false;
            }

            group.OriginalChapter = originalChapter;
            configuredSnapshot = snapshot;
            return true;
        }

        if (originalChapter is null)
        {
            // Upscaled-only is not a known healthy existing-chapter shape; fall back to old
            // detection/slow-path behavior.
            return false;
        }

        if (!snapshot.IsUpscaled)
        {
            return false;
        }

        group.OriginalChapter = originalChapter;
        group.UpscaledChapter = upscaledChapter;
        configuredSnapshot = snapshot;
        return true;
    }

    /// <summary>
    /// Gets the canonical path by removing _upscaled folder components.
    /// </summary>
    private static string GetCanonicalPath(string relativePath)
    {
        return ChapterProcessingService.GetCanonicalPath(relativePath);
    }

    /// <summary>
    /// Creates a chapter entity for an orphaned chapter group, handling both original and upscaled variants.
    /// Moves files to correct locations, fixes metadata, and handles duplicate detection.
    /// </summary>
    private async Task<OrphanChapterCreationOutcome> CreateChapterEntityForOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Manga manga,
        LibraryScanCache? scanCache,
        OrphanScanSnapshot? snapshot,
        CancellationToken cancellationToken
    )
    {
        Chapter? addedChapter = null;
        try
        {
            if (group.OriginalChapter == null)
            {
                logger.LogWarning(
                    "Skipping upscaled-only orphan group '{CanonicalPath}': no original file to associate.",
                    group.CanonicalRelativePath
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            string notRoot = library.NotUpscaledLibraryPath;
            string? upscaledRoot = library.UpscaledLibraryPath;
            FoundChapter originalChapter = group.OriginalChapter;
            string canonicalRelative = ChapterArchivePath.Relative(
                manga.PrimaryTitle,
                originalChapter.FileName
            );
            string sourceOriginalPath = Path.Combine(notRoot, originalChapter.RelativePath);
            string targetOriginalPath = Path.Combine(notRoot, canonicalRelative);

            if (
                await IsExistingChapterOriginalPathAsync(
                    context,
                    library,
                    manga,
                    null,
                    sourceOriginalPath,
                    cancellationToken,
                    scanCache
                )
            )
            {
                logger.LogWarning(
                    "Orphaned original '{SourcePath}' is an existing chapter's original path. Leaving it untouched and skipping chapter creation.",
                    originalChapter.RelativePath
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            if (
                await IsExistingChapterOriginalPathAsync(
                    context,
                    library,
                    manga,
                    null,
                    targetOriginalPath,
                    cancellationToken,
                    scanCache
                )
            )
            {
                logger.LogWarning(
                    "Orphaned original canonical target '{TargetPath}' is an existing chapter's original path. Leaving it untouched and skipping chapter creation.",
                    canonicalRelative
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            async Task<bool> EnsureOriginalMetadataAsync(string archivePath)
            {
                MetadataEnsureResult result = await EnsureArchiveMetadataAsync(
                    archivePath,
                    manga.PrimaryTitle,
                    context,
                    library,
                    scanCache,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    cancellationToken
                );
                if (!result.IsSatisfied)
                {
                    logger.LogWarning(
                        "Could not ensure metadata for orphaned original '{TargetPath}' during chapter creation: {Reason}. Preserving the archive and its files and skipping chapter creation.",
                        archivePath,
                        result.Reason
                    );
                    return false;
                }

                return true;
            }

            async Task<bool> EnsureUpscaledMetadataAsync(string archivePath)
            {
                MetadataEnsureResult result = await EnsureArchiveMetadataAsync(
                    archivePath,
                    manga.PrimaryTitle,
                    context,
                    library,
                    scanCache,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    cancellationToken
                );
                if (!result.IsSatisfied)
                {
                    logger.LogWarning(
                        "Could not ensure metadata for orphaned upscaled archive '{TargetPath}' during chapter creation: {Reason}. Preserving the archive and its files and skipping chapter creation.",
                        archivePath,
                        result.Reason
                    );
                    return false;
                }

                return true;
            }

            if (!ArchiveFileSafety.MayReferToSamePath(sourceOriginalPath, targetOriginalPath))
            {
                if (File.Exists(targetOriginalPath))
                {
                    if (
                        File.Exists(sourceOriginalPath)
                        && !LibraryIntegrityFileOperations.FilesAreByteIdentical(
                            sourceOriginalPath,
                            targetOriginalPath
                        )
                    )
                    {
                        logger.LogWarning(
                            "Cannot create chapter entity for orphaned original '{SourcePath}': canonical path '{TargetPath}' already exists with different content. Preserving both files and skipping.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                        return OrphanChapterCreationOutcome.Refused;
                    }

                    if (File.Exists(sourceOriginalPath))
                    {
                        logger.LogInformation(
                            "Orphaned original '{SourcePath}' is byte-identical to existing canonical archive '{TargetPath}'. Creating chapter pointing at the canonical archive and leaving the source untouched.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                    }
                }
                else
                {
                    if (!File.Exists(sourceOriginalPath))
                    {
                        logger.LogWarning(
                            "Orphaned original file '{FileName}' at '{SourcePath}' does not exist. Skipping chapter creation.",
                            originalChapter.FileName,
                            sourceOriginalPath
                        );
                        return OrphanChapterCreationOutcome.Refused;
                    }

                    if (
                        !await TryMoveArchiveSameRootAsync(
                            sourceOriginalPath,
                            targetOriginalPath,
                            notRoot,
                            context,
                            library,
                            scanCache,
                            ownerChapterId: 0,
                            sourceTargetsOwnOriginal: false,
                            targetTargetsOwnOriginal: false,
                            sourceUsesOwnOrDistinctCandidateGuard: false,
                            "orphaned original chapter relocation",
                            cancellationToken
                        )
                    )
                    {
                        logger.LogWarning(
                            "Failed to move orphaned original '{SourcePath}' to canonical path '{TargetPath}'. Skipping chapter creation.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                        return OrphanChapterCreationOutcome.Refused;
                    }

                    logger.LogInformation(
                        "Moved orphaned original file '{FileName}' to correct location '{TargetPath}'.",
                        originalChapter.FileName,
                        canonicalRelative
                    );
                }
            }
            else if (!File.Exists(targetOriginalPath))
            {
                logger.LogWarning(
                    "Orphaned original file '{FileName}' at '{SourcePath}' does not exist. Skipping chapter creation.",
                    originalChapter.FileName,
                    targetOriginalPath
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            if (!await EnsureOriginalMetadataAsync(targetOriginalPath))
            {
                return OrphanChapterCreationOutcome.Refused;
            }

            bool hasUpscaled = false;
            string? finalUpscaledPath = null;
            if (group.UpscaledChapter != null)
            {
                if (string.IsNullOrEmpty(upscaledRoot))
                {
                    hasUpscaled = false;
                    logger.LogWarning(
                        "Skipping upscaled archive for orphaned chapter '{FileName}' during creation because the library has no upscaled library path configured.",
                        originalChapter.FileName
                    );
                }
                else
                {
                    string? sourceUpscaled = GetOrphanUpscaledSourcePath(library, group);
                    if (
                        sourceUpscaled != null
                        && (
                            ArchiveFileSafety.MayReferToSamePath(sourceUpscaled, targetOriginalPath)
                            || ArchiveFileSafety.MayReferToSamePath(
                                sourceUpscaled,
                                sourceOriginalPath
                            )
                            || await IsExistingChapterOriginalPathAsync(
                                context,
                                library,
                                manga,
                                null,
                                sourceUpscaled,
                                cancellationToken,
                                scanCache
                            )
                        )
                    )
                    {
                        logger.LogWarning(
                            "Archive '{SourcePath}' detected as upscaled for orphaned chapter '{FileName}' is an existing chapter original path; treating conservatively as the original and preserving it.",
                            sourceUpscaled,
                            originalChapter.FileName
                        );
                        sourceUpscaled = null;
                    }

                    string targetUpscaled = Path.Combine(upscaledRoot, canonicalRelative);
                    finalUpscaledPath = targetUpscaled;
                    bool targetExists = File.Exists(targetUpscaled);
                    bool sourceExists = sourceUpscaled != null && File.Exists(sourceUpscaled);

                    if (
                        sourceUpscaled != null
                        && ArchiveFileSafety.MayReferToSamePath(sourceUpscaled, targetUpscaled)
                    )
                    {
                        if (!targetExists)
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Expected upscaled archive '{TargetPath}' for orphaned chapter is missing.",
                                canonicalRelative
                            );
                        }
                        else
                        {
                            bool verified = await PagesEqualSafeAsync(
                                targetOriginalPath,
                                targetUpscaled
                            );
                            hasUpscaled = verified;
                            if (!verified)
                            {
                                logger.LogWarning(
                                    "Canonical upscaled archive '{TargetPath}' for orphaned chapter could not be verified against the original archive. Preserving it untouched and creating the chapter as not upscaled.",
                                    canonicalRelative
                                );
                            }
                        }
                    }
                    else if (targetExists)
                    {
                        bool sameContent =
                            sourceExists
                            && LibraryIntegrityFileOperations.FilesAreByteIdentical(
                                sourceUpscaled!,
                                targetUpscaled
                            );
                        bool targetValid = await PagesEqualSafeAsync(
                            targetOriginalPath,
                            targetUpscaled
                        );

                        if (targetValid)
                        {
                            hasUpscaled = true;
                            if (sourceExists)
                            {
                                logger.LogInformation(
                                    sameContent
                                        ? "Upscaled source '{SourcePath}' is byte-identical to existing canonical archive '{TargetPath}' and the target is verified. Leaving the source untouched."
                                        : "Upscaled source '{SourcePath}' is preserved while adopting verified canonical archive '{TargetPath}'.",
                                    sourceUpscaled,
                                    canonicalRelative
                                );
                            }
                        }
                        else
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Existing canonical upscaled archive '{TargetPath}' could not be verified against the original (source '{SourcePath}'). Preserving all files and creating the chapter as not upscaled.",
                                canonicalRelative,
                                sourceUpscaled
                            );
                        }
                    }
                    else if (sourceExists)
                    {
                        bool sourceVerified = await PagesEqualSafeAsync(
                            targetOriginalPath,
                            sourceUpscaled!
                        );
                        if (!sourceVerified)
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Orphaned upscaled file '{SourcePath}' for chapter '{FileName}' could not be verified against the original archive. Leaving it untouched at its current path and creating the chapter as not upscaled.",
                                sourceUpscaled,
                                originalChapter.FileName
                            );
                        }
                        else if (
                            await MoveUpscaledFileIntoLibraryAsync(
                                context,
                                library,
                                scanCache,
                                ownerChapterId: 0,
                                sourceUpscaled!,
                                canonicalRelative,
                                targetUpscaled,
                                cancellationToken
                            )
                        )
                        {
                            logger.LogInformation(
                                "Moved orphaned upscaled file '{FileName}' to canonical location '{TargetPath}'.",
                                group.UpscaledChapter.FileName,
                                canonicalRelative
                            );
                            hasUpscaled = true;
                        }
                        else
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Failed to move orphaned upscaled file '{SourcePath}' to canonical path '{TargetPath}'. Preserving the source untouched and creating the chapter as not upscaled.",
                                sourceUpscaled,
                                canonicalRelative
                            );
                        }
                    }
                    else
                    {
                        hasUpscaled = false;
                        logger.LogWarning(
                            "Both source upscaled archive '{SourcePath}' and canonical target '{TargetPath}' are missing for orphaned chapter '{FileName}'. Creating the chapter as not upscaled.",
                            sourceUpscaled,
                            canonicalRelative,
                            originalChapter.FileName
                        );
                    }
                }
            }

            if (
                hasUpscaled
                && finalUpscaledPath != null
                && !await EnsureUpscaledMetadataAsync(finalUpscaledPath)
            )
            {
                return OrphanChapterCreationOutcome.Refused;
            }

            var chapter = new Chapter
            {
                MangaId = manga.Id,
                Manga = manga,
                FileName = originalChapter.FileName,
                RelativePath = canonicalRelative,
                IsUpscaled = hasUpscaled,
            };

            await ApplyProfileFromDtoWithChapterServiceAsync(
                chapter,
                group.UpscalerProfileDto,
                cancellationToken
            );

            (
                OriginalArchiveIndex? createIndex,
                LibraryScanCache.LibraryMutationCommitEpoch? createEpoch
            ) = await EnsureMutationEpochAsync(context, library, scanCache, cancellationToken);
            if (createIndex is null || createEpoch is null)
            {
                logger.LogWarning(
                    "Preserving orphaned chapter files '{FileName}' ({SeriesTitle}) without creating a chapter row because a fresh complete original archive index under the library mutation gate is unavailable.",
                    originalChapter.FileName,
                    manga.PrimaryTitle
                );
                return OrphanChapterCreationOutcome.Refused;
            }

            ActivateMutationBatchContext(createEpoch);
            try
            {
                context.Chapters.Add(chapter);
                addedChapter = chapter;
                createEpoch.Batch.MarkMutationStarting();
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch
                {
                    InvalidateSharedOriginalIndex(library, scanCache);
                    createEpoch.Poison();
                    throw;
                }

                // The new chapter row is durable now: when it was created as upscaled, sync its
                // archive marker into per-page rows (best effort).
                if (hasUpscaled && finalUpscaledPath != null)
                {
                    await TrySyncChapterUpscaleRowsAsync(
                        chapter.Id,
                        finalUpscaledPath,
                        cancellationToken
                    );
                }

                // Best-effort ChapterPage hash indexing for the newly adopted original archive.
                if (pageIndexingService is not null)
                {
                    string adoptedOriginalPath = ChapterArchivePath.In(
                        chapter,
                        library.NotUpscaledLibraryPath
                    );
                    await pageIndexingService.IndexChapterAsync(
                        chapter.Id,
                        adoptedOriginalPath,
                        cancellationToken
                    );
                }

                await PublishChapterOriginalIndexUpdateAsync(
                    context,
                    library,
                    scanCache,
                    chapter.Id,
                    chapter.MangaId != 0 ? chapter.MangaId : manga.Id,
                    chapter.RelativePath,
                    chapter.FileName,
                    cancellationToken
                );
                snapshot?.Upsert(ToChapterSnapshot(chapter));
            }
            finally
            {
                await DisposeTransientEpochAsync(createEpoch);
            }

            string variants =
                group.OriginalChapter != null && group.UpscaledChapter != null
                    ? "original and upscaled"
                : group.OriginalChapter != null ? "original only"
                : "upscaled only";

            logger.LogInformation(
                "Created chapter entity for orphaned files ({Variants}) '{FileName}' in series '{SeriesTitle}' (Library: '{LibraryName}')",
                variants,
                chapter.FileName,
                manga.PrimaryTitle,
                library.Name
            );

            return OrphanChapterCreationOutcome.Created;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DetachAddedChapterBestEffort(context, addedChapter);
            throw;
        }
        catch (Exception ex)
        {
            DetachAddedChapterBestEffort(context, addedChapter);

            logger.LogError(
                ex,
                "Failed to create chapter entity for orphaned chapter group with canonical path '{CanonicalPath}'",
                group.CanonicalRelativePath
            );
            return OrphanChapterCreationOutcome.DbMutationUncertain;
        }
    }

    private async Task<bool> HandleUpscaledOnlyOrphanAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Manga? associatedManga,
        Manga? targetManga,
        OrphanScanSnapshot snapshot,
        LibraryScanCache? scanCache,
        OrphanJournalIndex? journalIndex,
        bool originalScanComplete,
        CancellationToken cancellationToken
    )
    {
        FoundChapter upscaled = group.UpscaledChapter!;
        string seriesTitle = associatedManga?.PrimaryTitle
            ?? (
                string.IsNullOrWhiteSpace(upscaled.Metadata.Series)
                    ? "(unknown)"
                    : upscaled.Metadata.Series
            );

        // Upscaled files discovered inside NotUpscaledLibraryPath set group.SourcePath. Never
        // auto-delete those as orphans: they may be the only copy or misclassified as upscaled.
        if (group.SourcePath is not null)
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') inside the not-upscaled library root without a matching original file or chapter row. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                group.SourcePath,
                seriesTitle,
                library.Name
            );
            return false;
        }

        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file, but the upscaled library root is not configured. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                seriesTitle,
                library.Name
            );
            return false;
        }

        string upscaledPath = Path.Combine(library.UpscaledLibraryPath, upscaled.RelativePath);

        if (upscaled.StorageType != ChapterStorageType.Cbz)
        {
            logger.LogWarning(
                "Found non-CBZ upscaled orphan '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name
            );
            return false;
        }

        // Only full-library scans with an unambiguously associated manga may auto-delete. Unknown
        // series or single-manga scoped scans fail closed so drifted/unmatched files are never lost.
        if (targetManga is not null || associatedManga is null)
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file ({Reason}). Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name,
                targetManga is not null ? "scoped manga scan" : "series could not be associated"
            );
            return false;
        }

        if (!originalScanComplete)
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file, but the not-upscaled root scan did not complete cleanly. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name
            );
            return false;
        }

        if (
            !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                upscaledPath,
                library.UpscaledLibraryPath
            )
        )
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file, but it does not resolve strictly inside the upscaled library root. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name
            );
            return false;
        }

        string[] candidatePaths =
        [
            upscaledPath,
            Path.Combine(library.UpscaledLibraryPath, group.CanonicalRelativePath),
        ];
        if (
            journalIndex is null
            || journalIndex.HasUnreadableJournal
            || journalIndex.MatchesCandidatePaths(candidatePaths)
        )
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file, but journal state is unavailable, unreadable, or references this path. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name
            );
            return false;
        }

        if (IsLikelyMergeOutputOrphan(library, group, associatedManga, snapshot, journalIndex))
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') that appears to be a merged chapter output awaiting merge/revert recovery. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name
            );
            return false;
        }

        string? initialRefusal = await CheckUpscaledOrphanDeletionRefusalAsync(
            library,
            associatedManga,
            upscaled,
            group.CanonicalRelativePath,
            upscaledPath,
            cancellationToken
        );
        if (initialRefusal is not null)
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file, but {Reason}. Leaving it untouched.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name,
                initialRefusal
            );
            return false;
        }

        bool deleted = await TryDeleteArchiveGuardedAsync(
            upscaledPath,
            library.UpscaledLibraryPath,
            context,
            library,
            scanCache,
            ownerChapterId: 0,
            operationTargetsOwnOriginal: false,
            operation: "upscaled orphan cleanup",
            cancellationToken,
            preDeleteRefusalCheckAsync: ct =>
                CheckUpscaledOrphanDeletionRefusalAsync(
                    library,
                    associatedManga,
                    upscaled,
                    group.CanonicalRelativePath,
                    upscaledPath,
                    ct
                )
        );

        if (deleted)
        {
            logger.LogInformation(
                "Deleted upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') because no matching original file or chapter row exists.",
                upscaled.FileName,
                upscaled.RelativePath,
                group.CanonicalRelativePath,
                upscaledPath,
                seriesTitle,
                library.Name
            );
            return true;
        }

        logger.LogWarning(
            "Found upscaled orphan file '{FileName}' at '{RelativePath}' (canonical '{CanonicalPath}', full path '{FullPath}', series '{SeriesTitle}', library '{LibraryName}') without a matching original file, and guarded cleanup refused or failed to delete it. Leaving it untouched.",
            upscaled.FileName,
            upscaled.RelativePath,
            group.CanonicalRelativePath,
            upscaledPath,
            seriesTitle,
            library.Name
        );
        return false;
    }

    /// <summary>
    /// Verifies directly against disk and a fresh database snapshot that no matching original
    /// archive (including folder-backed, differently-cased, or Unicode-equivalent entries) and no
    /// active <see cref="Chapter" /> row owns <paramref name="upscaledPath" />. Returns a refusal
    /// reason string when deletion must be skipped, or <c>null</c> when safe to delete.
    /// </summary>
    private async Task<string?> CheckUpscaledOrphanDeletionRefusalAsync(
        Library library,
        Manga associatedManga,
        FoundChapter upscaled,
        string canonicalRelativePath,
        string upscaledPath,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
            || !Directory.Exists(library.NotUpscaledLibraryPath)
        )
        {
            return "the not-upscaled library root is missing or inaccessible";
        }

        if (
            OriginalMayExistOnDisk(
                library.NotUpscaledLibraryPath,
                upscaled.RelativePath,
                canonicalRelativePath,
                upscaled.FileName,
                associatedManga.PrimaryTitle
            )
        )
        {
            return "a matching original file/folder may exist on disk (or its directory could not be enumerated)";
        }

        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return "the upscaled library root is not configured";
        }

        // Fresh DB query so chapters ingested, renamed, or rebound after OrphanScanSnapshot was
        // loaded (or concurrent with the library mutation gate) are never treated as orphans.
        await using ApplicationDbContext freshContext = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );
        var chapterRows = await freshContext
            .Chapters.AsNoTracking()
            .Where(c => c.Manga.LibraryId == library.Id)
            .Select(c => new
            {
                c.Id,
                c.MangaId,
                c.RelativePath,
                c.FileName,
            })
            .ToListAsync(cancellationToken);

        string normalizedUpscaledRel = NormalizeOrphanCompareKey(upscaled.RelativePath);
        string normalizedCanonicalRel = NormalizeOrphanCompareKey(canonicalRelativePath);
        string normalizedFileName = NormalizeOrphanCompareKey(upscaled.FileName);

        foreach (var row in chapterRows)
        {
            string rowRelNorm = NormalizeOrphanCompareKey(row.RelativePath);
            string rowFileNorm = NormalizeOrphanCompareKey(row.FileName);
            if (
                rowRelNorm == normalizedUpscaledRel
                || rowRelNorm == normalizedCanonicalRel
                || (row.MangaId == associatedManga.Id && rowFileNorm == normalizedFileName)
            )
            {
                return $"chapter row {row.Id} ('{row.RelativePath}') matches this upscaled path";
            }

            string rowUpscaledFullPath = ChapterArchivePath.In(
                library.UpscaledLibraryPath,
                row.RelativePath
            );
            if (ArchiveFileSafety.MayReferToSamePath(rowUpscaledFullPath, upscaledPath))
            {
                return $"chapter row {row.Id} ('{row.RelativePath}') may alias this upscaled path";
            }
        }

        return null;
    }

    private static bool OriginalMayExistOnDisk(
        string notUpscaledRoot,
        string upscaledRelativePath,
        string canonicalRelativePath,
        string fileName,
        string seriesTitle
    )
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        foreach (string rel in new[] { upscaledRelativePath, canonicalRelativePath })
        {
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }

            string full = Path.Combine(notUpscaledRoot, rel);
            if (File.Exists(full) || Directory.Exists(full))
            {
                return true;
            }

            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
            {
                string folderCandidate = Path.Combine(dir, stem);
                if (File.Exists(folderCandidate) || Directory.Exists(folderCandidate))
                {
                    return true;
                }
            }
        }

        string normFileName = NormalizeOrphanCompareKey(fileName);
        string normStem = NormalizeOrphanCompareKey(stem);
        var candidateDirs = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );

        foreach (string rel in new[] { upscaledRelativePath, canonicalRelativePath })
        {
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }

            string? relDir = Path.GetDirectoryName(rel);
            candidateDirs.Add(
                string.IsNullOrEmpty(relDir)
                    ? notUpscaledRoot
                    : Path.Combine(notUpscaledRoot, relDir)
            );
        }

        if (!string.IsNullOrWhiteSpace(seriesTitle))
        {
            candidateDirs.Add(Path.Combine(notUpscaledRoot, seriesTitle));
        }

        foreach (string dir in candidateDirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    string name = Path.GetFileName(entry);
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }

                    string normName = NormalizeOrphanCompareKey(name);
                    string normEntryStem = NormalizeOrphanCompareKey(
                        Path.GetFileNameWithoutExtension(name)
                    );
                    if (
                        normName == normFileName
                        || normName == normStem
                        || (!string.IsNullOrEmpty(normStem) && normEntryStem == normStem)
                    )
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fail closed when the matching original directory cannot be enumerated.
                return true;
            }
        }

        return false;
    }

    private static string NormalizeOrphanCompareKey(string value) =>
        value
            .Replace('\\', '/')
            .Trim('/')
            .Normalize(System.Text.NormalizationForm.FormC)
            .ToUpperInvariant();

    private enum OrphanChapterCreationOutcome
    {
        Created,
        Refused,
        DbMutationUncertain,
    }

    private sealed record SlowPathLookupCheck(bool StaleOrAmbiguous, bool UniqueFileNameMatch);

    /// <summary>
    /// Represents a group of chapter files (original and/or upscaled variants) that belong to the same logical chapter.
    /// </summary>
    internal class ChapterGroup
    {
        public required string CanonicalRelativePath { get; set; }
        public FoundChapter? OriginalChapter { get; set; }
        public FoundChapter? UpscaledChapter { get; set; }
        public UpscalerProfileJsonDto? UpscalerProfileDto { get; set; }
        public bool DeferUpscalerProfileDetection { get; set; }
        public bool RequiresFileMovement { get; set; }
        public string? SourcePath { get; set; }
    }
}
