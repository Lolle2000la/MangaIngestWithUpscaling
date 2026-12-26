using System.Text.Json;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Tests.Data.BackgroundTaskQueue;

/// <summary>
/// Pins the persisted-JSON contract of <see cref="RepairUpscaleTask.ReupscalePageStems" />: a new
/// payload roundtrips the forced stems through the <see cref="BaseTask" /> polymorphic converter,
/// and a payload written before the property existed still deserializes (to an empty list, not
/// null) so old queued repairs keep working.
/// </summary>
public class RepairUpscaleTaskSerializationTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void NewPayload_WithReupscalePageStems_RoundTripsThroughBaseTask()
    {
        var task = new RepairUpscaleTask
        {
            ChapterId = 7,
            UpscalerProfileId = 3,
            FriendlyEntryName = "Chapter 1",
        };
        task.ReupscalePageStems.AddRange(["002", "001"]);

        // Serialize through the BaseTask static type, exactly like the EF value converter does.
        string json = JsonSerializer.Serialize((BaseTask)task, TaskJsonOptionsProvider.Options);
        BaseTask? roundTripped = JsonSerializer.Deserialize<BaseTask>(
            json,
            TaskJsonOptionsProvider.Options
        );

        RepairUpscaleTask repair = Assert.IsType<RepairUpscaleTask>(roundTripped);
        Assert.Equal(7, repair.ChapterId);
        Assert.Equal(3, repair.UpscalerProfileId);
        Assert.Equal("Chapter 1", repair.FriendlyEntryName);
        Assert.Equal(["002", "001"], repair.ReupscalePageStems);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OldPayload_WithoutReupscalePageStems_DeserializesToEmptyList()
    {
        // The shape persisted before ReupscalePageStems existed.
        const string oldJson = """
            {
              "$type": "RepairUpscaleTask",
              "RetryFor": 3,
              "UpscalerProfileId": 3,
              "ChapterId": 7,
              "FriendlyEntryName": "Chapter 1"
            }
            """;

        BaseTask? task = JsonSerializer.Deserialize<BaseTask>(
            oldJson,
            TaskJsonOptionsProvider.Options
        );

        RepairUpscaleTask repair = Assert.IsType<RepairUpscaleTask>(task);
        Assert.NotNull(repair.ReupscalePageStems);
        Assert.Empty(repair.ReupscalePageStems);
        Assert.Equal(7, repair.ChapterId);
        Assert.Equal(3, repair.UpscalerProfileId);
        Assert.Equal("Chapter 1", repair.FriendlyEntryName);
    }
}
