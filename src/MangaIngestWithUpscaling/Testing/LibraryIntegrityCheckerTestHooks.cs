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
}
