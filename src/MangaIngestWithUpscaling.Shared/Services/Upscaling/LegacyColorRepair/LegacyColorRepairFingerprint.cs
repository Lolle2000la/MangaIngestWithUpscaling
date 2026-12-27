using System.Security.Cryptography;
using System.Text;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     Stable identity of a (source archive, upscaled archive) pair for the one-time legacy
///     colour-routing repair. The fingerprint covers the normalized full paths, the lengths and
///     the UTC last-write ticks of both files, so any change to either archive — a re-ingest, a
///     re-upscale, a replacement — invalidates a previously queued repair instead of letting it
///     act on stale pages.
/// </summary>
public static class LegacyColorRepairFingerprint
{
    /// <summary>
    ///     Computes the pair fingerprint, or null when either archive is missing: there is nothing
    ///     to fingerprint, and a missing file must not surface as an exception from a bookkeeping
    ///     path.
    /// </summary>
    public static string? Compute(string sourceArchivePath, string upscaledArchivePath)
    {
        if (!File.Exists(sourceArchivePath) || !File.Exists(upscaledArchivePath))
        {
            return null;
        }

        return ComputeForPaths(sourceArchivePath, upscaledArchivePath);
    }

    /// <summary>
    ///     Computes the pair fingerprint for two archives the caller has already established exist.
    /// </summary>
    public static string ComputeForPaths(string sourceArchivePath, string upscaledArchivePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceArchivePath);
        ArgumentException.ThrowIfNullOrEmpty(upscaledArchivePath);

        var source = new FileInfo(sourceArchivePath);
        var upscaled = new FileInfo(upscaledArchivePath);

        string payload = string.Join(
            '|',
            NormalizePath(sourceArchivePath),
            source.Length,
            source.LastWriteTimeUtc.Ticks,
            NormalizePath(upscaledArchivePath),
            upscaled.Length,
            upscaled.LastWriteTimeUtc.Ticks
        );

        return Convert
            .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
    }

    /// <summary>
    ///     Full path with forward slashes, so the same pair reached through different separator
    ///     spellings fingerprints identically. Case is deliberately not folded: on case-sensitive
    ///     file systems two spellings can be two different files.
    /// </summary>
    private static string NormalizePath(string path) => Path.GetFullPath(path).Replace('\\', '/');
}
