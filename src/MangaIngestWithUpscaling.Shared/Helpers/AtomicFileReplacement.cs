using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Owns the "build a replacement beside its destination, then rename it into place" sequence,
///     including the stale-temp sweep, so call sites cannot drift on atomicity or cleanup.
/// </summary>
/// <remarks>
///     Building beside the destination keeps the publish a same-directory rename, which a concurrent
///     reader cannot observe half-done; a temp under the system temp directory usually sits on another
///     mount, where the move degrades to a copy that rewrites the destination in place.
///     <para>
///         The sweep is opportunistic: it runs only where a replacement is built, against the
///         destination's own directory, so a temp left in a folder nobody rewrites again persists.
///     </para>
/// </remarks>
public sealed class AtomicFileReplacement : IDisposable
{
    private readonly string _destinationPath;
    private readonly ILogger _logger;
    private bool _committed;

    private AtomicFileReplacement(string destinationPath, string tempPath, ILogger logger)
    {
        _destinationPath = destinationPath;
        TempPath = tempPath;
        _logger = logger;
    }

    /// <summary>
    ///     The path to build the replacement at. It sits next to the destination so the commit is a
    ///     same-directory rename.
    /// </summary>
    public string TempPath { get; }

    /// <summary>
    ///     Sweeps stale replacements beside <paramref name="destinationPath" /> and reserves a fresh
    ///     sibling temp named by <see cref="TempSiblingPath.For" />.
    /// </summary>
    public static AtomicFileReplacement Begin(
        string destinationPath,
        string label,
        ILogger logger
    ) => Prepare(destinationPath, TempSiblingPath.For(destinationPath, label), logger);

    /// <summary>
    ///     Variant for a call site with its own temp name (the page-assembly path). The name must still
    ///     be a dot-prefixed ".tmp" beside the destination so the sweep recognizes it.
    /// </summary>
    public static AtomicFileReplacement BeginWithTempPath(
        string destinationPath,
        string tempPath,
        ILogger logger
    ) => Prepare(destinationPath, tempPath, logger);

    private static AtomicFileReplacement Prepare(
        string destinationPath,
        string tempPath,
        ILogger logger
    )
    {
        string? directory = Path.GetDirectoryName(destinationPath);
        if (directory is not null)
        {
            // A hard kill between building the temp and moving it skips every delete-on-failure path,
            // so reclaim what an earlier run left before adding another.
            TempSiblingPath.DeleteStaleSiblings(directory, logger);
        }

        return new AtomicFileReplacement(destinationPath, tempPath, logger);
    }

    /// <summary>
    ///     Atomically replaces the destination with the built temp (a same-directory rename), then
    ///     marks the replacement consumed so <see cref="Dispose" /> leaves it alone.
    /// </summary>
    public void Commit()
    {
        File.Move(TempPath, _destinationPath, overwrite: true);
        _committed = true;
    }

    /// <summary>
    ///     Commit variant that publishes through <see cref="IFileSystem" />, so the destination gets the
    ///     owner that <c>UnixFileSystem.Move</c> applies instead of whoever wrote the temp.
    /// </summary>
    /// <remarks>
    ///     It chowns to the configured owner, and with no <c>UnixPermissions</c> configuration to the
    ///     copying process's uid/gid — it does not restore the destination's previous owner, so an
    ///     unset configuration leaves a chapter owned by the application user after any rewrite here.
    /// </remarks>
    public void Commit(IFileSystem fileSystem)
    {
        fileSystem.Move(TempPath, _destinationPath, overwrite: true);
        _committed = true;
    }

    /// <summary>
    ///     Removes a replacement that was built but never committed, so a failed run does not leave a
    ///     full-size temp in the library. Best-effort: a cleanup failure must not mask the original
    ///     exception.
    /// </summary>
    public void Dispose()
    {
        if (_committed)
        {
            return;
        }

        try
        {
            if (File.Exists(TempPath))
            {
                File.Delete(TempPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete the unused replacement {Temp}.", TempPath);
        }
    }
}
