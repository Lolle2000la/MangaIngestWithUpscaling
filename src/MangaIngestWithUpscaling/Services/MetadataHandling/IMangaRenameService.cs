using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
///     Journaled whole-manga rename: moves every chapter archive (original and upscaled twin) from
///     the old title directory to the target title directory and commits the title/relative-path
///     change in one database transaction, with a durable <see cref="MangaRenameJournalRecord" />
///     written before the first filesystem mutation so an interrupted rename can be rolled back or
///     witnessed as committed.
/// </summary>
public interface IMangaRenameService
{
    /// <summary>
    ///     Executes one whole-manga rename. Idempotent per <paramref name="operationId" />: a retry
    ///     recovers the journal left by the interrupted attempt first (completing a requested
    ///     rollback, finishing a committed operation, or rolling back an incomplete one before
    ///     starting a fresh attempt). Throws <see cref="OperationCanceledException" /> when the
    ///     operation was cancelled and rolled back, and <see cref="InvalidOperationException" />
    ///     when it refused or could not be completed safely.
    /// </summary>
    Task ExecuteAsync(
        int mangaId,
        string targetTitle,
        bool addOldTitleToOtherTitles,
        string operationId,
        ProgressInfo progress,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Recovers every pending rename journal across all libraries' configured roots. Never
    ///     trusts the journal phase alone: the live database witnesses whether the commit happened.
    ///     Throws when any journal could not be recovered safely (ambiguous state), so startup can
    ///     fail closed instead of running on top of unresolved rename state.
    /// </summary>
    Task RecoverPendingJournalsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     <see cref="RecoverPendingJournalsAsync" /> scoped to one library by id.
    /// </summary>
    Task RecoverLibraryAsync(int libraryId, CancellationToken cancellationToken = default);
}

/// <summary>
///     One journal that recovery could not resolve safely. The journal, its backups and the library
///     gate state are left untouched so an operator can inspect them.
/// </summary>
public sealed record MangaRenameRecoveryFailure(
    string OperationId,
    string JournalPath,
    string Reason
);

/// <summary>
///     Outcome of a pending-journal recovery pass. The two rolled-back lists are deliberately
///     separate: <see cref="RolledBackRequestedOperationIds" /> are operations the user had
///     cancelled (their journal carried <c>RollbackRequested</c>), so the startup reconciliation
///     cancels their stranded task instead of re-running it. <see cref="RolledBackForRetryOperationIds" />
///     are operations that were merely interrupted before their commit and rolled back so a retry can
///     rename again from the restored state; their stranded task is requeued, never cancelled.
/// </summary>
public sealed record MangaRenameRecoveryResult
{
    public IReadOnlyList<string> CompletedOperationIds { get; init; } = [];

    /// <summary>
    ///     Operations whose journal recorded a requested rollback (the user cancelled them) and that
    ///     recovery has now rolled back. The startup reconciliation cancels their stranded tasks.
    /// </summary>
    public IReadOnlyList<string> RolledBackRequestedOperationIds { get; init; } = [];

    /// <summary>
    ///     Operations that were interrupted before their database commit (no requested rollback) and
    ///     that recovery has now rolled back. Their stranded tasks are requeued so a retry renames
    ///     again; they are never cancelled.
    /// </summary>
    public IReadOnlyList<string> RolledBackForRetryOperationIds { get; init; } = [];

    /// <summary>Journals that could not be resolved safely; recovery leaves them untouched.</summary>
    public IReadOnlyList<MangaRenameRecoveryFailure> Failures { get; init; } = [];

    /// <summary>
    ///     Malformed or foreign journals that recovery refuses to interpret. They are left in place
    ///     and surfaced as warnings; they do not block startup on their own.
    /// </summary>
    public IReadOnlyList<string> SkippedJournalPaths { get; init; } = [];

    public bool NeedsAttention => Failures.Count > 0;

    public static MangaRenameRecoveryResult Empty { get; } = new();
}
