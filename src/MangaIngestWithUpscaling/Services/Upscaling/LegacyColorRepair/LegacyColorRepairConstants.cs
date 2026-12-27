namespace MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     Constants of the one-time legacy colour-routing repair orchestration: the algorithm
///     version persisted with every repair decision, the claim lease and the retry backoff.
/// </summary>
public static class LegacyColorRepairConstants
{
    /// <summary>
    ///     The version of the repair algorithm that produced a recorded state. A state recorded
    ///     by a different version is re-analysed, because its decisions may no longer hold.
    /// </summary>
    public const int AlgorithmVersion = 1;

    /// <summary>
    ///     How long a claim stays valid without a heartbeat. A worker that dies mid-analysis
    ///     leaves the claim behind; once it expires another scan may reclaim the chapter.
    /// </summary>
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(30);

    /// <summary>
    ///     Exponential backoff for retrying a failed chapter, indexed by the consecutive failure
    ///     count and capped: 1, 2, 4, 8, 16, 30, 60 minutes. Counts below 0 and above 6 clamp to
    ///     the first/last entry — the same shape as the unreadable-marker retry delay.
    /// </summary>
    public static TimeSpan GetRetryDelay(int failureCount) =>
        RetryDelays[Math.Clamp(failureCount, 0, RetryDelays.Length - 1)];

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(4),
        TimeSpan.FromMinutes(8),
        TimeSpan.FromMinutes(16),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromMinutes(60),
    ];
}
