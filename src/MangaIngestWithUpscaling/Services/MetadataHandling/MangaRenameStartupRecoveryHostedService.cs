using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
///     Blocks application startup on pending whole-manga rename journal recovery, then reconciles
///     stranded <c>RenameMangaTask</c> rows (Pending OR Processing — <c>DatabaseBootstrap</c>
///     resets Processing rows to Pending before this runs, but a row can also still be Processing
///     if the reset has not covered it) against the recovery outcome: only a task whose journal
///     recorded a REQUESTED rollback (the user had cancelled the operation) is marked Canceled;
///     every other stranded rename task is returned to Pending so the task queue replay re-runs
///     it — the journaled rename is idempotent per operation id, so a replay either completes a
///     committed rename as a no-op or redoes a rolled-back one from the restored state.
/// </summary>
/// <remarks>
///     Recovery failures that indicate ambiguous state are logged critically and rethrown so the
///     host fails closed instead of starting on top of unresolved rename state.
/// </remarks>
public sealed class MangaRenameStartupRecoveryHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<MangaRenameStartupRecoveryHostedService> logger
) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        IMangaRenameService renameService =
            scope.ServiceProvider.GetRequiredService<IMangaRenameService>();

        MangaRenameRecoveryResult recoveryResult;
        try
        {
            await renameService.RecoverPendingJournalsAsync(cancellationToken);
            recoveryResult = (renameService as MangaRenameService)?.LastRecoveryResult
                ?? MangaRenameRecoveryResult.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown while recovering.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogCritical(
                ex,
                "Manga rename journal recovery failed during startup; the application will not start on top of ambiguous rename state."
            );
            throw;
        }

        await ReconcileStrandedRenameTasksAsync(scope, recoveryResult, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    ///     Loads every Pending-or-Processing task row, picks out the rename tasks by their concrete
    ///     type, and applies the guarded persistence transitions: an operation whose journal
    ///     recorded a REQUESTED rollback (user-cancelled) is cancelled, everything else stranded in
    ///     Processing is requeued to Pending, and rows already Pending are left alone because a
    ///     replay will pick them up. Terminal rows are never touched because
    ///     <see cref="ITaskPersistenceService" /> guards every transition.
    /// </summary>
    private async Task ReconcileStrandedRenameTasksAsync(
        IServiceScope scope,
        MangaRenameRecoveryResult recoveryResult,
        CancellationToken cancellationToken
    )
    {
        ITaskPersistenceService persistence =
            scope.ServiceProvider.GetRequiredService<ITaskPersistenceService>();
        IDbContextFactory<ApplicationDbContext> dbContextFactory =
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();

        await using ApplicationDbContext context = dbContextFactory.CreateDbContext();
        List<PersistedTask> strandedTasks = await context
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.Status == PersistedTaskStatus.Pending
                || t.Status == PersistedTaskStatus.Processing
            )
            .ToListAsync(cancellationToken);

        foreach (PersistedTask task in strandedTasks)
        {
            if (task.Data is not RenameMangaTask renameTask)
            {
                continue;
            }

            string operationId = renameTask.OperationId;
            if (
                !string.IsNullOrEmpty(operationId)
                && recoveryResult.RolledBackRequestedOperationIds.Contains(operationId)
            )
            {
                // The journal for this operation recorded a REQUESTED rollback: the user had
                // cancelled it and recovery finished the rollback. Cancel instead of requeueing so
                // the replay cannot silently re-run a rename the user stopped.
                int affected = await persistence.CancelTaskAsync(
                    task.Id,
                    cancellationToken: cancellationToken
                );
                logger.LogInformation(
                    "Stranded rename task {TaskId} (operation '{OperationId}') had its journal rolled back after a requested cancellation; marked {Result}.",
                    task.Id,
                    operationId,
                    affected > 0 ? "Canceled" : "unchanged (guarded transition did not apply)"
                );
            }
            else if (task.Status == PersistedTaskStatus.Processing)
            {
                // Interrupted before commit (recovery rolled it back for retry) or no journal at
                // all: return the row to Pending. The task queue replay re-runs the idempotent
                // rename: a committed title is detected as a no-op and completes, a restored old
                // state is renamed again. An operation merely interrupted (not cancelled) must
                // NEVER be cancelled here — that conflates a crash with a user request.
                int affected = await persistence.RequeueStrandedTaskAsync(
                    task.Id,
                    cancellationToken
                );
                logger.LogInformation(
                    "Stranded rename task {TaskId} (operation '{OperationId}') was requeued to Pending for replay.",
                    task.Id,
                    string.IsNullOrEmpty(operationId) ? "<unknown>" : operationId
                );
                _ = affected;
            }
            // A Pending rename task is left exactly as it is: the queue replay will claim it and
            // the journaled service recovers or redoes its operation.
        }
    }
}
