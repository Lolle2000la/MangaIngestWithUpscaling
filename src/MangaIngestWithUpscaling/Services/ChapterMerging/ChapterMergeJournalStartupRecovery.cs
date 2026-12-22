using MangaIngestWithUpscaling.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Runs pending merge/revert journal recovery across all libraries. Used by the startup hosted
///     service and callable from tests without starting the host.
/// </summary>
public interface IChapterMergeJournalStartupRecovery
{
    Task RecoverPendingJournalsAsync(CancellationToken cancellationToken = default);
}

public sealed class ChapterMergeJournalStartupRecovery(
    IServiceScopeFactory scopeFactory,
    ILogger<ChapterMergeJournalStartupRecovery> logger
) : IChapterMergeJournalStartupRecovery
{
    public async Task RecoverPendingJournalsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            ApplicationDbContext dbContext =
                scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            IChapterMergePostCommitRecoveryService? postCommitRecovery =
                scope.ServiceProvider.GetService<IChapterMergePostCommitRecoveryService>();
            ChapterMergePendingRecoverySummary summary =
                await ChapterMergePendingRecovery.RecoverAllLibrariesAsync(
                    dbContext,
                    logger,
                    cancellationToken,
                    postCommitRecovery is null ? null : postCommitRecovery.HandleAsync
                );
            if (summary.Changed)
            {
                logger.LogInformation(
                    "Recovered {JournalCount} pending merge/revert journal(s) during startup recovery.",
                    summary.Results.Count
                );
            }

            if (summary.NeedsAttention)
            {
                logger.LogWarning(
                    "Pending merge/revert journal recovery needs attention: {Reason}. Unresolved journals were left untouched.",
                    summary.ConflictReason ?? "unresolved journal conflict"
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Startup recovery is best-effort and must never break application startup.
            logger.LogWarning(
                ex,
                "Pending merge/revert journal recovery during startup failed; journals were left untouched."
            );
        }
    }
}

public sealed class ChapterMergeJournalStartupRecoveryHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<ChapterMergeJournalStartupRecoveryHostedService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            IChapterMergeJournalStartupRecovery recovery =
                scope.ServiceProvider.GetRequiredService<IChapterMergeJournalStartupRecovery>();
            await recovery.RecoverPendingJournalsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Pending merge/revert journal startup recovery failed; startup continues."
            );
        }
    }
}
