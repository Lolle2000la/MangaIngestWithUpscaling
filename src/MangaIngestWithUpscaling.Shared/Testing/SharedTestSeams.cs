namespace MangaIngestWithUpscaling.Shared.Testing;

/// <summary>
///     Test-only seams owned by the shared library. Every seam is backed by
///     <see cref="AsyncLocal{T}" /> so it flows through awaits into the work under test and stays
///     isolated between concurrently running tests; each defaults to null in production so reading a
///     seam allocates nothing and changes no production behaviour.
/// </summary>
internal static class SharedTestSeams
{
    private static readonly AsyncLocal<Action<string>?> ScratchDirectoryObserverState = new();

    /// <summary>
    ///     Observer invoked with each cleanup scratch directory path created by a destructive CBZ
    ///     rewrite so tests can assert that exact directory is removed without snapshotting the
    ///     shared temp directory. Null by default.
    /// </summary>
    internal static Action<string>? ScratchDirectoryObserver
    {
        get => ScratchDirectoryObserverState.Value;
        set => ScratchDirectoryObserverState.Value = value;
    }
}
