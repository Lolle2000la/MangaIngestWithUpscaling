using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public sealed class TaskDefinitionCatalogTests
{
    private sealed class UnregisteredTestTask : BaseTask;

    [Fact]
    public void GetFor_UnregisteredPayload_ThrowsInvalidOperationExceptionWithTypeName()
    {
        var catalog = new TaskDefinitionCatalog();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            catalog.GetFor(new UnregisteredTestTask())
        );

        Assert.Contains(nameof(UnregisteredTestTask), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetFor_RegisteredPayload_ReturnsDefinition()
    {
        var catalog = new TaskDefinitionCatalog();

        ITaskDefinition definition = catalog.GetFor(new UpscalePagesTask(1, 1));

        Assert.Equal(nameof(UpscalePagesTask), definition.TaskType);
        Assert.Equal(typeof(UpscalePagesTask), definition.PayloadType);
    }
}
