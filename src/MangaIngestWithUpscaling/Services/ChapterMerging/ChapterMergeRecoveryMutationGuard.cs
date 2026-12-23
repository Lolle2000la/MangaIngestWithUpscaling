using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Shared mutation guard supplied by every production journal recovery path. Before recovery
///     deletes a consumed/prepared file or a merged/upscaled archive, or writes upscaler.json, the
///     guard revalidates the operation against a fresh <see cref="OriginalArchiveIndex" /> under the
///     held (or newly acquired) library mutation gate. Missing, stale, incomplete, uncovered or
///     protected/aliased paths fail closed so the file and journal are preserved for an operator.
/// </summary>
public interface IChapterMergeRecoveryMutationGuard
{
    /// <summary>
    ///     Validates and deletes <paramref name="path" /> through the library mutation boundary.
    ///     Returns the boundary decision; a non-<see cref="ArchiveMutationDecision.Proceed" /> result
    ///     means the file was left untouched.
    /// </summary>
    Task<ArchiveDecision> DeleteAsync(
        ChapterMergeJournalRecord record,
        string path,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Validates <paramref name="path" /> under the library mutation gate as either the target
    ///     chapter's own protected original or a path proven distinct from every recorded original,
    ///     and only then deletes it.
    /// </summary>
    Task<ArchiveDecision> DeleteOwnOrDistinctAsync(
        ChapterMergeJournalRecord record,
        string path,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Validates and moves <paramref name="sourcePath" /> to <paramref name="destinationPath" />
    ///     under the library mutation gate. The source must be proven distinct from every recorded
    ///     original and the destination must be the target chapter's own original or distinct.
    /// </summary>
    Task<ArchiveDecision> MoveFileAsync(
        ChapterMergeJournalRecord record,
        string sourcePath,
        string destinationPath,
        Func<CancellationToken, Task> move,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Validates <paramref name="path" /> against the protected original archive index under the
    ///     library mutation gate and, only when the path is distinct, runs
    ///     <paramref name="write" /> while the chapter gate/permit is held.
    /// </summary>
    Task<ArchiveDecision> WriteFileAsync(
        ChapterMergeJournalRecord record,
        string path,
        Func<CancellationToken, Task> write,
        CancellationToken cancellationToken
    );
}

public sealed record ChapterMergeTargetRowIdentity(
    int ChapterId,
    int MangaId,
    int LibraryId,
    string? RelativePath,
    bool HasTargetEvidence,
    string? FileName = null,
    IReadOnlyList<OriginalChapterPart>? MergedOriginalParts = null,
    DateTime? CreatedAt = null
);

/// <summary>
///     In-memory facts for the journaled writer's immediate pre-commit rollback. The rows are built
///     from the in-memory plan and write request before publish, never from a journal record or a
///     persisted database row; only the guard instance the writer constructs for that rollback
///     trusts them. Recovery from disk always uses the persisted target row loader instead.
/// </summary>
public sealed class ChapterMergeInProcessRollbackContext
{
    private readonly IReadOnlyDictionary<int, ChapterMergeTargetRowIdentity> _rows;

    public ChapterMergeInProcessRollbackContext(IEnumerable<ChapterMergeTargetRowIdentity> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var byChapterId = new Dictionary<int, ChapterMergeTargetRowIdentity>();
        foreach (ChapterMergeTargetRowIdentity row in rows)
        {
            if (row.ChapterId <= 0)
            {
                throw new ArgumentException(
                    "In-process rollback rows require a positive chapter id.",
                    nameof(rows)
                );
            }

            if (!byChapterId.TryAdd(row.ChapterId, row))
            {
                throw new ArgumentException(
                    $"Duplicate in-process rollback row for chapter {row.ChapterId}.",
                    nameof(rows)
                );
            }
        }

        _rows = byChapterId;
    }

    public ChapterMergeTargetRowIdentity? Resolve(int chapterId) =>
        _rows.GetValueOrDefault(chapterId);
}

/// <summary>
///     Mutation guard for merge/revert journal recovery. Recovery from disk trusts only persisted
///     target rows, journal bindings and file hashes; the journaled writer's immediate pre-commit
///     rollback supplies its own in-memory plan facts through
///     <see cref="ChapterMergeInProcessRollbackContext" /> instead.
/// </summary>
/// <remarks>
///     Residual risk: the guard can bind files to recorded roots, paths, names, chapter numbers and
///     content hashes, and can require a restored row to postdate the journal, but it cannot prove
///     database-native provenance. An actor able to write arbitrary files on the library volume and
///     forge timestamps/rows equivalently can still present state indistinguishable from a legitimate
///     operation; preventing that requires provenance or hashes stored in the database itself.
/// </remarks>
public sealed class ChapterMergeRecoveryMutationGuard : IChapterMergeRecoveryMutationGuard
{
    private readonly Func<
        IReadOnlyCollection<string?>,
        CancellationToken,
        Task<OriginalArchiveIndex>
    > _freshIndexLoader;
    private readonly IReadOnlyList<string> _allowedLibraryRoots;
    private readonly bool _filterLibraryRoots;
    private readonly IReadOnlyList<string> _allowedUpscaledLibraryRoots;
    private readonly bool _filterUpscaledRoots;
    private readonly IReadOnlyList<string> _allowedAdditionalRoots;
    private readonly LibraryMutationBatch? _heldBatch;
    private readonly ILogger _logger;
    private readonly Func<
        int,
        CancellationToken,
        Task<ChapterMergeTargetRowIdentity?>
    >? _targetRowLoader;
    private readonly ChapterMergeInProcessRollbackContext? _inProcessRollback;

    /// <summary>
    ///     Tolerance for comparing the restored chapter row's EF-populated creation timestamp with the
    ///     journal creation time. It absorbs coarse database/physical clock granularity and small
    ///     clock skew, while still rejecting an unrelated row that predates the revert attempt by more
    ///     than a second. A forged journal can choose its own recorded timestamp; see the residual-risk
    ///     note in <c>ChapterMergeRecoveryMutationGuard</c> for the remaining provenance limit.
    /// </summary>
    private static readonly TimeSpan RestoredRowCreationSkewTolerance = TimeSpan.FromSeconds(1);

    public ChapterMergeRecoveryMutationGuard(
        Func<
            IReadOnlyCollection<string?>,
            CancellationToken,
            Task<OriginalArchiveIndex>
        > freshIndexLoader,
        LibraryMutationBatch? heldBatch = null,
        ILogger? logger = null,
        IReadOnlyCollection<string?>? allowedLibraryRoots = null,
        IReadOnlyCollection<string?>? allowedAdditionalRoots = null,
        Func<int, CancellationToken, Task<ChapterMergeTargetRowIdentity?>>? targetRowLoader = null,
        IReadOnlyCollection<string?>? allowedUpscaledRoots = null,
        ChapterMergeInProcessRollbackContext? inProcessRollback = null
    )
    {
        ArgumentNullException.ThrowIfNull(freshIndexLoader);
        _freshIndexLoader = freshIndexLoader;
        _heldBatch = heldBatch;
        _logger = logger ?? NullLogger.Instance;
        _filterLibraryRoots = allowedLibraryRoots is not null;
        _allowedLibraryRoots = BuildAllowedRoots(allowedLibraryRoots);
        _filterUpscaledRoots = allowedUpscaledRoots is not null;
        _allowedUpscaledLibraryRoots = BuildAllowedRoots(allowedUpscaledRoots);
        _allowedAdditionalRoots = BuildAllowedRoots(allowedAdditionalRoots);
        _targetRowLoader = targetRowLoader;
        _inProcessRollback = inProcessRollback;
    }

    /// <summary>
    ///     Creates a guard that reloads the library's fresh original archive index from
    ///     <paramref name="dbContext" /> and re-stamps it with the mutation versions captured for the
    ///     roots required by each recovered action. Journal roots are trusted only when they name
    ///     the library's own configured roots or a configured ingest path of that library.
    /// </summary>
    public static ChapterMergeRecoveryMutationGuard CreateForLibrary(
        ApplicationDbContext dbContext,
        Library library,
        LibraryMutationBatch? heldBatch = null,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(library);
        IReadOnlyCollection<string?> allowedLibraryRoots = new string?[]
        {
            library.NotUpscaledLibraryPath,
        };
        IReadOnlyCollection<string?> allowedUpscaledRoots = new string?[]
        {
            library.UpscaledLibraryPath,
        };
        IReadOnlyCollection<string?> allowedAdditionalRoots = LoadConfiguredIngestRoots(
            dbContext,
            library
        );
        return new ChapterMergeRecoveryMutationGuard(
            async (requiredRoots, cancellationToken) =>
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

                if (
                    LibraryMutationValidation.TryValidateVersionedSnapshot(
                        loaded,
                        requiredRoots,
                        heldBatch,
                        out _
                    )
                )
                {
                    return loaded;
                }

                // The load is complete and current here, so re-stamp it with the required roots'
                // mutation versions while sharing its entry storage instead of rebuilding every
                // entry. A null refresh (concurrent invalidation or an unversioned capture) keeps
                // the full rebuild below, exactly as before.
                OriginalArchiveIndex? restamped = loaded.RefreshMutationVersionBaseline(
                    requiredRoots
                );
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
            },
            heldBatch,
            logger,
            allowedLibraryRoots,
            allowedAdditionalRoots,
            CreatePersistedTargetRowLoader(dbContext),
            allowedUpscaledRoots
        );
    }

    private static Func<
        int,
        CancellationToken,
        Task<ChapterMergeTargetRowIdentity?>
    > CreatePersistedTargetRowLoader(ApplicationDbContext dbContext) =>
        async (chapterId, cancellationToken) =>
        {
            try
            {
                var row = await dbContext
                    .Chapters.AsNoTracking()
                    .Where(chapter => chapter.Id == chapterId)
                    .Select(chapter => new
                    {
                        chapter.Id,
                        chapter.MangaId,
                        LibraryId = chapter.Manga.LibraryId,
                        chapter.RelativePath,
                        chapter.FileName,
                        chapter.CreatedAt,
                    })
                    .FirstOrDefaultAsync(cancellationToken);
                if (row is null)
                {
                    return null;
                }

                MergedChapterInfo? mergedInfo = await dbContext
                    .MergedChapterInfos.AsNoTracking()
                    .Where(info => info.ChapterId == chapterId)
                    .FirstOrDefaultAsync(cancellationToken);
                return new ChapterMergeTargetRowIdentity(
                    row.Id,
                    row.MangaId,
                    row.LibraryId,
                    row.RelativePath,
                    mergedInfo is not null,
                    row.FileName,
                    mergedInfo?.OriginalParts,
                    row.CreatedAt
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
        };

    private static IReadOnlyList<string> LoadConfiguredIngestRoots(
        ApplicationDbContext dbContext,
        Library library
    )
    {
        try
        {
            IEnumerable<string> configured;
            if (dbContext.Entry(library).Collection(l => l.IngestPaths).IsLoaded)
            {
                configured = library.IngestPaths.Select(path => path.Path);
            }
            else if (library.Id == 0)
            {
                configured = library.IngestPaths.Select(path => path.Path);
            }
            else
            {
                configured = dbContext
                    .LibraryIngestPaths.AsNoTracking()
                    .Where(path => path.LibraryId == library.Id)
                    .Select(path => path.Path)
                    .ToList();
            }

            return BuildAllowedRoots(configured);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> BuildAllowedRoots(IEnumerable<string?>? roots) =>
        ChapterMergeRootRules.NormalizeRoots(roots);

    private bool IsAllowedRecordRoot(
        string? root,
        IReadOnlyList<string> allowedRoots,
        bool allowAnyWhenUnconfigured
    )
    {
        if (!ChapterMergeRootRules.TryNormalizeRoot(root, out string normalized))
        {
            return false;
        }

        if (allowAnyWhenUnconfigured)
        {
            return true;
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

    /// <summary>
    ///     Validates the journal root declaration against the guard's configured roots. The normal
    ///     library root must name the library's not-upscaled root and never the upscaled root; a
    ///     recorded upscaled root must name the configured upscaled root and be distinct from the
    ///     normal root. Misconfigured or forged journal roots fail closed before any path resolves.
    /// </summary>
    private bool TryValidateRecordRoots(ChapterMergeJournalRecord record, out string? failure)
    {
        failure = null;
        if (!ChapterMergeRootRules.TryNormalizeRoot(record.LibraryRoot, out string normalRoot))
        {
            failure =
                $"the journal library root '{record.LibraryRoot}' is invalid or is a filesystem/volume root";
            return false;
        }

        if (
            _allowedUpscaledLibraryRoots.Any(upscaledRoot =>
                ArchiveFileSafety.RootsAreSame(normalRoot, upscaledRoot)
            )
        )
        {
            failure =
                $"the journal library root '{record.LibraryRoot}' names the upscaled library root, which cannot authorize normal target recovery";
            return false;
        }

        if (
            _filterLibraryRoots
            && !_allowedLibraryRoots.Any(allowedRoot =>
                ArchiveFileSafety.RootsAreSame(normalRoot, allowedRoot)
            )
        )
        {
            failure =
                $"the journal library root '{record.LibraryRoot}' does not match the library's configured not-upscaled root";
            return false;
        }

        string? recordUpscaledRoot = null;
        if (!string.IsNullOrWhiteSpace(record.UpscaledLibraryRoot))
        {
            if (
                !ChapterMergeRootRules.TryNormalizeRoot(
                    record.UpscaledLibraryRoot,
                    out string upscaledRoot
                )
            )
            {
                failure =
                    $"the journal upscaled library root '{record.UpscaledLibraryRoot}' is invalid or is a filesystem/volume root";
                return false;
            }

            if (ArchiveFileSafety.RootsAreSame(upscaledRoot, normalRoot))
            {
                failure =
                    $"the journal upscaled library root '{record.UpscaledLibraryRoot}' aliases the normal library root '{record.LibraryRoot}'";
                return false;
            }

            if (
                _filterUpscaledRoots
                && !_allowedUpscaledLibraryRoots.Any(allowedRoot =>
                    ArchiveFileSafety.RootsAreSame(upscaledRoot, allowedRoot)
                )
            )
            {
                failure =
                    $"the journal upscaled library root '{record.UpscaledLibraryRoot}' does not match the library's configured upscaled root";
                return false;
            }

            recordUpscaledRoot = upscaledRoot;
        }

        if (record.AdditionalRoots is not null)
        {
            var normalizedAdditionalRoots = new List<string>();
            foreach (string? additionalRootValue in record.AdditionalRoots)
            {
                if (
                    !ChapterMergeRootRules.TryNormalizeRoot(
                        additionalRootValue,
                        out string additionalRoot
                    )
                )
                {
                    failure =
                        $"the journal additional root '{additionalRootValue}' is not strictly inside any recorded root (a filesystem/volume root is never accepted)";
                    return false;
                }

                if (ArchiveFileSafety.RootsAreSame(additionalRoot, normalRoot))
                {
                    failure =
                        $"the journal additional root '{additionalRootValue}' aliases the normal library root '{record.LibraryRoot}'";
                    return false;
                }

                if (
                    (
                        recordUpscaledRoot is not null
                        && ArchiveFileSafety.RootsAreSame(additionalRoot, recordUpscaledRoot)
                    )
                    || _allowedUpscaledLibraryRoots.Any(upscaled =>
                        ArchiveFileSafety.RootsAreSame(additionalRoot, upscaled)
                    )
                )
                {
                    failure =
                        $"the journal additional root '{additionalRootValue}' aliases the upscaled library root, which cannot authorize normal consumed-file recovery";
                    return false;
                }

                if (
                    normalizedAdditionalRoots.Any(existing =>
                        ArchiveFileSafety.RootsAreSame(existing, additionalRoot)
                    )
                )
                {
                    failure =
                        $"the journal additional root '{additionalRootValue}' repeats or aliases another journal additional root";
                    return false;
                }

                if (
                    !_allowedAdditionalRoots.Any(allowed =>
                        ArchiveFileSafety.RootsAreSame(additionalRoot, allowed)
                    )
                )
                {
                    failure =
                        $"the journal additional root '{additionalRootValue}' is not strictly inside any recorded root (it is not a configured additional root)";
                    return false;
                }

                normalizedAdditionalRoots.Add(additionalRoot);
            }
        }

        return true;
    }

    public Task<ArchiveDecision> DeleteAsync(
        ChapterMergeJournalRecord record,
        string path,
        CancellationToken cancellationToken
    ) =>
        ExecuteGuardedAsync(
            record,
            [(path, ArchiveMutationProtectionMode.Distinct)],
            null,
            cancellationToken
        );

    public Task<ArchiveDecision> DeleteOwnOrDistinctAsync(
        ChapterMergeJournalRecord record,
        string path,
        CancellationToken cancellationToken
    ) =>
        ExecuteGuardedAsync(
            record,
            [(path, ArchiveMutationProtectionMode.OwnOriginalOrDistinct)],
            null,
            cancellationToken
        );

    public Task<ArchiveDecision> MoveFileAsync(
        ChapterMergeJournalRecord record,
        string sourcePath,
        string destinationPath,
        Func<CancellationToken, Task> move,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(move);
        return ExecuteGuardedAsync(
            record,
            [
                (sourcePath, ArchiveMutationProtectionMode.Distinct),
                (destinationPath, ArchiveMutationProtectionMode.OwnOriginalOrDistinct),
            ],
            move,
            cancellationToken
        );
    }

    private async Task<ArchiveDecision> ExecuteGuardedAsync(
        ChapterMergeJournalRecord record,
        IReadOnlyList<(string Path, ArchiveMutationProtectionMode Mode)> targets,
        Func<CancellationToken, Task>? action,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(record);
        if (targets.Count == 0)
        {
            return Refuse(string.Empty, "no recovery path was supplied");
        }

        if (!TryValidateRecordRoots(record, out string? rootFailure))
        {
            return Refuse(targets[0].Path, rootFailure!);
        }

        var resolved = new List<(
            string Normalized,
            string Root,
            ArchiveMutationProtectionMode Mode
        )>(targets.Count);
        string primaryPath = targets[0].Path;
        foreach ((string path, ArchiveMutationProtectionMode mode) in targets)
        {
            if (
                !TryResolvePath(
                    record,
                    path,
                    out string normalizedPath,
                    out string pathRoot,
                    out string? resolveFailure
                )
            )
            {
                return Refuse(
                    path,
                    resolveFailure ?? "the path is not owned by the recorded roots"
                );
            }

            resolved.Add((normalizedPath, pathRoot, mode));
        }

        string?[] requiredRoots = RequiredRoots(
            record,
            DistinctRoots(resolved.Select(item => item.Root))
        );
        int ownerChapterId = record.TargetChapterId ?? 0;

        if (_heldBatch is not null)
        {
            foreach ((_, string pathRoot, _) in resolved)
            {
                if (!_heldBatch.Covers(pathRoot))
                {
                    return Refuse(
                        primaryPath,
                        $"the held library mutation batch does not cover root '{pathRoot}'"
                    );
                }
            }

            OriginalArchiveIndex? fresh = await LoadCheckedAsync(
                requiredRoots,
                primaryPath,
                cancellationToken
            );
            if (fresh is null)
            {
                return Refuse(
                    primaryPath,
                    "no complete fresh original archive index is available under the held library mutation gate"
                );
            }

            return await ExecuteCoreAsync(
                record,
                _heldBatch,
                fresh,
                resolved,
                requiredRoots,
                ownerChapterId,
                action,
                cancellationToken
            );
        }

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            requiredRoots,
            snapshot: null,
            freshOriginalsLoader: ct => LoadCheckedRequiredAsync(requiredRoots, ct),
            _logger,
            cancellationToken
        );
        if (session is null)
        {
            return Refuse(
                primaryPath,
                "no complete fresh original archive index is available under the library mutation gate"
            );
        }

        await using (session)
        {
            return await ExecuteCoreAsync(
                record,
                session.Batch,
                session.Index,
                resolved,
                requiredRoots,
                ownerChapterId,
                action,
                cancellationToken
            );
        }
    }

    private async Task<ArchiveDecision> ExecuteCoreAsync(
        ChapterMergeJournalRecord record,
        LibraryMutationBatch batch,
        OriginalArchiveIndex fresh,
        IReadOnlyList<(string Normalized, string Root, ArchiveMutationProtectionMode Mode)> targets,
        string?[] requiredRoots,
        int ownerChapterId,
        Func<CancellationToken, Task>? action,
        CancellationToken cancellationToken
    )
    {
        string primaryPath = targets[0].Normalized;
        string[] paths = targets.Select(target => target.Normalized).ToArray();
        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                fresh,
                requiredRoots,
                batch,
                out string? snapshotFailure
            )
        )
        {
            return Refuse(primaryPath, snapshotFailure!);
        }

        using IDisposable chapterGate = await AcquireChapterWriteGateAsync(
            paths,
            cancellationToken
        );
        using IDisposable permit = ArchiveMutationPermit.CreateScope(paths);

        if (
            action is not null
            && targets.Count >= 2
            && !IsRecordedBackupPath(record, targets[0].Normalized)
        )
        {
            return Refuse(
                targets[0].Normalized,
                "the move source is not a backup path recorded in the journal"
            );
        }

        for (int i = 0; i < targets.Count; i++)
        {
            (string normalized, _, ArchiveMutationProtectionMode mode) = targets[i];
            string? backupFailure = await VerifyRecordedBackupContentAsync(
                record,
                normalized,
                requireExisting: action is not null && i == 0,
                cancellationToken
            );
            if (backupFailure is not null)
            {
                return Refuse(normalized, backupFailure);
            }

            ArchiveDecision decision = await EvaluateGuardedTargetAsync(
                record,
                fresh,
                normalized,
                mode,
                ownerChapterId,
                cancellationToken
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                return decision;
            }
        }

        if (action is not null)
        {
            batch.MarkMutationStarting();
            try
            {
                await action(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Refuse(primaryPath, $"the guarded mutation failed: {ex.Message}");
            }
        }
        else
        {
            batch.MarkMutationStarting();
            try
            {
                foreach (string path in paths)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Refuse(primaryPath, $"the guarded delete failed: {ex.Message}");
            }
        }

        fresh.Invalidate();
        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            action is null
                ? $"deleted '{primaryPath}' after validating it against the fresh protected original archive index"
                : $"moved '{primaryPath}' after validating source and destination against the fresh protected original archive index"
        );
    }

    private async Task<ArchiveDecision> EvaluateGuardedTargetAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        ArchiveMutationProtectionMode mode,
        int ownerChapterId,
        CancellationToken cancellationToken
    )
    {
        if (
            !ChapterMergeJournal.TryValidateRecordStagingTempPath(
                record,
                normalizedPath,
                out _,
                out string? stagingFailure
            )
        )
        {
            return Refuse(normalizedPath, stagingFailure!);
        }

        ArchiveDecision decision;
        if (mode == ArchiveMutationProtectionMode.Distinct)
        {
            decision = fresh.Evaluate(
                normalizedPath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                _logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                return decision;
            }

            if (record.Kind == ChapterMergeJournalKind.Revert)
            {
                ArchiveDecision revertDecision = await ValidateRevertMutationAsync(
                    record,
                    fresh,
                    normalizedPath,
                    ownerChapterId,
                    cancellationToken
                );
                if (revertDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    return revertDecision;
                }
            }

            return decision;
        }

        if (mode == ArchiveMutationProtectionMode.OwnOriginal)
        {
            decision = await EvaluateVerifiedOwnOriginalAsync(
                record,
                fresh,
                normalizedPath,
                ownerChapterId,
                cancellationToken
            );
        }
        else
        {
            bool isNormalTarget =
                !string.IsNullOrWhiteSpace(record.TargetFullPath)
                && IsSameNormalizedPath(normalizedPath, record.TargetFullPath);
            bool isUpscaledTarget =
                record.Upscaled is not null
                && !string.IsNullOrWhiteSpace(record.Upscaled.TargetFullPath)
                && IsSameNormalizedPath(normalizedPath, record.Upscaled.TargetFullPath!);

            if (isNormalTarget)
            {
                decision = await EvaluateNormalTargetAsync(
                    record,
                    fresh,
                    normalizedPath,
                    ownerChapterId,
                    cancellationToken
                );
            }
            else if (isUpscaledTarget)
            {
                decision = await EvaluateUpscaledTargetAsync(
                    record,
                    fresh,
                    normalizedPath,
                    ownerChapterId,
                    cancellationToken
                );
            }
            else
            {
                // Only the journal's recorded target path may be mutated as an own original. Any other
                // path passed through an own-or-distinct entry point must be strictly distinct.
                decision = fresh.Evaluate(
                    normalizedPath,
                    ownerChapterId,
                    operationTargetsOwnOriginal: false,
                    _logger
                );
            }
        }

        if (
            decision.Action == ArchiveMutationDecision.Proceed
            && record.Kind == ChapterMergeJournalKind.Revert
        )
        {
            ArchiveDecision revertDecision = await ValidateRevertMutationAsync(
                record,
                fresh,
                normalizedPath,
                ownerChapterId,
                cancellationToken
            );
            if (revertDecision.Action != ArchiveMutationDecision.Proceed)
            {
                return revertDecision;
            }
        }

        return decision;
    }

    private async Task<ArchiveDecision> EvaluateNormalTargetAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        int ownerChapterId,
        CancellationToken cancellationToken
    )
    {
        if (record.Kind == ChapterMergeJournalKind.Revert && !record.TargetPreExisted)
        {
            return Refuse(
                normalizedPath,
                "a revert journal target must record a pre-existing merged archive"
            );
        }

        if (!record.TargetPreExisted)
        {
            // A target recorded as newly created must never resolve to a recorded original: rolling
            // back such a target deletes/replaces a file that existed before the operation.
            ArchiveDecision distinctNew = fresh.Evaluate(
                normalizedPath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                _logger
            );
            if (distinctNew.Action == ArchiveMutationDecision.Proceed)
            {
                return distinctNew;
            }

            return Refuse(
                normalizedPath,
                $"the journal records a new target that is a protected original archive path ({distinctNew.Reason}); refusing own-original rollback"
            );
        }

        if (
            !VerifyTargetBinding(
                record,
                isUpscaled: false,
                normalizedPath,
                out string? bindingFailure
            )
        )
        {
            return Refuse(normalizedPath, bindingFailure!);
        }

        ArchiveDecision own =
            ownerChapterId > 0
                ? fresh.Evaluate(
                    normalizedPath,
                    ownerChapterId,
                    operationTargetsOwnOriginal: true,
                    _logger
                )
                : new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    "the journal does not record the target chapter id required to verify a pre-existing target"
                );
        if (own.Action == ArchiveMutationDecision.Proceed)
        {
            if (
                !await VerifyPersistedTargetRowAsync(
                    record,
                    fresh,
                    normalizedPath,
                    ownerChapterId,
                    isUpscaled: false,
                    cancellationToken
                )
            )
            {
                return Refuse(
                    normalizedPath,
                    "the journal's pre-existing target does not match the persisted target chapter row or a recorded merge member source"
                );
            }

            return own;
        }

        return own;
    }

    private async Task<ArchiveDecision> EvaluateUpscaledTargetAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        int ownerChapterId,
        CancellationToken cancellationToken
    )
    {
        ChapterMergeJournalUpscaledFiles upscaled = record.Upscaled!;
        if (!upscaled.TargetPreExisted)
        {
            if (
                !VerifyNewUpscaledTargetBinding(
                    record,
                    fresh,
                    normalizedPath,
                    ownerChapterId,
                    out string newTargetFailure
                )
            )
            {
                return Refuse(normalizedPath, newTargetFailure);
            }

            ArchiveDecision distinct = fresh.Evaluate(
                normalizedPath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                _logger
            );
            if (distinct.Action == ArchiveMutationDecision.Proceed)
            {
                return distinct;
            }

            return Refuse(
                normalizedPath,
                $"the journal records a new upscaled target that aliases a protected original archive path ({distinct.Reason})"
            );
        }

        if (
            !VerifyTargetBinding(
                record,
                isUpscaled: true,
                normalizedPath,
                out string? bindingFailure
            )
        )
        {
            return Refuse(normalizedPath, bindingFailure!);
        }

        ArchiveDecision distinctUpscaled = fresh.Evaluate(
            normalizedPath,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            _logger
        );
        if (distinctUpscaled.Action != ArchiveMutationDecision.Proceed)
        {
            return distinctUpscaled;
        }

        if (ownerChapterId <= 0)
        {
            return Refuse(
                normalizedPath,
                "the journal does not record the target chapter id required to verify a pre-existing upscaled target"
            );
        }

        if (
            !await VerifyPersistedTargetRowAsync(
                record,
                fresh,
                normalizedPath,
                ownerChapterId,
                isUpscaled: true,
                cancellationToken
            )
        )
        {
            return Refuse(
                normalizedPath,
                "the journal's pre-existing upscaled target does not match the persisted target chapter row or a recorded merge member source"
            );
        }

        return distinctUpscaled;
    }

    private async Task<ArchiveDecision> EvaluateVerifiedOwnOriginalAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        int ownerChapterId,
        CancellationToken cancellationToken
    )
    {
        if (ownerChapterId <= 0)
        {
            return Refuse(normalizedPath, "the journal does not record a target chapter id");
        }

        bool isUpscaledTarget =
            record.Upscaled is not null
            && !string.IsNullOrWhiteSpace(record.Upscaled.TargetFullPath)
            && IsSameNormalizedPath(normalizedPath, record.Upscaled.TargetFullPath!);
        bool isNormalTarget =
            !string.IsNullOrWhiteSpace(record.TargetFullPath)
            && IsSameNormalizedPath(normalizedPath, record.TargetFullPath);
        if (!isNormalTarget && !isUpscaledTarget)
        {
            return Refuse(
                normalizedPath,
                "an own-original recovery mutation is only allowed for the journal's recorded target"
            );
        }

        bool preExisted = isUpscaledTarget
            ? record.Upscaled!.TargetPreExisted
            : record.TargetPreExisted;
        if (!preExisted)
        {
            return Refuse(
                normalizedPath,
                "the journal records a new target and cannot authorize an own-original mutation"
            );
        }

        if (
            !VerifyTargetBinding(
                record,
                isUpscaledTarget,
                normalizedPath,
                out string? bindingFailure
            )
        )
        {
            return Refuse(normalizedPath, bindingFailure!);
        }

        ArchiveDecision own = fresh.Evaluate(
            normalizedPath,
            ownerChapterId,
            operationTargetsOwnOriginal: true,
            _logger
        );
        if (own.Action != ArchiveMutationDecision.Proceed)
        {
            return own;
        }

        if (
            !await VerifyPersistedTargetRowAsync(
                record,
                fresh,
                normalizedPath,
                ownerChapterId,
                isUpscaledTarget,
                cancellationToken
            )
        )
        {
            return Refuse(
                normalizedPath,
                "the journal's pre-existing target does not match the persisted target chapter row or a recorded merge member source"
            );
        }

        return own;
    }

