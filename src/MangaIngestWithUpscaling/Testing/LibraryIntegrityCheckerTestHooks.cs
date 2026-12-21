namespace MangaIngestWithUpscaling.Testing;

/// <summary>
/// Typed test-only hooks for the integrity checker. Null in production; tests install them on a
/// checker instance to inject deterministic filesystem/concurrency changes at named points of the
/// missing-chapter commit protocol.
/// </summary>
internal sealed class LibraryIntegrityCheckerTestHooks
{
    /// <summary>Invoked at the start of the missing-chapter commit, before fresh validation.</summary>
    public Action? BeforeMissingCommitValidation { get; set; }

    /// <summary>
    /// Invoked after the fresh root filename maps validate and before the root mutation policy is
    /// revalidated and any row is removed.
    /// </summary>
    public Action? AfterMissingCommitFilenameMapValidation { get; set; }

    /// <summary>
    /// Invoked per missing-chapter intent inside the commit loop after the pre-loop root policy
    /// check and row load, immediately before the per-row root mutation policy recheck and row
    /// removal. Receives the chapter id of the row about to be removed.
    /// </summary>
    public Action<int>? BeforeMissingChapterRowRemoval { get; set; }

    /// <summary>
    /// Invoked after a same-root archive move has prepared its target directory and immediately
    /// before the mutation boundary validates the move, so tests can inject a deterministic
    /// boundary refusal/state change at that point.
    /// </summary>
    public Action? BeforeMoveBoundaryValidation { get; set; }

    /// <summary>
    /// Invoked immediately before an empty-directory cleanup performed for a guarded mutation,
    /// while the same mutation batch still holds the library gate.
    /// </summary>
    public Action<string>? BeforeGuardedEmptyDirectoryCleanup { get; set; }

    /// <summary>
    /// Invoked at the start of guarded legacy partial staging cleanup, after the top-level scan
    /// surfaced candidates and checked the root scan decision and before any root policy probe,
    /// validation or delete. Lets tests cancel or change state deterministically at that boundary.
    /// </summary>
    public Action? BeforeLegacyPartialCleanup { get; set; }

    /// <summary>
    /// Invoked per eligible legacy partial staging candidate inside the held library mutation
    /// epoch, immediately before the guarded delete is attempted. Receives the partial path.
    /// </summary>
    public Action<string>? BeforeLegacyPartialDeletion { get; set; }

    /// <summary>
    /// Invoked by the semantic superseded-upscaled-source deletion after the source entry has been
    /// moved to its quarantine sibling and before the preserved target is re-verified, so tests can
    /// deterministically mutate or replace the target at that point. Receives the source and
    /// preserved target paths.
    /// </summary>
    public Action<string, string>? AfterSupersededUpscaledSourceMoved { get; set; }

    /// <summary>
    /// Invoked immediately after a guarded archive delete fails (or is cancelled) and the held
    /// mutation epoch is poisoned because the source is absent or a durable quarantine artifact
    /// remains. Receives the source path. Lets tests observe the poison branch deterministically.
    /// </summary>
    public Action<string>? AfterGuardedArchiveDeleteEpochPoisoned { get; set; }
}
