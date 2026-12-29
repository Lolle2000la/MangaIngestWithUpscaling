using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;

/// <summary>
///     DAG Step 1 of a repair workflow (<c>io.local</c>, <c>LocalOnly</c>): analyzes differences
///     between original and upscaled archives and writes a durable <see cref="DurableRepairManifest" />
///     into job staging, replacing the non-durable in-memory <c>RemoteRepairState</c> dictionary.
/// </summary>
public sealed class PrepareRepairTask : BaseTask, IChapterTask
{
    public PrepareRepairTask() { }

    public PrepareRepairTask(int chapterId, int upscalerProfileId, string friendlyEntryName = "")
    {
        ChapterId = chapterId;
        UpscalerProfileId = upscalerProfileId;
        FriendlyEntryName = friendlyEntryName;
    }

    public int ChapterId { get; set; }
    public int UpscalerProfileId { get; set; }
    public string FriendlyEntryName { get; set; } = string.Empty;
    public override int RetryFor { get; set; } = 3;

    public override IReadOnlyCollection<TaskResourceKey> GetResourceKeys() =>
        ChapterId > 0 ? [TaskResourceKey.Chapter(ChapterId)] : [];
}

public sealed class PrepareRepairHandler(
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    IMetadataHandlingService metadataHandling,
    IRepairService repairService,
    JobStagingStore stagingStore,
    ILogger<PrepareRepairHandler> logger,
    IOriginalArchiveIndexCache? originalArchiveIndexCache = null
) : ITaskHandler<PrepareRepairTask>
{
    public async Task<TaskOutcome> ExecuteAsync(
        PrepareRepairTask payload,
        TaskExecutionScope context,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(context.StagingKey))
        {
            throw new InvalidOperationException(
                "PrepareRepairTask requires a job-scoped StagingKey."
            );
        }

        await using ApplicationDbContext dbContext = await dbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        Chapter? chapter = await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstOrDefaultAsync(c => c.Id == payload.ChapterId, cancellationToken)
            .ConfigureAwait(false);
        if (chapter?.Manga?.Library is null || string.IsNullOrWhiteSpace(chapter.UpscaledFullPath))
        {
            return TaskOutcome.Skipped("Chapter or upscaled library path no longer exists.");
        }

        string originalPath = chapter.NotUpscaledFullPath;
        string upscaledPath = chapter.UpscaledFullPath;
        if (!File.Exists(originalPath))
        {
            throw new FileNotFoundException(
                $"Original archive missing for chapter {chapter.Id}.",
                originalPath
            );
        }

        OriginalArchivePreflightEvaluation<ArchiveDecision> evaluation =
            await OriginalArchiveProtectionPreflight
                .EvaluateAsync(
                    dbContext,
                    token =>
                        OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                            dbContext,
                            chapter,
                            token
                        ),
                    logger,
                    async (index, _, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        ArchiveDecision rootDecision = await ArchiveFileSafety
                            .EvaluateLibraryRootAliasesAsync(
                                chapter.Manga.Library.NotUpscaledLibraryPath,
                                chapter.Manga.Library.UpscaledLibraryPath,
                                logger,
                                token
                            )
                            .ConfigureAwait(false);
                        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
                        {
                            return rootDecision;
                        }

                        if (
                            ArchiveFileSafety.ClassifyPathIdentity(originalPath, upscaledPath)
                            != PathIdentity.Different
                        )
                        {
                            return new ArchiveDecision(
                                ArchiveMutationDecision.Refuse,
                                "Source and upscaled paths are not physically distinct."
                            );
                        }

                        ArchiveDecision src = index.Evaluate(
                            originalPath,
                            chapter.Id,
                            operationTargetsOwnOriginal: true,
                            logger
                        );
                        return src.Action == ArchiveMutationDecision.Proceed
                            ? index.Evaluate(
                                upscaledPath,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                logger
                            )
                            : src;
                    },
                    cancellationToken,
                    indexCache: originalArchiveIndexCache
                )
                .ConfigureAwait(false);

        if (!evaluation.Succeeded || evaluation.Value.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"Refusing to prepare repair for chapter {chapter.Id}: {evaluation.RefusalReason ?? evaluation.Value.Reason}"
            );
        }

        PageDifferenceResult differences = await metadataHandling
            .AnalyzePageDifferencesAsync(originalPath, upscaledPath)
            .ConfigureAwait(false);

        if (differences.Corrupt)
        {
            throw new InvalidOperationException(
                $"Source archive for chapter {chapter.Id} is corrupt."
            );
        }

        if (differences.ReadFailed)
        {
            return TaskOutcome.Defer(
                TimeSpan.FromSeconds(10),
                "Could not read source archive; retrying shortly."
            );
        }

        if (differences.AreEqual)
        {
            return TaskOutcome.Skipped("Chapter no longer needs repair.");
        }

        RepairContext repairContext = repairService.PrepareRepairContext(
            differences,
            originalPath,
            upscaledPath,
            logger,
            prepareMissingPagesCbz: false
        );

        if (differences.MissingPages.Count == 0)
        {
            try
            {
                Library library = chapter.Manga.Library;
                repairService.MergeRepairResults(
                    repairContext,
                    upscaledPath,
                    logger,
                    evaluation.Index,
                    chapter.Id,
                    [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath],
                    () =>
                        OriginalArchiveIndex
                            .LoadForLibraryAsync(dbContext, library, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()
                );
            }
            finally
            {
                repairContext.Dispose();
            }

            return TaskOutcome.Skipped("Removed extra pages; no missing pages to upscale.");
        }

        SourceArchiveFingerprint.TryCapture(originalPath, out SourceArchiveFingerprint? fp);
        var manifest = new DurableRepairManifest(
            ChapterId: chapter.Id,
            UpscalerProfileId: payload.UpscalerProfileId,
            OriginalPath: originalPath,
            UpscaledPath: upscaledPath,
            MissingPages: differences.MissingPages.ToArray(),
            ExtraPages: differences.ExtraPages.ToArray(),
            WorkDirectory: repairContext.WorkDirectory,
            UpscaledDirectory: repairContext.UpscaledDirectory,
            UpscaledMissingCbz: repairContext.UpscaledMissingCbz,
            SourceFingerprint: fp is null
                ? null
                : $"{fp.Length}:{fp.LastWriteTimeUtc.Ticks}:{fp.ContentSampleHash}",
            CreatedAtUtc: DateTime.UtcNow
        );

        await stagingStore
            .WriteRepairManifestAsync(context.StagingKey, manifest, cancellationToken)
            .ConfigureAwait(false);
        return TaskOutcome.Completed();
    }
}
