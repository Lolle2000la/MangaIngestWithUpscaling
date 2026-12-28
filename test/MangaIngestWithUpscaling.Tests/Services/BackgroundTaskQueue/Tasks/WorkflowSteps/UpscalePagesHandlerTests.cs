using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;

public sealed class UpscalePagesHandlerTests : IDisposable
{
    private readonly string _stagingRoot;
    private readonly JobStagingStore _stagingStore;
    private readonly ILocalChapterUpscaleExecutor _upscaleExecutor;
    private readonly ILocalChapterRepairExecutor _repairExecutor;
    private readonly UpscalePagesHandler _handler;

    public UpscalePagesHandlerTests()
    {
        _stagingRoot = Path.Combine(
            Path.GetTempPath(),
            $"miwu-upscale-pages-handler-tests-{Guid.NewGuid():N}"
        );
        string spoolDir = Path.Combine(_stagingRoot, "spool");
        Directory.CreateDirectory(spoolDir);
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = spoolDir });
        var spoolStore = new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance);
        _stagingStore = new JobStagingStore(spoolStore, NullLogger<JobStagingStore>.Instance);
        _upscaleExecutor = Substitute.For<ILocalChapterUpscaleExecutor>();
        _repairExecutor = Substitute.For<ILocalChapterRepairExecutor>();
        _handler = new UpscalePagesHandler(_upscaleExecutor, _repairExecutor, _stagingStore);
    }

    public void Dispose()
    {
        if (Directory.Exists(_stagingRoot))
        {
            Directory.Delete(_stagingRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NonRepairWithStagingKey_InvokesUpscaleExecutorAndWritesStage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var payload = new UpscalePagesTask(
            chapterId: 42,
            upscalerProfileId: 7,
            isRepair: false,
            updateIfProfileNew: true,
            friendlyEntryName: "Chapter 42"
        );
        var scope = new TaskExecutionScope(
            taskId: 1,
            jobId: 2,
            attempt: 1,
            assignedWorkerId: "local",
            stagingKey: "stage-42"
        );

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _upscaleExecutor
            .Received(1)
            .ExecuteAsync(
                new LocalChapterUpscaleRequest(42, 7, true, "Chapter 42"),
                payload.Progress,
                ct
            );
        await _repairExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterRepairRequest>(), Arg.Any<ProgressInfo?>(), ct);

        DurableUpscaleStage? stage = await _stagingStore.TryReadUpscaleStageAsync("stage-42", ct);
        Assert.NotNull(stage);
        Assert.Equal(42, stage.ChapterId);
        Assert.Equal(7, stage.UpscalerProfileId);
        Assert.True(stage.UpdateIfProfileNew);
    }

    [Fact]
    public async Task ExecuteAsync_NonRepairWithoutStagingKey_InvokesUpscaleExecutorAndSkipsStage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var payload = new UpscalePagesTask(
            chapterId: 11,
            upscalerProfileId: 3,
            isRepair: false,
            updateIfProfileNew: false,
            friendlyEntryName: "Chapter 11"
        );
        var scope = new TaskExecutionScope(
            taskId: 1,
            jobId: 2,
            attempt: 1,
            assignedWorkerId: "local",
            stagingKey: ""
        );

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _upscaleExecutor
            .Received(1)
            .ExecuteAsync(
                new LocalChapterUpscaleRequest(11, 3, false, "Chapter 11"),
                payload.Progress,
                ct
            );
        await _repairExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterRepairRequest>(), Arg.Any<ProgressInfo?>(), ct);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_stagingRoot, "spool")));
    }

    [Fact]
    public async Task ExecuteAsync_Repair_InvokesRepairExecutorOnlyAndSkipsStage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var payload = new UpscalePagesTask(
            chapterId: 99,
            upscalerProfileId: 5,
            isRepair: true,
            updateIfProfileNew: true,
            friendlyEntryName: "Chapter 99"
        );
        var scope = new TaskExecutionScope(
            taskId: 1,
            jobId: 2,
            attempt: 1,
            assignedWorkerId: "local",
            stagingKey: "stage-99"
        );

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _repairExecutor
            .Received(1)
            .ExecuteAsync(new LocalChapterRepairRequest(99, 5, "Chapter 99"), payload.Progress, ct);
        await _upscaleExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterUpscaleRequest>(), Arg.Any<ProgressInfo?>(), ct);

        DurableUpscaleStage? stage = await _stagingStore.TryReadUpscaleStageAsync("stage-99", ct);
        Assert.Null(stage);
    }
}
