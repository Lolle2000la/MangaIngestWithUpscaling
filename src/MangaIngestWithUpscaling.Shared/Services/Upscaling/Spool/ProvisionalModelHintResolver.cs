using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     Derives the provisional model hint used in a page's planning key: the first candidate the
///     engine's model selection would pick for that page shape. It makes pages with the same metadata
///     group together before any page has run; the observed model replaces it once a page resolves.
///     Shared by the local engine and the streamed worker so both build the same keys given the same
///     models directory and configuration.
/// </summary>
public sealed class ProvisionalModelHintResolver
{
    private readonly string _modelsDirectory;
    private readonly int _scale;
    private readonly bool _useFp16;
    private readonly IReadOnlyList<ModelArchitecture> _architecturePreference;
    private readonly ILogger? _logger;
    private readonly Dictionary<(bool IsGrayscale, int Height), string?> _cache = [];

    private ProvisionalModelHintResolver(
        string modelsDirectory,
        int scale,
        bool useFp16,
        IReadOnlyList<ModelArchitecture> architecturePreference,
        ILogger? logger
    )
    {
        _modelsDirectory = modelsDirectory;
        _scale = scale;
        _useFp16 = useFp16;
        _architecturePreference = architecturePreference;
        _logger = logger;
    }

    /// <summary>
    ///     Creates a resolver for one chapter's planning context. <paramref name="preferredModelArchitectures" />
    ///     is the configured token list (see <see cref="ModelArchitecturePreference.Resolve" />).
    /// </summary>
    public static ProvisionalModelHintResolver Create(
        string modelsDirectory,
        int scale,
        bool useFp16,
        string? preferredModelArchitectures,
        ILogger? logger = null
    ) =>
        new(
            modelsDirectory,
            scale,
            useFp16,
            ModelArchitecturePreference.Resolve(preferredModelArchitectures),
            logger
        );

    /// <summary>
    ///     Returns the provisional model file name for a confident page shape, or null when no hint can
    ///     be derived (no models directory, no candidates or an I/O failure). Results are cached per
    ///     shape.
    /// </summary>
    public string? Resolve(bool isGrayscale, int height)
    {
        var cacheKey = (isGrayscale, height);
        if (_cache.TryGetValue(cacheKey, out string? cached))
        {
            return cached;
        }

        string? hint = null;
        try
        {
            IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
                _modelsDirectory,
                isGrayscale,
                height,
                _scale,
                _architecturePreference,
                _useFp16
            );
            if (candidates.Count > 0)
            {
                hint = Path.GetFileName(candidates[0]);
            }
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _logger?.LogDebug(
                ex,
                "Could not derive a provisional model hint for a {Height}px page.",
                height
            );
        }

        _cache[cacheKey] = hint;
        return hint;
    }
}
