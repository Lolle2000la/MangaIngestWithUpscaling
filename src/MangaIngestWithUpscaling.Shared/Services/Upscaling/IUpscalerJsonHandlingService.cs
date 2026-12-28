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
    ///     root, a non-integer or unsupported <c>schemaVersion</c>, a malformed or incomplete
    ///     schema-2 marker (including archive page count/stem mismatch) or duplicate marker
    ///     entries. <see cref="UpscalerMarkerReadResult.ErrorMessage" /> explains why.
    /// </summary>
    Unreadable,
}

/// <summary>
///     Result of <see cref="IUpscalerJsonHandlingService.ReadUpscalerMarkerAsync" />. A schema-2
///     marker is validated strictly: a malformed or incomplete page makes the whole marker
///     <see cref="UpscalerMarkerReadStatus.Unreadable" /> rather than being dropped, so
///     <see cref="Found" /> means the marker (and, for schema 2, its alignment with the archive's
///     image entries) is complete and sound.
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
    ///     Reads the chapter archive's <c>upscaler.json</c> marker in full. Schema 1 (legacy) is
    ///     the five root profile fields (an absent/null or explicit <c>schemaVersion = 1</c>, no
    ///     <c>pages</c>, <c>modelsUsed</c> or threshold); schema 2 additionally carries
    ///     <c>schemaVersion = 2</c>, a finite <c>grayscaleDetectionThreshold</c>, the
    ///     <c>modelsUsed</c> object and the ordered <c>pages</c> array. Unknown root and top-level
    ///     page fields are tolerated and captured in extension data; unknown nested fields (inside
    ///     <c>modelsUsed</c>, <c>upscalerConfig</c>, <c>preprocessing</c>, <c>dimensions</c> or
    ///     <c>encoding</c>) are tolerated on read but are not carried through a full rewrite.
    ///     <para>
    ///     Policy: a path that is not a <c>.cbz</c>, a missing file or a missing marker entry is
    ///     <see cref="UpscalerMarkerReadStatus.NotFound" />; a corrupt zip, malformed JSON, an
    ///     invalid root, a non-integer <c>schemaVersion</c>, any integer schema version other than
    ///     1 or 2 (message names the unsupported version), duplicate <c>upscaler.json</c> entries,
    ///     or any malformed/incomplete schema-2 marker are
    ///     <see cref="UpscalerMarkerReadStatus.Unreadable" /> with a message. Schema-2 pages are
    ///     validated strictly (no page is ever dropped or fabricated) and, when read from an
    ///     archive, must match the archive's ordered image entries one-for-one by extension-less
    ///     stem.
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
    ///     Profile-only read/merge/write preserves the existing marker's version and content: when
    ///     an exact <c>upscaler.json</c> entry is a JSON object with valid legacy five root fields
    ///     (any <c>schemaVersion</c>, including a future one), only those five root fields are
    ///     replaced in the raw JSON object and every other property (schema version, pages,
    ///     modelsUsed, threshold, unknown nested fields) is preserved semantically; a legacy v1
    ///     marker is never upgraded. Without a valid existing marker the legacy five-field profile
    ///     JSON is written.
    ///     </para>
    /// </summary>
    Task WriteUpscalerJsonToStagingFileAsync(
        string stagingFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    );

    /// <summary>
    ///     Full-set variant of <see cref="WriteUpscalerJsonToStagingFileAsync" />: writes the
    ///     strict schema-2 document when <paramref name="pages" /> are metadata-complete (contiguous
    ///     normalized page indices 0..n-1, complete root/page fields, resolvable known or custom
    ///     models) and align one-for-one with the archive's ordered image entries (same count, same
    ///     extension-less stem at every index). It preserves unknown root fields from the existing
    ///     marker (even from a stale v2 marker whose pages no longer align, when its root five
    ///     profile fields are valid) and unknown top-level page fields from the supplied pages;
    ///     unknown nested fields are not carried through a full rewrite. Incomplete or unaligned
    ///     pages never produce a partial schema-2 marker: a valid existing schema-1 marker entry is
    ///     left untouched, otherwise the legacy five-field schema-1 profile-only marker is written.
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
    ///     Full-set variant of <see cref="WriteUpscalerJsonAsync" />: writes the strict schema-2
    ///     document with the root profile fields, threshold, <c>modelsUsed</c> and the ordered
    ///     <paramref name="pages" />, replacing any existing page list and preserving unknown root
    ///     fields from the existing marker (including a stale v2 marker whose pages no longer
    ///     align when its root five profile fields are valid) plus unknown top-level page fields
    ///     from the supplied pages; unknown nested fields are not carried through a full rewrite.
    ///     The pages must align one-for-one with the archive's ordered image entries (same count,
    ///     same extension-less stem at every index). Incomplete or unaligned pages follow the
    ///     degraded policy documented on <see cref="WriteUpscalerJsonToStagingFileAsync(string, UpscalerProfile, IReadOnlyList{PageUpscaleMetadata}, CancellationToken)" />
    ///     (never write a partial v2; leave a valid existing v1 untouched, otherwise write the
    ///     legacy five-field schema-1 marker). An unresolved custom model file throws
    ///     <see cref="InvalidOperationException" /> before the marker is modified.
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