    private static bool VerifyTargetBinding(
        ChapterMergeJournalRecord record,
        bool isUpscaled,
        string normalizedPath,
        out string? failure
    )
    {
        failure = null;
        string? root = isUpscaled
            ? (
                string.IsNullOrWhiteSpace(record.UpscaledLibraryRoot)
                    ? record.LibraryRoot
                    : record.UpscaledLibraryRoot
            )
            : record.LibraryRoot;
        string? backupPath = isUpscaled ? record.Upscaled?.BackupPath : record.BackupPath;
        string? preHash = isUpscaled ? record.Upscaled?.TargetPreHash : record.TargetPreHash;
        string label = isUpscaled ? "upscaled target" : "target";

        if (
            string.IsNullOrWhiteSpace(root)
            || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
        )
        {
            failure = $"the recorded {label} root is missing or invalid";
            return false;
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalizedPath, normalizedRoot))
        {
            failure =
                $"the recorded {label} '{normalizedPath}' is not strictly inside its recorded root '{normalizedRoot}' in both its normalized lexical and symlink-resolved physical paths";
            return false;
        }

        string relative = string.IsNullOrWhiteSpace(record.TargetRelativePath)
            ? Path.GetRelativePath(normalizedRoot, normalizedPath)
            : record.TargetRelativePath;
        if (
            string.IsNullOrWhiteSpace(relative)
            || Path.IsPathRooted(relative)
            || string.Equals(relative, ".", StringComparison.Ordinal)
            || relative.StartsWith("..", StringComparison.Ordinal)
        )
        {
            failure = $"the journal {label} relative path is missing or invalid";
            return false;
        }

