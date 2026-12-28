using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     Which side of a distributed upscale actually produced a page. Recorded per page so a
///     chapter assembled from a server and worker run is still traceable.
/// </summary>
public enum UpscaleExecutionSide
{
    /// <summary>No side identified.</summary>
    Unknown = 0,

    /// <summary>Produced by the main application's local engine.</summary>
    Server = 1,

    /// <summary>Produced by a remote upscaling worker.</summary>
    Worker = 2,
}

/// <summary>
///     Durable per-page metadata for one upscaled page of a CBZ. This is the non-EF shared DTO:
///     the marker JSON (<c>upscaler.json</c>), the DB row mapping, the spool journal and the worker
///     proto all map to and from this shape, so keep the members simple and serialization-neutral
///     (attributes live on the JSON DTOs, not here).
/// </summary>
public sealed record PageUpscaleMetadata
{
    /// <summary>Zero-based position of the page within the upscaled chapter.</summary>
    public required int PageIndex { get; init; }

    /// <summary>The shipped model that produced the page; <see cref="UpscaleModel.Unknown" /> when not identified.</summary>
    public UpscaleModel Model { get; init; } = UpscaleModel.Unknown;

    /// <summary>
    ///     Base name of the actually selected model file (e.g. <c>xxx.onnx</c>). Normally set for
    ///     custom/unknown models and also included for known models for forward readability.
    /// </summary>
    public string? ModelFileName { get; init; }

    /// <summary>Informational upscaler/engine version string when known.</summary>
    public string? UpscalerVersion { get; init; }

    /// <summary>Which side produced the page.</summary>
    public UpscaleExecutionSide ExecutionSide { get; init; } = UpscaleExecutionSide.Unknown;

    /// <summary>UTC instant the page was upscaled, when known.</summary>
    public DateTime? UpscaledAtUtc { get; init; }

    /// <summary>Decoded size of the original page before any preprocessing.</summary>
    public int? OriginalWidth { get; init; }

    /// <summary>Decoded size of the original page before any preprocessing.</summary>
    public int? OriginalHeight { get; init; }

    /// <summary>Size of the page handed to the engine after preprocessing.</summary>
    public int? PreprocessedWidth { get; init; }

    /// <summary>Size of the page handed to the engine after preprocessing.</summary>
    public int? PreprocessedHeight { get; init; }

    /// <summary>Size of the final upscaled page.</summary>
    public int? UpscaledWidth { get; init; }

    /// <summary>Size of the final upscaled page.</summary>
    public int? UpscaledHeight { get; init; }

    /// <summary>The profile's scale factor when known.</summary>
    public ScaleFactor ScaleFactor { get; init; } = ScaleFactor.Unknown;

    /// <summary>The configured max dimension when one was selected, else null.</summary>
    public int? MaxDimension { get; init; }

    /// <summary>Whether a positive max dimension was selected in the options.</summary>
    public bool? MaxDimensionSelected { get; init; }

    /// <summary>Whether the max-dimension resize actually applied to this page.</summary>
    public bool? MaxDimensionApplied { get; init; }

    /// <summary>The smart-downscale factor applied to this page, null when none applied.</summary>
    public double? SmartDownscaleFactor { get; init; }

    /// <summary>Whether the page was detected as grayscale, null when unknown.</summary>
    public bool? IsGrayscale { get; init; }

    /// <summary>
    ///     Relative archive entry name of the source page this record describes (forward slashes,
    ///     no leading <c>./</c>), null when unknown. Paired with
    ///     <see cref="OutputEntryName" /> for source-to-upscaled pairing and targeted replacement;
    ///     <see cref="PageIndex" /> remains the ordering key, the names carry format-conversion
    ///     renames and collision suffixes.
    /// </summary>
    public string? SourceEntryName { get; init; }

    /// <summary>
    ///     Relative archive entry name of the produced upscaled page (same normalization as
    ///     <see cref="SourceEntryName" />), null when unknown.
    /// </summary>
    public string? OutputEntryName { get; init; }

    /// <summary>
    ///     Compression format the page was encoded with, null when unknown (a legacy marker or row
    ///     that did not record it). Note: <see cref="CompressionFormat.Avif" /> is the defined
    ///     value 0 — it is stored as 0 and never confused with "unknown".
    /// </summary>
    public CompressionFormat? CompressionFormat { get; init; }

    /// <summary>
    ///     Encoder quality the page was encoded with (the profile's quality actually used), null
    ///     when unknown or when the format encodes without one.
    /// </summary>
    public int? Quality { get; init; }

    /// <summary>
    ///     Fields this build does not know within a schema-2 <c>upscaler.json</c> marker page,
    ///     preserved verbatim so a marker round-trip through the record (spool journal, merged
    ///     marker, repair work archive) never drops them; null when the record carries no unknown
    ///     fields or was not produced from a marker page.
    /// </summary>
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}
