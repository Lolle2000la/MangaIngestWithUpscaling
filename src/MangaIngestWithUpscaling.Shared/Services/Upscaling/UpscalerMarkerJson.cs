using System.Text.Json;
using System.Text.Json.Serialization;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     One page's entry in the <c>upscaler.json</c> marker. Mirrors <see cref="PageUpscaleMetadata" />
///     with camelCase JSON names and tolerant enum converters; unknown fields present in a marker
///     are preserved in <see cref="ExtensionData" /> so a read/write round-trip never drops them.
///     Every property is optional on read: a malformed or partial page entry is the marker reader's
///     signal to drop the entry, never to reject the archive.
/// </summary>
public sealed class PageUpscaleJsonDto
{
    /// <summary>Zero-based position of the page within the upscaled chapter.</summary>
    [JsonPropertyName("pageIndex")]
    public int PageIndex { get; set; }

    /// <summary>The model that produced the page; unrecognized tokens read as <see cref="UpscaleModel.Unknown" />.</summary>
    [JsonPropertyName("model")]
    [JsonConverter(typeof(UpscaleModelJsonConverter))]
    public UpscaleModel Model { get; set; } = UpscaleModel.Unknown;

    /// <summary>Base name of the selected model file when known; always serialized (null when not provided).</summary>
    [JsonPropertyName("modelFileName")]
    public string? ModelFileName { get; set; }

    /// <summary>Informational upscaler/engine version string when known.</summary>
    [JsonPropertyName("upscalerVersion")]
    public string? UpscalerVersion { get; set; }

    /// <summary>Which side produced the page; unrecognized tokens read as <see cref="UpscaleExecutionSide.Unknown" />.</summary>
    [JsonPropertyName("executionSide")]
    [JsonConverter(typeof(UpscaleExecutionSideJsonConverter))]
    public UpscaleExecutionSide ExecutionSide { get; set; } = UpscaleExecutionSide.Unknown;

    /// <summary>UTC instant the page was upscaled, mapped from/to <see cref="PageUpscaleMetadata.UpscaledAtUtc" />.</summary>
    [JsonPropertyName("upscaledAt")]
    public DateTime? UpscaledAtUtc { get; set; }

    /// <summary>Decoded width of the original page.</summary>
    [JsonPropertyName("originalWidth")]
    public int? OriginalWidth { get; set; }

    /// <summary>Decoded height of the original page.</summary>
    [JsonPropertyName("originalHeight")]
    public int? OriginalHeight { get; set; }

    /// <summary>Width of the page handed to the engine after preprocessing.</summary>
    [JsonPropertyName("preprocessedWidth")]
    public int? PreprocessedWidth { get; set; }

    /// <summary>Height of the page handed to the engine after preprocessing.</summary>
    [JsonPropertyName("preprocessedHeight")]
    public int? PreprocessedHeight { get; set; }

    /// <summary>Width of the final upscaled page.</summary>
    [JsonPropertyName("upscaledWidth")]
    public int? UpscaledWidth { get; set; }

    /// <summary>Height of the final upscaled page.</summary>
    [JsonPropertyName("upscaledHeight")]
    public int? UpscaledHeight { get; set; }

    /// <summary>The profile's scale factor; unrecognized tokens read as <see cref="ScaleFactor.Unknown" />.</summary>
    [JsonPropertyName("scaleFactor")]
    [JsonConverter(typeof(ScaleFactorJsonConverter))]
    public ScaleFactor ScaleFactor { get; set; } = ScaleFactor.Unknown;

    /// <summary>The configured max dimension when one was selected.</summary>
    [JsonPropertyName("maxDimension")]
    public int? MaxDimension { get; set; }

    /// <summary>Whether a positive max dimension was selected.</summary>
    [JsonPropertyName("maxDimensionSelected")]
    public bool? MaxDimensionSelected { get; set; }

    /// <summary>Whether the max-dimension resize applied to this page.</summary>
    [JsonPropertyName("maxDimensionApplied")]
    public bool? MaxDimensionApplied { get; set; }

