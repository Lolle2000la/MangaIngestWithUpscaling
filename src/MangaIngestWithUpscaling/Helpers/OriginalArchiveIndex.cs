using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// One original-archive path attributed to the chapter row that owns it. A chapter can contribute
/// several entries (its stored row path plus canonical title-derived paths), and several chapters
/// can conflict on one path; the index preserves every entry.
/// </summary>
public sealed record OriginalArchiveEntry(int ChapterId, string Path);

/// <summary>
/// Library-wide conflict-aware index of original archive paths, used to decide whether a candidate
/// path may be treated as a chapter's own original or must be protected from an upscaled/auxiliary
/// mutation. Evaluation fails closed when the index is incomplete, stale, or cannot classify a path.
/// </summary>
public sealed class OriginalArchiveIndex
{
    private readonly IReadOnlyList<OriginalArchiveEntry> _entries;
    private int _stale;

    private OriginalArchiveIndex(
        IReadOnlyList<OriginalArchiveEntry> entries,
        bool isComplete,
        string? failureReason
    )
    {
        _entries = entries;
        IsComplete = isComplete;
        FailureReason = failureReason;
    }

    /// <summary>All recorded original archive paths, including conflicting entries.</summary>
    public IReadOnlyList<OriginalArchiveEntry> Entries => _entries;

    /// <summary>False when the library graph could not be loaded completely; evaluation refuses.</summary>
    public bool IsComplete { get; }

    /// <summary>Why the index is incomplete, for logs and refusal reasons.</summary>
    public string? FailureReason { get; }

    /// <summary>True after <see cref="Invalidate" />; evaluation refuses a stale index.</summary>
    public bool IsStale => Volatile.Read(ref _stale) != 0;

    /// <summary>
    /// Marks the index stale after an operation changed files/a chapter graph the index was built
    /// from. A caller that still needs to evaluate must load a fresh index.
    /// </summary>
    public void Invalidate() => Interlocked.Exchange(ref _stale, 1);

    /// <summary>
    /// Builds an index of every recorded original archive path in <paramref name="library" />:
    /// each chapter's persisted row path (<c>libraryRoot + RelativePath</c>) and every canonical
    /// title-derived path (<c>ChapterArchivePath.Relative(title, FileName)</c>) for the primary and
    /// alternative titles. On any load/root failure returns an index marked incomplete so callers
    /// fail closed instead of receiving an empty complete index that would permit deletion.
    /// </summary>
    public static async Task<OriginalArchiveIndex> LoadForLibraryAsync(
        ApplicationDbContext dbContext,
        Library library,
        CancellationToken cancellationToken = default
    )
    {
        if (dbContext is null)
        {
            return Incomplete("the database context is null");
        }

        if (library is null)
        {
            return Incomplete("the library is null");
        }

        string notRoot = library.NotUpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(notRoot))
        {
            return Incomplete("the library's not-upscaled root is not configured");
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(notRoot, out _))
        {
            return Incomplete(
                $"the library's not-upscaled root '{notRoot}' is not a valid file system path"
            );
        }

        if (library.Id == 0)
        {
            return Incomplete("the library has no persisted identity to load original paths for");
        }

