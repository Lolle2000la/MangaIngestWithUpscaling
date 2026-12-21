using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Maps real chapter rows and merged-chapter rows into the pure planner snapshot. This is the only
///     place in the planner area that touches EF entities; the planner itself works on DTOs.
/// </summary>
public static class ChapterMergeSnapshotBuilder
{
    public static ChapterMergeSnapshot FromManga(
        Manga manga,
        IEnumerable<Chapter>? candidateChapters = null,
        IEnumerable<MergedChapterInfo>? mergedChapterInfos = null,
        IEnumerable<FoundChapter>? ingestCandidates = null,
        IEnumerable<string?>? knownChapterNumbers = null,
        IEnumerable<ChapterMergeChapter>? ingestCandidateChapters = null
    )
    {
        ArgumentNullException.ThrowIfNull(manga);

        List<ChapterMergeExistingMerged> mergedRows = (
            mergedChapterInfos ?? Enumerable.Empty<MergedChapterInfo>()
        )
            .Select(ChapterMergeExistingMerged.FromMergedChapterInfo)
            .ToList();
        HashSet<int> mergedTargetIds = mergedRows.Select(row => row.ChapterId).ToHashSet();

        List<ChapterMergeChapter> chapters = (candidateChapters ?? Enumerable.Empty<Chapter>())
            .Where(chapter => !mergedTargetIds.Contains(chapter.Id))
            .Select(ChapterMergeChapter.FromChapter)
            .ToList();

        List<ChapterMergeChapter> ingest = (ingestCandidates ?? Enumerable.Empty<FoundChapter>())
            .Select(ChapterMergeChapter.FromFoundChapter)
            .ToList();
        if (ingestCandidateChapters is not null)
        {
            ingest.AddRange(ingestCandidateChapters);
        }

        List<string> known = new();
        foreach (string? number in knownChapterNumbers ?? Enumerable.Empty<string?>())
        {
            if (!string.IsNullOrWhiteSpace(number))
            {
                known.Add(number);
            }
        }

        if (known.Count == 0)
        {
            foreach (Chapter chapter in manga.Chapters)
            {
                string? number = ChapterNumberHelper.ExtractChapterNumber(chapter.FileName);
                if (number is not null)
                {
                    known.Add(number);
                }
            }

            foreach (ChapterMergeExistingMerged row in mergedRows)
            {
                known.Add(row.MergedChapterNumber);
                foreach (OriginalChapterPart part in row.OriginalParts)
                {
                    if (!string.IsNullOrWhiteSpace(part.ChapterNumber))
                    {
                        known.Add(part.ChapterNumber);
                    }
                }
            }

            foreach (ChapterMergeChapter candidate in chapters.Concat(ingest))
            {
                if (!string.IsNullOrWhiteSpace(candidate.ChapterNumber))
                {
                    known.Add(candidate.ChapterNumber);
                }
            }
        }

        Library? library = manga.Library;
        return new ChapterMergeSnapshot
        {
            LibraryId = library?.Id,
            MangaId = manga.Id,
            PrimaryTitle = manga.PrimaryTitle,
            LibraryRoot = library?.NotUpscaledLibraryPath,
            UpscaledLibraryRoot = library?.UpscaledLibraryPath,
            Chapters = chapters,
            IngestCandidates = ingest,
            ExistingMerged = mergedRows,
            KnownChapterNumbers = known,
        };
    }
}