    /// <summary>The smart-downscale factor applied to this page, null when none applied.</summary>
    [JsonPropertyName("smartDownscaleFactor")]
    public double? SmartDownscaleFactor { get; set; }

    /// <summary>Whether the page was detected as grayscale, null when unknown.</summary>
    [JsonPropertyName("isGrayscale")]
    public bool? IsGrayscale { get; set; }

    /// <summary>
    ///     Fields this build does not know, preserved verbatim so an older/newer marker survives a
    ///     read/write round-trip.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     The full <c>upscaler.json</c> marker document: the five legacy root profile fields plus the
///     optional <c>schemaVersion</c> and <c>pages</c>. Unknown root fields are preserved in
///     <see cref="ExtensionData" />. A null <see cref="Pages" /> means the property was absent
///     (a legacy marker); an empty list means it was present and empty.
/// </summary>
public sealed class UpscalerJsonDocumentDto
{
    /// <summary>Profile name; required by the marker's strict root validation.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; set; }

    /// <summary>Profile upscaler method; read from a number or a string enum spelling.</summary>
    [JsonPropertyName("upscalerMethod")]
    [JsonConverter(typeof(TolerantEnumJsonConverter<UpscalerMethod>))]
    public required UpscalerMethod UpscalerMethod { get; set; }

    /// <summary>Profile scale factor as its stored integer.</summary>
    [JsonPropertyName("scalingFactor")]
    public required int ScalingFactor { get; set; }

    /// <summary>Profile compression format; read from a number or a string enum spelling.</summary>
    [JsonPropertyName("compressionFormat")]
    [JsonConverter(typeof(TolerantEnumJsonConverter<CompressionFormat>))]
    public required CompressionFormat CompressionFormat { get; set; }

    /// <summary>Profile quality.</summary>
    [JsonPropertyName("quality")]
    public required int Quality { get; set; }

