namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     The server-side spool byte accounting a worker reads from a manifest when the
///     <c>SessionMetrics</c> capability is negotiated: the bytes already committed in the task's
///     attempt and the server's resolved per-task hard byte budget. These are spool figures, not
///     ONNX Runtime session statistics.
/// </summary>
/// <param name="CommittedBytes">
///     Bytes already committed in the attempt (the sum of the completed page sizes, including pages
///     adopted by a resumed manifest).
/// </param>
/// <param name="MaxTaskBytes">
///     The server's resolved per-task hard budget; an upload that would exceed it is rejected
///     terminally.
/// </param>
public sealed record PageStreamSpoolMetrics(long CommittedBytes, long MaxTaskBytes)
{
    /// <summary>Bytes still available in the per-task budget, clamped at zero.</summary>
    public long RemainingBytes => Math.Max(0, MaxTaskBytes - CommittedBytes);

    /// <summary>True when the committed total has already reached the per-task budget.</summary>
    public bool IsExhausted => CommittedBytes >= MaxTaskBytes;

    /// <summary>
    ///     The committed total after adding a page of <paramref name="additionalBytes" /> that
    ///     replaces <paramref name="replacedBytes" /> already committed for the same page index (the
    ///     server charges a re-upload against the bytes it replaces, not in addition).
    /// </summary>
    public long ProjectedCommittedBytes(long additionalBytes, long replacedBytes = 0) =>
        CommittedBytes - replacedBytes + additionalBytes;

    /// <summary>
    ///     True when uploading a page of <paramref name="additionalBytes" /> would push the committed
    ///     total past <see cref="MaxTaskBytes" />, i.e. the server would reject it as over budget.
    ///     Reaching the budget exactly is allowed, matching the server's strict-greater check.
    /// </summary>
    public bool WouldExceed(long additionalBytes, long replacedBytes = 0) =>
        ProjectedCommittedBytes(additionalBytes, replacedBytes) > MaxTaskBytes;
}
