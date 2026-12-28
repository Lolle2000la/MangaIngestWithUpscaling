namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
///     Directed dependency edge between two <see cref="PersistedTask" /> steps in a DAG:
///     <see cref="TaskId" /> may not run until <see cref="DependsOnTaskId" /> satisfies
///     <see cref="Condition" />.
/// </summary>
public class PersistedTaskDependency
{
    public int TaskId { get; set; }
    public PersistedTask Task { get; set; } = null!;

    public int DependsOnTaskId { get; set; }
    public PersistedTask DependsOnTask { get; set; } = null!;

    public TaskDependencyCondition Condition { get; set; } =
        TaskDependencyCondition.OnCompletedOrSkipped;
}
