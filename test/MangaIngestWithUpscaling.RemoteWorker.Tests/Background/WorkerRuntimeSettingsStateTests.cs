using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.RemoteWorker.Configuration;
using MangaIngestWithUpscaling.Shared.Configuration;
using Xunit;

namespace MangaIngestWithUpscaling.RemoteWorker.Tests.Background;

public class WorkerRuntimeSettingsStateTests
{
    [Fact]
    public void ApplyServerSettings_UpdatesStateAndFiresEvent_AndIgnoresDuplicateHash()
    {
        var state = new WorkerRuntimeSettingsState();
        int changedCount = 0;
        state.SettingsChanged += () => changedCount++;

        var dto = new WorkerEffectiveSettingsDto
        {
            IsPaused = true,
            ManualJobsBypassQuietHours = true,
            DisabledCapabilities = ["ml.upscale"],
            TileSize = 512,
        };
        string json = WorkerEffectiveSettingsDto.ToJson(dto);
        string hash = WorkerEffectiveSettingsDto.ComputeHash(json);

        state.ApplyServerSettings(json, hash);

        Assert.NotNull(state.Current);
        Assert.Equal(hash, state.CurrentHash);
        Assert.True(state.IsPauseRequested);
        Assert.Equal(512, state.Current.TileSize);
        Assert.Equal(1, changedCount);

        // Duplicate matching hash is ignored and does not re-fire SettingsChanged.
        state.ApplyServerSettings(json, hash);

        Assert.Equal(1, changedCount);
        Assert.Equal(hash, state.CurrentHash);
        Assert.True(state.IsPauseRequested);
    }

    [Fact]
    public void WorkerConfig_ResolveWorkerId_ReturnsTrimmedValueOrMachineName()
    {
        var configured = new WorkerConfig { WorkerId = "  gpu-node-01  " };
        Assert.Equal("gpu-node-01", configured.ResolveWorkerId());

        var blank = new WorkerConfig { WorkerId = "   " };
        Assert.Equal(Environment.MachineName, blank.ResolveWorkerId());

        var unset = new WorkerConfig { WorkerId = null };
        Assert.Equal(Environment.MachineName, unset.ResolveWorkerId());
    }
}
