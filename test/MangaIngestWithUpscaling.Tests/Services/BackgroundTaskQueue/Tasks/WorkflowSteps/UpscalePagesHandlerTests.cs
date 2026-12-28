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
    public async Task ExecuteAsync_NonRepairWithStagingKey_InvokesInferenceToStageAndWritesStage()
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
        var expectedStage = new DurableUpscaleStage(
            ChapterId: 42,
            UpscalerProfileId: 7,
            UpdateIfProfileNew: true,
            StagedArchivePath: "/tmp/staged-42.cbz",
            SourceFingerprint: "abc123",
            EngineIdentity: null,
            CreatedAtUtc: DateTime.UtcNow
        );
        _upscaleExecutor
            .ExecuteInferenceToStageAsync(
                new LocalChapterUpscaleRequest(42, 7, true, "Chapter 42"),
                payload.Progress,
                ct
            )
            .Returns(expectedStage);

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _upscaleExecutor
            .Received(1)
            .ExecuteInferenceToStageAsync(
                new LocalChapterUpscaleRequest(42, 7, true, "Chapter 42"),
                payload.Progress,
                ct
            );
        await _upscaleExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterUpscaleRequest>(), Arg.Any<ProgressInfo?>(), ct);
        await _repairExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterRepairRequest>(), Arg.Any<ProgressInfo?>(), ct);

        DurableUpscaleStage? stage = await _stagingStore.TryReadUpscaleStageAsync("stage-42", ct);
        Assert.NotNull(stage);
        Assert.Equal(42, stage.ChapterId);
        Assert.Equal(7, stage.UpscalerProfileId);
        Assert.True(stage.UpdateIfProfileNew);
        Assert.Equal("/tmp/staged-42.cbz", stage.StagedArchivePath);
    }

    [Fact]
    public async Task ExecuteAsync_NonRepairWithStagingKeyAndNullStage_WritesNullStagedArchivePath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var payload = new UpscalePagesTask(
            chapterId: 43,
            upscalerProfileId: 7,
            isRepair: false,
            updateIfProfileNew: false,
            friendlyEntryName: "Chapter 43"
        );
        var scope = new TaskExecutionScope(
            taskId: 1,
            jobId: 2,
            attempt: 1,
            assignedWorkerId: "local",
            stagingKey: "stage-43"
        );
        _upscaleExecutor
            .ExecuteInferenceToStageAsync(
                new LocalChapterUpscaleRequest(43, 7, false, "Chapter 43"),
                payload.Progress,
                ct
            )
            .Returns((DurableUpscaleStage?)null);

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        DurableUpscaleStage? stage = await _stagingStore.TryReadUpscaleStageAsync("stage-43", ct);
        Assert.NotNull(stage);
        Assert.Equal(43, stage.ChapterId);
        Assert.Null(stage.StagedArchivePath);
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
        await _upscaleExecutor
            .DidNotReceive()
            .ExecuteInferenceToStageAsync(
                Arg.Any<LocalChapterUpscaleRequest>(),
                Arg.Any<ProgressInfo?>(),
                ct
            );
        await _repairExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterRepairRequest>(), Arg.Any<ProgressInfo?>(), ct);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_stagingRoot, "spool")));
    }

    [Fact]
    public async Task ExecuteAsync_RepairWithoutStagingKey_InvokesRepairExecutorOnlyAndSkipsStage()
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
            stagingKey: ""
        );

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _repairExecutor
            .Received(1)
            .ExecuteAsync(new LocalChapterRepairRequest(99, 5, "Chapter 99"), payload.Progress, ct);
        await _repairExecutor
            .DidNotReceive()
            .ExecuteMissingPagesToStageAsync(
                Arg.Any<DurableRepairManifest>(),
                Arg.Any<ProgressInfo?>(),
                ct
            );
        await _upscaleExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterUpscaleRequest>(), Arg.Any<ProgressInfo?>(), ct);
        await _upscaleExecutor
            .DidNotReceive()
            .ExecuteInferenceToStageAsync(
                Arg.Any<LocalChapterUpscaleRequest>(),
                Arg.Any<ProgressInfo?>(),
                ct
            );
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_stagingRoot, "spool")));
    }

    [Fact]
    public async Task ExecuteAsync_RepairWithStagingKeyAndManifest_InvokesExecuteMissingPagesToStageAsync()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var payload = new UpscalePagesTask(
            chapterId: 99,
            upscalerProfileId: 5,
            isRepair: true,
            updateIfProfileNew: true,
            friendlyEntryName: "Chapter 99"
        );
        var manifest = new DurableRepairManifest(
            ChapterId: 99,
            UpscalerProfileId: 5,
            OriginalPath: "/tmp/orig-99.cbz",
            UpscaledPath: "/tmp/upscaled-99.cbz",
            MissingPages: ["001.png"],
            ExtraPages: [],
            WorkDirectory: "/tmp/repair-99",
            UpscaledDirectory: "/tmp/repair-99/upscaled",
            UpscaledMissingCbz: "/tmp/repair-99/upscaled_missing.cbz",
            SourceFingerprint: "abc123",
            CreatedAtUtc: DateTime.UtcNow
        );
        await _stagingStore.WriteRepairManifestAsync("repair-stage-99", manifest, ct);
        var scope = new TaskExecutionScope(
            taskId: 1,
            jobId: 2,
            attempt: 1,
            assignedWorkerId: "local",
            stagingKey: "repair-stage-99"
        );

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _repairExecutor
            .Received(1)
            .ExecuteMissingPagesToStageAsync(
                Arg.Is<DurableRepairManifest>(m =>
                    m.ChapterId == 99
                    && m.UpscalerProfileId == 5
                    && m.WorkDirectory == "/tmp/repair-99"
                    && m.UpscaledMissingCbz == "/tmp/repair-99/upscaled_missing.cbz"
                ),
                payload.Progress,
                ct
            );
        await _repairExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterRepairRequest>(), Arg.Any<ProgressInfo?>(), ct);
        DurableUpscaleStage? stage = await _stagingStore.TryReadUpscaleStageAsync(
            "repair-stage-99",
            ct
        );
        Assert.Null(stage);
    }

    [Fact]
    public async Task ExecuteAsync_RepairWithStagingKeyAndMissingManifest_ReturnsSkippedAndInvokesNeither()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var payload = new UpscalePagesTask(
            chapterId: 100,
            upscalerProfileId: 5,
            isRepair: true,
            updateIfProfileNew: false,
            friendlyEntryName: "Chapter 100"
        );
        var scope = new TaskExecutionScope(
            taskId: 1,
            jobId: 2,
            attempt: 1,
            assignedWorkerId: "local",
            stagingKey: "repair-missing-100"
        );

        TaskOutcome outcome = await _handler.ExecuteAsync(payload, scope, ct);

        Assert.IsType<TaskOutcome.SkippedOutcome>(outcome);
        await _repairExecutor
            .DidNotReceive()
            .ExecuteMissingPagesToStageAsync(
                Arg.Any<DurableRepairManifest>(),
                Arg.Any<ProgressInfo?>(),
                ct
            );
        await _repairExecutor
            .DidNotReceive()
            .ExecuteAsync(Arg.Any<LocalChapterRepairRequest>(), Arg.Any<ProgressInfo?>(), ct);
    }

    [Fact]
    public async Task FinalizeUpscaleHandler_WithStagedArchive_PublishesAndDeletesStaging()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var finalizeHandler = new FinalizeUpscaleHandler(_upscaleExecutor, _stagingStore);
        var stage = new DurableUpscaleStage(
            ChapterId: 42,
            UpscalerProfileId: 7,
            UpdateIfProfileNew: true,
            StagedArchivePath: "/tmp/staged-42.cbz",
            SourceFingerprint: "abc123",
            EngineIdentity: null,
            CreatedAtUtc: DateTime.UtcNow
        );
        await _stagingStore.WriteUpscaleStageAsync("fin-42", stage, ct);
        var scope = new TaskExecutionScope(1, 2, 1, "local", "fin-42");

        TaskOutcome outcome = await finalizeHandler.ExecuteAsync(
            new FinalizeUpscaleTask(42, 7, "Chapter 42"),
            scope,
            ct
        );

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _upscaleExecutor
            .Received(1)
            .PublishStagedOutputAsync(
                Arg.Is<DurableUpscaleStage>(s => s.StagedArchivePath == "/tmp/staged-42.cbz"),
                ct
            );
        Assert.False(Directory.Exists(_stagingStore.GetStagingDirectory("fin-42")));
    }

    [Fact]
    public async Task FinalizeUpscaleHandler_WithNullStagedArchive_SkipsPublishAndDeletesStaging()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var finalizeHandler = new FinalizeUpscaleHandler(_upscaleExecutor, _stagingStore);
        var stage = new DurableUpscaleStage(
            ChapterId: 43,
            UpscalerProfileId: 7,
            UpdateIfProfileNew: false,
            StagedArchivePath: null,
            SourceFingerprint: null,
            EngineIdentity: null,
            CreatedAtUtc: DateTime.UtcNow
        );
        await _stagingStore.WriteUpscaleStageAsync("fin-43", stage, ct);
        var scope = new TaskExecutionScope(1, 2, 1, "local", "fin-43");

        TaskOutcome outcome = await finalizeHandler.ExecuteAsync(
            new FinalizeUpscaleTask(43, 7, "Chapter 43"),
            scope,
            ct
        );

        Assert.IsType<TaskOutcome.CompletedOutcome>(outcome);
        await _upscaleExecutor
            .DidNotReceive()
            .PublishStagedOutputAsync(Arg.Any<DurableUpscaleStage>(), ct);
        Assert.False(Directory.Exists(_stagingStore.GetStagingDirectory("fin-43")));
    }

    [Fact]
    public async Task FinalizeUpscaleHandler_WhenPublishThrows_PreservesStagingForRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var finalizeHandler = new FinalizeUpscaleHandler(_upscaleExecutor, _stagingStore);
        var stage = new DurableUpscaleStage(
            ChapterId: 44,
            UpscalerProfileId: 7,
            UpdateIfProfileNew: false,
            StagedArchivePath: "/tmp/staged-44.cbz",
            SourceFingerprint: "def456",
            EngineIdentity: null,
            CreatedAtUtc: DateTime.UtcNow
        );
        await _stagingStore.WriteUpscaleStageAsync("fin-44", stage, ct);
        _upscaleExecutor
            .PublishStagedOutputAsync(Arg.Any<DurableUpscaleStage>(), ct)
            .Returns(Task.FromException(new IOException("publish failed")));
        var scope = new TaskExecutionScope(1, 2, 1, "local", "fin-44");

        await Assert.ThrowsAsync<IOException>(() =>
            finalizeHandler.ExecuteAsync(new FinalizeUpscaleTask(44, 7, "Chapter 44"), scope, ct)
        );

        Assert.True(Directory.Exists(_stagingStore.GetStagingDirectory("fin-44")));
    }
}
