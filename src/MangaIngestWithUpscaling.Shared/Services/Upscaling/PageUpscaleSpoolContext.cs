using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     Stable per-run identity the caller supplies to the local whole-CBZ engine so its semi-durable
///     page spool can be resumed across retries despite run-private snapshot and staging paths.
///     <para>
///     <see cref="TaskKey" /> and <see cref="SourceFingerprint" /> are the durable keys: a retry of
///     the same chapter with the same raw source content opens (or adopts) the same attempt. The
///     remaining values optionally pin the destination and pipeline explicitly; when
///     <see cref="PipelineFingerprint" /> is null the engine derives it from the effective engine
///     configuration and output settings.
///     </para>
/// </summary>
public sealed record PageUpscaleSpoolContext(
    string TaskKey,
    string SourceFingerprint,
    string? DestinationIdentity = null,
    string? PipelineFingerprint = null,
    string? SourcePath = null,
    IReadOnlyDictionary<string, PreprocessedPageMetadata>? PageMetadata = null,
    string? PreprocessingFingerprint = null
);
