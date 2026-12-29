using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     In-memory cached, DB-persisted settings service for global scheduler switches and
///     per-worker scheduling/runtime overrides.
/// </summary>
public sealed class WorkerSettingsService(
    IServiceScopeFactory scopeFactory,
    ILogger<WorkerSettingsService> logger,
    IQuietHoursGate? fallbackQuietHours = null
)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _lock = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _loaded;

    private GlobalSchedulerSettings _global = new() { Id = 1 };
    private readonly Dictionary<string, WorkerSettings> _workers = new(StringComparer.Ordinal);

    public event Action? SettingsChanged;

    public bool PauseAllMlWorkers
    {
        get
        {
            lock (_lock)
            {
                return _global.PauseAllMlWorkers;
            }
        }
    }

    public bool GlobalManualJobsBypassQuietHours
    {
        get
        {
            lock (_lock)
            {
                return _global.ManualJobsBypassQuietHours;
            }
        }
    }

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _loaded))
        {
            return;
        }

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            using IServiceScope scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            GlobalSchedulerSettings? global = await db
                .GlobalSchedulerSettings.AsNoTracking()
                .FirstOrDefaultAsync(g => g.Id == 1, cancellationToken)
                .ConfigureAwait(false);

            List<WorkerSettings> rows = await db
                .WorkerSettings.AsNoTracking()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            lock (_lock)
            {
                _global = global ?? new GlobalSchedulerSettings { Id = 1 };
                _workers.Clear();
                foreach (WorkerSettings row in rows)
                {
                    _workers[row.WorkerId] = Clone(row);
                }

                _loaded = true;
            }
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public bool IsPauseRequested(string workerId)
    {
        lock (_lock)
        {
            if (_global.PauseAllMlWorkers)
            {
                return true;
            }

            return _workers.TryGetValue(workerId, out WorkerSettings? ws) && ws.IsPaused;
        }
    }

    public WorkerSettings? TryGetWorkerSettings(string workerId)
    {
        lock (_lock)
        {
            return _workers.TryGetValue(workerId, out WorkerSettings? ws) ? Clone(ws) : null;
        }
    }

    public IReadOnlyList<WorkerSettings> GetAllWorkerSettings()
    {
        lock (_lock)
        {
            return _workers.Values.Select(Clone).ToList();
        }
    }

    public IReadOnlySet<string> GetDisabledCapabilities(string workerId)
    {
        string? json;
        lock (_lock)
        {
            json = _workers.TryGetValue(workerId, out WorkerSettings? ws)
                ? ws.DisabledCapabilitiesJson
                : null;
        }

        return ParseDisabledCapabilities(json);
    }

    public QuietHoursConfig? GetQuietHoursOverride(string workerId)
    {
        string? json;
        lock (_lock)
        {
            json = _workers.TryGetValue(workerId, out WorkerSettings? ws)
                ? ws.QuietHoursJson
                : null;
        }

        return ParseQuietHours(json);
    }

    public bool IsQuietNowForWorker(string workerId, string? jobOrigin)
    {
        bool globalBypass;
        bool workerBypass;
        string? quietJson;
        lock (_lock)
        {
            globalBypass = _global.ManualJobsBypassQuietHours;
            if (_workers.TryGetValue(workerId, out WorkerSettings? ws))
            {
                workerBypass = ws.ManualJobsBypassQuietHours;
                quietJson = ws.QuietHoursJson;
            }
            else
            {
                workerBypass = false;
                quietJson = null;
            }
        }

        if (TaskJob.IsManualOrigin(jobOrigin) && (globalBypass || workerBypass))
        {
            return false;
        }

        QuietHoursConfig? overrideConfig = ParseQuietHours(quietJson);
        if (overrideConfig is not null)
        {
            return IsQuietConfigActiveNow(overrideConfig);
        }

        return fallbackQuietHours?.Current.IsQuiet ?? false;
    }

    public WorkerEffectiveSettingsDto BuildEffectiveSettings(string workerId)
    {
        bool globalPause;
        bool globalBypass;
        WorkerSettings? ws;
        lock (_lock)
        {
            globalPause = _global.PauseAllMlWorkers;
            globalBypass = _global.ManualJobsBypassQuietHours;
            ws = _workers.TryGetValue(workerId, out WorkerSettings? existing)
                ? Clone(existing)
                : null;
        }

        return new WorkerEffectiveSettingsDto
        {
            IsPaused = globalPause || (ws?.IsPaused ?? false),
            ManualJobsBypassQuietHours = globalBypass || (ws?.ManualJobsBypassQuietHours ?? false),
            QuietHours = ParseQuietHours(ws?.QuietHoursJson),
            DisabledCapabilities = ParseDisabledCapabilities(ws?.DisabledCapabilitiesJson).ToList(),
            PageLookahead = ws?.PageLookahead,
            PageGrouping = ws?.PageGrouping,
            TileSize = ws?.TileSize,
            VramUtilizationFraction = ws?.VramUtilizationFraction,
            UseFp16 = ws?.UseFp16,
            MaxCachedSessions = ws?.MaxCachedSessions,
            AvifEncoder = ws?.AvifEncoder,
            AvifGpuChroma = ws?.AvifGpuChroma,
        };
    }

    public (string Json, string Hash) BuildEffectiveSettingsPayload(string workerId)
    {
        WorkerEffectiveSettingsDto dto = BuildEffectiveSettings(workerId);
        string json = WorkerEffectiveSettingsDto.ToJson(dto);
        return (json, WorkerEffectiveSettingsDto.ComputeHash(json));
    }

    public async Task RecordWorkerHeartbeatAsync(
        string workerId,
        string? displayName,
        bool isEphemeral,
        CancellationToken cancellationToken = default
    )
    {
        bool shouldNotify = false;
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            WorkerSettings? entity = await db
                .WorkerSettings.FirstOrDefaultAsync(w => w.WorkerId == workerId, cancellationToken)
                .ConfigureAwait(false);

            DateTime now = DateTime.UtcNow;
            if (entity is null)
            {
                entity = new WorkerSettings
                {
                    WorkerId = workerId,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? workerId : displayName,
                    IsEphemeral = isEphemeral,
                    LastSeenUtc = now,
                };
                db.WorkerSettings.Add(entity);
                shouldNotify = true;
            }
            else
            {
                // Preserve user-customized display names; only seed from the worker's reported
                // hostname when no display name has been stored yet.
                if (
                    !string.IsNullOrWhiteSpace(displayName)
                    && string.IsNullOrWhiteSpace(entity.DisplayName)
                )
                {
                    entity.DisplayName = displayName;
                    shouldNotify = true;
                }

                if (entity.IsEphemeral != isEphemeral)
                {
                    entity.IsEphemeral = isEphemeral;
                    shouldNotify = true;
                }

                entity.LastSeenUtc = now;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                _workers[workerId] = Clone(entity);
            }
        }

        if (shouldNotify)
        {
            SettingsChanged?.Invoke();
        }
    }

    public async Task SetWorkerPausedAsync(
        string workerId,
        bool isPaused,
        CancellationToken cancellationToken = default
    )
    {
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            WorkerSettings? entity = await db
                .WorkerSettings.FirstOrDefaultAsync(w => w.WorkerId == workerId, cancellationToken)
                .ConfigureAwait(false);

            if (entity is null)
            {
                entity = new WorkerSettings
                {
                    WorkerId = workerId,
                    DisplayName = workerId,
                    IsPaused = isPaused,
                };
                db.WorkerSettings.Add(entity);
            }
            else
            {
                entity.IsPaused = isPaused;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                _workers[workerId] = Clone(entity);
            }
        }

        SettingsChanged?.Invoke();
    }

    public async Task SetGlobalMlPausedAsync(
        bool isPaused,
        CancellationToken cancellationToken = default
    )
    {
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            GlobalSchedulerSettings? entity = await db
                .GlobalSchedulerSettings.FirstOrDefaultAsync(g => g.Id == 1, cancellationToken)
                .ConfigureAwait(false);

            if (entity is null)
            {
                entity = new GlobalSchedulerSettings { Id = 1, PauseAllMlWorkers = isPaused };
                db.GlobalSchedulerSettings.Add(entity);
            }
            else
            {
                entity.PauseAllMlWorkers = isPaused;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                _global = new GlobalSchedulerSettings
                {
                    Id = entity.Id,
                    PauseAllMlWorkers = entity.PauseAllMlWorkers,
                    ManualJobsBypassQuietHours = entity.ManualJobsBypassQuietHours,
                    ModifiedAt = entity.ModifiedAt,
                };
            }
        }

        SettingsChanged?.Invoke();
    }

    public async Task SetGlobalManualBypassAsync(
        bool bypass,
        CancellationToken cancellationToken = default
    )
    {
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            GlobalSchedulerSettings? entity = await db
                .GlobalSchedulerSettings.FirstOrDefaultAsync(g => g.Id == 1, cancellationToken)
                .ConfigureAwait(false);

            if (entity is null)
            {
                entity = new GlobalSchedulerSettings
                {
                    Id = 1,
                    ManualJobsBypassQuietHours = bypass,
                };
                db.GlobalSchedulerSettings.Add(entity);
            }
            else
            {
                entity.ManualJobsBypassQuietHours = bypass;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                _global = new GlobalSchedulerSettings
                {
                    Id = entity.Id,
                    PauseAllMlWorkers = entity.PauseAllMlWorkers,
                    ManualJobsBypassQuietHours = entity.ManualJobsBypassQuietHours,
                    ModifiedAt = entity.ModifiedAt,
                };
            }
        }

        SettingsChanged?.Invoke();
    }

    public async Task SaveWorkerSettingsAsync(
        WorkerSettings updated,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(updated);
        ArgumentException.ThrowIfNullOrWhiteSpace(updated.WorkerId);

        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            WorkerSettings? entity = await db
                .WorkerSettings.FirstOrDefaultAsync(
                    w => w.WorkerId == updated.WorkerId,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (entity is null)
            {
                entity = Clone(updated);
                db.WorkerSettings.Add(entity);
            }
            else
            {
                entity.DisplayName = updated.DisplayName;
                entity.IsEphemeral = updated.IsEphemeral;
                entity.IsPaused = updated.IsPaused;
                entity.ManualJobsBypassQuietHours = updated.ManualJobsBypassQuietHours;
                entity.QuietHoursJson = updated.QuietHoursJson;
                entity.DisabledCapabilitiesJson = updated.DisabledCapabilitiesJson;
                entity.PageLookahead = updated.PageLookahead;
                entity.PageGrouping = updated.PageGrouping;
                entity.TileSize = updated.TileSize;
                entity.VramUtilizationFraction = updated.VramUtilizationFraction;
                entity.UseFp16 = updated.UseFp16;
                entity.MaxCachedSessions = updated.MaxCachedSessions;
                entity.AvifEncoder = updated.AvifEncoder;
                entity.AvifGpuChroma = updated.AvifGpuChroma;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                _workers[entity.WorkerId] = Clone(entity);
            }
        }

        SettingsChanged?.Invoke();
    }

    public async Task RemoveWorkerAsync(
        string workerId,
        CancellationToken cancellationToken = default
    )
    {
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            WorkerSettings? entity = await db
                .WorkerSettings.FirstOrDefaultAsync(w => w.WorkerId == workerId, cancellationToken)
                .ConfigureAwait(false);

            if (entity is not null)
            {
                db.WorkerSettings.Remove(entity);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        bool removed;
        lock (_lock)
        {
            removed = _workers.Remove(workerId);
        }

        if (removed)
        {
            SettingsChanged?.Invoke();
        }
    }

    public async Task HandleWorkerRemovedAsync(
        string workerId,
        bool isEphemeral,
        CancellationToken cancellationToken = default,
        Func<bool>? isStillOnline = null
    )
    {
        if (!isEphemeral || isStillOnline?.Invoke() == true)
        {
            return;
        }

        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            WorkerSettings? entity = await db
                .WorkerSettings.FirstOrDefaultAsync(w => w.WorkerId == workerId, cancellationToken)
                .ConfigureAwait(false);

            if (entity is null || isStillOnline?.Invoke() == true)
            {
                return;
            }

            db.WorkerSettings.Remove(entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            bool removed;
            lock (_lock)
            {
                removed = _workers.Remove(workerId);
            }

            if (removed)
            {
                SettingsChanged?.Invoke();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to remove ephemeral worker settings for {WorkerId}.",
                workerId
            );
        }
    }

    private static IReadOnlySet<string> ParseDisabledCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            List<string>? list = JsonSerializer.Deserialize<List<string>>(json, JsonOptions);
            return list is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(
                    list.Where(s => !string.IsNullOrWhiteSpace(s)),
                    StringComparer.Ordinal
                );
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private static QuietHoursConfig? ParseQuietHours(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<QuietHoursConfig>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsQuietConfigActiveNow(QuietHoursConfig config)
    {
        TimeZoneInfo zone;
        try
        {
            zone = string.IsNullOrWhiteSpace(config.TimeZone)
                ? TimeZoneInfo.Local
                : TimeZoneInfo.FindSystemTimeZoneById(config.TimeZone);
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }

        DateTime localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        return config.IsActive(localNow.DayOfWeek, localNow.TimeOfDay);
    }

    private static WorkerSettings Clone(WorkerSettings s) =>
        new()
        {
            Id = s.Id,
            WorkerId = s.WorkerId,
            DisplayName = s.DisplayName,
            IsEphemeral = s.IsEphemeral,
            IsPaused = s.IsPaused,
            ManualJobsBypassQuietHours = s.ManualJobsBypassQuietHours,
            QuietHoursJson = s.QuietHoursJson,
            DisabledCapabilitiesJson = s.DisabledCapabilitiesJson,
            PageLookahead = s.PageLookahead,
            PageGrouping = s.PageGrouping,
            TileSize = s.TileSize,
            VramUtilizationFraction = s.VramUtilizationFraction,
            UseFp16 = s.UseFp16,
            MaxCachedSessions = s.MaxCachedSessions,
            AvifEncoder = s.AvifEncoder,
            AvifGpuChroma = s.AvifGpuChroma,
            LastSeenUtc = s.LastSeenUtc,
            CreatedAt = s.CreatedAt,
            ModifiedAt = s.ModifiedAt,
        };
}
