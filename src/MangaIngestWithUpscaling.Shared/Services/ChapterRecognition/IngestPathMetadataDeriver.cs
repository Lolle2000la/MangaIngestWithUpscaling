using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

/// <summary>
/// Derives ingest metadata from the on-disk layout for chapters that carry no usable ComicInfo.
/// </summary>
/// <remarks>
/// The layout is the only remaining source of truth. A file that exposes neither a parent series
/// folder nor a chapter name yields nothing, and the caller must leave it alone.
/// </remarks>
public static class IngestPathMetadataDeriver
{
    /// <summary>
    /// <c>&lt;ingest&gt;/&lt;Series&gt;/&lt;Chapter&gt;.cbz</c> → series <c>&lt;Series&gt;</c>, title
    /// <c>&lt;Chapter&gt;</c>. Null when the archive sits directly in the ingest root.
    /// </summary>
    /// <param name="relativePath">The .cbz path relative to the ingest root.</param>
    public static ExtractedMetadata? TryDeriveFromCbzPath(string relativePath)
    {
        string? seriesDirectory = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrEmpty(seriesDirectory))
        {
            return null;
        }

        return Create(
            Path.GetFileName(seriesDirectory),
            Path.GetFileNameWithoutExtension(relativePath)
        );
    }

    /// <summary>
    /// <c>&lt;ingest&gt;/&lt;Series&gt;/&lt;Chapter&gt;/page.jpg</c> → series <c>&lt;Series&gt;</c>,
    /// title <c>&lt;Chapter&gt;</c>. Null when the chapter folder sits directly in the ingest root.
    /// </summary>
    /// <param name="chapterFolderRelativePath">The chapter's image folder relative to the ingest root.</param>
    public static ExtractedMetadata? TryDeriveFromChapterFolderPath(
        string chapterFolderRelativePath
    )
    {
        string folder = chapterFolderRelativePath.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar
        );
        string? seriesDirectory = Path.GetDirectoryName(folder);
        if (string.IsNullOrEmpty(seriesDirectory))
        {
            return null;
        }

        return Create(Path.GetFileName(seriesDirectory), Path.GetFileName(folder));
    }

    private static ExtractedMetadata? Create(string series, string title)
    {
        if (string.IsNullOrWhiteSpace(series) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        // Number is left empty on purpose: ExtractedMetadata.CheckAndCorrect derives it from the
        // chapter title whenever the value is written.
        return new ExtractedMetadata(series, title, null);
    }
}
