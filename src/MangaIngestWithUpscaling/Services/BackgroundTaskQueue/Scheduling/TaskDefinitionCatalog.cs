using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Shared.Services.Analysis;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Single authoritative catalog mapping each task payload type to its
///     <see cref="ITaskDefinition" /> metadata (locality, capabilities, slot policy, spool role,
///     locks, dedup key, retry budget, and cancellability defaults).
/// </summary>
public sealed class TaskDefinitionCatalog
{
    private readonly Dictionary<Type, ITaskDefinition> _byType = new();
    private readonly Dictionary<string, ITaskDefinition> _byName = new(StringComparer.Ordinal);

    public TaskDefinitionCatalog(IEnumerable<ITaskDefinition>? definitions = null)
    {
        RegisterBuiltIns();
        if (definitions is not null)
        {
            foreach (ITaskDefinition definition in definitions)
            {
                Register(definition);
            }
        }
    }

    public void Register(ITaskDefinition definition)
    {
        _byType[definition.PayloadType] = definition;
        _byName[definition.TaskType] = definition;
    }

    public ITaskDefinition GetFor(BaseTask payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (_byType.TryGetValue(payload.GetType(), out ITaskDefinition? def))
        {
            return def;
        }

        return FallbackDefinition.Instance;
    }

    public ITaskDefinition? TryGetByTaskType(string taskType) =>
        _byName.TryGetValue(taskType, out ITaskDefinition? def) ? def : null;

    public IReadOnlyCollection<ITaskDefinition> All => _byType.Values;

    private void RegisterBuiltIns()
    {
        Register(new UpscaleTaskDefinition());
        Register(new RepairUpscaleTaskDefinition());
        Register(new DetectSplitCandidatesTaskDefinition());
        Register(new ApplySplitsTaskDefinition());
        Register(new RenameUpscaledChaptersSeriesTaskDefinition());
        Register(new MergeMangaTaskDefinition());
        Register(new RenameMangaTaskDefinition());
        Register(new DeleteMangaTaskDefinition());
        Register(new ScanIngestTaskDefinition());
        Register(new LibraryIntegrityCheckTaskDefinition());
        Register(new ApplyImageFiltersTaskDefinition());
        Register(new UpdatePerceptualHashesTaskDefinition());
        Register(new LoggingTaskDefinition());
        Register(new PrepareRepairTaskDefinition());
        Register(new UpscalePagesTaskDefinition());
        Register(new CommitRepairTaskDefinition());
        Register(new FinalizeUpscaleTaskDefinition());
    }

    private sealed class FallbackDefinition : ITaskDefinition
    {
        public static readonly FallbackDefinition Instance = new();
        public Type PayloadType => typeof(BaseTask);
        public string TaskType => nameof(BaseTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 0;

        public IReadOnlyCollection<string> GetRequiredCapabilities(BaseTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(BaseTask payload) =>
            payload
                .GetResourceKeys()
                .Where(k => k.Id > 0)
                .Select(k => new TaskLockRequest(ToScopeKind(k.Kind), k.Id, TaskLockMode.Exclusive))
                .ToList();

        public string? GetDedupKey(BaseTask payload) => null;

        public string? GetGroupKey(BaseTask payload) => null;

        internal static TaskLockScopeKind ToScopeKind(TaskResourceKind kind) =>
            kind switch
            {
                TaskResourceKind.Library => TaskLockScopeKind.Library,
                TaskResourceKind.Manga => TaskLockScopeKind.Manga,
                _ => TaskLockScopeKind.Chapter,
            };
    }

    private sealed class UpscaleTaskDefinition : ITaskDefinition<UpscaleTask>
    {
        public string TaskType => nameof(UpscaleTask);
        public TaskLocality Locality => TaskLocality.RemoteAllowed;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.Producer;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 3;

        public IReadOnlyCollection<string> GetRequiredCapabilities(UpscaleTask payload) =>
            [TaskCapabilities.MlUpscale];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(UpscaleTask payload) =>
            payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];

        public string? GetDedupKey(UpscaleTask payload) =>
            payload.ChapterId > 0 ? $"upscale:ch:{payload.ChapterId}" : null;
    }

    private sealed class RepairUpscaleTaskDefinition : ITaskDefinition<RepairUpscaleTask>
    {
        public string TaskType => nameof(RepairUpscaleTask);
        public TaskLocality Locality => TaskLocality.RemoteAllowed;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.Producer;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 3;

