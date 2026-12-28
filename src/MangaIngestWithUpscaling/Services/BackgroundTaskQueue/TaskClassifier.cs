using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue;

/// <summary>
///     Single source of truth for how a task type is routed and guarded. The queue routes
///     upscale-family tasks to the upscale channel; the standard processor defers a same-chapter
///     apply while one is pending or in flight. Both used to spell the set out independently, so a
///     task type added to one list but not the other silently broke the routing or the guard.
/// </summary>
public static class TaskClassifier
{
    /// <summary>
    ///     The upscale-family task types. These are routed to the upscale queue and, while
    ///     <c>Pending</c> or <c>Processing</c>, conflict with a same-chapter apply. The concrete types
    ///     (not just their names) are the source of truth: the name lists and
    ///     <see cref="IsUpscaleTask" /> are both derived from this one set, so they cannot drift.
    /// </summary>
    private static readonly Type[] UpscaleFamily =
    [
        typeof(UpscaleTask),
        typeof(UpscalePagesTask),
        typeof(RepairUpscaleTask),
        typeof(DetectSplitCandidatesTask),
        typeof(RenameUpscaledChaptersSeriesTask),
    ];

    /// <summary>
    ///     The chapter-scoped tasks the merge manager cancels or removes: the upscale family plus
    ///     local chapter workflow steps (<see cref="ApplySplitsTask" />,
    ///     <see cref="PrepareRepairTask" />, <see cref="CommitRepairTask" />,
    ///     <see cref="FinalizeUpscaleTask" />).
    /// </summary>
    private static readonly Type[] ChapterScoped =
    [
        .. UpscaleFamily,
        typeof(ApplySplitsTask),
        typeof(PrepareRepairTask),
        typeof(CommitRepairTask),
        typeof(FinalizeUpscaleTask),
    ];

    /// <summary>
    ///     The upscale-family task type names. The names are the concrete type names because
    ///     <see cref="PersistedTaskQueries" /> matches the JSON <c>$type</c> discriminator on exactly
    ///     that string.
    /// </summary>
    public static readonly IReadOnlyList<string> UpscaleFamilyTaskTypeNames = UpscaleFamily
        .Select(t => t.Name)
        .ToArray();

    /// <summary>The chapter-scoped task type names.</summary>
    public static readonly IReadOnlyList<string> ChapterScopedTaskTypeNames = ChapterScoped
        .Select(t => t.Name)
        .ToArray();

    /// <summary>True when <paramref name="data" /> is routed to the upscale queue.</summary>
    public static bool IsUpscaleTask(BaseTask data) =>
        UpscaleFamily.Any(type => type.IsInstanceOfType(data));

    /// <summary>The chapter a task targets, or <c>null</c> when it is not chapter-scoped.</summary>
    public static int? GetChapterId(BaseTask data) =>
        data is IChapterTask chapterTask ? chapterTask.ChapterId : null;
}
