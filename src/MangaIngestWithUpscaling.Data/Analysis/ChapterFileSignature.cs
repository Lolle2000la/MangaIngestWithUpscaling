namespace MangaIngestWithUpscaling.Data.Analysis;

/// <summary>
/// Identity of a chapter file on disk: its length and last-write time.
/// </summary>
/// <remarks>
/// Not a content hash: an ingest-time <c>ComicInfo.xml</c> rewrite changes the last-write time without
/// touching a page, so a failed chapter re-runs once after such a rewrite and re-records.
/// </remarks>
public readonly record struct ChapterFileSignature(long Length, long LastWriteUtcTicks)
{
    /// <summary>
    /// The signature of <paramref name="path"/>, or <c>null</c> when the file is absent or its metadata
    /// cannot be read. Callers must treat <c>null</c> as unconfirmed, never as a match.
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
            // An exception must not read as "same file"; the caller falls through to processing.
            return null;
        }
    }
}