        public IReadOnlyCollection<string> GetRequiredCapabilities(RepairUpscaleTask payload) =>
            [TaskCapabilities.MlUpscale];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(RepairUpscaleTask payload) =>
            payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];

        public string? GetDedupKey(RepairUpscaleTask payload) =>
            payload.ChapterId > 0 ? $"repair:ch:{payload.ChapterId}" : null;
    }

    private sealed class DetectSplitCandidatesTaskDefinition
        : ITaskDefinition<DetectSplitCandidatesTask>
    {
        public string TaskType => nameof(DetectSplitCandidatesTask);
        public TaskLocality Locality => TaskLocality.RemoteAllowed;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 1;

        public IReadOnlyCollection<string> GetRequiredCapabilities(
            DetectSplitCandidatesTask payload
        ) =>
            [
                TaskCapabilities.MlSplitDetect,
                TaskCapabilities.DetectorVersion(
                    payload.DetectorVersion > 0
                        ? payload.DetectorVersion
                        : SplitDetectionService.CURRENT_DETECTOR_VERSION
                ),
            ];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(DetectSplitCandidatesTask payload) =>
            payload.ChapterId > 0
                ? [TaskLockRequest.Chapter(payload.ChapterId, TaskLockMode.Shared)]
                : [];

        public string? GetDedupKey(DetectSplitCandidatesTask payload) =>
            payload.ChapterId > 0 ? $"split-detect:ch:{payload.ChapterId}" : null;
    }

    private sealed class ApplySplitsTaskDefinition : ITaskDefinition<ApplySplitsTask>
    {
        public string TaskType => nameof(ApplySplitsTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 0;

        public IReadOnlyCollection<string> GetRequiredCapabilities(ApplySplitsTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(ApplySplitsTask payload) =>
            payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];

        public string? GetDedupKey(ApplySplitsTask payload) =>
            payload.ChapterId > 0 ? $"split-apply:ch:{payload.ChapterId}" : null;
    }