    /// <summary>
    ///     Marker schema version. Absent/null on legacy markers; any integer is accepted on read
    ///     (a future version's number is preserved, not rejected). Omitted from the output when null.
    /// </summary>
    [JsonPropertyName("schemaVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SchemaVersion { get; set; }

    /// <summary>
    ///     Per-page metadata. Null when the property was absent (legacy marker); the list is
    ///     replaced wholesale by a full write. Omitted from the output when null.
    /// </summary>
    [JsonPropertyName("pages")]
    [JsonConverter(typeof(PageUpscaleListJsonConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PageUpscaleJsonDto>? Pages { get; set; }

    /// <summary>
    ///     Root fields this build does not know, preserved verbatim so a read/write round-trip
    ///     never drops them.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     Tolerant <see cref="UpscaleModel" /> converter: numbers (and numeric strings), enum member
///     names (case-insensitive) and shipped file names/paths all resolve; anything unrecognized
///     resolves to <see cref="UpscaleModel.Unknown" /> instead of throwing. Always writes the
///     numeric value, normalizing an undefined enum value to 0.
/// </summary>
public sealed class UpscaleModelJsonConverter : JsonConverter<UpscaleModel>
{
    public override UpscaleModel Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return reader.TryGetInt32(out int numeric)
                    ? UpscaleModelMapping.FromNumeric(numeric)
                    : UpscaleModel.Unknown;
            case JsonTokenType.String:
                return ReadString(reader.GetString());
            case JsonTokenType.Null:
                return UpscaleModel.Unknown;
            default:
                return UpscaleModel.Unknown;
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        UpscaleModel value,
        JsonSerializerOptions options
    ) => writer.WriteNumberValue(Enum.IsDefined(value) ? (int)value : (int)UpscaleModel.Unknown);

    private static UpscaleModel ReadString(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return UpscaleModel.Unknown;
        }

        // Enum.TryParse also accepts numeric strings, which FromNumeric then normalizes.
        if (Enum.TryParse(token, ignoreCase: true, out UpscaleModel named) && Enum.IsDefined(named))
        {
            return named;
        }

        if (int.TryParse(token, out int numeric))
        {
            return UpscaleModelMapping.FromNumeric(numeric);
        }

        return UpscaleModelMapping.FromFileNameOrUnknown(token);
    }
}

/// <summary>
///     Tolerant <see cref="UpscaleExecutionSide" /> converter: numbers, numeric strings and member
///     names (case-insensitive) resolve; anything unrecognized resolves to
///     <see cref="UpscaleExecutionSide.Unknown" />. Always writes the numeric value.
/// </summary>
public sealed class UpscaleExecutionSideJsonConverter : JsonConverter<UpscaleExecutionSide>
{
    public override UpscaleExecutionSide Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return reader.TryGetInt32(out int numeric)
                    ? FromNumeric(numeric)
                    : UpscaleExecutionSide.Unknown;
            case JsonTokenType.String:
                return ReadString(reader.GetString());
            default:
                return UpscaleExecutionSide.Unknown;
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        UpscaleExecutionSide value,
        JsonSerializerOptions options
    ) =>
        writer.WriteNumberValue(
            Enum.IsDefined(value) ? (int)value : (int)UpscaleExecutionSide.Unknown
        );

    private static UpscaleExecutionSide FromNumeric(int numeric) =>
        numeric != 0 && Enum.IsDefined((UpscaleExecutionSide)numeric)
            ? (UpscaleExecutionSide)numeric
            : UpscaleExecutionSide.Unknown;

    private static UpscaleExecutionSide ReadString(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return UpscaleExecutionSide.Unknown;
        }

        if (
            Enum.TryParse(token, ignoreCase: true, out UpscaleExecutionSide named)
            && Enum.IsDefined(named)
        )
        {
            return named;
        }

        return int.TryParse(token, out int numeric)
            ? FromNumeric(numeric)
            : UpscaleExecutionSide.Unknown;
    }
}

/// <summary>
///     Tolerant <see cref="ScaleFactor" /> converter: numbers, numeric strings, member names and
///     the <c>"1x"</c>..<c>"4x"</c> display spellings (case-insensitive) resolve; anything
///     unrecognized resolves to <see cref="ScaleFactor.Unknown" />. Always writes the numeric value.
/// </summary>
public sealed class ScaleFactorJsonConverter : JsonConverter<ScaleFactor>
{
    public override ScaleFactor Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return reader.TryGetInt32(out int numeric)
                    ? FromNumeric(numeric)
                    : ScaleFactor.Unknown;
            case JsonTokenType.String:
                return ReadString(reader.GetString());
            default:
                return ScaleFactor.Unknown;
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        ScaleFactor value,
        JsonSerializerOptions options
    ) => writer.WriteNumberValue(Enum.IsDefined(value) ? (int)value : (int)ScaleFactor.Unknown);

    private static ScaleFactor FromNumeric(int numeric) =>
        numeric != 0 && Enum.IsDefined((ScaleFactor)numeric)
            ? (ScaleFactor)numeric
            : ScaleFactor.Unknown;

    private static ScaleFactor ReadString(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return ScaleFactor.Unknown;
        }

        if (Enum.TryParse(token, ignoreCase: true, out ScaleFactor named) && Enum.IsDefined(named))
        {
            return named;
        }

        if (int.TryParse(token, out int numeric))
        {
            return FromNumeric(numeric);
        }

        // The Display-name spellings ("1x".."4x") the UI shows and older markers may carry.
        string lowered = token!.Trim().ToLowerInvariant();
        return lowered switch
        {
            "1x" => ScaleFactor.OneX,
            "2x" => ScaleFactor.TwoX,
            "3x" => ScaleFactor.ThreeX,
            "4x" => ScaleFactor.FourX,
            _ => ScaleFactor.Unknown,
        };
    }
}

/// <summary>
///     Tolerant enum converter for the marker's root profile fields: a JSON number or a string
///     enum spelling (case-insensitive, as the strict validator's <c>JsonStringEnumConverter</c>
///     accepts) resolves to the defined member; anything else is an error so the marker reader can
///     report the root as invalid. Always writes the numeric value, keeping the legacy marker's
///     numeric shape.
/// </summary>
/// <typeparam name="T">The enum type (e.g. <see cref="UpscalerMethod" />).</typeparam>
public sealed class TolerantEnumJsonConverter<T> : JsonConverter<T>
    where T : struct, Enum
{
    public override T Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        T value = reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt32(out int numeric)
                ? (T)Enum.ToObject(typeof(T), numeric)
                : throw new JsonException($"{typeof(T).Name} is not a 32-bit integer."),
            JsonTokenType.String => Enum.TryParse(
                reader.GetString(),
                ignoreCase: true,
                out T parsed
            )
                ? parsed
                : throw new JsonException(
                    $"{typeof(T).Name} '{reader.GetString()}' is not defined."
                ),
            _ => throw new JsonException($"{typeof(T).Name} must be a number or a string."),
        };

