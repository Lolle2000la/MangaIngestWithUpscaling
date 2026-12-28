namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     Optional page-streaming capabilities, exchanged as bit flags on the
///     <c>CheckConnection</c> handshake so a server and a worker can agree on which additive
///     protocol features both sides speak. Each side advertises the OR of what it supports
///     (<see cref="Supported"/>); the other side may only rely on the intersection, and a peer that
///     advertises nothing (0) is a legacy build with no optional capabilities.
/// </summary>
[Flags]
public enum UpscalingCapabilities
{
    /// <summary>No capabilities advertised (a legacy peer sends 0).</summary>
    None = 0,

    /// <summary>
    ///     The server's page spool is durable: committed pages are journalled on disk and survive a
    ///     server restart, so the next manifest adopts them instead of re-streaming the chapter.
    /// </summary>
    DurableSpool = 1,

    /// <summary>
    ///     Page uploads carry the manifest's attempt id, so a page produced against a superseded
    ///     attempt (chapter reset, re-manifested) is rejected non-terminally instead of being
    ///     committed into the current attempt.
    /// </summary>
    AttemptBoundUploads = 2,

    /// <summary>
    ///     Manifests carry per-session spool metrics (the attempt's committed byte accounting and
    ///     the server's resolved per-task hard byte budget) in <c>spool_committed_bytes</c> and
    ///     <c>spool_max_task_bytes</c>, so a worker can log pacing information and fail fast instead
    ///     of uploading bytes the server's budget would reject. These are spool accounting figures,
    ///     not ONNX Runtime session statistics.
    /// </summary>
    SessionMetrics = 4,

    /// <summary>
    ///     Page uploads carry per-page execution metadata (model, dimensions, scale, timing) on the
    ///     final chunk, so the server can journal it with the spooled page, write it into the
    ///     assembled chapter's marker and persist it per page. Absent on a legacy peer; the server
    ///     then degrades each page's metadata to what it can observe itself.
    /// </summary>
    PageUpscaleMetadata = 8,

    /// <summary>Every capability this build speaks.</summary>
    Supported = DurableSpool | AttemptBoundUploads | SessionMetrics | PageUpscaleMetadata,
}
