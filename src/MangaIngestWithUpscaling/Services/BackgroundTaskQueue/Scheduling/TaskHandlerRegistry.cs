using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Resolves the DI-injected <see cref="ITaskHandler" /> for a task payload type. When no
///     dedicated handler is registered, delegates to <see cref="BaseTask.ProcessAsync" /> so
///     existing tasks continue to work seamlessly while steps migrate to dedicated handlers.
/// </summary>
public sealed class TaskHandlerRegistry
{
    private readonly Dictionary<Type, Type> _handlerTypesByPayload = new();

    public void Register<TPayload, THandler>()
        where TPayload : BaseTask
        where THandler : class, ITaskHandler<TPayload>
    {
        _handlerTypesByPayload[typeof(TPayload)] = typeof(THandler);
    }

    public bool HasDedicatedHandler(Type payloadType) =>
        _handlerTypesByPayload.ContainsKey(payloadType);

    public async Task<TaskOutcome> ExecuteAsync(
        BaseTask payload,
        TaskExecutionScope context,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(services);

        if (
            _handlerTypesByPayload.TryGetValue(payload.GetType(), out Type? handlerType)
            && ActivatorUtilities.GetServiceOrCreateInstance(services, handlerType)
                is ITaskHandler handler
        )
        {
            return await handler
                .ExecuteAsync(payload, context, cancellationToken)
                .ConfigureAwait(false);
        }

        await payload.ProcessAsync(services, cancellationToken).ConfigureAwait(false);
        return TaskOutcome.Completed();
    }
}
