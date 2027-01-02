namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Records how a <see cref="FilteredImage.PerceptualHash" /> was obtained. Only
/// <see cref="Original" /> guarantees the hash came from the real decoded page; the other two
/// values carry weaker or negative guarantees and exist so legacy rows stay usable while a hash
/// known (or suspected) to be thumbnail-derived can never auto-delete a page.
/// </summary>
public enum PerceptualHashProvenance
{
    /// <summary>
    /// Historical unverified hash from before provenance tracking. It could have come from an
    /// original page or from the lossy thumbnail, so exact provenance is unknown. It remains
    /// eligible for perceptual matching at Hamming distance &lt;= 2 for backwards compatibility
    /// (real legacy matches exist that must not regress to distance 0 only) and is upgraded to
    /// <see cref="Original" /> by the verified-source backfill / Update All Filter Fingerprints
    /// action when a verified original page is found.
    /// </summary>
    LegacyUnknown = 0,

    /// <summary>
    /// The hash was computed from the real decoded image bytes (the original page). This is the
    /// only provenance that guarantees the fingerprint came from a verified page image, and it is
    /// required for dense matching and safe for perceptual auto-delete.
    /// </summary>
    Original = 1,

    /// <summary>
    /// Reserved for a hash known to have been derived from the lossy 150 px embedded thumbnail
    /// rather than the real image. A thumbnail shifts the pHash, so such a hash MUST NOT be used
    /// for perceptual auto-delete; exact <see cref="FilteredImage.ContentHash" /> matching is
    /// unaffected. No production writer produces this value today (it is written only by tests
    /// and future code); it is kept so such a hash can never silently auto-delete a page.
    /// </summary>
    ThumbnailDerived = 2,
}
