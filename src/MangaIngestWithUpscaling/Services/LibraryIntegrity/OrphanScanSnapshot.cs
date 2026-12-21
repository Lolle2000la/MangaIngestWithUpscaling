using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Cohesive owner of the orphan-scan chapter snapshot, its manga association index and the
/// targeted refresh/delta state used by the orphan reconciler. The snapshot is loaded once per
/// orphan scan with an explicit <see cref="IntegrityCounters" /> dependency; targeted row
/// refreshes update only the queried keys and count their work there.
/// </summary>
internal sealed record ChapterSnapshot(
    int Id,
    int MangaId,
    string RelativePath,
    string FileName,
    bool IsUpscaled,
    int? UpscalerProfileId
);

internal sealed class OrphanMangaAssociationIndex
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
            foreach (string title in LibraryIntegrityChecker.EnumerateMangaTitles(_mangas[order]))
            {
                AddOrder(_ordersByMetadataTitle, title, order);
                AddOrder(_ordersByDirectorySegment, PathEscaper.EscapeDirectoryName(title), order);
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

    public List<Manga> Resolve(LibraryIntegrityChecker.ChapterGroup group)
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

internal sealed class OrphanScanSnapshot
{
    private readonly OrphanMangaAssociationIndex _associationIndex;
    private readonly Dictionary<int, Manga> _mangasById;
    private readonly IntegrityCounters _counters;
    private Dictionary<int, ChapterSnapshot> _byId = new();
    private Dictionary<string, List<ChapterSnapshot>> _byRelativePath = new(StringComparer.Ordinal);
    private Dictionary<(int MangaId, string FileName), List<ChapterSnapshot>> _byMangaFileName =
        new();
    private Dictionary<int, List<ChapterSnapshot>> _byManga = new();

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
                c.Manga.LibraryId == library.Id && c.MangaId == mangaId && c.FileName == fileName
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
            _byMangaFileName.TryGetValue((mangaId, fileName), out List<ChapterSnapshot>? existing)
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

    public List<Manga> ResolveAssociation(LibraryIntegrityChecker.ChapterGroup group) =>
        _associationIndex.Resolve(group);

    public OrphanChapterLookup FindExistingChapter(
        LibraryIntegrityChecker.ChapterGroup group,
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

    /// <summary>
    ///     Returns true when this manga has a tracked chapter file in the same series directory whose
    ///     number is a sibling part of <paramref name="baseNumber" />. Scoped to the owning manga and
    ///     directory so an unrelated series' part does not block adopting an ordinary orphan.
    /// </summary>
    public bool HasSiblingPartChapterInSameSeries(
        int mangaId,
        string relativeDirectory,
        string baseNumber,
        string excludeFileName
    )
    {
        if (!_byManga.TryGetValue(mangaId, out List<ChapterSnapshot>? chapters))
        {
            return false;
        }

        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (ChapterSnapshot chapter in chapters)
        {
            if (
                string.Equals(chapter.FileName, excludeFileName, StringComparison.OrdinalIgnoreCase)
            )
            {
                continue;
            }

            string directory = Path.GetDirectoryName(chapter.RelativePath) ?? string.Empty;
            if (!string.Equals(directory, relativeDirectory, comparison))
            {
                continue;
            }

            string? number = ChapterNumberHelper.ExtractChapterNumber(chapter.FileName);
            if (number is not null && ChapterNumberHelper.IsChapterPartNumber(number, baseNumber))
            {
                return true;
            }
        }

        return false;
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
        _byMangaFileName = new Dictionary<(int MangaId, string FileName), List<ChapterSnapshot>>();
        _byManga = new Dictionary<int, List<ChapterSnapshot>>();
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

        if (!_byManga.TryGetValue(chapter.MangaId, out var mangaList))
        {
            mangaList = [];
            _byManga.Add(chapter.MangaId, mangaList);
        }

        mangaList.Add(chapter);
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

        if (_byManga.TryGetValue(chapter.MangaId, out var mangaList))
        {
            mangaList.RemoveAll(existing => existing.Id == chapter.Id);
            if (mangaList.Count == 0)
            {
                _byManga.Remove(chapter.MangaId);
            }
        }
    }
}

internal sealed class OrphanChapterLookup
{
    public ChapterSnapshot? Snapshot { get; set; }
    public bool ExactPathMatch { get; set; }
    public Manga? Manga { get; set; }
    public bool Ambiguous { get; set; }
    public bool UniqueFileNameMatch { get; set; }
}
