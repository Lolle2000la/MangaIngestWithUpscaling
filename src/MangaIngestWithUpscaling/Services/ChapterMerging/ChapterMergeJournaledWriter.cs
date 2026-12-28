using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

public sealed record ChapterMergeConsumedFileCandidate(
    string FullPath,
    string? RelativePath,
    int? ChapterId,
    string? ContentHash,
    string Role
);

/// <summary>
///     Test-only counter for the strict structural page validations the journaled writer performs
///     (one per <c>ReadImagePageNames</c> call). Scope it with
///     <see cref="ChapterMergeJournaledWriter.BeginWriterValidationMetricsScopeForTest" />.
/// </summary>
internal sealed class ChapterMergeWriterValidationMetrics
{
    private int _sourcePageValidationCount;

    /// <summary>Strict page validations completed so far.</summary>
    public int SourcePageValidationCount => Volatile.Read(ref _sourcePageValidationCount);

    internal void RecordSourcePageValidation() =>
        Interlocked.Increment(ref _sourcePageValidationCount);
}

/// <summary>
///     Inputs for one journaled publish operation. All source/target paths are already resolved by
///     the coordinator; the writer never derives a destination from a manga title.
/// </summary>
public sealed class ChapterMergeWriteRequest
{
    public required ChapterMergePlan Plan { get; init; }
    public required string OperationId { get; init; }
    public required string LibraryRoot { get; init; }

    /// <summary>
    ///     Optional additional roots (for example configured ingest paths) that source archives may
    ///     live under. Consumed source files under these roots are tracked in the journal and only
    ///     deleted after a committed database save.
    /// </summary>
    public IReadOnlyList<string>? AdditionalSourceRoots { get; init; }
    public string? UpscaledLibraryRoot { get; init; }
    public int? LibraryId { get; init; }
    public int? MangaId { get; init; }
    public int? TargetChapterId { get; init; }
    public required string TargetFullPath { get; init; }
    public required string TargetRelativePath { get; init; }
    public required string TargetFileName { get; init; }
    public required ExtractedMetadata TargetMetadata { get; init; }

    /// <summary>
    ///     The library mutation session held for the publish phase. Required by
    ///     <see cref="WriteAsync" />; a staged request may leave it unset because
    ///     <see cref="StageAsync" /> runs without a library gate and <see cref="PublishAsync" />
    ///     receives the session explicitly.
    /// </summary>
    public LibraryMutationSession? Session { get; init; }
    public IFileSystem? FileSystem { get; init; }
    public bool RequestUpscaled { get; init; }
    public bool ClearUpscaled { get; init; }
    public string? UpscaledTargetFullPath { get; init; }
    public string? UpscaledTargetRelativePath { get; init; }
    public int? UpscaledProfileId { get; init; }
    public bool WriteMetadata { get; init; } = true;

    /// <summary>
    ///     Expected pre-existing target facts captured by the planning probe when the plan was built.
    ///     The writer fails closed before any mutation when the actual target archive no longer
    ///     matches them, so a target replaced between planning and execution is never published over.
    /// </summary>
    public string? ExpectedTargetPreHash { get; init; }
    public int? ExpectedTargetPageCount { get; init; }
    public IReadOnlyList<string>? ExpectedTargetPageNames { get; init; }
    public string? ExpectedUpscaledTargetPreHash { get; init; }
    public int? ExpectedUpscaledTargetPageCount { get; init; }
    public IReadOnlyList<string>? ExpectedUpscaledTargetPageNames { get; init; }

    /// <summary>
    ///     Strict execution-probe facts for upscaled member source archives when the plan builds
    ///     upscaled content. The writer compares each actual upscaled source archive's bytes and
    ///     pages against these facts before copying, so a swapped upscaled source fails closed.
    /// </summary>
    public IReadOnlyList<ChapterMergeFileFacts>? ExpectedUpscaledSourceFacts { get; init; }
    public IReadOnlyList<ChapterMergeConsumedFileCandidate> AdditionalConsumedFiles { get; init; } =
    [];
    public IReadOnlyList<ChapterMergeConsumedFileCandidate> AdditionalConsumedUpscaledFiles { get; init; } =
    [];
}

public sealed class ChapterMergeWriteResult
{
    public required ChapterMergePlan Plan { get; init; }
    public required string OperationId { get; init; }
    public required string JournalPath { get; init; }
    public required string TargetFullPath { get; init; }
    public required string TargetRelativePath { get; init; }
    public required string TargetFileName { get; init; }
    public int? TargetChapterId { get; init; }
    public bool TargetPreExisted { get; init; }
    public string? BackupPath { get; init; }
    public string? StagingTempPath { get; init; }
    public string? TargetPostHash { get; init; }
    public bool UpscaledWritten { get; init; }
    public bool UpscaledCleared { get; init; }
    public string? UpscaledTargetFullPath { get; init; }
    public string? UpscaledBackupPath { get; init; }
    public string? UpscaledTargetPostHash { get; init; }
    public int? UpscaledProfileId { get; init; }
    public required IReadOnlyList<OriginalChapterPart> ResultingOriginalParts { get; init; }
    public required IReadOnlyList<ChapterMergeJournalConsumedFile> ConsumedFiles { get; init; }
    public required IReadOnlyList<ChapterMergeJournalConsumedFile> ConsumedUpscaledFiles { get; init; }
    public required ExtractedMetadata TargetMetadata { get; init; }
}

/// <summary>
///     Central journaled writer for merge publishes (new merge, extend, rebuild, and the legacy
///     append primitive). It owns no library mutation gate: every write runs under the caller's held
///     <see cref="LibraryMutationSession" /> and the journal lifecycle is recoverable by
///     <see cref="ChapterMergeJournalRecovery" />.
/// </summary>
public static class ChapterMergeJournaledWriter
{
    internal sealed class SourceDescriptor
    {
        public required ChapterMergePlannedMember Member { get; init; }
        public required OriginalChapterPart PlannedPart { get; init; }
        public bool IsExistingMergedMember { get; init; }
        public string? SourceFullPath { get; init; }
        public string? ContentHash { get; init; }
        public int ImageCount { get; init; }
        public int OldStart { get; init; }
        public int OldEnd { get; init; }
        public string? RawComicInfoXml { get; init; }
        public ExtractedMetadata? Metadata { get; init; }
        public IReadOnlyList<string>? SourcePageNames { get; init; }

        /// <summary>
        ///     Set once the strict structural preflight read validated one side of this source, so
        ///     a later copy-time check that matches the trusted preflight hash may skip repeating
        ///     the page decompression.
        /// </summary>
        public bool PreflightValidated { get; set; }
        public string? UpscaledSourceFullPath { get; set; }
        public string? UpscaledContentHash { get; set; }
        public IReadOnlyList<string>? UpscaledSourcePageNames { get; set; }
        public int UpscaledImageCount { get; set; }
    }

    private static readonly AsyncLocal<Action<ChapterMergeWriteRequest>?> AfterJournaledSourcePreflightHookForTest =
        new();

