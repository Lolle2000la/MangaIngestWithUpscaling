using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;

namespace MangaIngestWithUpscaling.Shared.Services.CbzConversion;

/// <summary>
///     A CBZ rewrite (folder conversion or image-extension fix) built into a sibling temp archive
///     but not yet published onto its destination. Staging happens under the target's chapter
///     write gate (or a permit covering it) but outside any library mutation gate, so the expensive
///     extraction/repack never holds the library gate. The caller owns the staged rewrite: it must
///     publish it while the chapter gate is held, or dispose it so the temp sibling is removed.
/// </summary>
public sealed class StagedCbzRewrite : IDisposable
{
    private readonly AtomicFileReplacement? _replacement;
    private readonly IFileSystem _fileSystem;
    private bool _disposed;

    internal StagedCbzRewrite(
        AtomicFileReplacement? replacement,
        IFileSystem fileSystem,
        bool changed
    )
    {
        _replacement = replacement;
        _fileSystem = fileSystem;
        Changed = changed;
    }

    /// <summary>The sibling temp path the staged archive was built at, or null for a no-op.</summary>
    public string? TempPath => _replacement?.TempPath;

    /// <summary>True when the staged rewrite actually changes the destination archive.</summary>
    public bool Changed { get; }

    /// <summary>
    ///     Atomically moves the staged archive over its destination through the configured file
    ///     system. Call only while the destination's chapter write gate is held.
    /// </summary>
    public void Publish()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Changed || _replacement is null)
        {
            return;
        }

        _replacement.Commit(_fileSystem);
    }

    /// <summary>
    ///     Removes the staged temp when it was never published. Best-effort cleanup leaves the
    ///     original exception intact.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _replacement?.Dispose();
    }
}