        string expectedPath;
        try
        {
            expectedPath = Path.GetFullPath(Path.Combine(normalizedRoot, relative));
        }
        catch
        {
            failure = $"the journal {label} relative path is invalid";
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(expectedPath, out string normalizedExpected)
            || !string.Equals(normalizedExpected, normalizedPath, PathComparison)
        )
        {
            failure =
                $"the recorded {label} '{normalizedPath}' does not match the journal target relative path '{relative}' under '{normalizedRoot}'";
            return false;
        }

        if (string.IsNullOrWhiteSpace(preHash))
        {
            failure = $"the journal {label} pre-hash is missing for a pre-existing target";
            return false;
        }

        if (
            string.IsNullOrWhiteSpace(backupPath)
            || !PhysicalPathResolver.TryNormalizeFullPath(backupPath, out string normalizedBackup)
        )
        {
            failure = $"the journal {label} backup path is missing or invalid";
            return false;
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalizedBackup, normalizedRoot))
        {
            failure =
                $"the journal {label} backup '{normalizedBackup}' is not strictly inside its recorded root '{normalizedRoot}' in both its normalized lexical and symlink-resolved physical paths";
            return false;
        }

        if (
            !string.Equals(
                Path.GetDirectoryName(normalizedBackup),
                Path.GetDirectoryName(normalizedPath),
                PathComparison
            )
        )
        {
            failure =
                $"the journal {label} backup '{normalizedBackup}' is not a sibling of the target '{normalizedPath}'";
            return false;
        }

        if (
            !Path.GetFileName(normalizedBackup)
                .StartsWith(TempSiblingPath.BackupSafetyPrefix, StringComparison.Ordinal)
        )
        {
            failure =
                $"the journal {label} backup '{normalizedBackup}' is not a durable backup artifact name";
            return false;
        }

        if (
            !string.Equals(
                Path.GetExtension(normalizedBackup),
                Path.GetExtension(normalizedPath),
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            failure =
                $"the journal {label} backup '{normalizedBackup}' does not have the target archive extension";
            return false;
        }

        return true;
    }

    private async Task<ChapterMergeTargetRowIdentity?> LoadTargetRowAsync(
        ChapterMergeJournalRecord record,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        if (_inProcessRollback is not null && record.Kind == ChapterMergeJournalKind.Merge)
        {
            return _inProcessRollback.Resolve(chapterId);
        }

        if (_targetRowLoader is null)
        {
            return null;
        }

        try
        {
            return await _targetRowLoader(chapterId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<bool> VerifyPersistedTargetRowAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        int ownerChapterId,
        bool isUpscaled,
        CancellationToken cancellationToken
    )
    {
        if (record.Kind == ChapterMergeJournalKind.Revert)
        {
            ArchiveDecision revertDecision = await ValidateRevertMutationAsync(
                record,
                fresh,
                normalizedPath,
                ownerChapterId,
                cancellationToken
            );
            return revertDecision.Action == ArchiveMutationDecision.Proceed;
        }

        if (_targetRowLoader is null && _inProcessRollback is null)
        {
            return false;
        }

        ChapterMergeTargetRowIdentity? row = await LoadTargetRowAsync(
            record,
            ownerChapterId,
            cancellationToken
        );

        if (row is null || row.ChapterId != ownerChapterId)
        {
            return false;
        }

        if (record.MangaId is int mangaId && mangaId > 0 && row.MangaId != mangaId)
        {
            return false;
        }

        if (record.LibraryId is int libraryId && libraryId > 0 && row.LibraryId != libraryId)
        {
            return false;
        }

        if (
            !ChapterMergeJournal.TryResolveTargetLayout(
                record,
                out string normalizedLibraryRoot,
                out string normalizedNormalTarget,
                out string effectiveRelative,
                out string normalizedTargetRoot,
                out _
            )
        )
        {
            return false;
        }

        if (isUpscaled)
        {
            normalizedTargetRoot = string.IsNullOrWhiteSpace(record.UpscaledLibraryRoot)
                ? normalizedLibraryRoot
                : (
                    ChapterMergeRootRules.TryNormalizeRoot(
                        record.UpscaledLibraryRoot,
                        out string normalizedUpscaled
                    )
                        ? normalizedUpscaled
                        : string.Empty
                );
            if (string.IsNullOrEmpty(normalizedTargetRoot))
            {
                return false;
            }

            string expectedUpscaled;
            try
            {
                expectedUpscaled = Path.GetFullPath(
                    Path.Combine(normalizedTargetRoot, effectiveRelative)
                );
            }
            catch
            {
                return false;
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(
                    expectedUpscaled,
                    out string normalizedExpectedUpscaled
                ) || !string.Equals(normalizedExpectedUpscaled, normalizedPath, PathComparison)
            )
            {
                return false;
            }
        }

        if (
            string.IsNullOrWhiteSpace(row.RelativePath)
            || string.IsNullOrWhiteSpace(row.FileName)
            || !string.Equals(Path.GetFileName(row.RelativePath), row.FileName, PathComparison)
        )
        {
            return false;
        }

        string rowPath;
        try
        {
            rowPath = Path.GetFullPath(Path.Combine(normalizedLibraryRoot, row.RelativePath));
        }
        catch
        {
            return false;
        }

        if (
            !ArchiveFileSafety.RootsAreSame(rowPath, normalizedNormalTarget)
            || !string.Equals(
                Path.GetFileName(rowPath),
                Path.GetFileName(normalizedNormalTarget),
                PathComparison
            )
            || !string.Equals(
                Path.GetFileName(row.RelativePath),
                Path.GetFileName(normalizedNormalTarget),
                PathComparison
            )
        )
        {
            return false;
        }

        if (row.MergedOriginalParts is not null)
        {
            return TryMatchPersistedMergedParts(
                record,
                row.MergedOriginalParts,
                allowExtraMembers: true,
                out _
            );
        }

        (bool baseEvidence, string _) = await HasPersistedBaseInPlaceEvidence(
            record,
            fresh,
            row,
            normalizedLibraryRoot,
            normalizedNormalTarget,
            normalizedPath,
            ownerChapterId,
            isUpscaled,
            cancellationToken
        );
        return baseEvidence;
    }

    private bool VerifyNewUpscaledTargetBinding(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        int ownerChapterId,
        out string failure
    )
    {
        failure = string.Empty;
        if (
            !ChapterMergeJournal.TryResolveTargetLayout(
                record,
                out string normalizedRoot,
                out string normalizedNormalTarget,
                out string targetRelative,
                out string normalizedUpscaledRoot,
                out string? layoutError
            )
        )
        {
            failure = $"the new upscaled target layout is invalid: {layoutError}";
            return false;
        }

        string expectedUpscaledPath;
        try
        {
            expectedUpscaledPath = Path.GetFullPath(
                Path.Combine(normalizedUpscaledRoot, targetRelative)
            );
        }
        catch
        {
            failure = "the new upscaled target relative path is invalid";
            return false;
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                expectedUpscaledPath,
                out string normalizedExpected
            ) || !string.Equals(normalizedExpected, normalizedPath, PathComparison)
        )
        {
            failure =
                $"the new upscaled target '{normalizedPath}' is not bound to the target relative path '{targetRelative}' under the upscaled root";
            return false;
        }

        if (string.IsNullOrWhiteSpace(record.Upscaled?.TargetPostHash))
        {
            failure = "the new upscaled target has no recorded published post-hash";
            return false;
        }

        ArchiveDecision normalDistinct = fresh.Evaluate(
            normalizedNormalTarget,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            _logger
        );
        if (normalDistinct.Action != ArchiveMutationDecision.Proceed)
        {
            failure =
                $"the new upscaled target's normal path '{normalizedNormalTarget}' is still owned by a recorded original archive ({normalDistinct.Reason})";
            return false;
        }

        IReadOnlyList<OriginalChapterPart>? resulting = record.ResultingOriginalParts;
        if (resulting is null || resulting.Count == 0)
        {
            failure = "the new upscaled target has no complete resulting member parts";
            return false;
        }

        bool hasMemberEvidence = false;
        foreach (OriginalChapterPart part in resulting)
        {
            if (!IsCompleteResultingPart(record, part, out failure))
            {
                return false;
            }

            if (part.OriginalChapterId is int memberChapterId && memberChapterId > 0)
            {
                if (
                    !TryResolveMemberPathForRecovery(
                        fresh,
                        normalizedRoot,
                        part,
                        out string memberPath,
                        out failure
                    )
                )
                {
                    return false;
                }

                bool rowFound = fresh.Entries.Any(entry =>
                    entry.ChapterId == memberChapterId
                    && ArchiveFileSafety.RootsAreSame(entry.Path, memberPath)
                );
                if (!rowFound)
                {
                    failure =
                        $"the new upscaled target member part '{part.FileName}' has no persisted chapter row";
                    return false;
                }

                hasMemberEvidence = true;
            }
            else
            {
                hasMemberEvidence = true;
            }
        }

        if (!hasMemberEvidence)
        {
            failure = "the new upscaled target records no persisted or consumed merge member";
            return false;
        }

        return true;
    }

    private bool TryMatchPersistedMergedParts(
        ChapterMergeJournalRecord record,
        IReadOnlyList<OriginalChapterPart> persistedParts,
        bool allowExtraMembers,
        out string failure
    )
    {
        failure = string.Empty;
        if (persistedParts.Count == 0)
        {
            failure = "the persisted merged chapter has no original parts";
            return false;
        }

        IReadOnlyList<OriginalChapterPart>? resulting = record.ResultingOriginalParts;
        if (resulting is null || resulting.Count < persistedParts.Count)
        {
            failure = "the journal has no resulting part list covering the persisted merged parts";
            return false;
        }

        var matchedResultIndices = new HashSet<int>();
        foreach (OriginalChapterPart persisted in persistedParts)
        {
            int matchIndex = -1;
            for (int i = 0; i < resulting.Count; i++)
            {
                if (matchedResultIndices.Contains(i))
                {
                    continue;
                }

                OriginalChapterPart candidate = resulting[i];
                if (!IdentitiesMatch(persisted, candidate))
                {
                    continue;
                }

                if (!PersistedFieldsMatch(persisted, candidate))
                {
                    continue;
                }

                matchIndex = i;
                break;
            }

            if (matchIndex < 0)
            {
                failure =
                    $"the journal resulting parts do not preserve persisted merged part '{persisted.FileName}' ({persisted.ChapterNumber})";
                return false;
            }

            matchedResultIndices.Add(matchIndex);
        }

        if (!allowExtraMembers && matchedResultIndices.Count != resulting.Count)
        {
            failure =
                "the journal resulting parts contain members not present in the persisted merged chapter";
            return false;
        }

        for (int i = 0; i < resulting.Count; i++)
        {
            if (matchedResultIndices.Contains(i))
            {
                continue;
            }

            if (!IsCompleteResultingPart(record, resulting[i], out failure))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IdentitiesMatch(
        OriginalChapterPart persisted,
        OriginalChapterPart candidate
    )
    {
        if (
            string.IsNullOrWhiteSpace(persisted.FileName)
            || string.IsNullOrWhiteSpace(candidate.FileName)
            || !string.Equals(persisted.FileName, candidate.FileName, PathComparison)
        )
        {
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(persisted.ChapterNumber)
            && !string.Equals(
                persisted.ChapterNumber,
                candidate.ChapterNumber,
                StringComparison.Ordinal
            )
        )
        {
            return false;
        }

        return true;
    }

    private static bool PersistedFieldsMatch(
        OriginalChapterPart persisted,
        OriginalChapterPart candidate
    )
    {
        if (
            !string.IsNullOrWhiteSpace(persisted.OriginalRelativePath)
            && !string.Equals(
                persisted.OriginalRelativePath,
                candidate.OriginalRelativePath,
                PathComparison
            )
        )
        {
            return false;
        }

        if (
            persisted.OriginalChapterId is int persistedChapterId
            && persistedChapterId > 0
            && candidate.OriginalChapterId != persistedChapterId
        )
        {
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(persisted.ContentHash)
            && (
                string.IsNullOrWhiteSpace(candidate.ContentHash)
                || !string.Equals(
                    persisted.ContentHash,
                    candidate.ContentHash,
                    StringComparison.OrdinalIgnoreCase
                )
            )
        )
        {
            return false;
        }

        if (persisted.PageNames is not null && persisted.PageNames.Count > 0)
        {
            if (
                candidate.PageNames is null
                || !persisted.PageNames.SequenceEqual(candidate.PageNames, StringComparer.Ordinal)
            )
            {
                return false;
            }
        }

        int persistedCount = persisted.EndPageIndex - persisted.StartPageIndex + 1;
        int candidateCount = candidate.EndPageIndex - candidate.StartPageIndex + 1;
        if (
            persisted.StartPageIndex < 0
            || persisted.EndPageIndex < persisted.StartPageIndex
            || candidate.StartPageIndex < 0
            || candidate.EndPageIndex < candidate.StartPageIndex
            || persistedCount != candidateCount
        )
        {
            return false;
        }

        return true;
    }

    private bool IsCompleteResultingPart(
        ChapterMergeJournalRecord record,
        OriginalChapterPart part,
        out string failure,
        bool isUpscaled = false
    )
    {
        failure = string.Empty;
        if (
            string.IsNullOrWhiteSpace(part.FileName)
            || string.IsNullOrWhiteSpace(part.ChapterNumber)
            || string.IsNullOrWhiteSpace(part.OriginalRelativePath)
            || string.IsNullOrWhiteSpace(part.ContentHash)
            || part.StartPageIndex < 0
            || part.EndPageIndex < part.StartPageIndex
            || (
                part.PageNames is { Count: > 0 }
                && part.PageNames.Count != part.EndPageIndex - part.StartPageIndex + 1
            )
        )
        {
            failure =
                $"a journal resulting part '{part.FileName}' has incomplete member metadata, page range or content hash";
            return false;
        }

        if (part.OriginalChapterId is int chapterId && chapterId > 0)
        {
            return true;
        }

        if (!HasIngestConsumedEvidence(record, part, isUpscaled, out string evidenceFailure))
        {
            failure =
                $"a journal resulting part '{part.FileName}' has no persisted chapter id or matching {(isUpscaled ? "upscaled " : string.Empty)}consumed ingest file{(string.IsNullOrWhiteSpace(evidenceFailure) ? string.Empty : $": {evidenceFailure}")}";
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Binds an ingest-candidate part to a consumed source file of the same role. Normal parts may
    ///     only be proven by <see cref="ChapterMergeJournalRecord.ConsumedFiles" /> under the normal
    ///     library or configured additional roots; upscaled parts only by
    ///     <see cref="ChapterMergeJournalRecord.Upscaled" /> consumed files under the upscaled library or
    ///     configured additional roots. Cross-role entries and roots are rejected.
    /// </summary>
    internal bool HasIngestConsumedEvidence(
        ChapterMergeJournalRecord record,
        OriginalChapterPart part,
        bool isUpscaled,
        out string failure
    )
    {
        failure = string.Empty;
        if (
            string.IsNullOrWhiteSpace(part.ContentHash)
            || string.IsNullOrWhiteSpace(part.FileName)
            || string.IsNullOrWhiteSpace(part.OriginalRelativePath)
            || !PersistedPartChapterNumberMatches(part)
        )
        {
            failure =
                "the part has incomplete file name, chapter number, relative path or content hash";
            return false;
        }

        List<string> allowedRoots = GetConsumedEvidenceAllowedRoots(record, isUpscaled);
        if (allowedRoots.Count == 0)
        {
            failure =
                $"no configured {(isUpscaled ? "upscaled library or additional" : "library or additional")} root can authorize it";
            return false;
        }

        string? expectedLibraryRoot = null;
        if (!isUpscaled)
        {
            if (ChapterMergeRootRules.TryNormalizeRoot(record.LibraryRoot, out string normalRoot))
            {
                expectedLibraryRoot = normalRoot;
            }
        }
        else if (
            ChapterMergeRootRules.TryNormalizeRoot(
                record.UpscaledLibraryRoot,
                out string upscaledRoot
            )
        )
        {
            expectedLibraryRoot = upscaledRoot;
        }

        IReadOnlyList<ChapterMergeJournalConsumedFile> consumedFiles = isUpscaled
            ? record.Upscaled?.ConsumedFiles ?? []
            : record.ConsumedFiles;
        foreach (ChapterMergeJournalConsumedFile consumed in consumedFiles)
        {
            if (
                string.IsNullOrWhiteSpace(consumed.FullPath)
                || string.IsNullOrWhiteSpace(consumed.ContentHash)
                || IsCrossRoleConsumedEntry(consumed, isUpscaled)
                || !string.Equals(
                    consumed.ContentHash,
                    part.ContentHash,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                continue;
            }

            if (
                !string.IsNullOrWhiteSpace(consumed.RelativePath)
                && !string.Equals(consumed.RelativePath, part.OriginalRelativePath, PathComparison)
            )
            {
                continue;
            }

            bool hasSourceRelativePath = !string.IsNullOrWhiteSpace(consumed.SourceRelativePath);
            if (hasSourceRelativePath)
            {
                // A rename rule may change the ingest file name, so the source file's own name
                // need not match the renamed member part. Bind the part identity to the renamed
                // relative path and the recorded source relative path to the physical file below.
                if (
                    !string.Equals(
                        Path.GetFileName(part.OriginalRelativePath),
                        part.FileName,
                        PathComparison
                    )
                )
                {
                    continue;
                }
            }
            else if (
                !string.Equals(Path.GetFileName(consumed.FullPath), part.FileName, PathComparison)
            )
            {
                // Legacy journals without a recorded source relative path keep the original
                // source file name binding.
                continue;
            }

            foreach (string allowedRoot in allowedRoots)
            {
                if (
                    !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                        consumed.FullPath,
                        allowedRoot
                    )
                )
                {
                    continue;
                }

                string actualRelative;
                try
                {
                    actualRelative = Path.GetRelativePath(allowedRoot, consumed.FullPath);
                }
                catch
                {
                    continue;
                }

                bool rootIsLibraryLayout =
                    expectedLibraryRoot is not null
                    && ArchiveFileSafety.RootsAreSame(allowedRoot, expectedLibraryRoot);
                if (hasSourceRelativePath)
                {
                    if (!string.Equals(actualRelative, consumed.SourceRelativePath, PathComparison))
                    {
                        continue;
                    }

                    if (
                        rootIsLibraryLayout
                        && !string.Equals(actualRelative, part.OriginalRelativePath, PathComparison)
                    )
                    {
                        continue;
                    }
                }
                else
                {
                    if (
                        rootIsLibraryLayout
                        && !string.Equals(actualRelative, part.OriginalRelativePath, PathComparison)
                    )
                    {
                        continue;
                    }

                    if (
                        !rootIsLibraryLayout
                        && string.IsNullOrWhiteSpace(consumed.RelativePath)
                        && !string.Equals(actualRelative, part.OriginalRelativePath, PathComparison)
                    )
                    {
                        continue;
                    }
                }

                if (
                    !TryVerifyRegularFileHash(
                        consumed.FullPath,
                        part.ContentHash,
                        $"consumed {(isUpscaled ? "upscaled " : string.Empty)}ingest file for part '{part.FileName}'",
                        out _
                    )
                )
                {
                    continue;
                }

                return true;
            }
        }

        failure =
            $"no {(isUpscaled ? "upscaled " : string.Empty)}consumed file at '{part.OriginalRelativePath}' matches its name, chapter number and content hash under an allowed {(isUpscaled ? "upscaled/additional" : "library/additional")} root";
        return false;
    }

    private List<string> GetConsumedEvidenceAllowedRoots(
        ChapterMergeJournalRecord record,
        bool isUpscaled
    )
    {
        var allowedRoots = new List<string>();
        void AddRoot(string normalized)
        {
            if (!allowedRoots.Any(existing => ArchiveFileSafety.RootsAreSame(existing, normalized)))
            {
                allowedRoots.Add(normalized);
            }
        }

        var excludedRoots = new List<string>();
        void AddExcluded(string? root)
        {
            if (
                ChapterMergeRootRules.TryNormalizeRoot(root, out string normalized)
                && !excludedRoots.Any(existing =>
                    ArchiveFileSafety.RootsAreSame(existing, normalized)
                )
            )
            {
                excludedRoots.Add(normalized);
            }
        }

        if (isUpscaled)
        {
            AddExcluded(record.LibraryRoot);
            foreach (string allowedNormalRoot in _allowedLibraryRoots)
            {
                AddExcluded(allowedNormalRoot);
            }
        }
        else
        {
            AddExcluded(record.UpscaledLibraryRoot);
            foreach (string allowedUpscaledRoot in _allowedUpscaledLibraryRoots)
            {
                AddExcluded(allowedUpscaledRoot);
            }
        }

        bool IsExcluded(string normalized) =>
            excludedRoots.Any(existing => ArchiveFileSafety.RootsAreSame(existing, normalized));

        if (!isUpscaled)
        {
            if (
                ChapterMergeRootRules.TryNormalizeRoot(record.LibraryRoot, out string libraryRoot)
                && !IsExcluded(libraryRoot)
                && (
                    !_filterLibraryRoots
                    || _allowedLibraryRoots.Any(allowed =>
                        ArchiveFileSafety.RootsAreSame(libraryRoot, allowed)
                    )
                )
            )
            {
                AddRoot(libraryRoot);
            }
        }
        else if (
            ChapterMergeRootRules.TryNormalizeRoot(
                record.UpscaledLibraryRoot,
                out string upscaledRoot
            )
            && !IsExcluded(upscaledRoot)
            && (
                !_filterUpscaledRoots
                || _allowedUpscaledLibraryRoots.Any(allowed =>
                    ArchiveFileSafety.RootsAreSame(upscaledRoot, allowed)
                )
            )
        )
        {
            AddRoot(upscaledRoot);
        }

        if (record.AdditionalRoots is not null)
        {
            foreach (string? root in record.AdditionalRoots)
            {
                if (
                    !ChapterMergeRootRules.TryNormalizeRoot(root, out string additionalRoot)
                    || IsExcluded(additionalRoot)
                    || !_allowedAdditionalRoots.Any(allowed =>
                        ArchiveFileSafety.RootsAreSame(allowed, additionalRoot)
                    )
                )
                {
                    continue;
                }

                AddRoot(additionalRoot);
            }
        }

        return allowedRoots;
    }

    private static bool IsCrossRoleConsumedEntry(
        ChapterMergeJournalConsumedFile consumed,
        bool isUpscaled
    )
    {
        if (isUpscaled)
        {
            return consumed.IsUpscaled == false
                || string.Equals(consumed.Role, "OriginalPart", StringComparison.Ordinal)
                || string.Equals(consumed.Role, "TargetRowSource", StringComparison.Ordinal);
        }

        return consumed.IsUpscaled == true
            || string.Equals(consumed.Role, "UpscaledPart", StringComparison.Ordinal)
            || string.Equals(consumed.Role, "OutdatedUpscaledArchive", StringComparison.Ordinal);
    }

    private async Task<(bool Success, string Failure)> HasPersistedBaseInPlaceEvidence(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        ChapterMergeTargetRowIdentity row,
        string normalizedRoot,
        string normalizedNormalTarget,
        string normalizedPath,
        int ownerChapterId,
        bool isUpscaled,
        CancellationToken cancellationToken
    )
    {
        if (row.HasTargetEvidence)
        {
            return (
                false,
                "the persisted base-in-place target chapter row still has merge evidence"
            );
        }

        IReadOnlyList<OriginalChapterPart>? resulting = record.ResultingOriginalParts;
        if (resulting is null || resulting.Count < 2)
        {
            return (
                false,
                "a first base-in-place merge target requires at least two complete resulting member parts"
            );
        }

        if (string.IsNullOrWhiteSpace(record.TargetPreHash))
        {
            return (false, "the journal target pre-hash is missing");
        }

        if (isUpscaled && string.IsNullOrWhiteSpace(record.Upscaled?.TargetPreHash))
        {
            return (false, "the journal upscaled target pre-hash is missing");
        }

        string? rowPath;
        try
        {
            rowPath = Path.GetFullPath(Path.Combine(normalizedRoot, row.RelativePath!));
        }
        catch
        {
            rowPath = null;
        }

        if (rowPath is null || !ArchiveFileSafety.RootsAreSame(rowPath, normalizedNormalTarget))
        {
            return (
                false,
                "the persisted target chapter row does not resolve to the journal target path"
            );
        }

        int targetMemberIndex = -1;
        for (int i = 0; i < resulting.Count; i++)
        {
            OriginalChapterPart part = resulting[i];
            if (part.OriginalChapterId != ownerChapterId)
            {
                continue;
            }

            if (
                !TryResolveMemberPathForRecovery(
                    fresh,
                    normalizedRoot,
                    part,
                    out string memberPath,
                    out string resolveFailure
                )
            )
            {
                return (false, resolveFailure);
            }

            if (!ArchiveFileSafety.RootsAreSame(memberPath, normalizedNormalTarget))
            {
                continue;
            }

            if (targetMemberIndex >= 0)
            {
                return (false, "the journal records more than one target member part");
            }

            targetMemberIndex = i;
        }

        if (targetMemberIndex < 0)
        {
            return (
                false,
                "the journal has no complete resulting part for the persisted base target chapter"
            );
        }

        OriginalChapterPart targetMember = resulting[targetMemberIndex];
        string failure;
        if (!IsCompleteResultingPart(record, targetMember, out failure))
        {
            return (false, failure);
        }

        if (
            !string.Equals(
                targetMember.ContentHash,
                record.TargetPreHash,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return (
                false,
                "the target member part content hash does not match the recorded target pre-hash"
            );
        }

        bool hasOtherMemberEvidence = false;
        for (int i = 0; i < resulting.Count; i++)
        {
            if (i == targetMemberIndex)
            {
                continue;
            }

            OriginalChapterPart part = resulting[i];
            if (!IsCompleteResultingPart(record, part, out failure))
            {
                return (false, failure);
            }

            if (part.OriginalChapterId is int memberChapterId && memberChapterId > 0)
            {
                if (
                    !TryResolveMemberPathForRecovery(
                        fresh,
                        normalizedRoot,
                        part,
                        out string memberPath,
                        out failure
                    )
                )
                {
                    return (false, failure);
                }

                string expectedFileName = Path.GetFileName(memberPath);
                if (
                    !string.Equals(expectedFileName, part.FileName, PathComparison)
                    || !PersistedPartChapterNumberMatches(part)
                )
                {
                    return (
                        false,
                        $"the journal member part '{part.FileName}' does not match its persisted relative path or chapter number"
                    );
                }

                if (!TryChapterBaseMatches(targetMember, part, out failure))
                {
                    return (false, failure);
                }

                bool persistedRowFound = fresh.Entries.Any(entry =>
                    entry.ChapterId == memberChapterId
                    && ArchiveFileSafety.RootsAreSame(entry.Path, memberPath)
                );
                if (persistedRowFound)
                {
                    (bool siblingValid, string siblingFailure) =
                        await VerifyPersistedSiblingMemberAsync(
                            record,
                            part,
                            memberChapterId,
                            memberPath,
                            normalizedRoot,
                            cancellationToken
                        );
                    if (siblingValid)
                    {
                        hasOtherMemberEvidence = true;
                        continue;
                    }

                    if (!HasIngestConsumedEvidence(record, part, isUpscaled: false, out _))
                    {
                        return (
                            false,
                            string.IsNullOrWhiteSpace(siblingFailure)
                                ? "the journal member part has a persisted sibling chapter row that does not match its file hash, path or chapter number"
                                : siblingFailure
                        );
                    }

                    hasOtherMemberEvidence = true;
                    continue;
                }

                if (!HasIngestConsumedEvidence(record, part, isUpscaled: false, out _))
                {
                    return (
                        false,
                        $"the journal member part '{part.FileName}' has no persisted unmerged chapter row at '{part.OriginalRelativePath}'"
                    );
                }

                hasOtherMemberEvidence = true;
            }
            else
            {
                // An ingest candidate has no chapter row until the database commit; its only
                // independent evidence is the matching consumed ingest file under a configured
                // additional root (already checked by IsCompleteResultingPart).
                hasOtherMemberEvidence = true;
            }
        }

        if (!hasOtherMemberEvidence)
        {
            return (
                false,
                "the journal records no persisted or consumed merge member beside the target chapter"
            );
        }

        return (true, string.Empty);
    }

    private async Task<(bool Success, string Failure)> VerifyPersistedSiblingMemberAsync(
        ChapterMergeJournalRecord record,
        OriginalChapterPart part,
        int memberChapterId,
        string memberPath,
        string normalizedRoot,
        CancellationToken cancellationToken
    )
    {
        if (_targetRowLoader is null && _inProcessRollback is null)
        {
            return (
                false,
                $"the journal member part '{part.FileName}' has no persisted unmerged chapter row at '{part.OriginalRelativePath}'"
            );
        }

        ChapterMergeTargetRowIdentity? sibling = await LoadTargetRowAsync(
            record,
            memberChapterId,
            cancellationToken
        );

        if (sibling is null || sibling.ChapterId != memberChapterId)
        {
            return (
                false,
                $"the journal member part '{part.FileName}' has no persisted unmerged chapter row at '{part.OriginalRelativePath}'"
            );
        }

        if (record.MangaId is int mangaId && mangaId > 0 && sibling.MangaId != mangaId)
        {
            return (false, $"the journal member part '{part.FileName}' belongs to another manga");
        }

        if (record.LibraryId is int libraryId && libraryId > 0 && sibling.LibraryId != libraryId)
        {
            return (false, $"the journal member part '{part.FileName}' belongs to another library");
        }

        if (
            string.IsNullOrWhiteSpace(sibling.RelativePath)
            || string.IsNullOrWhiteSpace(sibling.FileName)
            || !string.Equals(
                Path.GetFileName(sibling.RelativePath),
                sibling.FileName,
                PathComparison
            )
            || !string.Equals(sibling.FileName, part.FileName, PathComparison)
        )
        {
            return (
                false,
                $"the journal member part '{part.FileName}' does not match its persisted sibling chapter row path or file name"
            );
        }

        string siblingPath;
        try
        {
            siblingPath = Path.GetFullPath(Path.Combine(normalizedRoot, sibling.RelativePath));
        }
        catch
        {
            return (
                false,
                $"the journal member part '{part.FileName}' persisted sibling chapter path is invalid"
            );
        }

        if (!ArchiveFileSafety.RootsAreSame(siblingPath, memberPath))
        {
            return (
                false,
                $"the journal member part '{part.FileName}' does not match its persisted sibling chapter row path"
            );
        }

        string? storedNumber = ChapterNumberHelper.ExtractChapterNumber(sibling.FileName);
        if (
            storedNumber is null
            || !string.Equals(storedNumber, part.ChapterNumber, StringComparison.Ordinal)
        )
        {
            return (
                false,
                $"the journal member part '{part.FileName}' does not match its persisted sibling chapter number"
            );
        }

        if (sibling.MergedOriginalParts is not null)
        {
            if (
                !TryMatchPersistedMergedParts(
                    record,
                    sibling.MergedOriginalParts,
                    allowExtraMembers: true,
                    out string mergedFailure
                )
            )
            {
                return (
                    false,
                    $"the journal member part '{part.FileName}' does not match its persisted merged sibling parts: {mergedFailure}"
                );
            }

            return (true, string.Empty);
        }

        if (sibling.HasTargetEvidence)
        {
            return (
                false,
                $"the journal member part '{part.FileName}' points at a persisted sibling chapter with incomplete merge evidence"
            );
        }

        if (string.IsNullOrWhiteSpace(part.ContentHash))
        {
            return (
                false,
                $"the journal member part '{part.FileName}' has no recorded content hash for its persisted sibling file"
            );
        }

        return TryVerifyRegularFileHash(
            memberPath,
            part.ContentHash,
            $"journal member part '{part.FileName}' file",
            out string failure
        )
            ? (true, string.Empty)
            : (false, failure);
    }

    private static bool TryChapterBaseMatches(
        OriginalChapterPart targetMember,
        OriginalChapterPart part,
        out string failure
    )
    {
        failure = string.Empty;
        if (
            !ChapterNumberHelper.TryGetBaseNumber(
                targetMember.ChapterNumber,
                out decimal targetBase
            ) || !ChapterNumberHelper.TryGetBaseNumber(part.ChapterNumber, out decimal partBase)
        )
        {
            failure = $"the journal member part '{part.FileName}' has no valid chapter base number";
            return false;
        }

        if (targetBase != partBase)
        {
            failure =
                $"the journal member part '{part.FileName}' chapter number '{part.ChapterNumber}' does not belong to base {ChapterNumberHelper.FormatChapterNumber(targetBase)}";
            return false;
        }

        return true;
    }

    private static bool TryResolveMemberPath(
        string normalizedRoot,
        OriginalChapterPart part,
        out string memberPath,
        out string failure
    )
    {
        memberPath = string.Empty;
        failure = string.Empty;
        try
        {
            string combined = Path.GetFullPath(
                Path.Combine(normalizedRoot, part.OriginalRelativePath!)
            );
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(combined, out memberPath)
                || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(memberPath, normalizedRoot)
            )
            {
                failure =
                    $"the journal member part path '{part.OriginalRelativePath}' is not strictly inside the library root";
                return false;
            }

            return true;
        }
        catch
        {
            failure = $"the journal member part path '{part.OriginalRelativePath}' is invalid";
            return false;
        }
    }

    /// <summary>
    ///     Resolves a journal member's current path, allowing the recorded original relative path to
    ///     be stale after a rename/move only when no current row owns that old path and a persisted
    ///     row with the same chapter id and file name is present under the root.
    /// </summary>
    private static bool TryResolveMemberPathForRecovery(
        OriginalArchiveIndex fresh,
        string normalizedRoot,
        OriginalChapterPart part,
        out string memberPath,
        out string failure
    )
    {
        if (!TryResolveMemberPath(normalizedRoot, part, out memberPath, out failure))
        {
            return false;
        }

        string resolvedOldPath = memberPath;
        bool oldPathOwned = fresh.Entries.Any(entry =>
            ArchiveFileSafety.RootsAreSame(entry.Path, resolvedOldPath)
        );
        if (oldPathOwned)
        {
            return true;
        }

        if (part.OriginalChapterId is not int memberChapterId || memberChapterId <= 0)
        {
            return true;
        }

        var movedEntries = fresh
            .Entries.Where(entry =>
                entry.ChapterId == memberChapterId
                && string.Equals(Path.GetFileName(entry.Path), part.FileName, PathComparison)
                && ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(entry.Path, normalizedRoot)
            )
            .ToList();
        if (movedEntries.Count == 1)
        {
            memberPath = movedEntries[0].Path;
            failure = string.Empty;
        }

        return true;
    }

    private static bool PersistedPartChapterNumberMatches(OriginalChapterPart part)
    {
        string? extracted = ChapterNumberHelper.ExtractChapterNumber(part.FileName);
        return extracted is not null
            && string.Equals(extracted, part.ChapterNumber, StringComparison.Ordinal);
    }

    private async Task<ArchiveDecision> ValidateRevertMutationAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        int ownerChapterId,
        CancellationToken cancellationToken
    )
    {
        if (!ChapterMergeJournal.TryValidateRevertBindings(record, out string? bindingError))
        {
            return Refuse(
                normalizedPath,
                $"the revert journal path/hash binding is invalid: {bindingError}"
            );
        }

        if (!IsRecordedRevertPath(record, normalizedPath))
        {
            return Refuse(
                normalizedPath,
                "the path is not a target, archive, backup, restored part or staging temp recorded by the revert journal"
            );
        }

        ChapterMergeTargetRowIdentity? row = null;
        if (ownerChapterId > 0)
        {
            if (_targetRowLoader is null)
            {
                return Refuse(
                    normalizedPath,
                    "the revert journal does not have a persisted target chapter row witness"
                );
            }

            try
            {
                row = await _targetRowLoader(ownerChapterId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                row = null;
            }
        }

        if (
            !ChapterMergeJournal.TryResolveTargetLayout(
                record,
                out string normalizedRoot,
                out string normalizedNormalTarget,
                out string targetRelative,
                out string normalizedUpscaledRoot,
                out string? layoutError
            )
        )
        {
            return Refuse(
                normalizedPath,
                $"the revert journal target layout is invalid: {layoutError}"
            );
        }

        if (row is not null)
        {
            if (
                row.ChapterId != ownerChapterId
                || !row.HasTargetEvidence
                || row.MergedOriginalParts is null
                || row.MergedOriginalParts.Count == 0
            )
            {
                return Refuse(
                    normalizedPath,
                    "a revert recovery mutation requires a persisted merged target chapter"
                );
            }

            if (record.MangaId is int mangaId && mangaId > 0 && row.MangaId != mangaId)
            {
                return Refuse(normalizedPath, "the revert target chapter belongs to another manga");
            }

            if (record.LibraryId is int libraryId && libraryId > 0 && row.LibraryId != libraryId)
            {
                return Refuse(
                    normalizedPath,
                    "the revert target chapter belongs to another library"
                );
            }

            if (
                string.IsNullOrWhiteSpace(row.RelativePath)
                || string.IsNullOrWhiteSpace(row.FileName)
                || !string.Equals(Path.GetFileName(row.RelativePath), row.FileName, PathComparison)
            )
            {
                return Refuse(
                    normalizedPath,
                    "the persisted revert target chapter row has no matching relative path and file name"
                );
            }

            string rowPath;
            try
            {
                rowPath = Path.GetFullPath(Path.Combine(normalizedRoot, row.RelativePath));
            }
            catch
            {
                return Refuse(
                    normalizedPath,
                    "the persisted revert target chapter path is invalid"
                );
            }

            if (
                !ArchiveFileSafety.RootsAreSame(rowPath, normalizedNormalTarget)
                || !string.Equals(
                    Path.GetFileName(rowPath),
                    Path.GetFileName(normalizedNormalTarget),
                    PathComparison
                )
            )
            {
                return Refuse(
                    normalizedPath,
                    "the persisted revert target chapter row does not match the journal target relative path"
                );
            }

            if (
                !TryMatchPersistedMergedParts(
                    record,
                    row.MergedOriginalParts,
                    allowExtraMembers: false,
                    out string partsFailure
                )
            )
            {
                return Refuse(normalizedPath, partsFailure);
            }

            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"the revert target chapter {ownerChapterId} matches its persisted merged chapter parts"
            );
        }

        // Forward committed revert: the merged chapter row is gone. The target path must be unowned
        // or owned only by the restored base part row this revert created (proven by the journal's
        // resulting parts, the restored in-place hash and the persisted unmerged chapter row).
        ArchiveDecision forwardDecision = await ValidateForwardRevertTargetAsync(
            record,
            fresh,
            normalizedPath,
            normalizedRoot,
            normalizedNormalTarget,
            normalizedUpscaledRoot,
            targetRelative,
            ownerChapterId,
            cancellationToken
        );
        if (forwardDecision.Action != ArchiveMutationDecision.Proceed)
        {
            return forwardDecision;
        }

        if (
            !string.IsNullOrWhiteSpace(record.BackupPath)
            && IsSameNormalizedPath(normalizedPath, record.BackupPath)
        )
        {
            if (string.IsNullOrWhiteSpace(record.TargetPreHash))
            {
                return Refuse(
                    normalizedPath,
                    "the revert target backup has no recorded pre-hash for verification"
                );
            }
        }

        if (
            record.Revert is not null
            && (
                IsSameNormalizedPath(
                    normalizedPath,
                    record.Revert.UpscaledMergedArchivePath ?? string.Empty
                )
                || IsSameNormalizedPath(
                    normalizedPath,
                    record.Revert.UpscaledMergedArchiveBackupPath ?? string.Empty
                )
            )
            && string.IsNullOrWhiteSpace(record.Revert.UpscaledMergedArchiveHash)
        )
        {
            return Refuse(
                normalizedPath,
                "the revert upscaled merged archive has no recorded content hash for verification"
            );
        }

        return forwardDecision;
    }

    private async Task<ArchiveDecision> ValidateForwardRevertTargetAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        string normalizedRoot,
        string normalizedNormalTarget,
        string normalizedUpscaledRoot,
        string targetRelative,
        int ownerChapterId,
        CancellationToken cancellationToken
    )
    {
        ChapterMergeJournalRevertFiles? revert = record.Revert;
        if (revert is null)
        {
            return Refuse(normalizedPath, "the revert journal has no revert file bindings");
        }

        ArchiveDecision normalDecision = await ValidateForwardRevertNormalTargetAsync(
            record,
            fresh,
            normalizedPath,
            normalizedRoot,
            normalizedNormalTarget,
            revert,
            ownerChapterId,
            cancellationToken
        );
        if (normalDecision.Action != ArchiveMutationDecision.Proceed)
        {
            return normalDecision;
        }

        if (!string.IsNullOrWhiteSpace(revert.UpscaledRestoredInPlacePartHash))
        {
            if (string.IsNullOrWhiteSpace(revert.UpscaledMergedArchivePath))
            {
                return Refuse(
                    normalizedPath,
                    "the revert journal records a restored upscaled in-place part without its upscaled merged archive path"
                );
            }

            string expectedUpscaled;
            try
            {
                expectedUpscaled = Path.GetFullPath(
                    Path.Combine(normalizedUpscaledRoot, targetRelative)
                );
            }
            catch
            {
                return Refuse(
                    normalizedPath,
                    "the revert journal upscaled target relative path is invalid"
                );
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(
                    revert.UpscaledMergedArchivePath,
                    out string normalizedUpscaledTarget
                )
                || !PhysicalPathResolver.TryNormalizeFullPath(
                    expectedUpscaled,
                    out string normalizedExpectedUpscaled
                )
                || !string.Equals(
                    normalizedUpscaledTarget,
                    normalizedExpectedUpscaled,
                    PathComparison
                )
                || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                    normalizedUpscaledTarget,
                    normalizedUpscaledRoot
                )
            )
            {
                return Refuse(
                    normalizedPath,
                    "the revert journal upscaled merged archive path is not bound to the target relative path under the upscaled root"
                );
            }

            if (
                !TryFindRestoredInPlaceMember(
                    record,
                    fresh,
                    normalizedRoot,
                    normalizedNormalTarget,
                    out _,
                    out string upscaledMemberFailure
                )
            )
            {
                return Refuse(normalizedPath, upscaledMemberFailure);
            }

            if (
                !TryVerifyRegularFileHash(
                    normalizedUpscaledTarget,
                    revert.UpscaledRestoredInPlacePartHash!,
                    "restored upscaled base part at the upscaled merged archive path",
                    out string upscaledHashFailure
                )
            )
            {
                return Refuse(normalizedPath, upscaledHashFailure);
            }
        }

        return normalDecision;
    }

    private async Task<ArchiveDecision> ValidateForwardRevertNormalTargetAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedPath,
        string normalizedRoot,
        string normalizedNormalTarget,
        ChapterMergeJournalRevertFiles revert,
        int ownerChapterId,
        CancellationToken cancellationToken
    )
    {
        // A non-in-place revert never leaves a restored part at the merged archive's own path: the
        // target must still be strictly distinct from every recorded original archive.
        if (string.IsNullOrWhiteSpace(revert.RestoredInPlacePartHash))
        {
            ArchiveDecision unowned = fresh.Evaluate(
                normalizedNormalTarget,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                _logger
            );
            if (unowned.Action != ArchiveMutationDecision.Proceed)
            {
                return Refuse(
                    normalizedPath,
                    $"the forward revert target '{normalizedNormalTarget}' is still owned by a chapter original archive ({unowned.Reason})"
                );
            }

            return unowned;
        }

        if (
            !TryFindRestoredInPlaceMember(
                record,
                fresh,
                normalizedRoot,
                normalizedNormalTarget,
                out _,
                out string memberFailure
            )
        )
        {
            return Refuse(normalizedPath, memberFailure);
        }

        if (
            !TryVerifyRegularFileHash(
                normalizedNormalTarget,
                revert.RestoredInPlacePartHash,
                "restored base part at the merged archive path",
                out string fileFailure
            )
        )
        {
            return Refuse(normalizedPath, fileFailure);
        }

        var sameEntries = new List<OriginalArchiveEntry>();
        foreach (OriginalArchiveEntry entry in fresh.Entries)
        {
            if (ArchiveFileSafety.IsProvenSameEntry(entry.Path, normalizedNormalTarget))
            {
                sameEntries.Add(entry);
                continue;
            }

            if (ArchiveFileSafety.PathsEqual(entry.Path, normalizedNormalTarget))
            {
                return Refuse(
                    normalizedPath,
                    $"the forward revert target '{normalizedNormalTarget}' has an ambiguous alias with chapter {entry.ChapterId}'s original archive '{entry.Path}'"
                );
            }
        }

        if (sameEntries.Count == 0)
        {
            return Refuse(
                normalizedPath,
                $"the forward revert target '{normalizedNormalTarget}' records a restored in-place part but no persisted restored chapter row owns the target path"
            );
        }

        var restoredChapterIds = new HashSet<int>();
        foreach (OriginalArchiveEntry entry in sameEntries)
        {
            if (entry.ChapterId == ownerChapterId)
            {
                return Refuse(
                    normalizedPath,
                    $"the forward revert target '{normalizedNormalTarget}' is owned by the merged chapter row {ownerChapterId} that must be deleted"
                );
            }

            (bool rowValid, string rowFailure) = await IsRestoredInPlaceTargetRowAsync(
                record,
                entry,
                normalizedRoot,
                normalizedNormalTarget,
                cancellationToken
            );
            if (!rowValid)
            {
                return Refuse(normalizedPath, rowFailure);
            }

            restoredChapterIds.Add(entry.ChapterId);
        }

        // Drop the restored rows' chapters with per-chapter deltas instead of rebuilding the
        // whole entry set. Every dropped id was read from this snapshot's own entries, so a
        // delta can only refuse on an unusable snapshot — which fails closed here rather
        // than evaluating a rebuild that would carry the same defect.
        OriginalArchiveIndex? remainingDelta = fresh;
        foreach (int restoredChapterId in restoredChapterIds)
        {
            remainingDelta = remainingDelta?.TryReplaceChapterEntries(restoredChapterId, []);
            if (remainingDelta is null)
            {
                break;
            }
        }

        if (remainingDelta is null)
        {
            return Refuse(
                normalizedPath,
                $"the forward revert target '{normalizedNormalTarget}' cannot be validated because the restored owner chapters could not be dropped from the current original archive index snapshot"
            );
        }

        OriginalArchiveIndex remaining = remainingDelta;
        ArchiveDecision remainingDecision = remaining.Evaluate(
            normalizedNormalTarget,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            _logger
        );
        if (remainingDecision.Action != ArchiveMutationDecision.Proceed)
        {
            return Refuse(
                normalizedPath,
                $"the forward revert target '{normalizedNormalTarget}' is also owned or aliased by an unrelated chapter original archive ({remainingDecision.Reason})"
            );
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"the forward revert target '{normalizedNormalTarget}' is owned only by the restored base part row created by this revert"
        );
    }

    private async Task<(bool Success, string Failure)> IsRestoredInPlaceTargetRowAsync(
        ChapterMergeJournalRecord record,
        OriginalArchiveEntry entry,
        string normalizedRoot,
        string normalizedNormalTarget,
        CancellationToken cancellationToken
    )
    {
        if (_targetRowLoader is null)
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} cannot be verified without a persisted chapter row loader"
            );
        }

        ChapterMergeTargetRowIdentity? row;
        try
        {
            row = await _targetRowLoader(entry.ChapterId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            row = null;
        }

        if (row is null || row.ChapterId != entry.ChapterId)
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} has no persisted chapter row"
            );
        }

        if (row.HasTargetEvidence)
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} is still a merged chapter with persisted merge evidence"
            );
        }

        if (
            record.CreatedAtUtc == default
            || row.CreatedAt is not DateTime rowCreatedAt
            || rowCreatedAt < record.CreatedAtUtc - RestoredRowCreationSkewTolerance
        )
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} existed before this revert journal was created (row CreatedAt {row.CreatedAt?.ToString("O") ?? "missing"}, journal CreatedAtUtc {record.CreatedAtUtc:O})"
            );
        }

        if (record.MangaId is int mangaId && mangaId > 0 && row.MangaId != mangaId)
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} belongs to another manga"
            );
        }

        if (record.LibraryId is int libraryId && libraryId > 0 && row.LibraryId != libraryId)
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} belongs to another library"
            );
        }

        if (
            string.IsNullOrWhiteSpace(row.RelativePath)
            || string.IsNullOrWhiteSpace(row.FileName)
            || !string.Equals(Path.GetFileName(row.RelativePath), row.FileName, PathComparison)
            || !string.Equals(
                row.FileName,
                Path.GetFileName(normalizedNormalTarget),
                PathComparison
            )
        )
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} has no matching relative path and file name"
            );
        }

        string rowPath;
        try
        {
            rowPath = Path.GetFullPath(Path.Combine(normalizedRoot, row.RelativePath));
        }
        catch
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} path is invalid"
            );
        }

        if (!ArchiveFileSafety.RootsAreSame(rowPath, normalizedNormalTarget))
        {
            return (
                false,
                $"the restored in-place target owner chapter {entry.ChapterId} does not resolve to the journal target path"
            );
        }

        return (true, string.Empty);
    }

    private static bool TryFindRestoredInPlaceMember(
        ChapterMergeJournalRecord record,
        OriginalArchiveIndex fresh,
        string normalizedRoot,
        string normalizedNormalTarget,
        out OriginalChapterPart member,
        out string failure
    )
    {
        member = null!;
        failure = string.Empty;
        IReadOnlyList<OriginalChapterPart>? parts = record.ResultingOriginalParts;
        if (parts is null || parts.Count == 0)
        {
            failure =
                "the revert journal records no resulting original parts for the restored in-place part";
            return false;
        }

        string targetFileName = Path.GetFileName(normalizedNormalTarget);
        OriginalChapterPart? match = null;
        foreach (OriginalChapterPart part in parts)
        {
            if (
                string.IsNullOrWhiteSpace(part.FileName)
                || !string.Equals(part.FileName, targetFileName, PathComparison)
            )
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(part.OriginalRelativePath))
            {
                if (
                    !TryResolveMemberPath(
                        normalizedRoot,
                        part,
                        out string memberPath,
                        out string resolveFailure
                    )
                )
                {
                    failure = resolveFailure;
                    return false;
                }

                if (!string.Equals(Path.GetFileName(memberPath), part.FileName, PathComparison))
                {
                    failure =
                        $"the revert journal restored part '{part.FileName}' original path basename does not match its file name";
                    return false;
                }

                if (!ArchiveFileSafety.RootsAreSame(memberPath, normalizedNormalTarget))
                {
                    // A manga/library rename after the merge moves the files and rows but leaves
                    // the recorded source path stale. Accept the stale path only when nothing
                    // currently owns it and no file remains there; otherwise it may alias another
                    // current chapter, which must stay refused.
                    if (
                        fresh.Entries.Any(entry =>
                            ArchiveFileSafety.RootsAreSame(entry.Path, memberPath)
                        )
                    )
                    {
                        failure =
                            $"the revert journal restored part '{part.FileName}' original path '{part.OriginalRelativePath}' is owned by another current chapter";
                        return false;
                    }

                    if (PathEntryExists(memberPath) || PathEntryIsSymlink(memberPath))
                    {
                        failure =
                            $"the revert journal restored part '{part.FileName}' original path '{part.OriginalRelativePath}' still exists on disk and cannot be treated as stale";
                        return false;
                    }
                }
            }
            else
            {
                try
                {
                    string candidatePath = Path.GetFullPath(
                        Path.Combine(
                            Path.GetDirectoryName(normalizedNormalTarget) ?? normalizedRoot,
                            part.FileName
                        )
                    );
                    if (!PhysicalPathResolver.TryNormalizeFullPath(candidatePath, out string _))
                    {
                        failure =
                            $"the revert journal restored part '{part.FileName}' path is invalid";
                        return false;
                    }
                }
                catch
                {
                    failure = $"the revert journal restored part '{part.FileName}' path is invalid";
                    return false;
                }
            }

            if (!IsCompleteRestoredInPlaceMember(part, out failure))
            {
                return false;
            }

            if (match is not null)
            {
                failure =
                    "the revert journal records more than one resulting part for the restored in-place target";
                return false;
            }

            match = part;
        }

        if (match is null)
        {
            failure =
                "the revert journal has no complete resulting part for the restored in-place target";
            return false;
        }

        member = match;
        return true;
    }

    private static bool PathEntryExists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch
        {
            return true;
        }
    }

    private static bool PathEntryIsSymlink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null
                || new DirectoryInfo(path).LinkTarget is not null;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsCompleteRestoredInPlaceMember(
        OriginalChapterPart part,
        out string failure
    )
    {
        failure = string.Empty;
        bool hasIdentity =
            !string.IsNullOrWhiteSpace(part.OriginalRelativePath)
            || (part.OriginalChapterId is int originalId && originalId > 0);
        if (
            string.IsNullOrWhiteSpace(part.FileName)
            || string.IsNullOrWhiteSpace(part.ChapterNumber)
            || string.IsNullOrWhiteSpace(part.ContentHash)
            || !hasIdentity
            || part.StartPageIndex < 0
            || part.EndPageIndex < part.StartPageIndex
            || (
                part.PageNames is { Count: > 0 }
                && part.PageNames.Count != part.EndPageIndex - part.StartPageIndex + 1
            )
        )
        {
            failure =
                $"the revert journal restored part '{part.FileName}' has incomplete member metadata, page range or content hash";
            return false;
        }

        return true;
    }

    private static bool TryVerifyRegularFileHash(
        string path,
        string expectedHash,
        string label,
        out string failure
    )
    {
        failure = string.Empty;
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            failure = $"the {label} has no recorded content hash for verification";
            return false;
        }

        try
        {
            FileInfo info = new(path);
            if (info.LinkTarget is not null)
            {
                failure = $"the {label} '{path}' is a symbolic link";
                return false;
            }

            if (!info.Exists)
            {
                failure = $"the {label} '{path}' is missing";
                return false;
            }

            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.SequentialScan
            );
            string actualHash = ContentHash.ComputeSha256Hex(stream);
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                failure = $"the {label} '{path}' does not match its recorded content hash";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = $"the {label} '{path}' could not be read: {ex.Message}";
            return false;
        }
    }

    private static bool IsRecordedRevertPath(
        ChapterMergeJournalRecord record,
        string normalizedPath
    )
    {
        if (IsSameNormalizedPath(normalizedPath, record.TargetFullPath))
        {
            return true;
        }

        if (
            !string.IsNullOrWhiteSpace(record.BackupPath)
            && IsSameNormalizedPath(normalizedPath, record.BackupPath)
        )
        {
            return true;
        }

        if (
            !string.IsNullOrWhiteSpace(record.StagingTempPath)
            && IsSameNormalizedPath(normalizedPath, record.StagingTempPath)
        )
        {
            return true;
        }

        ChapterMergeJournalRevertFiles? revert = record.Revert;
        if (revert is null)
        {
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(revert.UpscaledMergedArchivePath)
            && IsSameNormalizedPath(normalizedPath, revert.UpscaledMergedArchivePath)
        )
        {
            return true;
        }

        if (
            !string.IsNullOrWhiteSpace(revert.UpscaledMergedArchiveBackupPath)
            && IsSameNormalizedPath(normalizedPath, revert.UpscaledMergedArchiveBackupPath)
        )
        {
            return true;
        }

        if (
            revert.RestoredParts.Any(part =>
                !string.IsNullOrWhiteSpace(part.FullPath)
                && IsSameNormalizedPath(normalizedPath, part.FullPath)
            )
            || revert.RestoredUpscaledParts.Any(part =>
                !string.IsNullOrWhiteSpace(part.FullPath)
                && IsSameNormalizedPath(normalizedPath, part.FullPath)
            )
            || revert.StagingTempPaths.Any(path =>
                !string.IsNullOrWhiteSpace(path) && IsSameNormalizedPath(normalizedPath, path)
            )
        )
        {
            return true;
        }

        return false;
    }

    /// <summary>
    ///     Verifies a recorded target/upscaled/revert backup's on-disk bytes against its recorded
    ///     content hash before recovery moves or deletes it. Returns null when the path is not a
    ///     recorded backup or when the recorded binding is valid; otherwise returns a refusal reason.
    /// </summary>
    private static async Task<string?> VerifyRecordedBackupContentAsync(
        ChapterMergeJournalRecord record,
        string normalizedPath,
        bool requireExisting,
        CancellationToken cancellationToken
    )
    {
        string? expectedHash = null;
        string label = "backup";
        bool isRecordedBackup = false;
        bool hashBindingRequired = false;
        if (
            !string.IsNullOrWhiteSpace(record.BackupPath)
            && IsSameNormalizedPath(normalizedPath, record.BackupPath)
        )
        {
            isRecordedBackup = true;
            label =
                record.Kind == ChapterMergeJournalKind.Revert
                    ? "revert target backup"
                    : "target backup";
            expectedHash = record.TargetPreHash;
            hashBindingRequired =
                record.Kind == ChapterMergeJournalKind.Revert || record.TargetPreExisted;
        }
        else if (
            record.Upscaled is not null
            && !string.IsNullOrWhiteSpace(record.Upscaled.BackupPath)
            && IsSameNormalizedPath(normalizedPath, record.Upscaled.BackupPath!)
        )
        {
            isRecordedBackup = true;
            label = "upscaled target backup";
            expectedHash = record.Upscaled.TargetPreHash;
            hashBindingRequired = record.Upscaled.TargetPreExisted;
        }
        else if (
            record.Revert is not null
            && !string.IsNullOrWhiteSpace(record.Revert.UpscaledMergedArchiveBackupPath)
            && IsSameNormalizedPath(normalizedPath, record.Revert.UpscaledMergedArchiveBackupPath!)
        )
        {
            isRecordedBackup = true;
            label = "upscaled merged archive backup";
            expectedHash = record.Revert.UpscaledMergedArchiveHash;
            hashBindingRequired = true;
        }

        if (!isRecordedBackup)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            return hashBindingRequired
                ? $"the recorded {label} has no content hash to verify"
                : null;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(normalizedPath);
        }
        catch
        {
            return $"the recorded {label} '{normalizedPath}' could not be inspected";
        }

        if (info.LinkTarget is not null)
        {
            return $"the recorded {label} '{normalizedPath}' is a symbolic link";
        }

        if (!info.Exists)
        {
            return requireExisting ? $"the recorded {label} '{normalizedPath}' is missing" : null;
        }

        string actualHash;
        try
        {
            actualHash = await ContentHash.ComputeSha256HexAsync(normalizedPath, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"the recorded {label} '{normalizedPath}' could not be hashed: {ex.Message}";
        }

        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            return $"the recorded {label} '{normalizedPath}' does not match its recorded content hash";
        }

        return null;
    }

    private static bool IsRecordedBackupPath(
        ChapterMergeJournalRecord record,
        string normalizedSourcePath
    )
    {
        if (
            !string.IsNullOrWhiteSpace(record.BackupPath)
            && IsSameNormalizedPath(normalizedSourcePath, record.BackupPath)
        )
        {
            return true;
        }

        return (
                record.Upscaled is not null
                && !string.IsNullOrWhiteSpace(record.Upscaled.BackupPath)
                && IsSameNormalizedPath(normalizedSourcePath, record.Upscaled.BackupPath!)
            )
            || (
                record.Revert is not null
                && !string.IsNullOrWhiteSpace(record.Revert.UpscaledMergedArchiveBackupPath)
                && IsSameNormalizedPath(
                    normalizedSourcePath,
                    record.Revert.UpscaledMergedArchiveBackupPath!
                )
            );
    }

    private static bool IsSameNormalizedPath(string normalizedPath, string otherPath)
    {
        if (!PhysicalPathResolver.TryNormalizeFullPath(otherPath, out string normalizedOther))
        {
            return false;
        }

        return string.Equals(normalizedPath, normalizedOther, PathComparison);
    }

    private static Task<IDisposable> AcquireChapterWriteGateAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken
    ) => ChapterArchiveWriteGate.AcquireUncoveredAsync(paths, cancellationToken);

    private static string[] DistinctRoots(IEnumerable<string?> roots)
    {
        var distinct = new List<string>();
        foreach (string? root in roots)
        {
            if (
                !string.IsNullOrWhiteSpace(root)
                && !distinct.Any(existing => ArchiveFileSafety.RootsAreSame(existing, root))
            )
            {
                distinct.Add(root);
            }
        }

        return distinct.ToArray();
    }

    public async Task<ArchiveDecision> WriteFileAsync(
        ChapterMergeJournalRecord record,
        string path,
        Func<CancellationToken, Task> write,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(write);
        if (!TryValidateRecordRoots(record, out string? rootFailure))
        {
            return Refuse(path, rootFailure!);
        }

        if (
            !TryResolvePath(
                record,
                path,
                out string normalizedPath,
                out string pathRoot,
                out string? resolveFailure
            )
        )
        {
            return Refuse(path, resolveFailure ?? "the path is not owned by the recorded roots");
        }

        string?[] requiredRoots = RequiredRoots(record, pathRoot);
        if (_heldBatch is not null)
        {
            if (!_heldBatch.Covers(pathRoot))
            {
                return Refuse(
                    path,
                    $"the held library mutation batch does not cover root '{pathRoot}'"
                );
            }

            return await WriteCoreAsync(
                record,
                _heldBatch,
                sessionIndex: null,
                normalizedPath,
                pathRoot,
                requiredRoots,
                write,
                cancellationToken
            );
        }

        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            requiredRoots,
            snapshot: null,
            freshOriginalsLoader: ct => LoadCheckedRequiredAsync(requiredRoots, ct),
            _logger,
            cancellationToken
        );
        if (session is null)
        {
            return Refuse(
                path,
                "no complete fresh original archive index is available under the library mutation gate"
            );
        }

        await using (session)
        {
            return await WriteCoreAsync(
                record,
                session.Batch,
                session.Index,
                normalizedPath,
                pathRoot,
                requiredRoots,
                write,
                cancellationToken
            );
        }
    }

    private async Task<ArchiveDecision> WriteCoreAsync(
        ChapterMergeJournalRecord record,
        LibraryMutationBatch batch,
        OriginalArchiveIndex? sessionIndex,
        string normalizedPath,
        string pathRoot,
        string?[] requiredRoots,
        Func<CancellationToken, Task> write,
        CancellationToken cancellationToken
    )
    {
        if (
            !ChapterMergeJournal.TryValidateRecordStagingTempPath(
                record,
                normalizedPath,
                out _,
                out string? stagingFailure
            )
        )
        {
            return Refuse(normalizedPath, stagingFailure!);
        }

        using IDisposable chapterGate = await AcquireChapterWriteGateAsync(
            [normalizedPath],
            cancellationToken
        );
        using IDisposable permit = ArchiveMutationPermit.CreateScope([normalizedPath]);

        OriginalArchiveIndex? fresh = sessionIndex is not null
            ? sessionIndex
            : await LoadCheckedAsync(requiredRoots, normalizedPath, cancellationToken);
        if (fresh is null)
        {
            return Refuse(
                normalizedPath,
                "no complete fresh original archive index is available under the held library mutation gate"
            );
        }

        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                fresh,
                requiredRoots,
                batch,
                out string? snapshotFailure
            )
        )
        {
            return Refuse(normalizedPath, snapshotFailure!);
        }

        ArchiveDecision decision = fresh.Evaluate(
            normalizedPath,
            record.TargetChapterId ?? 0,
            operationTargetsOwnOriginal: false,
            _logger
        );
        if (decision.Action != ArchiveMutationDecision.Proceed)
        {
            return decision;
        }

        batch.MarkMutationStarting();
        try
        {
            await write(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Refuse(normalizedPath, $"the guarded write failed: {ex.Message}");
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"wrote '{normalizedPath}' after validating it against the fresh protected original archive index"
        );
    }

    private async Task<OriginalArchiveIndex?> LoadCheckedAsync(
        string?[] requiredRoots,
        string path,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex loaded;
        try
        {
            loaded = await _freshIndexLoader(requiredRoots, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Refusing recovery mutation of {Path}: the fresh original archive index loader failed.",
                path
            );
            return null;
        }

        if (
            loaded is null
            || !LibraryMutationValidation.TryValidateVersionedSnapshot(
                loaded,
                requiredRoots,
                _heldBatch,
                out string? reason
            )
        )
        {
            _logger.LogWarning(
                "Refusing recovery mutation of {Path}: a complete fresh versioned original archive index is unavailable ({Reason}). The file was preserved.",
                path,
                loaded is null
                    ? "the loader returned null"
                    : SnapshotFailure(loaded, requiredRoots, _heldBatch)
            );
            return null;
        }

        return loaded;
    }

    private async Task<OriginalArchiveIndex> LoadCheckedRequiredAsync(
        string?[] requiredRoots,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex loaded = await _freshIndexLoader(requiredRoots, cancellationToken);
        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                loaded,
                requiredRoots,
                _heldBatch,
                out string? reason
            )
        )
        {
            throw new InvalidOperationException(
                $"no complete fresh versioned original archive index is available ({reason})."
            );
        }

        return loaded;
    }

    private static string SnapshotFailure(
        OriginalArchiveIndex loaded,
        IReadOnlyCollection<string?> requiredRoots,
        LibraryMutationBatch? knownBatch = null
    )
    {
        LibraryMutationValidation.TryValidateVersionedSnapshot(
            loaded,
            requiredRoots,
            knownBatch,
            out string? reason
        );
        return reason ?? "snapshot is stale or incomplete";
    }

    private bool TryResolvePath(
        ChapterMergeJournalRecord record,
        string path,
        out string normalizedPath,
        out string pathRoot,
        out string? failureReason
    )
    {
        normalizedPath = string.Empty;
        pathRoot = string.Empty;
        failureReason = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            failureReason = "the path is empty or whitespace";
            return false;
        }

        if (
            !Path.IsPathRooted(path)
            || !PhysicalPathResolver.TryNormalizeFullPath(path, out normalizedPath)
        )
        {
            failureReason = $"the path '{path}' is not an absolute valid file system path";
            return false;
        }

        string? matchedRoot = null;
        foreach (string? root in EnumerateRecordRoots(record))
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(root!, out string normalizedRoot)
                || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                    normalizedPath,
                    normalizedRoot
                )
            )
            {
                continue;
            }

            if (matchedRoot is null || normalizedRoot.Length > matchedRoot.Length)
            {
                matchedRoot = normalizedRoot;
            }
            else if (
                normalizedRoot.Length == matchedRoot.Length
                && !string.Equals(normalizedRoot, matchedRoot, PathComparison)
            )
            {
                failureReason =
                    $"the path '{path}' matches more than one recorded root ambiguously";
                return false;
            }
        }

        if (matchedRoot is null)
        {
            failureReason = $"the path '{path}' is not strictly inside any recorded root";
            return false;
        }

        pathRoot = matchedRoot;
        return true;
    }

    private string?[] RequiredRoots(ChapterMergeJournalRecord record, params string?[] pathRoots)
    {
        var roots = new List<string?>();
        foreach (string? root in EnumerateRecordRoots(record).Concat(pathRoots))
        {
            if (
                !string.IsNullOrWhiteSpace(root)
                && !roots.Any(existing => ArchiveFileSafety.RootsAreSame(existing, root))
            )
            {
                roots.Add(root);
            }
        }

        return roots.ToArray();
    }

    private IEnumerable<string?> EnumerateRecordRoots(ChapterMergeJournalRecord record)
    {
        if (
            ChapterMergeRootRules.TryNormalizeRoot(record.LibraryRoot, out string normalRoot)
            && !_allowedUpscaledLibraryRoots.Any(allowedUpscaled =>
                ArchiveFileSafety.RootsAreSame(normalRoot, allowedUpscaled)
            )
            && IsAllowedRecordRoot(
                record.LibraryRoot,
                _allowedLibraryRoots,
                allowAnyWhenUnconfigured: !_filterLibraryRoots
            )
        )
        {
            yield return record.LibraryRoot;
        }

        if (
            IsAllowedRecordRoot(
                record.UpscaledLibraryRoot,
                _allowedUpscaledLibraryRoots,
                allowAnyWhenUnconfigured: !_filterUpscaledRoots
            )
        )
        {
            yield return record.UpscaledLibraryRoot;
        }

        if (record.AdditionalRoots is not null)
        {
            foreach (string? root in record.AdditionalRoots)
            {
                if (
                    IsAllowedRecordRoot(
                        root,
                        _allowedAdditionalRoots,
                        allowAnyWhenUnconfigured: false
                    )
                )
                {
                    yield return root;
                }
            }
        }
    }

    private ArchiveDecision Refuse(string path, string reason)
    {
        string message =
            $"Refusing recovery mutation of '{path}': {reason}. The file was preserved.";
        _logger.LogWarning("{Reason}", message);
        return new ArchiveDecision(ArchiveMutationDecision.Refuse, message);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
