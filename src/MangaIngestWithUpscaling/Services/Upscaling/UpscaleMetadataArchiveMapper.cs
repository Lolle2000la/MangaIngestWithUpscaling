using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
///     One archive's <c>upscaler.json</c> marker aligned with the archive's image entries: the
///     marker root document (when readable), the image entry names in the shared natural page
///     order and one <see cref="PageUpscaleMetadata" /> per image entry, aligned by index.
/// </summary>
/// <param name="MarkerStatus">The marker read outcome for the archive.</param>
/// <param name="MarkerDocument">The marker root document, or null when no marker was readable.</param>
/// <param name="ImageEntryNames">
///     The archive's supported image entries in natural page order (empty when the archive could
///     not be opened).
/// </param>
/// <param name="Pages">
///     One record per image entry, index-aligned with <see cref="ImageEntryNames" />. Marker
///     pages whose <c>pageIndex</c> matches an entry are mapped verbatim; entries the marker does
///     not cover (and every entry of a legacy/no-marker/unreadable archive) degrade tolerantly:
///     the marker root's scale factor when one is defined (1..4), else <see
///     cref="ScaleFactor.Unknown" />, with every other field unknown.
/// </param>
/// <param name="ErrorMessage">Why the marker or the archive could not be read, when applicable.</param>
public sealed record ArchiveUpscaleMetadataReadResult(
    UpscalerMarkerReadStatus MarkerStatus,
    UpscalerJsonDocumentDto? MarkerDocument,
    IReadOnlyList<string> ImageEntryNames,
    IReadOnlyList<PageUpscaleMetadata> Pages,
    string? ErrorMessage = null
);

/// <summary>
///     Maps an archive's <c>upscaler.json</c> marker onto its image entries and between the marker
///     document and the shared <see cref="UpscalerProfile" /> / <see cref="PageUpscaleMetadata" />
///     shapes. Every read is tolerant: a missing, legacy or unreadable marker yields degraded
///     records instead of throwing, so merge/revert callers can always produce a full paginated
///     marker or a documented fallback.
/// </summary>
public static class UpscaleMetadataArchiveMapper
{
    /// <summary>
    ///     Reads <paramref name="archivePath" />'s marker and image entries and returns the marker
    ///     pages aligned by index with the archive's natural image order. Never throws on marker or
    ///     archive read failures: the status/error message report them and every page degrades
    ///     (legacy marker root scale when defined, else unknown).
    /// </summary>
    public static async Task<ArchiveUpscaleMetadataReadResult> ReadAlignedAsync(
        IUpscalerJsonHandlingService markerService,
        string archivePath,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(markerService);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        UpscalerMarkerReadResult marker;
        try
        {
            marker = await markerService.ReadUpscalerMarkerAsync(archivePath, cancellationToken)
                ?? new UpscalerMarkerReadResult(
                    UpscalerMarkerReadStatus.Unreadable,
                    null,
                    "The marker service returned no result."
                );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            marker = new UpscalerMarkerReadResult(
                UpscalerMarkerReadStatus.Unreadable,
                null,
                ex.Message
            );
        }

        var imageEntryNames = new List<string>();
        string? enumerationError = null;
        try
        {
            await using ZipArchive archive = await ZipFile.OpenReadAsync(
                archivePath,
                cancellationToken
            );
            imageEntryNames = ArchivePageEnumerator
                .SelectOrderedImageEntries(archive)
                .Select(entry => entry.FullName)
                .ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            enumerationError = ex.Message;
        }

        UpscalerMarkerReadStatus status = marker.Status;
        string? errorMessage = marker.ErrorMessage ?? enumerationError;
        if (enumerationError is not null)
        {
            // The pages cannot be aligned without the archive's entries, so the whole read is
            // unreadable even when the marker itself was sound.
            status = UpscalerMarkerReadStatus.Unreadable;
        }

        ScaleFactor legacyScaleFactor = marker.Document?.ScalingFactor is >= 1 and <= 4
            ? (ScaleFactor)marker.Document.ScalingFactor
            : ScaleFactor.Unknown;

        var pages = new List<PageUpscaleMetadata>(imageEntryNames.Count);
        IReadOnlyList<PageUpscaleJsonDto>? markerPages = marker.Document?.Pages;
        if (status == UpscalerMarkerReadStatus.Found && markerPages is not null)
        {
            var byPageIndex = new Dictionary<int, PageUpscaleJsonDto>();
            foreach (PageUpscaleJsonDto page in markerPages)
            {
                // The reader already dropped malformed entries and duplicate indexes; keep the
                // first occurrence defensively.
                byPageIndex.TryAdd(page.PageIndex, page);
            }

            for (int index = 0; index < imageEntryNames.Count; index++)
            {
                pages.Add(
                    byPageIndex.TryGetValue(index, out PageUpscaleJsonDto? dto)
                        ? PageUpscaleMetadataJsonMapping.FromJson(dto)
                        : DegradedPage(index, legacyScaleFactor)
                );
            }
        }
        else
        {
            // Legacy marker (pages absent), no marker or an unreadable archive: every page
            // degrades to the marker root's scale factor when one is defined, else unknown.
            for (int index = 0; index < imageEntryNames.Count; index++)
            {
                pages.Add(DegradedPage(index, legacyScaleFactor));
            }
        }

        return new ArchiveUpscaleMetadataReadResult(
            status,
            marker.Document,
            imageEntryNames,
            pages,
            errorMessage
        );
    }