        if (!Enum.IsDefined(value))
        {
            throw new JsonException($"{typeof(T).Name} value '{value}' is not defined.");
        }

        return value;
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(Enum.IsDefined(value) ? Convert.ToInt32(value) : 0);
}

/// <summary>
///     Read/write converter for the marker's <c>pages</c> array implementing its documented policy:
///     a non-array value is an error (the marker reader reports the archive as unreadable); each
///     array entry that fails to parse or lacks a valid non-negative integer <c>pageIndex</c> is
///     dropped; a repeated <c>pageIndex</c> keeps its first valid occurrence; the surviving entries
///     are sorted by <c>pageIndex</c>. Malformed entries therefore never make a marker unreadable.
/// </summary>
public sealed class PageUpscaleListJsonConverter : JsonConverter<List<PageUpscaleJsonDto>?>
{
    public override List<PageUpscaleJsonDto>? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("upscaler.json 'pages' must be a JSON array or null.");
        }

        var pages = new List<PageUpscaleJsonDto>();
        var seenPageIndexes = new HashSet<int>();

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                break;
            }

            // Buffer the entry so a malformed one can be dropped without failing the whole marker.
            JsonElement element;
            using (JsonDocument document = JsonDocument.ParseValue(ref reader))
            {
                element = document.RootElement.Clone();
            }

            if (
                !TryGetValidPageIndex(element, out int pageIndex) || !seenPageIndexes.Add(pageIndex)
            )
            {
                continue;
            }

            try
            {
                PageUpscaleJsonDto? page = JsonSerializer.Deserialize<PageUpscaleJsonDto>(
                    element.GetRawText(),
                    options
                );
                if (page is not null)
                {
                    pages.Add(page);
                }
            }
            catch (JsonException)
            {
                // A page entry this build cannot parse is ignored, per the documented policy.
            }
        }

        pages.Sort((a, b) => a.PageIndex.CompareTo(b.PageIndex));
        return pages;
    }

    public override void Write(
        Utf8JsonWriter writer,
        List<PageUpscaleJsonDto>? value,
        JsonSerializerOptions options
    )
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartArray();
        foreach (PageUpscaleJsonDto page in value)
        {
            JsonSerializer.Serialize(writer, page, options);
        }
        writer.WriteEndArray();
    }

    private static bool TryGetValidPageIndex(JsonElement element, out int pageIndex)
    {
        pageIndex = 0;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (
                string.Equals(property.Name, "pageIndex", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetInt32(out int candidate)
                && candidate >= 0
            )
            {
                pageIndex = candidate;
                return true;
            }
        }

        return false;
    }
}

/// <summary>
///     Maps between the shared <see cref="PageUpscaleMetadata" /> DTO and its marker JSON form.
///     Both directions normalize: undefined enum values collapse to their <c>Unknown</c> member,
///     <see cref="PageUpscaleMetadata.ModelFileName" /> is reduced to a base name, and timestamps
///     are carried as UTC.
/// </summary>
public static class PageUpscaleMetadataJsonMapping
{
    /// <summary>Converts one shared metadata record to its marker JSON form.</summary>
    public static PageUpscaleJsonDto ToJson(PageUpscaleMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        return new PageUpscaleJsonDto
        {
            PageIndex = metadata.PageIndex,
            Model = Normalize(metadata.Model),
            ModelFileName = NormalizeFileName(metadata.ModelFileName),
            UpscalerVersion = metadata.UpscalerVersion,
            ExecutionSide = Normalize(metadata.ExecutionSide),
            UpscaledAtUtc = ToUtc(metadata.UpscaledAtUtc),
            OriginalWidth = metadata.OriginalWidth,
            OriginalHeight = metadata.OriginalHeight,
            PreprocessedWidth = metadata.PreprocessedWidth,
            PreprocessedHeight = metadata.PreprocessedHeight,
            UpscaledWidth = metadata.UpscaledWidth,
            UpscaledHeight = metadata.UpscaledHeight,
            ScaleFactor = Normalize(metadata.ScaleFactor),
            MaxDimension = metadata.MaxDimension,
            MaxDimensionSelected = metadata.MaxDimensionSelected,
            MaxDimensionApplied = metadata.MaxDimensionApplied,
            SmartDownscaleFactor = metadata.SmartDownscaleFactor,
            IsGrayscale = metadata.IsGrayscale,
        };
    }

