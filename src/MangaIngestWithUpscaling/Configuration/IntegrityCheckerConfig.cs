namespace MangaIngestWithUpscaling.Configuration;

public class IntegrityCheckerConfig
{
    public const string Position = "IntegrityChecker";

    /// <summary>
    ///     Max degree of parallelism for integrity checks. If null or <= 0, defaults to Environment.ProcessorCount.
    /// </summary>
    public int? MaxParallelism { get; set; }

    /// <summary>
    ///     Whether to automatically fix image file extensions based on their actual image headers during integrity checks.
    ///     Defaults to false.
    /// </summary>
    public bool FixImageExtensions { get; set; } = false;

    /// <summary>
    ///     Whether upscaled chapters are periodically rechecked for pages misrouted by the
    ///     pre-restoration grayscale detector. Defaults to true. Setting it to false disables only
    ///     the periodic scheduling; the manual library action remains available. Changing the
    ///     detection threshold or the detection algorithm re-arms chapters through the recheck
    ///     check key regardless of this flag.
    /// </summary>
    public bool RecheckGrayscaleRouting { get; set; } = true;
}