    /// <summary>
    ///     Converts a readable marker root document into a transient <see cref="UpscalerProfile" />
    ///     entity (never persisted): the five root fields with the scale factor cast only when its
    ///     stored integer is a defined 1..4 member, else <see cref="ScaleFactor.Unknown" />.
    ///     Returns null when no document was readable.
    /// </summary>
    public static UpscalerProfile? TryBuildProfile(UpscalerJsonDocumentDto? document)
    {
        if (document is null)
        {
            return null;
        }

        return new UpscalerProfile
        {
            Name = document.Name,
            UpscalerMethod = document.UpscalerMethod,
            ScalingFactor = document.ScalingFactor is >= 1 and <= 4
                ? (ScaleFactor)document.ScalingFactor
                : ScaleFactor.Unknown,
            CompressionFormat = document.CompressionFormat,
            Quality = document.Quality,
        };
    }

    /// <summary>
    ///     One fully degraded page record: every field unknown except the page index and the
    ///     supplied fallback scale factor.
    /// </summary>
    public static PageUpscaleMetadata DegradedPage(
        int pageIndex,
        ScaleFactor scaleFactor = ScaleFactor.Unknown
    ) => new() { PageIndex = pageIndex, ScaleFactor = scaleFactor };

    /// <summary>
    ///     Slices an inclusive <c>[startPageIndex..endPageIndex]</c> range out of <paramref
    ///     name="source" /> and reindexes the slice to <c>0..count-1</c>. Out-of-range positions
    ///     (a negative start or an end beyond the list) pad with degraded records carrying
    ///     <paramref name="paddingScaleFactor" /> instead of throwing; an empty or inverted range
    ///     yields an empty slice.
    /// </summary>
    public static IReadOnlyList<PageUpscaleMetadata> SliceForRange(
        IReadOnlyList<PageUpscaleMetadata> source,
        int startPageIndex,
        int endPageIndex,
        ScaleFactor paddingScaleFactor = ScaleFactor.Unknown
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        if (startPageIndex < 0 || endPageIndex < startPageIndex)
        {
            return [];
        }

        int count = endPageIndex - startPageIndex + 1;
        var slice = new List<PageUpscaleMetadata>(count);
        for (int offset = 0; offset < count; offset++)
        {
            int sourceIndex = startPageIndex + offset;
            PageUpscaleMetadata page =
                sourceIndex < source.Count
                    ? source[sourceIndex]
                    : DegradedPage(0, paddingScaleFactor);
            slice.Add(page with { PageIndex = offset });
        }

        return slice;
    }
}
