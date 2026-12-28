using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

[RegisterScoped]
public class UpscalerJsonHandlingService(
    ILogger<UpscalerJsonHandlingService> logger,
    IFileSystem fileSystem,
    IOptions<UpscalerConfig>? upscalerConfig = null,
    IUpscaleModelFileLookup? modelFileLookup = null
) : IUpscalerJsonHandlingService
{
    /// <summary>The marker's zip entry name, compared exactly (no case folding).</summary>
    private const string MarkerEntryName = "upscaler.json";

    /// <summary>Schema version a full per-page write stamps into the marker.</summary>
    private const int CurrentMarkerSchemaVersion = UpscalerMarkerSchemaLimits.CurrentSchemaVersion;

    private const double DefaultGrayscaleDetectionThreshold = 12.0;

    public async Task<UpscalerProfileJsonDto?> ReadUpscalerJsonAsync(
        string cbzFilePath,
        CancellationToken cancellationToken
    )
    {
        if (!cbzFilePath.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!File.Exists(cbzFilePath))
        {
            return null;
        }

        try
        {
            await using ZipArchive archive = await ZipFile.OpenReadAsync(
                cbzFilePath,
                cancellationToken
            );
            ZipArchiveEntry? upscalerJsonEntry = archive.GetEntry(MarkerEntryName);
            if (upscalerJsonEntry != null)
            {
                await using Stream stream = await upscalerJsonEntry.OpenAsync(cancellationToken);
                UpscalerProfileJsonDto? upscalerProfileDto = await JsonSerializer.DeserializeAsync(
                    stream,
                    UpscalerJsonContext.Default.UpscalerProfileJsonDto,
                    cancellationToken
                );
                return upscalerProfileDto;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking for upscaler.json in {Path}", cbzFilePath);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<UpscalerMarkerReadResult> ReadUpscalerMarkerAsync(
        string cbzFilePath,
        CancellationToken cancellationToken
    )
    {
        if (!cbzFilePath.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            return MarkerNotFound();
        }

        if (!File.Exists(cbzFilePath))
        {
            return MarkerNotFound();
        }

        try
        {
            await using ZipArchive archive = await ZipFile.OpenReadAsync(
                cbzFilePath,
                cancellationToken
            );
            List<ZipArchiveEntry> markerEntries = archive
                .Entries.Where(entry =>
                    string.Equals(entry.FullName, MarkerEntryName, StringComparison.Ordinal)
                )
                .ToList();
            if (markerEntries.Count == 0)
            {
                return MarkerNotFound();
            }

            if (markerEntries.Count > 1)
            {
                return MarkerUnreadable("archive contains multiple upscaler.json entries");
            }

            // The entry stream is read to completion and disposed before anything else touches the
            // archive, so a later rewrite (or the reader's own disposal) never races an open stream.
            string content;
            await using (Stream stream = await markerEntries[0].OpenAsync(cancellationToken))
            using (var reader = new StreamReader(stream))
            {
                content = await reader.ReadToEndAsync(cancellationToken);
            }

            IReadOnlyList<string> archiveImageEntryNames = GetArchiveImageEntryNames(archive);
            return ParseMarker(content, archiveImageEntryNames);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error reading upscaler.json from {Path}", cbzFilePath);
            return MarkerUnreadable($"upscaler.json could not be read ({ex.Message})");
        }
    }

    /// <summary>
    ///     Synchronous sibling of <see cref="ReadUpscalerMarkerAsync" /> with identical outcome
    ///     and validation. Callers that run on a captured single-threaded
    ///     <see cref="SynchronizationContext" /> (e.g. a Blazor renderer) must not block the
    ///     async read on that context — it would deadlock — so they use this reader instead.
    ///     Not on <see cref="IUpscalerJsonHandlingService" />: the interface stays async-only,
    ///     and only the concrete service (the one DI registers) offers the sync path.
    /// </summary>
    public UpscalerMarkerReadResult ReadUpscalerMarker(
        string cbzFilePath,
        CancellationToken cancellationToken
    )
    {
        if (!cbzFilePath.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            return MarkerNotFound();
        }

        if (!File.Exists(cbzFilePath))
        {
            return MarkerNotFound();
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using ZipArchive archive = ZipFile.OpenRead(cbzFilePath);
            List<ZipArchiveEntry> markerEntries = archive
                .Entries.Where(entry =>
                    string.Equals(entry.FullName, MarkerEntryName, StringComparison.Ordinal)
                )
                .ToList();
            if (markerEntries.Count == 0)
            {
                return MarkerNotFound();
            }

            if (markerEntries.Count > 1)
            {
                return MarkerUnreadable("archive contains multiple upscaler.json entries");
            }

            string content;
            using (Stream stream = markerEntries[0].Open())
            using (var reader = new StreamReader(stream))
            {
                content = reader.ReadToEnd();
            }

            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<string> archiveImageEntryNames = GetArchiveImageEntryNames(archive);
            return ParseMarker(content, archiveImageEntryNames);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error reading upscaler.json from {Path}", cbzFilePath);
            return MarkerUnreadable($"upscaler.json could not be read ({ex.Message})");
        }
    }

    private static IReadOnlyList<string> GetArchiveImageEntryNames(ZipArchive archive) =>
        ArchivePageEnumerator
            .SelectOrderedImageEntries(archive)
            .Select(entry => entry.FullName)
            .ToList();

    /// <summary>
    ///     Strictly validates and parses marker content. Schema 1 (absent/null or explicit
    ///     <c>schemaVersion = 1</c>) carries only the five legacy root profile fields; schema 2
    ///     requires <c>schemaVersion = 2</c>, a finite threshold, a valid <c>modelsUsed</c> object
    ///     and a complete, strict <c>pages</c> array. Every malformed or incomplete v2 marker is
    ///     unreadable — malformed pages are never dropped. A v2 marker read from an archive is
    ///     additionally checked against the archive's ordered image entries: the page count and
    ///     every extension-less entry stem must match. Any schema version other than 1 or 2 is
    ///     unreadable as an unsupported version. Unknown root and top-level page fields are
    ///     tolerated and captured in extension data; unknown nested fields (inside
    ///     <c>modelsUsed</c>, <c>upscalerConfig</c>, <c>preprocessing</c>, <c>dimensions</c> or
    ///     <c>encoding</c>) are tolerated on read but are not carried through a full rewrite.
    /// </summary>
    private static UpscalerMarkerReadResult ParseMarker(
        string content,
        IReadOnlyList<string>? archiveImageEntryNames
    )
    {
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(content);
        }
        catch (JsonException ex)
        {
            return MarkerUnreadable($"upscaler.json is not valid JSON ({ex.Message})");
        }

        try
        {
            using (parsed)
            {
                JsonElement root = parsed.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return MarkerUnreadable("upscaler.json root is not a JSON object");
                }

                int? schemaVersion = null;
                if (
                    TryFindProperty(root, "schemaVersion", out JsonElement schemaVersionElement)
                    && schemaVersionElement.ValueKind != JsonValueKind.Null
                )
                {
                    if (
                        schemaVersionElement.ValueKind != JsonValueKind.Number
                        || !schemaVersionElement.TryGetInt32(out int versionNumber)
                    )
                    {
                        return MarkerUnreadable("upscaler.json has a non-integer schemaVersion");
                    }

                    if (versionNumber is not (1 or 2))
                    {
                        return MarkerUnreadable(
                            $"upscaler.json has unsupported schemaVersion {versionNumber}"
                        );
                    }

                    schemaVersion = versionNumber;
                }

                bool isV2 = schemaVersion == 2;
                string? rootError = ValidateLegacyFiveRootFields(root, requireV2ScaleRange: isV2);
                if (rootError is not null)
                {
                    return MarkerUnreadable(rootError);
                }

                if (!isV2)
                {
                    if (
                        TryFindProperty(root, "pages", out _)
                        || TryFindProperty(root, "modelsUsed", out _)
                        || TryFindProperty(root, "grayscaleDetectionThreshold", out _)
                    )
                    {
                        return MarkerUnreadable(
                            "upscaler.json legacy marker must not contain pages, modelsUsed or grayscaleDetectionThreshold"
                        );
                    }
                }
                else
                {
                    string? v2Error = ValidateV2Root(root, out List<string> pageFileNames);
                    if (v2Error is not null)
                    {
                        return MarkerUnreadable(v2Error);
                    }

                    if (archiveImageEntryNames is not null)
                    {
                        string? alignmentError = ValidateV2ArchiveAlignment(
                            pageFileNames,
                            archiveImageEntryNames
                        );
                        if (alignmentError is not null)
                        {
                            return MarkerUnreadable(alignmentError);
                        }
                    }
                }
            }

            UpscalerJsonDocumentDto document;
            try
            {
                document = JsonSerializer.Deserialize<UpscalerJsonDocumentDto>(
                    content,
                    UpscalerJsonContext.Default.UpscalerJsonDocumentDto
                ) ?? throw new JsonException("upscaler.json deserialized to null");
            }
            catch (JsonException ex)
            {
                return MarkerUnreadable($"upscaler.json could not be parsed ({ex.Message})");
            }

            return new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.Found, document);
        }
        catch (JsonException ex)
        {
            return MarkerUnreadable($"upscaler.json could not be parsed ({ex.Message})");
        }
    }

    /// <summary>
    ///     The strict root five-field rules of the legacy marker (also re-used by profile-only
    ///     raw patching): non-blank name, defined method/format, positive scaling factor (1..4 for
    ///     a schema-2 marker), non-negative quality. Returns null when valid.
    /// </summary>
    private static string? ValidateLegacyFiveRootFields(JsonElement root, bool requireV2ScaleRange)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return "upscaler.json root is not a JSON object";
        }

        if (
            !TryFindProperty(root, "name", out JsonElement name)
            || name.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(name.GetString())
        )
        {
            return "upscaler.json is missing a non-blank name";
        }

        if (
            !TryFindProperty(root, "upscalerMethod", out JsonElement upscalerMethod)
            || !IsDefinedEnumToken<UpscalerMethod>(upscalerMethod)
        )
        {
            return "upscaler.json has an undefined upscalerMethod";
        }

        bool scalingFactorValid = false;
        if (
            TryFindProperty(root, "scalingFactor", out JsonElement scalingFactor)
            && scalingFactor.ValueKind == JsonValueKind.Number
            && scalingFactor.TryGetInt32(out int factor)
        )
        {
            scalingFactorValid = requireV2ScaleRange ? factor is >= 1 and <= 4 : factor > 0;
        }

        if (!scalingFactorValid)
        {
            return requireV2ScaleRange
                ? "upscaler.json scalingFactor must be between 1 and 4"
                : "upscaler.json has a non-positive scalingFactor";
        }

        if (
            !TryFindProperty(root, "compressionFormat", out JsonElement compressionFormat)
            || !IsDefinedEnumToken<CompressionFormat>(compressionFormat)
        )
        {
            return "upscaler.json has an undefined compressionFormat";
        }

        if (
            !TryFindProperty(root, "quality", out JsonElement quality)
            || quality.ValueKind != JsonValueKind.Number
            || !quality.TryGetInt32(out int qualityValue)
            || qualityValue < 0
        )
        {
            return "upscaler.json has an invalid quality";
        }

        return null;
    }

    private static string? ValidateV2Root(JsonElement root, out List<string> pageFileNames)
    {
        pageFileNames = [];

        if (
            !TryFindProperty(root, "grayscaleDetectionThreshold", out JsonElement threshold)
            || threshold.ValueKind != JsonValueKind.Number
            || !threshold.TryGetDouble(out double thresholdValue)
            || !double.IsFinite(thresholdValue)
        )
        {
            return "upscaler.json schema-2 marker is missing a finite grayscaleDetectionThreshold";
        }

        if (
            !TryFindProperty(root, "modelsUsed", out JsonElement modelsUsed)
            || modelsUsed.ValueKind != JsonValueKind.Object
        )
        {
            return "upscaler.json schema-2 marker is missing the modelsUsed object";
        }

        var models = new Dictionary<int, string>();
        foreach (JsonProperty modelProperty in modelsUsed.EnumerateObject())
        {
            if (!TryParseCanonicalModelId(modelProperty.Name, out int modelId))
            {
                return $"upscaler.json modelsUsed key '{modelProperty.Name}' is not a canonical decimal model id";
            }

            if (models.ContainsKey(modelId))
            {
                return $"upscaler.json modelsUsed contains duplicate model id {modelId}";
            }

            if (
                modelId <= 0
                || (
                    modelId > UpscalerMarkerSchemaLimits.MaxShippedModelId
                    && modelId < UpscalerMarkerSchemaLimits.CustomModelIdMinimum
                )
            )
            {
                return $"upscaler.json modelsUsed model id {modelId} is invalid or reserved";
            }

            if (modelProperty.Value.ValueKind != JsonValueKind.Object)
            {
                return $"upscaler.json modelsUsed[{modelId}] must be a JSON object";
            }

            if (
                !TryFindProperty(modelProperty.Value, "fileName", out JsonElement fileNameElement)
                || fileNameElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(fileNameElement.GetString())
            )
            {
                return $"upscaler.json modelsUsed[{modelId}] is missing a non-blank fileName";
            }

            string fileName = fileNameElement.GetString()!;
            if (fileName.Contains('/') || fileName.Contains('\\'))
            {
                return $"upscaler.json modelsUsed[{modelId}].fileName must be a base file name";
            }

            if (modelId <= UpscalerMarkerSchemaLimits.MaxShippedModelId)
            {
                if (!Enum.IsDefined((UpscaleModel)modelId))
                {
                    return $"upscaler.json modelsUsed model id {modelId} is not a defined shipped model";
                }

                string? canonical = UpscaleModelMapping.GetFileName((UpscaleModel)modelId);
                if (!string.Equals(fileName, canonical, StringComparison.Ordinal))
                {
                    return $"upscaler.json modelsUsed[{modelId}].fileName must be the canonical shipped file name '{canonical}'";
                }
            }
            else if (UpscaleModelMapping.FromFileNameOrUnknown(fileName) != UpscaleModel.Unknown)
            {
                return $"upscaler.json modelsUsed[{modelId}].fileName maps to a shipped model";
            }

            models[modelId] = fileName;
        }

        if (
            !TryFindProperty(root, "pages", out JsonElement pages)
            || pages.ValueKind != JsonValueKind.Array
        )
        {
            return "upscaler.json schema-2 marker is missing the pages array";
        }

        var seenFileNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement page in pages.EnumerateArray())
        {
            string? pageError = ValidateV2Page(page, models, seenFileNames, out string? fileName);
            if (pageError is not null)
            {
                return pageError;
            }

            pageFileNames.Add(fileName!);
        }

        return null;
    }

    private static bool TryParseCanonicalModelId(string key, out int modelId)
    {
        modelId = 0;
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
        {
            return false;
        }

        if (
            !string.Equals(
                key,
                parsed.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal
            )
        )
        {
            return false;
        }

        modelId = parsed;
        return true;
    }

    private static string? ValidateV2Page(
        JsonElement page,
        Dictionary<int, string> models,
        HashSet<string> seenFileNames,
        out string? fileName
    )
    {
        fileName = null;
        if (page.ValueKind != JsonValueKind.Object)
        {
            return "upscaler.json pages entries must be JSON objects";
        }

        if (
            !TryFindProperty(page, "fileName", out JsonElement fileNameElement)
            || fileNameElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(fileNameElement.GetString())
        )
        {
            return "upscaler.json page is missing a non-blank fileName";
        }

        string candidateFileName = fileNameElement.GetString()!;
        string? pathError = ValidateCanonicalRelativePath(
            candidateFileName,
            requireExtension: false
        );
        if (pathError is not null)
        {
            return $"upscaler.json page fileName '{candidateFileName}' {pathError}";
        }

        if (!seenFileNames.Add(candidateFileName))
        {
            return $"upscaler.json pages contains duplicate fileName '{candidateFileName}'";
        }

        fileName = candidateFileName;

        if (TryFindProperty(page, "rawSourceFileName", out JsonElement rawSource))
        {
            if (
                rawSource.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(rawSource.GetString())
            )
            {
                return "upscaler.json page rawSourceFileName must be a non-blank string when present";
            }

            string rawCandidate = rawSource.GetString()!;
            string? rawError = ValidateCanonicalRelativePath(rawCandidate, requireExtension: true);
            if (rawError is not null)
            {
                return $"upscaler.json page rawSourceFileName '{rawCandidate}' {rawError}";
            }
        }

        if (
            !TryFindProperty(page, "upscalerConfig", out JsonElement upscalerConfigElement)
            || upscalerConfigElement.ValueKind != JsonValueKind.Object
        )
        {
            return "upscaler.json page is missing the upscalerConfig object";
        }

        string? configError = ValidateV2PageUpscalerConfig(upscalerConfigElement, models);
        if (configError is not null)
        {
            return configError;
        }

        if (TryFindProperty(page, "preprocessing", out JsonElement preprocessing))
        {
            string? preprocessingError = ValidatePreprocessing(preprocessing);
            if (preprocessingError is not null)
            {
                return preprocessingError;
            }
        }

        if (
            !TryFindProperty(page, "dimensions", out JsonElement dimensions)
            || dimensions.ValueKind != JsonValueKind.Object
        )
        {
            return "upscaler.json page is missing the dimensions object";
        }

        if (
            !TryFindProperty(dimensions, "original", out JsonElement original)
            || !TryFindProperty(dimensions, "final", out JsonElement final)
        )
        {
            return "upscaler.json page dimensions must contain original and final";
        }

        string? originalError = ValidateDimensionValue(original, "original");
        if (originalError is not null)
        {
            return originalError;
        }

        string? finalError = ValidateDimensionValue(final, "final");
        if (finalError is not null)
        {
            return finalError;
        }

        if (TryFindProperty(dimensions, "preprocessed", out JsonElement preprocessed))
        {
            string? preprocessedError = ValidateDimensionValue(preprocessed, "preprocessed");
            if (preprocessedError is not null)
            {
                return preprocessedError;
            }
        }

        if (
            !TryFindProperty(page, "upscaledAt", out JsonElement upscaledAt)
            || upscaledAt.ValueKind != JsonValueKind.String
            || !TryParseIsoUtc(upscaledAt.GetString())
        )
        {
            return "upscaler.json page is missing a valid ISO UTC upscaledAt timestamp";
        }

        if (TryFindProperty(page, "encoding", out JsonElement encoding))
        {
            string? encodingError = ValidateEncoding(encoding);
            if (encodingError is not null)
            {
                return encodingError;
            }
        }

        if (
            !TryFindProperty(page, "isColor", out JsonElement isColor)
            || (isColor.ValueKind != JsonValueKind.True && isColor.ValueKind != JsonValueKind.False)
        )
        {
            return "upscaler.json page is missing a boolean isColor";
        }

        return null;
    }

    private static string? ValidateV2PageUpscalerConfig(
        JsonElement config,
        Dictionary<int, string> models
    )
    {
        if (
            !TryFindProperty(config, "upscalerVersion", out JsonElement upscalerVersion)
            || upscalerVersion.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(upscalerVersion.GetString())
        )
        {
            return "upscaler.json page upscalerConfig is missing a non-blank upscalerVersion";
        }

        if (
            !TryFindProperty(config, "executionSide", out JsonElement executionSide)
            || executionSide.ValueKind != JsonValueKind.String
            || !IsServerOrWorker(executionSide.GetString())
        )
        {
            return "upscaler.json page upscalerConfig executionSide must be 'server' or 'worker'";
        }

        if (
            !TryFindProperty(config, "model", out JsonElement model)
            || model.ValueKind != JsonValueKind.Number
            || !model.TryGetInt32(out int modelId)
        )
        {
            return "upscaler.json page upscalerConfig is missing a numeric model id";
        }

        if (!models.ContainsKey(modelId))
        {
            return $"upscaler.json page model id {modelId} is not present in modelsUsed";
        }

        if (TryFindProperty(config, "upscalerMethod", out JsonElement upscalerMethod))
        {
            if (
                upscalerMethod.ValueKind != JsonValueKind.Number
                || !upscalerMethod.TryGetInt32(out int methodValue)
                || !Enum.IsDefined((UpscalerMethod)methodValue)
            )
            {
                return "upscaler.json page upscalerConfig.upscalerMethod override is invalid";
            }
        }

        if (TryFindProperty(config, "scalingFactor", out JsonElement scalingFactor))
        {
            if (
                scalingFactor.ValueKind != JsonValueKind.Number
                || !scalingFactor.TryGetInt32(out int factorValue)
                || factorValue is < 1 or > 4
            )
            {
                return "upscaler.json page upscalerConfig.scalingFactor override must be between 1 and 4";
            }
        }

        if (TryFindProperty(config, "compressionFormat", out JsonElement compressionFormat))
        {
            if (
                compressionFormat.ValueKind != JsonValueKind.Number
                || !compressionFormat.TryGetInt32(out int formatValue)
                || formatValue is < 0 or > 3
            )
            {
                return "upscaler.json page upscalerConfig.compressionFormat override must be between 0 and 3";
            }
        }

        if (TryFindProperty(config, "quality", out JsonElement quality))
        {
            if (
                quality.ValueKind != JsonValueKind.Number
                || !quality.TryGetInt32(out int qualityValue)
                || qualityValue < 0
            )
            {
                return "upscaler.json page upscalerConfig.quality override must be a non-negative integer";
            }
        }

        return null;
    }

    private static bool IsServerOrWorker(string? side) =>
        string.Equals(side, "server", StringComparison.OrdinalIgnoreCase)
        || string.Equals(side, "worker", StringComparison.OrdinalIgnoreCase);

    private static string? ValidateCanonicalRelativePath(string path, bool requireExtension)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "is blank";
        }

        if (path.Contains('\\'))
        {
            return "must use forward slashes";
        }

        if (path.StartsWith('/') || path.StartsWith("./", StringComparison.Ordinal))
        {
            return "must be relative without a leading '/' or './'";
        }

        if (path.EndsWith('/'))
        {
            return "must not end with '/'";
        }

        if (path.Contains("//", StringComparison.Ordinal))
        {
            return "must not contain empty path segments";
        }

        string[] segments = path.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
        {
            return "must not contain empty, '.' or '..' segments";
        }

        if (!ArchiveEntryNameGuard.IsSafeEntryName(path))
        {
            return "is not a safe relative archive path";
        }

        if (requireExtension)
        {
            string lastSegment = segments[^1];
            int lastDot = lastSegment.LastIndexOf('.');
            if (lastDot <= 0 || lastDot == lastSegment.Length - 1)
            {
                return "must include a file extension";
            }
        }

        return null;
    }

    private static string? ValidatePreprocessing(JsonElement preprocessing)
    {
        if (preprocessing.ValueKind != JsonValueKind.Object)
        {
            return "upscaler.json page preprocessing must be a JSON object";
        }

        bool hasMaxDimension = false;
        bool anyPreprocessingField = false;

        if (TryFindProperty(preprocessing, "maxDimension", out JsonElement maxDimension))
        {
            anyPreprocessingField = true;
            if (
                maxDimension.ValueKind != JsonValueKind.Number
                || !maxDimension.TryGetInt32(out int maxValue)
                || maxValue <= 0
            )
            {
                return "upscaler.json page preprocessing.maxDimension must be a positive integer";
            }

            hasMaxDimension = true;
        }

        if (TryFindProperty(preprocessing, "maxDimensionApplied", out JsonElement applied))
        {
            anyPreprocessingField = true;
            if (applied.ValueKind != JsonValueKind.True && applied.ValueKind != JsonValueKind.False)
            {
                return "upscaler.json page preprocessing.maxDimensionApplied must be a boolean";
            }

            if (applied.ValueKind == JsonValueKind.True && !hasMaxDimension)
            {
                return "upscaler.json page preprocessing.maxDimensionApplied is only valid with maxDimension";
            }
        }

        if (TryFindProperty(preprocessing, "smartDownscale", out JsonElement smartDownscale))
        {
            anyPreprocessingField = true;
            if (
                smartDownscale.ValueKind != JsonValueKind.Number
                || !smartDownscale.TryGetDouble(out double factor)
                || !double.IsFinite(factor)
                || factor <= 0
                || factor >= 1
            )
            {
                return "upscaler.json page preprocessing.smartDownscale must be a number in (0,1)";
            }
        }

        return anyPreprocessingField
            ? null
            : "upscaler.json page preprocessing must contain at least one preprocessing field";
    }

    private static string? ValidateDimensionValue(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return $"upscaler.json page dimensions.{label} must be a JSON object";
        }

        if (
            !TryFindProperty(value, "width", out JsonElement width)
            || width.ValueKind != JsonValueKind.Number
            || !width.TryGetInt32(out int widthValue)
            || widthValue <= 0
        )
        {
            return $"upscaler.json page dimensions.{label} must have a positive width";
        }

        if (
            !TryFindProperty(value, "height", out JsonElement height)
            || height.ValueKind != JsonValueKind.Number
            || !height.TryGetInt32(out int heightValue)
            || heightValue <= 0
        )
        {
            return $"upscaler.json page dimensions.{label} must have a positive height";
        }

        return null;
    }

    private static string? ValidateEncoding(JsonElement encoding)
    {
        if (encoding.ValueKind != JsonValueKind.Object)
        {
            return "upscaler.json page encoding must be a JSON object";
        }

        if (
            !TryFindProperty(encoding, "compressionFormat", out JsonElement compressionFormat)
            || compressionFormat.ValueKind != JsonValueKind.Number
            || !compressionFormat.TryGetInt32(out int formatValue)
            || formatValue is < 0 or > 3
        )
        {
            return "upscaler.json page encoding must have a compressionFormat between 0 and 3";
        }

        if (
            !TryFindProperty(encoding, "quality", out JsonElement quality)
            || quality.ValueKind != JsonValueKind.Number
            || !quality.TryGetInt32(out int qualityValue)
            || qualityValue < 0
        )
        {
            return "upscaler.json page encoding must have a non-negative quality";
        }

        return null;
    }

    private static bool TryParseIsoUtc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        bool hasUtcSuffix =
            trimmed.EndsWith('Z')
            || trimmed.EndsWith('z')
            || trimmed.EndsWith("+00:00", StringComparison.Ordinal)
            || trimmed.EndsWith("-00:00", StringComparison.Ordinal);
        if (!hasUtcSuffix)
        {
            return false;
        }

        return DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsed
            )
            && parsed.Offset == TimeSpan.Zero;
    }

    private static string? ValidateV2ArchiveAlignment(
        List<string> pageFileNames,
        IReadOnlyList<string> archiveImageEntryNames
    )
    {
        if (pageFileNames.Count != archiveImageEntryNames.Count)
        {
            return $"upscaler.json schema-2 marker has {pageFileNames.Count} pages but the archive has {archiveImageEntryNames.Count} image entries";
        }

        for (int index = 0; index < pageFileNames.Count; index++)
        {
            string normalizedEntry = UpscalerMarkerMetadataMapping.NormalizeEntryName(
                archiveImageEntryNames[index]
            ) ?? string.Empty;
            string stem = UpscalerMarkerMetadataMapping.StripExtension(normalizedEntry);
            if (!string.Equals(stem, pageFileNames[index], StringComparison.Ordinal))
            {
                return $"upscaler.json page {index} fileName '{pageFileNames[index]}' does not match archive entry '{archiveImageEntryNames[index]}'";
            }
        }

        return null;
    }

    private static bool TryFindProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool IsDefinedEnumToken<T>(JsonElement element)
        where T : struct, Enum
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return (
                element.TryGetInt32(out int numeric)
                && Enum.IsDefined((T)Enum.ToObject(typeof(T), numeric))
            );
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            // Enum.TryParse also accepts numeric strings, matching JsonStringEnumConverter.
            return (
                Enum.TryParse<T>(element.GetString(), ignoreCase: true, out T parsed)
                && Enum.IsDefined(parsed)
            );
        }

        return false;
    }

    /// <inheritdoc />
    public async Task WriteUpscalerJsonToStagingFileAsync(
        string stagingFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        if (!IsStagingFilePath(stagingFilePath))
        {
            throw new ArgumentException(
                "WriteUpscalerJsonToStagingFileAsync only accepts a dot-prefixed .tmp staging sibling; "
                    + "use WriteUpscalerJsonToChapterAsync for a live chapter archive.",
                nameof(stagingFilePath)
            );
        }

        if (!File.Exists(stagingFilePath))
        {
            return;
        }

        await using ZipArchive archive = await ZipFile.OpenAsync(
            stagingFilePath,
            ZipArchiveMode.Update,
            cancellationToken
        );
        await WriteUpscalerJsonAsync(archive, profile, cancellationToken);
    }

    /// <inheritdoc />
    public async Task WriteUpscalerJsonToStagingFileAsync(
        string stagingFilePath,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata> pages,
        CancellationToken cancellationToken
    )
    {
        if (!IsStagingFilePath(stagingFilePath))
        {
            throw new ArgumentException(
                "WriteUpscalerJsonToStagingFileAsync only accepts a dot-prefixed .tmp staging sibling; "
                    + "use WriteUpscalerJsonToChapterAsync for a live chapter archive.",
                nameof(stagingFilePath)
            );
        }

        if (!File.Exists(stagingFilePath))
        {
            return;
        }

        await using ZipArchive archive = await ZipFile.OpenAsync(
            stagingFilePath,
            ZipArchiveMode.Update,
            cancellationToken
        );
        await WriteUpscalerJsonAsync(archive, profile, pages, cancellationToken);
    }

    /// <summary>
    ///     Raw in-place rewrite. Kept internal so callers outside Shared cannot bypass publication
    ///     safety on a live chapter; staging callers use
    ///     <see cref="WriteUpscalerJsonToStagingFileAsync" /> and live chapter writers use
    ///     <see cref="WriteUpscalerJsonToChapterAsync" />.
    /// </summary>
    internal async Task WriteUpscalerJsonAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(cbzFilePath))
        {
            return;
        }

        await using ZipArchive archive = await ZipFile.OpenAsync(
            cbzFilePath,
            ZipArchiveMode.Update,
            cancellationToken
        );
        await WriteUpscalerJsonAsync(archive, profile, cancellationToken);
    }

    private static bool IsStagingFilePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string name = Path.GetFileName(path);
        return name.StartsWith('.')
            && name.EndsWith(".tmp", StringComparison.Ordinal)
            && !name.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task WriteUpscalerJsonToChapterAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(cbzFilePath))
        {
            return;
        }

        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(
            cbzFilePath,
            cancellationToken
        );
        using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            cbzFilePath,
            "upscalerjson",
            logger
        );

        File.Copy(cbzFilePath, replacement.TempPath);
        await using (
            ZipArchive archive = await ZipFile.OpenAsync(
                replacement.TempPath,
                ZipArchiveMode.Update,
                cancellationToken
            )
        )
        {
            await WriteUpscalerJsonAsync(archive, profile, cancellationToken);
        }

        replacement.Commit(fileSystem);
    }

    /// <inheritdoc />
    public async Task WriteUpscalerJsonToChapterAsync(
        string cbzFilePath,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata> pages,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(cbzFilePath))
        {
            return;
        }

        using IDisposable chapterLock = await ChapterArchiveWriteGate.AcquireAsync(
            cbzFilePath,
            cancellationToken
        );
        using AtomicFileReplacement replacement = AtomicFileReplacement.Begin(
            cbzFilePath,
            "upscalerjson",
            logger
        );

        File.Copy(cbzFilePath, replacement.TempPath);
        await using (
            ZipArchive archive = await ZipFile.OpenAsync(
                replacement.TempPath,
                ZipArchiveMode.Update,
                cancellationToken
            )
        )
        {
            await WriteUpscalerJsonAsync(archive, profile, pages, cancellationToken);
        }

        replacement.Commit(fileSystem);
    }

    /// <inheritdoc />
    public Task WriteUpscalerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        CancellationToken cancellationToken
    ) => WriteMarkerAsync(archive, profile, pages: null, cancellationToken);

    /// <inheritdoc />
    public Task WriteUpscalerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata> pages,
        CancellationToken cancellationToken
    ) => WriteMarkerAsync(archive, profile, pages, cancellationToken);

    /// <summary>
    ///     The single read/merge/write path behind every write overload.
    ///     <para>
    ///     Profile-only writes (<paramref name="pages" /> null) never change the marker's version:
    ///     an existing exact <c>upscaler.json</c> entry whose raw JSON root is an object with the
    ///     five valid legacy profile fields (whatever its <c>schemaVersion</c>, including a future
    ///     one) has only those five root fields replaced in place, so <c>schemaVersion</c>,
    ///     <c>pages</c>, <c>modelsUsed</c>, the threshold and unknown nested fields survive
    ///     semantically untouched; a legacy v1 marker is never upgraded and v2 fields are never
    ///     added to it. Without a valid existing marker the legacy five-field profile JSON is
    ///     written.
    ///     </para>
    ///     <para>
    ///     Full writes (<paramref name="pages" /> non-null) write the strict schema-2 document only
    ///     when the supplied pages are metadata-complete (contiguous page indices 0..n-1, complete
    ///     profile/page fields, resolvable known or custom models) and align one-for-one with the
    ///     archive's ordered image entries (same page count, same extension-less stem at every
    ///     index). The document preserves unknown root fields from the existing marker — including
    ///     a stale v2 marker whose pages no longer align with the archive, as long as its root five
    ///     profile fields are valid — and unknown top-level page fields from the supplied page
    ///     metadata; unknown nested fields are not carried through a full rewrite. When the pages
    ///     are not metadata-complete or do not align with the archive (for example a degraded
    ///     repair/merge or a changed page set), no partial schema-2 document is written: a valid
    ///     existing schema-1 marker entry is left completely untouched (no delete/create, content
    ///     unchanged); otherwise the legacy five-field schema-1 profile-only marker is written.
    ///     A custom model file that cannot be resolved to a valid custom id fails with
    ///     <see cref="InvalidOperationException" /> before the marker is modified.
    ///     </para>
    ///     Duplicate exact-named marker entries are all deleted so exactly one marker remains
    ///     whenever a write happens.
    /// </summary>
    private async Task WriteMarkerAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata>? pages,
        CancellationToken cancellationToken
    )
    {
        string? existingContent = null;
        if (archive.Mode != ZipArchiveMode.Create)
        {
            List<ZipArchiveEntry> existingEntries = archive
                .Entries.Where(entry =>
                    string.Equals(entry.FullName, MarkerEntryName, StringComparison.Ordinal)
                )
                .ToList();
            if (existingEntries.Count == 1)
            {
                // Read the existing entry to completion and dispose its stream before any
                // delete/create: ZipArchive must never see a marker stream still open while it
                // rewrites the archive.
                await using (
                    Stream existingStream = await existingEntries[0].OpenAsync(cancellationToken)
                )
                using (var reader = new StreamReader(existingStream))
                {
                    existingContent = await reader.ReadToEndAsync(cancellationToken);
                }
            }
        }

        string? jsonString;
        if (pages is null)
        {
            jsonString = BuildProfileOnlyJson(existingContent, profile);
        }
        else
        {
            jsonString = await BuildFullMarkerJsonAsync(
                archive,
                profile,
                pages,
                existingContent,
                cancellationToken
            );
            if (jsonString is null)
            {
                // Degraded full write with a valid existing v1 marker: leave the entry untouched.
                return;
            }
        }

        if (archive.Mode != ZipArchiveMode.Create)
        {
            foreach (
                ZipArchiveEntry entry in archive
                    .Entries.Where(entry =>
                        string.Equals(entry.FullName, MarkerEntryName, StringComparison.Ordinal)
                    )
                    .ToList()
            )
            {
                entry.Delete();
            }
        }

        ZipArchiveEntry newEntry = archive.CreateEntry(MarkerEntryName);
        await using Stream stream = await newEntry.OpenAsync(cancellationToken);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(jsonString);
    }

    private static string BuildProfileOnlyJson(string? existingContent, UpscalerProfile profile) =>
        existingContent is not null
        && TryPatchExistingMarkerRoot(existingContent, profile, out string? patched)
            ? patched!
            : JsonSerializer.Serialize(
                ToProfileDto(profile),
                UpscalerJsonContext.Default.UpscalerProfileJsonDto
            );

    /// <summary>
    ///     Rewrites only the five legacy root profile fields inside an existing marker's raw JSON
    ///     object, preserving every other property (schemaVersion, pages, modelsUsed, threshold and
    ///     unknown fields) semantically verbatim. Returns false when the content is not a parseable
    ///     JSON object with valid legacy five-field root values (or one of the five is missing).
    /// </summary>
    private static bool TryPatchExistingMarkerRoot(
        string content,
        UpscalerProfile profile,
        out string? patchedJson
    )
    {
        patchedJson = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (ValidateLegacyFiveRootFields(root, requireV2ScaleRange: false) is not null)
            {
                return false;
            }

            using var stream = new MemoryStream();
            using (
                var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true })
            )
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    if (TryGetProfileRootField(property.Name, out string? field))
                    {
                        writer.WritePropertyName(property.Name);
                        switch (field)
                        {
                            case "name":
                                writer.WriteStringValue(profile.Name);
                                break;
                            case "upscalerMethod":
                                writer.WriteNumberValue((int)profile.UpscalerMethod);
                                break;
                            case "scalingFactor":
                                writer.WriteNumberValue((int)profile.ScalingFactor);
                                break;
                            case "compressionFormat":
                                writer.WriteNumberValue((int)profile.CompressionFormat);
                                break;
                            case "quality":
                                writer.WriteNumberValue(profile.Quality);
                                break;
                        }
                    }
                    else
                    {
                        property.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            patchedJson = Encoding.UTF8.GetString(stream.ToArray());
            return true;
        }
    }

    private static bool TryGetProfileRootField(string propertyName, out string? field)
    {
        if (string.Equals(propertyName, "name", StringComparison.OrdinalIgnoreCase))
        {
            field = "name";
            return true;
        }

        if (string.Equals(propertyName, "upscalerMethod", StringComparison.OrdinalIgnoreCase))
        {
            field = "upscalerMethod";
            return true;
        }

        if (string.Equals(propertyName, "scalingFactor", StringComparison.OrdinalIgnoreCase))
        {
            field = "scalingFactor";
            return true;
        }

        if (string.Equals(propertyName, "compressionFormat", StringComparison.OrdinalIgnoreCase))
        {
            field = "compressionFormat";
            return true;
        }

        if (string.Equals(propertyName, "quality", StringComparison.OrdinalIgnoreCase))
        {
            field = "quality";
            return true;
        }

        field = null;
        return false;
    }

    /// <summary>
    ///     Root-only fallback used when the existing marker does not strictly parse against the
    ///     current archive (for example a stale schema-2 marker whose pages no longer align after
    ///     the page set changed). When the raw content is a JSON object with valid legacy five
    ///     root profile fields, returns every unknown root property so a full v2 rewrite can carry
    ///     it forward; otherwise returns null.
    /// </summary>
    private static Dictionary<string, JsonElement>? TryExtractRootExtensionData(string content)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (ValidateLegacyFiveRootFields(root, requireV2ScaleRange: false) is not null)
            {
                return null;
            }

            var extensionData = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!IsKnownDocumentRootProperty(property.Name))
                {
                    extensionData[property.Name] = property.Value.Clone();
                }
            }

            return extensionData.Count == 0 ? null : extensionData;
        }
    }

    private static bool IsKnownDocumentRootProperty(string name)
    {
        if (TryGetProfileRootField(name, out _))
        {
            return true;
        }

        return string.Equals(name, "schemaVersion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                name,
                "grayscaleDetectionThreshold",
                StringComparison.OrdinalIgnoreCase
            )
            || string.Equals(name, "modelsUsed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "pages", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> BuildFullMarkerJsonAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata> pages,
        string? existingContent,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<string> archiveImageEntryNames = GetArchiveImageEntryNames(archive);
        UpscalerJsonDocumentDto? existingValidDocument = null;
        bool existingIsValidV1 = false;
        Dictionary<string, JsonElement>? existingRootExtensionData = null;
        if (existingContent is not null)
        {
            UpscalerMarkerReadResult existingResult = ParseMarker(
                existingContent,
                archiveImageEntryNames
            );
            if (
                existingResult.Status == UpscalerMarkerReadStatus.Found
                && existingResult.Document is not null
            )
            {
                existingValidDocument = existingResult.Document;
                existingIsValidV1 = existingValidDocument.SchemaVersion is null or 1;
                existingRootExtensionData = existingValidDocument.ExtensionData;
            }
            else
            {
                // The existing marker may be a v2 marker whose pages no longer align with the
                // archive after a filter/merge/repair changed the page set. Its root unknown
                // fields still survive a full v2 rewrite when the root itself is sound.
                existingRootExtensionData = TryExtractRootExtensionData(existingContent);
            }
        }

        List<PageUpscaleMetadata> normalizedPages = NormalizePagesForMarker(pages);
        V2MarkerBuildPlan? plan = TryBuildV2MarkerPlan(
            profile,
            normalizedPages,
            archiveImageEntryNames
        );
        if (plan is null)
        {
            if (existingIsValidV1)
            {
                // Leave the valid existing schema-1 marker entry completely untouched.
                return null;
            }

            return JsonSerializer.Serialize(
                ToProfileDto(profile),
                UpscalerJsonContext.Default.UpscalerProfileJsonDto
            );
        }

        Dictionary<string, int> customModelIds = await ResolveCustomModelIdsAsync(
            plan.CustomModelFileNames,
            cancellationToken
        );

        var modelsById = new SortedDictionary<int, string>();
        foreach (PreparedMarkerPage page in plan.Pages)
        {
            int modelId;
            string modelFileName;
            if (page.CustomModelFileName is not null)
            {
                if (!customModelIds.TryGetValue(page.CustomModelFileName, out modelId))
                {
                    throw new InvalidOperationException(
                        $"Custom model file '{page.CustomModelFileName}' could not be resolved to a model id."
                    );
                }

                modelFileName = page.CustomModelFileName;
            }
            else
            {
                modelId = page.KnownModelId!.Value;
                modelFileName = page.KnownModelFileName!;
            }

            if (
                modelsById.TryGetValue(modelId, out string? existingFileName)
                && !string.Equals(existingFileName, modelFileName, StringComparison.Ordinal)
            )
            {
                throw new InvalidOperationException(
                    $"Model id {modelId} was resolved to both '{existingFileName}' and '{modelFileName}'."
                );
            }

            modelsById[modelId] = modelFileName;
        }

        var modelsUsed = new Dictionary<string, UpscalerMarkerModelInfoJsonDto>(
            StringComparer.Ordinal
        );
        foreach (KeyValuePair<int, string> pair in modelsById)
        {
            modelsUsed[pair.Key.ToString(CultureInfo.InvariantCulture)] =
                new UpscalerMarkerModelInfoJsonDto { FileName = pair.Value };
        }

        int rootScale = (int)profile.ScalingFactor;
        var pageDtos = new List<UpscalerMarkerPageJsonDto>(plan.Pages.Count);
        foreach (PreparedMarkerPage prepared in plan.Pages)
        {
            int modelId = prepared.CustomModelFileName is not null
                ? customModelIds[prepared.CustomModelFileName]
                : prepared.KnownModelId!.Value;

            var upscalerConfig = new UpscalerMarkerPageUpscalerConfigJsonDto
            {
                UpscalerVersion = prepared.UpscalerVersion,
                ExecutionSide =
                    prepared.ExecutionSide == UpscaleExecutionSide.Server ? "server" : "worker",
                Model = modelId,
                ScalingFactor =
                    (int)prepared.ScaleFactor != rootScale ? (int)prepared.ScaleFactor : null,
            };

            UpscalerMarkerPagePreprocessingJsonDto? preprocessing = prepared.PreprocessingOccurred
                ? new UpscalerMarkerPagePreprocessingJsonDto
                {
                    MaxDimension = prepared.MaxDimension,
                    MaxDimensionApplied = prepared.MaxDimension.HasValue
                        ? prepared.MaxDimensionApplied
                        : null,
                    SmartDownscale = prepared.SmartDownscaleFactor,
                }
                : null;

            var dimensions = new UpscalerMarkerPageDimensionsJsonDto
            {
                Original = new UpscalerMarkerDimensionsValueJsonDto
                {
                    Width = prepared.OriginalWidth,
                    Height = prepared.OriginalHeight,
                },
                Final = new UpscalerMarkerDimensionsValueJsonDto
                {
                    Width = prepared.UpscaledWidth,
                    Height = prepared.UpscaledHeight,
                },
                Preprocessed =
                    prepared.PreprocessedWidth is int preW
                    && prepared.PreprocessedHeight is int preH
                        ? new UpscalerMarkerDimensionsValueJsonDto { Width = preW, Height = preH }
                        : null,
            };

            bool encodingDiffers =
                prepared.CompressionFormat != profile.CompressionFormat
                || prepared.Quality != profile.Quality;
            UpscalerMarkerPageEncodingJsonDto? encoding = encodingDiffers
                ? new UpscalerMarkerPageEncodingJsonDto
                {
                    CompressionFormat = prepared.CompressionFormat,
                    Quality = prepared.Quality,
                }
                : null;

            pageDtos.Add(
                new UpscalerMarkerPageJsonDto
                {
                    FileName = prepared.FileName,
                    RawSourceFileName = prepared.RawSourceFileName,
                    UpscalerConfig = upscalerConfig,
                    Preprocessing = preprocessing,
                    Dimensions = dimensions,
                    UpscaledAtUtc = prepared.UpscaledAtUtc,
                    Encoding = encoding,
                    IsColor = prepared.IsColor,
                    ExtensionData = FilterPageExtensionData(prepared.ExtensionData),
                }
            );
        }

        var document = new UpscalerJsonDocumentDto
        {
            Name = profile.Name,
            UpscalerMethod = profile.UpscalerMethod,
            ScalingFactor = rootScale,
            CompressionFormat = profile.CompressionFormat,
            Quality = profile.Quality,
            SchemaVersion = CurrentMarkerSchemaVersion,
            GrayscaleDetectionThreshold = plan.Threshold,
            ModelsUsed = modelsUsed,
            Pages = pageDtos,
            // Unknown root fields from the existing marker survive; pages do not.
            ExtensionData = UpscalerMarkerMetadataMapping.CloneExtensionData(
                existingRootExtensionData
            ),
        };

        return JsonSerializer.Serialize(
            document,
            UpscalerJsonContext.Default.UpscalerJsonDocumentDto
        );
    }

    private static List<PageUpscaleMetadata> NormalizePagesForMarker(
        IReadOnlyList<PageUpscaleMetadata> pages
    )
    {
        var seenPageIndexes = new HashSet<int>();
        var result = new List<PageUpscaleMetadata>();
        foreach (PageUpscaleMetadata page in pages)
        {
            if (page is null || !seenPageIndexes.Add(page.PageIndex))
            {
                continue;
            }

            result.Add(page);
        }

        result.Sort((a, b) => a.PageIndex.CompareTo(b.PageIndex));
        return result;
    }

    private double GetGrayscaleDetectionThreshold() =>
        upscalerConfig?.Value?.GrayscaleDetectionThreshold ?? DefaultGrayscaleDetectionThreshold;

    private V2MarkerBuildPlan? TryBuildV2MarkerPlan(
        UpscalerProfile profile,
        List<PageUpscaleMetadata> pages,
        IReadOnlyList<string> archiveImageEntryNames
    )
    {
        int rootScale = (int)profile.ScalingFactor;
        if (
            !Enum.IsDefined(profile.ScalingFactor)
            || rootScale is < 1 or > 4
            || !Enum.IsDefined(profile.CompressionFormat)
            || profile.Quality < 0
            || !Enum.IsDefined(profile.UpscalerMethod)
            || string.IsNullOrWhiteSpace(profile.Name)
        )
        {
            return null;
        }

        double threshold = GetGrayscaleDetectionThreshold();
        if (!double.IsFinite(threshold))
        {
            return null;
        }

        for (int index = 0; index < pages.Count; index++)
        {
            if (pages[index].PageIndex != index)
            {
                return null;
            }
        }

        var preparedPages = new List<PreparedMarkerPage>(pages.Count);
        var seenFileNames = new HashSet<string>(StringComparer.Ordinal);
        var customModelFileNames = new HashSet<string>(StringComparer.Ordinal);
        var sourceExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceEntries = new List<string?>(pages.Count);

        foreach (PageUpscaleMetadata page in pages)
        {
            PreparedMarkerPage? prepared = PrepareMarkerPage(
                page,
                rootScale,
                seenFileNames,
                customModelFileNames,
                out string? sourceEntryName
            );
            if (prepared is null)
            {
                return null;
            }

            preparedPages.Add(prepared);
            sourceEntries.Add(sourceEntryName);
            if (sourceEntryName is not null)
            {
                sourceExtensions.Add(Path.GetExtension(sourceEntryName));
            }
        }

        // The strict reader validates a schema-2 marker against the archive's ordered image
        // entries (same count, same extension-less stem at every position); never emit a v2
        // marker the reader would reject.
        if (
            ValidateV2ArchiveAlignment(
                preparedPages.Select(page => page.FileName).ToList(),
                archiveImageEntryNames
            )
            is not null
        )
        {
            return null;
        }

        bool mixedSourceExtensions = sourceExtensions.Count > 1;
        for (int index = 0; index < preparedPages.Count; index++)
        {
            string? sourceEntryName = sourceEntries[index];
            if (sourceEntryName is null)
            {
                continue;
            }

            // The source path can only be reconstructed from the output entry name when the two
            // normalized archive paths are identical; a different extension, folder, stem or
            // collision suffix loses the source name on read and must be recorded explicitly.
            if (
                mixedSourceExtensions
                || !string.Equals(
                    sourceEntryName,
                    preparedPages[index].OutputEntryName,
                    StringComparison.Ordinal
                )
            )
            {
                preparedPages[index].RawSourceFileName = sourceEntryName;
            }
        }

        return new V2MarkerBuildPlan(threshold, preparedPages, customModelFileNames);
    }

    private static PreparedMarkerPage? PrepareMarkerPage(
        PageUpscaleMetadata page,
        int rootScale,
        HashSet<string> seenFileNames,
        HashSet<string> customModelFileNames,
        out string? normalizedSourceEntryName
    )
    {
        normalizedSourceEntryName = null;

        string? normalizedOutput = UpscalerMarkerMetadataMapping.NormalizeEntryName(
            page.OutputEntryName
        );
        if (normalizedOutput is null)
        {
            return null;
        }

        string extension = Path.GetExtension(normalizedOutput);
        if (extension.Length == 0)
        {
            return null;
        }

        string fileName = normalizedOutput[..^extension.Length];
        if (
            string.IsNullOrWhiteSpace(fileName)
            || ValidateCanonicalRelativePath(normalizedOutput, requireExtension: true) is not null
            || !seenFileNames.Add(fileName)
        )
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(page.SourceEntryName))
        {
            normalizedSourceEntryName = UpscalerMarkerMetadataMapping.NormalizeEntryName(
                page.SourceEntryName
            );
            if (
                normalizedSourceEntryName is null
                || ValidateCanonicalRelativePath(normalizedSourceEntryName, requireExtension: true)
                    is not null
            )
            {
                return null;
            }
        }

        int? knownModelId = null;
        string? knownModelFileName = null;
        string? customModelFileName = null;
        if (Enum.IsDefined(page.Model) && page.Model != UpscaleModel.Unknown)
        {
            string? canonical = UpscaleModelMapping.GetFileName(page.Model);
            if (canonical is null)
            {
                return null;
            }

            knownModelId = (int)page.Model;
            knownModelFileName = canonical;
        }
        else
        {
            string? modelFileName = UpscalerMarkerMetadataMapping.NormalizeBaseModelFileName(
                page.ModelFileName
            );
            if (modelFileName is null)
            {
                return null;
            }

            UpscaleModel shippedFromFileName = UpscaleModelMapping.FromFileNameOrUnknown(
                modelFileName
            );
            if (shippedFromFileName != UpscaleModel.Unknown)
            {
                knownModelId = (int)shippedFromFileName;
                knownModelFileName = UpscaleModelMapping.GetFileName(shippedFromFileName);
            }
            else
            {
                customModelFileName = modelFileName;
                customModelFileNames.Add(modelFileName);
            }
        }

        if (string.IsNullOrWhiteSpace(page.UpscalerVersion))
        {
            return null;
        }

        if (page.ExecutionSide is not (UpscaleExecutionSide.Server or UpscaleExecutionSide.Worker))
        {
            return null;
        }

        if (page.UpscaledAtUtc is not DateTime upscaledAt)
        {
            return null;
        }

        if (
            page.OriginalWidth is not > 0
            || page.OriginalHeight is not > 0
            || page.UpscaledWidth is not > 0
            || page.UpscaledHeight is not > 0
        )
        {
            return null;
        }

        int? preprocessedWidth = null;
        int? preprocessedHeight = null;
        if (page.PreprocessedWidth.HasValue != page.PreprocessedHeight.HasValue)
        {
            return null;
        }

        if (page.PreprocessedWidth is int preW && page.PreprocessedHeight is int preH)
        {
            if (preW <= 0 || preH <= 0)
            {
                return null;
            }

            if (preW != page.OriginalWidth || preH != page.OriginalHeight)
            {
                preprocessedWidth = preW;
                preprocessedHeight = preH;
            }
        }

        if (
            !Enum.IsDefined(page.ScaleFactor)
            || (int)page.ScaleFactor is < 1 or > 4
            || page.CompressionFormat is not CompressionFormat pageFormat
            || !Enum.IsDefined(pageFormat)
            || page.Quality is not int pageQuality
            || pageQuality < 0
            || page.IsGrayscale is not bool isGrayscale
        )
        {
            return null;
        }

        bool preprocessingOccurred = false;
        int? maxDimension = null;
        bool maxDimensionApplied = false;
        double? smartDownscale = null;
        if (page.MaxDimension is int configuredMax)
        {
            if (configuredMax <= 0 || page.MaxDimensionSelected == false)
            {
                return null;
            }

            preprocessingOccurred = true;
            maxDimension = configuredMax;
            maxDimensionApplied = page.MaxDimensionApplied ?? false;
        }
        else if (page.MaxDimensionSelected == true || page.MaxDimensionApplied == true)
        {
            return null;
        }

        if (page.SmartDownscaleFactor is double factor)
        {
            if (!double.IsFinite(factor) || factor <= 0 || factor >= 1)
            {
                return null;
            }

            preprocessingOccurred = true;
            smartDownscale = factor;
        }

        return new PreparedMarkerPage
        {
            FileName = fileName,
            OutputEntryName = normalizedOutput,
            UpscalerVersion = page.UpscalerVersion,
            ExecutionSide = page.ExecutionSide,
            KnownModelId = knownModelId,
            KnownModelFileName = knownModelFileName,
            CustomModelFileName = customModelFileName,
            UpscaledAtUtc = UpscalerMarkerMetadataMapping.ToUtc(upscaledAt)!.Value,
            OriginalWidth = page.OriginalWidth!.Value,
            OriginalHeight = page.OriginalHeight!.Value,
            PreprocessedWidth = preprocessedWidth,
            PreprocessedHeight = preprocessedHeight,
            UpscaledWidth = page.UpscaledWidth!.Value,
            UpscaledHeight = page.UpscaledHeight!.Value,
            ScaleFactor = page.ScaleFactor,
            CompressionFormat = pageFormat,
            Quality = pageQuality,
            IsGrayscale = isGrayscale,
            IsColor = !isGrayscale,
            PreprocessingOccurred = preprocessingOccurred,
            MaxDimension = maxDimension,
            MaxDimensionApplied = maxDimensionApplied,
            SmartDownscaleFactor = smartDownscale,
            ExtensionData = page.ExtensionData,
        };
    }

    private async Task<Dictionary<string, int>> ResolveCustomModelIdsAsync(
        HashSet<string> customModelFileNames,
        CancellationToken cancellationToken
    )
    {
        if (customModelFileNames.Count == 0)
        {
            return new Dictionary<string, int>(StringComparer.Ordinal);
        }

        if (modelFileLookup is null)
        {
            throw new InvalidOperationException(
                "Writing a schema-2 marker with a custom model requires an IUpscaleModelFileLookup service."
            );
        }

        IReadOnlyDictionary<string, int> resolved = await modelFileLookup.ResolveAsync(
            customModelFileNames,
            cancellationToken
        );

        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string fileName in customModelFileNames)
        {
            if (!resolved.TryGetValue(fileName, out int modelId))
            {
                throw new InvalidOperationException(
                    $"Custom model file '{fileName}' could not be resolved to a model id."
                );
            }

            if (modelId < UpscalerMarkerSchemaLimits.CustomModelIdMinimum)
            {
                throw new InvalidOperationException(
                    $"Custom model file '{fileName}' resolved to model id {modelId}, which is below the custom model id minimum {UpscalerMarkerSchemaLimits.CustomModelIdMinimum}."
                );
            }

            result[fileName] = modelId;
        }

        return result;
    }

    private static Dictionary<string, JsonElement>? FilterPageExtensionData(
        Dictionary<string, JsonElement>? extensionData
    )
    {
        if (extensionData is null)
        {
            return null;
        }

        var filtered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonElement> pair in extensionData)
        {
            bool collides = pair.Key switch
            {
                _ when string.Equals(pair.Key, "fileName", StringComparison.OrdinalIgnoreCase) =>
                    true,
                _ when string.Equals(
                        pair.Key,
                        "rawSourceFileName",
                        StringComparison.OrdinalIgnoreCase
                    ) => true,
                _ when string.Equals(
                        pair.Key,
                        "upscalerConfig",
                        StringComparison.OrdinalIgnoreCase
                    ) => true,
                _ when string.Equals(
                        pair.Key,
                        "preprocessing",
                        StringComparison.OrdinalIgnoreCase
                    ) => true,
                _ when string.Equals(pair.Key, "dimensions", StringComparison.OrdinalIgnoreCase) =>
                    true,
                _ when string.Equals(pair.Key, "upscaledAt", StringComparison.OrdinalIgnoreCase) =>
                    true,
                _ when string.Equals(pair.Key, "encoding", StringComparison.OrdinalIgnoreCase) =>
                    true,
                _ when string.Equals(pair.Key, "isColor", StringComparison.OrdinalIgnoreCase) =>
                    true,
                _ => false,
            };
            if (!collides)
            {
                filtered[pair.Key] = pair.Value.Clone();
            }
        }

        return filtered.Count == 0 ? null : filtered;
    }

    private static UpscalerProfileJsonDto ToProfileDto(UpscalerProfile profile) =>
        new()
        {
            Name = profile.Name,
            UpscalerMethod = profile.UpscalerMethod,
            ScalingFactor = (int)profile.ScalingFactor,
            CompressionFormat = profile.CompressionFormat,
            Quality = profile.Quality,
        };

    private static UpscalerMarkerReadResult MarkerNotFound() =>
        new(UpscalerMarkerReadStatus.NotFound, null);

    private static UpscalerMarkerReadResult MarkerUnreadable(string errorMessage) =>
        new(UpscalerMarkerReadStatus.Unreadable, null, errorMessage);

    private sealed class V2MarkerBuildPlan(
        double threshold,
        List<PreparedMarkerPage> pages,
        HashSet<string> customModelFileNames
    )
    {
        public double Threshold { get; } = threshold;
        public List<PreparedMarkerPage> Pages { get; } = pages;
        public HashSet<string> CustomModelFileNames { get; } = customModelFileNames;
    }

    private sealed class PreparedMarkerPage
    {
        public required string FileName { get; init; }
        public required string OutputEntryName { get; init; }
        public string? RawSourceFileName { get; set; }
        public required string UpscalerVersion { get; init; }
        public required UpscaleExecutionSide ExecutionSide { get; init; }
        public int? KnownModelId { get; init; }
        public string? KnownModelFileName { get; init; }
        public string? CustomModelFileName { get; init; }
        public required DateTime UpscaledAtUtc { get; init; }
        public required int OriginalWidth { get; init; }
        public required int OriginalHeight { get; init; }
        public int? PreprocessedWidth { get; init; }
        public int? PreprocessedHeight { get; init; }
        public required int UpscaledWidth { get; init; }
        public required int UpscaledHeight { get; init; }
        public required ScaleFactor ScaleFactor { get; init; }
        public required CompressionFormat CompressionFormat { get; init; }
        public required int Quality { get; init; }
        public required bool IsGrayscale { get; init; }
        public required bool IsColor { get; init; }
        public required bool PreprocessingOccurred { get; init; }
        public int? MaxDimension { get; init; }
        public bool MaxDimensionApplied { get; init; }
        public double? SmartDownscaleFactor { get; init; }
        public Dictionary<string, JsonElement>? ExtensionData { get; init; }
    }
}
