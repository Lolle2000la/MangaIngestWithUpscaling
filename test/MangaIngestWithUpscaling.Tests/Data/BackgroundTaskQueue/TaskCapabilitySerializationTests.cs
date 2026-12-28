using System.Text.Json;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;

namespace MangaIngestWithUpscaling.Tests.Data.BackgroundTaskQueue;

/// <summary>
///     Pins the persisted-shape contract of the task capability flags
///     (<see cref="BaseTask.CanCancelPending" /> / <see cref="BaseTask.CanCancelRunning" />), the
///     resource keys and the retry budgets: a row written before these properties existed must
///     keep its initializer default, and every new task type must round-trip its full payload.
/// </summary>
public class TaskCapabilitySerializationTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void OldJson_WithoutCapabilityFlags_DeserializesWithCancellableDefaults()
    {
        // JSON written before CanCancelPending/CanCancelRunning existed: neither property is
        // present, so the initializer defaults must apply instead of throwing or defaulting false.
        const string oldJson =
            """{"$type":"UpscaleTask","UpscalerProfileId":3,"ChapterId":7,"RetryFor":3}""";

        BaseTask task = JsonSerializer.Deserialize<BaseTask>(
            oldJson,
            TaskJsonOptionsProvider.Options
        )!;

        Assert.IsType<UpscaleTask>(task);
        Assert.True(task.CanCancelPending);
        Assert.True(task.CanCancelRunning);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenameMangaTask_RoundTrips_FlagsKeysAndOperationId()
    {
        var task = new RenameMangaTask(7, "New Title", true, "op-42");

        BaseTask restored = RoundTrip(task);

        RenameMangaTask renamed = Assert.IsType<RenameMangaTask>(restored);
        Assert.Equal(7, renamed.MangaId);
        Assert.Equal("New Title", renamed.TargetTitle);
        Assert.True(renamed.AddOldTitleToOtherTitles);
        Assert.Equal("op-42", renamed.OperationId);
        Assert.Equal(2, renamed.RetryFor);
        Assert.True(renamed.CanCancelPending);
        Assert.True(renamed.CanCancelRunning);
        Assert.Equal([TaskResourceKey.Manga(7)], renamed.GetResourceKeys());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeleteMangaTask_RoundTrips_FlagsKeysAndRecoverySnapshot()
    {
        var task = new DeleteMangaTask(9, deleteOriginalFiles: true, deleteUpscaledFiles: false)
        {
            RecoverySnapshot = new MangaDeletionRecoverySnapshot(
                3,
                [new MangaDeletionRecoveryChapter(11, "dir/ch.cbz", "ch.cbz", true)]
            ),
        };

        BaseTask restored = RoundTrip(task);

        DeleteMangaTask deleted = Assert.IsType<DeleteMangaTask>(restored);
        Assert.Equal(9, deleted.MangaId);
        Assert.True(deleted.DeleteOriginalFiles);
        Assert.False(deleted.DeleteUpscaledFiles);
        Assert.Equal(5, deleted.RetryFor);
        // A queued deletion stays removable until execution begins (removing it clears its
        // marker); the running deletion is never cancellable. Both flags travel with the row.
        Assert.True(deleted.CanCancelPending);
        Assert.False(deleted.CanCancelRunning);
        Assert.Equal([TaskResourceKey.Manga(9)], deleted.GetResourceKeys());

        // The recovery identity survives the round trip so a crash mid-deletion can still
        // finish from the captured paths after the rows are gone.
        Assert.NotNull(deleted.RecoverySnapshot);
        Assert.Equal(3, deleted.RecoverySnapshot!.LibraryId);
        MangaDeletionRecoveryChapter chapter = Assert.Single(deleted.RecoverySnapshot.Chapters);
        Assert.Equal(11, chapter.ChapterId);
        Assert.Equal("dir/ch.cbz", chapter.RelativePath);
        Assert.Equal("ch.cbz", chapter.FileName);
        Assert.True(chapter.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeMangaTask_RoundTrips_NoRetryBudget_RunningCancelOff_AllKeys()
    {
        var task = new MergeMangaTask(
            new Manga { Id = 1 },
            [new Manga { Id = 2 }, new Manga { Id = 2 }, new Manga { Id = 3 }]
        );

        BaseTask restored = RoundTrip(task);

        MergeMangaTask merged = Assert.IsType<MergeMangaTask>(restored);
        Assert.Equal(1, merged.IntoMangaId);
        Assert.Equal([2, 2, 3], merged.ToMerge);
        Assert.Equal(0, merged.RetryFor);
        Assert.True(merged.CanCancelPending);
        // A merge cannot be undone halfway once started.
        Assert.False(merged.CanCancelRunning);
        // The lock covers every touched manga exactly once, target included, duplicates removed.
        Assert.Equal(
            [TaskResourceKey.Manga(1), TaskResourceKey.Manga(2), TaskResourceKey.Manga(3)],
            merged.GetResourceKeys()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TaskWithoutDeclaredResources_RoundTripsWithEmptyKeys()
    {
        BaseTask restored = RoundTrip(new LoggingTask { Message = "log" });

        Assert.IsType<LoggingTask>(restored);
        Assert.Empty(restored.GetResourceKeys());
        Assert.True(restored.CanCancelPending);
        Assert.True(restored.CanCancelRunning);
    }

    private static BaseTask RoundTrip(BaseTask task)
    {
        // Serialize through the BaseTask static type, exactly like the EF value converter does.
        string json = JsonSerializer.Serialize(task, TaskJsonOptionsProvider.Options);
        return JsonSerializer.Deserialize<BaseTask>(json, TaskJsonOptionsProvider.Options)!;
    }
}
