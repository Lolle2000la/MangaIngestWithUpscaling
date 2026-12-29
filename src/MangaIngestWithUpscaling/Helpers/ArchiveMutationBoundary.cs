using System.Security.Cryptography;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>Structured outcome of ensuring a chapter archive's series metadata.</summary>
public enum MetadataEnsureStatus
{
    /// <summary>The archive already carried the expected series and corrected chapter number.</summary>
    AlreadyCorrect,

    /// <summary>Metadata was rewritten through the metadata handling service.</summary>
    Updated,

    /// <summary>Metadata was not changed; see <see cref="MetadataEnsureResult.Reason" />.</summary>
    Failed,
}

/// <summary>
/// Structured metadata ensure result. Only <see cref="MetadataEnsureStatus.AlreadyCorrect" /> and
/// <see cref="MetadataEnsureStatus.Updated" /> mean the archive's metadata is now known to be
/// correct; a null task/result or exception is <see cref="MetadataEnsureStatus.Failed" />.
/// </summary>
public readonly record struct MetadataEnsureResult(MetadataEnsureStatus Status, string? Reason)
{
    public bool IsSatisfied =>
        Status is MetadataEnsureStatus.AlreadyCorrect or MetadataEnsureStatus.Updated;

    public bool Succeeded => IsSatisfied;

    public static MetadataEnsureResult AlreadyCorrect(string? reason = null) =>
        new(
            MetadataEnsureStatus.AlreadyCorrect,
            reason ?? "metadata already matches the expected series"
        );

    public static MetadataEnsureResult Updated(string? reason = null) =>
        new(MetadataEnsureStatus.Updated, reason ?? "series metadata updated");

    public static MetadataEnsureResult Failed(string reason) =>
        new(
            MetadataEnsureStatus.Failed,
            string.IsNullOrWhiteSpace(reason) ? "metadata update failed" : reason
        );
}

/// <summary>Outcome of reconciling/publishing a staged upscaled archive.</summary>
public enum UpscaledReconciliationStatus
{
    Success,
    AlreadySatisfied,
    Refused,
    NeedsRecovery,
}

/// <summary>
/// Structured result of publishing/reconciling an upscaled archive. Satisfied results carry a
/// non-null <see cref="FinalPath" />; refused/recovery results carry no final path and a reason.
/// <see cref="RecoveryPath" /> names a preserved staging/backup artifact when one exists.
/// </summary>
public sealed record UpscaledFileReconciliationResult
{
    private UpscaledFileReconciliationResult(
        UpscaledReconciliationStatus status,
        string? finalPath,
        string? reason,
        string? recoveryPath
    )
    {
        if (
            status
            is UpscaledReconciliationStatus.Success
                or UpscaledReconciliationStatus.AlreadySatisfied
        )
        {
            if (string.IsNullOrWhiteSpace(finalPath))
            {
                throw new ArgumentException(
                    "A satisfied reconciliation result requires a final path.",
                    nameof(finalPath)
                );
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                throw new ArgumentException(
                    "A non-satisfied reconciliation result requires a reason.",
                    nameof(reason)
                );
            }

            if (!string.IsNullOrWhiteSpace(finalPath))
            {
                throw new ArgumentException(
                    "A non-satisfied reconciliation result cannot carry a final path.",
                    nameof(finalPath)
                );
            }
        }

        Status = status;
        FinalPath = finalPath;
        Reason = reason;
        RecoveryPath = recoveryPath;
    }

    public UpscaledReconciliationStatus Status { get; }

    public string? FinalPath { get; }

    public string? Reason { get; }

    public string? RecoveryPath { get; }

    public bool IsSatisfied =>
        Status
            is UpscaledReconciliationStatus.Success
                or UpscaledReconciliationStatus.AlreadySatisfied;

    public bool RecoveryNeeded => Status == UpscaledReconciliationStatus.NeedsRecovery;

    public static UpscaledFileReconciliationResult Success(
        string finalPath,
        string? reason = null,
        string? recoveryPath = null
    ) => new(UpscaledReconciliationStatus.Success, finalPath, reason, recoveryPath);

    public static UpscaledFileReconciliationResult AlreadySatisfied(
        string finalPath,
        string? reason = null,
        string? recoveryPath = null
    ) => new(UpscaledReconciliationStatus.AlreadySatisfied, finalPath, reason, recoveryPath);

    public static UpscaledFileReconciliationResult Refused(
        string reason,
        string? recoveryPath = null
    ) => new(UpscaledReconciliationStatus.Refused, null, reason, recoveryPath);

    public static UpscaledFileReconciliationResult NeedsRecovery(
        string reason,
        string? recoveryPath = null
    ) => new(UpscaledReconciliationStatus.NeedsRecovery, null, reason, recoveryPath);
}

/// <summary>Decision a caller makes about an existing destination archive during publish.</summary>
public enum ArchivePublishTargetAction
{
    /// <summary>No action was chosen; the boundary refuses without overwriting anything.</summary>
    None,

    /// <summary>The existing destination already holds the intended result; adopt it.</summary>
    AdoptExisting,

    /// <summary>Keep the existing destination and preserve the new archive at a durable staged path.</summary>
    PreserveAndStage,

    /// <summary>The existing destination was verified as a previous archive safe to replace after backup.</summary>
    ReplaceVerifiedPrevious,
}

/// <summary>Classification of an existing destination target returned inside the publish boundary.</summary>
public sealed record ArchivePublishTargetDecision(ArchivePublishTargetAction Action, string? Reason)
{
    public static ArchivePublishTargetDecision AdoptExisting(string? reason = null) =>
        new(ArchivePublishTargetAction.AdoptExisting, reason);

    public static ArchivePublishTargetDecision PreserveAndStage(string? reason = null) =>
        new(ArchivePublishTargetAction.PreserveAndStage, reason);

    public static ArchivePublishTargetDecision ReplaceVerifiedPrevious(string? reason = null) =>
        new(ArchivePublishTargetAction.ReplaceVerifiedPrevious, reason);
}

/// <summary>How a boundary evaluates a path against the protected original archive index.</summary>
public enum ArchiveMutationProtectionMode
{
    /// <summary>The path must be proven distinct from every recorded original archive path.</summary>
    Distinct,

    /// <summary>The path must be proven to be the owner chapter's own original archive.</summary>
    OwnOriginal,

    /// <summary>
    ///     The path is allowed when it is the owner chapter's own original archive or when it is
    ///     proven distinct from every recorded original archive path.
    /// </summary>
    OwnOriginalOrDistinct,
}

/// <summary>
///     Loads a fresh original archive index while the boundary holds its gates: under the chapter
///     path gate during the owned-batch staging phase, and under both gates when the owned-batch
///     flow reloads after re-acquiring the library gate, or in the held-batch inline flow.
/// </summary>
public delegate Task<OriginalArchiveIndex> FreshOriginalArchiveIndexLoader(
    CancellationToken cancellationToken
);

/// <summary>Request to publish a staged archive into its final destination path.</summary>
public sealed record ArchivePublishRequest(
    string StagedPath,
    string DestinationPath,
    string LibraryRoot,
    OriginalArchiveIndex ProtectedOriginals,
    int OwnerChapterId,
    Func<string, CancellationToken, Task<ArchivePublishTargetDecision>> ClassifyExistingTargetAsync,
    FreshOriginalArchiveIndexLoader? FreshOriginalsLoader = null,
    LibraryMutationScope MutationScope = LibraryMutationScope.OriginalArchivePaths
);

/// <summary>
/// Exclusive gate + mutation permit acquired for a fixed path set. Disposing releases the permit
/// before releasing the gate, so a nested metadata/JSON writer covered by the permit can skip
/// re-acquiring a gate the boundary already owns.
/// </summary>
public sealed class ArchiveMutationLease : IDisposable, IAsyncDisposable
{
    private readonly IDisposable _gate;
    private IDisposable? _permit;
    private int _disposed;

    internal ArchiveMutationLease(IDisposable gate, IDisposable permit)
    {
        _gate = gate;
        _permit = permit;
    }

