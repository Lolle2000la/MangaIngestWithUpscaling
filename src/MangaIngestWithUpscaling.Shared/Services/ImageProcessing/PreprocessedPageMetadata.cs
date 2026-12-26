namespace MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

/// <summary>
///     What preprocessing learned about one page while it had the image decoded anyway: the name the
///     page carries inside the preprocessed archive, its final pixel dimensions and whether it is
///     grayscale. The grouping scheduler consumes this instead of decoding every page a second time.
/// </summary>
/// <param name="EntryName">
///     Normalized relative path matching the CBZ zip entry name after conversion (forward slashes, no
///     leading <c>./</c> or <c>/</c>).
/// </param>
/// <param name="Width">Final pixel width after preprocessing.</param>
/// <param name="Height">Final pixel height after preprocessing.</param>
/// <param name="IsGrayscale">Null when the determination is unknown.</param>
/// <param name="HasConfidence">
///     False when the metadata came from a cheap heuristic (for example a header-only read) rather
///     than the decoded pixels.
/// </param>
/// <param name="OriginalWidth">
///     Decoded width of the page before any preprocessing; equals <see cref="Width" /> when nothing
///     was resized. Null when unknown.
/// </param>
/// <param name="OriginalHeight">Decoded height of the page before any preprocessing.</param>
/// <param name="MaxDimension">
///     The configured max dimension when one was selected (positive), else null.
/// </param>
/// <param name="MaxDimensionSelected">
///     Whether a positive max dimension was selected in the options.
/// </param>
/// <param name="MaxDimensionApplied">
///     Whether the max-dimension resize actually applied to this page.
/// </param>
/// <param name="SmartDownscaleFactor">
///     The smart-downscale factor applied to this page, null when no smart downscale applied.
/// </param>
/// <param name="OriginalEntryName">
///     Normalized relative path of the page image <em>before</em> any format-conversion rename —
///     the archive entry the page came from — or null when unknown. Equals <see
///     cref="EntryName" /> when no conversion renamed the page; together they let a caller pair a
///     preprocessed page with its source entry.
/// </param>
public sealed record PreprocessedPageMetadata(
    string EntryName,
    int Width,
    int Height,
    bool? IsGrayscale,
    bool HasConfidence = true,
    int? OriginalWidth = null,
    int? OriginalHeight = null,
    int? MaxDimension = null,
    bool? MaxDimensionSelected = null,
    bool? MaxDimensionApplied = null,
    double? SmartDownscaleFactor = null,
    string? OriginalEntryName = null
)
{
    /// <summary>Pixel count of the final preprocessed image.</summary>
    public long PixelCount => (long)Width * Height;

    /// <summary>
    ///     Normalizes a relative page path to the form a CBZ zip entry uses: forward slashes, no
    ///     leading <c>./</c> or <c>/</c>. Comparing entry names across the filesystem and the archive
    ///     relies on this being canonical.
    /// </summary>
    public static string NormalizeEntryName(string entryName)
    {
        if (string.IsNullOrEmpty(entryName))
        {
            return string.Empty;
        }

        string normalized = entryName.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }
}

/// <summary>
///     Result of preprocessing one image in place: the path the caller must use (a format conversion
///     renames the file) and what was learned about the final image, or null when it could not be
///     decoded/preprocessed and the original was kept.
/// </summary>
/// <param name="Path">The installed preprocessed image path.</param>
/// <param name="Metadata">Metadata for the installed image, or null when unavailable.</param>
public sealed record PreprocessedImageResult(string Path, PreprocessedPageMetadata? Metadata);
