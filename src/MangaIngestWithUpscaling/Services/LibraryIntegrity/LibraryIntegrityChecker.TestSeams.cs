namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

public partial class LibraryIntegrityChecker
{
    /// <summary>
    /// Typed test-only hooks for deterministic missing-commit concurrency/fault injection. Null in
    /// production; no production path depends on a test hook being installed.
    /// </summary>
    internal LibraryIntegrityCheckerTestHooks? TestHooks { get; set; }

    private void InvokeBeforeMissingCommitValidation() =>
        TestHooks?.BeforeMissingCommitValidation?.Invoke();

    private void InvokeAfterMissingCommitFilenameMapValidation() =>
        TestHooks?.AfterMissingCommitFilenameMapValidation?.Invoke();

    private void InvokeBeforeMissingChapterRowRemoval(int chapterId) =>
        TestHooks?.BeforeMissingChapterRowRemoval?.Invoke(chapterId);

    private void InvokeBeforeMoveBoundaryValidation() =>
        TestHooks?.BeforeMoveBoundaryValidation?.Invoke();

    private void InvokeBeforeGuardedEmptyDirectoryCleanup(string sourcePath) =>
        TestHooks?.BeforeGuardedEmptyDirectoryCleanup?.Invoke(sourcePath);
}
