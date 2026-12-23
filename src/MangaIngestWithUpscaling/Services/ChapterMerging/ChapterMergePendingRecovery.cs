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
                && ChapterMergeJournal.EnumerateJournalFilesCached(root).Count > 0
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
                || ChapterMergeJournal.EnumerateJournalFilesInDirectoryCached(directory, root).Count
                    == 0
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
        IReadOnlyList<string> journalPaths = EnumerateJournalPaths(roots, forceRefresh: true);
        return await RecoverJournalPathsAsync(
            journalPaths,
            isDbCommitted,
            heldBatch,
            logger,
            cancellationToken,
            postCommitHandler,
            mutationGuard
        );
    }

    private static async Task<ChapterMergePendingRecoverySummary> RecoverJournalPathsAsync(
        IReadOnlyList<string> journalPaths,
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

        // Run a second, batch-wide cleanup after every journal in the batch has been recovered and
        // deleted: a sibling journal (for example an older one without CreatedDirectories) may
        // remove the last target or journal from a directory created by another journal in this
        // batch, leaving the creator's recorded directories removable only now. Empty-only and
        // strictly-under-root rules still apply, so non-empty or pre-existing directories stay.
        foreach (ChapterMergeRecoveryResult recovery in results)
        {
            if (recovery.Outcome == ChapterMergeRecoveryOutcome.RolledBack)
            {
                ChapterMergeJournalRecovery.CleanupRecordedCreatedEmptyDirectories(
                    recovery.JournalRead.Record,
                    logger
                );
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
    public static IReadOnlyList<string> EnumerateJournalPaths(
        IEnumerable<string?> roots,
        bool forceRefresh = false
    )
    {
        var journalPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            foreach (
                string journal in ChapterMergeJournal.EnumerateJournalFilesCached(
                    root,
                    forceRefresh
                )
            )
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

    internal static async Task<IReadOnlyList<string>> ReadAdditionalRootsFromJournalPathsAsync(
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

        if (LibraryMutationValidation.TryValidateVersionedSnapshot(loaded, requiredRoots, out _))
        {
            return loaded;
        }

        // The load is complete and current here, so re-stamp it with the required roots'
        // mutation versions while sharing its entry storage instead of rebuilding every entry.
        // A null refresh (concurrent invalidation or empty roots) keeps the full rebuild below,
        // exactly as before.
        OriginalArchiveIndex? restamped = loaded.RefreshMutationVersionBaseline(requiredRoots);
        if (restamped is not null)
        {
            return restamped;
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
        // Cheap no-journal fast path: the pre-gate enumeration only chooses the session roots and
        // avoids touching the library gate when nothing is pending. Recovery decisions are always
        // taken from a fresh enumeration under the held gate below.
        IReadOnlyList<string> initialJournalPaths = EnumerateJournalPaths(
            libraryRoots,
            forceRefresh: true
        );
        if (initialJournalPaths.Count == 0)
        {
            return ChapterMergePendingRecoverySummary.Empty;
        }

        IReadOnlyList<string> configuredIngestRoots = await LoadConfiguredIngestRootsAsync(
            dbContext,
            library,
            cancellationToken
        );
        IReadOnlyList<string> allowedAdditionalRoots = BuildAllowedRoots(configuredIngestRoots);
        IReadOnlyList<string> initialAdditionalRoots =
            await ReadAdditionalRootsFromJournalPathsAsync(
                initialJournalPaths,
                allowedAdditionalRoots,
                cancellationToken
            );
        string?[] sessionRoots = CombineRoots(libraryRoots, initialAdditionalRoots);

        const int maxSessionAcquisitionAttempts = 4;
        for (int attempt = 0; attempt < maxSessionAcquisitionAttempts; attempt++)
        {
            string?[] attemptRoots = sessionRoots;
            LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
                attemptRoots,
                snapshot: null,
                freshOriginalsLoader: ct =>
                    LoadFreshRecoveryIndexAsync(dbContext, library, attemptRoots, ct),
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
                // The gate wait above may have outlived the journal files the pre-gate scan saw: the
                // previous holder can finish its journal and leave another one behind. Re-enumerate
                // under the held gate so recovery never acts on a stale list.
                IReadOnlyList<string> journalPaths = EnumerateJournalPaths(
                    libraryRoots,
                    forceRefresh: true
                );
                if (journalPaths.Count == 0)
                {
                    return ChapterMergePendingRecoverySummary.Empty;
                }

                IReadOnlyList<string> additionalRoots =
                    await ReadAdditionalRootsFromJournalPathsAsync(
                        journalPaths,
                        allowedAdditionalRoots,
                        cancellationToken
                    );
                string?[] requiredRoots = CombineRoots(libraryRoots, additionalRoots);
                if (!session.Batch.CoversAll(requiredRoots))
                {
                    string?[] combinedRoots = CombineRoots(sessionRoots, requiredRoots);
                    if (attempt + 1 >= maxSessionAcquisitionAttempts)
                    {
                        return new ChapterMergePendingRecoverySummary(
                            false,
                            true,
                            [],
                            $"pending merge journals discovered under the held library mutation gate require roots not covered by the acquired session batch after {maxSessionAcquisitionAttempts} attempts; journals and files were left untouched"
                        );
                    }

                    sessionRoots = combinedRoots;
                    continue;
                }

                ChapterMergeRecoveryMutationGuard mutationGuard =
                    ChapterMergeRecoveryMutationGuard.CreateForLibrary(
                        dbContext,
                        library,
                        session.Batch,
                        logger
                    );
                return await RecoverJournalPathsAsync(
                    journalPaths,
                    (record, ct) => GetDbCommitStateAsync(dbContext, record, ct),
                    session.Batch,
                    logger,
                    cancellationToken,
                    postCommitHandler,
                    mutationGuard
                );
            }
        }

        return new ChapterMergePendingRecoverySummary(
            false,
            true,
            [],
            "pending merge journal recovery could not acquire a session covering every discovered journal root"
        );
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

        // Belt-and-suspenders batch cleanup across every library recovered above, matching the
        // per-library batch pass so a shared created directory is reclaimed after all journals and
        // targets are gone regardless of recovery order.
        foreach (ChapterMergeRecoveryResult recovery in results)
        {
            if (recovery.Outcome == ChapterMergeRecoveryOutcome.RolledBack)
            {
                ChapterMergeJournalRecovery.CleanupRecordedCreatedEmptyDirectories(
                    recovery.JournalRead.Record,
                    logger
                );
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
                    return await GetRevertDbCommitStateAsync(fresh, record, cancellationToken);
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

    private static async Task<ChapterMergeDbCommitState> GetRevertDbCommitStateAsync(
        ApplicationDbContext fresh,
        ChapterMergeJournalRecord record,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<OriginalChapterPart>? parts = record.ResultingOriginalParts;
        if (parts is null || parts.Count == 0 || record.CreatedAtUtc == default)
        {
            // A revert commit cannot be witnessed independently without the restored part set and
            // the journal creation time the restored rows must postdate.
            return ChapterMergeDbCommitState.Unknown;
        }

        if (
            !ChapterMergeJournal.TryResolveTargetLayout(
                record,
                out _,
                out _,
                out string targetRelative,
                out _,
                out _
            )
        )
        {
            return ChapterMergeDbCommitState.Unknown;
        }

        if (record.TargetChapterId is int mergedChapterId)
        {
            bool mergedRowExists = await fresh
                .Chapters.AsNoTracking()
                .AnyAsync(chapter => chapter.Id == mergedChapterId, cancellationToken);
            if (mergedRowExists)
            {
                return ChapterMergeDbCommitState.NotCommitted;
            }
        }
        else if (
            record.Phase
            is not (
                ChapterMergeJournalPhase.DbCommitted
                or ChapterMergeJournalPhase.Cleanup
                or ChapterMergeJournalPhase.Completed
            )
        )
        {
            // Without the target chapter id the absence of the merged row cannot be observed, so
            // only a committed phase plus complete restored-row evidence can prove the commit.
            return ChapterMergeDbCommitState.Unknown;
        }

        string targetDirectory = Path.GetDirectoryName(targetRelative) ?? string.Empty;
        var expected = new List<(string FileName, string RelativePath)>(parts.Count);
        var expectedFileNames = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (OriginalChapterPart part in parts)
        {
            if (
                string.IsNullOrWhiteSpace(part.FileName)
                || !string.Equals(Path.GetFileName(part.FileName), part.FileName, pathComparison)
                || part.FileName.IndexOfAny(['/', '\\']) >= 0
                || !expectedFileNames.Add(part.FileName)
            )
            {
                return ChapterMergeDbCommitState.Unknown;
            }

            string relative = string.IsNullOrEmpty(targetDirectory)
                ? part.FileName
                : Path.Combine(targetDirectory, part.FileName);
            expected.Add((part.FileName, NormalizeRecoveryRelativePath(relative)));
        }

        int? mangaId =
            record.MangaId is int recordMangaId && recordMangaId > 0 ? recordMangaId : null;
        int? libraryId =
            record.LibraryId is int recordLibraryId && recordLibraryId > 0 ? recordLibraryId : null;
        if (mangaId is null && libraryId is null)
        {
            return ChapterMergeDbCommitState.Unknown;
        }

        IQueryable<Chapter> query = fresh.Chapters.AsNoTracking();
        if (mangaId is int requiredMangaId)
        {
            query = query.Where(chapter => chapter.MangaId == requiredMangaId);
        }

        if (libraryId is int requiredLibraryId)
        {
            query = query.Where(chapter => chapter.Manga.LibraryId == requiredLibraryId);
        }

        string[] names = expectedFileNames.ToArray();
        List<RestoredRowCandidate> rows = await query
            .Where(chapter => names.Contains(chapter.FileName))
            .Select(chapter => new RestoredRowCandidate(
                chapter.Id,
                chapter.MangaId,
                chapter.Manga.LibraryId,
                chapter.FileName,
                chapter.RelativePath,
                chapter.CreatedAt
            ))
            .ToListAsync(cancellationToken);
        if (rows.Count != expected.Count)
        {
            return ChapterMergeDbCommitState.Unknown;
        }

        HashSet<int> rowIds = rows.Select(row => row.ChapterId).ToHashSet();
        bool hasMergedEvidenceRow = await fresh
            .MergedChapterInfos.AsNoTracking()
            .AnyAsync(info => rowIds.Contains(info.ChapterId), cancellationToken);
        if (hasMergedEvidenceRow)
        {
            return ChapterMergeDbCommitState.Unknown;
        }

        DateTime minimumCreatedAt = record.CreatedAtUtc - RestoredRowCreationSkewTolerance;
        var matchedRowIds = new HashSet<int>();
        foreach ((string fileName, string relativePath) in expected)
        {
            List<RestoredRowCandidate> matches = rows.Where(row =>
                    string.Equals(row.FileName, fileName, pathComparison)
                    && string.Equals(
                        NormalizeRecoveryRelativePath(row.RelativePath),
                        relativePath,
                        pathComparison
                    )
                )
                .ToList();
            if (matches.Count != 1)
            {
                return ChapterMergeDbCommitState.Unknown;
            }

            RestoredRowCandidate match = matches[0];
            if (
                match.CreatedAt is not DateTime createdAt
                || createdAt < minimumCreatedAt
                || (mangaId is int expectedMangaId && match.MangaId != expectedMangaId)
                || (libraryId is int expectedLibraryId && match.LibraryId != expectedLibraryId)
                || !matchedRowIds.Add(match.ChapterId)
            )
            {
                return ChapterMergeDbCommitState.Unknown;
            }
        }

        if (matchedRowIds.Count != rows.Count)
        {
            return ChapterMergeDbCommitState.Unknown;
        }

        return ChapterMergeDbCommitState.Committed;
    }

    private static string NormalizeRecoveryRelativePath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static readonly TimeSpan RestoredRowCreationSkewTolerance = TimeSpan.FromSeconds(1);

    private sealed record RestoredRowCandidate(
        int ChapterId,
        int MangaId,
        int LibraryId,
        string FileName,
        string RelativePath,
        DateTime? CreatedAt
    );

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
