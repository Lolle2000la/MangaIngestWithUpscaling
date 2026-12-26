using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>Outcome of reading a chapter archive's <c>upscaler.json</c> marker.</summary>
public enum UpscalerMarkerReadStatus
{
    /// <summary>
    ///     No marker: the path is not a <c>.cbz</c>, the file does not exist, or the archive
    ///     carries no <c>upscaler.json</c> entry.
    /// </summary>
    NotFound,

    /// <summary>A valid marker was read; <see cref="UpscalerMarkerReadResult.Document" /> is set.</summary>
    Found,

    /// <summary>
    ///     The archive or the marker could not be read: a corrupt zip, malformed JSON, an invalid
    ///     root, a non-integer <c>schemaVersion</c>, a non-array <c>pages</c> or duplicate marker
    ///     entries. <see cref="UpscalerMarkerReadResult.ErrorMessage" /> explains why.
    /// </summary>
    Unreadable,
}

/// <summary>
///     Result of <see cref="IUpscalerJsonHandlingService.ReadUpscalerMarkerAsync" />. Malformed
///     page entries never reach this result as errors: the documented reader policy drops them
///     (see <see cref="UpscalerJsonDocumentDto.Pages" /> and
///     <see cref="PageUpscaleListJsonConverter" />), so <see cref="Found" /> means the root marker
///     itself is sound.
/// </summary>
public sealed record UpscalerMarkerReadResult(
    UpscalerMarkerReadStatus Status,
    UpscalerJsonDocumentDto? Document,
    string? ErrorMessage = null
);

public interface IUpscalerJsonHandlingService
{
    Task<UpscalerProfileJsonDto?> ReadUpscalerJsonAsync(
        string cbzFilePath,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Reads the chapter archive's <c>upscaler.json</c> marker in full: the root profile, the
    ///     optional <c>schemaVersion</c> and the per-page metadata list (<c>null</c> for a legacy
    ///     marker whose <c>pages</c> property is absent), with unknown root and page fields
    ///     preserved.
    ///     <para>
    ///     Policy: a path that is not a <c>.cbz</c>, a missing file or a missing marker entry is
    ///     <see cref="UpscalerMarkerReadStatus.NotFound" />; a corrupt zip, malformed JSON, an
    ///     invalid root (the strict five-field rules of the legacy marker), a non-integer
    ///     <c>schemaVersion</c>, a non-array <c>pages</c> or duplicate <c>upscaler.json</c> entries
    ///     are <see cref="UpscalerMarkerReadStatus.Unreadable" /> with a message. Page entries that
    ///     fail to parse or lack a valid non-negative integer <c>pageIndex</c> are dropped, a
    ///     repeated <c>pageIndex</c> keeps its first valid occurrence and the surviving pages are
    ///     sorted by <c>pageIndex</c> — a malformed page never rejects the archive. Unknown enum
    ///     tokens normalize to their <c>Unknown</c> member rather than failing the read.
    ///     </para>
    /// </summary>
    Task<UpscalerMarkerReadResult> ReadUpscalerMarkerAsync(
        string cbzFilePath,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Adds or replaces upscaler.json in a source-owned staging temp sibling (a dot-prefixed
    ///     <c>.tmp</c> archive that will later be published through a boundary). Refuses a live
    ///     chapter path; use <see cref="WriteUpscalerJsonToChapterAsync" /> for those.
    ///     <para>
    ///     Read/merge/write: when the archive already holds a valid marker, only the five root
    ///     profile fields change — <c>schemaVersion</c>, <c>pages</c> and unknown root fields are
    ///     preserved. Without a valid existing marker the legacy five-field profile JSON is written.
    ///     </para>
    /// </summary>
    Task WriteUpscalerJsonToStagingFileAsync(
        string stagingFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Full-set variant of <see cref="WriteUpscalerJsonToStagingFileAsync" />: writes the root
    ///     profile fields, <c>schemaVersion = 2</c> and <paramref name="pages" /> (normalized,
    ///     sorted by page index, later duplicates dropped), replacing any existing page list while
    ///     preserving unknown root fields from a valid existing marker.
    /// </summary>
    Task WriteUpscalerJsonToStagingFileAsync(
        string stagingFilePath,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata> pages,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Adds or replaces upscaler.json in an archive the caller already owns (typically an open
    ///     staging archive or temp file). Never use this to rewrite a live chapter in place.
    ///     <para>
    ///     Read/merge/write as documented on <see cref="WriteUpscalerJsonToStagingFileAsync" />.
    ///     In update mode the existing entry stream is fully read and disposed before the entry is
    ///     deleted; when several <c>upscaler.json</c> entries exist, all exact-named entries are
    ///     deleted and a single one is written.
    ///     </para>
    /// </summary>
    Task WriteUpscalerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Full-set variant of <see cref="WriteUpscalerJsonAsync" />: sets the root profile fields,
    ///     <c>schemaVersion = 2</c> and the normalized, page-index-sorted
    ///     <paramref name="pages" />, replacing any existing page list and preserving unknown root
    ///     fields from a valid existing marker.
    /// </summary>
    Task WriteUpscalerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata> pages,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Adds or replaces upscaler.json in a chapter archive that is live in the library, publishing
    ///     the result with a rename so a concurrent reader never sees the archive mid-rewrite. Unlike
    ///     <see cref="WriteUpscalerJsonToStagingFileAsync" />, which writes a file the caller is still
    ///     staging, this must not rewrite the chapter in place.
    /// </summary>
    Task WriteUpscalerJsonToChapterAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Full-set variant of <see cref="WriteUpscalerJsonToChapterAsync" /> with the same
    ///     publication semantics (gate, atomic replacement) and the same merge behaviour as
    ///     <see cref="WriteUpscalerJsonAsync(ZipArchive, UpscalerProfile, IReadOnlyList{PageUpscaleMetadata}, CancellationToken)" />.
    /// </summary>
    Task WriteUpscalerJsonToChapterAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata> pages,
        CancellationToken cancellationToken
    );
}
