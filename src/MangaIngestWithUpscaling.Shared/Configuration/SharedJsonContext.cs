using System.Text.Json.Serialization;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

namespace MangaIngestWithUpscaling.Shared.Configuration;

[JsonSerializable(typeof(SplitDetectionResult))]
[JsonSerializable(typeof(ImagePreprocessingOptions))]
[JsonSerializable(typeof(WorkerEffectiveSettingsDto))]
public partial class SharedJsonContext : JsonSerializerContext { }
