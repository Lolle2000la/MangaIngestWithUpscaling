namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     Resolves custom model file names to the stable numeric model ids a schema-2
///     <c>upscaler.json</c> marker's <c>modelsUsed</c> object uses. Shipped models are mapped
///     statically from <see cref="UpscaleModel" />; only custom/user model files need a lookup.
/// </summary>
public interface IUpscaleModelFileLookup
{
    /// <summary>
    ///     Resolves each custom model file name to its numeric id. Every returned id must be at
    ///     least <see cref="UpscalerMarkerSchemaLimits.CustomModelIdMinimum" />. A name that cannot
    ///     be resolved is absent from the dictionary (or mapped to an invalid id), and the marker
    ///     writer then fails rather than writing an unidentifiable model.
    /// </summary>
    Task<IReadOnlyDictionary<string, int>> ResolveAsync(
        IReadOnlyCollection<string> customFileNames,
        CancellationToken cancellationToken = default
    );
}
