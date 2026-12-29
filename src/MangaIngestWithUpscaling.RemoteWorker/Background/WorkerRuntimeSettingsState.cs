using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.RemoteWorker.Background;

/// <summary>
///     Thread-safe singleton holding the latest server-pushed worker runtime settings and pause state.
/// </summary>
public sealed class WorkerRuntimeSettingsState
{
    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly UpscalerConfig? _upscalerConfig;
    private readonly WorkerEffectiveSettingsDto? _tuningBaseline;

    public WorkerRuntimeSettingsState(
        TimeProvider? timeProvider = null,
        IOptions<UpscalerConfig>? upscalerConfig = null
    )
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _upscalerConfig = upscalerConfig?.Value;
        _tuningBaseline = _upscalerConfig is not null
            ? WorkerEffectiveSettingsDto.CaptureTuningBaseline(_upscalerConfig)
            : null;
    }

    public WorkerEffectiveSettingsDto? Current { get; private set; }

    public string? CurrentHash { get; private set; }

    public bool IsPauseRequested { get; private set; }

    public event Action? SettingsChanged;

    public void SetPauseRequested(bool paused)
    {
        lock (_lock)
        {
            IsPauseRequested = paused;
        }
    }

    public void ApplyServerSettings(string? json, string? hash)
    {
        Action? handler;
        lock (_lock)
        {
            if (
                !string.IsNullOrEmpty(hash)
                && string.Equals(hash, CurrentHash, StringComparison.Ordinal)
            )
            {
                return;
            }

            var dto = WorkerEffectiveSettingsDto.FromJson(json);
            if (dto is null)
            {
                // Ignore empty or malformed payloads so a transient bad frame cannot wipe current
                // settings or accidentally clear IsPauseRequested.
                return;
            }

            Current = dto;
            CurrentHash = hash;
            IsPauseRequested = dto.IsPaused;
            if (_upscalerConfig is not null && _tuningBaseline is not null)
            {
                dto.ApplyTuningTo(_upscalerConfig, _tuningBaseline);
            }

            handler = SettingsChanged;
        }

        handler?.Invoke();
    }

    public bool IsQuietNow(QuietHoursConfig fallbackConfig)
    {
        QuietHoursConfig config;
        lock (_lock)
        {
            config = Current?.QuietHours ?? fallbackConfig;
        }

        var gate = new QuietHoursGate(Options.Create(config), _timeProvider);
        return gate.Current.IsQuiet;
    }
}
