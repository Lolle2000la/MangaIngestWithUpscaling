using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Progress of a library-wide grayscale-routing recheck: how many candidate chapters have been
/// processed so far out of the total candidate count.
/// </summary>
/// <param name="Current">Number of chapters processed (or skipped) so far.</param>
/// <param name="Total">Total number of candidate chapters discovered for the library.</param>
public sealed record GrayscaleRoutingRecheckProgress(int Current, int Total);

/// <summary>
/// Rechecks already-upscaled chapters for pages whose grayscale/colour routing the detector got
/// wrong, and schedules a selective <c>RepairUpscaleTask</c> for the affected pages. The service is
/// read-only with respect to archives: it never mutates a source or upscaled archive, never extracts
/// or rewrites pages, and never sets <c>Chapter.IsUpscaled</c> to false.
/// </summary>
public interface IGrayscaleRoutingRecheckService
{
    /// <summary>
    /// The check key the service's current configuration produces. A chapter stamp is only reusable
    /// while its stored key matches this one.
    /// </summary>
    string GetCurrentCheckKey();

    /// <summary>
    /// True when the library has at least one upscaled chapter that lacks a stamp under the current
    /// check key which is either terminal (not an in-progress claim) or a fresh (non-stale) claim.
    /// Chapters with a stale claim, an old-key stamp, or no stamp at all count as unchecked.
    /// </summary>
    Task<bool> HasUncheckedChaptersAsync(
        int libraryId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Rechecks every upscaled chapter of the library that lacks a current-key terminal or fresh-claim
    /// stamp, scheduling a selective repair for chapters with misrouted pages. Chapters with an active
    /// chapter-scoped task are skipped (not claimed, not stamped) so they are rechecked once that work
    /// finishes. Reports progress as it walks the candidates.
    /// </summary>
    Task RecheckLibraryAsync(
        Library library,
        IProgress<GrayscaleRoutingRecheckProgress>? progress = null,
        CancellationToken cancellationToken = default
    );
}
