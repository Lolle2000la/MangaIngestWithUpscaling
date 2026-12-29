using MangaIngestWithUpscaling.Services.MetadataHandling;
using Microsoft.Extensions.DependencyInjection;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Renames a whole manga (title plus every chapter archive path) through the journaled
///     <see cref="IMangaRenameService" />, which is idempotent per operation id so the bounded
///     retries recover or roll back the interrupted attempt before trying again.
/// </summary>
public class RenameMangaTask : BaseTask
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    [Obsolete("Is your name JsonSerializer? No, I didn't think so.", true)]
    public RenameMangaTask() { }
#pragma warning restore CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.

    public RenameMangaTask(
        int mangaId,
        string targetTitle,
        bool addOldTitleToOtherTitles,
        string operationId,
        string? originalTitle = null
    )
    {
        MangaId = mangaId;
        TargetTitle = targetTitle;
        AddOldTitleToOtherTitles = addOldTitleToOtherTitles;
        OperationId = operationId;
        OriginalTitle = originalTitle;
    }

    public int MangaId { get; set; }

    public string TargetTitle { get; set; } = string.Empty;

    /// <summary>
    ///     Title snapshot captured when queued so task history keeps showing the original name
    ///     after the rename completes. Nullable for rows persisted before this field existed.
    /// </summary>
    public string? OriginalTitle { get; set; }

    public bool AddOldTitleToOtherTitles { get; set; }

    /// <summary>
    ///     Stable identity of one rename operation. The journaled service deduplicates on it, so a
    ///     retry replays the same journal instead of starting a second rename.
    /// </summary>
    public string OperationId { get; set; } = string.Empty;

    public override int RetryFor { get; set; } = 2;

    public override IReadOnlyCollection<TaskResourceKey> GetResourceKeys() =>
        [TaskResourceKey.Manga(MangaId)];

    public override async Task ProcessAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        IMangaRenameService renameService = services.GetRequiredService<IMangaRenameService>();
        await renameService.ExecuteAsync(
            MangaId,
            TargetTitle,
            AddOldTitleToOtherTitles,
            OperationId,
            Progress,
            cancellationToken
        );
    }
}