        try
        {
            List<Manga> libraryMangas = await dbContext
                .MangaSeries.Include(m => m.OtherTitles)
                .AsNoTracking()
                .Where(m => m.LibraryId == library.Id)
                .ToListAsync(cancellationToken);
            List<int> mangaIds = libraryMangas.Select(m => m.Id).ToList();
            var storedAlternativeTitles = new List<(int MangaId, string Title)>();
            if (mangaIds.Count > 0)
            {
                var loadedStoredTitles = await dbContext
                    .MangaAlternativeTitles.AsNoTracking()
                    .Where(t => mangaIds.Contains(t.MangaId))
                    .Select(t => new { t.MangaId, t.Title })
                    .ToListAsync(cancellationToken);
                foreach (var storedTitle in loadedStoredTitles)
                {
                    storedAlternativeTitles.Add((storedTitle.MangaId, storedTitle.Title));
                }
            }

            var titlesByMangaId = new Dictionary<int, List<string>>();
            foreach (Manga manga in libraryMangas)
            {
                var titles = new List<string>();
                EnumerateMangaTitles(manga, titles);
                titlesByMangaId[manga.Id] = titles;
            }

            foreach ((int mangaId, string title) in storedAlternativeTitles)
            {
                if (string.IsNullOrEmpty(title))
                {
                    continue;
                }

                if (!titlesByMangaId.TryGetValue(mangaId, out List<string>? titles))
                {
                    titles = [];
                    titlesByMangaId[mangaId] = titles;
                }

                if (!titles.Contains(title, StringComparer.Ordinal))
                {
                    titles.Add(title);
                }
            }

            List<ChapterRow> chapterRows = await dbContext
                .Chapters.AsNoTracking()
                .Where(c => c.Manga.LibraryId == library.Id)
                .Select(c => new ChapterRow(c.Id, c.MangaId, c.RelativePath, c.FileName))
                .ToListAsync(cancellationToken);

            List<OriginalArchiveEntry> entries = BuildEntries(
                notRoot,
                titlesByMangaId,
                chapterRows
            );
            return new OriginalArchiveIndex(entries, isComplete: true, failureReason: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Incomplete(
                $"could not load original archive paths for library {library.Id}: {ex.Message}"
            );
        }
    }

