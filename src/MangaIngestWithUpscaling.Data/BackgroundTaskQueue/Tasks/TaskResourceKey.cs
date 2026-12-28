namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     The kind of entity a background task works on. Resource keys let the queue and the lock
///     service reason about conflicts ("which tasks touch manga 7 right now?") without every task
///     type having to know about every other one.
/// </summary>
public enum TaskResourceKind
{
    Manga,
    Chapter,
    Library,
}

/// <summary>
///     A keyed reference to one entity a task touches. Value-equality by (kind, id) so keys can be
///     compared, deduplicated and used as dictionary keys directly.
/// </summary>
/// <param name="Kind">The entity kind.</param>
/// <param name="Id">The entity id.</param>
public readonly record struct TaskResourceKey(TaskResourceKind Kind, int Id)
{
    /// <summary>Creates a key for the manga with <paramref name="id" />.</summary>
    public static TaskResourceKey Manga(int id) => new(TaskResourceKind.Manga, id);

    /// <summary>Creates a key for the chapter with <paramref name="id" />.</summary>
    public static TaskResourceKey Chapter(int id) => new(TaskResourceKind.Chapter, id);

    /// <summary>Creates a key for the library with <paramref name="id" />.</summary>
    public static TaskResourceKey Library(int id) => new(TaskResourceKind.Library, id);
}

/// <summary>
///     Implemented by task payloads that declare which entities they touch.
///     <see cref="BaseTask" /> implements it with an empty default; concrete tasks override
///     <see cref="GetResourceKeys" />.
/// </summary>
public interface ITaskResourceKeys
{
    /// <summary>
    ///     The resources this task locks while it is pending, processing or retryable. Must be
    ///     safe to call on a freshly deserialized payload (no database access, no side effects).
    /// </summary>
    IReadOnlyCollection<TaskResourceKey> GetResourceKeys();
}
