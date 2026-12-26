using System.IO.Compression;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

[RegisterScoped]
public class UpscalerJsonHandlingService(
    ILogger<UpscalerJsonHandlingService> logger,
    IFileSystem fileSystem
) : IUpscalerJsonHandlingService
{
    /// <summary>The marker's zip entry name, compared exactly (no case folding).</summary>
    private const string MarkerEntryName = "upscaler.json";

    /// <summary>Schema version a full per-page write stamps into the marker.</summary>
    private const int CurrentMarkerSchemaVersion = 2;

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

            return ParseMarker(content);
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

            using Stream stream = markerEntries[0].Open();
            using var reader = new StreamReader(stream);
            string content = reader.ReadToEnd();
            cancellationToken.ThrowIfCancellationRequested();
            return ParseMarker(content);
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
    ///     Validates and parses marker content: the strict five-field root rules (matching the
    ///     legacy validator, with string enum spellings accepted for the two enums), an integer or
    ///     absent <c>schemaVersion</c> and an array-or-absent <c>pages</c>. Page entries go through
    ///     <see cref="PageUpscaleListJsonConverter" />'s drop/dedupe/sort policy, so malformed
    ///     pages never fail the read.
    /// </summary>
    private static UpscalerMarkerReadResult ParseMarker(string content)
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

        using (parsed)
        {
            string? rootError = ValidateMarkerRoot(parsed.RootElement);
            if (rootError is not null)
            {
                return MarkerUnreadable(rootError);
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

    /// <summary>
    ///     The strict root rules of <c>UpscaledChapterFileHelper.TryReadUpscalerProfileMarker</c>,
    ///     re-implemented against the raw JSON so the failure can name the offending field: the
    ///     five legacy fields present with valid values, plus the marker schema's own constraints
    ///     (integer <c>schemaVersion</c>, array-or-absent <c>pages</c> — a present-but-null
    ///     <c>pages</c> is an error; only absence means the legacy marker). Returns null when
    ///     valid.
    /// </summary>
    private static string? ValidateMarkerRoot(JsonElement root)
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

        if (
            !TryFindProperty(root, "scalingFactor", out JsonElement scalingFactor)
            || scalingFactor.ValueKind != JsonValueKind.Number
            || !scalingFactor.TryGetInt32(out int factor)
            || factor <= 0
        )
        {
            return "upscaler.json has a non-positive scalingFactor";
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

        if (
            TryFindProperty(root, "schemaVersion", out JsonElement schemaVersion)
            && schemaVersion.ValueKind != JsonValueKind.Null
            && (
                schemaVersion.ValueKind != JsonValueKind.Number || !schemaVersion.TryGetInt32(out _)
            )
        )
        {
            return "upscaler.json has a non-integer schemaVersion";
        }

        // A present-but-null 'pages' is an error like any other non-array: only an absent
        // property means the legacy marker (the DTO's converter never runs for it).
        if (
            TryFindProperty(root, "pages", out JsonElement pages)
            && pages.ValueKind != JsonValueKind.Array
        )
        {
            return "upscaler.json 'pages' must be a JSON array";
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
    ///     The single read/merge/write path behind every write overload. A valid existing marker is
    ///     merged (only the five root profile fields change for a profile-only write; a full write
    ///     additionally replaces <c>pages</c>, stamps <c>schemaVersion = 2</c> and keeps unknown
    ///     root fields); without one, a profile-only write emits the legacy five-field JSON exactly
    ///     as before and a full write emits a fresh schema-2 document. Duplicate exact-named
    ///     entries are all deleted so exactly one marker remains.
    /// </summary>
    private async Task WriteMarkerAsync(
        ZipArchive archive,
        UpscalerProfile profile,
        IReadOnlyList<PageUpscaleMetadata>? pages,
        CancellationToken cancellationToken
    )
    {
        UpscalerJsonDocumentDto? existing = null;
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
                string content;
                await using (
                    Stream existingStream = await existingEntries[0].OpenAsync(cancellationToken)
                )
                using (var reader = new StreamReader(existingStream))
                {
                    content = await reader.ReadToEndAsync(cancellationToken);
                }

                UpscalerMarkerReadResult parsed = ParseMarker(content);
                if (parsed.Status == UpscalerMarkerReadStatus.Found && parsed.Document is not null)
                {
                    existing = parsed.Document;
                }
            }
        }

        string jsonString;
        if (pages is null)
        {
            if (existing is not null)
            {
                ApplyProfile(existing, profile);
                jsonString = JsonSerializer.Serialize(
                    existing,
                    UpscalerJsonContext.Default.UpscalerJsonDocumentDto
                );
            }
            else
            {
                jsonString = JsonSerializer.Serialize(
                    ToProfileDto(profile),
                    UpscalerJsonContext.Default.UpscalerProfileJsonDto
                );
            }
        }
        else
        {
            var document = new UpscalerJsonDocumentDto
            {
                Name = profile.Name,
                UpscalerMethod = profile.UpscalerMethod,
                ScalingFactor = (int)profile.ScalingFactor,
                CompressionFormat = profile.CompressionFormat,
                Quality = profile.Quality,
                SchemaVersion = CurrentMarkerSchemaVersion,
                Pages = PageUpscaleMetadataJsonMapping.ToJsonList(pages),
                // Unknown root fields from a valid existing marker survive; pages do not.
                ExtensionData = existing?.ExtensionData,
            };
            jsonString = JsonSerializer.Serialize(
                document,
                UpscalerJsonContext.Default.UpscalerJsonDocumentDto
            );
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

    private static void ApplyProfile(UpscalerJsonDocumentDto document, UpscalerProfile profile)
    {
        document.Name = profile.Name;
        document.UpscalerMethod = profile.UpscalerMethod;
        document.ScalingFactor = (int)profile.ScalingFactor;
        document.CompressionFormat = profile.CompressionFormat;
        document.Quality = profile.Quality;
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
}