    private sealed class RenameUpscaledChaptersSeriesTaskDefinition
        : ITaskDefinition<RenameUpscaledChaptersSeriesTask>
    {
        public string TaskType => nameof(RenameUpscaledChaptersSeriesTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 0;

        public IReadOnlyCollection<string> GetRequiredCapabilities(
            RenameUpscaledChaptersSeriesTask payload
        ) => [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(
            RenameUpscaledChaptersSeriesTask payload
        ) => payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];
    }

    private sealed class MergeMangaTaskDefinition : ITaskDefinition<MergeMangaTask>
    {
        public string TaskType => nameof(MergeMangaTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => false;
        public int DefaultMaxRetries => 0;

        public IReadOnlyCollection<string> GetRequiredCapabilities(MergeMangaTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(MergeMangaTask payload) =>
            payload
                .GetResourceKeys()
                .Where(k => k.Kind == TaskResourceKind.Manga && k.Id > 0)
                .Select(k => TaskLockRequest.Manga(k.Id))
                .ToList();
    }

    private sealed class RenameMangaTaskDefinition : ITaskDefinition<RenameMangaTask>
    {
        public string TaskType => nameof(RenameMangaTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 2;

        public IReadOnlyCollection<string> GetRequiredCapabilities(RenameMangaTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(RenameMangaTask payload) =>
            payload.MangaId > 0 ? [TaskLockRequest.Manga(payload.MangaId)] : [];
    }

    private sealed class DeleteMangaTaskDefinition : ITaskDefinition<DeleteMangaTask>
    {
        public string TaskType => nameof(DeleteMangaTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => false;
        public int DefaultMaxRetries => 5;

        public IReadOnlyCollection<string> GetRequiredCapabilities(DeleteMangaTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(DeleteMangaTask payload) =>
            payload.MangaId > 0 ? [TaskLockRequest.Manga(payload.MangaId)] : [];
    }

    private sealed class ScanIngestTaskDefinition : ITaskDefinition<ScanIngestTask>
    {
        public string TaskType => nameof(ScanIngestTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Heavy;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 3;

        public IReadOnlyCollection<string> GetRequiredCapabilities(ScanIngestTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(ScanIngestTask payload) =>
            payload.LibraryId > 0 ? [TaskLockRequest.Ingest(payload.LibraryId)] : [];

        public string? GetDedupKey(ScanIngestTask payload) =>
            payload.LibraryId > 0 ? $"ingest:lib:{payload.LibraryId}" : null;
    }

    private sealed class LibraryIntegrityCheckTaskDefinition
        : ITaskDefinition<LibraryIntegrityCheckTask>
    {
        public string TaskType => nameof(LibraryIntegrityCheckTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Heavy;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 0;

        public IReadOnlyCollection<string> GetRequiredCapabilities(
            LibraryIntegrityCheckTask payload
        ) => [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(LibraryIntegrityCheckTask payload) =>
            payload.LibraryId > 0 ? [TaskLockRequest.Integrity(payload.LibraryId)] : [];

        public string? GetDedupKey(LibraryIntegrityCheckTask payload) =>
            payload.LibraryId > 0 ? $"integrity:lib:{payload.LibraryId}" : null;
    }

    private sealed class ApplyImageFiltersTaskDefinition : ITaskDefinition<ApplyImageFiltersTask>
    {
        public string TaskType => nameof(ApplyImageFiltersTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Heavy;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 0;

        public IReadOnlyCollection<string> GetRequiredCapabilities(ApplyImageFiltersTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(ApplyImageFiltersTask payload) =>
            payload.LibraryId > 0 ? [TaskLockRequest.ImageFilters(payload.LibraryId)] : [];

        public string? GetDedupKey(ApplyImageFiltersTask payload) =>
            payload.LibraryId > 0 ? $"image-filters:lib:{payload.LibraryId}" : null;
    }

    private sealed class UpdatePerceptualHashesTaskDefinition
        : ITaskDefinition<UpdatePerceptualHashesTask>
    {
        public string TaskType => nameof(UpdatePerceptualHashesTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Heavy;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 0;

        public IReadOnlyCollection<string> GetRequiredCapabilities(
            UpdatePerceptualHashesTask payload
        ) => [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(UpdatePerceptualHashesTask payload) =>
            [TaskLockRequest.PerceptualHashMigration()];

        public string? GetDedupKey(UpdatePerceptualHashesTask payload) =>
            "perceptual-hash-migration";
    }

    private sealed class LoggingTaskDefinition : ITaskDefinition<LoggingTask>
    {
        public string TaskType => nameof(LoggingTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.None;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 1;

        public IReadOnlyCollection<string> GetRequiredCapabilities(LoggingTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(LoggingTask payload) => [];
    }

    private sealed class PrepareRepairTaskDefinition : ITaskDefinition<PrepareRepairTask>
    {
        public string TaskType => nameof(PrepareRepairTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.Producer;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 3;

        public IReadOnlyCollection<string> GetRequiredCapabilities(PrepareRepairTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(PrepareRepairTask payload) =>
            payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];

        public string? GetDedupKey(PrepareRepairTask payload) =>
            payload.ChapterId > 0 ? $"repair-prep:ch:{payload.ChapterId}" : null;
    }

    private sealed class UpscalePagesTaskDefinition : ITaskDefinition<UpscalePagesTask>
    {
        public string TaskType => nameof(UpscalePagesTask);
        public TaskLocality Locality => TaskLocality.RemoteAllowed;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.Producer;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => true;
        public int DefaultMaxRetries => 3;

        public IReadOnlyCollection<string> GetRequiredCapabilities(UpscalePagesTask payload) =>
            [TaskCapabilities.MlUpscale];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(UpscalePagesTask payload) =>
            payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];
    }

    private sealed class CommitRepairTaskDefinition : ITaskDefinition<CommitRepairTask>
    {
        public string TaskType => nameof(CommitRepairTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.Consumer;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => false;
        public int DefaultMaxRetries => 2;

        public IReadOnlyCollection<string> GetRequiredCapabilities(CommitRepairTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(CommitRepairTask payload) =>
            payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];
    }

    private sealed class FinalizeUpscaleTaskDefinition : ITaskDefinition<FinalizeUpscaleTask>
    {
        public string TaskType => nameof(FinalizeUpscaleTask);
        public TaskLocality Locality => TaskLocality.LocalOnly;
        public TaskSlotPolicy SlotPolicy => TaskSlotPolicy.Light;
        public SpoolRole SpoolRole => SpoolRole.Consumer;
        public bool DefaultIsCancellablePending => true;
        public bool DefaultIsCancellableRunning => false;
        public int DefaultMaxRetries => 1;

        public IReadOnlyCollection<string> GetRequiredCapabilities(FinalizeUpscaleTask payload) =>
            [TaskCapabilities.LocalIo];

        public IReadOnlyCollection<TaskLockRequest> GetLocks(FinalizeUpscaleTask payload) =>
            payload.ChapterId > 0 ? [TaskLockRequest.Chapter(payload.ChapterId)] : [];
    }
}