    /// <summary>Converts one marker JSON entry back to the shared metadata record.</summary>
    public static PageUpscaleMetadata FromJson(PageUpscaleJsonDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        return new PageUpscaleMetadata
        {
            PageIndex = dto.PageIndex,
            Model = Normalize(dto.Model),
            ModelFileName = NormalizeFileName(dto.ModelFileName),
            UpscalerVersion = dto.UpscalerVersion,
            ExecutionSide = Normalize(dto.ExecutionSide),
            UpscaledAtUtc = ToUtc(dto.UpscaledAtUtc),
            OriginalWidth = dto.OriginalWidth,
            OriginalHeight = dto.OriginalHeight,
            PreprocessedWidth = dto.PreprocessedWidth,
            PreprocessedHeight = dto.PreprocessedHeight,
            UpscaledWidth = dto.UpscaledWidth,
            UpscaledHeight = dto.UpscaledHeight,
            ScaleFactor = Normalize(dto.ScaleFactor),
            MaxDimension = dto.MaxDimension,
            MaxDimensionSelected = dto.MaxDimensionSelected,
            MaxDimensionApplied = dto.MaxDimensionApplied,
            SmartDownscaleFactor = dto.SmartDownscaleFactor,
            IsGrayscale = dto.IsGrayscale,
        };
    }

    /// <summary>
    ///     Converts a page set for a full marker write: each record is normalized, duplicate
    ///     <see cref="PageUpscaleMetadata.PageIndex" /> values are dropped keeping the first
    ///     occurrence in input order (the same deterministic policy the marker reader applies), and
    ///     the result is sorted by <see cref="PageUpscaleMetadata.PageIndex" />.
    /// </summary>
    public static List<PageUpscaleJsonDto> ToJsonList(IReadOnlyList<PageUpscaleMetadata>? pages)
    {
        var result = new List<PageUpscaleJsonDto>();
        if (pages is null)
        {
            return result;
        }

        var seenPageIndexes = new HashSet<int>();
        foreach (PageUpscaleMetadata page in pages)
        {
            if (page is null || !seenPageIndexes.Add(page.PageIndex))
            {
                continue;
            }

            result.Add(ToJson(page));
        }

        result.Sort((a, b) => a.PageIndex.CompareTo(b.PageIndex));
        return result;
    }

    /// <summary>Converts a marker page list back to the shared records, preserving order.</summary>
    public static IReadOnlyList<PageUpscaleMetadata> FromJsonList(List<PageUpscaleJsonDto>? pages)
    {
        if (pages is null)
        {
            return [];
        }

        return pages.Select(FromJson).ToList();
    }

    private static T Normalize<T>(T value)
        where T : struct, Enum => Enum.IsDefined(value) ? value : default;

    private static string? NormalizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string normalized = fileName!.Replace('\\', '/');
        normalized = normalized[(normalized.LastIndexOf('/') + 1)..];
        return normalized.Length == 0 ? null : normalized;
    }

    private static DateTime? ToUtc(DateTime? value) =>
        value is DateTime instant
            ? instant.Kind switch
            {
                DateTimeKind.Utc => instant,
                DateTimeKind.Local => instant.ToUniversalTime(),
                _ => DateTime.SpecifyKind(instant, DateTimeKind.Utc),
            }
            : null;
}
