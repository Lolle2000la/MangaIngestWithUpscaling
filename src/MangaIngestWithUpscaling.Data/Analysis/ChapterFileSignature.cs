namespace MangaIngestWithUpscaling.Data.Analysis;

/// <summary>
/// Identity of a chapter file as it was on disk: its length and last-write time in UTC ticks.
/// <para>
/// A split-detection verdict is a statement about bytes, so the state that records it has to say which
/// bytes. Length plus last-write time is the same pair <c>SplitDetectionService</c> keys its in-process
/// failure cache on (see its <c>DetectorBackendKey</c>), for the same reason: a file that was replaced
/// must not be judged by a decision made about its predecessor.
/// </para>
/// <para>
/// It is not a content hash. The application rewrites <c>ComicInfo.xml</c> in place during ingest, which
/// changes the last-write time without changing a page; a failed chapter re-runs once after such a
/// rewrite and re-records, so the cost of the cheaper signature is one extra attempt, not a loop.
/// </para>
/// </summary>
public readonly record struct ChapterFileSignature(long Length, long LastWriteUtcTicks)
{
    /// <summary>
    /// The signature of <paramref name="path"/>, or <c>null</c> when the file is absent or its metadata
    /// cannot be read. Callers treat <c>null</c> as "cannot confirm identity" — never as a match.
    /// </summary>
    public static ChapterFileSignature? TryCapture(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            return info.Exists
                ? new ChapterFileSignature(info.Length, info.LastWriteTimeUtc.Ticks)
                : null;
        }
        catch (Exception)
        {
            // Unreadable metadata cannot identify the bytes, and an exception must not turn into "same
            // file": the caller falls through to processing.
            return null;
        }
    }
}
