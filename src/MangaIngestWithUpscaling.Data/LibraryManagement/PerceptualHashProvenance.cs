namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Records how a <see cref="FilteredImage.PerceptualHash" /> was obtained, so matching can tell a
/// hash computed from the real decoded page apart from one reconstructed from the lossy thumbnail.
/// </summary>
public enum PerceptualHashProvenance
{
    /// <summary>
    /// The hash predates provenance tracking. It is kept eligible for perceptual matching for
    /// backwards compatibility and can be upgraded when a verified original page is rehashed.
    /// </summary>
    LegacyUnknown = 0,

    /// <summary>
    /// The hash was computed from the real decoded image bytes (the original page), so it is safe
    /// to use for perceptual auto-delete.
    /// </summary>
    Original = 1,

    /// <summary>
    /// The hash was computed from the lossy 150 px embedded thumbnail rather than the real image.
    /// A thumbnail shifts the pHash, so it MUST NOT be used for perceptual auto-delete; exact
    /// <see cref="FilteredImage.ContentHash" /> matching is unaffected.
    /// </summary>
    ThumbnailDerived = 2,
}
