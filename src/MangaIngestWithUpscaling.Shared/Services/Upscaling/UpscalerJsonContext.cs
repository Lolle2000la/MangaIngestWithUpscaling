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
[JsonSerializable(typeof(PageUpscaleJsonDto))]
internal partial class UpscalerJsonContext : JsonSerializerContext { }
