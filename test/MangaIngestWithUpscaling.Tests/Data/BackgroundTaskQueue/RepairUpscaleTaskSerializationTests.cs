using System.Text.Json;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

namespace MangaIngestWithUpscaling.Tests.Data.BackgroundTaskQueue;

/// <summary>
/// Pins the persisted-JSON contract of a forced legacy colour-route repair task: a new payload
/// roundtrips its forced pages and inferred settings through the <see cref="BaseTask" />
/// polymorphic converter, and a payload written before the feature existed still deserializes
/// (empty forced pages, null settings) so old queued repairs keep working.
/// </summary>
public class RepairUpscaleTaskSerializationTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void NewPayload_WithForcedPagesAndSettings_RoundTripsThroughBaseTask()
    {
        var task = new RepairUpscaleTask
        {
            ChapterId = 7,
            UpscalerProfileId = 3,
            FriendlyEntryName = "Chapter 1",
            ForcedSettings = new ForcedRepairSettings
            {
                ScaleFactor = ScaleFactor.ThreeX,
                CompressionFormat = CompressionFormat.Webp,
                Quality = 85,
                MaxDimension = 3840,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 12.5,
                SmartDownscaleFactor = 0.6,
                GrayscaleDetectionThreshold = 8.0,
                QualityProvenance = LegacyColorRepairQualityProvenance.ChapterProfile,
                ArchiveFingerprint = "fingerprint-abc",
            },
        };
        task.ForcedPages.AddRange([
            new ForcedRepairPage { SourceEntryName = "002.jpg", OutputEntryName = "002.webp" },
            new ForcedRepairPage { SourceEntryName = "001.jpg", OutputEntryName = "001.webp" },
        ]);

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

        Assert.Equal(
            ["002.jpg", "001.jpg"],
            repair.ForcedPages.Select(page => page.SourceEntryName)
        );
        Assert.Equal(
            ["002.webp", "001.webp"],
            repair.ForcedPages.Select(page => page.OutputEntryName)
        );

        ForcedRepairSettings? settings = repair.ForcedSettings;
        Assert.NotNull(settings);
        Assert.Equal(ScaleFactor.ThreeX, settings.ScaleFactor);
        Assert.Equal(CompressionFormat.Webp, settings.CompressionFormat);
        Assert.Equal(85, settings.Quality);
        Assert.Equal(3840, settings.MaxDimension);
        Assert.True(settings.EnableSmartDownscale);
        Assert.Equal(12.5, settings.SmartDownscaleThreshold);
        Assert.Equal(0.6, settings.SmartDownscaleFactor);
        Assert.Equal(8.0, settings.GrayscaleDetectionThreshold);
        Assert.Equal(LegacyColorRepairQualityProvenance.ChapterProfile, settings.QualityProvenance);
        Assert.Equal("fingerprint-abc", settings.ArchiveFingerprint);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OldPayload_WithoutForcedPages_DeserializesToAnOrdinaryRepair()
    {
        // The shape persisted before ForcedPages/ForcedSettings existed.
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
        Assert.NotNull(repair.ForcedPages);
        Assert.Empty(repair.ForcedPages);
        Assert.Null(repair.ForcedSettings);
        Assert.Equal(7, repair.ChapterId);
        Assert.Equal(3, repair.UpscalerProfileId);
        Assert.Equal("Chapter 1", repair.FriendlyEntryName);
    }
}
