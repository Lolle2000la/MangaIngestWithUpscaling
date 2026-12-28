using System.Text.Json;
using System.Text.Json.Serialization;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     One page's entry in the flat spool-journal metadata shape (owned by
///     <see cref="Spool.PageSpoolJournal" />). Mirrors <see cref="PageUpscaleMetadata" /> with
///     camelCase JSON names and tolerant enum converters; unknown fields are preserved in
///     <see cref="ExtensionData" /> so a journal round-trip never drops them. Kept stable: the
///     <c>upscaler.json</c> marker uses the strict nested schema-2 DTOs instead.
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
    ///     Relative archive entry name of the source page, when known; read as-is and normalized
    ///     by <see cref="PageUpscaleMetadataJsonMapping" /> (forward slashes, no leading <c>./</c>).
    /// </summary>
    [JsonPropertyName("sourceEntryName")]
    public string? SourceEntryName { get; set; }

    /// <summary>
    ///     Relative archive entry name of the produced upscaled page, when known; normalized like
    ///     <see cref="SourceEntryName" />.
    /// </summary>
    [JsonPropertyName("outputEntryName")]
    public string? OutputEntryName { get; set; }

    /// <summary>
    ///     Compression format the page was encoded with; read from a number (the shared numbering,
    ///     where 0 = Avif is a defined value), a numeric string or an enum/display spelling, and
    ///     null for anything unrecognized. Written as the number; null when absent.
    /// </summary>
    [JsonPropertyName("compressionFormat")]
    [JsonConverter(typeof(NullableCompressionFormatJsonConverter))]
    public CompressionFormat? CompressionFormat { get; set; }

    /// <summary>Encoder quality the page was encoded with, null when unknown.</summary>
    [JsonPropertyName("quality")]
    public int? Quality { get; set; }

    /// <summary>
    ///     Fields this build does not know, preserved verbatim so an older/newer journal entry
    ///     survives a read/write round-trip.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     One model entry of a schema-2 marker's <c>modelsUsed</c> object: the canonical base file
///     name plus any unknown fields this build does not know. Unknown nested fields are tolerated
///     on read but are not carried through a full marker rewrite, which rebuilds <c>modelsUsed</c>
///     from the page models.
/// </summary>
public sealed class UpscalerMarkerModelInfoJsonDto
{
    /// <summary>Base name of the model file (non-blank, no directory component).</summary>
    [JsonPropertyName("fileName")]
    public required string FileName { get; set; }

    /// <summary>Unknown model-info fields captured on read; not carried through a full rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     A schema-2 marker page's <c>upscalerConfig</c> object: the build and side that executed the
///     page, the model id it used, and the optional profile overrides actually in force.
///     <para>
///     On read, <see cref="ScalingFactor" /> maps to the page's scale factor, while
///     <see cref="CompressionFormat" /> and <see cref="Quality" /> are accepted as profile config
///     overrides but are not aliased into the actual output encoding snapshot (the page
///     <c>encoding</c> object or the root profile). Unknown nested fields are tolerated on read
///     but are not carried through a full rewrite.
///     </para>
/// </summary>
public sealed class UpscalerMarkerPageUpscalerConfigJsonDto
{
    /// <summary>Application/build version that produced the page; required non-blank.</summary>
    [JsonPropertyName("upscalerVersion")]
    public required string UpscalerVersion { get; set; }

    /// <summary>
    ///     Which side produced the page, as the readable string <c>"server"</c> or <c>"worker"</c>.
    ///     Read case-insensitively; written lowercase.
    /// </summary>
    [JsonPropertyName("executionSide")]
    public required string ExecutionSide { get; set; }

    /// <summary>Numeric id of the model in the root <c>modelsUsed</c> object.</summary>
    [JsonPropertyName("model")]
    public required int Model { get; set; }