    /// <summary>
    /// Fallback index for direct helper/unit tests when only the chapter graph exists. Includes the
    /// chapter's own row path and (when a library root and title are configured) its canonical
    /// title-derived paths. Complete only when the chapter's own original path can be resolved;
    /// otherwise incomplete so evaluation refuses.
    /// </summary>
    public static OriginalArchiveIndex FromSingleChapter(
        Chapter chapter,
        string? libraryRoot = null
    )
    {
        if (chapter is null)
        {
            return Incomplete("the chapter is null");
        }

        string? root = libraryRoot ?? chapter.Manga?.Library?.NotUpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            return Incomplete("no not-upscaled library root is available for the chapter");
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot))
        {
            return Incomplete($"the not-upscaled library root '{root}' is not a valid path");
        }

        if (string.IsNullOrWhiteSpace(chapter.RelativePath))
        {
            return Incomplete("the chapter has no stored relative path for its original archive");
        }

        string rowPath;
        try
        {
            rowPath = Path.Combine(normalizedRoot, chapter.RelativePath);
        }
        catch (Exception ex)
        {
            return Incomplete(
                $"the chapter's original archive path could not be constructed: {ex.Message}"
            );
        }

        if (!PhysicalPathResolver.TryResolvePhysicalPath(rowPath, out _))
        {
            return Incomplete(
                $"the chapter's original archive path '{rowPath}' could not be resolved"
            );
        }

        var entries = new List<OriginalArchiveEntry> { new(chapter.Id, rowPath) };
        var seenPaths = new HashSet<string>(StringComparer.Ordinal) { rowPath };
        Manga? manga = chapter.Manga;
        if (
            manga is not null
            && !string.IsNullOrWhiteSpace(chapter.FileName)
            && !string.IsNullOrWhiteSpace(manga.PrimaryTitle)
        )
        {
            var titles = new List<string>();
            EnumerateMangaTitles(manga, titles);
            foreach (string title in titles)
            {
                try
                {
                    string canonical = Path.Combine(
                        normalizedRoot,
                        ChapterArchivePath.Relative(title, chapter.FileName)
                    );
                    if (seenPaths.Add(canonical))
                    {
                        entries.Add(new OriginalArchiveEntry(chapter.Id, canonical));
                    }
                }
                catch
                {
                    // An unconstructable canonical path cannot identify a real archive.
                }
            }
        }

        return new OriginalArchiveIndex(entries, isComplete: true, failureReason: null);
    }

    /// <summary>Builds an index from explicit entries (mostly for tests).</summary>
    public static OriginalArchiveIndex FromEntries(
        IEnumerable<OriginalArchiveEntry> entries,
        bool isComplete = true,
        string? failureReason = null
    )
    {
        ArgumentNullException.ThrowIfNull(entries);
        return new OriginalArchiveIndex(
            entries.ToList(),
            isComplete,
            isComplete ? failureReason : failureReason ?? "the original archive index is incomplete"
        );
    }

    /// <summary>
    /// Combines two original-archive indexes into one covering every entry of both, for operations
    /// whose source archive lives under another library's root than the chapter's current library.
    /// Fails closed with an incomplete index when either input is null, stale or incomplete, so
    /// evaluation refuses instead of silently protecting only part of the originals.
    /// </summary>
    public static OriginalArchiveIndex Combine(
        OriginalArchiveIndex? first,
        OriginalArchiveIndex? second
    )
    {
        if (first is null)
        {
            return Incomplete("one of the combined original archive indexes is null");
        }

        if (!first.IsComplete)
        {
            return Incomplete(
                $"the first original archive index is incomplete ({first.FailureReason ?? "unknown"})"
            );
        }

        if (first.IsStale)
        {
            return Incomplete("the first original archive index is stale");
        }

        if (second is null)
        {
            return Incomplete("one of the combined original archive indexes is null");
        }

        if (!second.IsComplete)
        {
            return Incomplete(
                $"the second original archive index is incomplete ({second.FailureReason ?? "unknown"})"
            );
        }

        if (second.IsStale)
        {
            return Incomplete("the second original archive index is stale");
        }

        var entries = new List<OriginalArchiveEntry>(first._entries);
        var seen = new HashSet<(int ChapterId, string Path)>(
            entries.Select(entry => (entry.ChapterId, entry.Path))
        );
        foreach (OriginalArchiveEntry entry in second._entries)
        {
            if (seen.Add((entry.ChapterId, entry.Path)))
            {
                entries.Add(entry);
            }
        }

        return new OriginalArchiveIndex(entries, isComplete: true, failureReason: null);
    }

    /// <summary>
    /// Returns <paramref name="reloaded" /> after a caller reloaded the library graph, provided the
    /// reloaded index is non-null. A convenience for callers that replace a stale index.
    /// </summary>
    public OriginalArchiveIndex ReloadedFrom(OriginalArchiveIndex reloaded)
    {
        ArgumentNullException.ThrowIfNull(reloaded);
        return reloaded;
    }

    /// <summary>Runs a loader to reload a fresh index, cancelling with the caller's token.</summary>
    public async Task<OriginalArchiveIndex> ReloadAsync(
        Func<CancellationToken, Task<OriginalArchiveIndex>> load,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(load);
        OriginalArchiveIndex reloaded = await load(cancellationToken);
        return ReloadedFrom(reloaded);
    }

    /// <summary>
    /// Decides whether a mutation may target <paramref name="candidatePath" />.
    /// </summary>
    /// <param name="candidatePath">Path about to be mutated.</param>
    /// <param name="ownerChapterId">Chapter that owns the operation (used when the op targets its own original).</param>
    /// <param name="operationTargetsOwnOriginal">
    /// True only for an operation that is allowed to mutate the owner chapter's original archive:
    /// the candidate must be <see cref="PathIdentity.Same" /> as at least one entry owned by
    /// <paramref name="ownerChapterId" />, every other chapter's entry must be
    /// <see cref="PathIdentity.Different" />, and every same-chapter entry must be Same or
    /// Different (PossibleAlias/Unknown refuse). False for upscaled/auxiliary/destructive
    /// operations: the candidate must be <see cref="PathIdentity.Different" /> from every entry
    /// (any Same, PossibleAlias or Unknown refuses).
    /// </param>
    public ArchiveDecision Evaluate(
        string candidatePath,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        ILogger logger
    )
    {
        ArgumentNullException.ThrowIfNull(logger);

        ArchiveDecision? invalidCandidate = ValidateCandidatePath(
            candidatePath,
            ownerChapterId,
            logger
        );
        if (invalidCandidate is ArchiveDecision invalidDecision)
        {
            return invalidDecision;
        }

        if (operationTargetsOwnOriginal)
        {
            bool matchedOwn = false;
            foreach (OriginalArchiveEntry entry in _entries)
            {
                PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(
                    candidatePath,
                    entry.Path
                );
                if (entry.ChapterId == ownerChapterId)
                {
                    if (identity == PathIdentity.Same)
                    {
                        matchedOwn = true;
                        continue;
                    }

                    if (identity == PathIdentity.Different)
                    {
                        continue;
                    }

                    string ownReason =
                        $"candidate '{candidatePath}' could not be proven identical to or distinct from the owner chapter {ownerChapterId}'s original archive entry '{entry.Path}' ({identity})";
                    logger.LogWarning(
                        "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                        ownerChapterId,
                        ownReason
                    );
                    return new ArchiveDecision(ArchiveMutationDecision.Refuse, ownReason);
                }

                if (identity != PathIdentity.Different)
                {
                    string conflictReason =
                        $"candidate '{candidatePath}' {DescribeConflict(identity)} original archive path '{entry.Path}' owned by chapter {entry.ChapterId}";
                    logger.LogWarning(
                        "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                        ownerChapterId,
                        conflictReason
                    );
                    return new ArchiveDecision(ArchiveMutationDecision.Refuse, conflictReason);
                }
            }

            if (!matchedOwn)
            {
                string noOwnReason =
                    $"candidate '{candidatePath}' does not match any original archive path owned by chapter {ownerChapterId}";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    noOwnReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, noOwnReason);
            }

            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"candidate '{candidatePath}' is the original archive owned by chapter {ownerChapterId} and is distinct from every other recorded original archive path"
            );
        }

        foreach (OriginalArchiveEntry entry in _entries)
        {
            PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(
                candidatePath,
                entry.Path
            );
            if (identity != PathIdentity.Different)
            {
                string conflictReason =
                    $"candidate '{candidatePath}' {DescribeConflict(identity)} original archive path '{entry.Path}' owned by chapter {entry.ChapterId}; this operation does not target the owner's original archive";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    conflictReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, conflictReason);
            }
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"candidate '{candidatePath}' is proven distinct from all {_entries.Count} recorded original archive paths"
        );
    }

    /// <summary>
    /// Decides whether an owned-original move may place chapter <paramref name="ownerChapterId" />'s
    /// original archive at <paramref name="candidatePath" />.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Evaluate(string, int, bool, ILogger)" /> with
    /// <c>operationTargetsOwnOriginal: false</c>, this allows a candidate that is proven
    /// <see cref="PathIdentity.Same" /> as an entry owned by <paramref name="ownerChapterId" />
    /// (for example the chapter's own canonical title path when renaming to an existing alternative
    /// title), while still requiring the candidate to be <see cref="PathIdentity.Different" /> from
    /// every entry owned by another chapter and, when <paramref name="sourcePath" /> is supplied,
    /// from the move source. A candidate matching no entry (a new canonical title path) is allowed
    /// when proven distinct from every entry. Any <see cref="PathIdentity.PossibleAlias" /> or
    /// <see cref="PathIdentity.Unknown" /> relationship to any entry, a conflict with another
    /// chapter's entry, an invalid path, or a stale/incomplete index refuses.
    /// </remarks>
    public ArchiveDecision EvaluateOwnedMoveTarget(
        string candidatePath,
        int ownerChapterId,
        ILogger logger,
        string? sourcePath = null
    )
    {
        ArgumentNullException.ThrowIfNull(logger);

        ArchiveDecision? invalidCandidate = ValidateCandidatePath(
            candidatePath,
            ownerChapterId,
            logger
        );
        if (invalidCandidate is ArchiveDecision invalidDecision)
        {
            return invalidDecision;
        }

        if (sourcePath is not null)
        {
            PathIdentity sourceIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                candidatePath,
                sourcePath
            );
            if (sourceIdentity != PathIdentity.Different)
            {
                string sourceReason =
                    $"the move target '{candidatePath}' could not be proven distinct from the move source '{sourcePath}' ({sourceIdentity})";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    sourceReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, sourceReason);
            }
        }

        bool matchedOwn = false;
        foreach (OriginalArchiveEntry entry in _entries)
        {
            PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(
                candidatePath,
                entry.Path
            );
            if (entry.ChapterId == ownerChapterId)
            {
                if (identity == PathIdentity.Same)
                {
                    matchedOwn = true;
                    continue;
                }

                if (identity == PathIdentity.Different)
                {
                    continue;
                }

                string ownReason =
                    $"the move target '{candidatePath}' could not be proven identical to or distinct from the owner chapter {ownerChapterId}'s original archive entry '{entry.Path}' ({identity})";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    ownReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, ownReason);
            }

            if (identity != PathIdentity.Different)
            {
                string conflictReason =
                    $"the move target '{candidatePath}' {DescribeConflict(identity)} original archive path '{entry.Path}' owned by chapter {entry.ChapterId}";
                logger.LogWarning(
                    "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                    ownerChapterId,
                    conflictReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, conflictReason);
            }
        }

        if (matchedOwn)
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"the move target '{candidatePath}' matches an original archive path owned by chapter {ownerChapterId} and is proven distinct from every other chapter's original archive path and from the move source"
            );
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"the move target '{candidatePath}' is proven distinct from all {_entries.Count} recorded original archive paths and from the move source"
        );
    }

    private ArchiveDecision? ValidateCandidatePath(
        string candidatePath,
        int ownerChapterId,
        ILogger logger
    )
    {
        if (
            string.IsNullOrWhiteSpace(candidatePath)
            || !PhysicalPathResolver.TryNormalizeFullPath(candidatePath, out _)
        )
        {
            string reason = $"the candidate path '{candidatePath}' is empty or invalid";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                ownerChapterId,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (IsStale)
        {
            string reason =
                "the original archive index is stale because the library changed after it was loaded";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId} on candidate {CandidatePath}: {Reason}. Reload the index before mutating.",
                ownerChapterId,
                candidatePath,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!IsComplete)
        {
            string reason =
                $"the original archive index is incomplete ({FailureReason ?? "unknown load failure"})";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId} on candidate {CandidatePath}: {Reason}. No file was changed.",
                ownerChapterId,
                candidatePath,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!PhysicalPathResolver.TryResolvePhysicalPath(candidatePath, out _))
        {
            string reason =
                $"the candidate path '{candidatePath}' could not be resolved (broken or looping symlink or inaccessible component)";
            logger.LogWarning(
                "Refusing archive operation for chapter {OwnerChapterId}: {Reason}. No file was changed.",
                ownerChapterId,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        return null;
    }

    private static string DescribeConflict(PathIdentity identity) =>
        identity switch
        {
            PathIdentity.Same => "is the same as",
            PathIdentity.PossibleAlias => "may be an alias of",
            _ => "could not be verified distinct from",
        };

    private static OriginalArchiveIndex Incomplete(string reason) =>
        new([], isComplete: false, failureReason: reason);

    private static void EnumerateMangaTitles(Manga manga, List<string> titles)
    {
        if (
            !string.IsNullOrEmpty(manga.PrimaryTitle)
            && !titles.Contains(manga.PrimaryTitle, StringComparer.Ordinal)
        )
        {
            titles.Add(manga.PrimaryTitle);
        }

        if (manga.OtherTitles is null)
        {
            return;
        }

        foreach (MangaAlternativeTitle alternative in manga.OtherTitles)
        {
            if (
                !string.IsNullOrEmpty(alternative.Title)
                && !titles.Contains(alternative.Title, StringComparer.Ordinal)
            )
            {
                titles.Add(alternative.Title);
            }
        }
    }

    private static List<OriginalArchiveEntry> BuildEntries(
        string notRoot,
        Dictionary<int, List<string>> titlesByMangaId,
        IReadOnlyList<ChapterRow> chapterRows
    )
    {
        var entries = new List<OriginalArchiveEntry>();
        foreach (ChapterRow row in chapterRows)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(row.RelativePath))
            {
                try
                {
                    paths.Add(Path.Combine(notRoot, row.RelativePath));
                }
                catch
                {
                    // An invalid stored path cannot identify a real archive.
                }
            }

            if (
                !string.IsNullOrEmpty(row.FileName)
                && titlesByMangaId.TryGetValue(row.MangaId, out List<string>? rowTitles)
            )
            {
                foreach (string title in rowTitles)
                {
                    try
                    {
                        paths.Add(
                            Path.Combine(notRoot, ChapterArchivePath.Relative(title, row.FileName))
                        );
                    }
                    catch
                    {
                        // An unconstructable canonical path cannot identify a real archive.
                    }
                }
            }

            foreach (string path in paths)
            {
                entries.Add(new OriginalArchiveEntry(row.Id, path));
            }
        }

        return entries;
    }

    private sealed record ChapterRow(int Id, int MangaId, string? RelativePath, string? FileName);
}
