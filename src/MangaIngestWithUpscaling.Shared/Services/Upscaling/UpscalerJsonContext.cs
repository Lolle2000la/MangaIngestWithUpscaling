using System.Text.Json.Serialization;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(UpscalerProfileJsonDto))]
[JsonSerializable(typeof(UpscalerJsonDocumentDto))]
[JsonSerializable(typeof(UpscalerMarkerPageJsonDto))]
[JsonSerializable(typeof(UpscalerMarkerPageUpscalerConfigJsonDto))]
[JsonSerializable(typeof(UpscalerMarkerPagePreprocessingJsonDto))]
[JsonSerializable(typeof(UpscalerMarkerPageDimensionsJsonDto))]
[JsonSerializable(typeof(UpscalerMarkerDimensionsValueJsonDto))]
[JsonSerializable(typeof(UpscalerMarkerPageEncodingJsonDto))]
[JsonSerializable(typeof(UpscalerMarkerModelInfoJsonDto))]
// The flat spool-journal per-page shape is kept serializable here for the shared marker converters.
[JsonSerializable(typeof(PageUpscaleJsonDto))]
internal partial class UpscalerJsonContext : JsonSerializerContext { }