    internal IDisposable PermitScope =>
        _permit ?? throw new ObjectDisposedException(nameof(ArchiveMutationLease));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _permit?.Dispose();
        }
        finally
        {
            _permit = null;
            _gate.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Single mutation boundary for archive operations: validates paths, evaluates original-archive
/// protection, acquires the alias-aware exclusive chapter write gate plus a permit for a fixed set
/// of paths, re-evaluates protection under the lock, performs the mutation, verifies the resulting
/// state, and reports structured outcomes. Operations never overwrite an existing path without an
/// explicit verified action, and a refusal leaves every archive untouched.
/// </summary>
public static class ArchiveMutationBoundary
{
    /// <summary>
    /// Ensures the archive at <paramref name="filePath" /> carries <paramref name="expectedSeries" />
    /// and a corrected chapter number, under the exclusive gate for that file. If
    /// <paramref name="protectedOriginals" /> is provided, the path is evaluated before and again
    /// inside the lock (using <paramref name="ownerChapterId" />, defaulting to 0, and
    /// <paramref name="operationTargetsOwnOriginal" />); a refusal returns
    /// <see cref="MetadataEnsureStatus.Failed" /> without writing. A metadata read returning a null
    /// task/result or throwing is <see cref="MetadataEnsureStatus.Failed" />, never success, and
    /// leaves the archive untouched. A null write task or write exception is likewise Failed. When
    /// <paramref name="freshOriginalsLoader" /> is supplied it runs under the path gate/permit and
    /// replaces <paramref name="protectedOriginals" /> for the under-lock evaluation; a null,
    /// incomplete or stale result fails without writing.
    /// </summary>
    /// <remarks>
    ///     A library root is required so metadata writes are serialised by the library mutation
    ///     gate: callers supply <paramref name="libraryRoots" /> or a
    ///     <paramref name="heldLibraryMutationBatch" /> whose valid roots supply coverage context;
    ///     without either this helper refuses before any write. The protected/fresh index is
    ///     validated as a versioned, current, root-covering snapshot and the library mutation gate
    ///     is acquired before the chapter path gate; the mutation version is published on dispose
    ///     only when a metadata write actually began. A caller that already holds a matching
    ///     <see cref="LibraryMutationBatch" /> passes it as
    ///     <paramref name="heldLibraryMutationBatch" /> so nested metadata writes share the batch
    ///     without re-acquiring the non-reentrant library gate. When no batch is held this boundary
    ///     owns one and stages the rewrite outside the library gate: the read/diff and the sibling
    ///     copy/ZIP update run under the chapter path gate only, the chapter gate is then released,
    ///     the library gate is acquired, and the chapter gate is reacquired for a short
    ///     revalidate/publish/readback window — the library gate is never acquired while a chapter
    ///     gate or permit is held, so the lock order stays library gate -> chapter path gate ->
    ///     permit. External writers can still race the
    ///     filesystem; in-process writers must cooperate by using this boundary and library gate.
    /// </remarks>
    public static async Task<MetadataEnsureResult> EnsureSeriesMetadataAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        CancellationToken cancellationToken = default,
        OriginalArchiveIndex? protectedOriginals = null,
        int? ownerChapterId = null,
        bool operationTargetsOwnOriginal = false,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader = null,
        IReadOnlyCollection<string>? libraryRoots = null,
        LibraryMutationBatch? heldLibraryMutationBatch = null,
        ExtractedMetadata? existingMetadata = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        if (metadataHandling is null)
        {
            return MetadataEnsureResult.Failed("the metadata handling service is null");
        }

        if (
            string.IsNullOrWhiteSpace(filePath)
            || !PhysicalPathResolver.TryNormalizeFullPath(filePath, out string normalizedPath)
        )
        {
            return MetadataEnsureResult.Failed(
                $"the archive path '{filePath}' is empty or invalid"
            );
        }

        if (string.IsNullOrWhiteSpace(expectedSeries))
        {
            return MetadataEnsureResult.Failed(
                "the expected series is empty or whitespace; refusing to rewrite metadata"
            );
        }

        IReadOnlyCollection<string> roots = ResolveMetadataLibraryRoots(
            libraryRoots,
            heldLibraryMutationBatch
        );
        if (roots.Count == 0)
        {
            effectiveLogger.LogWarning(
                "Refusing to ensure metadata for {FilePath}: {Reason}",
                normalizedPath,
                MissingMetadataLibraryRootReason
            );
            return MetadataEnsureResult.Failed(MissingMetadataLibraryRootReason);
        }

        int owner = ownerChapterId ?? 0;
        // A fresh loader supplies the authoritative snapshot; never pre-evaluate a stale passed
        // snapshot before the gate when the loader can replace it.
        if (protectedOriginals is not null && freshOriginalsLoader is null)
        {
            ArchiveDecision initial = protectedOriginals.Evaluate(
                normalizedPath,
                owner,
                operationTargetsOwnOriginal,
                effectiveLogger
            );
            if (initial.Action != ArchiveMutationDecision.Proceed)
            {
                effectiveLogger.LogWarning(
                    "Refusing to ensure metadata for {FilePath}: {Reason}",
                    normalizedPath,
                    initial.Reason
                );
                return MetadataEnsureResult.Failed(initial.Reason);
            }
        }

        if (heldLibraryMutationBatch is null)
        {
            // The boundary owns the library batch, so it can shorten the library-gate hold: the
            // read/diff and the sibling-copy/ZIP staging run under the chapter path gate only,
            // then the library gate is acquired for the short revalidate/publish/readback window.
            return await EnsureSeriesMetadataWithOwnedBatchAsync(
                metadataHandling,
                effectiveLogger,
                normalizedPath,
                expectedSeries,
                cancellationToken,
                roots,
                protectedOriginals,
                owner,
                operationTargetsOwnOriginal,
                freshOriginalsLoader,
                existingMetadata
            );
        }

        LibraryMutationBatch? effectiveBatch = heldLibraryMutationBatch;
        LibraryMutationBatch? acquiredBatch = null;
        IDisposable? chapterLease = null;
        try
        {
            if (effectiveBatch is null)
            {
                acquiredBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                    roots,
                    cancellationToken
                );
                effectiveBatch = acquiredBatch;
            }

            if (
                !BatchCoversRoots(
                    effectiveBatch,
                    effectiveLogger,
                    out string? batchFailure,
                    roots.ToArray()
                )
            )
            {
                return MetadataEnsureResult.Failed(batchFailure!);
            }

            // Permit-aware: a caller that already holds the real gate for this path (a larger
            // mutation boundary such as move/reconcile) establishes a permit, so this nested
            // metadata step must not wait on the same gate again.
            IDisposable gate = await ChapterArchiveWriteGate.AcquireAsync(
                [normalizedPath],
                cancellationToken
            );
            IDisposable permit;
            try
            {
                permit = ArchiveMutationPermit.CreateScope([normalizedPath]);
            }
            catch
            {
                gate.Dispose();
                throw;
            }

            chapterLease = new ArchiveMutationLease(gate, permit);

            OriginalArchiveIndex? evaluationIndex = protectedOriginals;
            if (freshOriginalsLoader is not null)
            {
                (OriginalArchiveIndex? freshIndex, string? freshFailure) =
                    await LoadFreshOriginalsAsync(
                        freshOriginalsLoader,
                        roots,
                        cancellationToken,
                        effectiveBatch
                    );
                if (freshIndex is null)
                {
                    effectiveLogger.LogWarning(
                        "Refusing to ensure metadata for {FilePath}: {Reason}",
                        normalizedPath,
                        freshFailure
                    );
                    return MetadataEnsureResult.Failed(freshFailure!);
                }

                evaluationIndex = freshIndex;
            }

            if (evaluationIndex is null)
            {
                const string missingIndexReason =
                    "the protected original archive index is required when a library root is supplied for metadata writes";
                effectiveLogger.LogWarning(
                    "Refusing to ensure metadata for {FilePath}: {Reason}",
                    normalizedPath,
                    missingIndexReason
                );
                return MetadataEnsureResult.Failed(missingIndexReason);
            }

            if (
                !ValidateBoundarySnapshot(
                    evaluationIndex,
                    effectiveLogger,
                    roots,
                    out string? snapshotFailure,
                    effectiveBatch
                )
            )
            {
                effectiveLogger.LogWarning(
                    "Refusing to ensure metadata for {FilePath}: {Reason}",
                    normalizedPath,
                    snapshotFailure
                );
                return MetadataEnsureResult.Failed(snapshotFailure!);
            }

            ArchiveDecision underLock = evaluationIndex.Evaluate(
                normalizedPath,
                owner,
                operationTargetsOwnOriginal,
                effectiveLogger
            );
            if (underLock.Action != ArchiveMutationDecision.Proceed)
            {
                effectiveLogger.LogWarning(
                    "Refusing to ensure metadata for {FilePath} after acquiring its gate: {Reason}",
                    normalizedPath,
                    underLock.Reason
                );
                return MetadataEnsureResult.Failed(underLock.Reason);
            }

            return await EnsureSeriesMetadataCoreAsync(
                metadataHandling,
                effectiveLogger,
                normalizedPath,
                expectedSeries,
                cancellationToken,
                effectiveBatch,
                existingMetadata
            );
        }
        finally
        {
            chapterLease?.Dispose();
            if (acquiredBatch is not null)
            {
                await acquiredBatch.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Deletes <paramref name="sourcePath" /> only when it is proven a distinct, existing,
    /// byte-identical duplicate of <paramref name="preservedTargetPath" />. When
    /// <paramref name="protectedOriginals" /> is provided both paths are evaluated (using
    /// <paramref name="operationTargetsOwnOriginal" /> for both) before and inside the exclusive
    /// gate; any refusal returns false without mutating either entry. The source is moved to a
    /// unique <c>.miwu-delete-&lt;guid&gt;.tmp</c> sibling through <paramref name="fileSystem" />
    /// (or <see cref="File.Move(string, string)" /> when null), re-verified against the target, and
    /// only then deleted; a failure leaves the bytes at the temporary path or restores them and
    /// logs it.
    /// </summary>
    /// <remarks>
    ///     Library-wide coordination with integrity mutation epochs requires a non-empty
    ///     <paramref name="libraryRoot" /> and fails closed without one: a
    ///     <see cref="LibraryMutationBatch" /> is acquired before the chapter path gate (or a matching
    ///     <paramref name="heldLibraryBatch" /> is used). The delete also requires either a complete,
    ///     versioned <paramref name="protectedOriginals" /> snapshot covering
    ///     <paramref name="libraryRoot" /> or a <paramref name="freshOriginalsLoader" />; when neither
    ///     is supplied the call refuses before touching any file. A fresh loader runs under the held
    ///     library batch and chapter gate and its result must be complete, current, versioned and
    ///     root-covering; a stale, incomplete, unversioned or wrong-root snapshot/batch is refused and
    ///     a stale snapshot is invalidated. This blocking variant uses non-blocking
    ///     <see cref="LibraryArchiveMutationGate.TryAcquireBatch" /> and returns false without
    ///     mutating when a library-wide mutation is already in progress (it never waits synchronously
    ///     for the library gate).
    /// </remarks>
    public static bool TryDeleteDuplicateFile(
        string sourcePath,
        string preservedTargetPath,
        ILogger logger,
        OriginalArchiveIndex? protectedOriginals = null,
        int? ownerChapterId = null,
        bool operationTargetsOwnOriginal = false,
        CancellationToken cancellationToken = default,
        bool? preservedTargetTargetsOwnOriginal = null,
        IFileSystem? fileSystem = null,
        string? libraryRoot = null,
        Func<OriginalArchiveIndex?>? freshOriginalsLoader = null,
        LibraryMutationBatch? heldLibraryBatch = null,
        string? sourceRoot = null,
        string? preservedTargetRoot = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        Action<string, string, bool> moveFile = fileSystem is null ? File.Move : fileSystem.Move;

        // A library-gated destructive delete is never allowed to fall back to a chapter-gate-only
        // path: without a root there is no library mutation batch/version to hold, so fail closed.
        if (
            string.IsNullOrWhiteSpace(libraryRoot)
            && string.IsNullOrWhiteSpace(sourceRoot)
            && string.IsNullOrWhiteSpace(preservedTargetRoot)
        )
        {
            const string missingLibraryRootReason =
                "a library root is required for a duplicate archive deletion so the library mutation gate and version are enforced";
            effectiveLogger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                sourcePath,
                missingLibraryRootReason
            );
            return false;
        }

        string? effectiveSourceRoot = sourceRoot ?? libraryRoot;
        string? effectiveTargetRoot = preservedTargetRoot ?? libraryRoot;
        if (
            !ArchiveFileSafety.TryResolveDuplicateDeleteRoots(
                effectiveSourceRoot,
                effectiveTargetRoot,
                out string normalizedSourceRoot,
                out string normalizedTargetRoot,
                out string? rootFailure
            )
        )
        {
            effectiveLogger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                sourcePath,
                rootFailure
            );
            return false;
        }

        string?[] requiredRoots = string.Equals(
            normalizedSourceRoot,
            normalizedTargetRoot,
            StringComparison.OrdinalIgnoreCase
        )
            ? [normalizedSourceRoot]
            : [normalizedSourceRoot, normalizedTargetRoot];

        if (heldLibraryBatch is not null)
        {
            if (
                !BatchCoversRoots(
                    heldLibraryBatch,
                    effectiveLogger,
                    out string? batchFailure,
                    requiredRoots
                )
            )
            {
                effectiveLogger.LogWarning(
                    "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                    sourcePath,
                    batchFailure
                );
                return false;
            }
        }

        if (protectedOriginals is null && freshOriginalsLoader is null)
        {
            const string missingIndexReason =
                "a complete versioned original archive snapshot covering the library root or a fresh loader is required for a duplicate archive deletion";
            effectiveLogger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                sourcePath,
                missingIndexReason
            );
            return false;
        }

        if (
            string.IsNullOrWhiteSpace(sourcePath)
            || string.IsNullOrWhiteSpace(preservedTargetPath)
            || !PhysicalPathResolver.TryNormalizeFullPath(sourcePath, out string normalizedSource)
            || !PhysicalPathResolver.TryNormalizeFullPath(
                preservedTargetPath,
                out string normalizedTarget
            )
        )
        {
            const string invalidPathReason =
                "the duplicate source or preserved target path is empty or invalid";
            effectiveLogger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                sourcePath,
                invalidPathReason
            );
            return false;
        }

        if (
            !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                normalizedSource,
                normalizedSourceRoot
            )
        )
        {
            effectiveLogger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: the duplicate source '{SourcePath}' is not strictly under library root '{SourceRoot}' in both its normalized lexical and symlink-resolved physical paths",
                normalizedSource,
                normalizedSource,
                normalizedSourceRoot
            );
            return false;
        }

        if (
            !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(
                normalizedTarget,
                normalizedTargetRoot
            )
        )
        {
            effectiveLogger.LogWarning(
                "Refusing to delete duplicate archive {SourcePath}: the preserved target '{TargetPath}' is not strictly under library root '{TargetRoot}' in both its normalized lexical and symlink-resolved physical paths",
                normalizedSource,
                normalizedTarget,
                normalizedTargetRoot
            );
            return false;
        }

        int owner = ownerChapterId ?? 0;
        bool targetTargetsOwnOriginal = preservedTargetTargetsOwnOriginal
            ?? operationTargetsOwnOriginal;

        if (protectedOriginals is not null && freshOriginalsLoader is null)
        {
            ArchiveDecision sourceInitial = protectedOriginals.Evaluate(
                normalizedSource,
                owner,
                operationTargetsOwnOriginal,
                effectiveLogger
            );
            if (sourceInitial.Action != ArchiveMutationDecision.Proceed)
            {
                effectiveLogger.LogWarning(
                    "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                    normalizedSource,
                    sourceInitial.Reason
                );
                return false;
            }

            ArchiveDecision targetInitial = protectedOriginals.Evaluate(
                normalizedTarget,
                owner,
                targetTargetsOwnOriginal,
                effectiveLogger
            );
            if (targetInitial.Action != ArchiveMutationDecision.Proceed)
            {
                effectiveLogger.LogWarning(
                    "Refusing to delete duplicate archive {SourcePath} because preserved target {TargetPath} was refused: {Reason}",
                    normalizedSource,
                    normalizedTarget,
                    targetInitial.Reason
                );
                return false;
            }
        }

        LibraryMutationBatch? ownedBatch = null;
        LibraryMutationBatch? effectiveBatch = heldLibraryBatch;
        if (effectiveBatch is null)
        {
            ownedBatch = LibraryArchiveMutationGate.TryAcquireBatch(requiredRoots);
            if (ownedBatch is null)
            {
                const string busyReason =
                    "a library-wide mutation is in progress; the blocking duplicate deletion will not wait synchronously for the library mutation gate";
                effectiveLogger.LogWarning(
                    "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                    normalizedSource,
                    busyReason
                );
                return false;
            }

            effectiveBatch = ownedBatch;
        }

        try
        {
            using ArchiveMutationLease lease = AcquireLease([normalizedSource, normalizedTarget]);

            OriginalArchiveIndex evaluationIndex;
            if (freshOriginalsLoader is not null)
            {
                OriginalArchiveIndex? fresh;
                try
                {
                    fresh = freshOriginalsLoader();
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "Refusing to delete duplicate archive {SourcePath}: the fresh original archive index loader failed.",
                        normalizedSource
                    );
                    return false;
                }

                if (fresh is null)
                {
                    effectiveLogger.LogWarning(
                        "Refusing to delete duplicate archive {SourcePath}: the fresh original archive index loader returned null.",
                        normalizedSource
                    );
                    return false;
                }

                if (
                    !ValidateBoundarySnapshot(
                        fresh,
                        effectiveLogger,
                        requiredRoots,
                        out string? freshFailure,
                        effectiveBatch
                    )
                )
                {
                    effectiveLogger.LogWarning(
                        "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                        normalizedSource,
                        freshFailure
                    );
                    return false;
                }

                evaluationIndex = fresh;
            }
            else
            {
                if (protectedOriginals is null)
                {
                    // Defensive: the early check above already refuses this; never fall through to a
                    // delete without an evaluated snapshot while holding the gates.
                    const string missingIndexReason =
                        "a complete versioned original archive snapshot covering the library root is required for a duplicate archive deletion";
                    effectiveLogger.LogWarning(
                        "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                        normalizedSource,
                        missingIndexReason
                    );
                    return false;
                }

                if (
                    !ValidateBoundarySnapshot(
                        protectedOriginals,
                        effectiveLogger,
                        requiredRoots,
                        out string? staleLibraryMutationReason,
                        effectiveBatch
                    )
                )
                {
                    effectiveLogger.LogWarning(
                        "Refusing to delete duplicate archive {SourcePath}: {Reason}",
                        normalizedSource,
                        staleLibraryMutationReason
                    );
                    return false;
                }

                evaluationIndex = protectedOriginals;
            }

            {
                ArchiveDecision sourceLocked = evaluationIndex.Evaluate(
                    normalizedSource,
                    owner,
                    operationTargetsOwnOriginal,
                    effectiveLogger
                );
                if (sourceLocked.Action != ArchiveMutationDecision.Proceed)
                {
                    effectiveLogger.LogWarning(
                        "Refusing to delete duplicate archive {SourcePath} after acquiring gates: {Reason}",
                        normalizedSource,
                        sourceLocked.Reason
                    );
                    return false;
                }

                ArchiveDecision targetLocked = evaluationIndex.Evaluate(
                    normalizedTarget,
                    owner,
                    targetTargetsOwnOriginal,
                    effectiveLogger
                );
                if (targetLocked.Action != ArchiveMutationDecision.Proceed)
                {
                    effectiveLogger.LogWarning(
                        "Refusing to delete duplicate archive {SourcePath} because preserved target {TargetPath} was refused after acquiring gates: {Reason}",
                        normalizedSource,
                        normalizedTarget,
                        targetLocked.Reason
                    );
                    return false;
                }
            }

            bool deleted = ArchiveFileSafety.TryDeleteDuplicateFileCore(
                normalizedSource,
                normalizedTarget,
                effectiveLogger,
                moveFile,
                File.Delete,
                File.Exists,
                ArchiveFileSafety.FilesAreByteIdentical,
                () => effectiveBatch?.MarkMutationStarting()
            );
            if (deleted || !File.Exists(normalizedSource))
            {
                evaluationIndex.Invalidate();
                if (
                    protectedOriginals is not null
                    && !ReferenceEquals(protectedOriginals, evaluationIndex)
                )
                {
                    protectedOriginals.Invalidate();
                }
            }

            return deleted;
        }
        finally
        {
            ownedBatch?.Dispose();
        }
    }

    /// <summary>
    /// Moves <paramref name="sourcePath" /> to <paramref name="targetPath" /> without overwriting
    /// an existing target. Both paths must be absolute and strictly under
    /// <paramref name="libraryRoot" />; the protected original index is evaluated for both paths
    /// before and inside the exclusive gate. Source and target must be proven distinct, the source
    /// must exist, and the target must not exist. <see cref="ArchiveMutationDecision.Proceed" />
    /// means the move was verified (target exists, source absent); <see cref="ArchiveMutationDecision.Refuse" />
    /// means no mutation occurred; <see cref="ArchiveMutationDecision.Preserve" /> means state could
    /// not be verified and needs recovery.
    /// </summary>
    /// <remarks>
    ///     Lock order is always the library mutation gate first, then the chapter archive write gate
    ///     and mutation permit, under which the fresh index is loaded and evaluated, the mutation is
    ///     performed and verified. A null <paramref name="sourceProtection" /> or
    ///     <paramref name="targetProtection" /> maps the legacy
    ///     <paramref name="operationTargetsOwnOriginal" /> flag to OwnOriginal or Distinct. When
    ///     <paramref name="freshOriginalsLoader" /> is supplied it is awaited under both gates and a
    ///     null, incomplete or stale index refuses without mutation. External writers can still
    ///     race the filesystem; in-process writers must cooperate by using this boundary or the same
    ///     library gate.
    ///     Callers that may wait behind another library mutation should supply a fresh loader; a
    ///     passed snapshot is also invalidated and refused when a completed library-wide mutation
    ///     epoch advanced the library mutation version.
    /// </remarks>
    public static async Task<ArchiveDecision> MoveFileAsync(
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        CancellationToken cancellationToken = default,
        ArchiveMutationProtectionMode? sourceProtection = null,
        ArchiveMutationProtectionMode? targetProtection = null,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        ArchiveDecision? validation = ValidateCommon(
            fileSystem,
            sourcePath,
            targetPath,
            libraryRoot,
            protectedOriginals,
            effectiveLogger,
            out string normalizedSource,
            out string normalizedTarget
        );
        if (validation is ArchiveDecision refused)
        {
            effectiveLogger.LogWarning("Refusing to move archive: {Reason}.", refused.Reason);
            return refused;
        }

        ArchiveMutationProtectionMode sourceMode = ResolveProtectionMode(
            sourceProtection,
            operationTargetsOwnOriginal
        );
        ArchiveMutationProtectionMode targetMode = ResolveProtectionMode(
            targetProtection,
            operationTargetsOwnOriginal
        );
        // A fresh loader runs under the gate and supplies the authoritative snapshot, so a stale
        // passed snapshot must not be pre-evaluated and refused before we can load it.
        if (freshOriginalsLoader is null)
        {
            ArchiveDecision? preEvaluation = EvaluateBothProtected(
                protectedOriginals,
                normalizedSource,
                normalizedTarget,
                ownerChapterId,
                sourceMode,
                targetMode,
                effectiveLogger,
                out _
            );
            if (preEvaluation is ArchiveDecision preRefused)
            {
                return preRefused;
            }
        }

        await using LibraryMutationBatch libraryBatch =
            await LibraryArchiveMutationGate.AcquireBatchAsync([libraryRoot], cancellationToken);
        using ArchiveMutationLease lease = await AcquireExclusiveLeaseAsync(
            [normalizedSource, normalizedTarget],
            cancellationToken
        );

        OriginalArchiveIndex evaluationIndex = protectedOriginals;
        OriginalArchiveIndex? previousOriginals = null;
        if (freshOriginalsLoader is null)
        {
            if (
                !ValidateBoundarySnapshot(
                    protectedOriginals,
                    effectiveLogger,
                    [libraryRoot],
                    out string? staleLibraryMutationReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    staleLibraryMutationReason!
                );
            }
        }
        else
        {
            (OriginalArchiveIndex? freshIndex, string? freshFailure) =
                await LoadFreshOriginalsAsync(
                    freshOriginalsLoader,
                    [libraryRoot],
                    cancellationToken,
                    libraryBatch
                );
            if (freshIndex is null)
            {
                effectiveLogger.LogWarning(
                    "Refusing to move archive: {Reason}. No file was changed.",
                    freshFailure
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, freshFailure!);
            }

            if (
                !ValidateBoundarySnapshot(
                    freshIndex,
                    effectiveLogger,
                    [libraryRoot],
                    out string? staleFreshReason,
                    libraryBatch
                )
            )
            {
                effectiveLogger.LogWarning(
                    "Refusing to move archive: {Reason}. No file was changed.",
                    staleFreshReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleFreshReason!);
            }

            evaluationIndex = freshIndex;
            previousOriginals = protectedOriginals;
        }

        return MoveFileUnderLeaseCore(
            libraryBatch,
            fileSystem,
            normalizedSource,
            normalizedTarget,
            libraryRoot,
            effectiveLogger,
            evaluationIndex,
            previousOriginals,
            ownerChapterId,
            sourceMode,
            targetMode,
            cancellationToken,
            invalidateProtectedOriginals: true
        );
    }

    /// <summary>
    ///     Variant of <see cref="MoveFileAsync" /> for a caller that already holds
    ///     <see cref="LibraryArchiveMutationGate" /> for <paramref name="libraryRoot" /> and passes an
    ///     already-fresh <paramref name="freshOriginals" />. It still acquires the chapter path gate
    ///     and permit; do not call it while holding that library gate through a lease that would be
    ///     acquired again.
    /// </summary>
    internal static async Task<ArchiveDecision> MoveFileWithHeldLibraryGateAsync(
        LibraryMutationBatch libraryBatch,
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex freshOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        CancellationToken cancellationToken = default,
        ArchiveMutationProtectionMode? sourceProtection = null,
        ArchiveMutationProtectionMode? targetProtection = null,
        bool invalidateProtectedOriginals = true,
        bool preserveProtectedOriginalsOnVerifiedSuccess = false
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        if (!BatchCoversRoots(libraryBatch, effectiveLogger, out string? batchFailure, libraryRoot))
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, batchFailure!);
        }

        ArchiveDecision? validation = ValidateCommon(
            fileSystem,
            sourcePath,
            targetPath,
            libraryRoot,
            freshOriginals,
            effectiveLogger,
            out string normalizedSource,
            out string normalizedTarget
        );
        if (validation is ArchiveDecision refused)
        {
            effectiveLogger.LogWarning("Refusing to move archive: {Reason}.", refused.Reason);
            return refused;
        }

        ArchiveMutationProtectionMode sourceMode = ResolveProtectionMode(
            sourceProtection,
            operationTargetsOwnOriginal
        );
        ArchiveMutationProtectionMode targetMode = ResolveProtectionMode(
            targetProtection,
            operationTargetsOwnOriginal
        );
        ArchiveDecision? preEvaluation = EvaluateBothProtected(
            freshOriginals,
            normalizedSource,
            normalizedTarget,
            ownerChapterId,
            sourceMode,
            targetMode,
            effectiveLogger,
            out _
        );
        if (preEvaluation is ArchiveDecision preRefused)
        {
            return preRefused;
        }

        using ArchiveMutationLease lease = await AcquireExclusiveLeaseAsync(
            [normalizedSource, normalizedTarget],
            cancellationToken
        );
        if (
            !ValidateBoundarySnapshot(
                freshOriginals,
                effectiveLogger,
                [libraryRoot],
                out string? staleLibraryMutationReason,
                libraryBatch
            )
        )
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleLibraryMutationReason!);
        }

        return MoveFileUnderLeaseCore(
            libraryBatch,
            fileSystem,
            normalizedSource,
            normalizedTarget,
            libraryRoot,
            effectiveLogger,
            freshOriginals,
            previousOriginals: null,
            ownerChapterId,
            sourceMode,
            targetMode,
            cancellationToken,
            invalidateProtectedOriginals,
            preserveProtectedOriginalsOnVerifiedSuccess
        );
    }

    /// <summary>Blocking variant of <see cref="MoveFileAsync" /> using the synchronous gate.</summary>
    /// <remarks>
    ///     Attempts a non-blocking acquisition of the library mutation gate for
    ///     <paramref name="libraryRoot" /> before the chapter path gate and permit (never waits
    ///     synchronously on a circuit/UI context). If a library-wide mutation is in progress it
    ///     fails closed with <see cref="ArchiveMutationDecision.Refuse" /> without mutating; async
    ///     variants wait. A passed snapshot whose library mutation version differs from the current
    ///     version is invalidated and refused. Callers that may wait behind another library mutation
    ///     should supply a fresh loader to async variants.
    /// </remarks>
    public static ArchiveDecision MoveFile(
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        ArchiveDecision? validation = ValidateCommon(
            fileSystem,
            sourcePath,
            targetPath,
            libraryRoot,
            protectedOriginals,
            effectiveLogger,
            out string normalizedSource,
            out string normalizedTarget
        );
        if (validation is ArchiveDecision refused)
        {
            effectiveLogger.LogWarning("Refusing to move archive: {Reason}.", refused.Reason);
            return refused;
        }

        ArchiveMutationProtectionMode mode = ResolveProtectionMode(
            protectionMode: null,
            operationTargetsOwnOriginal
        );
        ArchiveDecision? preEvaluation = EvaluateBothProtected(
            protectedOriginals,
            normalizedSource,
            normalizedTarget,
            ownerChapterId,
            mode,
            mode,
            effectiveLogger,
            out _
        );
        if (preEvaluation is ArchiveDecision preRefused)
        {
            return preRefused;
        }

        using LibraryMutationBatch? libraryBatch = LibraryArchiveMutationGate.TryAcquireBatch([
            libraryRoot,
        ]);
        if (libraryBatch is null)
        {
            const string busyReason =
                "a library-wide mutation is in progress; the blocking mutation boundary will not wait synchronously for the library mutation gate";
            effectiveLogger.LogWarning("Refusing to move archive: {Reason}.", busyReason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, busyReason);
        }

        using ArchiveMutationLease lease = AcquireLease([normalizedSource, normalizedTarget]);
        if (
            !ValidateBoundarySnapshot(
                protectedOriginals,
                effectiveLogger,
                [libraryRoot],
                out string? staleLibraryMutationReason,
                libraryBatch
            )
        )
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleLibraryMutationReason!);
        }

        return MoveFileUnderLeaseCore(
            libraryBatch,
            fileSystem,
            normalizedSource,
            normalizedTarget,
            libraryRoot,
            effectiveLogger,
            protectedOriginals,
            previousOriginals: null,
            ownerChapterId,
            mode,
            mode,
            cancellationToken,
            invalidateProtectedOriginals: true
        );
    }

    /// <summary>
    /// Deletes <paramref name="path" /> (which must be absolute and strictly under
    /// <paramref name="libraryRoot" />) after evaluating the protected original index before and
    /// inside the exclusive gate. A missing file is treated as already cleaned up
    /// (<see cref="ArchiveMutationDecision.Proceed" /> with an "already absent" reason). Refuses on
    /// guard/IO failure; verifies absence before reporting Proceed.
    /// </summary>
    /// <remarks>
    ///     Acquires the library mutation gate for <paramref name="libraryRoot" /> before the chapter
    ///     path gate and permit. A supplied <paramref name="freshOriginalsLoader" /> runs under both
    ///     gates and replaces the passed index for the under-lock evaluation; a null, incomplete or
    ///     stale result refuses without touching the file. External writers can still race the
    ///     filesystem; in-process writers must cooperate by using this boundary or the same library
    ///     gate.
    ///     Callers that may wait behind another library mutation should supply a fresh loader; a
    ///     passed snapshot is also invalidated and refused when a completed library-wide mutation
    ///     epoch advanced the library mutation version.
    /// </remarks>
    public static async Task<ArchiveDecision> DeleteFileAsync(
        string path,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        Action<string>? deleteFile = null,
        CancellationToken cancellationToken = default,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        ArchiveDecision? validation = ValidateSingle(
            path,
            libraryRoot,
            protectedOriginals,
            effectiveLogger,
            out string normalizedPath
        );
        if (validation is ArchiveDecision refused)
        {
            effectiveLogger.LogWarning("Refusing to delete archive: {Reason}.", refused.Reason);
            return refused;
        }

        if (freshOriginalsLoader is null)
        {
            ArchiveDecision? preEvaluation = EvaluateSingleProtected(
                protectedOriginals,
                normalizedPath,
                ownerChapterId,
                operationTargetsOwnOriginal,
                effectiveLogger
            );
            if (preEvaluation is ArchiveDecision preRefused)
            {
                return preRefused;
            }
        }

        await using LibraryMutationBatch libraryBatch =
            await LibraryArchiveMutationGate.AcquireBatchAsync([libraryRoot], cancellationToken);
        using ArchiveMutationLease lease = await AcquireExclusiveLeaseAsync(
            [normalizedPath],
            cancellationToken
        );

        OriginalArchiveIndex evaluationIndex = protectedOriginals;
        OriginalArchiveIndex? previousOriginals = null;
        if (freshOriginalsLoader is null)
        {
            if (
                !ValidateBoundarySnapshot(
                    protectedOriginals,
                    effectiveLogger,
                    [libraryRoot],
                    out string? staleLibraryMutationReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    staleLibraryMutationReason!
                );
            }
        }
        else
        {
            (OriginalArchiveIndex? freshIndex, string? freshFailure) =
                await LoadFreshOriginalsAsync(
                    freshOriginalsLoader,
                    [libraryRoot],
                    cancellationToken,
                    libraryBatch
                );
            if (freshIndex is null)
            {
                effectiveLogger.LogWarning(
                    "Refusing to delete archive: {Reason}. No file was changed.",
                    freshFailure
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, freshFailure!);
            }

            if (
                !ValidateBoundarySnapshot(
                    freshIndex,
                    effectiveLogger,
                    [libraryRoot],
                    out string? staleFreshReason,
                    libraryBatch
                )
            )
            {
                effectiveLogger.LogWarning(
                    "Refusing to delete archive: {Reason}. No file was changed.",
                    staleFreshReason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleFreshReason!);
            }

            evaluationIndex = freshIndex;
            previousOriginals = protectedOriginals;
        }

        return DeleteFileUnderLeaseCore(
            libraryBatch,
            normalizedPath,
            libraryRoot,
            effectiveLogger,
            evaluationIndex,
            previousOriginals,
            ownerChapterId,
            operationTargetsOwnOriginal,
            deleteFile,
            invalidateProtectedOriginals: true,
            cancellationToken
        );
    }

    /// <summary>
    ///     Variant of <see cref="DeleteFileAsync" /> for a caller that already holds
    ///     <see cref="LibraryArchiveMutationGate" /> for <paramref name="libraryRoot" /> and passes an
    ///     already-fresh <paramref name="freshOriginals" />. It still acquires the chapter path gate
    ///     and permit. Setting <paramref name="invalidateProtectedOriginals" /> to false leaves the
    ///     passed snapshot usable after the deletion (for example a caller managing its own epoch).
    /// </summary>
    internal static async Task<ArchiveDecision> DeleteFileWithHeldLibraryGateAsync(
        LibraryMutationBatch libraryBatch,
        string path,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex freshOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        Action<string>? deleteFile = null,
        CancellationToken cancellationToken = default,
        bool invalidateProtectedOriginals = true
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        if (!BatchCoversRoots(libraryBatch, effectiveLogger, out string? batchFailure, libraryRoot))
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, batchFailure!);
        }

        ArchiveDecision? validation = ValidateSingle(
            path,
            libraryRoot,
            freshOriginals,
            effectiveLogger,
            out string normalizedPath
        );
        if (validation is ArchiveDecision refused)
        {
            effectiveLogger.LogWarning("Refusing to delete archive: {Reason}.", refused.Reason);
            return refused;
        }

        ArchiveDecision? preEvaluation = EvaluateSingleProtected(
            freshOriginals,
            normalizedPath,
            ownerChapterId,
            operationTargetsOwnOriginal,
            effectiveLogger
        );
        if (preEvaluation is ArchiveDecision preRefused)
        {
            return preRefused;
        }

        using ArchiveMutationLease lease = await AcquireExclusiveLeaseAsync(
            [normalizedPath],
            cancellationToken
        );
        if (
            !ValidateBoundarySnapshot(
                freshOriginals,
                effectiveLogger,
                [libraryRoot],
                out string? staleLibraryMutationReason,
                libraryBatch
            )
        )
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleLibraryMutationReason!);
        }

        return DeleteFileUnderLeaseCore(
            libraryBatch,
            normalizedPath,
            libraryRoot,
            effectiveLogger,
            freshOriginals,
            previousOriginals: null,
            ownerChapterId,
            operationTargetsOwnOriginal,
            deleteFile,
            invalidateProtectedOriginals,
            cancellationToken
        );
    }

    /// <summary>Blocking variant of <see cref="DeleteFileAsync" /> using the synchronous gate.</summary>
    /// <remarks>
    ///     Attempts a non-blocking acquisition of the library mutation gate for
    ///     <paramref name="libraryRoot" /> before the chapter path gate and permit (never waits
    ///     synchronously on a circuit/UI context). If a library-wide mutation is in progress it
    ///     fails closed with <see cref="ArchiveMutationDecision.Refuse" /> without mutating; async
    ///     variants wait. A passed snapshot whose library mutation version differs from the current
    ///     version is invalidated and refused. Callers that may wait behind another library mutation
    ///     should supply a fresh loader to async variants.
    /// </remarks>
    public static ArchiveDecision DeleteFile(
        string path,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        Action<string>? deleteFile = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        ArchiveDecision? validation = ValidateSingle(
            path,
            libraryRoot,
            protectedOriginals,
            effectiveLogger,
            out string normalizedPath
        );
        if (validation is ArchiveDecision refused)
        {
            effectiveLogger.LogWarning("Refusing to delete archive: {Reason}.", refused.Reason);
            return refused;
        }

        ArchiveDecision? preEvaluation = EvaluateSingleProtected(
            protectedOriginals,
            normalizedPath,
            ownerChapterId,
            operationTargetsOwnOriginal,
            effectiveLogger
        );
        if (preEvaluation is ArchiveDecision preRefused)
        {
            return preRefused;
        }

        using LibraryMutationBatch? libraryBatch = LibraryArchiveMutationGate.TryAcquireBatch([
            libraryRoot,
        ]);
        if (libraryBatch is null)
        {
            const string busyReason =
                "a library-wide mutation is in progress; the blocking mutation boundary will not wait synchronously for the library mutation gate";
            effectiveLogger.LogWarning("Refusing to delete archive: {Reason}.", busyReason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, busyReason);
        }

        using ArchiveMutationLease lease = AcquireLease([normalizedPath]);
        if (
            !ValidateBoundarySnapshot(
                protectedOriginals,
                effectiveLogger,
                [libraryRoot],
                out string? staleLibraryMutationReason,
                libraryBatch
            )
        )
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleLibraryMutationReason!);
        }

        return DeleteFileUnderLeaseCore(
            libraryBatch,
            normalizedPath,
            libraryRoot,
            effectiveLogger,
            protectedOriginals,
            previousOriginals: null,
            ownerChapterId,
            operationTargetsOwnOriginal,
            deleteFile,
            invalidateProtectedOriginals: true,
            cancellationToken
        );
    }

    /// <summary>
    /// Moves an owned original chapter archive from one library root to another (or within one
    /// root) without overwriting. <paramref name="sourcePath" /> must be absolute and strictly
    /// under <paramref name="sourceLibraryRoot" />; <paramref name="targetPath" /> must be absolute
    /// and strictly under <paramref name="targetLibraryRoot" />. The source must be proven to be
    /// <paramref name="ownerChapterId" />'s own indexed original (Same as its own indexed entry and
    /// Different from every other entry) and the target must be proven Different from the move
    /// source and from every entry owned by another chapter of both
    /// <paramref name="sourceOriginals" /> and <paramref name="targetOriginals" /> (it may match an
    /// entry owned by the same chapter, such as its own canonical title path). Both
    /// evaluations run before and inside the alias-aware exclusive gate; stale or incomplete
    /// indexes refuse. Source and target must be proven distinct directory entries, the source
    /// must exist and the target must not exist (never overwritten). Both indexes are invalidated
    /// when the file is moved. Returns <see cref="ArchiveMutationDecision.Proceed" /> only after
    /// the target exists and the source is absent; <see cref="ArchiveMutationDecision.Refuse" />
    /// means no file was changed; <see cref="ArchiveMutationDecision.Preserve" /> means the state
    /// could not be verified and every file was preserved for recovery.
    /// </summary>
    /// <remarks>
    ///     Acquires the library mutation gate for both roots in sorted key order, then the chapter
    ///     path gate and permit; any supplied fresh loaders and both evaluations run under those
    ///     gates. External writers can still race the filesystem; in-process writers must cooperate
    ///     by using this boundary or the same library gate.
    ///     Callers that may wait behind another library mutation should supply a fresh loader; a
    ///     passed snapshot is also invalidated and refused when a completed library-wide mutation
    ///     epoch advanced the library mutation version.
    /// </remarks>
    public static async Task<ArchiveDecision> MoveOwnedOriginalFileAsync(
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string sourceLibraryRoot,
        string targetLibraryRoot,
        ILogger logger,
        OriginalArchiveIndex sourceOriginals,
        OriginalArchiveIndex targetOriginals,
        int ownerChapterId,
        CancellationToken cancellationToken = default,
        FreshOriginalArchiveIndexLoader? freshSourceOriginalsLoader = null,
        FreshOriginalArchiveIndexLoader? freshTargetOriginalsLoader = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        ArchiveDecision? validation = ValidateCrossRootPaths(
            fileSystem,
            sourcePath,
            targetPath,
            sourceLibraryRoot,
            targetLibraryRoot,
            sourceOriginals,
            targetOriginals,
            effectiveLogger,
            out string normalizedSource,
            out string normalizedTarget
        );
        if (validation is ArchiveDecision refused)
        {
            return refused;
        }

        if (freshSourceOriginalsLoader is null && freshTargetOriginalsLoader is null)
        {
            ArchiveDecision? preEvaluation = EvaluateOwnedMoveProtection(
                sourceOriginals,
                targetOriginals,
                normalizedSource,
                normalizedTarget,
                ownerChapterId,
                effectiveLogger,
                "before acquiring the gate"
            );
            if (preEvaluation is ArchiveDecision preRefused)
            {
                return preRefused;
            }
        }

        await using LibraryMutationBatch libraryBatch =
            await LibraryArchiveMutationGate.AcquireBatchAsync(
                [sourceLibraryRoot, targetLibraryRoot],
                cancellationToken
            );
        using ArchiveMutationLease lease = await AcquireExclusiveLeaseAsync(
            [normalizedSource, normalizedTarget],
            cancellationToken
        );

        if (freshSourceOriginalsLoader is null)
        {
            if (
                !ValidateBoundarySnapshot(
                    sourceOriginals,
                    effectiveLogger,
                    [sourceLibraryRoot],
                    out string? staleSourceReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleSourceReason!);
            }
        }

        if (freshTargetOriginalsLoader is null)
        {
            if (
                !ValidateBoundarySnapshot(
                    targetOriginals,
                    effectiveLogger,
                    [targetLibraryRoot],
                    out string? staleTargetReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleTargetReason!);
            }
        }

        OriginalArchiveIndex evaluationSource = sourceOriginals;
        OriginalArchiveIndex evaluationTarget = targetOriginals;
        OriginalArchiveIndex? previousSource = null;
        OriginalArchiveIndex? previousTarget = null;
        if (freshSourceOriginalsLoader is not null)
        {
            (OriginalArchiveIndex? freshSource, string? sourceFailure) =
                await LoadFreshOriginalsAsync(
                    freshSourceOriginalsLoader,
                    [sourceLibraryRoot],
                    cancellationToken,
                    libraryBatch
                );
            if (freshSource is null)
            {
                effectiveLogger.LogWarning(
                    "Refusing to move original archive {SourcePath} to {TargetPath}: {Reason}. No file was changed.",
                    normalizedSource,
                    normalizedTarget,
                    sourceFailure
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, sourceFailure!);
            }

            if (
                !ValidateBoundarySnapshot(
                    freshSource,
                    effectiveLogger,
                    [sourceLibraryRoot],
                    out string? staleFreshSourceReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleFreshSourceReason!);
            }

            evaluationSource = freshSource;
            previousSource = sourceOriginals;
        }

        if (freshTargetOriginalsLoader is not null)
        {
            (OriginalArchiveIndex? freshTarget, string? targetFailure) =
                await LoadFreshOriginalsAsync(
                    freshTargetOriginalsLoader,
                    [targetLibraryRoot],
                    cancellationToken,
                    libraryBatch
                );
            if (freshTarget is null)
            {
                effectiveLogger.LogWarning(
                    "Refusing to move original archive {SourcePath} to {TargetPath}: {Reason}. No file was changed.",
                    normalizedSource,
                    normalizedTarget,
                    targetFailure
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, targetFailure!);
            }

            if (
                !ValidateBoundarySnapshot(
                    freshTarget,
                    effectiveLogger,
                    [targetLibraryRoot],
                    out string? staleFreshTargetReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleFreshTargetReason!);
            }

            evaluationTarget = freshTarget;
            previousTarget = targetOriginals;
        }

        return MoveOwnedArchiveUnderLease(
            libraryBatch,
            fileSystem,
            normalizedSource,
            normalizedTarget,
            sourceLibraryRoot,
            targetLibraryRoot,
            effectiveLogger,
            evaluationSource,
            evaluationTarget,
            ownerChapterId,
            cancellationToken,
            previousSource,
            previousTarget
        );
    }

    /// <summary>
    /// Restores a file that was moved to <paramref name="movedPath" /> (for example during a failed
    /// multi-chapter library move rollback) back to <paramref name="originalPath" />, where the
    /// database still records the owner chapter's original. <paramref name="originalPath" /> must be
    /// proven to be <paramref name="ownerChapterId" />'s own indexed original in
    /// <paramref name="originalOwnerOriginals" /> and <paramref name="movedPath" /> must be proven
    /// Different from every entry of both indexes. Both paths must be strictly inside their roots
    /// and the rollback never overwrites an existing original path. Both indexes are invalidated
    /// when the file is moved back.
    /// </summary>
    /// <remarks>
    ///     Acquires the library mutation gate for both roots in sorted key order, then the chapter
    ///     path gate and permit; any supplied fresh loaders and both evaluations run under those
    ///     gates. External writers can still race the filesystem; in-process writers must cooperate
    ///     by using this boundary or the same library gate.
    ///     Callers that may wait behind another library mutation should supply a fresh loader; a
    ///     passed snapshot is also invalidated and refused when a completed library-wide mutation
    ///     epoch advanced the library mutation version.
    /// </remarks>
    public static async Task<ArchiveDecision> RestoreMovedOriginalFileAsync(
        IFileSystem fileSystem,
        string movedPath,
        string originalPath,
        string movedLibraryRoot,
        string originalLibraryRoot,
        ILogger logger,
        OriginalArchiveIndex originalOwnerOriginals,
        OriginalArchiveIndex movedOriginals,
        int ownerChapterId,
        CancellationToken cancellationToken = default,
        FreshOriginalArchiveIndexLoader? freshOriginalOwnerOriginalsLoader = null,
        FreshOriginalArchiveIndexLoader? freshMovedOriginalsLoader = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        ArchiveDecision? validation = ValidateCrossRootPaths(
            fileSystem,
            movedPath,
            originalPath,
            movedLibraryRoot,
            originalLibraryRoot,
            movedOriginals,
            originalOwnerOriginals,
            effectiveLogger,
            out string normalizedMoved,
            out string normalizedOriginal
        );
        if (validation is ArchiveDecision refused)
        {
            return refused;
        }

        if (freshOriginalOwnerOriginalsLoader is null && freshMovedOriginalsLoader is null)
        {
            ArchiveDecision? preEvaluation = EvaluateRestoreProtection(
                originalOwnerOriginals,
                movedOriginals,
                normalizedMoved,
                normalizedOriginal,
                ownerChapterId,
                effectiveLogger,
                "before acquiring the gate"
            );
            if (preEvaluation is ArchiveDecision preRefused)
            {
                return preRefused;
            }
        }

        await using LibraryMutationBatch libraryBatch =
            await LibraryArchiveMutationGate.AcquireBatchAsync(
                [movedLibraryRoot, originalLibraryRoot],
                cancellationToken
            );
        using ArchiveMutationLease lease = await AcquireExclusiveLeaseAsync(
            [normalizedMoved, normalizedOriginal],
            cancellationToken
        );

        if (freshOriginalOwnerOriginalsLoader is null)
        {
            if (
                !ValidateBoundarySnapshot(
                    originalOwnerOriginals,
                    effectiveLogger,
                    [originalLibraryRoot],
                    out string? staleOriginalOwnerReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    staleOriginalOwnerReason!
                );
            }
        }

        if (freshMovedOriginalsLoader is null)
        {
            if (
                !ValidateBoundarySnapshot(
                    movedOriginals,
                    effectiveLogger,
                    [movedLibraryRoot],
                    out string? staleMovedReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleMovedReason!);
            }
        }

        OriginalArchiveIndex evaluationOriginalOwner = originalOwnerOriginals;
        OriginalArchiveIndex evaluationMoved = movedOriginals;
        OriginalArchiveIndex? previousOriginalOwner = null;
        OriginalArchiveIndex? previousMoved = null;
        if (freshOriginalOwnerOriginalsLoader is not null)
        {
            (OriginalArchiveIndex? freshOriginalOwner, string? originalOwnerFailure) =
                await LoadFreshOriginalsAsync(
                    freshOriginalOwnerOriginalsLoader,
                    [originalLibraryRoot],
                    cancellationToken,
                    libraryBatch
                );
            if (freshOriginalOwner is null)
            {
                effectiveLogger.LogWarning(
                    "Refusing to restore original archive {OriginalPath} from {MovedPath}: {Reason}. No file was changed.",
                    normalizedOriginal,
                    normalizedMoved,
                    originalOwnerFailure
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, originalOwnerFailure!);
            }

            if (
                !ValidateBoundarySnapshot(
                    freshOriginalOwner,
                    effectiveLogger,
                    [originalLibraryRoot],
                    out string? staleFreshOriginalOwnerReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(
                    ArchiveMutationDecision.Refuse,
                    staleFreshOriginalOwnerReason!
                );
            }

            evaluationOriginalOwner = freshOriginalOwner;
            previousOriginalOwner = originalOwnerOriginals;
        }

        if (freshMovedOriginalsLoader is not null)
        {
            (OriginalArchiveIndex? freshMoved, string? movedFailure) =
                await LoadFreshOriginalsAsync(
                    freshMovedOriginalsLoader,
                    [movedLibraryRoot],
                    cancellationToken,
                    libraryBatch
                );
            if (freshMoved is null)
            {
                effectiveLogger.LogWarning(
                    "Refusing to restore original archive {OriginalPath} from {MovedPath}: {Reason}. No file was changed.",
                    normalizedOriginal,
                    normalizedMoved,
                    movedFailure
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, movedFailure!);
            }

            if (
                !ValidateBoundarySnapshot(
                    freshMoved,
                    effectiveLogger,
                    [movedLibraryRoot],
                    out string? staleFreshMovedReason,
                    libraryBatch
                )
            )
            {
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, staleFreshMovedReason!);
            }

            evaluationMoved = freshMoved;
            previousMoved = movedOriginals;
        }

        return RestoreMovedArchiveUnderLease(
            libraryBatch,
            fileSystem,
            normalizedMoved,
            normalizedOriginal,
            movedLibraryRoot,
            originalLibraryRoot,
            effectiveLogger,
            evaluationOriginalOwner,
            evaluationMoved,
            ownerChapterId,
            cancellationToken,
            previousOriginalOwner,
            previousMoved
        );
    }

    /// <summary>
    /// Publishes <see cref="ArchivePublishRequest.StagedPath" /> to the destination under the
    /// exclusive gate for both paths. Both paths must be absolute and strictly under the library
    /// root; the destination (and staged path) are evaluated against the protected original index
    /// before and inside the lock. Destination missing: an exclusive move is verified. Destination
    /// existing: the classifier chooses adopt-existing (remove staged), preserve-and-stage (keep
    /// destination, move new archive to a durable <c>.miwu-staged-&lt;guid&gt;</c> sibling), or
    /// replace-verified-previous (move the old destination to a durable
    /// <c>.miwu-backup-&lt;guid&gt;</c> sibling, publish the staged archive, restore the backup if
    /// publish fails, and leave the backup durable on success). Never overwrites without backup.
    /// </summary>
    /// <remarks>
    ///     Acquires the library mutation gate for <see cref="ArchivePublishRequest.LibraryRoot" />
    ///     before the chapter path gate and permit. A supplied
    ///     <see cref="ArchivePublishRequest.FreshOriginalsLoader" /> runs under those gates and
    ///     replaces the request's protected index for the under-lock evaluation; a null, incomplete
    ///     or stale result refuses without changing files. External writers can still race the
    ///     filesystem; in-process writers must cooperate by using this boundary or the same library
    ///     gate.
    ///     Callers that may wait behind another library mutation should supply a fresh loader; a
    ///     passed snapshot is also invalidated and refused when a completed library-wide mutation
    ///     epoch advanced the library mutation version.
    /// </remarks>
    public static Task<UpscaledFileReconciliationResult> PublishStagedArchiveAsync(
        ArchivePublishRequest request,
        ILogger logger,
        CancellationToken cancellationToken = default
    ) => PublishStagedArchiveAsync(request, new GenericFileSystem(), logger, cancellationToken);

    /// <summary>
    /// <see cref="IFileSystem" /> overload of
    /// <see cref="PublishStagedArchiveAsync(ArchivePublishRequest, ILogger, CancellationToken)" />.
    /// </summary>
    public static async Task<UpscaledFileReconciliationResult> PublishStagedArchiveAsync(
        ArchivePublishRequest request,
        IFileSystem fileSystem,
        ILogger logger,
        CancellationToken cancellationToken = default,
        LibraryMutationBatch? heldLibraryBatch = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        if (request is null)
        {
            return UpscaledFileReconciliationResult.Refused("the publish request is null");
        }

        if (fileSystem is null)
        {
            return UpscaledFileReconciliationResult.Refused("the file system is null");
        }

        if (request.ProtectedOriginals is null)
        {
            return UpscaledFileReconciliationResult.Refused(
                "the protected original archive index is required for publish"
            );
        }

        if (request.ClassifyExistingTargetAsync is null)
        {
            return UpscaledFileReconciliationResult.Refused(
                "the existing-target classifier is required for publish"
            );
        }

        if (string.IsNullOrWhiteSpace(request.LibraryRoot))
        {
            return UpscaledFileReconciliationResult.Refused(
                "the library root is empty or whitespace"
            );
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                request.LibraryRoot,
                out string normalizedRoot
            )
        )
        {
            return UpscaledFileReconciliationResult.Refused(
                $"the library root '{request.LibraryRoot}' is not a valid path"
            );
        }

        if (
            !TryValidateAbsoluteUnderRoot(
                request.StagedPath,
                "staged archive",
                normalizedRoot,
                effectiveLogger,
                out string stagedPath,
                out string stagedError
            )
        )
        {
            return UpscaledFileReconciliationResult.Refused(stagedError);
        }

        if (
            !TryValidateAbsoluteUnderRoot(
                request.DestinationPath,
                "destination archive",
                normalizedRoot,
                effectiveLogger,
                out string destinationPath,
                out string destinationError
            )
        )
        {
            return UpscaledFileReconciliationResult.Refused(destinationError);
        }

        if (request.FreshOriginalsLoader is null)
        {
            ArchiveDecision? preProtection = EvaluatePublishProtection(
                request.ProtectedOriginals,
                request.OwnerChapterId,
                stagedPath,
                destinationPath,
                effectiveLogger,
                out _
            );
            if (preProtection is ArchiveDecision preRefused)
            {
                return UpscaledFileReconciliationResult.Refused(preRefused.Reason);
            }
        }

        await using LibraryMutationBatch? ownedLibraryBatch = heldLibraryBatch is null
            ? await LibraryArchiveMutationGate.AcquireBatchAsync(
                [request.LibraryRoot],
                cancellationToken
            )
            : null;
        LibraryMutationBatch libraryBatch;
        if (heldLibraryBatch is null)
        {
            libraryBatch = ownedLibraryBatch!;
        }
        else
        {
            if (
                !BatchCoversRoots(
                    heldLibraryBatch,
                    effectiveLogger,
                    out string? heldBatchFailure,
                    request.LibraryRoot
                )
            )
            {
                return UpscaledFileReconciliationResult.Refused(heldBatchFailure!);
            }

            libraryBatch = heldLibraryBatch;
        }

        using ArchiveMutationLease lease = await AcquireExclusiveLeaseAsync(
            [stagedPath, destinationPath],
            cancellationToken
        );

        OriginalArchiveIndex evaluationOriginals = request.ProtectedOriginals;
        if (request.FreshOriginalsLoader is null)
        {
            if (
                !ValidateBoundarySnapshot(
                    request.ProtectedOriginals,
                    effectiveLogger,
                    [request.LibraryRoot],
                    out string? staleLibraryMutationReason,
                    libraryBatch
                )
            )
            {
                return UpscaledFileReconciliationResult.Refused(staleLibraryMutationReason!);
            }
        }
        else
        {
            (OriginalArchiveIndex? freshOriginals, string? freshFailure) =
                await LoadFreshOriginalsAsync(
                    request.FreshOriginalsLoader,
                    [request.LibraryRoot],
                    cancellationToken,
                    libraryBatch
                );
            if (freshOriginals is null)
            {
                effectiveLogger.LogWarning(
                    "Refusing to publish staged archive: {Reason}. No file was changed.",
                    freshFailure
                );
                return UpscaledFileReconciliationResult.Refused(freshFailure!);
            }

            if (
                !ValidateBoundarySnapshot(
                    freshOriginals,
                    effectiveLogger,
                    [request.LibraryRoot],
                    out string? staleFreshReason,
                    libraryBatch
                )
            )
            {
                return UpscaledFileReconciliationResult.Refused(staleFreshReason!);
            }

            evaluationOriginals = freshOriginals;
        }

        ArchiveDecision? lockedProtection = EvaluatePublishProtection(
            evaluationOriginals,
            request.OwnerChapterId,
            stagedPath,
            destinationPath,
            effectiveLogger,
            out _
        );
        if (lockedProtection is ArchiveDecision lockedRefused)
        {
            return UpscaledFileReconciliationResult.Refused(lockedRefused.Reason);
        }

        if (
            ArchiveFileSafety.ClassifyPathIdentity(stagedPath, destinationPath)
            != PathIdentity.Different
        )
        {
            string identityReason =
                $"the staged archive '{stagedPath}' and destination '{destinationPath}' could not be proven distinct directory entries";
            effectiveLogger.LogWarning(
                "Refusing to publish staged archive: {Reason}. No file was changed.",
                identityReason
            );
            return UpscaledFileReconciliationResult.Refused(identityReason);
        }

        if (!FileExists(fileSystem, stagedPath))
        {
            string missingReason = $"the staged archive '{stagedPath}' does not exist";
            effectiveLogger.LogWarning(
                "Refusing to publish staged archive: {Reason}. No file was changed.",
                missingReason
            );
            return UpscaledFileReconciliationResult.Refused(missingReason);
        }

        if (!FileExists(fileSystem, destinationPath))
        {
            return PublishToMissingDestination(
                libraryBatch,
                normalizedRoot,
                fileSystem,
                stagedPath,
                destinationPath,
                effectiveLogger,
                cancellationToken,
                request.MutationScope
            );
        }

        ArchivePublishTargetDecision? targetDecision;
        try
        {
            Task<ArchivePublishTargetDecision>? classifyTask = request.ClassifyExistingTargetAsync(
                destinationPath,
                cancellationToken
            );
            if (classifyTask is null)
            {
                return UpscaledFileReconciliationResult.Refused(
                    $"the existing target '{destinationPath}' could not be classified: classifier returned no task"
                );
            }

            targetDecision = await classifyTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string classifyReason =
                $"the existing target '{destinationPath}' could not be classified: {ex.Message}";
            effectiveLogger.LogWarning(
                ex,
                "Refusing to publish staged archive: {Reason}. No file was changed.",
                classifyReason
            );
            return UpscaledFileReconciliationResult.Refused(classifyReason);
        }

        if (targetDecision is null)
        {
            return UpscaledFileReconciliationResult.Refused(
                $"the existing target '{destinationPath}' could not be classified: classifier returned null"
            );
        }

        return targetDecision.Action switch
        {
            ArchivePublishTargetAction.AdoptExisting => AdoptExistingDestination(
                libraryBatch,
                normalizedRoot,
                fileSystem,
                stagedPath,
                destinationPath,
                targetDecision.Reason,
                effectiveLogger,
                request.MutationScope
            ),
            ArchivePublishTargetAction.PreserveAndStage => PreserveDestinationAndStage(
                libraryBatch,
                normalizedRoot,
                fileSystem,
                stagedPath,
                destinationPath,
                targetDecision.Reason,
                effectiveLogger,
                request.MutationScope
            ),
            ArchivePublishTargetAction.ReplaceVerifiedPrevious => ReplaceVerifiedDestination(
                libraryBatch,
                normalizedRoot,
                fileSystem,
                stagedPath,
                destinationPath,
                targetDecision.Reason,
                effectiveLogger,
                cancellationToken,
                request.MutationScope
            ),
            _ => UpscaledFileReconciliationResult.Refused(
                $"the existing target '{destinationPath}' has no publish action (None)"
            ),
        };
    }

    private static ArchiveDecision? ValidateCrossRootPaths(
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string sourceLibraryRoot,
        string targetLibraryRoot,
        OriginalArchiveIndex? sourceOriginals,
        OriginalArchiveIndex? targetOriginals,
        ILogger logger,
        out string normalizedSource,
        out string normalizedTarget
    )
    {
        normalizedSource = string.Empty;
        normalizedTarget = string.Empty;
        if (fileSystem is null)
        {
            return RefuseStatic("the file system is null");
        }

        if (sourceOriginals is null || targetOriginals is null)
        {
            return RefuseStatic("the original archive indexes are required for a cross-root move");
        }

        if (string.IsNullOrWhiteSpace(sourceLibraryRoot))
        {
            return RefuseStatic("the source library root is empty or whitespace");
        }

        if (string.IsNullOrWhiteSpace(targetLibraryRoot))
        {
            return RefuseStatic("the target library root is empty or whitespace");
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                sourceLibraryRoot,
                out string normalizedSourceRoot
            )
        )
        {
            return RefuseStatic(
                $"the source library root '{sourceLibraryRoot}' is not a valid path"
            );
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                targetLibraryRoot,
                out string normalizedTargetRoot
            )
        )
        {
            return RefuseStatic(
                $"the target library root '{targetLibraryRoot}' is not a valid path"
            );
        }

        if (
            !TryValidateAbsoluteUnderRoot(
                sourcePath,
                "source archive",
                normalizedSourceRoot,
                logger,
                out normalizedSource,
                out string sourceError
            )
        )
        {
            return RefuseStatic(sourceError);
        }

        if (
            !TryValidateAbsoluteUnderRoot(
                targetPath,
                "target archive",
                normalizedTargetRoot,
                logger,
                out normalizedTarget,
                out string targetError
            )
        )
        {
            return RefuseStatic(targetError);
        }

        return null;
    }

    private static ArchiveDecision? EvaluateOwnedMoveProtection(
        OriginalArchiveIndex sourceOriginals,
        OriginalArchiveIndex targetOriginals,
        string sourcePath,
        string targetPath,
        int ownerChapterId,
        ILogger logger,
        string phase
    )
    {
        ArchiveDecision sourceDecision = sourceOriginals.Evaluate(
            sourcePath,
            ownerChapterId,
            operationTargetsOwnOriginal: true,
            logger
        );
        if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string reason =
                $"the source '{sourcePath}' is not proven to be chapter {ownerChapterId}'s own original archive: {sourceDecision.Reason}";
            logger.LogWarning(
                "Refusing to move original archive {SourcePath} {Phase}: {Reason}. No file was changed.",
                sourcePath,
                phase,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        ArchiveDecision targetTargetDecision = targetOriginals.EvaluateOwnedMoveTarget(
            targetPath,
            ownerChapterId,
            logger,
            sourcePath
        );
        if (targetTargetDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string reason =
                $"the target '{targetPath}' is not a permitted owned-original move target for the target library's original archives: {targetTargetDecision.Reason}";
            logger.LogWarning(
                "Refusing to move original archive {SourcePath} to {TargetPath} {Phase}: {Reason}. No file was changed.",
                sourcePath,
                targetPath,
                phase,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!ReferenceEquals(sourceOriginals, targetOriginals))
        {
            ArchiveDecision targetSourceDecision = sourceOriginals.EvaluateOwnedMoveTarget(
                targetPath,
                ownerChapterId,
                logger,
                sourcePath
            );
            if (targetSourceDecision.Action != ArchiveMutationDecision.Proceed)
            {
                string reason =
                    $"the target '{targetPath}' is not a permitted owned-original move target for the source library's original archives: {targetSourceDecision.Reason}";
                logger.LogWarning(
                    "Refusing to move original archive {SourcePath} to {TargetPath} {Phase}: {Reason}. No file was changed.",
                    sourcePath,
                    targetPath,
                    phase,
                    reason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
            }
        }

        return null;
    }

    private static ArchiveDecision? EvaluateRestoreProtection(
        OriginalArchiveIndex originalOwnerOriginals,
        OriginalArchiveIndex movedOriginals,
        string movedPath,
        string originalPath,
        int ownerChapterId,
        ILogger logger,
        string phase
    )
    {
        ArchiveDecision originalDecision = originalOwnerOriginals.Evaluate(
            originalPath,
            ownerChapterId,
            operationTargetsOwnOriginal: true,
            logger
        );
        if (originalDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string reason =
                $"the restore target '{originalPath}' is not proven to be chapter {ownerChapterId}'s own original archive: {originalDecision.Reason}";
            logger.LogWarning(
                "Refusing to restore original archive {OriginalPath} from {MovedPath} {Phase}: {Reason}. No file was changed.",
                originalPath,
                movedPath,
                phase,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        ArchiveDecision movedAgainstOwner = originalOwnerOriginals.Evaluate(
            movedPath,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (movedAgainstOwner.Action != ArchiveMutationDecision.Proceed)
        {
            string reason =
                $"the moved archive '{movedPath}' is not proven distinct from the original library's archives: {movedAgainstOwner.Reason}";
            logger.LogWarning(
                "Refusing to restore original archive {OriginalPath} from {MovedPath} {Phase}: {Reason}. No file was changed.",
                originalPath,
                movedPath,
                phase,
                reason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!ReferenceEquals(originalOwnerOriginals, movedOriginals))
        {
            ArchiveDecision movedAgainstMovedLibrary = movedOriginals.Evaluate(
                movedPath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (movedAgainstMovedLibrary.Action != ArchiveMutationDecision.Proceed)
            {
                string reason =
                    $"the moved archive '{movedPath}' is not proven distinct from the target library's original archives: {movedAgainstMovedLibrary.Reason}";
                logger.LogWarning(
                    "Refusing to restore original archive {OriginalPath} from {MovedPath} {Phase}: {Reason}. No file was changed.",
                    originalPath,
                    movedPath,
                    phase,
                    reason
                );
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
            }
        }

        return null;
    }

    private static ArchiveDecision MoveOwnedArchiveUnderLease(
        LibraryMutationBatch libraryBatch,
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string sourceLibraryRoot,
        string targetLibraryRoot,
        ILogger logger,
        OriginalArchiveIndex sourceOriginals,
        OriginalArchiveIndex targetOriginals,
        int ownerChapterId,
        CancellationToken cancellationToken,
        OriginalArchiveIndex? protectedSourceOriginals = null,
        OriginalArchiveIndex? protectedTargetOriginals = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (
            !BatchCoversRoots(
                libraryBatch,
                logger,
                out string? batchFailure,
                sourceLibraryRoot,
                targetLibraryRoot
            )
        )
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, batchFailure!);
        }

        ArchiveDecision? lockedEvaluation = EvaluateOwnedMoveProtection(
            sourceOriginals,
            targetOriginals,
            sourcePath,
            targetPath,
            ownerChapterId,
            logger,
            "after acquiring the gate"
        );
        if (lockedEvaluation is ArchiveDecision lockedRefused)
        {
            return lockedRefused;
        }

        var indexesToInvalidate = new List<OriginalArchiveIndex>
        {
            sourceOriginals,
            targetOriginals,
        };
        if (protectedSourceOriginals is not null)
        {
            indexesToInvalidate.Add(protectedSourceOriginals);
        }

        if (protectedTargetOriginals is not null)
        {
            indexesToInvalidate.Add(protectedTargetOriginals);
        }

        return MoveArchiveWithVerification(
            libraryBatch,
            fileSystem,
            sourcePath,
            targetPath,
            logger,
            indexesToInvalidate,
            "original archive",
            [sourceLibraryRoot, targetLibraryRoot],
            cancellationToken
        );
    }

    private static ArchiveDecision RestoreMovedArchiveUnderLease(
        LibraryMutationBatch libraryBatch,
        IFileSystem fileSystem,
        string movedPath,
        string originalPath,
        string movedLibraryRoot,
        string originalLibraryRoot,
        ILogger logger,
        OriginalArchiveIndex originalOwnerOriginals,
        OriginalArchiveIndex movedOriginals,
        int ownerChapterId,
        CancellationToken cancellationToken,
        OriginalArchiveIndex? protectedOriginalOwnerOriginals = null,
        OriginalArchiveIndex? protectedMovedOriginals = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (
            !BatchCoversRoots(
                libraryBatch,
                logger,
                out string? batchFailure,
                movedLibraryRoot,
                originalLibraryRoot
            )
        )
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, batchFailure!);
        }

        ArchiveDecision? lockedEvaluation = EvaluateRestoreProtection(
            originalOwnerOriginals,
            movedOriginals,
            movedPath,
            originalPath,
            ownerChapterId,
            logger,
            "after acquiring the gate"
        );
        if (lockedEvaluation is ArchiveDecision lockedRefused)
        {
            return lockedRefused;
        }

        var indexesToInvalidate = new List<OriginalArchiveIndex>
        {
            originalOwnerOriginals,
            movedOriginals,
        };
        if (protectedOriginalOwnerOriginals is not null)
        {
            indexesToInvalidate.Add(protectedOriginalOwnerOriginals);
        }

        if (protectedMovedOriginals is not null)
        {
            indexesToInvalidate.Add(protectedMovedOriginals);
        }

        return MoveArchiveWithVerification(
            libraryBatch,
            fileSystem,
            movedPath,
            originalPath,
            logger,
            indexesToInvalidate,
            "original archive restore",
            [movedLibraryRoot, originalLibraryRoot],
            cancellationToken
        );
    }

    private static ArchiveDecision MoveArchiveWithVerification(
        LibraryMutationBatch libraryBatch,
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        ILogger logger,
        IReadOnlyList<OriginalArchiveIndex> indexesToInvalidate,
        string label,
        IReadOnlyCollection<string?> requiredLibraryRoots,
        CancellationToken cancellationToken
    )
    {
        if (libraryBatch is null)
        {
            return RefuseStatic("a held library mutation batch is required for this mutation");
        }

        foreach (string? root in requiredLibraryRoots)
        {
            if (!libraryBatch.Covers(root))
            {
                return RefuseStatic(
                    $"the held library mutation batch does not cover library root '{root}'"
                );
            }
        }

        PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath);
        if (identity != PathIdentity.Different)
        {
            string reason =
                $"source '{sourcePath}' and target '{targetPath}' could not be proven distinct directory entries ({identity}); refusing to move or overwrite either archive";
            logger.LogWarning("Refusing to move {Label}: {Reason}.", label, reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!FileExists(fileSystem, sourcePath))
        {
            string reason = $"the source archive '{sourcePath}' does not exist";
            logger.LogWarning("Refusing to move {Label}: {Reason}.", label, reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (FileExists(fileSystem, targetPath))
        {
            string reason =
                $"the target archive '{targetPath}' already exists; refusing to overwrite it";
            logger.LogWarning("Refusing to move {Label}: {Reason}.", label, reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        libraryBatch.MarkMutationStarting();
        try
        {
            fileSystem.Move(sourcePath, targetPath, overwrite: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool sourceStillExists = FileExists(fileSystem, sourcePath);
            bool targetNowExists = FileExists(fileSystem, targetPath);
            if (sourceStillExists && !targetNowExists)
            {
                string refusedReason =
                    $"could not move {label} '{sourcePath}' to '{targetPath}': {ex.Message}";
                logger.LogWarning(ex, "Refusing to move {Label}: {Reason}.", label, refusedReason);
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, refusedReason);
            }

            InvalidateAll(indexesToInvalidate);
            string recoveryReason =
                $"moving {label} '{sourcePath}' to '{targetPath}' failed with ambiguous file state (source exists: {sourceStillExists}, target exists: {targetNowExists}): {ex.Message}";
            logger.LogWarning(
                ex,
                "Archive {Label} move needs recovery: {Reason}. Preserving all files.",
                label,
                recoveryReason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Preserve, recoveryReason);
        }

        bool targetExists = FileExists(fileSystem, targetPath);
        bool sourceExists = FileExists(fileSystem, sourcePath);
        InvalidateAll(indexesToInvalidate);
        if (targetExists && !sourceExists)
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"moved {label} '{sourcePath}' to '{targetPath}' and verified the source is absent and target exists"
            );
        }

        string preserveReason =
            $"after moving {label} '{sourcePath}' to '{targetPath}' the resulting state could not be verified (source exists: {sourceExists}, target exists: {targetExists}); preserving all files for recovery";
        logger.LogWarning("Archive {Label} move needs recovery: {Reason}.", label, preserveReason);
        return new ArchiveDecision(ArchiveMutationDecision.Preserve, preserveReason);
    }

    private static void InvalidateAll(IReadOnlyList<OriginalArchiveIndex> indexes)
    {
        var seen = new HashSet<OriginalArchiveIndex>(ReferenceEqualityComparer.Instance);
        foreach (OriginalArchiveIndex index in indexes)
        {
            if (seen.Add(index))
            {
                index.Invalidate();
            }
        }
    }

    private static ArchiveMutationLease AcquireLease(IReadOnlyCollection<string> paths)
    {
        IDisposable gate = ChapterArchiveWriteGate.Acquire(paths);
        try
        {
            IDisposable permit = ArchiveMutationPermit.CreateScope(paths);
            return new ArchiveMutationLease(gate, permit);
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    private static async Task<ArchiveMutationLease> AcquireExclusiveLeaseAsync(
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken
    )
    {
        IDisposable gate = await ChapterArchiveWriteGate
            .AcquireExclusiveAsync(paths, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            IDisposable permit = ArchiveMutationPermit.CreateScope(paths);
            return new ArchiveMutationLease(gate, permit);
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    private static void InvalidateOriginals(
        OriginalArchiveIndex evaluationIndex,
        OriginalArchiveIndex? previousOriginals
    )
    {
        evaluationIndex.Invalidate();
        if (previousOriginals is not null && !ReferenceEquals(previousOriginals, evaluationIndex))
        {
            previousOriginals.Invalidate();
        }
    }

    private static async Task<(
        OriginalArchiveIndex? Index,
        string? FailureReason
    )> LoadFreshOriginalsAsync(
        FreshOriginalArchiveIndexLoader loader,
        IReadOnlyCollection<string?> requiredLibraryRoots,
        CancellationToken cancellationToken,
        LibraryMutationBatch? knownBatch = null
    )
    {
        Task<OriginalArchiveIndex>? loadTask;
        try
        {
            loadTask = loader(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, $"the fresh original archive index loader failed: {ex.Message}");
        }

        if (loadTask is null)
        {
            return (null, "the fresh original archive index loader returned no task");
        }

        OriginalArchiveIndex? fresh;
        try
        {
            fresh = await loadTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, $"the fresh original archive index loader failed: {ex.Message}");
        }

        if (fresh is null)
        {
            return (null, "the fresh original archive index loader returned null");
        }

        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                fresh,
                requiredLibraryRoots,
                knownBatch,
                out string? snapshotFailure
            )
        )
        {
            return (null, snapshotFailure);
        }

        return (fresh, null);
    }

    /// <summary>
    ///     The inline metadata write used when the library batch is already held by the caller (or
    ///     when the metadata service cannot stage): read/diff under the gates, then mark, write,
    ///     probe and read back while the library gate is still held.
    /// </summary>
    private static async Task<MetadataEnsureResult> EnsureSeriesMetadataCoreAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        CancellationToken cancellationToken,
        LibraryMutationBatch? libraryBatch = null,
        ExtractedMetadata? existingMetadata = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            MetadataReadPhase readPhase = await ReadCorrectedMetadataAsync(
                metadataHandling,
                logger,
                filePath,
                expectedSeries,
                existingMetadata
            );
            if (readPhase.TerminalResult is not null)
            {
                return readPhase.TerminalResult.Value;
            }

            ExtractedMetadata corrected = readPhase.Corrected;
            libraryBatch?.MarkMutationStarting();
            Task? writeTask = metadataHandling.WriteComicInfoAsync(filePath, corrected);
            if (writeTask is null)
            {
                logger.LogWarning(
                    "Could not write metadata for archive {FilePath} while ensuring series {ExpectedSeries}: the metadata write returned no task; the archive metadata was not confirmed updated.",
                    filePath,
                    expectedSeries
                );
                return MetadataEnsureResult.Failed(
                    $"the metadata write for '{filePath}' returned no task"
                );
            }

            await writeTask;

            return await VerifyPublishedMetadataWriteAsync(
                metadataHandling,
                logger,
                filePath,
                expectedSeries,
                corrected,
                cancellationToken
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
                "Could not update metadata for archive {FilePath} while ensuring series {ExpectedSeries}; leaving the archive metadata unchanged.",
                filePath,
                expectedSeries
            );
            return MetadataEnsureResult.Failed(
                $"could not ensure metadata for '{filePath}': {ex.Message}"
            );
        }
    }

    /// <summary>
    ///     Owned-batch metadata flow: this boundary acquires the library batch itself, so the
    ///     expensive part of the rewrite (read/diff and the sibling-copy/ZIP staging) runs under
    ///     the chapter path gate only. The chapter gate and permit are then released, the library
    ///     gate is acquired, and the chapter gate is reacquired for the short
    ///     revalidate/publish/readback window, which is where the mutation version is published.
    ///     Lock order stays library gate -> chapter path gate -> permit: the library gate is only
    ///     ever acquired while no chapter gate or permit is held, and the protection index is
    ///     re-evaluated under the final gates before anything is published.
    /// </summary>
    private static async Task<MetadataEnsureResult> EnsureSeriesMetadataWithOwnedBatchAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string> roots,
        OriginalArchiveIndex? protectedOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader,
        ExtractedMetadata? existingMetadata
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        StagedComicInfoWrite? staged = null;
        try
        {
            // Phase A: chapter gate only — evaluate protection, read/diff the metadata and build
            // the staged sibling rewrite without holding the library gate.
            OriginalArchiveIndex? evaluationIndex = protectedOriginals;
            ExtractedMetadata corrected;
            FileProbeState stagedBaseState;

            // Permit-aware: a caller that already holds the real gate for this path (a larger
            // mutation boundary such as move/reconcile) establishes a permit, so this nested
            // metadata step must not wait on the same gate again. The permit scope is created in
            // THIS method's frame: an AsyncLocal change made inside a separate helper method does
            // not flow back here, and a nested writer that cannot see the permit would wait on
            // the very gate this frame holds.
            IDisposable stagingGate = await ChapterArchiveWriteGate.AcquireAsync(
                [filePath],
                cancellationToken
            );
            IDisposable stagingPermit;
            try
            {
                stagingPermit = ArchiveMutationPermit.CreateScope([filePath]);
            }
            catch
            {
                stagingGate.Dispose();
                throw;
            }

            using (new ArchiveMutationLease(stagingGate, stagingPermit))
            {
                if (freshOriginalsLoader is not null)
                {
                    (evaluationIndex, string? freshFailure) = await LoadFreshOriginalsAsync(
                        freshOriginalsLoader,
                        roots,
                        cancellationToken,
                        null
                    );
                    if (evaluationIndex is null)
                    {
                        logger.LogWarning(
                            "Refusing to ensure metadata for {FilePath}: {Reason}",
                            filePath,
                            freshFailure
                        );
                        return MetadataEnsureResult.Failed(freshFailure!);
                    }
                }

                if (evaluationIndex is null)
                {
                    const string missingIndexReason =
                        "the protected original archive index is required when a library root is supplied for metadata writes";
                    logger.LogWarning(
                        "Refusing to ensure metadata for {FilePath}: {Reason}",
                        filePath,
                        missingIndexReason
                    );
                    return MetadataEnsureResult.Failed(missingIndexReason);
                }

                if (
                    !ValidateBoundarySnapshot(
                        evaluationIndex,
                        logger,
                        roots,
                        out string? snapshotFailure,
                        null
                    )
                )
                {
                    logger.LogWarning(
                        "Refusing to ensure metadata for {FilePath}: {Reason}",
                        filePath,
                        snapshotFailure
                    );
                    return MetadataEnsureResult.Failed(snapshotFailure!);
                }

                ArchiveDecision underLock = evaluationIndex.Evaluate(
                    filePath,
                    ownerChapterId,
                    operationTargetsOwnOriginal,
                    logger
                );
                if (underLock.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogWarning(
                        "Refusing to ensure metadata for {FilePath} after acquiring its gate: {Reason}",
                        filePath,
                        underLock.Reason
                    );
                    return MetadataEnsureResult.Failed(underLock.Reason);
                }

                MetadataReadPhase readPhase = await ReadCorrectedMetadataAsync(
                    metadataHandling,
                    logger,
                    filePath,
                    expectedSeries,
                    existingMetadata
                );
                if (readPhase.TerminalResult is not null)
                {
                    return readPhase.TerminalResult.Value;
                }

                corrected = readPhase.Corrected;
                stagedBaseState = readPhase.PreWriteState;

                Task<StagedComicInfoWrite?>? stageTask =
                    metadataHandling.TryStageComicInfoWriteAsync(
                        filePath,
                        corrected,
                        cancellationToken
                    );
                if (stageTask is not null)
                {
                    staged = await stageTask;
                }
            }

            // A cancellation that landed during staging must not slip past: the staged temp is
            // reclaimed by the finally below and nothing was marked or published.
            cancellationToken.ThrowIfCancellationRequested();

            // Phase B: the chapter gate/permit are released (the using scope above ended), so the
            // library gate is acquired with no chapter gate held — the inversion this staging
            // order exists to avoid.
            LibraryMutationBatch acquiredBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                roots,
                cancellationToken
            );
            try
            {
                if (
                    !BatchCoversRoots(
                        acquiredBatch,
                        logger,
                        out string? batchFailure,
                        roots.ToArray()
                    )
                )
                {
                    return MetadataEnsureResult.Failed(batchFailure!);
                }

                // Phase C: reacquire the chapter gate under the library gate and keep the
                // library-gate hold short: revalidate, publish, probe and read back.
                // Same permit-visibility rule as phase A: the permit scope must be established
                // in this frame so the inline write below (and any nested writer it calls) sees
                // it instead of waiting on the gate this frame holds.
                IDisposable publishGate = await ChapterArchiveWriteGate.AcquireAsync(
                    [filePath],
                    cancellationToken
                );
                IDisposable publishPermit;
                try
                {
                    publishPermit = ArchiveMutationPermit.CreateScope([filePath]);
                }
                catch
                {
                    publishGate.Dispose();
                    throw;
                }

                using (new ArchiveMutationLease(publishGate, publishPermit))
                {
                    if (
                        freshOriginalsLoader is not null
                        && evaluationIndex.GetMutationStaleReason() is not null
                    )
                    {
                        // Another batch published between staging and this revalidate; reload so
                        // the under-lock evaluation judges against the current library state.
                        (OriginalArchiveIndex? reloaded, string? reloadFailure) =
                            await LoadFreshOriginalsAsync(
                                freshOriginalsLoader,
                                roots,
                                cancellationToken,
                                acquiredBatch
                            );
                        if (reloaded is null)
                        {
                            logger.LogWarning(
                                "Refusing to ensure metadata for {FilePath}: {Reason}",
                                filePath,
                                reloadFailure
                            );
                            return MetadataEnsureResult.Failed(reloadFailure!);
                        }

                        evaluationIndex = reloaded;
                    }

                    ArchiveDecision underLock = evaluationIndex.Evaluate(
                        filePath,
                        ownerChapterId,
                        operationTargetsOwnOriginal,
                        logger
                    );
                    if (underLock.Action != ArchiveMutationDecision.Proceed)
                    {
                        logger.LogWarning(
                            "Refusing to ensure metadata for {FilePath} after acquiring its gate: {Reason}",
                            filePath,
                            underLock.Reason
                        );
                        return MetadataEnsureResult.Failed(underLock.Reason);
                    }

                    if (staged is not null)
                    {
                        // The target must be byte-identical (size/timestamps/head+tail sample) to
                        // what staging saw; anything else fails closed rather than clobbering a
                        // concurrent rewrite with a stale staged copy.
                        if (
                            !TryProbeReadableArchive(
                                filePath,
                                out FileProbeState publishState,
                                out string publishReason
                            )
                        )
                        {
                            logger.LogWarning(
                                "Could not verify metadata for archive {FilePath} while ensuring series {ExpectedSeries}: {Reason}; the archive is missing or unreadable before publishing the staged rewrite.",
                                filePath,
                                expectedSeries,
                                publishReason
                            );
                            return MetadataEnsureResult.Failed(
                                $"the archive '{filePath}' is missing or unreadable before publishing the staged metadata: {publishReason}"
                            );
                        }

                        if (publishState != stagedBaseState)
                        {
                            logger.LogWarning(
                                "Refusing to publish staged metadata for archive {FilePath} while ensuring series {ExpectedSeries}: the archive changed between staging and publishing.",
                                filePath,
                                expectedSeries
                            );
                            return MetadataEnsureResult.Failed(
                                $"the archive '{filePath}' changed between staging and publishing its metadata; refusing to overwrite it"
                            );
                        }
                    }

                    acquiredBatch.MarkMutationStarting();
                    if (staged is not null)
                    {
                        staged.Publish();
                    }
                    else
                    {
                        Task? writeTask = metadataHandling.WriteComicInfoAsync(filePath, corrected);
                        if (writeTask is null)
                        {
                            logger.LogWarning(
                                "Could not write metadata for archive {FilePath} while ensuring series {ExpectedSeries}: the metadata write returned no task; the archive metadata was not confirmed updated.",
                                filePath,
                                expectedSeries
                            );
                            return MetadataEnsureResult.Failed(
                                $"the metadata write for '{filePath}' returned no task"
                            );
                        }

                        await writeTask;
                    }

                    return await VerifyPublishedMetadataWriteAsync(
                        metadataHandling,
                        logger,
                        filePath,
                        expectedSeries,
                        corrected,
                        cancellationToken
                    );
                }
            }
            finally
            {
                await acquiredBatch.DisposeAsync();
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
                "Could not update metadata for archive {FilePath} while ensuring series {ExpectedSeries}; leaving the archive metadata unchanged.",
                filePath,
                expectedSeries
            );
            return MetadataEnsureResult.Failed(
                $"could not ensure metadata for '{filePath}': {ex.Message}"
            );
        }
        finally
        {
            // Unpublished or partially published staged rewrites leave no orphan temp sibling.
            staged?.Dispose();
        }
    }

    /// <summary>
    ///     The read/diff half shared by the inline and staged flows: the supported-path refusal,
    ///     the metadata read, the correction/series override, the unchanged fast path (with its
    ///     unconditional readable probe) and the changed-path pre-write probe. Returns the
    ///     terminal result when the operation must not write, or null when the caller should
    ///     write <paramref name="corrected" />; on that path <paramref name="preWriteState" />
    ///     carries the target's probed state captured immediately before the write so a later
    ///     publish can prove the target did not change underneath the staging step.
    /// </summary>
    private static async Task<MetadataReadPhase> ReadCorrectedMetadataAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        ExtractedMetadata? existingMetadata
    )
    {
        ExtractedMetadata corrected = new(string.Empty, string.Empty, string.Empty);
        FileProbeState preWriteState = default;

        if (!MetadataHandlingService.IsSupportedMetadataPath(filePath))
        {
            logger.LogWarning(
                "Could not ensure metadata for archive {FilePath} while ensuring series {ExpectedSeries}: the path is not a supported CBZ archive or ComicInfo.xml path; refusing to report success for a write the metadata service would ignore.",
                filePath,
                expectedSeries
            );
            return new MetadataReadPhase(
                MetadataEnsureResult.Failed(
                    $"the archive path '{filePath}' is not a supported CBZ archive or ComicInfo.xml path"
                ),
                corrected,
                preWriteState
            );
        }

        ExtractedMetadata? original = existingMetadata;
        if (original is null)
        {
            Task<ExtractedMetadata>? readTask =
                metadataHandling.GetSeriesAndTitleFromComicInfoAsync(filePath);
            if (readTask is null)
            {
                logger.LogWarning(
                    "Could not read metadata for archive {FilePath} while ensuring series {ExpectedSeries}: the metadata read returned no task; leaving the archive unchanged.",
                    filePath,
                    expectedSeries
                );
                return new MetadataReadPhase(
                    MetadataEnsureResult.Failed(
                        $"the metadata read for '{filePath}' returned no task"
                    ),
                    corrected,
                    preWriteState
                );
            }

            original = await readTask;
            if (original is null)
            {
                logger.LogWarning(
                    "Could not read metadata for archive {FilePath} while ensuring series {ExpectedSeries}: the metadata read returned null; leaving the archive unchanged.",
                    filePath,
                    expectedSeries
                );
                return new MetadataReadPhase(
                    MetadataEnsureResult.Failed(
                        $"the metadata read for '{filePath}' returned null"
                    ),
                    corrected,
                    preWriteState
                );
            }
        }

        corrected = original.CheckAndCorrect();
        if (!string.Equals(corrected.Series, expectedSeries, StringComparison.Ordinal))
        {
            corrected = corrected with { Series = expectedSeries };
        }

        if (corrected == original)
        {
            // Never report success for a missing, directory or otherwise unreadable path.
            // The probe is unconditional for every IMetadataHandlingService implementation,
            // cached or uncached: a decorator or alternate service that simulates a file
            // system must not be able to skip the fail-closed guard. The probe inspects the
            // file system only — no metadata service call, write or readback happens here.
            if (!TryProbeReadableArchive(filePath, out _, out string unchangedReason))
            {
                logger.LogWarning(
                    "Could not ensure metadata for archive {FilePath} while ensuring series {ExpectedSeries}: {Reason}; leaving the archive unchanged.",
                    filePath,
                    expectedSeries,
                    unchangedReason
                );
                return new MetadataReadPhase(
                    MetadataEnsureResult.Failed(
                        $"the archive '{filePath}' is missing or unreadable: {unchangedReason}"
                    ),
                    corrected,
                    preWriteState
                );
            }

            return new MetadataReadPhase(
                MetadataEnsureResult.AlreadyCorrect(
                    $"metadata for '{filePath}' already matches series '{expectedSeries}' with a corrected chapter number"
                ),
                corrected,
                preWriteState
            );
        }

        // The real metadata service silently returns for a missing file, so every metadata
        // write is probed for an existing, readable target regardless of the service type —
        // a decorator or alternate implementation must not be able to skip the fail-closed
        // guard. The probe is deferred until a write is actually needed so an unchanged read
        // costs no metadata readback.
        if (!TryProbeReadableArchive(filePath, out preWriteState, out string beforeReason))
        {
            logger.LogWarning(
                "Could not read metadata for archive {FilePath} while ensuring series {ExpectedSeries}: {Reason}; leaving the archive unchanged.",
                filePath,
                expectedSeries,
                beforeReason
            );
            return new MetadataReadPhase(
                MetadataEnsureResult.Failed(
                    $"the archive '{filePath}' is missing or unreadable: {beforeReason}"
                ),
                corrected,
                preWriteState
            );
        }

        return new MetadataReadPhase(null, corrected, preWriteState);
    }

    private readonly record struct MetadataReadPhase(
        MetadataEnsureResult? TerminalResult,
        ExtractedMetadata Corrected,
        FileProbeState PreWriteState
    );

    /// <summary>
    ///     The post-write half shared by the inline and staged flows: the readable probe of the
    ///     published target, the readback verification and the final result.
    /// </summary>
    private static async Task<MetadataEnsureResult> VerifyPublishedMetadataWriteAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        ExtractedMetadata corrected,
        CancellationToken cancellationToken
    )
    {
        if (!TryProbeReadableArchive(filePath, out _, out string afterReason))
        {
            logger.LogWarning(
                "Could not verify metadata for archive {FilePath} while ensuring series {ExpectedSeries}: {Reason}; the archive is missing or unreadable after the write.",
                filePath,
                expectedSeries,
                afterReason
            );
            return MetadataEnsureResult.Failed(
                $"the archive '{filePath}' is missing or unreadable after writing metadata: {afterReason}"
            );
        }

        MetadataReadbackResult readback = await VerifyMetadataReadbackAsync(
            metadataHandling,
            logger,
            filePath,
            corrected,
            cancellationToken
        );
        if (readback.Status == MetadataReadbackStatus.Mismatch)
        {
            logger.LogWarning(
                "Metadata write for archive {FilePath} while ensuring series {ExpectedSeries} did not take effect: {Reason}.",
                filePath,
                expectedSeries,
                readback.Reason
            );
            return MetadataEnsureResult.Failed(
                $"metadata for '{filePath}' did not match the corrected values after writing: {readback.Reason}"
            );
        }

        if (readback.Status != MetadataReadbackStatus.Matches)
        {
            logger.LogWarning(
                "Metadata write for archive {FilePath} while ensuring series {ExpectedSeries} could not be confirmed by reading it back ({ReadbackStatus}); refusing to report success.",
                filePath,
                expectedSeries,
                readback.Status
            );
            return MetadataEnsureResult.Failed(
                $"the metadata write for '{filePath}' could not be confirmed by reading it back ({readback.Status})"
            );
        }

        return MetadataEnsureResult.Updated(
            $"updated metadata for '{filePath}' to series '{expectedSeries}' with a corrected chapter number"
        );
    }

    private enum MetadataReadbackStatus
    {
        Matches,
        Mismatch,

        /// <summary>
        /// The readback returned a default/empty result (for example an unconfigured test
        /// substitute) or no task, so the implementation cannot be asked to confirm the write.
        /// </summary>
        ReadbackUnavailable,

        /// <summary>
        /// The readback explicitly reported it does not implement metadata reads; the write
        /// therefore cannot be confirmed and is reported as a failure.
        /// </summary>
        ReadbackUnsupported,
    }

    private readonly record struct MetadataReadbackResult(
        MetadataReadbackStatus Status,
        string? Reason
    );

    private readonly record struct FileProbeState(
        long Length,
        DateTime LastWriteTimeUtc,
        DateTime CreationTimeUtc,
        string Fingerprint
    );

    private static async Task<MetadataReadbackResult> VerifyMetadataReadbackAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        ExtractedMetadata expected,
        CancellationToken cancellationToken
    )
    {
        try
        {
            Task<ComicInfoReadResult>? readbackTask = metadataHandling.ReadComicInfoAsync(filePath);
            if (readbackTask is null)
            {
                return new MetadataReadbackResult(MetadataReadbackStatus.ReadbackUnavailable, null);
            }

            ComicInfoReadResult result = await readbackTask;
            if (result.Metadata is null)
            {
                return new MetadataReadbackResult(MetadataReadbackStatus.ReadbackUnavailable, null);
            }

            bool matches =
                result.HasComicInfo
                && string.Equals(
                    result.Metadata.Series ?? string.Empty,
                    expected.Series ?? string.Empty,
                    StringComparison.Ordinal
                )
                && string.Equals(
                    result.Metadata.ChapterTitle ?? string.Empty,
                    expected.ChapterTitle ?? string.Empty,
                    StringComparison.Ordinal
                )
                && string.Equals(
                    result.Metadata.Number ?? string.Empty,
                    expected.Number ?? string.Empty,
                    StringComparison.Ordinal
                );
            if (matches)
            {
                return new MetadataReadbackResult(MetadataReadbackStatus.Matches, null);
            }

            string reason = result.HasComicInfo
                ? $"read back Series='{result.Metadata.Series}', Title='{result.Metadata.ChapterTitle}', Number='{result.Metadata.Number}' instead of Series='{expected.Series}', Title='{expected.ChapterTitle}', Number='{expected.Number}'"
                : "the archive carries no ComicInfo.xml after the write";
            return new MetadataReadbackResult(MetadataReadbackStatus.Mismatch, reason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is NotSupportedException or NotImplementedException)
        {
            // A minimal implementation may not implement readback, so the write cannot be
            // confirmed; the caller reports the write as Failed rather than falling back to
            // comparing the archive's file state.
            return new MetadataReadbackResult(MetadataReadbackStatus.ReadbackUnsupported, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Reading back metadata from archive {FilePath} after writing it failed.",
                filePath
            );
            return new MetadataReadbackResult(
                MetadataReadbackStatus.Mismatch,
                $"reading the archive back failed: {ex.Message}"
            );
        }
    }

    private static bool TryProbeReadableArchive(
        string path,
        out FileProbeState state,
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
                string linkDetail = string.Empty;
                try
                {
                    if (new FileInfo(path).LinkTarget is not null)
                    {
                        linkDetail = " (a broken or looping symbolic link)";
                    }
                }
                catch
                {
                    // The link probe is diagnostic only.
                }

                reason = $"the archive file does not exist{linkDetail}";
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

            string fingerprint = Convert.ToHexString(SHA256.HashData(sample));
            state = new FileProbeState(
                length,
                info.LastWriteTimeUtc,
                info.CreationTimeUtc,
                fingerprint
            );
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    private const string MissingMetadataLibraryRootReason =
        "a library root (or a held library mutation batch covering a valid root) is required for metadata writes so the library mutation gate and versioned original archive index are enforced";

    private static string[] ResolveMetadataLibraryRoots(
        IReadOnlyCollection<string>? libraryRoots,
        LibraryMutationBatch? heldLibraryMutationBatch
    )
    {
        if (libraryRoots is { Count: > 0 })
        {
            return libraryRoots.ToArray();
        }

        if (heldLibraryMutationBatch is null)
        {
            return [];
        }

        // The held batch's root set was resolved once at acquisition: its roots are already
        // normalized and valid, so reuse them instead of re-probing every supplied root.
        return heldLibraryMutationBatch.RootSet.Roots.ToArray();
    }

    private static bool BatchCoversRoots(
        LibraryMutationBatch batch,
        ILogger logger,
        out string? failureReason,
        params string?[] libraryRoots
    )
    {
        failureReason = null;
        if (batch is null)
        {
            failureReason = "a held library mutation batch is required for this mutation";
            logger.LogWarning("Refusing archive mutation: {Reason}.", failureReason);
            return false;
        }

        // Per-root check in input order: a root known to the batch fast-paths from its resolved
        // root set with zero probes, and a blank or invalid root is refused exactly as the
        // per-root check always did. A root-set proof cannot replace this: it skips roots whose
        // normalization fails, so an invalid non-blank root would pass the proof and reach the
        // mutation instead of being refused.
        foreach (string? root in libraryRoots)
        {
            if (!batch.Covers(root))
            {
                failureReason =
                    $"the held library mutation batch does not cover library root '{root}'";
                logger.LogWarning("Refusing archive mutation: {Reason}.", failureReason);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates a passed or freshly loaded original-archive snapshot against the central mutation
    /// currency check and the required library roots. Unlike the legacy check, an unversioned
    /// snapshot (empty version map) is refused for boundary APIs unless a fresh loader supplied a
    /// versioned index. A version mismatch invalidates the snapshot and fails closed.
    /// </summary>
    private static bool ValidateBoundarySnapshot(
        OriginalArchiveIndex index,
        ILogger logger,
        IReadOnlyCollection<string?> requiredLibraryRoots,
        out string? failureReason,
        LibraryMutationBatch? knownBatch = null
    )
    {
        if (
            LibraryMutationValidation.TryValidateVersionedSnapshot(
                index,
                requiredLibraryRoots,
                knownBatch,
                out failureReason
            )
        )
        {
            return true;
        }

        logger.LogWarning("Refusing archive mutation: {Reason}.", failureReason);
        return false;
    }

    private static ArchiveDecision? ValidateCommon(
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string libraryRoot,
        OriginalArchiveIndex protectedOriginals,
        ILogger logger,
        out string normalizedSource,
        out string normalizedTarget
    )
    {
        normalizedSource = string.Empty;
        normalizedTarget = string.Empty;
        if (fileSystem is null)
        {
            return RefuseStatic("the file system is null");
        }

        if (protectedOriginals is null)
        {
            return RefuseStatic("the protected original archive index is required for a move");
        }

        if (string.IsNullOrWhiteSpace(libraryRoot))
        {
            return RefuseStatic("the library root is empty or whitespace");
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(libraryRoot, out string normalizedRoot))
        {
            return RefuseStatic($"the library root '{libraryRoot}' is not a valid path");
        }

        if (
            !TryValidateAbsoluteUnderRoot(
                sourcePath,
                "source archive",
                normalizedRoot,
                logger,
                out normalizedSource,
                out string sourceError
            )
        )
        {
            return RefuseStatic(sourceError);
        }

        if (
            !TryValidateAbsoluteUnderRoot(
                targetPath,
                "target archive",
                normalizedRoot,
                logger,
                out normalizedTarget,
                out string targetError
            )
        )
        {
            return RefuseStatic(targetError);
        }

        return null;
    }

    private static ArchiveDecision? ValidateSingle(
        string path,
        string libraryRoot,
        OriginalArchiveIndex protectedOriginals,
        ILogger logger,
        out string normalizedPath
    )
    {
        normalizedPath = string.Empty;
        if (protectedOriginals is null)
        {
            return RefuseStatic("the protected original archive index is required for a delete");
        }

        if (string.IsNullOrWhiteSpace(libraryRoot))
        {
            return RefuseStatic("the library root is empty or whitespace");
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(libraryRoot, out string normalizedRoot))
        {
            return RefuseStatic($"the library root '{libraryRoot}' is not a valid path");
        }

        if (
            !TryValidateAbsoluteUnderRoot(
                path,
                "archive path",
                normalizedRoot,
                logger,
                out normalizedPath,
                out string pathError
            )
        )
        {
            return RefuseStatic(pathError);
        }

        return null;
    }

    private static bool TryValidateAbsoluteUnderRoot(
        string? path,
        string label,
        string normalizedRoot,
        ILogger logger,
        out string normalizedPath,
        out string error
    )
    {
        normalizedPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = $"the {label} path is empty or whitespace";
            logger.LogWarning("Refusing archive mutation: {Reason}.", error);
            return false;
        }

        if (!Path.IsPathRooted(path))
        {
            error = $"the {label} path '{path}' is not an absolute path";
            logger.LogWarning("Refusing archive mutation: {Reason}.", error);
            return false;
        }

        if (!PhysicalPathResolver.TryNormalizeFullPath(path, out normalizedPath))
        {
            error = $"the {label} path '{path}' is not a valid file system path";
            logger.LogWarning("Refusing archive mutation: {Reason}.", error);
            return false;
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, normalizedRoot))
        {
            error =
                $"the {label} path '{normalizedPath}' is not strictly inside the library root '{normalizedRoot}'";
            logger.LogWarning("Refusing archive mutation: {Reason}.", error);
            return false;
        }

        return true;
    }

    private static ArchiveDecision? EvaluateSingleProtected(
        OriginalArchiveIndex protectedOriginals,
        string path,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        ILogger logger
    )
    {
        ArchiveDecision decision = protectedOriginals.Evaluate(
            path,
            ownerChapterId,
            operationTargetsOwnOriginal,
            logger
        );
        if (decision.Action == ArchiveMutationDecision.Proceed)
        {
            return null;
        }

        logger.LogWarning(
            "Refusing archive operation on {Path}: {Reason}. No file was changed.",
            path,
            decision.Reason
        );
        return decision;
    }

    private static ArchiveDecision? EvaluateBothProtected(
        OriginalArchiveIndex protectedOriginals,
        string sourcePath,
        string targetPath,
        int ownerChapterId,
        ArchiveMutationProtectionMode sourceMode,
        ArchiveMutationProtectionMode targetMode,
        ILogger logger,
        out string reason
    )
    {
        reason = string.Empty;
        ArchiveDecision sourceDecision = EvaluateWithMode(
            protectedOriginals,
            sourcePath,
            ownerChapterId,
            sourceMode,
            logger
        );
        if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
        {
            reason = sourceDecision.Reason;
            logger.LogWarning(
                "Refusing archive operation on source {SourcePath}: {Reason}. No file was changed.",
                sourcePath,
                reason
            );
            return sourceDecision;
        }

        ArchiveDecision targetDecision = EvaluateWithMode(
            protectedOriginals,
            targetPath,
            ownerChapterId,
            targetMode,
            logger
        );
        if (targetDecision.Action != ArchiveMutationDecision.Proceed)
        {
            reason = targetDecision.Reason;
            logger.LogWarning(
                "Refusing archive operation on target {TargetPath}: {Reason}. No file was changed.",
                targetPath,
                reason
            );
            return targetDecision;
        }

        return null;
    }

    private static ArchiveMutationProtectionMode ResolveProtectionMode(
        ArchiveMutationProtectionMode? protectionMode,
        bool operationTargetsOwnOriginal
    ) =>
        protectionMode
        ?? (
            operationTargetsOwnOriginal
                ? ArchiveMutationProtectionMode.OwnOriginal
                : ArchiveMutationProtectionMode.Distinct
        );

    private static ArchiveDecision EvaluateWithMode(
        OriginalArchiveIndex protectedOriginals,
        string path,
        int ownerChapterId,
        ArchiveMutationProtectionMode mode,
        ILogger logger
    )
    {
        if (mode == ArchiveMutationProtectionMode.Distinct)
        {
            return protectedOriginals.Evaluate(
                path,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
        }

        if (mode == ArchiveMutationProtectionMode.OwnOriginal)
        {
            return protectedOriginals.Evaluate(
                path,
                ownerChapterId,
                operationTargetsOwnOriginal: true,
                logger
            );
        }

        if (mode == ArchiveMutationProtectionMode.OwnOriginalOrDistinct)
        {
            ArchiveDecision own = protectedOriginals.Evaluate(
                path,
                ownerChapterId,
                operationTargetsOwnOriginal: true,
                logger
            );
            if (own.Action == ArchiveMutationDecision.Proceed)
            {
                return own;
            }

            ArchiveDecision distinct = protectedOriginals.Evaluate(
                path,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (distinct.Action == ArchiveMutationDecision.Proceed)
            {
                return distinct;
            }

            return new ArchiveDecision(
                ArchiveMutationDecision.Refuse,
                $"{own.Reason}; {distinct.Reason}"
            );
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Refuse,
            $"unknown archive mutation protection mode '{mode}'"
        );
    }

    private static ArchiveDecision? EvaluatePublishProtection(
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        string stagedPath,
        string destinationPath,
        ILogger logger,
        out string reason
    )
    {
        reason = string.Empty;
        ArchiveDecision stagedDecision = protectedOriginals.Evaluate(
            stagedPath,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (stagedDecision.Action != ArchiveMutationDecision.Proceed)
        {
            reason = stagedDecision.Reason;
            logger.LogWarning(
                "Refusing to publish staged archive {StagedPath}: {Reason}. No file was changed.",
                stagedPath,
                reason
            );
            return stagedDecision;
        }

        ArchiveDecision destinationDecision = protectedOriginals.Evaluate(
            destinationPath,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (destinationDecision.Action != ArchiveMutationDecision.Proceed)
        {
            reason = destinationDecision.Reason;
            logger.LogWarning(
                "Refusing to publish staged archive {StagedPath} to {DestinationPath}: {Reason}. No file was changed.",
                stagedPath,
                destinationPath,
                reason
            );
            return destinationDecision;
        }

        return null;
    }

    private static ArchiveDecision MoveFileUnderLeaseCore(
        LibraryMutationBatch libraryBatch,
        IFileSystem fileSystem,
        string sourcePath,
        string targetPath,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex protectedOriginals,
        OriginalArchiveIndex? previousOriginals,
        int ownerChapterId,
        ArchiveMutationProtectionMode sourceMode,
        ArchiveMutationProtectionMode targetMode,
        CancellationToken cancellationToken,
        bool invalidateProtectedOriginals = true,
        bool preserveProtectedOriginalsOnVerifiedSuccess = false
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!BatchCoversRoots(libraryBatch, logger, out string? batchFailure, libraryRoot))
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, batchFailure!);
        }

        void InvalidateMoveOriginals()
        {
            if (invalidateProtectedOriginals)
            {
                InvalidateOriginals(protectedOriginals, previousOriginals);
            }
        }

        void InvalidateVerifiedSuccessOriginals()
        {
            if (invalidateProtectedOriginals && !preserveProtectedOriginalsOnVerifiedSuccess)
            {
                InvalidateOriginals(protectedOriginals, previousOriginals);
            }
        }

        ArchiveDecision? lockedEvaluation = EvaluateBothProtected(
            protectedOriginals,
            sourcePath,
            targetPath,
            ownerChapterId,
            sourceMode,
            targetMode,
            logger,
            out string lockedReason
        );
        if (lockedEvaluation is ArchiveDecision lockedRefused)
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, lockedReason);
        }

        PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath);
        if (identity != PathIdentity.Different)
        {
            string reason =
                $"source '{sourcePath}' and target '{targetPath}' could not be proven distinct directory entries ({identity}); refusing to move or overwrite either archive";
            logger.LogWarning("Refusing to move archive: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (!FileExists(fileSystem, sourcePath))
        {
            string reason = $"the source archive '{sourcePath}' does not exist";
            logger.LogWarning("Refusing to move archive: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        if (FileExists(fileSystem, targetPath))
        {
            string reason =
                $"the target archive '{targetPath}' already exists; refusing to overwrite it";
            logger.LogWarning("Refusing to move archive: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, reason);
        }

        libraryBatch.MarkMutationStarting();
        try
        {
            fileSystem.Move(sourcePath, targetPath, overwrite: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool sourceStillExists = FileExists(fileSystem, sourcePath);
            bool targetNowExists = FileExists(fileSystem, targetPath);
            if (sourceStillExists && !targetNowExists)
            {
                string refusedReason =
                    $"could not move archive '{sourcePath}' to '{targetPath}': {ex.Message}";
                logger.LogWarning(ex, "Refusing to move archive: {Reason}.", refusedReason);
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, refusedReason);
            }

            InvalidateMoveOriginals();
            string recoveryReason =
                $"moving archive '{sourcePath}' to '{targetPath}' failed with ambiguous file state (source exists: {sourceStillExists}, target exists: {targetNowExists}): {ex.Message}";
            logger.LogWarning(
                ex,
                "Archive move needs recovery: {Reason}. Preserving all files.",
                recoveryReason
            );
            return new ArchiveDecision(ArchiveMutationDecision.Preserve, recoveryReason);
        }

        bool targetExists = FileExists(fileSystem, targetPath);
        bool sourceExists = FileExists(fileSystem, sourcePath);
        if (targetExists && !sourceExists)
        {
            InvalidateVerifiedSuccessOriginals();
            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"moved archive '{sourcePath}' to '{targetPath}' and verified the source is absent and target exists"
            );
        }

        InvalidateMoveOriginals();
        string preserveReason =
            $"after moving archive '{sourcePath}' to '{targetPath}' the resulting state could not be verified (source exists: {sourceExists}, target exists: {targetExists}); preserving all files for recovery";
        logger.LogWarning("Archive move needs recovery: {Reason}.", preserveReason);
        return new ArchiveDecision(ArchiveMutationDecision.Preserve, preserveReason);
    }

    private static ArchiveDecision DeleteFileUnderLeaseCore(
        LibraryMutationBatch libraryBatch,
        string path,
        string libraryRoot,
        ILogger logger,
        OriginalArchiveIndex protectedOriginals,
        OriginalArchiveIndex? previousOriginals,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        Action<string>? deleteFile,
        bool invalidateProtectedOriginals,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!BatchCoversRoots(libraryBatch, logger, out string? batchFailure, libraryRoot))
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, batchFailure!);
        }

        ArchiveDecision? lockedEvaluation = EvaluateSingleProtected(
            protectedOriginals,
            path,
            ownerChapterId,
            operationTargetsOwnOriginal,
            logger
        );
        if (lockedEvaluation is ArchiveDecision lockedRefused)
        {
            return new ArchiveDecision(ArchiveMutationDecision.Refuse, lockedRefused.Reason);
        }

        if (!File.Exists(path))
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                $"archive '{path}' is already absent; nothing to delete"
            );
        }

        void InvalidateDeleteIndexes()
        {
            if (invalidateProtectedOriginals)
            {
                InvalidateOriginals(protectedOriginals, previousOriginals);
            }
        }

        Action<string> deleter = deleteFile ?? File.Delete;
        libraryBatch.MarkMutationStarting();
        try
        {
            deleter(path);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool stillExists = File.Exists(path);
            if (stillExists)
            {
                string refusedReason = $"could not delete archive '{path}': {ex.Message}";
                logger.LogWarning(ex, "Refusing to delete archive: {Reason}.", refusedReason);
                InvalidateDeleteIndexes();
                return new ArchiveDecision(ArchiveMutationDecision.Refuse, refusedReason);
            }

            InvalidateDeleteIndexes();
            string recoveryReason =
                $"deleting archive '{path}' threw after the file disappeared: {ex.Message}";
            logger.LogWarning(ex, "Archive delete needs recovery: {Reason}.", recoveryReason);
            return new ArchiveDecision(ArchiveMutationDecision.Preserve, recoveryReason);
        }

        if (File.Exists(path))
        {
            InvalidateDeleteIndexes();
            string reason =
                $"archive '{path}' still exists after the delete call; preserving for recovery";
            logger.LogWarning("Archive delete needs recovery: {Reason}.", reason);
            return new ArchiveDecision(ArchiveMutationDecision.Preserve, reason);
        }

        InvalidateDeleteIndexes();
        return new ArchiveDecision(
            ArchiveMutationDecision.Proceed,
            $"deleted archive '{path}' and verified it is absent"
        );
    }

    private static UpscaledFileReconciliationResult PublishToMissingDestination(
        LibraryMutationBatch libraryBatch,
        string libraryRoot,
        IFileSystem fileSystem,
        string stagedPath,
        string destinationPath,
        ILogger logger,
        CancellationToken cancellationToken,
        LibraryMutationScope mutationScope = LibraryMutationScope.OriginalArchivePaths
    )
    {
        if (!BatchCoversRoots(libraryBatch, logger, out string? batchFailure, libraryRoot))
        {
            return UpscaledFileReconciliationResult.Refused(batchFailure!);
        }

        libraryBatch.MarkMutationStarting(mutationScope);
        try
        {
            fileSystem.Move(stagedPath, destinationPath, overwrite: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool stagedExists = FileExists(fileSystem, stagedPath);
            bool destinationExists = FileExists(fileSystem, destinationPath);
            if (destinationExists && !stagedExists)
            {
                return UpscaledFileReconciliationResult.Success(
                    destinationPath,
                    $"staged archive published to '{destinationPath}' (move reported: {ex.Message})"
                );
            }

            if (stagedExists && !destinationExists)
            {
                string refusedReason =
                    $"could not publish staged archive '{stagedPath}' to '{destinationPath}': {ex.Message}";
                logger.LogWarning(
                    ex,
                    "Refusing to publish staged archive: {Reason}. The staged archive was preserved.",
                    refusedReason
                );
                return UpscaledFileReconciliationResult.Refused(refusedReason, stagedPath);
            }

            string recoveryReason =
                $"publishing staged archive '{stagedPath}' to '{destinationPath}' failed with ambiguous state (staged exists: {stagedExists}, destination exists: {destinationExists}): {ex.Message}";
            logger.LogWarning(ex, "Staged publish needs recovery: {Reason}.", recoveryReason);
            return UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason);
        }

        bool stagedAfter = FileExists(fileSystem, stagedPath);
        bool destinationAfter = FileExists(fileSystem, destinationPath);
        if (destinationAfter && !stagedAfter)
        {
            return UpscaledFileReconciliationResult.Success(
                destinationPath,
                $"published staged archive '{stagedPath}' to '{destinationPath}'"
            );
        }

        if (!destinationAfter && stagedAfter)
        {
            string refusedReason =
                $"staged archive '{stagedPath}' was not moved to '{destinationPath}'";
            logger.LogWarning("Refusing to publish staged archive: {Reason}.", refusedReason);
            return UpscaledFileReconciliationResult.Refused(refusedReason, stagedPath);
        }

        string verifyReason =
            $"publish verification failed for staged archive '{stagedPath}' to '{destinationPath}' (staged exists: {stagedAfter}, destination exists: {destinationAfter})";
        logger.LogWarning("Staged publish needs recovery: {Reason}.", verifyReason);
        // There is no durable staged/backup artifact here: the caller's transient staged input is
        // not a recovery artifact, so never report it as one.
        return UpscaledFileReconciliationResult.NeedsRecovery(verifyReason);
    }

    private static UpscaledFileReconciliationResult AdoptExistingDestination(
        LibraryMutationBatch libraryBatch,
        string libraryRoot,
        IFileSystem fileSystem,
        string stagedPath,
        string destinationPath,
        string? reason,
        ILogger logger,
        LibraryMutationScope mutationScope = LibraryMutationScope.OriginalArchivePaths
    )
    {
        if (!BatchCoversRoots(libraryBatch, logger, out string? batchFailure, libraryRoot))
        {
            return UpscaledFileReconciliationResult.Refused(batchFailure!);
        }

        string adoptReason = string.IsNullOrWhiteSpace(reason)
            ? "existing destination already holds the verified archive; adopting it"
            : reason;
        if (FileExists(fileSystem, stagedPath))
        {
            libraryBatch.MarkMutationStarting(mutationScope);
            try
            {
                File.Delete(stagedPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Adopted existing destination {DestinationPath} but could not remove staged archive {StagedPath}; leaving the staged file in place for cleanup.",
                    destinationPath,
                    stagedPath
                );
            }

            if (File.Exists(stagedPath))
            {
                return UpscaledFileReconciliationResult.AlreadySatisfied(
                    destinationPath,
                    $"{adoptReason}; staged archive could not be removed and remains at '{stagedPath}'",
                    stagedPath
                );
            }
        }

        logger.LogInformation(
            "Adopted existing destination {DestinationPath}; removed staged archive {StagedPath}.",
            destinationPath,
            stagedPath
        );
        return UpscaledFileReconciliationResult.AlreadySatisfied(destinationPath, adoptReason);
    }

    private static UpscaledFileReconciliationResult PreserveDestinationAndStage(
        LibraryMutationBatch libraryBatch,
        string libraryRoot,
        IFileSystem fileSystem,
        string stagedPath,
        string destinationPath,
        string? reason,
        ILogger logger,
        LibraryMutationScope mutationScope = LibraryMutationScope.OriginalArchivePaths
    )
    {
        if (!BatchCoversRoots(libraryBatch, logger, out string? batchFailure, libraryRoot))
        {
            return UpscaledFileReconciliationResult.Refused(batchFailure!);
        }

        string? destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrEmpty(destinationDirectory))
        {
            string invalidReason =
                $"could not determine the destination directory for '{destinationPath}' to preserve the staged archive";
            logger.LogWarning(
                "Refusing to preserve staged archive: {Reason}. Destination was left untouched.",
                invalidReason
            );
            return UpscaledFileReconciliationResult.Refused(invalidReason, stagedPath);
        }

        string extension = Path.GetExtension(destinationPath);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".cbz";
        }

        string durableStagedPath = Path.Combine(
            destinationDirectory,
            $"{TempSiblingPath.StagedSafetyPrefix}{Guid.NewGuid():N}{extension}"
        );
        if (FileExists(fileSystem, durableStagedPath) || File.Exists(durableStagedPath))
        {
            string collisionReason =
                $"durable staged path '{durableStagedPath}' already exists while preserving destination '{destinationPath}'";
            logger.LogWarning(
                "Refusing to preserve staged archive: {Reason}. Destination was left untouched.",
                collisionReason
            );
            return UpscaledFileReconciliationResult.Refused(collisionReason, stagedPath);
        }

        libraryBatch.MarkMutationStarting(mutationScope);
        try
        {
            fileSystem.Move(stagedPath, durableStagedPath, overwrite: false);
        }
        catch (Exception ex)
        {
            bool stagedStillExists = FileExists(fileSystem, stagedPath);
            bool durableExistsAfterFailure = FileExists(fileSystem, durableStagedPath);
            string recoveryReason =
                $"could not move staged archive '{stagedPath}' to durable staged path '{durableStagedPath}' while preserving destination '{destinationPath}': {ex.Message}";
            if (durableExistsAfterFailure && !stagedStillExists)
            {
                logger.LogWarning(
                    ex,
                    "Preserve-and-stage needs recovery: {Reason}. Durable staged archive is at '{DurableStagedPath}'; destination '{DestinationPath}' was left untouched.",
                    recoveryReason,
                    durableStagedPath,
                    destinationPath
                );
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    recoveryReason,
                    durableStagedPath
                );
            }

            if (stagedStillExists && !durableExistsAfterFailure)
            {
                // Nothing durable was staged: surface this as a storage failure so the caller keeps
                // its spool and retries instead of completing against a transient temp path.
                logger.LogWarning(
                    ex,
                    "Refusing to preserve staged archive: {Reason}. Destination '{DestinationPath}' was left untouched; nothing durable was staged.",
                    recoveryReason,
                    destinationPath
                );
                return UpscaledFileReconciliationResult.Refused(recoveryReason, stagedPath);
            }

            string ambiguousRecoveryReason =
                $"{recoveryReason} (durable staged exists: {durableExistsAfterFailure}, original staged exists: {stagedStillExists})";
            logger.LogWarning(
                ex,
                "Preserve-and-stage needs recovery: {Reason}. Destination '{DestinationPath}' was left untouched.",
                ambiguousRecoveryReason,
                destinationPath
            );
            return durableExistsAfterFailure
                    ? UpscaledFileReconciliationResult.NeedsRecovery(
                        ambiguousRecoveryReason,
                        durableStagedPath
                    )
                : stagedStillExists
                    ? UpscaledFileReconciliationResult.Refused(ambiguousRecoveryReason, stagedPath)
                : UpscaledFileReconciliationResult.NeedsRecovery(ambiguousRecoveryReason);
        }

        bool durableExists = FileExists(fileSystem, durableStagedPath);
        bool stagedStillPresent = FileExists(fileSystem, stagedPath);
        if (!durableExists || stagedStillPresent)
        {
            string recoveryReason =
                $"staging verification failed while preserving destination '{destinationPath}' (durable staged exists: {durableExists}, original staged exists: {stagedStillPresent})";
            if (durableExists)
            {
                logger.LogWarning(
                    "Preserve-and-stage needs recovery: {Reason}. Durable staged archive is at '{DurableStagedPath}'.",
                    recoveryReason,
                    durableStagedPath
                );
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    recoveryReason,
                    durableStagedPath
                );
            }

            logger.LogWarning(
                "Refusing to preserve staged archive: {Reason}. Destination '{DestinationPath}' was left untouched; nothing durable was staged.",
                recoveryReason,
                destinationPath
            );
            return stagedStillPresent
                ? UpscaledFileReconciliationResult.Refused(recoveryReason, stagedPath)
                : UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason);
        }

        string baseReason = string.IsNullOrWhiteSpace(reason)
            ? $"existing destination '{destinationPath}' was preserved; new archive staged"
            : $"{reason}; existing destination '{destinationPath}' was preserved; new archive staged at '{durableStagedPath}'";
        logger.LogWarning(
            "Preserved existing destination {DestinationPath}; staged the new archive at durable path {StagedPath}.",
            destinationPath,
            durableStagedPath
        );
        return UpscaledFileReconciliationResult.NeedsRecovery(baseReason, durableStagedPath);
    }

    private static UpscaledFileReconciliationResult ReplaceVerifiedDestination(
        LibraryMutationBatch libraryBatch,
        string libraryRoot,
        IFileSystem fileSystem,
        string stagedPath,
        string destinationPath,
        string? reason,
        ILogger logger,
        CancellationToken cancellationToken,
        LibraryMutationScope mutationScope = LibraryMutationScope.OriginalArchivePaths
    )
    {
        if (!BatchCoversRoots(libraryBatch, logger, out string? batchFailure, libraryRoot))
        {
            return UpscaledFileReconciliationResult.Refused(batchFailure!);
        }

        string? destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrEmpty(destinationDirectory))
        {
            string invalidReason =
                $"could not determine the destination directory for '{destinationPath}' to back it up before replacement";
            logger.LogWarning("Refusing to replace destination: {Reason}.", invalidReason);
            return UpscaledFileReconciliationResult.Refused(invalidReason, stagedPath);
        }

        string extension = Path.GetExtension(destinationPath);
        string backupPath = Path.Combine(
            destinationDirectory,
            $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}{extension}"
        );
        if (FileExists(fileSystem, backupPath) || File.Exists(backupPath))
        {
            string collisionReason =
                $"backup path '{backupPath}' already exists; refusing to replace destination '{destinationPath}'";
            logger.LogWarning("Refusing to replace destination: {Reason}.", collisionReason);
            return UpscaledFileReconciliationResult.Refused(collisionReason, stagedPath);
        }

        libraryBatch.MarkMutationStarting(mutationScope);
        try
        {
            fileSystem.Move(destinationPath, backupPath, overwrite: false);
        }
        catch (Exception ex)
        {
            bool destinationExists = FileExists(fileSystem, destinationPath);
            bool backupExists = FileExists(fileSystem, backupPath);
            if (destinationExists && !backupExists)
            {
                string refusedReason =
                    $"could not back up existing destination '{destinationPath}' to '{backupPath}': {ex.Message}";
                logger.LogWarning(
                    ex,
                    "Refusing to replace destination: {Reason}. Destination was left untouched.",
                    refusedReason
                );
                return UpscaledFileReconciliationResult.Refused(refusedReason, stagedPath);
            }

            string recoveryReason =
                $"backing up destination '{destinationPath}' to '{backupPath}' failed with ambiguous state (destination exists: {destinationExists}, backup exists: {backupExists}): {ex.Message}";
            logger.LogWarning(
                ex,
                "Replace destination needs recovery: {Reason}. Staged archive remains at '{StagedPath}'.",
                recoveryReason,
                stagedPath
            );
            // Only a durable backup is a recovery artifact; the caller's transient staged path
            // is never reported as a durable recovery path.
            return backupExists
                ? UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason, backupPath)
                : UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason);
        }

        bool backupAfterMove = FileExists(fileSystem, backupPath);
        bool destinationAfterBackup = FileExists(fileSystem, destinationPath);
        if (!backupAfterMove || destinationAfterBackup)
        {
            string recoveryReason =
                $"backup verification failed for destination '{destinationPath}' (backup '{backupPath}' exists: {backupAfterMove}, destination still exists: {destinationAfterBackup})";
            bool stagedStillPresentAfterBackup = FileExists(fileSystem, stagedPath);
            if (!backupAfterMove && stagedStillPresentAfterBackup)
            {
                logger.LogWarning(
                    "Refusing to replace destination: {Reason}. Nothing durable was staged; the staged archive remains at '{StagedPath}'.",
                    recoveryReason,
                    stagedPath
                );
                return UpscaledFileReconciliationResult.Refused(recoveryReason, stagedPath);
            }

            logger.LogWarning(
                "Replace destination needs recovery: {Reason}. Durable backup: '{BackupPath}'.",
                recoveryReason,
                backupAfterMove ? backupPath : "(none)"
            );
            return backupAfterMove
                ? UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason, backupPath)
                : UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason);
        }

        try
        {
            fileSystem.Move(stagedPath, destinationPath, overwrite: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Do not leave the destination missing if the caller is cancelled after the backup move.
            bool restored = TryRestoreBackup(fileSystem, backupPath, destinationPath, logger);
            if (!restored)
            {
                logger.LogWarning(
                    "Cancelled after moving destination '{DestinationPath}' to backup '{BackupPath}', and restoring it failed; backup remains at '{BackupPath}'.",
                    destinationPath,
                    backupPath,
                    backupPath
                );
            }

            throw;
        }
        catch (Exception ex)
        {
            bool destinationNowExists = FileExists(fileSystem, destinationPath);
            bool stagedStillExists = FileExists(fileSystem, stagedPath);
            if (!destinationNowExists)
            {
                bool restored = TryRestoreBackup(fileSystem, backupPath, destinationPath, logger);
                if (restored)
                {
                    string refusedReason =
                        $"could not publish staged archive '{stagedPath}' to '{destinationPath}': {ex.Message}; previous archive was restored from backup and the staged archive was preserved";
                    logger.LogWarning(
                        ex,
                        "Refusing to replace destination: {Reason}.",
                        refusedReason
                    );
                    return UpscaledFileReconciliationResult.Refused(
                        refusedReason,
                        stagedStillExists ? stagedPath : null
                    );
                }

                bool backupStillExists = FileExists(fileSystem, backupPath);
                string recoveryReason =
                    $"could not publish staged archive '{stagedPath}' to '{destinationPath}': {ex.Message}; restoring previous archive from backup '{backupPath}' also failed";
                logger.LogWarning(
                    ex,
                    "Replace destination needs recovery: {Reason}. Original archive backup '{BackupPath}' exists: {BackupExists}; staged archive is at '{StagedPath}'.",
                    recoveryReason,
                    backupPath,
                    backupStillExists,
                    stagedPath
                );
                return backupStillExists
                    ? UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason, backupPath)
                    : UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason);
            }

            bool backupAfterError = FileExists(fileSystem, backupPath);
            if (!stagedStillExists)
            {
                logger.LogWarning(
                    "Published staged archive '{StagedPath}' to '{DestinationPath}' despite a reported move error; previous archive backup '{BackupPath}' exists: {BackupExists}.",
                    stagedPath,
                    destinationPath,
                    backupPath,
                    backupAfterError
                );
                return UpscaledFileReconciliationResult.Success(
                    destinationPath,
                    string.IsNullOrWhiteSpace(reason)
                        ? $"staged archive published to '{destinationPath}'; previous archive preserved at '{backupPath}'"
                        : $"{reason}; staged archive published to '{destinationPath}'; previous archive preserved at '{backupPath}'",
                    backupAfterError ? backupPath : null
                );
            }

            string ambiguousReason =
                $"publishing staged archive '{stagedPath}' to '{destinationPath}' failed with ambiguous state: {ex.Message}; previous archive backup '{backupPath}' exists: {backupAfterError}";
            logger.LogWarning(ex, "Replace destination needs recovery: {Reason}.", ambiguousReason);
            return backupAfterError
                ? UpscaledFileReconciliationResult.NeedsRecovery(ambiguousReason, backupPath)
                : UpscaledFileReconciliationResult.NeedsRecovery(ambiguousReason);
        }

        bool destinationPublished = FileExists(fileSystem, destinationPath);
        bool stagedRemaining = FileExists(fileSystem, stagedPath);
        bool backupAfterPublish = FileExists(fileSystem, backupPath);
        if (destinationPublished && !stagedRemaining)
        {
            logger.LogWarning(
                "Published staged archive '{StagedPath}' to '{DestinationPath}'; previous archive was preserved at durable backup '{BackupPath}'.",
                stagedPath,
                destinationPath,
                backupPath
            );
            return UpscaledFileReconciliationResult.Success(
                destinationPath,
                string.IsNullOrWhiteSpace(reason)
                    ? $"staged archive published to '{destinationPath}'; previous archive preserved at '{backupPath}'"
                    : $"{reason}; staged archive published to '{destinationPath}'; previous archive preserved at '{backupPath}'",
                backupAfterPublish ? backupPath : null
            );
        }

        if (!destinationPublished)
        {
            bool restored = TryRestoreBackup(fileSystem, backupPath, destinationPath, logger);
            if (restored)
            {
                string refusedReason =
                    $"publish verification failed for staged archive '{stagedPath}' to '{destinationPath}'; previous archive was restored from backup and the staged archive was preserved";
                logger.LogWarning("Refusing to replace destination: {Reason}.", refusedReason);
                return UpscaledFileReconciliationResult.Refused(
                    refusedReason,
                    stagedRemaining ? stagedPath : null
                );
            }

            bool backupStillExistsAfterRestore = FileExists(fileSystem, backupPath);
            string recoveryReason =
                $"publish verification failed for staged archive '{stagedPath}' to '{destinationPath}' and restoring previous archive from backup '{backupPath}' also failed";
            logger.LogWarning(
                "Replace destination needs recovery: {Reason}. Durable backup '{BackupPath}' exists: {BackupExists}.",
                recoveryReason,
                backupPath,
                backupStillExistsAfterRestore
            );
            return backupStillExistsAfterRestore
                ? UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason, backupPath)
                : UpscaledFileReconciliationResult.NeedsRecovery(recoveryReason);
        }

        string leftoverReason =
            $"publish verification found both destination '{destinationPath}' and staged archive '{stagedPath}' present; previous archive backup '{backupPath}' exists: {backupAfterPublish}";
        logger.LogWarning("Replace destination needs recovery: {Reason}.", leftoverReason);
        return backupAfterPublish
            ? UpscaledFileReconciliationResult.NeedsRecovery(leftoverReason, backupPath)
            : UpscaledFileReconciliationResult.NeedsRecovery(leftoverReason);
    }

    private static bool TryRestoreBackup(
        IFileSystem fileSystem,
        string backupPath,
        string destinationPath,
        ILogger logger
    )
    {
        try
        {
            if (FileExists(fileSystem, destinationPath))
            {
                logger.LogWarning(
                    "Could not restore previous archive from backup '{BackupPath}' to '{DestinationPath}' because the destination path already exists; leaving the backup in place.",
                    backupPath,
                    destinationPath
                );
                return false;
            }

            if (!FileExists(fileSystem, backupPath))
            {
                logger.LogWarning(
                    "Could not restore previous archive because backup '{BackupPath}' is missing.",
                    backupPath
                );
                return false;
            }

            fileSystem.Move(backupPath, destinationPath, overwrite: false);
            bool restored =
                FileExists(fileSystem, destinationPath) && !FileExists(fileSystem, backupPath);
            if (!restored)
            {
                logger.LogWarning(
                    "Restoring previous archive from backup '{BackupPath}' to '{DestinationPath}' could not be verified; backup remains for recovery.",
                    backupPath,
                    destinationPath
                );
            }

            return restored;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not restore previous archive from backup '{BackupPath}' to '{DestinationPath}'; backup remains for recovery.",
                backupPath,
                destinationPath
            );
            return false;
        }
    }

    private static bool FileExists(IFileSystem fileSystem, string path)
    {
        try
        {
            return fileSystem.FileExists(path) || File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static ArchiveDecision RefuseStatic(string reason) =>
        new(ArchiveMutationDecision.Refuse, reason);
}
