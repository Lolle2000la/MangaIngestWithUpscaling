using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;

namespace MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

/// <summary>
///     A sibling-copy metadata rewrite that has been built but not yet committed onto its target
///     archive. Staging happens under the target's chapter write gate (or a permit covering it)
///     but outside any library mutation gate, so the expensive full copy plus ZIP update never
///     holds the library gate. The caller owns the staged write: it must
///     <see cref="Publish" /> it — atomically moving the staged archive over the target while
///     the chapter gate is held — or dispose it, and disposing an unpublished staged write
///     removes the temp sibling so a failed or cancelled run leaves no orphan temp behind.
/// </summary>
public sealed class StagedComicInfoWrite : IDisposable
{
    private readonly AtomicFileReplacement _replacement;
    private readonly IFileSystem _fileSystem;
    private bool _disposed;

    internal StagedComicInfoWrite(AtomicFileReplacement replacement, IFileSystem fileSystem)
    {
        _replacement = replacement;
        _fileSystem = fileSystem;
    }

    /// <summary>The sibling temp path the staged archive was built at.</summary>
    public string TempPath => _replacement.TempPath;

    /// <summary>
    ///     Atomically moves the staged archive over its target through the configured file
    ///     system. Call only while the target's chapter write gate is held. After a successful
    ///     publish the replacement is consumed, so <see cref="Dispose" /> leaves it alone.
    /// </summary>
    public void Publish()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _replacement.Commit(_fileSystem);
    }

    /// <summary>
    ///     Removes the staged temp when it was never published. Best-effort: a cleanup failure
    ///     must not mask the original failure, which <see cref="AtomicFileReplacement" />
    ///     already guarantees.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _replacement.Dispose();
    }
}