    internal static IDisposable BeginAfterJournaledSourcePreflightHookForTest(
        Action<ChapterMergeWriteRequest> hook
    )
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<ChapterMergeWriteRequest>? previous = AfterJournaledSourcePreflightHookForTest.Value;
        AfterJournaledSourcePreflightHookForTest.Value = hook;
        return new AfterJournaledSourcePreflightHookScope(previous);
    }

    private sealed class AfterJournaledSourcePreflightHookScope(
        Action<ChapterMergeWriteRequest>? previous
    ) : IDisposable
    {
        public void Dispose() => AfterJournaledSourcePreflightHookForTest.Value = previous;
    }

    private static readonly AsyncLocal<Action<string>?> AfterSourceCopyHookForTest = new();

    internal static IDisposable BeginAfterSourceCopyHookForTest(Action<string> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<string>? previous = AfterSourceCopyHookForTest.Value;
        AfterSourceCopyHookForTest.Value = hook;
        return new AfterSourceCopyHookScope(previous);
    }

    private sealed class AfterSourceCopyHookScope(Action<string>? previous) : IDisposable
    {
        public void Dispose() => AfterSourceCopyHookForTest.Value = previous;
    }

    private static readonly AsyncLocal<Action<ChapterMergeWriteRequest>?> AfterUpscaledSnapshotHookForTest =
        new();

    /// <summary>
    ///     Test-only hook fired right after the writer captured its immutable upscaled-target
    ///     snapshot and before the snapshot is used for consumed-file tracking, the journal or the
    ///     build, so a race can be injected between capture and first use.
    /// </summary>
    internal static IDisposable BeginAfterUpscaledSnapshotHookForTest(
        Action<ChapterMergeWriteRequest> hook
    )
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<ChapterMergeWriteRequest>? previous = AfterUpscaledSnapshotHookForTest.Value;
        AfterUpscaledSnapshotHookForTest.Value = hook;
        return new AfterUpscaledSnapshotHookScope(previous);
    }

    private sealed class AfterUpscaledSnapshotHookScope(Action<ChapterMergeWriteRequest>? previous)
        : IDisposable
    {
        public void Dispose() => AfterUpscaledSnapshotHookForTest.Value = previous;
    }

    private static readonly AsyncLocal<ChapterMergeWriterValidationMetrics?> WriterValidationMetricsForTest =
        new();

    /// <summary>
    ///     Test-only scope counting the writer's strict page validations (one per
    ///     <c>ReadImagePageNames</c> call), so tests can pin that a trusted preflight hash skips
    ///     the redundant copy-time revalidation instead of merely observing the merge outcome.
    /// </summary>
    internal static ChapterMergeWriterValidationMetrics BeginWriterValidationMetricsScopeForTest(
        out IDisposable scope
    )
    {
        ChapterMergeWriterValidationMetrics metrics = new();
        ChapterMergeWriterValidationMetrics? previous = WriterValidationMetricsForTest.Value;
        WriterValidationMetricsForTest.Value = metrics;
        scope = new WriterValidationMetricsScope(previous);
        return metrics;
    }

    private sealed class WriterValidationMetricsScope(ChapterMergeWriterValidationMetrics? previous)
        : IDisposable
    {
        public void Dispose() => WriterValidationMetricsForTest.Value = previous;
    }

    private static readonly AsyncLocal<Action<ChapterMergeWriteRequest>?> BeforeFinalSourceRecheckHookForTest =
        new();

    internal static IDisposable BeginBeforeFinalSourceRecheckHookForTest(
        Action<ChapterMergeWriteRequest> hook
    )
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<ChapterMergeWriteRequest>? previous = BeforeFinalSourceRecheckHookForTest.Value;
        BeforeFinalSourceRecheckHookForTest.Value = hook;
        return new BeforeFinalSourceRecheckHookScope(previous);
    }

    private sealed class BeforeFinalSourceRecheckHookScope(
        Action<ChapterMergeWriteRequest>? previous
    ) : IDisposable
    {
        public void Dispose() => BeforeFinalSourceRecheckHookForTest.Value = previous;
    }

    private static readonly AsyncLocal<Action<ChapterMergeWriteRequest>?> AfterStagingHookForTest =
        new();

    /// <summary>
    ///     Test-only hook fired at the end of <see cref="StageAsync" /> after the merged archives
    ///     were staged into private sibling temps and before the publish phase starts. It runs with
    ///     no library mutation gate held, so a test can swap a source, target or upscaled target
    ///     between staging and publishing.
    /// </summary>
    internal static IDisposable BeginAfterStagingHookForTest(Action<ChapterMergeWriteRequest> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<ChapterMergeWriteRequest>? previous = AfterStagingHookForTest.Value;
        AfterStagingHookForTest.Value = hook;
        return new AfterStagingHookScope(previous);
    }

    private sealed class AfterStagingHookScope(Action<ChapterMergeWriteRequest>? previous)
        : IDisposable
    {
        public void Dispose() => AfterStagingHookForTest.Value = previous;
    }

    private static readonly AsyncLocal<Action<ChapterMergeWriteRequest>?> AfterTargetCommitHookForTest =
        new();

    /// <summary>
    ///     Test-only error injection point that runs after the normal target archive has been
    ///     committed exclusively and before its post-publish verification and phase advance, so
    ///     tests can reproduce a failure between publish and the <c>Published</c> phase update.
    /// </summary>
    internal static IDisposable BeginAfterTargetCommitHookForTest(
        Action<ChapterMergeWriteRequest> hook
    )
    {
        ArgumentNullException.ThrowIfNull(hook);
        Action<ChapterMergeWriteRequest>? previous = AfterTargetCommitHookForTest.Value;
        AfterTargetCommitHookForTest.Value = hook;
        return new AfterTargetCommitHookScope(previous);
    }

    private sealed class AfterTargetCommitHookScope(Action<ChapterMergeWriteRequest>? previous)
        : IDisposable
    {
        public void Dispose() => AfterTargetCommitHookForTest.Value = previous;
    }

    /// <summary>
    ///     Result of the staging phase: the merged archives are built at private sibling temp paths
    ///     and every fact the publish phase needs (snapshot facts, post hashes, the prepared journal
    ///     record) is captured while no journal, backup or target has been written. The owner must
    ///     either publish it via <see cref="PublishAsync" /> or dispose it; disposing removes the
    ///     staged temps and any empty directories staging created, so a failed or cancelled run
    ///     leaves no orphan temp or unversioned destination directory behind while a successfully
    ///     published target keeps its (non-empty) directory.
    /// </summary>
    internal sealed class StagedWrite : IDisposable
    {
        private bool _disposed;

        internal required ChapterMergePlan Plan { get; init; }
        internal required ILogger Logger { get; init; }
        internal required IReadOnlyList<string> CreatedDirectories { get; set; }
        internal required bool ExistingMergedTarget { get; init; }
        internal required string TargetFullPath { get; init; }
        internal required string? UpscaledTargetFullPath { get; init; }
        internal required bool TargetEntryExists { get; init; }
        internal required string? TargetPreHash { get; init; }
        internal required string TargetPostHash { get; init; }
        internal required string? UpscaledPostHash { get; init; }
        internal required bool BuildUpscaled { get; init; }
        internal required bool ClearUpscaled { get; init; }
        internal required bool UpscaledTargetPreExisted { get; init; }
        internal required UpscaledTargetSnapshot? UpscaledTargetSnapshot { get; init; }
        internal required string StagingTempPath { get; init; }
        internal required string? UpscaledStagingTempPath { get; init; }
        internal required string? BackupPath { get; init; }
        internal required string? UpscaledBackupPath { get; init; }
        internal required string JournalPath { get; init; }
        internal required List<OriginalChapterPart> ResultingParts { get; init; }
        internal required List<ChapterMergeJournalConsumedFile> ConsumedFiles { get; init; }
        internal required List<ChapterMergeJournalConsumedFile> ConsumedUpscaledFiles { get; init; }
        internal required List<SourceDescriptor> Descriptors { get; init; }
        internal required ChapterMergeJournalRecord JournalRecord { get; init; }
        internal AtomicFileReplacement? NormalReplacement { get; set; }
        internal AtomicFileReplacement? UpscaledReplacement { get; set; }

        /// <summary>
        ///     Removes the staged temps and any empty directories staging created when the write is
        ///     disposed. The created-directory cleanup only removes empty directories, so a
        ///     successfully published target keeps its directory while a post-publish rollback
        ///     (where journal recovery removed the target) removes the now-empty destination.
        ///     Best-effort: a cleanup failure must not mask the original failure, which
        ///     <see cref="AtomicFileReplacement" /> already guarantees.
        /// </summary>
        /// <summary>
        ///     Adds directories that sibling plans in the same staging batch created, so each
        ///     sibling journal and staged cleanup can remove a shared newly created destination
        ///     directory once the last target, journal and staging temp in it are gone.
        /// </summary>
        internal void MergeCreatedDirectories(IEnumerable<string> sharedDirectories)
        {
            List<string> merged = ChapterMergeStagingDirectories.MergeTrackedDirectories(
                CreatedDirectories.Concat(sharedDirectories)
            );
            if (merged.Count == 0)
            {
                return;
            }

            CreatedDirectories = merged;
            JournalRecord.CreatedDirectories = merged;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            NormalReplacement?.Dispose();
            UpscaledReplacement?.Dispose();
            // Confine cleanup to the journal's configured roots: a recorded entry outside them
            // (or a root/ancestor itself) must never be removed by staged-write disposal.
            ChapterMergeStagingDirectories.TryRemoveCreatedEmptyDirectories(
                CreatedDirectories,
                Logger,
                [JournalRecord.LibraryRoot, JournalRecord.UpscaledLibraryRoot]
            );
        }
    }

    /// <summary>
    ///     Runs the whole journaled write under the caller's held library mutation session: the
    ///     merge is staged under the chapter gate only (this method never acquires a library gate),
    ///     then published under the supplied session. Callers that want the packing to run outside
    ///     the library gate stage and publish in two phases with
    ///     <see cref="StageAsync" /> / <see cref="PublishAsync" />.
    /// </summary>
    public static async Task<ChapterMergeWriteResult> WriteAsync(
        ChapterMergeWriteRequest request,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        CancellationToken cancellationToken,
        IUpscalerJsonHandlingService? upscalerJsonHandlingService = null
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(metadataHandling);
        LibraryMutationSession session = request.Session
            ?? throw new InvalidOperationException(
                "Refusing to merge: no library mutation session was supplied for the journaled write."
            );
        // Invalid additional roots (volume root or a root aliasing the library root) fail before
        // the snapshot guard so the caller is told about the root, not a missing index for it.
        NormalizeAdditionalRoots(request);
        // Fail closed on the caller's snapshot before any staging temp is created; the publish
        // phase validates the same snapshot again under the held gate.
        EnsureFreshWriteIndex(request, session);
        using StagedWrite staged = await StageAsync(
            request,
            metadataHandling,
            logger,
            cancellationToken,
            upscalerJsonHandlingService
        );
        return await PublishAsync(
            request,
            staged,
            session,
            metadataHandling,
            logger,
            cancellationToken
        );
    }

    /// <summary>
    ///     Phase A of the journaled merge: preflight the sources, pack the merged archives into
    ///     private sibling temps, validate them and compute their page/hash facts. Runs under the
    ///     chapter write gate only — no library gate is held and no journal, backup or target is
    ///     written, so the expensive copy/ZIP work no longer holds the library gate. The returned
    ///     <see cref="StagedWrite" /> owns the staged temps and must be disposed when it is not
    ///     published.
    /// </summary>
    internal static async Task<StagedWrite> StageAsync(
        ChapterMergeWriteRequest request,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        CancellationToken cancellationToken,
        IUpscalerJsonHandlingService? upscalerJsonHandlingService = null
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(metadataHandling);
        ChapterMergePlan plan = request.Plan;
        if (
            plan.Action
            is not (
                ChapterMergePlanAction.CreateNewMerge
                or ChapterMergePlanAction.ExtendExistingMerged
                or ChapterMergePlanAction.RebuildExistingMerged
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to execute non-actionable merge plan '{plan.Action}' for base {plan.BaseChapterNumber}."
            );
        }

        if (!ChapterMergeJournal.IsValidOperationId(request.OperationId))
        {
            throw new InvalidOperationException("Merge operation id is missing or invalid.");
        }

        if (!ChapterMergeRootRules.TryNormalizeRoot(request.LibraryRoot, out string libraryRoot))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{request.TargetRelativePath}': the library root '{request.LibraryRoot}' is invalid or is a filesystem/volume root."
            );
        }

        if (
            !PhysicalPathResolver.TryNormalizeFullPath(
                request.TargetFullPath,
                out string targetFullPath
            ) || !ArchiveFileSafety.IsStrictlyUnderDirectory(targetFullPath, libraryRoot)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{request.TargetRelativePath}': the target path is not strictly inside the library root."
            );
        }

        List<string> additionalRoots = NormalizeAdditionalRoots(request);

        bool existingMergedTarget =
            plan.TargetIsExistingMerged
            || plan.Action
                is ChapterMergePlanAction.ExtendExistingMerged
                    or ChapterMergePlanAction.RebuildExistingMerged;
        bool targetEntryExists = PathEntryExists(targetFullPath);
        if (!targetEntryExists && existingMergedTarget)
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetFullPath}': the existing merged target archive is missing."
            );
        }

        if (
            targetEntryExists
            && !existingMergedTarget
            && !(
                plan.TargetIsMemberInput
                && IsTargetAMemberSource(plan, targetFullPath, request.LibraryRoot, additionalRoots)
            )
            && plan.Action == ChapterMergePlanAction.CreateNewMerge
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetFullPath}': the target already exists without a merged chapter row."
            );
        }

        if (PathEntryIsSymlink(targetFullPath))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetFullPath}': the target path is a symbolic link."
            );
        }

        string? upscaledTargetFullPath = null;
        if (
            !string.IsNullOrWhiteSpace(request.UpscaledLibraryRoot)
            && !string.IsNullOrWhiteSpace(request.UpscaledTargetFullPath)
        )
        {
            if (
                !ChapterMergeRootRules.TryNormalizeRoot(
                    request.UpscaledLibraryRoot,
                    out string normalizedUpscaledRoot
                )
                || !PhysicalPathResolver.TryNormalizeFullPath(
                    request.UpscaledTargetFullPath,
                    out string normalizedUpscaledTarget
                )
                || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                    normalizedUpscaledTarget,
                    normalizedUpscaledRoot
                )
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to merge: upscaled target '{request.UpscaledTargetFullPath}' is not strictly inside the upscaled library root."
                );
            }

            upscaledTargetFullPath = normalizedUpscaledTarget;
        }

        if (PathEntryIsSymlink(upscaledTargetFullPath))
        {
            throw new InvalidOperationException(
                $"Refusing to merge: upscaled target '{upscaledTargetFullPath}' is a symbolic link."
            );
        }

        ValidatePublishPathContainment(request, targetFullPath, upscaledTargetFullPath);

        List<SourceDescriptor> descriptors = await PreflightNormalSourcesAsync(
            request,
            plan,
            existingMergedTarget,
            additionalRoots,
            logger,
            cancellationToken
        );

        bool buildsUpscaledPlan =
            plan.UpscalePlan.Action
            is ChapterMergeUpscaledAction.MergeUpscaledParts
                or ChapterMergeUpscaledAction.RebuildUpscaledParts;
        bool buildUpscaled = false;
        bool clearUpscaled = request.ClearUpscaled;
        bool upscaledPreflightRan = false;
        UpscaledTargetSnapshot? upscaledTargetSnapshot = null;
        if (
            buildsUpscaledPlan
            && !clearUpscaled
            && request.RequestUpscaled
            && upscaledTargetFullPath is not null
        )
        {
            UpscaledPreflightResult outcome = await TryPreflightUpscaledAsync(
                request,
                plan,
                descriptors,
                upscaledTargetFullPath,
                existingMergedTarget,
                logger,
                cancellationToken
            );
            upscaledPreflightRan = true;
            buildUpscaled = outcome.BuildUpscaled;
            upscaledTargetSnapshot = outcome.Snapshot;
            if (!buildUpscaled)
            {
                clearUpscaled = true;
            }
        }
        else if (!buildUpscaled)
        {
            clearUpscaled = clearUpscaled || request.ClearUpscaled;
        }

        ValidateNoPublishSourceCollision(
            request,
            plan,
            descriptors,
            targetFullPath,
            upscaledTargetFullPath
        );

        string? targetPreHash = targetEntryExists
            ? await ContentHash.ComputeSha256HexAsync(targetFullPath, cancellationToken)
            : null;
        if (
            !string.IsNullOrWhiteSpace(request.ExpectedTargetPreHash)
            && (
                targetPreHash is null
                || !ContentHash.Matches(request.ExpectedTargetPreHash, targetPreHash)
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetFullPath}': the target archive changed after planning (expected pre-hash {request.ExpectedTargetPreHash}, actual {targetPreHash ?? "<missing>"}). No files were changed."
            );
        }

        // The upscaled target is snapshotted exactly once: every later decision (pre-hash, the
        // journal's pre-existed facts, consumed-file tracking and the post-build verification)
        // compares against this immutable capture instead of re-reading the live filesystem, so a
        // target that appears, disappears or changes after capture is refused instead of being
        // silently overwritten, published over without a backup or consumed.
        if (!upscaledPreflightRan && upscaledTargetFullPath is not null)
        {
            if (buildsUpscaledPlan && !clearUpscaled && HasExpectedUpscaledTarget(request))
            {
                // Planning validated strict facts for this target: keep enforcing them and fold
                // the validated hash into the snapshot.
                UpscaledTargetValidation validation = await ValidateUpscaledTargetAsync(
                    request,
                    upscaledTargetFullPath,
                    cancellationToken
                );
                upscaledTargetSnapshot = validation.PreHash is null
                    ? new UpscaledTargetSnapshot(false, false, null)
                    : new UpscaledTargetSnapshot(true, false, validation.PreHash);
            }
            else
            {
                // Clear, downgrade and plain non-build plans must not require the outdated
                // archive to be valid or unchanged; capture presence, symlink state and hash
                // only, purely as race protection.
                upscaledTargetSnapshot = await CaptureUpscaledTargetSnapshotAsync(
                    upscaledTargetFullPath,
                    cancellationToken
                );
            }
        }

        AfterUpscaledSnapshotHookForTest.Value?.Invoke(request);

        string? upscaledPreHash = upscaledTargetSnapshot?.PreHash;
        bool upscaledTargetPreExisted =
            buildUpscaled
            && upscaledTargetFullPath is not null
            && upscaledTargetSnapshot?.Exists == true;

        List<OriginalChapterPart> resultingParts = BuildResultingParts(plan, descriptors);
        List<ChapterMergeJournalConsumedFile> consumedFiles = await BuildConsumedFilesAsync(
            request,
            plan,
            descriptors,
            targetFullPath,
            additionalRoots,
            cancellationToken
        );
        List<ChapterMergeJournalConsumedFile> consumedUpscaledFiles =
            await BuildConsumedUpscaledFilesAsync(
                request,
                plan,
                descriptors,
                buildUpscaled,
                upscaledTargetFullPath,
                upscaledTargetSnapshot,
                additionalRoots,
                cancellationToken
            );

        string directory = Path.GetDirectoryName(targetFullPath)!;
        string? backupPath = targetEntryExists
            ? Path.Combine(
                directory,
                $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}{Path.GetExtension(targetFullPath)}"
            )
            : null;
        string stagingTempPath = TempSiblingPath.For(targetFullPath, "merge");

        string? upscaledBackupPath = null;
        string? upscaledStagingTempPath = null;
        if (buildUpscaled && upscaledTargetFullPath is not null)
        {
            string upscaledDirectory = Path.GetDirectoryName(upscaledTargetFullPath)!;
            if (upscaledTargetPreExisted)
            {
                upscaledBackupPath = Path.Combine(
                    upscaledDirectory,
                    $"{TempSiblingPath.BackupSafetyPrefix}{Guid.NewGuid():N}{Path.GetExtension(upscaledTargetFullPath)}"
                );
            }

            upscaledStagingTempPath = TempSiblingPath.For(upscaledTargetFullPath, "merge");
        }

        string journalPath = ChapterMergeJournal.GetJournalPath(
            targetFullPath,
            request.OperationId
        );

        // The staging temps are private siblings of the target archives so publishing is a
        // same-directory rename. Creating the target's directory (a series directory) is not a
        // target, backup or journal write; no journal, backup or target is touched here. Any
        // directory created here is tracked so an under-gate refusal, cancellation or failure
        // removes it again instead of leaving an unversioned empty directory behind.
        var createdDirectories = new List<string>();
        string?[] allowedCreatedDirectoryRoots = [request.LibraryRoot, request.UpscaledLibraryRoot];
        AtomicFileReplacement? normalReplacement = null;
        AtomicFileReplacement? upscaledReplacement = null;
        try
        {
            ChapterMergeStagingDirectories.CreateDirectoryTracked(
                directory,
                createdDirectories,
                allowedCreatedDirectoryRoots
            );
            if (!string.IsNullOrWhiteSpace(upscaledTargetFullPath))
            {
                ChapterMergeStagingDirectories.CreateDirectoryTracked(
                    Path.GetDirectoryName(upscaledTargetFullPath)!,
                    createdDirectories,
                    allowedCreatedDirectoryRoots
                );
            }

            normalReplacement = AtomicFileReplacement.BeginWithTempPath(
                targetFullPath,
                stagingTempPath,
                logger
            );
            await BuildNormalArchiveAsync(
                request,
                plan,
                descriptors,
                existingMergedTarget,
                stagingTempPath,
                targetFullPath,
                metadataHandling,
                logger,
                cancellationToken
            );
            ValidateStagedNormal(
                stagingTempPath,
                plan.ExpectedMergedPageNames,
                plan.ExpectedPageCount,
                targetFullPath
            );
            string targetPostHash = await ContentHash.ComputeSha256HexAsync(
                stagingTempPath,
                cancellationToken
            );

            string? upscaledPostHash = null;
            if (
                buildUpscaled
                && upscaledTargetFullPath is not null
                && upscaledStagingTempPath is not null
            )
            {
                upscaledReplacement = AtomicFileReplacement.BeginWithTempPath(
                    upscaledTargetFullPath,
                    upscaledStagingTempPath,
                    logger
                );
                await BuildUpscaledArchiveAsync(
                    request,
                    plan,
                    descriptors,
                    existingMergedTarget,
                    upscaledTargetFullPath,
                    upscaledStagingTempPath,
                    metadataHandling,
                    logger,
                    cancellationToken,
                    upscalerJsonHandlingService
                );
                ValidateStagedUpscaled(
                    upscaledStagingTempPath,
                    plan.ExpectedPageCount,
                    upscaledTargetFullPath
                );
                upscaledPostHash = await ContentHash.ComputeSha256HexAsync(
                    upscaledStagingTempPath,
                    cancellationToken
                );
            }

            // Verify the live targets still match the facts staging read: a target or upscaled
            // target that appeared, disappeared, changed or became a symbolic link during staging
            // is refused here, before the publish phase can write a journal, backup or target.
            await VerifyTargetArchivesUnchangedAsync(
                targetFullPath,
                targetEntryExists,
                targetPreHash,
                upscaledTargetFullPath,
                upscaledTargetSnapshot,
                cancellationToken
            );

            AfterStagingHookForTest.Value?.Invoke(request);

            ChapterMergeJournalUpscaledFiles? upscaledJournal =
                buildUpscaled && upscaledTargetFullPath is not null
                    ? new ChapterMergeJournalUpscaledFiles
                    {
                        TargetPreExisted = upscaledTargetPreExisted,
                        TargetFullPath = upscaledTargetFullPath,
                        BackupPath = upscaledBackupPath,
                        StagingTempPath = upscaledStagingTempPath,
                        TargetPreHash = upscaledPreHash,
                        TargetPostHash = upscaledPostHash,
                        ConsumedFiles = consumedUpscaledFiles.ToList(),
                    }
                : consumedUpscaledFiles.Count > 0
                    ? new ChapterMergeJournalUpscaledFiles
                    {
                        TargetPreExisted = false,
                        TargetFullPath = null,
                        BackupPath = null,
                        StagingTempPath = null,
                        TargetPreHash = null,
                        ConsumedFiles = consumedUpscaledFiles.ToList(),
                    }
                : null;

            var record = new ChapterMergeJournalRecord
            {
                SchemaVersion = ChapterMergeJournal.CurrentSchemaVersion,
                OperationId = request.OperationId,
                Kind = ChapterMergeJournalKind.Merge,
                LibraryId = request.LibraryId,
                MangaId = request.MangaId,
                TargetChapterId = plan.TargetChapterId ?? request.TargetChapterId,
                LibraryRoot = request.LibraryRoot,
                AdditionalRoots = additionalRoots.Count > 0 ? additionalRoots.ToList() : null,
                UpscaledLibraryRoot = request.UpscaledLibraryRoot,
                TargetFullPath = targetFullPath,
                TargetRelativePath = request.TargetRelativePath,
                TargetPreExisted = targetEntryExists,
                BackupPath = backupPath,
                StagingTempPath = stagingTempPath,
                TargetPreHash = targetPreHash,
                TargetPostHash = targetPostHash,
                ExpectedPageCount = plan.ExpectedPageCount,
                ExpectedPageNames = plan.ExpectedMergedPageNames.ToList(),
                ResultingOriginalParts = resultingParts.ToList(),
                ConsumedFiles = consumedFiles.ToList(),
                Upscaled = upscaledJournal,
                CreatedDirectories =
                    createdDirectories.Count > 0 ? createdDirectories.ToList() : null,
                Phase = ChapterMergeJournalPhase.Prepared,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            };

            return new StagedWrite
            {
                Plan = plan,
                Logger = logger,
                CreatedDirectories = createdDirectories,
                ExistingMergedTarget = existingMergedTarget,
                TargetFullPath = targetFullPath,
                UpscaledTargetFullPath = upscaledTargetFullPath,
                TargetEntryExists = targetEntryExists,
                TargetPreHash = targetPreHash,
                TargetPostHash = targetPostHash,
                UpscaledPostHash = upscaledPostHash,
                BuildUpscaled = buildUpscaled,
                ClearUpscaled = clearUpscaled,
                UpscaledTargetPreExisted = upscaledTargetPreExisted,
                UpscaledTargetSnapshot = upscaledTargetSnapshot,
                StagingTempPath = stagingTempPath,
                UpscaledStagingTempPath = upscaledStagingTempPath,
                BackupPath = backupPath,
                UpscaledBackupPath = upscaledBackupPath,
                JournalPath = journalPath,
                ResultingParts = resultingParts,
                ConsumedFiles = consumedFiles,
                ConsumedUpscaledFiles = consumedUpscaledFiles,
                Descriptors = descriptors,
                JournalRecord = record,
                NormalReplacement = normalReplacement,
                UpscaledReplacement = upscaledReplacement,
            };
        }
        catch
        {
            normalReplacement?.Dispose();
            upscaledReplacement?.Dispose();
            ChapterMergeStagingDirectories.TryRemoveCreatedEmptyDirectories(
                createdDirectories,
                logger,
                allowedCreatedDirectoryRoots
            );
            throw;
        }
    }

    /// <summary>
    ///     Phase B of the journaled merge, run under the held library mutation session (and the
    ///     caller's chapter gate and permit): revalidate the protected-original snapshot, target
    ///     and upscaled-target facts and every source archive against what staging read, mark the
    ///     mutation, write the prepared journal, back up the existing targets, publish the staged
    ///     archives, post-verify and advance the journal phases. Nothing is journaled, backed up
    ///     or published unless the under-gate validation passes; any later failure rolls the
    ///     journal back and disposes the unpublished staged temps.
    /// </summary>
    internal static async Task<ChapterMergeWriteResult> PublishAsync(
        ChapterMergeWriteRequest request,
        StagedWrite staged,
        LibraryMutationSession session,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(staged);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(metadataHandling);
        ChapterMergePlan plan = request.Plan;
        string targetFullPath = staged.TargetFullPath;
        string? upscaledTargetFullPath = staged.UpscaledTargetFullPath;
        bool buildUpscaled = staged.BuildUpscaled;
        bool targetEntryExists = staged.TargetEntryExists;
        string? targetPreHash = staged.TargetPreHash;
        string targetPostHash = staged.TargetPostHash;
        string? upscaledPostHash = staged.UpscaledPostHash;
        bool upscaledTargetPreExisted = staged.UpscaledTargetPreExisted;
        UpscaledTargetSnapshot? upscaledTargetSnapshot = staged.UpscaledTargetSnapshot;
        string stagingTempPath = staged.StagingTempPath;
        string? upscaledStagingTempPath = staged.UpscaledStagingTempPath;
        string? backupPath = staged.BackupPath;
        string? upscaledBackupPath = staged.UpscaledBackupPath;
        string journalPath = staged.JournalPath;

        // Under-gate validation before any journal, backup or target write.
        OriginalArchiveIndex freshOriginals = EnsureFreshWriteIndex(request, session);
        ValidatePublishPathsAgainstProtectedOriginals(
            request,
            plan,
            freshOriginals,
            targetFullPath,
            upscaledTargetFullPath,
            logger
        );
        await VerifyTargetArchivesUnchangedAsync(
            targetFullPath,
            targetEntryExists,
            targetPreHash,
            upscaledTargetFullPath,
            upscaledTargetSnapshot,
            cancellationToken
        );
        BeforeFinalSourceRecheckHookForTest.Value?.Invoke(request);
        await VerifyBuildSourcesUnchangedAsync(
            staged.Descriptors,
            buildUpscaled,
            cancellationToken
        );
        await VerifyStagedWriteArchivesAsync(
            plan,
            staged,
            targetPostHash,
            upscaledPostHash,
            cancellationToken
        );

        session.MarkMutationStarting();
        await ChapterMergeJournal.WriteAsync(journalPath, staged.JournalRecord, cancellationToken);
        bool journalCreated = true;
        bool publishPhaseStarted = false;
        try
        {
            AfterJournaledSourcePreflightHookForTest.Value?.Invoke(request);
            // Revalidate after the hook: nothing between the journal write and the backup/publish
            // may change a staged input (a swapped input would publish stale staged bytes).
            await VerifyTargetArchivesUnchangedAsync(
                targetFullPath,
                targetEntryExists,
                targetPreHash,
                upscaledTargetFullPath,
                upscaledTargetSnapshot,
                cancellationToken
            );
            await VerifyBuildSourcesUnchangedAsync(
                staged.Descriptors,
                buildUpscaled,
                cancellationToken
            );
            await VerifyStagedWriteArchivesAsync(
                plan,
                staged,
                targetPostHash,
                upscaledPostHash,
                cancellationToken
            );

            publishPhaseStarted = true;
            if (targetEntryExists)
            {
                MoveFileToBackup(
                    request.FileSystem,
                    targetFullPath,
                    backupPath!,
                    cancellationToken
                );
            }
            else if (PathEntryExists(targetFullPath))
            {
                throw new InvalidOperationException(
                    $"Refusing to publish '{targetFullPath}': an unexpected destination appeared before publish."
                );
            }

            if (buildUpscaled && upscaledTargetFullPath is not null)
            {
                if (upscaledTargetPreExisted && upscaledBackupPath is not null)
                {
                    MoveFileToBackup(
                        request.FileSystem,
                        upscaledTargetFullPath,
                        upscaledBackupPath,
                        cancellationToken
                    );
                }
                else if (PathEntryExists(upscaledTargetFullPath))
                {
                    throw new InvalidOperationException(
                        $"Refusing to publish upscaled target '{upscaledTargetFullPath}': an unexpected destination appeared before publish."
                    );
                }
            }

            await ChapterMergeJournal.UpdatePhaseAsync(
                journalPath,
                ChapterMergeJournalPhase.TargetBackedUp,
                cancellationToken: cancellationToken
            );

            CommitExclusive(staged.NormalReplacement, request.FileSystem);
            staged.NormalReplacement = null;
            AfterTargetCommitHookForTest.Value?.Invoke(request);
            VerifyPublishedArchive(
                targetFullPath,
                targetPostHash,
                plan.ExpectedMergedPageNames,
                plan.ExpectedPageCount,
                stagingTempPath,
                "target"
            );

            if (
                buildUpscaled
                && upscaledTargetFullPath is not null
                && upscaledStagingTempPath is not null
            )
            {
                CommitExclusive(staged.UpscaledReplacement, request.FileSystem);
                staged.UpscaledReplacement = null;
                VerifyPublishedArchive(
                    upscaledTargetFullPath,
                    upscaledPostHash,
                    expectedPageNames: null,
                    plan.ExpectedPageCount,
                    upscaledStagingTempPath,
                    "upscaled target"
                );
            }

            await ChapterMergeJournal.UpdatePhaseAsync(
                journalPath,
                ChapterMergeJournalPhase.Published,
                cancellationToken: cancellationToken
            );

            List<OriginalChapterPart> resultingParts = staged.ResultingParts;
            List<ChapterMergeJournalConsumedFile> consumedFiles = staged.ConsumedFiles;
            List<ChapterMergeJournalConsumedFile> consumedUpscaledFiles =
                staged.ConsumedUpscaledFiles;
            return new ChapterMergeWriteResult
            {
                Plan = plan,
                OperationId = request.OperationId,
                JournalPath = journalPath,
                TargetFullPath = targetFullPath,
                TargetRelativePath = request.TargetRelativePath,
                TargetFileName = request.TargetFileName,
                TargetChapterId = plan.TargetChapterId ?? request.TargetChapterId,
                TargetPreExisted = targetEntryExists,
                BackupPath = targetEntryExists ? backupPath : null,
                StagingTempPath = stagingTempPath,
                TargetPostHash = targetPostHash,
                UpscaledWritten = buildUpscaled,
                UpscaledCleared = staged.ClearUpscaled && !buildUpscaled,
                UpscaledTargetFullPath = upscaledTargetFullPath,
                UpscaledBackupPath = upscaledBackupPath,
                UpscaledTargetPostHash = upscaledPostHash,
                UpscaledProfileId = buildUpscaled ? request.UpscaledProfileId : null,
                ResultingOriginalParts = resultingParts,
                ConsumedFiles = consumedFiles,
                ConsumedUpscaledFiles = consumedUpscaledFiles,
                TargetMetadata = request.TargetMetadata,
            };
        }
        catch (Exception ex)
        {
            staged.Dispose();
            if (journalCreated)
            {
                // Rollback must not be skipped just because the caller cancelled: the files were
                // already mutated (backup/staging/published target), so clean them up with a
                // non-cancelled token instead of throwing at the recovery entry.
                OriginalArchiveIndex sessionIndex = session.Index;
                int? rollbackTargetChapterId = plan.TargetChapterId ?? request.TargetChapterId;
                bool rollbackTargetIsExistingMerged =
                    plan.TargetIsExistingMerged
                    || plan.Action
                        is ChapterMergePlanAction.ExtendExistingMerged
                            or ChapterMergePlanAction.RebuildExistingMerged;
                IReadOnlyList<OriginalChapterPart>? rollbackMergedOriginalParts = null;
                if (rollbackTargetIsExistingMerged)
                {
                    List<OriginalChapterPart> existingParts = plan
                        .Members.Where(member =>
                            member.IsExistingMergedMember && member.ExistingOriginalPart is not null
                        )
                        .Select(member => member.ExistingOriginalPart!)
                        .ToList();
                    rollbackMergedOriginalParts =
                        existingParts.Count > 0
                            ? existingParts
                            : plan.ResultingOriginalParts.ToList();
                }
                // The rollback guard trusts only facts built from the in-memory plan/request here;
                // recovery from a journal on disk still reloads persisted rows and never sees this
                // context. In particular a first base-in-place merge has no MergedChapterInfo yet,
                // so its target row has HasTargetEvidence=false and is proven by the recorded
                // pre-hash plus its persisted member rows, exactly as offline recovery does.
                var rollbackRows = new List<ChapterMergeTargetRowIdentity>();
                if (rollbackTargetChapterId is int targetRowChapterId)
                {
                    rollbackRows.Add(
                        new ChapterMergeTargetRowIdentity(
                            targetRowChapterId,
                            request.MangaId ?? 0,
                            request.LibraryId ?? 0,
                            request.TargetRelativePath,
                            rollbackTargetIsExistingMerged,
                            request.TargetFileName,
                            rollbackMergedOriginalParts
                        )
                    );
                }

                foreach (ChapterMergePlannedMember member in plan.Members)
                {
                    if (
                        member.IsExistingMergedMember
                        || member.ChapterId is not int memberChapterId
                        || memberChapterId <= 0
                        || string.IsNullOrWhiteSpace(member.RelativePath)
                        || string.IsNullOrWhiteSpace(member.FileName)
                        || rollbackRows.Any(row => row.ChapterId == memberChapterId)
                    )
                    {
                        continue;
                    }

                    rollbackRows.Add(
                        new ChapterMergeTargetRowIdentity(
                            memberChapterId,
                            request.MangaId ?? 0,
                            request.LibraryId ?? 0,
                            member.RelativePath,
                            HasTargetEvidence: false,
                            member.FileName
                        )
                    );
                }

                var rollbackContext = new ChapterMergeInProcessRollbackContext(rollbackRows);
                var rollbackGuard = new ChapterMergeRecoveryMutationGuard(
                    (requiredRoots, _) =>
                    {
                        // Re-stamp the session index with the required roots' mutation versions
                        // while sharing its entry storage instead of rebuilding every entry. A
                        // stale or incomplete session index is handed back unchanged, and a null
                        // refresh (empty roots or a concurrent invalidation) keeps the full
                        // rebuild below, exactly as before.
                        OriginalArchiveIndex snapshot =
                            sessionIndex.IsComplete && !sessionIndex.IsStale
                                ? sessionIndex.RefreshMutationVersionBaseline(requiredRoots)
                                    ?? OriginalArchiveIndex.FromEntries(
                                        sessionIndex.Entries,
                                        isComplete: true,
                                        failureReason: null,
                                        libraryRoots: requiredRoots
                                    )
                                : sessionIndex;
                        return Task.FromResult(snapshot);
                    },
                    session.Batch,
                    logger,
                    allowedLibraryRoots: [request.LibraryRoot],
                    allowedAdditionalRoots: request.AdditionalSourceRoots,
                    // The journal's upscaled library root is the library's own upscaled path, never a
                    // session root: ingest merges also hold the configured ingest roots in the session,
                    // and declaring them upscaled would reject the journal's own additional roots.
                    allowedUpscaledRoots: string.IsNullOrWhiteSpace(request.UpscaledLibraryRoot)
                        ? []
                        : [request.UpscaledLibraryRoot],
                    inProcessRollback: rollbackContext
                );
                ChapterMergeRecoveryResult recovery =
                    await ChapterMergeJournalRecovery.RecoverAsync(
                        journalPath,
                        (_, _) => Task.FromResult(ChapterMergeDbCommitState.NotCommitted),
                        session.Batch,
                        logger,
                        CancellationToken.None,
                        mutationGuard: rollbackGuard
                    );
                if (recovery.Outcome == ChapterMergeRecoveryOutcome.NeedsAttention)
                {
                    logger.LogError(
                        ex,
                        "Merge rollback for journal {JournalPath} needs attention: {Reason}",
                        journalPath,
                        recovery.Reason
                    );

                    if (!publishPhaseStarted && File.Exists(journalPath))
                    {
                        // This process has not started moving or publishing the target (only the
                        // journal and staging temp were created). If an external target swap made
                        // the generic rollback leave the journal for attention, removing the
                        // journal and staging temp is still safe: no target, backup or database
                        // state was changed. Anything after this point keeps the journal.
                        try
                        {
                            ChapterMergeJournal.Delete(journalPath);
                            // The journal lived inside the staging-created target directory; once
                            // it is gone that directory (and any created ancestor) may be empty.
                            ChapterMergeJournalRecovery.CleanupRecordedCreatedEmptyDirectories(
                                staged.JournalRecord,
                                logger
                            );
                        }
                        catch (Exception deleteEx)
                        {
                            logger.LogWarning(
                                deleteEx,
                                "Could not remove pre-publish merge journal {JournalPath} after rollback needed attention.",
                                journalPath
                            );
                        }
                    }
                }
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            if (ex is InvalidOperationException)
            {
                throw;
            }

            throw new InvalidOperationException(
                $"Failed to publish merged chapter '{targetFullPath}': {ex.Message}",
                ex
            );
        }
    }

    private static async Task VerifyTargetArchivesUnchangedAsync(
        string targetFullPath,
        bool targetEntryExists,
        string? targetPreHash,
        string? upscaledTargetFullPath,
        UpscaledTargetSnapshot? upscaledTargetSnapshot,
        CancellationToken cancellationToken
    )
    {
        await VerifyTargetArchiveAfterBuildAsync(
            targetFullPath,
            targetEntryExists,
            targetPreHash,
            upscaled: false,
            cancellationToken
        );
        if (upscaledTargetFullPath is not null && upscaledTargetSnapshot is not null)
        {
            // Build, downgrade and clear plans all leave the live upscaled target untouched
            // until publish, so the live entry must still match the immutable snapshot; a
            // mismatch means the target appeared, disappeared, changed or became a symbolic
            // link after capture and the merge must refuse before UpdatePhase/backup/publish.
            await VerifyTargetArchiveAfterBuildAsync(
                upscaledTargetFullPath,
                upscaledTargetSnapshot.Exists,
                upscaledTargetSnapshot.PreHash,
                upscaled: true,
                cancellationToken
            );
        }
    }

    private static OriginalArchiveIndex EnsureFreshWriteIndex(
        ChapterMergeWriteRequest request,
        LibraryMutationSession session
    )
    {
        ArgumentNullException.ThrowIfNull(session);
        OriginalArchiveIndex? index = session.Index;
        var requiredRoots = new List<string?>();
        foreach (string? root in session.LibraryRoots)
        {
            requiredRoots.Add(root);
        }

        requiredRoots.Add(request.LibraryRoot);
        requiredRoots.Add(request.UpscaledLibraryRoot);
        if (request.AdditionalSourceRoots is not null)
        {
            requiredRoots.AddRange(request.AdditionalSourceRoots);
        }

        if (
            !LibraryMutationValidation.TryValidateVersionedSnapshot(
                index,
                requiredRoots,
                session.Batch,
                out string? reason
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{request.TargetFullPath}': no complete fresh original archive index is available under the held library mutation gate ({reason ?? "index missing"}). No files were changed."
            );
        }

        foreach (string? root in requiredRoots)
        {
            if (!string.IsNullOrWhiteSpace(root) && !session.CoversRoot(root))
            {
                throw new InvalidOperationException(
                    $"Refusing to merge '{request.TargetFullPath}': the held library mutation gate does not cover root '{root}'. No files were changed."
                );
            }
        }

        return index!;
    }

    /// <summary>
    ///     Path-only half of the publish-path validation (containment and target distinctness):
    ///     needs no protected-original index, so the staging phase runs it before any temp is
    ///     written.
    /// </summary>
    private static void ValidatePublishPathContainment(
        ChapterMergeWriteRequest request,
        string targetFullPath,
        string? upscaledTargetFullPath
    )
    {
        ValidateContainedWithoutDirectoryAlias(
            targetFullPath,
            request.LibraryRoot,
            request.TargetFullPath,
            "target"
        );
        if (upscaledTargetFullPath is not null)
        {
            ValidateContainedWithoutDirectoryAlias(
                upscaledTargetFullPath,
                request.UpscaledLibraryRoot!,
                request.UpscaledTargetFullPath!,
                "upscaled target"
            );

            if (
                ArchiveFileSafety.ClassifyPathIdentity(targetFullPath, upscaledTargetFullPath)
                != PathIdentity.Different
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to merge '{targetFullPath}': the target and upscaled target '{upscaledTargetFullPath}' could not be proven distinct (symbolic link or directory alias). No files were changed."
                );
            }
        }
    }

    private static void ValidatePublishPathsAgainstProtectedOriginals(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        OriginalArchiveIndex protectedOriginals,
        string targetFullPath,
        string? upscaledTargetFullPath,
        ILogger logger
    )
    {
        ValidatePublishPathContainment(request, targetFullPath, upscaledTargetFullPath);

        int? targetChapterId = plan.TargetChapterId ?? request.TargetChapterId;
        var ownerChapterIds = new HashSet<int>();
        if (targetChapterId is int targetId && targetId > 0)
        {
            ownerChapterIds.Add(targetId);
        }

        if (plan.TargetIsMemberInput)
        {
            foreach (
                ChapterMergePlannedMember member in plan.Members.Where(member =>
                    !member.IsExistingMergedMember && member.ChapterId is int id && id > 0
                )
            )
            {
                if (TargetMatchesMemberSource(request, member, targetFullPath))
                {
                    ownerChapterIds.Add(member.ChapterId!.Value);
                }
            }
        }

        ArchiveDecision targetDecision = EvaluateOwnOrDistinct(
            protectedOriginals,
            targetFullPath,
            ownerChapterIds,
            logger
        );
        if (targetDecision.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetFullPath}': it aliases or is another chapter's protected original ({targetDecision.Reason}). No files were changed."
            );
        }

        if (upscaledTargetFullPath is not null)
        {
            ArchiveDecision upscaledDecision = protectedOriginals.Evaluate(
                upscaledTargetFullPath,
                ownerChapterId: 0,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (upscaledDecision.Action != ArchiveMutationDecision.Proceed)
            {
                throw new InvalidOperationException(
                    $"Refusing to merge '{targetFullPath}': upscaled target '{upscaledTargetFullPath}' aliases or is a protected original ({upscaledDecision.Reason}). No files were changed."
                );
            }
        }
    }

    private static void ValidateContainedWithoutDirectoryAlias(
        string path,
        string root,
        string reportedPath,
        string label
    )
    {
        if (
            !PhysicalPathResolver.TryNormalizeFullPath(path, out string normalizedPath)
            || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
            || !ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalizedPath, normalizedRoot)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{reportedPath}': the {label} path is not strictly inside the library root '{root}' in both its normalized lexical and symlink-resolved physical paths. No files were changed."
            );
        }

        string relative = Path.GetRelativePath(normalizedRoot, normalizedPath);
        if (
            string.IsNullOrWhiteSpace(relative)
            || relative == "."
            || Path.IsPathRooted(relative)
            || relative.StartsWith("..", StringComparison.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{reportedPath}': the {label} path is not strictly inside the library root '{root}'. No files were changed."
            );
        }

        // A symlinked series directory whose physical target is still strictly inside the same
        // library root is allowed here: the protected-original ownership check that follows refuses
        // it when the resolved target aliases another chapter's archive (for example a series
        // directory symlinked to another series). A symlink that escapes the root was already
        // refused by the both-ways containment check above.
    }

    private static ArchiveDecision EvaluateOwnOrDistinct(
        OriginalArchiveIndex protectedOriginals,
        string candidatePath,
        IReadOnlyCollection<int> ownerChapterIds,
        ILogger logger
    )
    {
        string? ownershipRefusal = null;
        foreach (int ownerChapterId in ownerChapterIds)
        {
            ArchiveDecision own = protectedOriginals.Evaluate(
                candidatePath,
                ownerChapterId,
                operationTargetsOwnOriginal: true,
                logger
            );
            if (own.Action == ArchiveMutationDecision.Proceed)
            {
                return own;
            }

            ownershipRefusal ??= own.Reason;
        }

        ArchiveDecision distinct = protectedOriginals.Evaluate(
            candidatePath,
            ownerChapterId: 0,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (distinct.Action == ArchiveMutationDecision.Proceed)
        {
            return distinct;
        }

        return new ArchiveDecision(
            ArchiveMutationDecision.Refuse,
            ownershipRefusal is null ? distinct.Reason : $"{ownershipRefusal}; {distinct.Reason}"
        );
    }

    private static bool TargetMatchesMemberSource(
        ChapterMergeWriteRequest request,
        ChapterMergePlannedMember member,
        string targetFullPath
    )
    {
        string? sourcePath = member.SourceFullPath;
        if (
            string.IsNullOrWhiteSpace(sourcePath)
            && !member.IsIngestCandidate
            && !string.IsNullOrWhiteSpace(member.RelativePath)
            && ChapterArchivePath.TryResolveForMutation(
                request.LibraryRoot,
                member.RelativePath,
                out string resolved,
                out _
            )
        )
        {
            sourcePath = resolved;
        }

        return !string.IsNullOrWhiteSpace(sourcePath)
            && ArchiveFileSafety.ClassifyPathIdentity(targetFullPath, sourcePath)
                == PathIdentity.Same;
    }

    private static void ValidateNoPublishSourceCollision(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        string targetFullPath,
        string? upscaledTargetFullPath
    )
    {
        int? targetChapterId = plan.TargetChapterId ?? request.TargetChapterId;
        var inputs =
            new List<(
                string Path,
                string Label,
                bool AllowInPlaceTarget,
                bool AllowInPlaceUpscaledTarget
            )>();

        foreach (SourceDescriptor descriptor in descriptors)
        {
            if (descriptor.IsExistingMergedMember)
            {
                continue;
            }

            bool allowInPlace =
                plan.TargetIsMemberInput
                && targetChapterId is int ownerId
                && descriptor.Member.ChapterId == ownerId
                && descriptor.Member.ChapterId is not null;
            if (!string.IsNullOrWhiteSpace(descriptor.SourceFullPath))
            {
                inputs.Add(
                    (
                        descriptor.SourceFullPath!,
                        $"member source '{descriptor.Member.FileName}'",
                        allowInPlace,
                        false
                    )
                );
            }

            if (!string.IsNullOrWhiteSpace(descriptor.UpscaledSourceFullPath))
            {
                inputs.Add(
                    (
                        descriptor.UpscaledSourceFullPath!,
                        $"upscaled member source '{descriptor.Member.FileName}'",
                        false,
                        allowInPlace
                    )
                );
            }
        }

        if (!string.IsNullOrWhiteSpace(plan.TargetRowSourceFullPath))
        {
            inputs.Add(
                (
                    plan.TargetRowSourceFullPath!,
                    "target-row source",
                    targetChapterId is not null
                        && plan.TargetChapterId is int planTargetId
                        && planTargetId == targetChapterId,
                    false
                )
            );
        }

        foreach (ChapterMergeConsumedFileCandidate candidate in request.AdditionalConsumedFiles)
        {
            if (string.IsNullOrWhiteSpace(candidate.FullPath))
            {
                continue;
            }

            inputs.Add(
                (
                    candidate.FullPath,
                    $"consumed source '{candidate.FullPath}'",
                    targetChapterId is int ownerId
                        && candidate.ChapterId == ownerId
                        && plan.TargetIsMemberInput,
                    false
                )
            );
        }

        foreach (
            ChapterMergeConsumedFileCandidate candidate in request.AdditionalConsumedUpscaledFiles
        )
        {
            if (string.IsNullOrWhiteSpace(candidate.FullPath))
            {
                continue;
            }

            inputs.Add(
                (
                    candidate.FullPath,
                    $"consumed upscaled source '{candidate.FullPath}'",
                    false,
                    false
                )
            );
        }

        foreach (
            (
                string inputPath,
                string label,
                bool allowInPlaceTarget,
                bool allowInPlaceUpscaledTarget
            ) in inputs
        )
        {
            PathIdentity targetIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                targetFullPath,
                inputPath
            );
            if (
                targetIdentity != PathIdentity.Different
                && !(allowInPlaceTarget && targetIdentity == PathIdentity.Same)
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to merge '{targetFullPath}': the target collides with the {label} '{inputPath}' ({targetIdentity}; symbolic link or directory alias). No files were changed."
                );
            }

            if (upscaledTargetFullPath is not null)
            {
                PathIdentity upscaledIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                    upscaledTargetFullPath,
                    inputPath
                );
                if (
                    upscaledIdentity != PathIdentity.Different
                    && !(allowInPlaceUpscaledTarget && upscaledIdentity == PathIdentity.Same)
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{targetFullPath}': the upscaled target '{upscaledTargetFullPath}' collides with the {label} '{inputPath}' ({upscaledIdentity}; symbolic link or directory alias). No files were changed."
                    );
                }
            }
        }
    }

    private static async Task<List<SourceDescriptor>> PreflightNormalSourcesAsync(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        bool existingMergedTarget,
        IReadOnlyCollection<string> additionalRoots,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (plan.ResultingOriginalParts.Count != plan.Members.Count)
        {
            throw new InvalidOperationException(
                $"Merge plan for base {plan.BaseChapterNumber} has inconsistent member/part counts."
            );
        }

        bool targetExists = PathEntryExists(request.TargetFullPath);
        bool hasExpectedTarget =
            !string.IsNullOrWhiteSpace(request.ExpectedTargetPreHash)
            || request.ExpectedTargetPageCount is int
            || request.ExpectedTargetPageNames is { Count: > 0 };
        if (hasExpectedTarget && !targetExists)
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{request.TargetFullPath}': the target archive validated during planning is missing."
            );
        }

        List<string>? existingArchivePages = null;
        if (existingMergedTarget)
        {
            if (!targetExists)
            {
                throw new InvalidOperationException(
                    $"Merge source archive '{request.TargetFullPath}' is missing."
                );
            }

            existingArchivePages = ReadImagePageNames(request.TargetFullPath);
            if (existingArchivePages.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Existing merged archive '{request.TargetFullPath}' has no image pages."
                );
            }

            if (plan.Members.Any(member => member.IsExistingMergedMember))
            {
                int recordedCoverage = plan
                    .Members.Where(member => member.IsExistingMergedMember)
                    .Select(member => member.ExistingOriginalPart)
                    .Where(part => part is not null)
                    .Select(part => part!.EndPageIndex + 1)
                    .DefaultIfEmpty(0)
                    .Max();
                if (recordedCoverage != existingArchivePages.Count)
                {
                    throw new InvalidOperationException(
                        $"Existing merged archive '{request.TargetFullPath}' has {existingArchivePages.Count} image pages but the recorded part ranges cover {recordedCoverage}."
                    );
                }
            }
        }

        if (hasExpectedTarget && targetExists)
        {
            existingArchivePages ??= ReadImagePageNames(request.TargetFullPath);
            ValidatePageExpectations(
                existingArchivePages,
                request.ExpectedTargetPageCount,
                request.ExpectedTargetPageNames,
                request.TargetFullPath,
                "target archive"
            );
        }

        var descriptors = new List<SourceDescriptor>(plan.Members.Count);
        for (int i = 0; i < plan.Members.Count; i++)
        {
            ChapterMergePlannedMember member = plan.Members[i];
            OriginalChapterPart plannedPart = plan.ResultingOriginalParts[i];
            if (member.IsExistingMergedMember)
            {
                if (!existingMergedTarget)
                {
                    throw new InvalidOperationException(
                        $"Merge plan references existing merged member '{member.FileName}' without an existing merged target."
                    );
                }

                OriginalChapterPart existingPart = member.ExistingOriginalPart
                    ?? throw new InvalidOperationException(
                        $"Existing merged member '{member.FileName}' has no recorded page range."
                    );
                if (
                    existingPart.StartPageIndex < 0
                    || existingPart.EndPageIndex < existingPart.StartPageIndex
                    || existingPart.EndPageIndex >= existingArchivePages!.Count
                )
                {
                    throw new InvalidOperationException(
                        $"Existing merged member '{member.FileName}' has an invalid recorded page range {existingPart.StartPageIndex}..{existingPart.EndPageIndex} for {existingArchivePages!.Count} pages."
                    );
                }

                int count = existingPart.EndPageIndex - existingPart.StartPageIndex + 1;
                int plannedCount = plannedPart.EndPageIndex - plannedPart.StartPageIndex + 1;
                if (count != plannedCount)
                {
                    throw new InvalidOperationException(
                        $"Existing merged member '{member.FileName}' page range does not match its planned range."
                    );
                }

                descriptors.Add(
                    new SourceDescriptor
                    {
                        Member = member,
                        PlannedPart = plannedPart,
                        IsExistingMergedMember = true,
                        ImageCount = existingArchivePages!.Count,
                        OldStart = existingPart.StartPageIndex,
                        OldEnd = existingPart.EndPageIndex,
                        RawComicInfoXml = existingPart.OriginalComicInfoXml,
                        Metadata = existingPart.Metadata,
                    }
                );
                continue;
            }

            (string? resolvedSourcePath, string? error) = ResolveSourcePath(
                request.LibraryRoot,
                member.RelativePath,
                member.SourceFullPath,
                additionalRoots
            );
            if (error is not null || resolvedSourcePath is null)
            {
                throw new InvalidOperationException(
                    $"Merge source '{
                        member.RelativePath ?? member.FileName
                    }' is unavailable: {error ?? "path is missing"}."
                );
            }

            string sourceFullPath = resolvedSourcePath;

            if (!PathEntryExists(sourceFullPath) || PathEntryIsSymlink(sourceFullPath))
            {
                throw new InvalidOperationException(
                    $"Merge source archive '{sourceFullPath}' is missing or is a symbolic link."
                );
            }

            List<string> pages = ReadImagePageNames(sourceFullPath);
            if (pages.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Merge source archive '{sourceFullPath}' has no image pages."
                );
            }

            int expectedCount = plannedPart.EndPageIndex - plannedPart.StartPageIndex + 1;
            if (pages.Count != expectedCount)
            {
                throw new InvalidOperationException(
                    $"Merge source archive '{sourceFullPath}' has {pages.Count} pages but the plan expects {expectedCount}."
                );
            }

            string hash = await ContentHash.ComputeSha256HexAsync(
                sourceFullPath,
                cancellationToken
            );
            ValidateSourceExpectations(member, plannedPart, sourceFullPath, pages, hash);
            (string? rawXml, ExtractedMetadata? metadata) = ReadComicInfo(sourceFullPath);
            descriptors.Add(
                new SourceDescriptor
                {
                    Member = member,
                    PlannedPart = plannedPart,
                    IsExistingMergedMember = false,
                    SourceFullPath = sourceFullPath,
                    ContentHash = hash,
                    SourcePageNames = pages,
                    PreflightValidated = true,
                    ImageCount = pages.Count,
                    RawComicInfoXml = rawXml,
                    Metadata = metadata,
                }
            );
        }

        return descriptors;
    }

    private static void ValidateSourceExpectations(
        ChapterMergePlannedMember member,
        OriginalChapterPart plannedPart,
        string sourceFullPath,
        IReadOnlyList<string> actualPages,
        string actualHash
    )
    {
        var expectedHashes = new List<(string Source, string Hash)>();
        void AddExpectedHash(string source, string? hash)
        {
            if (!string.IsNullOrWhiteSpace(hash))
            {
                expectedHashes.Add((source, hash!));
            }
        }

        AddExpectedHash("plan member facts", member.Facts?.ContentHash);
        AddExpectedHash("plan member", member.ContentHash);
        AddExpectedHash("planned part", plannedPart.ContentHash);
        foreach ((string source, string expectedHash) in expectedHashes)
        {
            if (!ContentHash.Matches(expectedHash, actualHash))
            {
                throw new InvalidOperationException(
                    $"Refusing to merge source archive '{sourceFullPath}': the archive changed after planning ({source} expected hash {expectedHash}, actual {actualHash}). No files were changed."
                );
            }
        }

        if (member.Facts?.PageCount is int factPageCount && factPageCount != actualPages.Count)
        {
            throw new InvalidOperationException(
                $"Refusing to merge source archive '{sourceFullPath}': the archive has {actualPages.Count} pages but the plan facts expect {factPageCount}. No files were changed."
            );
        }

        if (
            member.Facts?.PageNames is { Count: > 0 } factPageNames
            && !factPageNames.SequenceEqual(actualPages, StringComparer.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge source archive '{sourceFullPath}': the archive page names changed after planning (expected [{string.Join(", ", factPageNames)}], actual [{string.Join(", ", actualPages)}]). No files were changed."
            );
        }

        if (
            member.PageNames is { Count: > 0 } memberPageNames
            && !memberPageNames.SequenceEqual(actualPages, StringComparer.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge source archive '{sourceFullPath}': the archive page names changed after planning (expected [{string.Join(", ", memberPageNames)}], actual [{string.Join(", ", actualPages)}]). No files were changed."
            );
        }
    }

    private static void ValidatePageExpectations(
        IReadOnlyList<string> actualPages,
        int? expectedPageCount,
        IReadOnlyList<string>? expectedPageNames,
        string archivePath,
        string label
    )
    {
        if (expectedPageCount is int count && actualPages.Count != count)
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{archivePath}': the {label} has {actualPages.Count} pages but the plan expects {count}. No files were changed."
            );
        }

        if (
            expectedPageNames is { Count: > 0 }
            && !expectedPageNames.SequenceEqual(actualPages, StringComparer.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{archivePath}': the {label} page names changed after planning (expected [{string.Join(", ", expectedPageNames)}], actual [{string.Join(", ", actualPages)}]). No files were changed."
            );
        }
    }

    /// <summary>
    ///     Immutable view of the upscaled target archive captured once at preflight (or, for plans
    ///     that do not run the upscaled preflight, once before the journal and consumed-file build).
    ///     <paramref name="PreHash" /> is only set when the target existed at capture time; for
    ///     build plans it comes from the strict planning validation, for clear/downgrade plans from
    ///     a plain hash read so a corrupt-but-unchanged outdated archive can still be cleared.
    /// </summary>
    internal sealed record UpscaledTargetSnapshot(bool Exists, bool IsSymlink, string? PreHash);

    private sealed record UpscaledPreflightResult(
        bool BuildUpscaled,
        UpscaledTargetSnapshot Snapshot
    );

    private sealed record UpscaledTargetValidation(string? PreHash, List<string>? Pages);

    private static async Task<UpscaledTargetSnapshot> CaptureUpscaledTargetSnapshotAsync(
        string upscaledTargetFullPath,
        CancellationToken cancellationToken
    )
    {
        bool exists = PathEntryExists(upscaledTargetFullPath);
        bool symlink = PathEntryIsSymlink(upscaledTargetFullPath);
        if (!exists || symlink)
        {
            return new UpscaledTargetSnapshot(exists, symlink, null);
        }

        string hash = await ContentHash.ComputeSha256HexAsync(
            upscaledTargetFullPath,
            cancellationToken
        );
        return new UpscaledTargetSnapshot(true, false, hash);
    }

    private static bool HasExpectedUpscaledTarget(ChapterMergeWriteRequest request) =>
        !string.IsNullOrWhiteSpace(request.ExpectedUpscaledTargetPreHash)
        || request.ExpectedUpscaledTargetPageCount is int
        || request.ExpectedUpscaledTargetPageNames is { Count: > 0 };

    private static async Task<UpscaledTargetValidation> ValidateUpscaledTargetAsync(
        ChapterMergeWriteRequest request,
        string upscaledTargetFullPath,
        CancellationToken cancellationToken
    )
    {
        bool hasExpected = HasExpectedUpscaledTarget(request);
        if (!PathEntryExists(upscaledTargetFullPath) || PathEntryIsSymlink(upscaledTargetFullPath))
        {
            if (hasExpected)
            {
                throw new InvalidOperationException(
                    $"Refusing to merge '{upscaledTargetFullPath}': the upscaled target archive validated during planning is missing. No files were changed."
                );
            }

            return new UpscaledTargetValidation(null, null);
        }

        List<string> pages = ReadImagePageNames(upscaledTargetFullPath);
        if (hasExpected)
        {
            ValidatePageExpectations(
                pages,
                request.ExpectedUpscaledTargetPageCount,
                request.ExpectedUpscaledTargetPageNames,
                upscaledTargetFullPath,
                "upscaled target archive"
            );
        }

        string hash = await ContentHash.ComputeSha256HexAsync(
            upscaledTargetFullPath,
            cancellationToken
        );
        if (
            hasExpected
            && !string.IsNullOrWhiteSpace(request.ExpectedUpscaledTargetPreHash)
            && !ContentHash.Matches(request.ExpectedUpscaledTargetPreHash, hash)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{upscaledTargetFullPath}': the upscaled target archive changed after planning (expected pre-hash {request.ExpectedUpscaledTargetPreHash}, actual {hash}). No files were changed."
            );
        }

        return new UpscaledTargetValidation(hash, pages);
    }

    private static ChapterMergeFileFacts? FindExpectedUpscaledSourceFact(
        ChapterMergeWriteRequest request,
        ChapterMergePlannedMember member,
        string upscaledSourceFullPath
    )
    {
        if (request.ExpectedUpscaledSourceFacts is not { Count: > 0 } expectedFacts)
        {
            return null;
        }

        string sourceKey = NormalizeWriterPath(upscaledSourceFullPath);
        string memberRelative = NormalizeWriterRelative(member.RelativePath);
        foreach (ChapterMergeFileFacts fact in expectedFacts)
        {
            if (
                !string.IsNullOrWhiteSpace(fact.FullPath)
                && string.Equals(NormalizeWriterPath(fact.FullPath), sourceKey, PathComparison)
            )
            {
                return fact;
            }

            if (
                memberRelative.Length > 0
                && !string.IsNullOrWhiteSpace(fact.RelativePath)
                && string.Equals(
                    NormalizeWriterRelative(fact.RelativePath),
                    memberRelative,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                return fact;
            }
        }

        return null;
    }

    private static string NormalizeWriterPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized)
                ? normalized
                : Path.GetFullPath(path);
        }
        catch
        {
            return path.Trim();
        }
    }

    private static string NormalizeWriterRelative(string? relativePath) =>
        string.IsNullOrWhiteSpace(relativePath)
            ? string.Empty
            : relativePath.Replace('\\', '/').Trim('/');

    /// <summary>
    ///     Computes every source/target archive path the journaled writer reads, backs up or
    ///     consumes for <paramref name="request" /> so the caller can hold the chapter write gate
    ///     and mutation permit across all merge sources as well as the targets. The role enumeration
    ///     is shared with the planning probe via <see cref="ChapterMergeArchiveRoleResolver" />;
    ///     paths the writer would refuse as unresolved or outside the allowed roots are skipped
    ///     here; the writer still refuses them before any mutation.
    /// </summary>
    internal static IReadOnlyList<string> CollectExclusiveWritePaths(
        ChapterMergeWriteRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        List<string> additionalRoots = NormalizeAdditionalRoots(request);
        IReadOnlyList<ChapterMergeArchiveRolePath> rolePaths =
            ChapterMergeArchiveRoleResolver.ResolveRolePaths(
                request.Plan,
                request.LibraryRoot,
                request.UpscaledLibraryRoot,
                request.AdditionalConsumedFiles,
                request.AdditionalConsumedUpscaledFiles,
                additionalRoots,
                new ChapterMergeArchiveRoleResolverOptions
                {
                    ExplicitTargetFullPath = request.TargetFullPath,
                    ExplicitUpscaledTargetFullPath = request.UpscaledTargetFullPath,
                }
            );

        var paths = new List<string>();
        void AddNormalized(string? path)
        {
            if (
                !string.IsNullOrWhiteSpace(path)
                && PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized)
            )
            {
                paths.Add(normalized);
            }
        }

        foreach (ChapterMergeArchiveRolePath rolePath in rolePaths)
        {
            switch (rolePath.Role)
            {
                case ChapterMergeArchiveRole.AdditionalConsumed:
                    // Gate-side allowlist: skip outside-root candidates; the writer refuses them.
                    if (
                        !string.IsNullOrWhiteSpace(rolePath.FullPath)
                        && PhysicalPathResolver.TryNormalizeFullPath(
                            rolePath.FullPath,
                            out string consumedNormalized
                        )
                        && IsUnderAllowedRoots(
                            consumedNormalized,
                            request.LibraryRoot,
                            additionalRoots
                        )
                    )
                    {
                        paths.Add(consumedNormalized);
                    }

                    break;
                case ChapterMergeArchiveRole.AdditionalConsumedUpscaled:
                    if (
                        !string.IsNullOrWhiteSpace(request.UpscaledLibraryRoot)
                        && !string.IsNullOrWhiteSpace(rolePath.FullPath)
                        && PhysicalPathResolver.TryNormalizeFullPath(
                            rolePath.FullPath,
                            out string upscaledConsumedNormalized
                        )
                        && IsUnderAllowedRoots(
                            upscaledConsumedNormalized,
                            request.UpscaledLibraryRoot,
                            additionalRoots
                        )
                    )
                    {
                        paths.Add(upscaledConsumedNormalized);
                    }

                    break;
                default:
                    // Unresolved member/target-row roles carry no path and are skipped here exactly
                    // as before; the writer still refuses them before any mutation.
                    AddNormalized(rolePath.FullPath);
                    break;
            }
        }

        return paths;
    }

    private static async Task VerifyCopySourceAsync(
        SourceDescriptor descriptor,
        string sourcePath,
        bool upscaled,
        bool validatePages,
        string stage,
        CancellationToken cancellationToken
    )
    {
        string label = upscaled ? "upscaled source archive" : "source archive";
        string? expectedHash = upscaled ? descriptor.UpscaledContentHash : descriptor.ContentHash;
        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{sourcePath}': no verified preflight hash is available for the {label}. No files were changed."
            );
        }

        if (!PathEntryExists(sourcePath) || PathEntryIsSymlink(sourcePath))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{sourcePath}': the {label} changed after planning ({stage}: missing or symbolic link). No files were changed."
            );
        }

        string actualHash = await ContentHash.ComputeSha256HexAsync(sourcePath, cancellationToken);
        if (!ContentHash.Matches(expectedHash, actualHash))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{sourcePath}': the {label} changed after planning ({stage}: expected hash {expectedHash}, actual {actualHash}). No files were changed."
            );
        }

        if (!validatePages)
        {
            return;
        }

        // The strict structural preflight read already validated this exact source, and the hash
        // match above proves the bytes are still identical, so decompressing the same pages again
        // would repeat trusted work. Without the preflight marker (or with a hash mismatch that
        // already threw) the strict revalidation stays the fallback.
        if (
            descriptor.PreflightValidated
            && (upscaled ? descriptor.UpscaledSourcePageNames : descriptor.SourcePageNames)
                is not null
        )
        {
            return;
        }

        List<string> pages = ReadImagePageNames(sourcePath);
        int expectedCount =
            descriptor.PlannedPart.EndPageIndex - descriptor.PlannedPart.StartPageIndex + 1;
        if (pages.Count != expectedCount)
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{sourcePath}': the {label} has {pages.Count} pages but the plan expects {expectedCount} ({stage}). No files were changed."
            );
        }

        IReadOnlyList<string>? expectedPages = upscaled
            ? descriptor.UpscaledSourcePageNames
            : descriptor.SourcePageNames;
        if (
            expectedPages is not null
            && !expectedPages.SequenceEqual(pages, StringComparer.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{sourcePath}': the {label} page names changed after planning ({stage}: expected [{string.Join(", ", expectedPages)}], actual [{string.Join(", ", pages)}]). No files were changed."
            );
        }
    }

    private static async Task VerifyTargetArchiveAfterBuildAsync(
        string targetPath,
        bool expectedExists,
        string? expectedPreHash,
        bool upscaled,
        CancellationToken cancellationToken
    )
    {
        string label = upscaled ? "upscaled target archive" : "target archive";
        bool exists = PathEntryExists(targetPath);
        if (!expectedExists)
        {
            if (exists)
            {
                throw new InvalidOperationException(
                    $"Refusing to merge '{targetPath}': the {label} appeared after planning. No files were changed."
                );
            }

            return;
        }

        if (!exists || PathEntryIsSymlink(targetPath))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetPath}': the {label} is missing or is a symbolic link after planning. No files were changed."
            );
        }

        if (string.IsNullOrWhiteSpace(expectedPreHash))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetPath}': no verified preflight hash is available for the {label}. No files were changed."
            );
        }

        string actualHash = await ContentHash.ComputeSha256HexAsync(targetPath, cancellationToken);
        if (!ContentHash.Matches(expectedPreHash, actualHash))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{targetPath}': the {label} changed after planning (expected pre-hash {expectedPreHash}, actual {actualHash}). No files were changed."
            );
        }
    }

    private static async Task VerifyBuildSourcesUnchangedAsync(
        IEnumerable<SourceDescriptor> descriptors,
        bool buildUpscaled,
        CancellationToken cancellationToken
    )
    {
        foreach (SourceDescriptor descriptor in descriptors)
        {
            if (descriptor.IsExistingMergedMember)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(descriptor.SourceFullPath))
            {
                await VerifyCopySourceAsync(
                    descriptor,
                    descriptor.SourceFullPath!,
                    upscaled: false,
                    validatePages: false,
                    stage: "before publish",
                    cancellationToken
                );
            }

            if (buildUpscaled && !string.IsNullOrWhiteSpace(descriptor.UpscaledSourceFullPath))
            {
                await VerifyCopySourceAsync(
                    descriptor,
                    descriptor.UpscaledSourceFullPath!,
                    upscaled: true,
                    validatePages: false,
                    stage: "before publish",
                    cancellationToken
                );
            }
        }
    }

    private static async Task<UpscaledPreflightResult> TryPreflightUpscaledAsync(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        string upscaledTargetFullPath,
        bool existingMergedTarget,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        string upscaledRoot = request.UpscaledLibraryRoot!;
        bool hasExpectedUpscaledTarget = HasExpectedUpscaledTarget(request);
        bool targetPresent = PathEntryExists(upscaledTargetFullPath);
        bool targetSymlink = PathEntryIsSymlink(upscaledTargetFullPath);
        if (hasExpectedUpscaledTarget && (!targetPresent || targetSymlink))
        {
            throw new InvalidOperationException(
                $"Refusing to merge '{upscaledTargetFullPath}': the upscaled target archive validated during planning is missing. No files were changed."
            );
        }

        string? targetPreHash = null;
        List<string>? existingUpscaledPages = null;
        if (existingMergedTarget && (!targetPresent || targetSymlink))
        {
            logger.LogInformation(
                "Downgrading upscaled merge for base {BaseNumber}: existing upscaled merged archive is missing.",
                plan.BaseChapterNumber
            );
            return new UpscaledPreflightResult(
                BuildUpscaled: false,
                Snapshot: new UpscaledTargetSnapshot(targetPresent, targetSymlink, null)
            );
        }

        if (targetPresent && !targetSymlink)
        {
            if (!hasExpectedUpscaledTarget)
            {
                // Accepting a pre-existing upscaled target without facts validated during
                // planning (for example a base-in-place source exception or a new leftover
                // that appeared after probing) would let an unvalidated archive be published
                // over or used as merged content.
                throw new InvalidOperationException(
                    $"Refusing to merge '{upscaledTargetFullPath}': no validated planning facts are available for the pre-existing upscaled target archive. No files were changed."
                );
            }

            UpscaledTargetValidation validation = await ValidateUpscaledTargetAsync(
                request,
                upscaledTargetFullPath,
                cancellationToken
            );
            targetPreHash = validation.PreHash;
            existingUpscaledPages = validation.Pages;

            if (existingMergedTarget)
            {
                int expectedExistingPages = descriptors
                    .Where(d => d.IsExistingMergedMember)
                    .Sum(d => d.OldEnd - d.OldStart + 1);
                // the existing upscaled archive must cover every existing original part range exactly:
                // extending appends new pages after the existing archive, so extra or missing pages
                // would make the staged result fail validation instead of downgrading to a requeue.
                int requiredExistingPages = descriptors
                    .Where(d => d.IsExistingMergedMember)
                    .Select(d => d.OldEnd + 1)
                    .DefaultIfEmpty(0)
                    .Max();
                if (
                    existingUpscaledPages is null
                    || existingUpscaledPages.Count != expectedExistingPages
                    || requiredExistingPages != expectedExistingPages
                )
                {
                    logger.LogInformation(
                        "Downgrading upscaled merge for base {BaseNumber}: existing upscaled merged archive page count {Actual} does not match recorded existing ranges ({Expected}).",
                        plan.BaseChapterNumber,
                        existingUpscaledPages?.Count ?? 0,
                        expectedExistingPages
                    );
                    return new UpscaledPreflightResult(
                        BuildUpscaled: false,
                        Snapshot: new UpscaledTargetSnapshot(
                            targetPresent,
                            targetSymlink,
                            targetPreHash
                        )
                    );
                }
            }
            else if (
                // A leftover upscaled target without an existing merged row is treated as outdated
                // content; do not overwrite it as a new upscaled merge. The one safe exception is a
                // first base-in-place merge whose pre-existing upscaled target is the base member's own
                // upscaled source: the writer backs it up like the normal target and replaces it, so
                // rollback can restore it.
                !IsUpscaledInPlaceMemberSource(
                    request,
                    plan,
                    descriptors,
                    upscaledRoot,
                    upscaledTargetFullPath
                )
            )
            {
                return new UpscaledPreflightResult(
                    BuildUpscaled: false,
                    Snapshot: new UpscaledTargetSnapshot(
                        targetPresent,
                        targetSymlink,
                        targetPreHash
                    )
                );
            }
        }

        for (int i = 0; i < descriptors.Count; i++)
        {
            SourceDescriptor descriptor = descriptors[i];
            if (descriptor.IsExistingMergedMember)
            {
                continue;
            }

            ChapterMergePlannedMember member = descriptor.Member;
            if (string.IsNullOrWhiteSpace(member.RelativePath))
            {
                return new UpscaledPreflightResult(
                    BuildUpscaled: false,
                    Snapshot: new UpscaledTargetSnapshot(
                        targetPresent,
                        targetSymlink,
                        targetPreHash
                    )
                );
            }

            (string? upscaledSource, string? _) =
                ChapterMergeArchiveRoleResolver.ResolveUpscaledMemberSourcePath(
                    member,
                    upscaledRoot
                );
            if (upscaledSource is null)
            {
                logger.LogInformation(
                    "Downgrading upscaled merge for base {BaseNumber}: upscaled part '{RelativePath}' is missing.",
                    plan.BaseChapterNumber,
                    member.RelativePath
                );
                return new UpscaledPreflightResult(
                    BuildUpscaled: false,
                    Snapshot: new UpscaledTargetSnapshot(
                        targetPresent,
                        targetSymlink,
                        targetPreHash
                    )
                );
            }

            ChapterMergeFileFacts? expectedSourceFact = FindExpectedUpscaledSourceFact(
                request,
                member,
                upscaledSource
            );
            if (!PathEntryExists(upscaledSource) || PathEntryIsSymlink(upscaledSource))
            {
                if (expectedSourceFact is { Exists: true })
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{upscaledSource}': the upscaled source archive validated during planning is missing or is a symbolic link. No files were changed."
                    );
                }

                if (PathEntryIsSymlink(upscaledSource))
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{upscaledSource}': the upscaled source archive is a symbolic link. No files were changed."
                    );
                }

                logger.LogInformation(
                    "Downgrading upscaled merge for base {BaseNumber}: upscaled part '{RelativePath}' is missing.",
                    plan.BaseChapterNumber,
                    member.RelativePath
                );
                return new UpscaledPreflightResult(
                    BuildUpscaled: false,
                    Snapshot: new UpscaledTargetSnapshot(
                        targetPresent,
                        targetSymlink,
                        targetPreHash
                    )
                );
            }

            if (expectedSourceFact is { Exists: false })
            {
                throw new InvalidOperationException(
                    $"Refusing to merge '{upscaledSource}': the upscaled source archive appeared after planning. No files were changed."
                );
            }

            List<string> upscaledPages = ReadImagePageNames(upscaledSource);
            int expectedCount =
                descriptor.PlannedPart.EndPageIndex - descriptor.PlannedPart.StartPageIndex + 1;
            if (upscaledPages.Count != expectedCount)
            {
                if (expectedSourceFact is not null)
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{upscaledSource}': the upscaled source archive has {upscaledPages.Count} pages but the plan expects {expectedCount}. No files were changed."
                    );
                }

                logger.LogInformation(
                    "Downgrading upscaled merge for base {BaseNumber}: upscaled part '{RelativePath}' has {Actual} pages, expected {Expected}.",
                    plan.BaseChapterNumber,
                    member.RelativePath,
                    upscaledPages.Count,
                    expectedCount
                );
                return new UpscaledPreflightResult(
                    BuildUpscaled: false,
                    Snapshot: new UpscaledTargetSnapshot(
                        targetPresent,
                        targetSymlink,
                        targetPreHash
                    )
                );
            }

            string hash = await ContentHash.ComputeSha256HexAsync(
                upscaledSource,
                cancellationToken
            );
            if (expectedSourceFact is not null)
            {
                if (
                    !string.IsNullOrWhiteSpace(expectedSourceFact.ContentHash)
                    && !ContentHash.Matches(expectedSourceFact.ContentHash, hash)
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to merge '{upscaledSource}': the upscaled source archive changed after planning (expected hash {expectedSourceFact.ContentHash}, actual {hash}). No files were changed."
                    );
                }

                ValidatePageExpectations(
                    upscaledPages,
                    expectedSourceFact.PageCount,
                    expectedSourceFact.PageNames is { Count: > 0 }
                        ? expectedSourceFact.PageNames
                        : null,
                    upscaledSource,
                    "upscaled source archive"
                );
            }

            descriptor.UpscaledSourceFullPath = upscaledSource;
            descriptor.UpscaledContentHash = hash;
            descriptor.UpscaledSourcePageNames = upscaledPages;
            descriptor.UpscaledImageCount = upscaledPages.Count;
            descriptor.PreflightValidated = true;
        }

        return new UpscaledPreflightResult(
            BuildUpscaled: true,
            Snapshot: new UpscaledTargetSnapshot(targetPresent, targetSymlink, targetPreHash)
        );
    }

    private static bool IsUpscaledInPlaceMemberSource(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        string upscaledRoot,
        string upscaledTargetFullPath
    )
    {
        if (!plan.TargetIsMemberInput)
        {
            return false;
        }

        foreach (SourceDescriptor descriptor in descriptors)
        {
            if (
                descriptor.IsExistingMergedMember
                || string.IsNullOrWhiteSpace(descriptor.SourceFullPath)
                || string.IsNullOrWhiteSpace(descriptor.Member.RelativePath)
            )
            {
                continue;
            }

            if (
                !ArchiveFileSafety.IsProvenSameEntry(
                    descriptor.SourceFullPath,
                    request.TargetFullPath
                )
            )
            {
                continue;
            }

            if (
                ChapterArchivePath.TryResolveForMutation(
                    upscaledRoot,
                    descriptor.Member.RelativePath,
                    out string upscaledSource,
                    out _
                ) && ArchiveFileSafety.IsProvenSameEntry(upscaledSource, upscaledTargetFullPath)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static int NewMemberPageCount(IEnumerable<SourceDescriptor> descriptors) =>
        descriptors
            .Where(d => !d.IsExistingMergedMember)
            .Sum(d => d.PlannedPart.EndPageIndex - d.PlannedPart.StartPageIndex + 1);

    private static List<OriginalChapterPart> BuildResultingParts(
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors
    )
    {
        var parts = new List<OriginalChapterPart>(plan.ResultingOriginalParts.Count);
        for (int i = 0; i < plan.ResultingOriginalParts.Count; i++)
        {
            OriginalChapterPart planned = plan.ResultingOriginalParts[i];
            SourceDescriptor descriptor = descriptors[i];
            ExtractedMetadata metadata = planned.Metadata
                ?? descriptor.Metadata
                ?? new ExtractedMetadata(string.Empty, null, planned.ChapterNumber);
            parts.Add(
                new OriginalChapterPart
                {
                    FileName = planned.FileName,
                    ChapterNumber = planned.ChapterNumber,
                    Metadata = metadata,
                    OriginalComicInfoXml = planned.OriginalComicInfoXml
                        ?? descriptor.RawComicInfoXml,
                    PageNames = planned.PageNames?.ToList() ?? [],
                    StartPageIndex = planned.StartPageIndex,
                    EndPageIndex = planned.EndPageIndex,
                    OriginalRelativePath = planned.OriginalRelativePath
                        ?? descriptor.Member.RelativePath,
                    OriginalChapterId = planned.OriginalChapterId ?? descriptor.Member.ChapterId,
                    // New parts record the actual bytes verified during preflight; existing merged
                    // members keep the original recorded part hash semantics.
                    ContentHash = descriptor.IsExistingMergedMember
                        ? planned.ContentHash
                            ?? descriptor.ContentHash
                            ?? descriptor.UpscaledContentHash
                        : descriptor.ContentHash
                            ?? planned.ContentHash
                            ?? descriptor.UpscaledContentHash,
                    OperationId = planned.OperationId,
                }
            );
        }

        return parts;
    }

    private static async Task<List<ChapterMergeJournalConsumedFile>> BuildConsumedFilesAsync(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        string targetFullPath,
        IReadOnlyCollection<string> additionalRoots,
        CancellationToken cancellationToken
    )
    {
        var consumed = new List<ChapterMergeJournalConsumedFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task AddAsync(
            string? fullPath,
            string? relativePath,
            int? chapterId,
            string? hash,
            string role
        )
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(fullPath, out string normalized))
            {
                throw new InvalidOperationException(
                    $"Refusing to track consumed source '{fullPath}': path is invalid."
                );
            }

            if (string.Equals(normalized, targetFullPath, PathComparison) || !seen.Add(normalized))
            {
                return;
            }

            if (PathEntryIsSymlink(normalized))
            {
                throw new InvalidOperationException(
                    $"Refusing to consume symbolic link '{normalized}'."
                );
            }

            if (!File.Exists(normalized))
            {
                return;
            }

            if (!IsUnderAllowedRoots(normalized, request.LibraryRoot, additionalRoots))
            {
                throw new InvalidOperationException(
                    $"Refusing to consume source '{normalized}': it is outside the library root."
                );
            }

            string effectiveHash = hash
                ?? await ContentHash.ComputeSha256HexAsync(normalized, cancellationToken);
            consumed.Add(
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = normalized,
                    RelativePath = relativePath,
                    SourceRelativePath = ComputeSourceRelativePath(
                        normalized,
                        request.LibraryRoot,
                        additionalRoots
                    ),
                    ContentHash = effectiveHash,
                    ChapterId = chapterId,
                    IsUpscaled = false,
                    Role = role,
                }
            );
        }

        foreach (SourceDescriptor descriptor in descriptors)
        {
            if (!descriptor.IsExistingMergedMember)
            {
                await AddAsync(
                    descriptor.SourceFullPath,
                    descriptor.Member.RelativePath,
                    descriptor.Member.ChapterId,
                    descriptor.ContentHash,
                    "OriginalPart"
                );
            }
        }

        if (
            !string.IsNullOrWhiteSpace(plan.TargetRowSourceFullPath)
            || !string.IsNullOrWhiteSpace(plan.TargetRowSourceRelativePath)
        )
        {
            (string? targetSourceFull, string? error) = !string.IsNullOrWhiteSpace(
                plan.TargetRowSourceFullPath
            )
                ? (plan.TargetRowSourceFullPath, null)
                : ResolveSourcePath(
                    request.LibraryRoot,
                    plan.TargetRowSourceRelativePath,
                    null,
                    additionalRoots
                );
            if (error is not null)
            {
                throw new InvalidOperationException(
                    $"Consumed target-row source is invalid: {error}."
                );
            }

            await AddAsync(
                targetSourceFull,
                plan.TargetRowSourceRelativePath,
                plan.TargetChapterId,
                null,
                "TargetRowSource"
            );
        }

        foreach (ChapterMergeConsumedFileCandidate candidate in request.AdditionalConsumedFiles)
        {
            await AddAsync(
                candidate.FullPath,
                candidate.RelativePath,
                candidate.ChapterId,
                candidate.ContentHash,
                candidate.Role
            );
        }

        return consumed;
    }

    private static async Task<
        List<ChapterMergeJournalConsumedFile>
    > BuildConsumedUpscaledFilesAsync(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        bool buildUpscaled,
        string? upscaledTargetFullPath,
        UpscaledTargetSnapshot? upscaledTargetSnapshot,
        IReadOnlyCollection<string> additionalRoots,
        CancellationToken cancellationToken
    )
    {
        var consumed = new List<ChapterMergeJournalConsumedFile>();
        if (string.IsNullOrWhiteSpace(request.UpscaledLibraryRoot))
        {
            return consumed;
        }

        string upscaledRoot = request.UpscaledLibraryRoot;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task AddAsync(
            string? fullPath,
            string? relativePath,
            int? chapterId,
            string? hash,
            string role,
            bool allowTargetPath = false
        )
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(fullPath, out string normalized))
            {
                throw new InvalidOperationException(
                    $"Refusing to track consumed upscaled source '{fullPath}': path is invalid."
                );
            }

            if (
                (
                    !allowTargetPath
                    && !string.IsNullOrWhiteSpace(upscaledTargetFullPath)
                    && string.Equals(normalized, upscaledTargetFullPath, PathComparison)
                ) || !seen.Add(normalized)
            )
            {
                return;
            }

            if (PathEntryIsSymlink(normalized))
            {
                throw new InvalidOperationException(
                    $"Refusing to consume upscaled symbolic link '{normalized}'."
                );
            }

            if (!File.Exists(normalized))
            {
                return;
            }

            if (!IsUnderAllowedRoots(normalized, upscaledRoot, additionalRoots))
            {
                throw new InvalidOperationException(
                    $"Refusing to consume upscaled source '{normalized}': it is outside the upscaled library root."
                );
            }

            string effectiveHash = hash
                ?? await ContentHash.ComputeSha256HexAsync(normalized, cancellationToken);
            consumed.Add(
                new ChapterMergeJournalConsumedFile
                {
                    FullPath = normalized,
                    RelativePath = relativePath,
                    SourceRelativePath = ComputeSourceRelativePath(
                        normalized,
                        upscaledRoot,
                        additionalRoots
                    ),
                    ContentHash = effectiveHash,
                    ChapterId = chapterId,
                    IsUpscaled = true,
                    Role = role,
                }
            );
        }

        foreach (SourceDescriptor descriptor in descriptors)
        {
            if (descriptor.IsExistingMergedMember)
            {
                continue;
            }

            string? upscaledSource = descriptor.UpscaledSourceFullPath;
            if (
                string.IsNullOrWhiteSpace(upscaledSource)
                && !string.IsNullOrWhiteSpace(descriptor.Member.RelativePath)
            )
            {
                (string? candidatePath, string? _) =
                    ChapterMergeArchiveRoleResolver.ResolveUpscaledMemberSourcePath(
                        descriptor.Member,
                        upscaledRoot
                    );
                upscaledSource = candidatePath;
            }

            await AddAsync(
                upscaledSource,
                descriptor.Member.RelativePath,
                descriptor.Member.ChapterId,
                descriptor.UpscaledContentHash,
                "UpscaledPart"
            );
        }

        foreach (
            ChapterMergeConsumedFileCandidate candidate in request.AdditionalConsumedUpscaledFiles
        )
        {
            await AddAsync(
                candidate.FullPath,
                candidate.RelativePath,
                candidate.ChapterId,
                candidate.ContentHash,
                candidate.Role
            );
        }

        if (!buildUpscaled && !string.IsNullOrWhiteSpace(upscaledTargetFullPath))
        {
            // The outdated archive is only tracked when the immutable snapshot saw it existing at
            // capture time: a target that appeared after the snapshot must not be consumed (and a
            // changed or missing one is refused by the post-build snapshot verification), so the
            // recorded hash is the snapshot hash rather than a fresh live read.
            if (upscaledTargetSnapshot is { Exists: true })
            {
                await AddAsync(
                    upscaledTargetFullPath,
                    request.UpscaledTargetRelativePath,
                    plan.TargetChapterId ?? request.TargetChapterId,
                    upscaledTargetSnapshot.PreHash,
                    "OutdatedUpscaledArchive",
                    allowTargetPath: true
                );
            }
        }

        return consumed;
    }

    private static async Task BuildNormalArchiveAsync(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        bool existingMergedTarget,
        string stagingTempPath,
        string existingMergedPath,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (plan.Action == ChapterMergePlanAction.ExtendExistingMerged && existingMergedTarget)
        {
            await BuildExtendedArchiveAsync(
                stagingTempPath,
                existingMergedPath,
                plan,
                descriptors,
                upscaled: false,
                cancellationToken
            );
        }
        else
        {
            await BuildRebuiltOrCreatedArchiveAsync(
                stagingTempPath,
                existingMergedPath,
                plan,
                descriptors,
                existingMergedTarget,
                upscaled: false,
                cancellationToken
            );
        }

        await WriteAndValidateMetadataAsync(
            stagingTempPath,
            request.TargetMetadata,
            request.WriteMetadata,
            metadataHandling,
            cancellationToken
        );
    }

    private static async Task BuildUpscaledArchiveAsync(
        ChapterMergeWriteRequest request,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        bool existingMergedTarget,
        string upscaledTargetFullPath,
        string stagingTempPath,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        CancellationToken cancellationToken,
        IUpscalerJsonHandlingService? upscalerJsonHandlingService = null
    )
    {
        if (plan.Action == ChapterMergePlanAction.ExtendExistingMerged && existingMergedTarget)
        {
            await BuildExtendedArchiveAsync(
                stagingTempPath,
                upscaledTargetFullPath,
                plan,
                descriptors,
                upscaled: true,
                cancellationToken
            );
        }
        else
        {
            await BuildRebuiltOrCreatedArchiveAsync(
                stagingTempPath,
                upscaledTargetFullPath,
                plan,
                descriptors,
                existingMergedTarget,
                upscaled: true,
                cancellationToken
            );
        }

        if (upscalerJsonHandlingService is not null)
        {
            await WriteMergedUpscaleMarkerAsync(
                plan,
                descriptors,
                existingMergedTarget,
                upscaledTargetFullPath,
                stagingTempPath,
                upscalerJsonHandlingService,
                logger,
                cancellationToken
            );
        }

        await WriteAndValidateMetadataAsync(
            stagingTempPath,
            request.TargetMetadata,
            request.WriteMetadata,
            metadataHandling,
            cancellationToken
        );
    }

    /// <summary>
    ///     Writes the merged <c>upscaler.json</c> marker into the staged merged upscaled archive
    ///     before its post-hash is computed: one record per final image entry in natural order,
    ///     mapped from the marker of the archive each page was copied from (the existing merged
    ///     target for preserved pages, the part's upscaled source for new pages), degraded
    ///     tolerantly where a source carries no usable marker (a legacy schema-1 source page
    ///     degrades). Every record is aligned with the final entry it lands under — the output
    ///     entry name becomes that entry, the source entry name keeps the mapped record's identity
    ///     (falling back to the source archive's entry name) — and the encoding snapshot rides
    ///     along with the record. The root profile comes from the existing merged target's marker
    ///     root when readable, else the first readable source upscaled archive marker (both v1 and
    ///     v2 root documents are readable); when no root is resolvable the write is skipped and
    ///     the archive keeps its previous marker state (callers must then treat the target's rows
    ///     as stale).
    ///     <para>
    ///     The full write itself follows the marker writer policy: complete pages become strict
    ///     schema 2; incomplete pages never produce a partial schema 2 — a valid existing schema-1
    ///     target marker is left untouched (so an existing v1 target stays v1), while an existing
    ///     schema-2 target marker is replaced by the legacy profile-only schema-1 marker.
    ///     </para>
    ///     <para>
    ///     A null <paramref name="upscalerJsonHandlingService" /> (direct-test constructions that do
    ///     not supply one) leaves the previous behavior: no merged marker is written.
    ///     </para>
    /// </summary>
    private static async Task WriteMergedUpscaleMarkerAsync(
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        bool existingMergedTarget,
        string upscaledTargetFullPath,
        string stagingTempPath,
        IUpscalerJsonHandlingService upscalerJsonHandlingService,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        // One tolerant read per archive the mapping aligns pages from or takes the root from.
        var reads = new Dictionary<string, ArchiveUpscaleMetadataReadResult>(
            StringComparer.Ordinal
        );
        async Task<ArchiveUpscaleMetadataReadResult> ReadAsync(string path)
        {
            if (!reads.TryGetValue(path, out ArchiveUpscaleMetadataReadResult? read))
            {
                read = await UpscaleMetadataArchiveMapper.ReadAlignedAsync(
                    upscalerJsonHandlingService,
                    path,
                    cancellationToken
                );
                reads[path] = read;
            }

            return read;
        }

        ArchiveUpscaleMetadataReadResult? existingMergedRead = null;
        if (existingMergedTarget && File.Exists(upscaledTargetFullPath))
        {
            existingMergedRead = await ReadAsync(upscaledTargetFullPath);
            if (existingMergedRead.MarkerStatus == UpscalerMarkerReadStatus.Unreadable)
            {
                logger.LogWarning(
                    "Merged upscaled target '{Path}' carries an unreadable upscaler.json ({Error}); its preserved pages degrade to unknown metadata in the merged marker.",
                    upscaledTargetFullPath,
                    existingMergedRead.ErrorMessage
                );
            }
        }

        UpscalerJsonDocumentDto? rootDocument = existingMergedRead?.MarkerDocument;
        if (rootDocument is null)
        {
            foreach (SourceDescriptor descriptor in descriptors)
            {
                if (descriptor.IsExistingMergedMember || descriptor.UpscaledSourceFullPath is null)
                {
                    continue;
                }

                ArchiveUpscaleMetadataReadResult sourceRead = await ReadAsync(
                    descriptor.UpscaledSourceFullPath
                );
                if (sourceRead.MarkerDocument is not null)
                {
                    rootDocument = sourceRead.MarkerDocument;
                    break;
                }
            }
        }

        UpscalerProfile? profile = UpscaleMetadataArchiveMapper.TryBuildProfile(rootDocument);
        if (profile is null)
        {
            logger.LogWarning(
                "Merged upscaled archive for base {BaseNumber}: no readable upscaler.json root profile was found in the existing merged target or any source upscaled part; no full per-page marker was written and the target's database rows must be re-synced from the archive state.",
                plan.BaseChapterNumber
            );
            return;
        }

        ScaleFactor degradedScaleFactor = rootDocument?.ScalingFactor is >= 1 and <= 4
            ? (ScaleFactor)rootDocument.ScalingFactor
            : ScaleFactor.Unknown;

        // Final archive entry name -> the metadata of the page copied into it plus the entry name
        // the page aligns with in the archive it was copied from (its best-effort source identity
        // when the mapped record carries none). Both builder modes rename deterministically, so
        // the names can be simulated exactly: extend preserves the existing entries' names and
        // appends generated D4 names after the existing maximum page number; rebuild/create
        // renames every copied page to a generated D4 name in descriptor order.
        var metadataByOutputName = new Dictionary<
            string,
            (PageUpscaleMetadata Metadata, string SourceEntryName)
        >(StringComparer.Ordinal);

        if (plan.Action == ChapterMergePlanAction.ExtendExistingMerged && existingMergedTarget)
        {
            if (existingMergedRead is not null)
            {
                for (int i = 0; i < existingMergedRead.ImageEntryNames.Count; i++)
                {
                    // Extend preserves the existing entries' names, so the final entry name and
                    // the source entry name coincide for a preserved page.
                    metadataByOutputName[existingMergedRead.ImageEntryNames[i]] = (
                        existingMergedRead.Pages[i],
                        existingMergedRead.ImageEntryNames[i]
                    );
                }
            }

            int maxPageNumber = 0;
            foreach (string name in existingMergedRead?.ImageEntryNames ?? [])
            {
                if (int.TryParse(Path.GetFileNameWithoutExtension(name), out int pageNumber))
                {
                    maxPageNumber = Math.Max(maxPageNumber, pageNumber);
                }
            }

            int pageCounter = maxPageNumber + 1;
            foreach (SourceDescriptor descriptor in descriptors)
            {
                if (descriptor.IsExistingMergedMember)
                {
                    continue;
                }

                (string SourcePath, IReadOnlyList<PageUpscaleMetadata> SourcePages) =
                    await ResolveCopySourcePagesAsync(descriptor, ReadAsync);
                IReadOnlyList<string> partEntryNames = (
                    await ReadAsync(SourcePath)
                ).ImageEntryNames;
                for (int j = 0; j < partEntryNames.Count; j++)
                {
                    string outputName = $"{pageCounter:D4}{Path.GetExtension(partEntryNames[j])}";
                    metadataByOutputName[outputName] = (
                        j < SourcePages.Count
                            ? SourcePages[j]
                            : UpscaleMetadataArchiveMapper.DegradedPage(0, degradedScaleFactor),
                        partEntryNames[j]
                    );
                    pageCounter++;
                }
            }
        }
        else
        {
            int pageCounter = 0;
            foreach (SourceDescriptor descriptor in descriptors)
            {
                if (descriptor.IsExistingMergedMember)
                {
                    if (existingMergedRead is null)
                    {
                        throw new InvalidOperationException(
                            "Existing merged source archive is unavailable."
                        );
                    }

                    if (
                        descriptor.OldStart < 0
                        || descriptor.OldEnd >= existingMergedRead.ImageEntryNames.Count
                    )
                    {
                        throw new InvalidOperationException(
                            $"Existing merged range {descriptor.OldStart}..{descriptor.OldEnd} is outside {existingMergedRead.ImageEntryNames.Count} pages."
                        );
                    }

                    for (int p = descriptor.OldStart; p <= descriptor.OldEnd; p++)
                    {
                        string outputName =
                            $"{pageCounter:D4}{Path.GetExtension(existingMergedRead.ImageEntryNames[p])}";
                        metadataByOutputName[outputName] = (
                            existingMergedRead.Pages[p],
                            existingMergedRead.ImageEntryNames[p]
                        );
                        pageCounter++;
                    }

                    continue;
                }

                (string SourcePath, IReadOnlyList<PageUpscaleMetadata> SourcePages) =
                    await ResolveCopySourcePagesAsync(descriptor, ReadAsync);
                IReadOnlyList<string> partEntryNames = (
                    await ReadAsync(SourcePath)
                ).ImageEntryNames;
                for (int j = 0; j < partEntryNames.Count; j++)
                {
                    string outputName = $"{pageCounter:D4}{Path.GetExtension(partEntryNames[j])}";
                    metadataByOutputName[outputName] = (
                        j < SourcePages.Count
                            ? SourcePages[j]
                            : UpscaleMetadataArchiveMapper.DegradedPage(0, degradedScaleFactor),
                        partEntryNames[j]
                    );
                    pageCounter++;
                }
            }
        }

        // Enumerate the staged archive in the shared natural page order and reindex every mapped
        // (or degraded) record to its final position; unexpected/missing names degrade instead of
        // shifting the list. Each record is aligned with the final entry it lands under: the
        // output entry name becomes that entry (a source archive's stale name never survives the
        // rename), the source entry name keeps the mapped record's identity with the source
        // archive's entry name as the fallback, and the encoding snapshot rides along. The write
        // below is the full-set write: complete pages become schema 2, incomplete pages keep a
        // valid existing schema-1 marker or write the legacy profile-only schema-1 marker.
        var finalPages = new List<PageUpscaleMetadata>();
        await using (
            ZipArchive staging = await ZipFile.OpenReadAsync(stagingTempPath, cancellationToken)
        )
        {
            int finalIndex = 0;
            foreach (
                ZipArchiveEntry entry in ArchivePageEnumerator.SelectOrderedImageEntries(staging)
            )
            {
                PageUpscaleMetadata metadata;
                string fallbackSourceEntryName;
                if (
                    metadataByOutputName.TryGetValue(
                        entry.FullName,
                        out (PageUpscaleMetadata Metadata, string SourceEntryName) mapped
                    )
                )
                {
                    metadata = mapped.Metadata;
                    fallbackSourceEntryName = mapped.SourceEntryName;
                }
                else
                {
                    metadata = UpscaleMetadataArchiveMapper.DegradedPage(
                        finalIndex,
                        degradedScaleFactor
                    );
                    fallbackSourceEntryName = entry.FullName;
                }

                finalPages.Add(
                    UpscaleMetadataArchiveMapper.WithFinalEntryName(
                        metadata,
                        entry.FullName,
                        fallbackSourceEntryName
                    ) with
                    {
                        PageIndex = finalIndex,
                    }
                );
                finalIndex++;
            }
        }

        await using ZipArchive stagingUpdate = await ZipFile.OpenAsync(
            stagingTempPath,
            ZipArchiveMode.Update,
            cancellationToken
        );
        await upscalerJsonHandlingService.WriteUpscalerJsonAsync(
            stagingUpdate,
            profile,
            finalPages,
            cancellationToken
        );
    }

    /// <summary>
    ///     Resolves the archive a new part's pages are copied from in an upscaled build, exactly
    ///     like the builders do (the part's upscaled source when one was resolved, else the
    ///     member's original source), and returns the per-page metadata aligned with that
    ///     archive's natural image order. An upscaled build that fell back to the original
    ///     (non-upscaled) source has no metadata to map: every page degrades.
    /// </summary>
    private static async Task<(
        string SourcePath,
        IReadOnlyList<PageUpscaleMetadata> SourcePages
    )> ResolveCopySourcePagesAsync(
        SourceDescriptor descriptor,
        Func<string, Task<ArchiveUpscaleMetadataReadResult>> readAsync
    )
    {
        bool usesUpscaledSource = descriptor.UpscaledSourceFullPath is not null;
        string sourcePath = usesUpscaledSource
            ? descriptor.UpscaledSourceFullPath!
            : descriptor.SourceFullPath
                ?? throw new InvalidOperationException(
                    $"Merge source for '{descriptor.Member.FileName}' is missing."
                );

        IReadOnlyList<PageUpscaleMetadata> sourcePages = usesUpscaledSource
            ? (await readAsync(sourcePath)).Pages
            : [];
        return (sourcePath, sourcePages);
    }

    private static async Task BuildExtendedArchiveAsync(
        string stagingTempPath,
        string existingArchivePath,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        bool upscaled,
        CancellationToken cancellationToken
    )
    {
        await using ZipArchive existing = await ZipFile.OpenReadAsync(
            existingArchivePath,
            cancellationToken
        );
        await using ZipArchive staging = await ZipFile.OpenAsync(
            stagingTempPath,
            ZipArchiveMode.Create,
            cancellationToken
        );

        List<ZipArchiveEntry> imageEntries = existing
            .Entries.Where(e =>
                !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
            )
            .OrderBy(e => e.Name, new NaturalStringComparer())
            .ToList();
        int maxPageNumber = 0;
        foreach (ZipArchiveEntry entry in imageEntries)
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(entry.Name), out int pageNumber))
            {
                maxPageNumber = Math.Max(maxPageNumber, pageNumber);
            }
        }

        int pageCounter = maxPageNumber + 1;

        // Preserve the existing archive bytes and entry names as the base of the extended archive.
        foreach (ZipArchiveEntry entry in existing.Entries)
        {
            if (entry.FullName.EndsWith('/'))
            {
                continue;
            }

            ZipArchiveEntry copy = staging.CreateEntry(entry.FullName);
            await using Stream source = await entry.OpenAsync(cancellationToken);
            await using Stream target = await copy.OpenAsync(cancellationToken);
            await source.CopyToAsync(target, cancellationToken);
        }

        for (int i = 0; i < descriptors.Count; i++)
        {
            SourceDescriptor descriptor = descriptors[i];
            if (descriptor.IsExistingMergedMember)
            {
                continue;
            }

            bool usesUpscaledSource = upscaled && descriptor.UpscaledSourceFullPath is not null;
            string sourcePath = usesUpscaledSource
                ? descriptor.UpscaledSourceFullPath!
                : descriptor.SourceFullPath
                    ?? throw new InvalidOperationException(
                        $"Merge source for '{descriptor.Member.FileName}' is missing."
                    );
            await VerifyCopySourceAsync(
                descriptor,
                sourcePath,
                usesUpscaledSource,
                validatePages: true,
                stage: "before copy",
                cancellationToken
            );

            int expectedCount =
                descriptor.PlannedPart.EndPageIndex - descriptor.PlannedPart.StartPageIndex + 1;
            {
                await using ZipArchive partArchive = await ZipFile.OpenReadAsync(
                    sourcePath,
                    cancellationToken
                );
                List<ZipArchiveEntry> partPages = partArchive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .OrderBy(e => e.Name, new NaturalStringComparer())
                    .ToList();
                if (partPages.Count != expectedCount)
                {
                    throw new InvalidOperationException(
                        $"Merge source '{sourcePath}' has {partPages.Count} pages, expected {expectedCount}."
                    );
                }

                foreach (ZipArchiveEntry entry in partPages)
                {
                    string newName = $"{pageCounter:D4}{Path.GetExtension(entry.Name)}";
                    ZipArchiveEntry newEntry = staging.CreateEntry(newName);
                    await using Stream source = await entry.OpenAsync(cancellationToken);
                    await using Stream target = await newEntry.OpenAsync(cancellationToken);
                    await source.CopyToAsync(target, cancellationToken);
                    pageCounter++;
                }
            }

            AfterSourceCopyHookForTest.Value?.Invoke(sourcePath);
            await VerifyCopySourceAsync(
                descriptor,
                sourcePath,
                usesUpscaledSource,
                validatePages: false,
                stage: "after copy",
                cancellationToken
            );
        }
    }

    private static async Task BuildRebuiltOrCreatedArchiveAsync(
        string stagingTempPath,
        string existingArchivePath,
        ChapterMergePlan plan,
        List<SourceDescriptor> descriptors,
        bool existingMergedTarget,
        bool upscaled,
        CancellationToken cancellationToken
    )
    {
        List<ZipArchiveEntry>? existingPages = null;
        ZipArchive? existingArchive = null;
        try
        {
            if (existingMergedTarget)
            {
                existingArchive = await ZipFile.OpenReadAsync(
                    existingArchivePath,
                    cancellationToken
                );
                existingPages = existingArchive
                    .Entries.Where(e =>
                        !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                    )
                    .OrderBy(e => e.Name, new NaturalStringComparer())
                    .ToList();
            }

            await using ZipArchive staging = await ZipFile.OpenAsync(
                stagingTempPath,
                ZipArchiveMode.Create,
                cancellationToken
            );

            // Preserve non-image metadata entries from the existing merged target or from the first
            // source part; target ComicInfo is rewritten/validated after page assembly.
            if (existingArchive is not null)
            {
                bool comicInfoCopied = false;
                foreach (ZipArchiveEntry entry in existingArchive.Entries)
                {
                    if (
                        entry.FullName.EndsWith('/')
                        || ImageConstants.IsSupportedImageFileName(entry.Name)
                    )
                    {
                        continue;
                    }

                    bool isComicInfo = IsComicInfoEntry(entry);
                    if (isComicInfo && comicInfoCopied)
                    {
                        continue;
                    }

                    string copyName = isComicInfo ? "ComicInfo.xml" : entry.FullName;
                    ZipArchiveEntry copy = staging.CreateEntry(copyName);
                    await using Stream source = await entry.OpenAsync(cancellationToken);
                    await using Stream target = await copy.OpenAsync(cancellationToken);
                    await source.CopyToAsync(target, cancellationToken);
                    comicInfoCopied |= isComicInfo;
                }
            }
            else
            {
                SourceDescriptor? firstDescriptor = descriptors.FirstOrDefault(d =>
                    !d.IsExistingMergedMember && d.SourceFullPath is not null
                );
                if (firstDescriptor is not null)
                {
                    string firstSource = firstDescriptor.SourceFullPath!;
                    await VerifyCopySourceAsync(
                        firstDescriptor,
                        firstSource,
                        upscaled: false,
                        validatePages: true,
                        stage: "before copy",
                        cancellationToken
                    );
                    {
                        await using ZipArchive firstArchive = await ZipFile.OpenReadAsync(
                            firstSource,
                            cancellationToken
                        );
                        ZipArchiveEntry? comicInfo = firstArchive.Entries.FirstOrDefault(entry =>
                            IsComicInfoEntry(entry)
                        );
                        if (comicInfo is not null)
                        {
                            ZipArchiveEntry copy = staging.CreateEntry("ComicInfo.xml");
                            await using Stream source = await comicInfo.OpenAsync(
                                cancellationToken
                            );
                            await using Stream target = await copy.OpenAsync(cancellationToken);
                            await source.CopyToAsync(target, cancellationToken);
                        }
                    }
                    AfterSourceCopyHookForTest.Value?.Invoke(firstSource);
                    await VerifyCopySourceAsync(
                        firstDescriptor,
                        firstSource,
                        upscaled: false,
                        validatePages: false,
                        stage: "after copy",
                        cancellationToken
                    );
                }
            }

            int pageCounter = 0;
            for (int i = 0; i < descriptors.Count; i++)
            {
                SourceDescriptor descriptor = descriptors[i];
                int plannedCount =
                    descriptor.PlannedPart.EndPageIndex - descriptor.PlannedPart.StartPageIndex + 1;
                List<string> expectedNames =
                    descriptor.Member.ResultingPageNames.Count == plannedCount
                        ? descriptor.Member.ResultingPageNames.ToList()
                        : plan
                            .ExpectedMergedPageNames.Skip(descriptor.PlannedPart.StartPageIndex)
                            .Take(plannedCount)
                            .ToList();
                if (expectedNames.Count != plannedCount)
                {
                    throw new InvalidOperationException(
                        $"Merge plan for '{descriptor.Member.FileName}' has {expectedNames.Count} planned page names, expected {plannedCount}."
                    );
                }

                var sourcePages = new List<(string Name, Func<Task<Stream>> Open)>();
                ZipArchive? partArchive = null;
                string? verifiedSourcePath = null;
                bool verifiedSourceUpscaled = false;
                try
                {
                    if (descriptor.IsExistingMergedMember)
                    {
                        if (existingArchive is null || existingPages is null)
                        {
                            throw new InvalidOperationException(
                                "Existing merged source archive is unavailable."
                            );
                        }

                        if (descriptor.OldStart < 0 || descriptor.OldEnd >= existingPages.Count)
                        {
                            throw new InvalidOperationException(
                                $"Existing merged range {descriptor.OldStart}..{descriptor.OldEnd} is outside {existingPages.Count} pages."
                            );
                        }

                        for (int p = descriptor.OldStart; p <= descriptor.OldEnd; p++)
                        {
                            ZipArchiveEntry entry = existingPages[p];
                            sourcePages.Add((entry.Name, () => entry.OpenAsync(cancellationToken)));
                        }
                    }
                    else
                    {
                        bool usesUpscaledSource =
                            upscaled && descriptor.UpscaledSourceFullPath is not null;
                        string sourcePath = usesUpscaledSource
                            ? descriptor.UpscaledSourceFullPath!
                            : descriptor.SourceFullPath
                                ?? throw new InvalidOperationException(
                                    $"Merge source for '{descriptor.Member.FileName}' is missing."
                                );
                        verifiedSourcePath = sourcePath;
                        verifiedSourceUpscaled = usesUpscaledSource;
                        await VerifyCopySourceAsync(
                            descriptor,
                            sourcePath,
                            usesUpscaledSource,
                            validatePages: true,
                            stage: "before copy",
                            cancellationToken
                        );
                        partArchive = await ZipFile.OpenReadAsync(sourcePath, cancellationToken);
                        List<ZipArchiveEntry> partPages = partArchive
                            .Entries.Where(e =>
                                !e.FullName.EndsWith('/')
                                && ImageConstants.IsSupportedImageFileName(e.Name)
                            )
                            .OrderBy(e => e.Name, new NaturalStringComparer())
                            .ToList();
                        if (partPages.Count != plannedCount)
                        {
                            throw new InvalidOperationException(
                                $"Merge source '{sourcePath}' has {partPages.Count} pages, expected {plannedCount}."
                            );
                        }

                        foreach (ZipArchiveEntry entry in partPages)
                        {
                            ZipArchiveEntry captured = entry;
                            sourcePages.Add(
                                (captured.Name, () => captured.OpenAsync(cancellationToken))
                            );
                        }
                    }

                    if (sourcePages.Count != expectedNames.Count)
                    {
                        throw new InvalidOperationException(
                            $"Source for '{descriptor.Member.FileName}' has {sourcePages.Count} pages, expected {expectedNames.Count}."
                        );
                    }

                    for (int p = 0; p < sourcePages.Count; p++)
                    {
                        string newName = upscaled
                            ? $"{pageCounter:D4}{Path.GetExtension(sourcePages[p].Name)}"
                            : expectedNames[p];
                        ZipArchiveEntry newEntry = staging.CreateEntry(newName);
                        await using Stream source = await sourcePages[p].Open();
                        await using Stream target = await newEntry.OpenAsync(cancellationToken);
                        await source.CopyToAsync(target, cancellationToken);
                        pageCounter++;
                    }
                }
                finally
                {
                    if (partArchive is not null)
                    {
                        await partArchive.DisposeAsync();
                    }
                }

                if (verifiedSourcePath is not null)
                {
                    AfterSourceCopyHookForTest.Value?.Invoke(verifiedSourcePath);
                    await VerifyCopySourceAsync(
                        descriptor,
                        verifiedSourcePath,
                        verifiedSourceUpscaled,
                        validatePages: false,
                        stage: "after copy",
                        cancellationToken
                    );
                }
            }
        }
        finally
        {
            if (existingArchive is not null)
            {
                await existingArchive.DisposeAsync();
            }
        }
    }

    private static async Task WriteAndValidateMetadataAsync(
        string stagingPath,
        ExtractedMetadata targetMetadata,
        bool writeMetadata,
        IMetadataHandlingService metadataHandling,
        CancellationToken cancellationToken
    )
    {
        if (!writeMetadata)
        {
            return;
        }

        ExtractedMetadata normalized = targetMetadata.CheckAndCorrect();
        Task? writeTask = metadataHandling.WriteComicInfoAsync(stagingPath, normalized);
        if (writeTask is null)
        {
            throw new InvalidOperationException(
                $"Could not write metadata for staged merged chapter '{stagingPath}': the metadata write returned no task."
            );
        }

        await writeTask;
        ValidateReadableArchive(stagingPath, "staged merged chapter after metadata write");
        if (metadataHandling is MetadataHandlingService)
        {
            ComicInfoReadResult written = await metadataHandling.ReadComicInfoAsync(stagingPath);
            bool matches =
                written.HasComicInfo
                && string.Equals(
                    written.Metadata.Series ?? string.Empty,
                    normalized.Series ?? string.Empty,
                    StringComparison.Ordinal
                )
                && string.Equals(
                    written.Metadata.ChapterTitle ?? string.Empty,
                    normalized.ChapterTitle ?? string.Empty,
                    StringComparison.Ordinal
                )
                && string.Equals(
                    written.Metadata.Number ?? string.Empty,
                    normalized.Number ?? string.Empty,
                    StringComparison.Ordinal
                );
            if (!matches)
            {
                throw new InvalidOperationException(
                    $"Staged merged chapter '{stagingPath}' does not carry the expected metadata after the write."
                );
            }
        }
    }

    private static void ValidateStagedNormal(
        string stagingPath,
        IReadOnlyList<string> expectedPageNames,
        int expectedPageCount,
        string targetPath
    )
    {
        List<string> actual = ValidateReadableArchive(stagingPath, "staged target archive");
        if (expectedPageCount > 0 && actual.Count != expectedPageCount)
        {
            throw new InvalidOperationException(
                $"Staged target archive for '{targetPath}' has {actual.Count} pages but {expectedPageCount} were expected."
            );
        }

        if (expectedPageNames.Count > 0)
        {
            string[] actualSorted = actual
                .OrderBy(name => name, new NaturalStringComparer())
                .ToArray();
            string[] expectedSorted = expectedPageNames
                .OrderBy(name => name, new NaturalStringComparer())
                .ToArray();
            if (!actualSorted.SequenceEqual(expectedSorted, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Staged target archive for '{targetPath}' page set {string.Join(", ", actualSorted)} does not match expected page set {string.Join(", ", expectedSorted)}."
                );
            }
        }
    }

    private static void ValidateStagedUpscaled(
        string stagingPath,
        int expectedPageCount,
        string targetPath
    )
    {
        List<string> actual = ValidateReadableArchive(
            stagingPath,
            "staged upscaled target archive"
        );
        if (actual.Count != expectedPageCount)
        {
            throw new InvalidOperationException(
                $"Staged upscaled archive for '{targetPath}' has {actual.Count} pages but {expectedPageCount} were expected."
            );
        }
    }

    private static List<string> ValidateReadableArchive(string path, string label)
    {
        if (!ChapterArchiveValidator.TryValidateAllUsablePages(path, out string failureReason))
        {
            throw new InvalidOperationException(
                $"The {label} '{path}' failed structural validation: {failureReason}"
            );
        }

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(path);
            return archive
                .Entries.Where(e =>
                    !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                )
                .Select(e => e.Name)
                .OrderBy(name => name, new NaturalStringComparer())
                .ToList();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new InvalidOperationException(
                $"The {label} '{path}' could not be read: {ex.Message}",
                ex
            );
        }
    }

    /// <summary>
    /// Verifies each staged temp still carries the bytes and pages staging recorded for it before
    /// the publish phase overwrites any target: the staged temp is a sibling that may be tampered
    /// with between staging and publishing, and committing it without this check would replace the
    /// target with unverified bytes. The pre-journal call fails closed before marking the mutation
    /// or writing the journal; the post-hook call repeats the check under the written journal
    /// before any backup or target write.
    /// </summary>
    private static async Task VerifyStagedWriteArchivesAsync(
        ChapterMergePlan plan,
        StagedWrite staged,
        string targetPostHash,
        string? upscaledPostHash,
        CancellationToken cancellationToken
    )
    {
        await VerifyStagedArchiveAsync(
            staged.StagingTempPath,
            targetPostHash,
            plan.ExpectedMergedPageNames,
            plan.ExpectedPageCount,
            "target",
            cancellationToken
        );

        if (
            staged.BuildUpscaled
            && staged.UpscaledTargetFullPath is not null
            && staged.UpscaledStagingTempPath is not null
        )
        {
            await VerifyStagedArchiveAsync(
                staged.UpscaledStagingTempPath,
                upscaledPostHash,
                expectedPageNames: null,
                plan.ExpectedPageCount,
                "upscaled target",
                cancellationToken
            );
        }
    }

    private static async Task VerifyStagedArchiveAsync(
        string stagingTempPath,
        string? expectedHash,
        IReadOnlyList<string>? expectedPageNames,
        int expectedPageCount,
        string label,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(stagingTempPath) || new FileInfo(stagingTempPath).LinkTarget is not null)
        {
            throw new InvalidOperationException(
                $"Refusing to publish the staged {label} archive '{stagingTempPath}': the staging temp is missing or a symbolic link. No target, backup or journal was changed."
            );
        }

        string actualHash = await ContentHash.ComputeSha256HexAsync(
            stagingTempPath,
            cancellationToken
        );
        if (!ContentHash.Matches(expectedHash, actualHash))
        {
            throw new InvalidOperationException(
                $"Refusing to publish the staged {label} archive '{stagingTempPath}': the staged temp changed after staging (expected hash {expectedHash ?? "<missing>"}, actual {actualHash}). No target, backup or journal was changed."
            );
        }

        List<string> actualPages = ValidateReadableArchive(stagingTempPath, $"staged {label}");
        if (expectedPageCount > 0 && actualPages.Count != expectedPageCount)
        {
            throw new InvalidOperationException(
                $"Refusing to publish the staged {label} archive '{stagingTempPath}': it has {actualPages.Count} pages but {expectedPageCount} were expected. No target, backup or journal was changed."
            );
        }

        if (expectedPageNames is not null && expectedPageNames.Count > 0)
        {
            string[] actualSorted = actualPages
                .OrderBy(name => name, new NaturalStringComparer())
                .ToArray();
            string[] expectedSorted = expectedPageNames
                .OrderBy(name => name, new NaturalStringComparer())
                .ToArray();
            if (!actualSorted.SequenceEqual(expectedSorted, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Refusing to publish the staged {label} archive '{stagingTempPath}': its page set does not match the staged page set. No target, backup or journal was changed."
                );
            }
        }
    }

    private static void VerifyPublishedArchive(
        string targetPath,
        string? expectedHash,
        IReadOnlyList<string>? expectedPageNames,
        int expectedPageCount,
        string stagingTempPath,
        string label
    )
    {
        if (!File.Exists(targetPath))
        {
            throw new InvalidOperationException(
                $"Published {label} '{targetPath}' is missing after publish."
            );
        }

        if (File.Exists(stagingTempPath))
        {
            throw new InvalidOperationException(
                $"Published {label} '{targetPath}' left its staging temp '{stagingTempPath}' behind."
            );
        }

        string actualHash;
        using (FileStream stream = File.OpenRead(targetPath))
        {
            actualHash = ContentHash.ComputeSha256Hex(stream);
        }

        if (!ContentHash.Matches(expectedHash, actualHash))
        {
            throw new InvalidOperationException(
                $"Published {label} '{targetPath}' does not match the staged archive hash."
            );
        }

        List<string> actualPages = ValidateReadableArchive(targetPath, $"published {label}");
        if (expectedPageCount > 0 && actualPages.Count != expectedPageCount)
        {
            throw new InvalidOperationException(
                $"Published {label} '{targetPath}' has {actualPages.Count} pages, expected {expectedPageCount}."
            );
        }

        if (expectedPageNames is not null && expectedPageNames.Count > 0)
        {
            string[] actualSorted = actualPages
                .OrderBy(name => name, new NaturalStringComparer())
                .ToArray();
            string[] expectedSorted = expectedPageNames
                .OrderBy(name => name, new NaturalStringComparer())
                .ToArray();
            if (!actualSorted.SequenceEqual(expectedSorted, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Published {label} '{targetPath}' page set does not match the expected page set."
                );
            }
        }
    }

    private static void MoveFileToBackup(
        IFileSystem? fileSystem,
        string sourcePath,
        string backupPath,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (PathEntryExists(backupPath))
        {
            throw new InvalidOperationException(
                $"Refusing to back up '{sourcePath}': backup path '{backupPath}' already exists."
            );
        }

        try
        {
            if (fileSystem is not null)
            {
                fileSystem.Move(sourcePath, backupPath, overwrite: false);
            }
            else
            {
                File.Move(sourcePath, backupPath, overwrite: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool sourceStill = PathEntryExists(sourcePath);
            bool backupExists = PathEntryExists(backupPath);
            if (sourceStill && !backupExists)
            {
                throw new InvalidOperationException(
                    $"Could not back up '{sourcePath}' to '{backupPath}': {ex.Message}. The existing archive was preserved.",
                    ex
                );
            }

            throw new InvalidOperationException(
                $"Could not back up '{sourcePath}' to '{backupPath}': {ex.Message}; destination exists: {sourceStill}, backup exists: {backupExists}.",
                ex
            );
        }

        if (!PathEntryExists(backupPath) || PathEntryExists(sourcePath))
        {
            throw new InvalidOperationException(
                $"Backup verification failed for '{sourcePath}' (backup exists: {PathEntryExists(backupPath)}, destination still exists: {PathEntryExists(sourcePath)})."
            );
        }
    }

    private static void CommitExclusive(AtomicFileReplacement? replacement, IFileSystem? fileSystem)
    {
        if (replacement is null)
        {
            throw new InvalidOperationException("No staging replacement is available to publish.");
        }

        try
        {
            if (fileSystem is not null)
            {
                replacement.CommitExclusive(fileSystem);
            }
            else
            {
                replacement.CommitExclusive();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"Publishing staged archive failed: {ex.Message}",
                ex
            );
        }
    }

    private static bool IsTargetAMemberSource(
        ChapterMergePlan plan,
        string targetFullPath,
        string libraryRoot,
        IReadOnlyCollection<string> additionalRoots
    )
    {
        foreach (ChapterMergePlannedMember member in plan.Members)
        {
            if (member.IsExistingMergedMember)
            {
                continue;
            }

            (string? resolved, string? error) = ResolveSourcePath(
                libraryRoot,
                member.RelativePath,
                member.SourceFullPath,
                additionalRoots
            );
            if (
                error is null
                && resolved is not null
                && string.Equals(resolved, targetFullPath, PathComparison)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsComicInfoEntry(ZipArchiveEntry entry) =>
        !entry.FullName.EndsWith('/')
        && string.Equals(entry.FullName, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase);

    private static (string? FullPath, string? Error) ResolveSourcePath(
        string libraryRoot,
        string? relativePath,
        string? explicitFullPath,
        IReadOnlyCollection<string> additionalRoots
    ) =>
        // Shared role-resolution rules: the planning probe and the gate collection resolve the
        // same member/target-row paths through the same allowlist implementation.
        ChapterMergeArchiveRoleResolver.ResolveRootedPath(
            libraryRoot,
            relativePath,
            explicitFullPath,
            additionalRoots
        );

    /// <summary>
    /// Normalizes the optional additional roots (ingest paths) accepted as source/consumed locations.
    /// </summary>
    private static List<string> NormalizeAdditionalRoots(ChapterMergeWriteRequest request)
    {
        var roots = new List<string>();
        if (request.AdditionalSourceRoots is null)
        {
            return roots;
        }

        foreach (string? root in request.AdditionalSourceRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!ChapterMergeRootRules.TryNormalizeRoot(root, out string normalized))
            {
                throw new InvalidOperationException(
                    $"Refusing to merge: additional source root '{root}' is invalid or a filesystem root."
                );
            }

            if (
                !ChapterMergeRootRules.TryValidateIngestRootsAgainstLibraryRoots(
                    [root],
                    request.LibraryRoot,
                    request.UpscaledLibraryRoot,
                    out string aliasError
                )
            )
            {
                throw new InvalidOperationException($"Refusing to merge: {aliasError}.");
            }

            if (roots.Any(existing => ArchiveFileSafety.RootsAreSame(existing, normalized)))
            {
                continue;
            }

            roots.Add(normalized);
        }

        return roots;
    }

    private static bool IsUnderAllowedRoots(
        string normalizedPath,
        string libraryRoot,
        IReadOnlyCollection<string> additionalRoots
    )
    {
        if (ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, libraryRoot))
        {
            return true;
        }

        foreach (string additionalRoot in additionalRoots)
        {
            if (ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, additionalRoot))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Records the consumed file's path relative to the configured root it lives under. Additional
    ///     (ingest) roots take precedence so a source under a configured ingest path is bound to that
    ///     root's layout even when the path also sits below the library root.
    /// </summary>
    private static string ComputeSourceRelativePath(
        string normalizedPath,
        string root,
        IReadOnlyCollection<string> additionalRoots
    )
    {
        foreach (string additionalRoot in additionalRoots)
        {
            string normalizedAdditional = ChapterMergeRootRules.TryNormalizeRoot(
                additionalRoot,
                out string validAdditional
            )
                ? validAdditional
                : additionalRoot;
            if (ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, normalizedAdditional))
            {
                return Path.GetRelativePath(normalizedAdditional, normalizedPath);
            }
        }

        string normalizedRoot = ChapterMergeRootRules.TryNormalizeRoot(root, out string validRoot)
            ? validRoot
            : root;
        return Path.GetRelativePath(normalizedRoot, normalizedPath);
    }

    private static List<string> ReadImagePageNames(string archivePath)
    {
        WriterValidationMetricsForTest.Value?.RecordSourcePageValidation();
        if (
            !ChapterArchiveValidator.TryValidateAllUsablePages(
                archivePath,
                out string failureReason
            )
        )
        {
            throw new InvalidOperationException(
                $"Archive '{archivePath}' failed structural validation: {failureReason}"
            );
        }

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            return archive
                .Entries.Where(e =>
                    !e.FullName.EndsWith('/') && ImageConstants.IsSupportedImageFileName(e.Name)
                )
                .OrderBy(e => e.Name, new NaturalStringComparer())
                .Select(e => e.Name)
                .ToList();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new InvalidOperationException(
                $"Archive '{archivePath}' could not be read: {ex.Message}",
                ex
            );
        }
    }

    private static (string? RawXml, ExtractedMetadata? Metadata) ReadComicInfo(string archivePath)
    {
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(candidate =>
                IsComicInfoEntry(candidate)
            );
            if (entry is null)
            {
                return (null, null);
            }

            using Stream stream = entry.Open();
            using var reader = new StreamReader(stream);
            string xml = reader.ReadToEnd();
            try
            {
                System.Xml.Linq.XDocument document = System.Xml.Linq.XDocument.Parse(xml);
                System.Xml.Linq.XElement? root = document.Root;
                ExtractedMetadata metadata = root is null
                    ? new ExtractedMetadata(string.Empty, null, null)
                    : new ExtractedMetadata(
                        root.Element("Series")?.Value ?? string.Empty,
                        root.Element("Title")?.Value,
                        root.Element("Number")?.Value
                    );
                return (xml, metadata);
            }
            catch (System.Xml.XmlException)
            {
                return (xml, null);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return (null, null);
        }
    }

    private static bool PathEntryExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return File.Exists(path) || new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool PathEntryIsSymlink(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
