using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Names the replacement a rewrite builds beside its destination, and reclaims the ones an
///     interrupted run left behind. Shared so the web application's split/repair paths and the Shared
///     archive rewriters produce names the same sweep recognises.
/// </summary>
public static class TempSiblingPath
{
    /// <summary>
    ///     How long a temp replacement is left alone before a sweep may reclaim it — long enough that a
    ///     replace still in progress, here or on another replica, is never touched.
    /// </summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromHours(24);

    /// <summary>
    ///     Prefix of temporary/probe entries created by safety helpers (for example
    ///     <c>.miwu-delete-*.tmp</c> duplicates and <c>.miwu-root-alias-probe-*.tmp</c> root probes).
    ///     These are recovery or in-progress safety files, not interrupted replacements, so the stale
    ///     sweep must never reclaim them.
    /// </summary>
    public const string SafetyTempPrefix = ".miwu-";

    /// <summary>
    ///     A temp path next to <paramref name="destinationPath" />, for building a replacement that is
    ///     then moved onto the destination. On one filesystem that move is a rename, so a concurrent
    ///     reader sees either the old file or the new one. A temp under the system temp directory
    ///     usually sits on another mount, where the move becomes a copy that rewrites the destination in
    ///     place — a worker streaming pages from that chapter would read a half-written archive.
    /// </summary>
    public static string For(string destinationPath, string label)
    {
        string directory = Path.GetDirectoryName(destinationPath)!;
        string stem = Path.GetFileNameWithoutExtension(destinationPath);
        string extension = Path.GetExtension(destinationPath);
        // Bound the stem: a chapter filename can sit near the 255-byte limit, and appending the label
        // and a 32-hex GUID to the full name would push the temp path over it (PathTooLong /
        // ENAMETOOLONG). Uniqueness comes from the GUID, not the stem.
        const int maxStemLength = 40;
        string boundedStem = stem.Length <= maxStemLength ? stem : stem[..maxStemLength];
        return Path.Combine(directory, $".{boundedStem}.{label}.{Guid.NewGuid():N}{extension}.tmp");
    }

    /// <summary>
    ///     Reclaims temp replacements an interrupted run left behind — a hard kill between creating the
    ///     temp and moving it skips every delete-on-failure path. Only files older than
    ///     <paramref name="retention" /> go, so an in-progress replace keeps its temp.
    /// </summary>
    public static void DeleteStaleSiblings(
        string directory,
        ILogger logger,
        TimeSpan? retention = null
    )
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow - (retention ?? DefaultRetention);
        try
        {
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                if (!IsReplacementName(Path.GetFileName(path)))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                    {
                        File.Delete(path);
                        logger.LogInformation("Removed stale temp file {Path}.", path);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to remove stale temp file {Path}.", path);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to sweep stale temp files in {Directory}.", directory);
        }
    }

    /// <summary>
    ///     True for the names <see cref="For" /> produces, so a sweep cannot touch unrelated files that
    ///     happen to sit in a library directory. Safety temp/probe files under
    ///     <see cref="SafetyTempPrefix" /> are never treated as replacements so their recovery bytes
    ///     survive the sweep.
    /// </summary>
    public static bool IsReplacementName(string name) =>
        name.StartsWith('.')
        && name.EndsWith(".tmp", StringComparison.Ordinal)
        && !name.StartsWith(SafetyTempPrefix, StringComparison.Ordinal);
}
