using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Tri-state database commit witness for a journal record. <see cref="NotCommitted" /> is only
///     returned when the database was actually queried and proved the operation did not commit; a
///     witness that cannot be evaluated is <see cref="Unknown" /> so recovery never rolls back on an
///     ambiguous commit state.
/// </summary>
public enum ChapterMergeDbCommitState
{
    NotCommitted,
    Committed,
    Unknown,
}

/// <summary>
///     Result of recovering every pending merge/revert journal under one or more library roots.
/// </summary>
public sealed record ChapterMergePendingRecoverySummary(
    bool Changed,
    bool NeedsAttention,
    IReadOnlyList<ChapterMergeRecoveryResult> Results,
    string? ConflictReason
)
{
    public static readonly ChapterMergePendingRecoverySummary Empty = new(false, false, [], null);
}

/// <summary>
///     Shared entry points for recovering pending merge/revert journals from rename, move, integrity
///     scan and startup paths. The recovery runs under a library mutation session/batch (or the
///     caller's already held batch), never re-acquires a gate while one is held, and uses a fresh
///     database context as the commit witness when available.
/// </summary>
public static class ChapterMergePendingRecovery
{
    public static bool HasPendingJournals(IEnumerable<string?> roots)
    {
        foreach (string? root in roots)
        {
            if (
                !string.IsNullOrWhiteSpace(root)
                && ChapterMergeJournal.EnumerateJournalFiles(root).Count > 0
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Cheap shallow existence probe for rename/metadata/edit fast paths: inspects only the
    ///     directories that can hold a journal relevant to the edited chapter(s), never the whole
    ///     library tree. Each scope is a directory plus the configured root it must stay under.
    /// </summary>
    internal static bool HasPendingJournalInDirectoryScopes(
        IEnumerable<(string? Root, string? Directory)> scopes
    )
    {
        foreach ((string? root, string? directory) in scopes)
        {
            if (
                string.IsNullOrWhiteSpace(directory)
                || ChapterMergeJournal.EnumerateJournalFilesInDirectory(directory, root).Count == 0
            )
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>
    ///     Builds the shallow directory scopes relevant to a single-chapter or manga operation:
    ///     each configured library root itself, the directories of the chapters supplied, and (when
    ///     a rename target is known) the current and target series title directories under every
    ///     root. Deduplicated and normalized; never recurses.
    /// </summary>
    internal static IReadOnlyList<(string? Root, string? Directory)> BuildRelevantJournalScopes(
        Library library,
        IEnumerable<Chapter>? chapters = null,
        IEnumerable<string?>? seriesTitles = null
    )
    {
        var scopes = new List<(string? Root, string? Directory)>();
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        var titles = seriesTitles?.Where(title => !string.IsNullOrWhiteSpace(title)).ToList() ?? [];

        void Add(string root, string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
                || !PhysicalPathResolver.TryNormalizeFullPath(directory, out string normalizedDir)
            )
            {
                return;
            }

            if (seen.Add($"{normalizedRoot}\0{normalizedDir}"))
            {
                scopes.Add((normalizedRoot, normalizedDir));
            }
        }

        foreach (string? root in ChapterMergeLibraryMutation.Roots(library))
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot))
            {
                continue;
            }

            Add(normalizedRoot, normalizedRoot);

            foreach (string? title in titles)
            {
                Add(normalizedRoot, ChapterArchivePath.SeriesDirectory(normalizedRoot, title!));
            }

            if (chapters is null)
            {
                continue;
            }

            foreach (Chapter chapter in chapters)
            {
                if (string.IsNullOrWhiteSpace(chapter.RelativePath))
                {
                    continue;
                }

                string? directory = Path.GetDirectoryName(
                    Path.Combine(normalizedRoot, chapter.RelativePath)
                );
                Add(normalizedRoot, directory);
            }
        }

        return scopes;
    }

    public static async Task<ChapterMergePendingRecoverySummary> RecoverRootsAsync(
        IEnumerable<string?> roots,
        Func<
            ChapterMergeJournalRecord,
            CancellationToken,
            Task<ChapterMergeDbCommitState>
        > isDbCommitted,
        LibraryMutationBatch? heldBatch,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<ChapterMergeRecoveryPostCommitRequest, CancellationToken, Task>? postCommitHandler =
            null,
        IChapterMergeRecoveryMutationGuard? mutationGuard = null
    )
    {
        IReadOnlyList<string> journalPaths = EnumerateJournalPaths(roots);
        if (journalPaths.Count == 0)
        {
            return ChapterMergePendingRecoverySummary.Empty;
        }

        var results = new List<ChapterMergeRecoveryResult>();
        var conflicts = new List<string>();
        bool changed = false;
        foreach (string journal in journalPaths.OrderBy(path => path, StringComparer.Ordinal))
        {
            try
            {
                ChapterMergeRecoveryResult recovery =
                    await ChapterMergeJournalRecovery.RecoverAsync(
                        journal,
                        isDbCommitted,
                        heldBatch,
                        logger,
                        cancellationToken,
                        postCommitHandler,
                        mutationGuard
                    );
                results.Add(recovery);
                if (
                    recovery.Outcome
                        is ChapterMergeRecoveryOutcome.RolledBack
                            or ChapterMergeRecoveryOutcome.RolledForward
                    || recovery.Actions.Count > 0
                )
                {
                    // Any applied recovery action changes on-disk state even if a later step (for
                    // example post-commit task scheduling) fails and the outcome stays NeedsAttention.
                    changed = true;
                }

                if (recovery.Outcome == ChapterMergeRecoveryOutcome.NeedsAttention)
                {
                    conflicts.Add(
                        $"journal '{journal}' needs attention: {recovery.Reason ?? "unresolved conflict"}"
                    );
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
                    "Pending merge journal recovery failed for {JournalPath}; it was left untouched.",
                    journal
                );
                conflicts.Add($"journal '{journal}' could not be recovered: {ex.Message}");
            }
        }

        return new ChapterMergePendingRecoverySummary(
            changed,
            conflicts.Count > 0,
            results,
            conflicts.Count > 0 ? string.Join("; ", conflicts) : null
        );
    }

    /// <summary>
    ///     Recovers pending journals for one library under a fresh validated library mutation
    ///     session. Returns an empty summary without touching the library gate when no journal exists.
    /// </summary>
    public static IReadOnlyList<string> EnumerateJournalPaths(IEnumerable<string?> roots)
    {
        var journalPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            foreach (string journal in ChapterMergeJournal.EnumerateJournalFiles(root))
            {
                journalPaths.Add(journal);
            }
        }

        return journalPaths.OrderBy(path => path, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    ///     Returns the normalized, deduplicated additional roots recorded by valid pending journals
    ///     discoverable under <paramref name="journalScanRoots" />. Read-only: malformed, foreign or
    ///     unreadable journals and invalid root entries contribute no roots, so recovery keeps
    ///     failing closed for any root it cannot safely cover. Only roots that match a configured
    ///     ingest path of <paramref name="library" /> are accepted.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ReadPendingJournalAdditionalRootsAsync(
        ApplicationDbContext dbContext,
        Library library,
        IEnumerable<string?> journalScanRoots,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<string> configured = await LoadConfiguredIngestRootsAsync(
            dbContext,
            library,
            cancellationToken
        );
        return await ReadAdditionalRootsFromJournalPathsAsync(
            EnumerateJournalPaths(journalScanRoots),
            BuildAllowedRoots(configured),
            cancellationToken
        );
    }

    internal static async Task<IReadOnlyList<string>> LoadConfiguredIngestRootsAsync(
        ApplicationDbContext dbContext,
        Library library,
        CancellationToken cancellationToken
    )
    {
        if (library is null)
        {
            return [];
        }

        try
        {
            List<string> configured;
            if (dbContext.Entry(library).Collection(l => l.IngestPaths).IsLoaded)
            {
                configured = library.IngestPaths.Select(path => path.Path).ToList();
            }
            else if (library.Id == 0)
            {
                configured = library.IngestPaths.Select(path => path.Path).ToList();
            }
            else
            {
                configured = await dbContext
                    .LibraryIngestPaths.AsNoTracking()
                    .Where(path => path.LibraryId == library.Id)
                    .Select(path => path.Path)
                    .ToListAsync(cancellationToken);
            }

            return NormalizeConfiguredIngestRoots(configured);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
    }

    internal static IReadOnlyList<string> NormalizeConfiguredIngestRoots(
        IEnumerable<string?>? configuredRoots
    ) => ChapterMergeRootRules.NormalizeRoots(configuredRoots);

    internal static IReadOnlyList<string> BuildAllowedRoots(IEnumerable<string?>? allowedRoots) =>
        ChapterMergeRootRules.NormalizeRoots(allowedRoots);

    private static bool IsAllowedRoot(string? candidate, IReadOnlyList<string> allowedRoots)
    {
        if (
            allowedRoots.Count == 0
            || !ChapterMergeRootRules.TryNormalizeRoot(candidate, out string normalized)
        )
        {
            return false;
        }

        foreach (string allowedRoot in allowedRoots)
        {
            if (ArchiveFileSafety.RootsAreSame(normalized, allowedRoot))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<IReadOnlyList<string>> ReadAdditionalRootsFromJournalPathsAsync(
        IReadOnlyList<string> journalPaths,
        IReadOnlyList<string> allowedRoots,
        CancellationToken cancellationToken
    )
    {
        var roots = new List<string>();
        foreach (string journalPath in journalPaths)
        {
            ChapterMergeJournalReadResult read;
            try
            {
                read = await ChapterMergeJournal.ReadAsync(journalPath, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // A malformed/foreign journal must not break root discovery or widen the session.
                continue;
            }

            if (read.Status != ChapterMergeJournalReadStatus.Valid || read.Record is null)
            {
                continue;
            }

            foreach (string? root in read.Record.AdditionalRoots ?? [])
            {
                AddNormalizedAdditionalRoot(roots, root, allowedRoots);
            }
        }

        return roots;
    }

    private static void AddNormalizedAdditionalRoot(
        List<string> roots,
        string? root,
        IReadOnlyList<string> allowedRoots
    )
    {
        if (!IsAllowedRoot(root, allowedRoots))
        {
            return;
        }

        if (
            !ChapterMergeRootRules.TryNormalizeRoot(root, out string normalized)
            || roots.Any(existing => ArchiveFileSafety.RootsAreSame(existing, normalized))
        )
        {
            return;
        }

        roots.Add(normalized);
    }

    /// <summary>
    ///     Combines normalized, deduplicated recovery session roots from the base library roots and
    ///     the additional roots recorded by pending journals.
    /// </summary>
    internal static string?[] CombineRoots(
        IEnumerable<string?> roots,
        IEnumerable<string?> additionalRoots
    )
    {
        var combined = new List<string?>();
        var seen = new List<string>();
        foreach (string? root in roots.Concat(additionalRoots))
        {
            if (
                !ChapterMergeRootRules.TryNormalizeRoot(root, out string normalized)
                || seen.Any(existing => ArchiveFileSafety.RootsAreSame(existing, normalized))
            )
            {
                continue;
            }

            seen.Add(normalized);
            combined.Add(normalized);
        }

        return combined.ToArray();
    }

    /// <summary>
    ///     Fresh-loader body for recovery sessions acquired while holding the gate for every
    ///     required root (library roots plus additional roots recorded by pending journals). Returns
    ///     the library index unchanged when it is stale/incomplete; otherwise re-stamps the complete
    ///     entries with the mutation versions captured for all required roots while the gate is held.
    /// </summary>
    internal static async Task<OriginalArchiveIndex> LoadFreshRecoveryIndexAsync(
        ApplicationDbContext dbContext,
        Library library,
        IReadOnlyCollection<string?> requiredRoots,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex loaded = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            library,
            cancellationToken
        );
        if (loaded.IsStale || loaded.GetMutationStaleReason() is not null)
        {
            return loaded;
        }

        if (OriginalArchiveIndex.TryValidateVersionedSnapshot(loaded, requiredRoots, out _))
        {
            return loaded;
        }

        return OriginalArchiveIndex.FromEntries(
            loaded.Entries,
            isComplete: loaded.IsComplete,
            failureReason: loaded.IsComplete ? null : loaded.FailureReason,
            libraryRoots: requiredRoots
        );
    }

    public static async Task<ChapterMergePendingRecoverySummary> RecoverLibraryAsync(
        ApplicationDbContext dbContext,
        Library library,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<ChapterMergeRecoveryPostCommitRequest, CancellationToken, Task>? postCommitHandler =
            null
    )
    {
        string?[] libraryRoots = ChapterMergeLibraryMutation.Roots(library);
        IReadOnlyList<string> journalPaths = EnumerateJournalPaths(libraryRoots);
        if (journalPaths.Count == 0)
        {
            return ChapterMergePendingRecoverySummary.Empty;
        }

        IReadOnlyList<string> configuredIngestRoots = await LoadConfiguredIngestRootsAsync(
            dbContext,
            library,
            cancellationToken
        );
        IReadOnlyList<string> additionalRoots = await ReadAdditionalRootsFromJournalPathsAsync(
            journalPaths,
            BuildAllowedRoots(configuredIngestRoots),
            cancellationToken
        );
        string?[] sessionRoots = CombineRoots(libraryRoots, additionalRoots);

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            sessionRoots,
            snapshot: null,
            freshOriginalsLoader: ct =>
                LoadFreshRecoveryIndexAsync(dbContext, library, sessionRoots, ct),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            return new ChapterMergePendingRecoverySummary(
                false,
                true,
                [],
                "no complete fresh original archive index is available under the library mutation gate to recover pending merge journals"
            );
        }

        await using (session)
        {
            ChapterMergeRecoveryMutationGuard mutationGuard =
                ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                    dbContext,
                    library,
                    session.Batch,
                    logger
                );
            return await RecoverRootsAsync(
                libraryRoots,
                (record, ct) => GetDbCommitStateAsync(dbContext, record, ct),
                session.Batch,
                logger,
                cancellationToken,
                postCommitHandler,
                mutationGuard
            );
        }
    }

    public static async Task<ChapterMergePendingRecoverySummary> RecoverAllLibrariesAsync(
        ApplicationDbContext dbContext,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<ChapterMergeRecoveryPostCommitRequest, CancellationToken, Task>? postCommitHandler =
            null
    )
    {
        List<Library> libraries = await dbContext
            .Libraries.AsNoTracking()
            .ToListAsync(cancellationToken);
        bool changed = false;
        bool needsAttention = false;
        var results = new List<ChapterMergeRecoveryResult>();
        var conflicts = new List<string>();
        foreach (Library library in libraries)
        {
            try
            {
                ChapterMergePendingRecoverySummary summary = await RecoverLibraryAsync(
                    dbContext,
                    library,
                    logger,
                    cancellationToken,
                    postCommitHandler
                );
                changed |= summary.Changed;
                needsAttention |= summary.NeedsAttention;
                results.AddRange(summary.Results);
                if (summary.ConflictReason is not null)
                {
                    conflicts.Add(summary.ConflictReason);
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
                    "Pending merge journal recovery failed for library {LibraryId} ({LibraryName}); startup will continue.",
                    library.Id,
                    library.Name
                );
                needsAttention = true;
                conflicts.Add($"library {library.Id}: {ex.Message}");
            }
        }

        return new ChapterMergePendingRecoverySummary(
            changed,
            needsAttention,
            results,
            conflicts.Count > 0 ? string.Join("; ", conflicts) : null
        );
    }

    /// <summary>
    ///     Canonical database commit witness for a journal record. Uses a fresh context so a failed
    ///     or ambiguous SaveChanges is resolved from committed database state rather than the
    ///     caller's tracked change set. A merge committed once its recorded operation id is present
    ///     in the merged chapter's OriginalParts; a revert committed once its merged chapter row is
    ///     gone (and not committed while that row still exists). Returns <see cref="ChapterMergeDbCommitState.Unknown" />
    ///     when no independent witness can be read, so recovery never rolls back destructively on an
    ///     ambiguous commit state.
    /// </summary>
    public static async Task<ChapterMergeDbCommitState> GetDbCommitStateAsync(
        ApplicationDbContext? dbContext,
        ChapterMergeJournalRecord record,
        CancellationToken cancellationToken
    )
    {
        if (!ChapterMergeJournal.IsValidOperationId(record.OperationId))
        {
            return ChapterMergeDbCommitState.Unknown;
        }

        ApplicationDbContext? fresh = dbContext is null ? null : TryCreateFreshContext(dbContext);
        if (fresh is null)
        {
            return ChapterMergeDbCommitState.Unknown;
        }

        await using (fresh)
        {
            try
            {
                if (record.Kind == ChapterMergeJournalKind.Revert)
                {
                    if (record.TargetChapterId is not int mergedChapterId)
                    {
                        return
                            record.Phase
                                is ChapterMergeJournalPhase.DbCommitted
                                    or ChapterMergeJournalPhase.Cleanup
                                    or ChapterMergeJournalPhase.Completed
                            ? ChapterMergeDbCommitState.Committed
                            : ChapterMergeDbCommitState.Unknown;
                    }

                    bool rowExists = await fresh
                        .Chapters.AsNoTracking()
                        .AnyAsync(chapter => chapter.Id == mergedChapterId, cancellationToken);
                    return rowExists
                        ? ChapterMergeDbCommitState.NotCommitted
                        : ChapterMergeDbCommitState.Committed;
                }

                IQueryable<MergedChapterInfo> query = fresh
                    .MergedChapterInfos.AsNoTracking()
                    .Include(info => info.Chapter);
                if (record.MangaId is int mangaId)
                {
                    query = query.Where(info => info.Chapter.MangaId == mangaId);
                }
                else if (record.TargetChapterId is int targetChapterId)
                {
                    query = query.Where(info => info.ChapterId == targetChapterId);
                }

                List<MergedChapterInfo> infos = await query.ToListAsync(cancellationToken);
                bool committed = infos.Any(info =>
                    info.OriginalParts is not null
                    && info.OriginalParts.Any(part =>
                        string.Equals(
                            part.OperationId,
                            record.OperationId,
                            StringComparison.Ordinal
                        )
                    )
                );
                return committed
                    ? ChapterMergeDbCommitState.Committed
                    : ChapterMergeDbCommitState.NotCommitted;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return ChapterMergeDbCommitState.Unknown;
            }
        }
    }

    public static ApplicationDbContext? TryCreateFreshDbContext(ApplicationDbContext dbContext) =>
        TryCreateFreshContext(dbContext);

    private static ApplicationDbContext? TryCreateFreshContext(ApplicationDbContext dbContext)
    {
        try
        {
            IDbContextOptions? options = dbContext.GetService<IDbContextOptions>();
            if (options is DbContextOptions<ApplicationDbContext> typed)
            {
                return new ApplicationDbContext(typed);
            }
        }
        catch
        {
            // Fall through to the unavailable result.
        }

        return null;
    }
}