    /// <summary>Optional per-page upscaler method override (numeric enum value).</summary>
    [JsonPropertyName("upscalerMethod")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UpscalerMethod { get; set; }

    /// <summary>Optional per-page scale factor override (1..4).</summary>
    [JsonPropertyName("scalingFactor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ScalingFactor { get; set; }

    /// <summary>Optional per-page compression format override (0..3).</summary>
    [JsonPropertyName("compressionFormat")]
    [JsonConverter(typeof(NullableCompressionFormatJsonConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompressionFormat? CompressionFormat { get; set; }

    /// <summary>Optional per-page quality override (&gt;= 0).</summary>
    [JsonPropertyName("quality")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Quality { get; set; }

    /// <summary>Unknown upscaler-config fields captured on read; not carried through a full rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     A schema-2 marker page's optional <c>preprocessing</c> object, present only when some
///     preprocessing occurred for the page. Unknown nested fields are tolerated on read but are
///     not carried through a full marker rewrite.
/// </summary>
public sealed class UpscalerMarkerPagePreprocessingJsonDto
{
    /// <summary>The configured positive max dimension when one was selected.</summary>
    [JsonPropertyName("maxDimension")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxDimension { get; set; }

    /// <summary>Whether the max-dimension resize actually applied (only valid with a max dimension).</summary>
    [JsonPropertyName("maxDimensionApplied")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? MaxDimensionApplied { get; set; }

    /// <summary>The smart-downscale factor in (0, 1) when one applied.</summary>
    [JsonPropertyName("smartDownscale")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SmartDownscale { get; set; }

    /// <summary>Unknown preprocessing fields captured on read; not carried through a full rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     One positive pixel dimensions pair of a schema-2 marker page. Unknown nested fields are
///     tolerated on read but are not carried through a full marker rewrite.
/// </summary>
public sealed class UpscalerMarkerDimensionsValueJsonDto
{
    /// <summary>Positive pixel width.</summary>
    [JsonPropertyName("width")]
    public required int Width { get; set; }

    /// <summary>Positive pixel height.</summary>
    [JsonPropertyName("height")]
    public required int Height { get; set; }

    /// <summary>Unknown dimension fields captured on read; not carried through a full rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     A schema-2 marker page's required <c>dimensions</c> object. Unknown nested fields are
///     tolerated on read but are not carried through a full marker rewrite.
/// </summary>
public sealed class UpscalerMarkerPageDimensionsJsonDto
{
    /// <summary>Decoded original page dimensions; required positive values.</summary>
    [JsonPropertyName("original")]
    public required UpscalerMarkerDimensionsValueJsonDto Original { get; set; }

    /// <summary>Final upscaled page dimensions; required positive values.</summary>
    [JsonPropertyName("final")]
    public required UpscalerMarkerDimensionsValueJsonDto Final { get; set; }

    /// <summary>Dimensions handed to the engine after preprocessing, when it changed them.</summary>
    [JsonPropertyName("preprocessed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpscalerMarkerDimensionsValueJsonDto? Preprocessed { get; set; }

    /// <summary>Unknown dimensions fields captured on read; not carried through a full rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     A schema-2 marker page's optional <c>encoding</c> snapshot, emitted only when the page's
///     actual output encoding differs from the root profile. Both fields are required when present.
///     Unknown nested fields are tolerated on read but are not carried through a full marker
///     rewrite.
/// </summary>
public sealed class UpscalerMarkerPageEncodingJsonDto
{
    /// <summary>Actual compression format the page was encoded with (0..3).</summary>
    [JsonPropertyName("compressionFormat")]
    [JsonConverter(typeof(NullableCompressionFormatJsonConverter))]
    public required CompressionFormat? CompressionFormat { get; set; }

    /// <summary>Actual encoder quality (&gt;= 0).</summary>
    [JsonPropertyName("quality")]
    public required int Quality { get; set; }

    /// <summary>Unknown encoding fields captured on read; not carried through a full rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     One page entry of a schema-2 <c>upscaler.json</c> marker. Unlike the flat spool-journal
///     <see cref="PageUpscaleJsonDto" /> this is the strict nested marker shape: page order is the
///     page index, <c>fileName</c> is the extension-less canonical archive stem, and unknown
///     top-level page fields are captured in <see cref="ExtensionData" />. Top-level unknown page
///     fields ride through <see cref="PageUpscaleMetadata.ExtensionData" /> and survive a full
///     rewrite; unknown nested fields do not.
/// </summary>
public sealed class UpscalerMarkerPageJsonDto
{
    /// <summary>
    ///     Canonical relative archive path of the upscaled page without its extension (forward
    ///     slashes, no leading <c>./</c>, no backslash or trailing slash; folders and collision
    ///     suffixes kept).
    /// </summary>
    [JsonPropertyName("fileName")]
    public required string FileName { get; set; }

    /// <summary>
    ///     Canonical relative source-archive path with extension, emitted when the normalized
    ///     source path differs from the normalized output archive path (extension, folder, stem or
    ///     collision-suffix differences) or when the source extensions are mixed across the
    ///     chapter's pages; omitted only when source and output paths are identical and source
    ///     extensions are uniform.
    /// </summary>
    [JsonPropertyName("rawSourceFileName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RawSourceFileName { get; set; }

    /// <summary>Required execution configuration for the page.</summary>
    [JsonPropertyName("upscalerConfig")]
    public required UpscalerMarkerPageUpscalerConfigJsonDto UpscalerConfig { get; set; }

    /// <summary>Preprocessing that occurred for the page; absent when none did.</summary>
    [JsonPropertyName("preprocessing")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpscalerMarkerPagePreprocessingJsonDto? Preprocessing { get; set; }

    /// <summary>Required original, optional preprocessed and required final dimensions.</summary>
    [JsonPropertyName("dimensions")]
    public required UpscalerMarkerPageDimensionsJsonDto Dimensions { get; set; }

    /// <summary>UTC instant the page was upscaled; required ISO UTC timestamp.</summary>
    [JsonPropertyName("upscaledAt")]
    public required DateTime UpscaledAtUtc { get; set; }

    /// <summary>Actual output encoding when it differs from the root profile; both fields required.</summary>
    [JsonPropertyName("encoding")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UpscalerMarkerPageEncodingJsonDto? Encoding { get; set; }

    /// <summary>Whether the page is colour (the inverse of grayscale).</summary>
    [JsonPropertyName("isColor")]
    public required bool IsColor { get; set; }

    /// <summary>Unknown top-level page fields, carried through a full rewrite.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
///     The full <c>upscaler.json</c> marker document. A schema-1 (legacy) marker carries only the
///     five root profile fields (an absent/null or explicit <c>schemaVersion = 1</c>, no
///     <c>pages</c>, <c>modelsUsed</c> or <c>grayscaleDetectionThreshold</c>). A schema-2 marker
///     additionally carries <c>schemaVersion = 2</c>, a finite <c>grayscaleDetectionThreshold</c>,
///     the <c>modelsUsed</c> object and the ordered <c>pages</c> array. Unknown root fields are
///     captured in <see cref="ExtensionData" /> and preserved through a full rewrite; unknown
///     nested fields are only tolerated on read.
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
    ///     Marker schema version. Absent/null on legacy markers, 1 for an explicit legacy marker
    ///     and 2 for the per-page schema. Any other integer is unsupported and makes the marker
    ///     unreadable. Omitted from the output when null.
    /// </summary>
    [JsonPropertyName("schemaVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SchemaVersion { get; set; }

    /// <summary>
    ///     Schema-2 grayscale detection threshold in effect for the run (finite number). Null on
    ///     schema-1 documents and omitted when null.
    /// </summary>
    [JsonPropertyName("grayscaleDetectionThreshold")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? GrayscaleDetectionThreshold { get; set; }

    /// <summary>
    ///     Schema-2 models used by the pages, keyed by the canonical decimal model id string.
    ///     Null on schema-1 documents and omitted when null.
    /// </summary>
    [JsonPropertyName("modelsUsed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, UpscalerMarkerModelInfoJsonDto>? ModelsUsed { get; set; }

    /// <summary>
    ///     Schema-2 per-page metadata in page-index order (there is no pageIndex field). Null on
    ///     schema-1 documents and omitted when null.
    /// </summary>
    [JsonPropertyName("pages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UpscalerMarkerPageJsonDto>? Pages { get; set; }

    /// <summary>
    ///     Root fields this build does not know. They survive the profile-only raw patch verbatim
    ///     and are re-emitted on a full rewrite (even when the existing marker's pages no longer
    ///     align with the archive, provided the root profile fields are valid). Unknown fields
    ///     nested inside root objects such as <c>modelsUsed</c> or a page's nested objects are not
    ///     carried through a full rewrite.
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
///     Tolerant nullable <see cref="CompressionFormat" /> converter for the marker's per-page
///     encoding snapshot: a JSON number (the shared numbering, where 0 = Avif is a defined value
///     and must not be confused with "unknown"), a numeric string, an enum member name
///     (case-insensitive) or a display/extension spelling ("AVIF", "PNG", "WebP", "JPEG", "JPG")
///     all resolve; anything unrecognized — an unknown token, an out-of-range or non-integral
///     number — resolves to null instead of throwing, so a legacy or hand-edited marker page never
///     fails to parse. Writes the numeric value when a defined format is present and null when it
///     is not (0 is written as 0 for Avif).
/// </summary>
public sealed class NullableCompressionFormatJsonConverter : JsonConverter<CompressionFormat?>
{
    public override CompressionFormat? Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                return reader.TryGetInt32(out int numeric) ? FromNumeric(numeric) : null;
            case JsonTokenType.String:
                return ReadString(reader.GetString());
            case JsonTokenType.Null:
                return null;
            default:
                return null;
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        CompressionFormat? value,
        JsonSerializerOptions options
    )
    {
        if (value is CompressionFormat format && Enum.IsDefined(format))
        {
            writer.WriteNumberValue((int)format);
        }
        else
        {
            writer.WriteNullValue();
        }
    }

    /// <summary>0..3 are the defined members; 0 (Avif) is valid, anything else is unknown.</summary>
    private static CompressionFormat? FromNumeric(int numeric) =>
        numeric is >= 0 and <= 3 ? (CompressionFormat)numeric : null;

    private static CompressionFormat? ReadString(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        // Enum member names ("Avif", "Png", "Webp", "Jpg") case-insensitively; TryParse also
        // accepts numeric strings, which FromNumeric then bounds-checks.
        if (
            Enum.TryParse(token, ignoreCase: true, out CompressionFormat named)
            && Enum.IsDefined(named)
        )
        {
            return named;
        }

        if (int.TryParse(token, out int numeric))
        {
            return FromNumeric(numeric);
        }

        // The display-name spellings the UI shows and older markers may carry, plus the
        // extension-ish "jpg"/"jpeg" forms.
        string lowered = token.Trim().ToLowerInvariant();
        return lowered switch
        {
            "avif" => CompressionFormat.Avif,
            "png" => CompressionFormat.Png,
            "webp" => CompressionFormat.Webp,
            "jpg" or "jpeg" => CompressionFormat.Jpg,
            _ => null,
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
///     Maps between the shared <see cref="PageUpscaleMetadata" /> DTO and the flat spool-journal
///     JSON form (<see cref="PageUpscaleJsonDto" />). This flat shape is owned by the spool journal
///     and is deliberately kept stable; the <c>upscaler.json</c> marker's nested schema-2 shape is
///     mapped by <see cref="UpscalerMarkerMetadataMapping" /> instead.
///     Both directions normalize: undefined enum values collapse to their <c>Unknown</c> member
///     (a nullable <see cref="CompressionFormat" />, which has no Unknown member, collapses to
///     null), <see cref="PageUpscaleMetadata.ModelFileName" /> is reduced to a base name, entry
///     names are canonicalized to the archive form and timestamps are carried as UTC.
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
            SourceEntryName = NormalizeEntryName(metadata.SourceEntryName),
            OutputEntryName = NormalizeEntryName(metadata.OutputEntryName),
            CompressionFormat = NormalizeCompressionFormat(metadata.CompressionFormat),
            Quality = metadata.Quality,
            ExtensionData = CloneExtensionData(metadata.ExtensionData),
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
            SourceEntryName = NormalizeEntryName(dto.SourceEntryName),
            OutputEntryName = NormalizeEntryName(dto.OutputEntryName),
            CompressionFormat = NormalizeCompressionFormat(dto.CompressionFormat),
            Quality = dto.Quality,
            ExtensionData = CloneExtensionData(dto.ExtensionData),
        };
    }

    /// <summary>
    ///     Deep-copies the unknown-field carrier: a <see cref="JsonElement" /> is only valid while
    ///     the document that produced it lives, so a record must not hold elements anchored to a
    ///     marker read or journal parse that is about to be disposed.
    /// </summary>
    private static Dictionary<string, JsonElement>? CloneExtensionData(
        Dictionary<string, JsonElement>? extensionData
    ) =>
        extensionData is null
            ? null
            : extensionData.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Clone(),
                StringComparer.Ordinal
            );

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

    /// <summary>
    ///     Normalizes a relative archive entry name to the canonical marker form: forward slashes,
    ///     no leading <c>./</c> or <c>/</c> (the same rule <see
    ///     cref="PreprocessedPageMetadata.NormalizeEntryName" /> applies), or null
    ///     when empty. Directories are kept — the name is an archive entry name, not a base name.
    /// </summary>
    private static string? NormalizeEntryName(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return null;
        }

        string normalized = PreprocessedPageMetadata.NormalizeEntryName(entryName!);
        return normalized.Length == 0 ? null : normalized;
    }

    /// <summary>
    ///     Collapses an undefined <see cref="CompressionFormat" /> value to null. Unlike the
    ///     non-nullable enums there is no Unknown member: 0 (Avif) is defined and survives, while
    ///     an undefined number reads as "unknown" everywhere else.
    /// </summary>
    private static CompressionFormat? NormalizeCompressionFormat(CompressionFormat? value) =>
        value is CompressionFormat format && Enum.IsDefined(format) ? format : null;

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

/// <summary>
///     Maps between the shared <see cref="PageUpscaleMetadata" /> DTO and the nested schema-2
///     <c>upscaler.json</c> marker document. Root values are inherited by pages (scale factor,
///     compression format and quality unless the page overrides them / carries an encoding
///     snapshot); <see cref="UpscaleModel" /> plus canonical model file names come from the root
///     <c>modelsUsed</c> object; entry names follow the archive's actual image entries when the
///     caller supplies them. Undefined enum values collapse to their <c>Unknown</c> member and
///     timestamps are carried as UTC. Unknown top-level page fields ride in
///     <see cref="PageUpscaleMetadata.ExtensionData" />; unknown nested fields are tolerated on
///     read but are not carried through the mapping or a full rewrite. On read,
///     <c>upscalerConfig.scalingFactor</c> maps to the page scale factor while
///     <c>upscalerConfig.compressionFormat</c>/<c>quality</c> are accepted as profile config
///     overrides and are not aliased into the actual output encoding snapshot.
/// </summary>
public static class UpscalerMarkerMetadataMapping
{
    /// <summary>
    ///     Maps every page of a validated schema-2 marker document, in page order. A schema-1
    ///     document (no <c>pages</c>) maps to an empty list.
    /// </summary>
    /// <param name="document">The parsed marker document.</param>
    /// <param name="archiveEntryNames">
    ///     The archive's ordered supported image entry names, when the marker was aligned with an
    ///     archive; the actual entry names (with extension) then become each page's
    ///     <see cref="PageUpscaleMetadata.OutputEntryName" />.
    /// </param>
    public static IReadOnlyList<PageUpscaleMetadata> FromMarkerDocument(
        UpscalerJsonDocumentDto document,
        IReadOnlyList<string>? archiveEntryNames = null
    )
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Pages is null)
        {
            return [];
        }

        if (archiveEntryNames is not null && archiveEntryNames.Count != document.Pages.Count)
        {
            throw new ArgumentException(
                "The archive entry list does not match the marker page count.",
                nameof(archiveEntryNames)
            );
        }

        var pages = new List<PageUpscaleMetadata>(document.Pages.Count);
        for (int index = 0; index < document.Pages.Count; index++)
        {
            pages.Add(
                FromMarkerPage(
                    document,
                    index,
                    archiveEntryNames is null ? null : archiveEntryNames[index]
                )
            );
        }

        return pages;
    }

    /// <summary>
    ///     Maps one validated schema-2 marker page (by page-index position in
    ///     <see cref="UpscalerJsonDocumentDto.Pages" />) to the shared metadata record.
    /// </summary>
    /// <param name="document">The parsed marker document.</param>
    /// <param name="pageIndex">Zero-based index into the document's ordered page list.</param>
    /// <param name="archiveEntryName">
    ///     The actual upscaled archive entry name (with extension) when this page is aligned with
    ///     an archive; null for a standalone mapping, which falls back to the marker page's
    ///     extension-less <c>fileName</c>.
    /// </param>
    public static PageUpscaleMetadata FromMarkerPage(
        UpscalerJsonDocumentDto document,
        int pageIndex,
        string? archiveEntryName = null
    )
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Pages is null || pageIndex < 0 || pageIndex >= document.Pages.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageIndex),
                "The marker document has no page at that index."
            );
        }

        UpscalerMarkerPageJsonDto page = document.Pages[pageIndex];
        UpscalerMarkerPageUpscalerConfigJsonDto config = page.UpscalerConfig
            ?? throw new InvalidOperationException("Marker page has no upscalerConfig.");
        if (document.ModelsUsed is null)
        {
            throw new InvalidOperationException("Marker document has no modelsUsed.");
        }

        string modelKey = config.Model.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (
            !document.ModelsUsed.TryGetValue(
                modelKey,
                out UpscalerMarkerModelInfoJsonDto? modelInfo
            )
        )
        {
            throw new InvalidOperationException(
                $"Marker page model id {config.Model} is not present in modelsUsed."
            );
        }

        UpscaleModel model;
        if (config.Model is >= 1 and <= 64 && Enum.IsDefined((UpscaleModel)config.Model))
        {
            model = (UpscaleModel)config.Model;
        }
        else if (config.Model >= UpscalerMarkerSchemaLimits.CustomModelIdMinimum)
        {
            model = UpscaleModel.Unknown;
        }
        else
        {
            throw new InvalidOperationException(
                $"Marker page model id {config.Model} is not a known or custom model id."
            );
        }

        UpscalerMarkerPageDimensionsJsonDto dimensions = page.Dimensions
            ?? throw new InvalidOperationException("Marker page has no dimensions.");

        ScaleFactor scaleFactor = config.ScalingFactor is int pageScale
            ? (ScaleFactor)pageScale
            : (ScaleFactor)document.ScalingFactor;

        CompressionFormat compressionFormat = page.Encoding?.CompressionFormat
            ?? document.CompressionFormat;
        int quality = page.Encoding?.Quality ?? document.Quality;

        int? maxDimension = null;
        bool maxDimensionSelected = false;
        bool maxDimensionApplied = false;
        double? smartDownscaleFactor = null;
        if (page.Preprocessing is UpscalerMarkerPagePreprocessingJsonDto preprocessing)
        {
            smartDownscaleFactor = preprocessing.SmartDownscale;
            if (preprocessing.MaxDimension is int configuredMax)
            {
                maxDimension = configuredMax;
                maxDimensionSelected = true;
                maxDimensionApplied = preprocessing.MaxDimensionApplied ?? false;
            }
        }

        string normalizedFileName = NormalizeEntryName(page.FileName)!;
        string? normalizedArchiveEntry = NormalizeEntryName(archiveEntryName);
        string outputEntryName = normalizedArchiveEntry ?? normalizedFileName;
        string sourceEntryName = NormalizeEntryName(page.RawSourceFileName)
            ?? normalizedArchiveEntry
            ?? normalizedFileName;

        return new PageUpscaleMetadata
        {
            PageIndex = pageIndex,
            Model = model,
            ModelFileName = NormalizeBaseModelFileName(modelInfo.FileName),
            UpscalerVersion = config.UpscalerVersion,
            ExecutionSide = ParseExecutionSide(config.ExecutionSide),
            UpscaledAtUtc = ToUtc(page.UpscaledAtUtc),
            OriginalWidth = dimensions.Original.Width,
            OriginalHeight = dimensions.Original.Height,
            PreprocessedWidth = dimensions.Preprocessed?.Width ?? dimensions.Original.Width,
            PreprocessedHeight = dimensions.Preprocessed?.Height ?? dimensions.Original.Height,
            UpscaledWidth = dimensions.Final.Width,
            UpscaledHeight = dimensions.Final.Height,
            ScaleFactor = Enum.IsDefined(scaleFactor) ? scaleFactor : ScaleFactor.Unknown,
            MaxDimension = maxDimension,
            MaxDimensionSelected = maxDimensionSelected,
            MaxDimensionApplied = maxDimensionApplied,
            SmartDownscaleFactor = smartDownscaleFactor,
            IsGrayscale = !page.IsColor,
            SourceEntryName = sourceEntryName,
            OutputEntryName = outputEntryName,
            CompressionFormat = Enum.IsDefined(compressionFormat) ? compressionFormat : null,
            Quality = quality,
            ExtensionData = CloneExtensionData(page.ExtensionData),
        };
    }

    internal static string? NormalizeEntryName(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return null;
        }

        string normalized = PreprocessedPageMetadata.NormalizeEntryName(entryName!);
        return normalized.Length == 0 ? null : normalized;
    }

    internal static string? NormalizeBaseModelFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string normalized = fileName!.Replace('\\', '/');
        normalized = normalized[(normalized.LastIndexOf('/') + 1)..];
        return normalized.Length == 0 ? null : normalized;
    }

    internal static string StripExtension(string entryName)
    {
        string extension = Path.GetExtension(entryName);
        return extension.Length == 0 ? entryName : entryName[..^extension.Length];
    }

    internal static DateTime? ToUtc(DateTime? value) =>
        value is DateTime instant
            ? instant.Kind switch
            {
                DateTimeKind.Utc => instant,
                DateTimeKind.Local => instant.ToUniversalTime(),
                _ => DateTime.SpecifyKind(instant, DateTimeKind.Utc),
            }
            : null;

    internal static Dictionary<string, JsonElement>? CloneExtensionData(
        Dictionary<string, JsonElement>? extensionData
    ) =>
        extensionData is null
            ? null
            : extensionData.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Clone(),
                StringComparer.Ordinal
            );

    private static UpscaleExecutionSide ParseExecutionSide(string executionSide) =>
        executionSide switch
        {
            string side when string.Equals(side, "server", StringComparison.OrdinalIgnoreCase) =>
                UpscaleExecutionSide.Server,
            string side when string.Equals(side, "worker", StringComparison.OrdinalIgnoreCase) =>
                UpscaleExecutionSide.Worker,
            _ => throw new InvalidOperationException(
                $"Marker page executionSide '{executionSide}' is neither 'server' nor 'worker'."
            ),
        };
}

/// <summary>Shared limits of the schema-2 marker model id space.</summary>
public static class UpscalerMarkerSchemaLimits
{
    /// <summary>
    ///     Model ids at or above this value are custom/user models; ids between the last shipped
    ///     model id and this threshold are reserved and invalid.
    /// </summary>
    public const int CustomModelIdMinimum = 1_000_000;

    /// <summary>Highest shipped model id (the last defined <see cref="UpscaleModel" /> value).</summary>
    public const int MaxShippedModelId = 64;

    /// <summary>Current per-page marker schema version.</summary>
    public const int CurrentSchemaVersion = 2;
}
