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
    /// <returns>True if any orphaned files were found and entities were created</returns>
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

        LibraryScanCache orphanScanCache = scanCache
            ?? new LibraryScanCache { Counters = _counters };
        orphanScanCache.Counters ??= _counters;
        bool ownsOrphanScanCache = scanCache is null;
        try
        {
            SurfacePreservedSafetyArtifactsInLibraryRoots(
                library,
                targetManga is null
                    ? "orphan scan"
                    : $"orphan scan of '{targetManga.PrimaryTitle}'",
                cancellationToken,
                orphanScanCache
            );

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

            bool anyChanges = false;

            await using ApplicationDbContext orphanContext =
                await dbContextFactory.CreateDbContextAsync(cancellationToken);

            // Collect all found chapters from both upscaled and non-upscaled paths
            var allFoundChapters = new List<(FoundChapter Chapter, bool IsFromUpscaledPath)>();

            // Check NotUpscaled library path
            if (Directory.Exists(library.NotUpscaledLibraryPath))
            {
                foreach (
                    FoundChapter foundChapter in await FindFoundChaptersSafeAsync(
                        library.NotUpscaledLibraryPath,
                        library,
                        cancellationToken
                    )
                )
                {
                    allFoundChapters.Add((foundChapter, false));
                }
            }

            // Check Upscaled library path if it exists
            if (
                !string.IsNullOrEmpty(library.UpscaledLibraryPath)
                && Directory.Exists(library.UpscaledLibraryPath)
            )
            {
                foreach (
                    FoundChapter foundChapter in await FindFoundChaptersSafeAsync(
                        library.UpscaledLibraryPath,
                        library,
                        cancellationToken
                    )
                )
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
                            orphanScanCache
                        ) || anyChanges;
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

    private sealed record ChapterSnapshot(
        int Id,
        int MangaId,
        string RelativePath,
        string FileName,
        bool IsUpscaled,
        int? UpscalerProfileId
    );

    private sealed class OrphanMangaAssociationIndex
    {
        private readonly List<Manga> _mangas;
        private readonly Dictionary<string, List<int>> _ordersByMetadataTitle = new(
            StringComparer.Ordinal
        );
        private readonly Dictionary<string, List<int>> _ordersByDirectorySegment = new(
            StringComparer.Ordinal
        );

        public OrphanMangaAssociationIndex(IReadOnlyList<Manga> libraryMangas)
        {
            _mangas = libraryMangas.ToList();
            for (int order = 0; order < _mangas.Count; order++)
            {
                foreach (string title in EnumerateMangaTitles(_mangas[order]))
                {
                    AddOrder(_ordersByMetadataTitle, title, order);
                    AddOrder(
                        _ordersByDirectorySegment,
                        PathEscaper.EscapeDirectoryName(title),
                        order
                    );
                    AddOrder(_ordersByDirectorySegment, title, order);
                }
            }
        }

        private static void AddOrder(Dictionary<string, List<int>> map, string key, int order)
        {
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            if (!map.TryGetValue(key, out List<int>? orders))
            {
                orders = [];
                map.Add(key, orders);
            }

            if (!orders.Contains(order))
            {
                orders.Add(order);
            }
        }

        public List<Manga> Resolve(ChapterGroup group)
        {
            var matchedOrders = new HashSet<int>();
            void AddMatches(Dictionary<string, List<int>> map, string? key)
            {
                if (!string.IsNullOrEmpty(key) && map.TryGetValue(key, out List<int>? orders))
                {
                    foreach (int order in orders)
                    {
                        matchedOrders.Add(order);
                    }
                }
            }

            AddMatches(_ordersByMetadataTitle, group.OriginalChapter?.Metadata.Series);
            AddMatches(_ordersByMetadataTitle, group.UpscaledChapter?.Metadata.Series);
            string? firstDirectorySegment = LibraryIntegrityFileOperations.GetFirstDirectorySegment(
                group.CanonicalRelativePath
            );
            AddMatches(_ordersByDirectorySegment, firstDirectorySegment);
            return matchedOrders.OrderBy(order => order).Select(order => _mangas[order]).ToList();
        }
    }

    private sealed class OrphanScanSnapshot
    {
        private readonly OrphanMangaAssociationIndex _associationIndex;
        private readonly Dictionary<int, Manga> _mangasById;
        private readonly IntegrityCounters _counters;
        private Dictionary<int, ChapterSnapshot> _byId = new();
        private Dictionary<string, List<ChapterSnapshot>> _byRelativePath = new(
            StringComparer.Ordinal
        );
        private Dictionary<(int MangaId, string FileName), List<ChapterSnapshot>> _byMangaFileName =
            new();

        private OrphanScanSnapshot(
            IReadOnlyList<Manga> libraryMangas,
            List<ChapterSnapshot> chapters,
            IntegrityCounters counters
        )
        {
            _associationIndex = new OrphanMangaAssociationIndex(libraryMangas);
            _mangasById = libraryMangas
                .GroupBy(manga => manga.Id)
                .ToDictionary(group => group.Key, group => group.First());
            _counters = counters;
            ApplyRows(chapters);
        }

        public bool Dirty { get; private set; }

        public static async Task<OrphanScanSnapshot> LoadAsync(
            ApplicationDbContext context,
            Library library,
            IReadOnlyList<Manga> libraryMangas,
            IntegrityCounters counters,
            CancellationToken cancellationToken
        )
        {
            List<ChapterSnapshot> chapters = await LoadChapterSnapshotsAsync(
                context,
                library,
                cancellationToken
            );
            counters.IncrementOrphanSnapshotFullReload();
            counters.AddOrphanSnapshotRowsLoaded(chapters.Count);
            return new OrphanScanSnapshot(libraryMangas, chapters, counters);
        }

        private static async Task<List<ChapterSnapshot>> LoadChapterSnapshotsAsync(
            ApplicationDbContext context,
            Library library,
            CancellationToken cancellationToken
        )
        {
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.Manga.LibraryId == library.Id)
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
            return rows.Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
        }

        public async Task EnsureFreshAsync(
            ApplicationDbContext context,
            Library library,
            CancellationToken cancellationToken
        )
        {
            if (!Dirty)
            {
                return;
            }

            List<ChapterSnapshot> chapters = await LoadChapterSnapshotsAsync(
                context,
                library,
                cancellationToken
            );
            _counters.IncrementOrphanSnapshotFullReload();
            _counters.AddOrphanSnapshotRowsLoaded(chapters.Count);
            ApplyRows(chapters);
            Dirty = false;
        }

        public void MarkDirty() => Dirty = true;

        /// <summary>
        /// Applies rows fetched by a targeted relative-path query to the snapshot delta: stale
        /// entries under the queried path that the fresh rows no longer contain are removed and
        /// every fresh row is upserted.
        /// </summary>
        public void ApplyTargetedRelativePathRefresh(
            string relativePath,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            _counters.IncrementOrphanSnapshotTargetedRefresh();
            _counters.AddOrphanSnapshotRowsLoaded(freshRows.Count);
            ReplaceRelativePathBucket(relativePath, freshRows);
        }

        /// <summary>
        /// Applies rows fetched by a targeted manga/file-name query to the snapshot delta.
        /// </summary>
        public void ApplyTargetedMangaFileNameRefresh(
            int mangaId,
            string fileName,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            _counters.IncrementOrphanSnapshotTargetedRefresh();
            _counters.AddOrphanSnapshotRowsLoaded(freshRows.Count);
            ReplaceMangaFileNameBucket(mangaId, fileName, freshRows);
        }

        public void RemoveChapter(int chapterId)
        {
            if (_byId.Remove(chapterId, out ChapterSnapshot? existing))
            {
                RemoveFromMaps(existing);
            }
        }

        /// <summary>
        /// Refreshes one chapter row by id with a single targeted query and applies the result to
        /// the delta (removing the entry when the row no longer exists in this library).
        /// </summary>
        public async Task RefreshChapterByIdAsync(
            ApplicationDbContext context,
            Library library,
            int chapterId,
            CancellationToken cancellationToken
        )
        {
            _counters.IncrementOrphanSnapshotTargetedRefresh();
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.Id == chapterId && c.Manga.LibraryId == library.Id)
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
            _counters.AddOrphanSnapshotRowsLoaded(rows.Count);
            if (rows.Count == 0)
            {
                RemoveChapter(chapterId);
                return;
            }

            foreach (var row in rows)
            {
                Upsert(
                    new ChapterSnapshot(
                        row.Id,
                        row.MangaId,
                        row.RelativePath,
                        row.FileName,
                        row.IsUpscaled,
                        row.UpscalerProfileId
                    )
                );
            }
        }

        /// <summary>
        /// Runs targeted fresh queries for the group's chapter keys (canonical relative path and
        /// when known the manga/file-name key) and applies the returned rows to the delta.
        /// </summary>
        public async Task RefreshChapterKeysAsync(
            ApplicationDbContext context,
            Library library,
            string relativePath,
            int? mangaId,
            string? fileName,
            CancellationToken cancellationToken
        )
        {
            List<ChapterSnapshot> freshExact = await QueryByRelativePathAsync(
                context,
                library,
                relativePath,
                cancellationToken
            );
            ApplyTargetedRelativePathRefresh(relativePath, freshExact);

            if (!string.IsNullOrEmpty(fileName) && mangaId is int scopedMangaId)
            {
                List<ChapterSnapshot> freshFileName = await QueryByMangaFileNameAsync(
                    context,
                    library,
                    scopedMangaId,
                    fileName,
                    cancellationToken
                );
                ApplyTargetedMangaFileNameRefresh(scopedMangaId, fileName, freshFileName);
            }
        }

        private static async Task<List<ChapterSnapshot>> QueryByRelativePathAsync(
            ApplicationDbContext context,
            Library library,
            string relativePath,
            CancellationToken cancellationToken
        )
        {
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c => c.Manga.LibraryId == library.Id && c.RelativePath == relativePath)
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
            return rows.Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
        }

        private static async Task<List<ChapterSnapshot>> QueryByMangaFileNameAsync(
            ApplicationDbContext context,
            Library library,
            int mangaId,
            string fileName,
            CancellationToken cancellationToken
        )
        {
            var rows = await context
                .Chapters.AsNoTracking()
                .Where(c =>
                    c.Manga.LibraryId == library.Id
                    && c.MangaId == mangaId
                    && c.FileName == fileName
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
            return rows.Select(row => new ChapterSnapshot(
                    row.Id,
                    row.MangaId,
                    row.RelativePath,
                    row.FileName,
                    row.IsUpscaled,
                    row.UpscalerProfileId
                ))
                .ToList();
        }

        private void ReplaceRelativePathBucket(
            string relativePath,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            if (
                _byRelativePath.TryGetValue(relativePath, out List<ChapterSnapshot>? existing)
                && existing.Count > 0
            )
            {
                HashSet<int> freshIds = freshRows.Select(row => row.Id).ToHashSet();
                foreach (ChapterSnapshot snapshot in existing.ToArray())
                {
                    if (!freshIds.Contains(snapshot.Id))
                    {
                        RemoveChapter(snapshot.Id);
                    }
                }
            }

            foreach (ChapterSnapshot row in freshRows)
            {
                Upsert(row);
            }
        }

        private void ReplaceMangaFileNameBucket(
            int mangaId,
            string fileName,
            IReadOnlyList<ChapterSnapshot> freshRows
        )
        {
            if (
                _byMangaFileName.TryGetValue(
                    (mangaId, fileName),
                    out List<ChapterSnapshot>? existing
                )
                && existing.Count > 0
            )
            {
                HashSet<int> freshIds = freshRows.Select(row => row.Id).ToHashSet();
                foreach (ChapterSnapshot snapshot in existing.ToArray())
                {
                    if (!freshIds.Contains(snapshot.Id))
                    {
                        RemoveChapter(snapshot.Id);
                    }
                }
            }

            foreach (ChapterSnapshot row in freshRows)
            {
                Upsert(row);
            }
        }

        public Manga? FindManga(int mangaId) =>
            _mangasById.TryGetValue(mangaId, out Manga? manga) ? manga : null;

        public List<Manga> ResolveAssociation(ChapterGroup group) =>
            _associationIndex.Resolve(group);

        public OrphanChapterLookup FindExistingChapter(
            ChapterGroup group,
            Manga? associatedManga,
            string? groupFileName
        )
        {
            IReadOnlyList<ChapterSnapshot> exactMatches = _byRelativePath.TryGetValue(
                group.CanonicalRelativePath,
                out var exactList
            )
                ? exactList
                : [];
            if (exactMatches.Count > 1)
            {
                return new OrphanChapterLookup { Ambiguous = true };
            }

            ChapterSnapshot? exactChapter = exactMatches.Count == 1 ? exactMatches[0] : null;
            if (
                exactChapter != null
                && associatedManga != null
                && exactChapter.MangaId != associatedManga.Id
            )
            {
                return new OrphanChapterLookup { Ambiguous = true };
            }

            Manga? lookupManga = associatedManga
                ?? (exactChapter != null ? FindManga(exactChapter.MangaId) : null);

            List<ChapterSnapshot> scopedMatches = [];
            if (!string.IsNullOrEmpty(groupFileName))
            {
                int? scopedMangaId = associatedManga?.Id ?? exactChapter?.MangaId;
                if (
                    scopedMangaId is int mangaId
                    && _byMangaFileName.TryGetValue((mangaId, groupFileName), out var fileMatches)
                )
                {
                    scopedMatches = fileMatches;
                }
            }

            int fileNameMatchCount = scopedMatches.Count;
            ChapterSnapshot? fileNameMatch = fileNameMatchCount > 0 ? scopedMatches[0] : null;
            if (exactChapter != null)
            {
                return new OrphanChapterLookup
                {
                    Snapshot = exactChapter,
                    ExactPathMatch = true,
                    Manga = lookupManga,
                    UniqueFileNameMatch = fileNameMatchCount == 1,
                };
            }

            if (associatedManga != null)
            {
                if (fileNameMatchCount > 1)
                {
                    return new OrphanChapterLookup { Ambiguous = true };
                }

                if (fileNameMatchCount == 1 && fileNameMatch != null)
                {
                    return new OrphanChapterLookup
                    {
                        Snapshot = fileNameMatch,
                        ExactPathMatch = false,
                        Manga = associatedManga,
                        UniqueFileNameMatch = true,
                    };
                }
            }

            return new OrphanChapterLookup { Manga = lookupManga };
        }

        public ChapterSnapshot? FindSingleExactChapter(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
            {
                return null;
            }

            return _byRelativePath.TryGetValue(relativePath, out var matches) && matches.Count == 1
                ? matches[0]
                : null;
        }

        public void Upsert(ChapterSnapshot chapter)
        {
            if (_byId.TryGetValue(chapter.Id, out ChapterSnapshot? existing))
            {
                RemoveFromMaps(existing);
            }

            _byId[chapter.Id] = chapter;
            AddToMaps(chapter);
        }

        private void ApplyRows(List<ChapterSnapshot> chapters)
        {
            _byId = new Dictionary<int, ChapterSnapshot>(chapters.Count);
            _byRelativePath = new Dictionary<string, List<ChapterSnapshot>>(StringComparer.Ordinal);
            _byMangaFileName =
                new Dictionary<(int MangaId, string FileName), List<ChapterSnapshot>>();
            foreach (ChapterSnapshot chapter in chapters)
            {
                _byId[chapter.Id] = chapter;
                AddToMaps(chapter);
            }
        }

        private void AddToMaps(ChapterSnapshot chapter)
        {
            if (!_byRelativePath.TryGetValue(chapter.RelativePath, out var pathList))
            {
                pathList = [];
                _byRelativePath.Add(chapter.RelativePath, pathList);
            }

            pathList.Add(chapter);

            (int MangaId, string FileName) fileNameKey = (chapter.MangaId, chapter.FileName);
            if (!_byMangaFileName.TryGetValue(fileNameKey, out var fileNameList))
            {
                fileNameList = [];
                _byMangaFileName.Add(fileNameKey, fileNameList);
            }

            fileNameList.Add(chapter);
        }

        private void RemoveFromMaps(ChapterSnapshot chapter)
        {
            if (_byRelativePath.TryGetValue(chapter.RelativePath, out var pathList))
            {
                pathList.RemoveAll(existing => existing.Id == chapter.Id);
                if (pathList.Count == 0)
                {
                    _byRelativePath.Remove(chapter.RelativePath);
                }
            }

            (int MangaId, string FileName) fileNameKey = (chapter.MangaId, chapter.FileName);
            if (_byMangaFileName.TryGetValue(fileNameKey, out var fileNameList))
            {
                fileNameList.RemoveAll(existing => existing.Id == chapter.Id);
                if (fileNameList.Count == 0)
                {
                    _byMangaFileName.Remove(fileNameKey);
                }
            }
        }
    }

    private async Task<List<FoundChapter>> FindFoundChaptersSafeAsync(
        string rootPath,
        Library library,
        CancellationToken cancellationToken
    )
    {
        var found = new List<FoundChapter>();
        try
        {
            IAsyncEnumerable<FoundChapter>? foundChapters =
                chapterRecognitionService.FindAllChaptersAt(rootPath, null, cancellationToken);
            if (foundChapters is null)
            {
                return found;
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
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error checking for orphaned files in path {LibraryPath} for library {LibraryName}",
                rootPath,
                library.Name
            );
        }

        return found;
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

    private async Task<bool> ProcessOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        OrphanScanSnapshot snapshot,
        CancellationToken cancellationToken,
        Manga? targetManga = null,
        LibraryScanCache? scanCache = null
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
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' without matching original file. Skipping until original is found.",
                group.UpscaledChapter.FileName
            );
            return false;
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
            scanCache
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
                        // Deleting a duplicate archive requires byte-for-byte identity with the
                        // preserved canonical target; page-name equality alone authorizes a move,
                        // never a delete.
                        if (associationConfident && identical)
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
                            logger.LogWarning(
                                "Preserving both upscaled archives for chapter '{FileName}' ({ChapterId}): orphan source '{SourcePath}' differs byte-wise from canonical target '{CanonicalPath}' (page comparison: {TargetValid}). Deleting a duplicate requires byte-identical content.",
                                chapter.FileName,
                                chapter.Id,
                                orphanUpscaledSource,
                                canonicalUpscaledPath,
                                targetValid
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
                            // Adopting a page-verified canonical target is safe, but deleting the
                            // source is only allowed when it is byte-identical to the target.
                            if (associationConfident && identical)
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
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because the files are not byte-identical. Deleting a duplicate requires byte-identical content.",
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
        catch (Exception ex)
        {
            if (addedChapter is not null)
            {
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

            logger.LogError(
                ex,
                "Failed to create chapter entity for orphaned chapter group with canonical path '{CanonicalPath}'",
                group.CanonicalRelativePath
            );
            return OrphanChapterCreationOutcome.DbMutationUncertain;
        }
    }

    private enum OrphanChapterCreationOutcome
    {
        Created,
        Refused,
        DbMutationUncertain,
    }

    private sealed class OrphanChapterLookup
    {
        public ChapterSnapshot? Snapshot { get; set; }
        public bool ExactPathMatch { get; set; }
        public Manga? Manga { get; set; }
        public bool Ambiguous { get; set; }
        public bool UniqueFileNameMatch { get; set; }
    }

    private sealed record SlowPathLookupCheck(bool StaleOrAmbiguous, bool UniqueFileNameMatch);

    /// <summary>
    /// Represents a group of chapter files (original and/or upscaled variants) that belong to the same logical chapter.
    /// </summary>
    private class ChapterGroup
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
