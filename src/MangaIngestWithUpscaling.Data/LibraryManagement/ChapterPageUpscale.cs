using System.ComponentModel.DataAnnotations;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Durable per-page upscale metadata for one page of an upscaled chapter, keyed by the page's
/// zero-based position. This is the DB row form of the shared <see cref="PageUpscaleMetadata" />
/// record: every captured page gets exactly one row, and the row's lifecycle is the chapter's
/// (deleting a chapter cascade-deletes its pages).
/// <para>
/// The enum columns are nullable on purpose: DB <c>NULL</c> means "unknown" (the marker never
/// recorded the value, or the chapter predates per-page metadata). <c>Unknown</c> is never stored
/// as a number — see the tolerant converters in <see cref="ApplicationDbContext" />.
/// </para>
/// </summary>
public class ChapterPageUpscale
{
    /// <summary>Owning chapter; cascade-deleted with it.</summary>
    public int ChapterId { get; set; }

    public Chapter Chapter { get; set; } = null!;

    /// <summary>Zero-based position of the page within the upscaled chapter.</summary>
    public int PageIndex { get; set; }

    /// <summary>
    /// The shipped model that produced the page, or <c>null</c> when unknown. The stored numeric
    /// is the frozen <see cref="UpscaleModel" /> numbering; <see cref="UpscaleModel.Unknown" />
    /// (0) is persisted as DB <c>NULL</c>, never as 0.
    /// </summary>
    public UpscaleModel? Model { get; set; }

    /// <summary>
    /// Lookup row for the actually selected model file name, or <c>null</c> when the row was
    /// captured without one (historical/degraded rows). The file name is normalized through
    /// <see cref="UpscaleModelFile" /> for every row, known or custom; there is no per-row file
    /// name string column.
    /// </summary>
    public int? ModelFileId { get; set; }

    public UpscaleModelFile? ModelFile { get; set; }

    /// <summary>Informational upscaler/engine version string when known.</summary>
    public string? UpscalerVersion { get; set; }

    /// <summary>
    /// Which side produced the page, or <c>null</c> when unknown. <see cref="UpscaleExecutionSide.Unknown" />
    /// (0) is persisted as DB <c>NULL</c>, never as 0.
    /// </summary>
    public UpscaleExecutionSide? ExecutionSide { get; set; }

    /// <summary>UTC instant the page was upscaled, when known.</summary>
    public DateTime? UpscaledAtUtc { get; set; }

    /// <summary>Decoded size of the original page before any preprocessing.</summary>
    public int? OriginalWidth { get; set; }

    /// <summary>Decoded size of the original page before any preprocessing.</summary>
    public int? OriginalHeight { get; set; }

    /// <summary>Size of the page handed to the engine after preprocessing.</summary>
    public int? PreprocessedWidth { get; set; }

    /// <summary>Size of the page handed to the engine after preprocessing.</summary>
    public int? PreprocessedHeight { get; set; }

    /// <summary>Size of the final upscaled page.</summary>
    public int? UpscaledWidth { get; set; }

    /// <summary>Size of the final upscaled page.</summary>
    public int? UpscaledHeight { get; set; }

    /// <summary>
    /// The profile's scale factor when known; <c>null</c> when unknown.
    /// <see cref="ScaleFactor.Unknown" /> (0) is persisted as DB <c>NULL</c>, never as 0.
    /// </summary>
    public ScaleFactor? ScaleFactor { get; set; }

    /// <summary>The configured max dimension when one was selected, else <c>null</c>.</summary>
    public int? MaxDimension { get; set; }

    /// <summary>Whether a positive max dimension was selected in the options.</summary>
    public bool? MaxDimensionSelected { get; set; }

    /// <summary>Whether the max-dimension resize actually applied to this page.</summary>
    public bool? MaxDimensionApplied { get; set; }

    /// <summary>The smart-downscale factor applied to this page, <c>null</c> when none applied.</summary>
    public double? SmartDownscaleFactor { get; set; }

    /// <summary>Whether the page was detected as grayscale, <c>null</c> when unknown.</summary>
    public bool? IsGrayscale { get; set; }

    /// <summary>
    /// Relative archive entry name of the source page this row describes, or <c>null</c> when
    /// unknown. Together with <see cref="OutputEntryName" /> it pairs the source page with the
    /// upscaled page for targeted replacement; <see cref="PageIndex" /> remains the ordering key
    /// and the names carry format-conversion renames and collision suffixes. No length cap: the
    /// column is plain text.
    /// </summary>
    public string? SourceEntryName { get; set; }

    /// <summary>
    /// Relative archive entry name of the produced upscaled page, or <c>null</c> when unknown.
    /// Normalized like <see cref="SourceEntryName" />; no length cap.
    /// </summary>
    public string? OutputEntryName { get; set; }

    /// <summary>
    /// The compression format the page was encoded with, or <c>null</c> when unknown (a legacy
    /// row or marker that did not record it). Unlike the enum columns above this enum has no
    /// Unknown member: <see cref="CompressionFormat.Avif" /> (0) is a defined value and is stored
    /// as 0, never as <c>NULL</c> — see the tolerant converter in <see cref="ApplicationDbContext" />.
    /// </summary>
    public CompressionFormat? CompressionFormat { get; set; }

    /// <summary>
    /// The encoder quality the page was encoded with (the profile's quality actually used), or
    /// <c>null</c> when unknown or when the format encodes without one.
    /// </summary>
    public int? Quality { get; set; }
}
