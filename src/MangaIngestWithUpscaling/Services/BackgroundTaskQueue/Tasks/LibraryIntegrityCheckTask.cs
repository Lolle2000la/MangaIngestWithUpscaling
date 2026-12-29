using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

public class LibraryIntegrityCheckTask : BaseTask
{
    public LibraryIntegrityCheckTask() { }

    public LibraryIntegrityCheckTask(Library library)
    {
        LibraryName = library.Name;
        LibraryId = library.Id;
    }

    public string LibraryName { get; set; } = string.Empty;

    public int LibraryId { get; set; }

    /// <summary>
    ///     Contiguous low-water mark chapter ID: every chapter with an ID less than or equal to
    ///     this value has completed in an earlier or ongoing run.
    /// </summary>
    public int? LastCompletedChapterId { get; set; }

    /// <summary>
    ///     When <c>true</c>, the chapter verification phase already finished and resumption skips
    ///     directly to the orphan scan and completion.
    /// </summary>
    public bool ChaptersPhaseCompleted { get; set; }

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var integrityChecker = services.GetRequiredService<ILibraryIntegrityChecker>();
        var dbContext = services.GetRequiredService<ApplicationDbContext>();
        var localizer = services.GetRequiredService<IStringLocalizer<LibraryIntegrityCheckTask>>();
        var taskPersistence = services.GetService<ITaskPersistenceService>();
        var logger = services.GetService<ILogger<LibraryIntegrityCheckTask>>();

        var library = await dbContext
            .Libraries.Include(l => l.MangaSeries)
                .ThenInclude(m => m.Chapters)
                    .ThenInclude(c => c.UpscalerProfile)
            .Include(l => l.UpscalerProfile)
            .FirstOrDefaultAsync(l => l.Id == LibraryId, cancellationToken);

        if (library == null)
        {
            throw new InvalidOperationException(localizer["Error_LibraryNotFound", LibraryId]);
        }

        // Prepare progress reporter
        var reporter = new Progress<IntegrityProgress>(p =>
        {
            if (p.Total.HasValue)
            {
                Progress.Total = p.Total.Value;
            }

            if (p.Current.HasValue)
            {
                Progress.Current = p.Current.Value;
            }
        });

        var initialCheckpoint = new IntegrityCheckCheckpoint(
            LastCompletedChapterId,
            ChaptersPhaseCompleted
        );

        async Task<bool> PersistCheckpointAsync(
            IntegrityCheckCheckpoint checkpoint,
            CancellationToken persistCt
        )
        {
            if (TaskExecutionContext.CurrentTaskId is not int taskId || taskPersistence is null)
            {
                LastCompletedChapterId = checkpoint.LastCompletedChapterId;
                ChaptersPhaseCompleted = checkpoint.ChaptersPhaseCompleted;
                return true;
            }

            try
            {
                // Persist a payload copy and update only PersistedTasks.Data on a still-active row
                // so concurrent status/lease/heartbeat columns are never overwritten.
                var payloadCopy = new LibraryIntegrityCheckTask
                {
                    LibraryId = LibraryId,
                    LibraryName = LibraryName,
                    RetryFor = RetryFor,
                    CanCancelPending = CanCancelPending,
                    CanCancelRunning = CanCancelRunning,
                    LastCompletedChapterId = checkpoint.LastCompletedChapterId,
                    ChaptersPhaseCompleted = checkpoint.ChaptersPhaseCompleted,
                };

                int affected = await taskPersistence.UpdateTaskDataAsync(
                    taskId,
                    payloadCopy,
                    persistCt
                );
                if (affected > 0)
                {
                    LastCompletedChapterId = checkpoint.LastCompletedChapterId;
                    ChaptersPhaseCompleted = checkpoint.ChaptersPhaseCompleted;
                    return true;
                }

                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(
                    ex,
                    "Failed to persist integrity check checkpoint for library {LibraryId} (task {TaskId}).",
                    LibraryId,
                    taskId
                );
                return false;
            }
        }

        await integrityChecker.CheckIntegrity(
            library,
            reporter,
            initialCheckpoint,
            PersistCheckpointAsync,
            cancellationToken
        );
    }
}
