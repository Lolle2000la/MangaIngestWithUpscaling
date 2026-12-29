using MangaIngestWithUpscaling.RemoteWorker.Background;
using MangaIngestWithUpscaling.RemoteWorker.Configuration;
using MangaIngestWithUpscaling.Shared.Configuration;
using Microsoft.Extensions.Options;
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
    public void ApplyServerSettings_AppliesTuningOverrides_AndRevertsClearedFieldsToBaseline()
    {
        var config = new UpscalerConfig
        {
            PageLookahead = 12,
            PageGrouping = true,
            TileSize = 0,
            VramUtilizationFraction = 0.8,
            UseFp16 = true,
            MaxCachedSessions = 2,
            AvifEncoder = AvifEncoder.Auto,
            AvifGpuChroma = AvifGpuChroma.Auto,
        };
        var state = new WorkerRuntimeSettingsState(upscalerConfig: Options.Create(config));

        var overridden = new WorkerEffectiveSettingsDto
        {
            PageLookahead = 4,
            PageGrouping = false,
            TileSize = 512,
            VramUtilizationFraction = 0.5,
            UseFp16 = false,
            MaxCachedSessions = 1,
            AvifEncoder = AvifEncoder.NetVips,
            AvifGpuChroma = AvifGpuChroma.Yuv420,
        };
        string json1 = WorkerEffectiveSettingsDto.ToJson(overridden);
        state.ApplyServerSettings(json1, WorkerEffectiveSettingsDto.ComputeHash(json1));

        Assert.Equal(4, config.PageLookahead);
        Assert.False(config.PageGrouping);
        Assert.Equal(512, config.TileSize);
        Assert.Equal(0.5, config.VramUtilizationFraction);
        Assert.False(config.UseFp16);
        Assert.Equal(1, config.MaxCachedSessions);
        Assert.Equal(AvifEncoder.NetVips, config.AvifEncoder);
        Assert.Equal(AvifGpuChroma.Yuv420, config.AvifGpuChroma);

        // Clearing overrides back to null restores the deployment baseline values.
        var cleared = new WorkerEffectiveSettingsDto();
        string json2 = WorkerEffectiveSettingsDto.ToJson(cleared);
        state.ApplyServerSettings(json2, WorkerEffectiveSettingsDto.ComputeHash(json2));

        Assert.Equal(12, config.PageLookahead);
        Assert.True(config.PageGrouping);
        Assert.Equal(0, config.TileSize);
        Assert.Equal(0.8, config.VramUtilizationFraction);
        Assert.True(config.UseFp16);
        Assert.Equal(2, config.MaxCachedSessions);
        Assert.Equal(AvifEncoder.Auto, config.AvifEncoder);
        Assert.Equal(AvifGpuChroma.Auto, config.AvifGpuChroma);
    }

    [Fact]
    public void ApplyServerSettings_MalformedOrEmptyJson_PreservesExistingStateAndPause()
    {
        var state = new WorkerRuntimeSettingsState();
        var initial = new WorkerEffectiveSettingsDto { IsPaused = true, TileSize = 256 };
        string json = WorkerEffectiveSettingsDto.ToJson(initial);
        string hash = WorkerEffectiveSettingsDto.ComputeHash(json);
        state.ApplyServerSettings(json, hash);

        int changedCount = 0;
        state.SettingsChanged += () => changedCount++;

        state.ApplyServerSettings("{not-valid-json", "bad-hash-1");
        state.ApplyServerSettings("", "bad-hash-2");
        state.ApplyServerSettings(null, "bad-hash-3");

        Assert.Equal(0, changedCount);
        Assert.Equal(hash, state.CurrentHash);
        Assert.True(state.IsPauseRequested);
        Assert.Equal(256, state.Current?.TileSize);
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
