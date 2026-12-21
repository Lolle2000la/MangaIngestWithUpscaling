using System.Security.Cryptography;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     A lightweight identity for the source archive a prefetch preprocessed. It captures the file's
///     length, its last-write and creation timestamps, and a SHA-256 sample of the head and tail
///     bytes so the consuming task can cheaply verify the preprocessed bytes still correspond to
///     the chapter's current source before inference. A mismatch means a concurrent rewrite or
///     replacement changed the source after preprocessing, so the prefetched input is stale.
/// </summary>
/// <remarks>
///     The sample makes the fingerprint cheap (it never reads a whole archive) but not a cryptographic
///     guarantee: a replacement that preserves the length, both timestamps and the sampled head/tail
///     bytes would compare equal. It is a staleness heuristic for detecting concurrent rewrites, not
///     an integrity check.
/// </remarks>
public sealed record SourceArchiveFingerprint(
    string SourcePath,
    long Length,
    DateTime LastWriteTimeUtc,
    DateTime CreationTimeUtc,
    string ContentSampleHash
)
{
    /// <summary>Bytes sampled from the head and from the tail of the archive.</summary>
    private const int SampleSegmentLength = 4096;

    /// <summary>
    ///     Captures the fingerprint of <paramref name="sourcePath" />. Returns false (with
    ///     <paramref name="fingerprint" /> set to null) when the path is empty, the file is missing,
    ///     or it cannot be opened/read for sampling. Never throws.
    /// </summary>
    public static bool TryCapture(string? sourcePath, out SourceArchiveFingerprint? fingerprint)
    {
        fingerprint = null;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return false;
        }

        try
        {
            if (!File.Exists(sourcePath))
            {
                return false;
            }

            FileInfo info = new(sourcePath);
            using FileStream stream = new(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan
            );
            long length = stream.Length;
            string contentSampleHash = ComputeContentSampleHash(stream, length);
            fingerprint = new SourceArchiveFingerprint(
                PhysicalPathResolver.TryNormalizeFullPath(sourcePath, out string normalizedPath)
                    ? normalizedPath
                    : sourcePath,
                length,
                info.LastWriteTimeUtc,
                info.CreationTimeUtc,
                contentSampleHash
            );
            return true;
        }
        catch (Exception)
        {
            // An unreadable/unsupported source simply has no fingerprint; callers fall back to their
            // existing behaviour rather than failing the run.
            fingerprint = null;
            return false;
        }
    }

    /// <summary>
    ///     Returns true when this fingerprint and <paramref name="other" /> describe the same source
    ///     archive: the same normalized path, length, last-write and creation timestamps, and content
    ///     sample. A null <paramref name="other" /> never matches.
    /// </summary>
    public bool Matches(SourceArchiveFingerprint? other)
    {
        if (other is null)
        {
            return false;
        }

        return string.Equals(
                NormalizePath(SourcePath),
                NormalizePath(other.SourcePath),
                StringComparison.Ordinal
            )
            && Length == other.Length
            && LastWriteTimeUtc == other.LastWriteTimeUtc
            && CreationTimeUtc == other.CreationTimeUtc
            && string.Equals(ContentSampleHash, other.ContentSampleHash, StringComparison.Ordinal);
    }

    private static string ComputeContentSampleHash(FileStream stream, long length)
    {
        long sampleLength = Math.Min(length, SampleSegmentLength * 2L);
        byte[] sample = new byte[sampleLength];
        if (sampleLength > 0)
        {
            int headLength = (int)Math.Min(sampleLength, SampleSegmentLength);
            stream.ReadAtLeast(sample.AsSpan(0, headLength), headLength, throwOnEndOfStream: false);
            int tailLength = (int)(sampleLength - headLength);
            if (tailLength > 0)
            {
                stream.Seek(length - tailLength, SeekOrigin.Begin);
                stream.ReadAtLeast(
                    sample.AsSpan(headLength, tailLength),
                    tailLength,
                    throwOnEndOfStream: false
                );
            }
        }

        return Convert.ToHexString(SHA256.HashData(sample));
    }

    private static string NormalizePath(string path) =>
        PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized) ? normalized : path;
}
