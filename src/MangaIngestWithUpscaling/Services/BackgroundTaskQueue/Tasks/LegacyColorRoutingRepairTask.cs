using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Runs the one-time legacy colour-routing repair orchestration for one chapter: analyse the
///     source/upscaled pair, persist the per-page verdicts, and — when suspect pages were
///     inferred — enqueue the forced repair that re-runs them. The analysis and queueing are
///     idempotent through the chapter's repair state, so a replayed or duplicated task is a
///     no-op rather than a second repair.
/// </summary>
public class LegacyColorRoutingRepairTask : BaseTask, IChapterTask
{
    /// <summary>The chapter whose legacy colour routing is repaired.</summary>
    public int ChapterId { get; set; }

    /// <summary>The chapter's archive file name, for logs and the task title.</summary>
    public string FriendlyEntryName { get; set; } = string.Empty;

    /// <summary>
    ///     One retry: the orchestration swallows non-fatal analysis failures into the chapter's
    ///     failed state (with backoff), so a queue-level retry only helps for transient
    ///     infrastructure faults.
    /// </summary>
    public override int RetryFor { get; set; } = 1;

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        ILogger<LegacyColorRoutingRepairTask> logger = services.GetRequiredService<
            ILogger<LegacyColorRoutingRepairTask>
        >();
        ILegacyColorRoutingRepairService routingService =
            services.GetRequiredService<ILegacyColorRoutingRepairService>();

        logger.LogInformation(
            "Starting the legacy colour-route repair for chapter {ChapterId} ({FileName}).",
            ChapterId,
            FriendlyEntryName
        );
        await routingService.RunAsync(ChapterId, cancellationToken);
    }
}
