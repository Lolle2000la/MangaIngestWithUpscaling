namespace MangaIngestWithUpscaling.Testing;

/// <summary>
/// Dedicated injected seam wrapper around <see cref="LibraryIntegrityCheckerTestHooks" />. One
/// instance is owned by each checker; null in production, so no production path depends on a test
/// hook being installed and there is no process-wide static checker state.
/// </summary>
internal sealed class LibraryIntegrityTestSeams
{
    public LibraryIntegrityCheckerTestHooks? Hooks { get; set; }

    public void InvokeBeforeMissingCommitValidation() =>
        Hooks?.BeforeMissingCommitValidation?.Invoke();

    public void InvokeAfterMissingCommitFilenameMapValidation() =>
        Hooks?.AfterMissingCommitFilenameMapValidation?.Invoke();

    public void InvokeBeforeMissingChapterRowRemoval(int chapterId) =>
        Hooks?.BeforeMissingChapterRowRemoval?.Invoke(chapterId);

    public void InvokeBeforeMoveBoundaryValidation() =>
        Hooks?.BeforeMoveBoundaryValidation?.Invoke();

    public void InvokeBeforeGuardedEmptyDirectoryCleanup(string sourcePath) =>
        Hooks?.BeforeGuardedEmptyDirectoryCleanup?.Invoke(sourcePath);

    public void InvokeBeforeLegacyPartialCleanup() => Hooks?.BeforeLegacyPartialCleanup?.Invoke();

    public void InvokeBeforeLegacyPartialDeletion(string path) =>
        Hooks?.BeforeLegacyPartialDeletion?.Invoke(path);

    public void InvokeAfterSupersededUpscaledSourceMoved(
        string sourcePath,
        string preservedTargetPath
    ) => Hooks?.AfterSupersededUpscaledSourceMoved?.Invoke(sourcePath, preservedTargetPath);

    public void InvokeAfterGuardedArchiveDeleteEpochPoisoned(string sourcePath) =>
        Hooks?.AfterGuardedArchiveDeleteEpochPoisoned?.Invoke(sourcePath);
}
