using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Represents a task that can be processed by the background task queue.
/// Concrete types live in the web application and are registered at runtime through
/// <c>TaskJsonOptionsProvider</c>, so no <see cref="JsonDerivedTypeAttribute"/> list is declared
/// here.
/// </summary>
public class BaseTask : ITaskResourceKeys
{
    public virtual int RetryFor { get; set; } = 0;

    /// <summary>
    ///     Whether a pending (not yet started) instance of this task may be cancelled — and
    ///     therefore removed from the queue — while it is still waiting. A task type whose pending
    ///     cancel would leave durable state half-written overrides this to <c>false</c>. Pending
    ///     cancellation of a deletion is allowed (the queued row has not touched any files yet);
    ///     only the running deletion is non-cancellable. Persisted with the payload so the rule
    ///     travels with old rows: a payload written before this property existed keeps the
    ///     initializer default.
    /// </summary>
    public virtual bool CanCancelPending { get; set; } = true;

    /// <summary>
    ///     Whether a running instance of this task accepts a cooperative cancel request. The
    ///     runtime gate is separate: even when this is <c>true</c>, a task that has entered its
    ///     non-cancellable (finalizing) phase refuses cancellation until it completes.
    /// </summary>
    public virtual bool CanCancelRunning { get; set; } = true;

    /// <summary>
    ///     The entities this task touches, used for conflict detection and the resource lock.
    ///     The empty default keeps non-resource tasks (ingest scans, integrity checks) out of the
    ///     keyed-lock bookkeeping entirely.
    /// </summary>
    public virtual IReadOnlyCollection<TaskResourceKey> GetResourceKeys() => [];

    [NotMapped]
    [JsonIgnore]
    public ProgressInfo Progress { get; } = new();

    public virtual Task ProcessAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // Reached only when an unrecognized $type discriminator was ignored during deserialization
        // (see TaskJsonOptionsProvider.IgnoreUnrecognizedTypeDiscriminators), leaving a bare payload.
        // A concrete message is more useful to an operator than a NotImplementedException.
        throw new InvalidOperationException(
            "The task payload could not be resolved to a concrete task type. It was likely written "
                + "by a different version or its type was removed."
        );
    }
}
