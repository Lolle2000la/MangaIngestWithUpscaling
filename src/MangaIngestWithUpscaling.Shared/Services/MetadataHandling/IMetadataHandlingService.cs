using System.IO.Compression;

namespace MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

public interface IMetadataHandlingService
{
    Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file);

    /// <summary>
    /// Reads ComicInfo metadata in a single archive/file open, also reporting whether a ComicInfo.xml
    /// was present at all.
    /// </summary>
    /// <param name="file">A .cbz archive or a ComicInfo.xml file.</param>
    Task<ComicInfoReadResult> ReadComicInfoAsync(string file);
    Task WriteComicInfoAsync(string file, ExtractedMetadata metadata);
    Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata);

    /// <summary>
    ///     Attempts to build the metadata rewrite for <paramref name="file" /> as a sibling
    ///     staged archive without committing it onto the target. Returns a completed task with
    ///     <see langword="null" /> when this implementation cannot stage (the default), and the
    ///     caller must then write inline through <see cref="WriteComicInfoAsync(string, ExtractedMetadata)" />.
    ///     The caller must hold the target's chapter write gate (or a permit covering it) for the
    ///     staged file's lifetime and owns the returned staged write: it must publish it or
    ///     dispose it, and disposing an unpublished staged write removes the temp sibling.
    /// </summary>
    Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
        string file,
        ExtractedMetadata metadata,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<StagedComicInfoWrite?>(null);

    /// <summary>
    /// Compares two pages to see if they are equal.
    /// Only cbz files are supported.
    /// </summary>
    /// <param name="file1"></param>
    /// <param name="file2"></param>
    /// <returns>True if for every image file in 1 there is a equally named on in 2.</returns>
    Task<bool> PagesEqualAsync(string? file1, string? file2);

    /// <summary>
    /// Analyzes the differences between two CBZ files to determine missing and extra pages.
    /// Only cbz files are supported.
    /// </summary>
    /// <param name="originalFile">The original CBZ file</param>
    /// <param name="upscaledFile">The upscaled CBZ file</param>
    /// <returns>A result containing lists of missing and extra page names</returns>
    Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
        string? originalFile,
        string? upscaledFile
    );
}
