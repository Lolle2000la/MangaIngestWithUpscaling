using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

namespace MangaIngestWithUpscaling.Shared.Services.CbzConversion;

public interface ICbzConverter
{
    FoundChapter ConvertToCbz(FoundChapter chapter, string foundIn);

    /// <summary>
    /// Fixes image file extensions in an existing CBZ file to match actual file formats.
    /// </summary>
    /// <param name="cbzPath">Path to the CBZ file to fix</param>
    /// <returns>True if any extensions were corrected, false otherwise</returns>
    bool FixImageExtensionsInCbz(string cbzPath);

    /// <summary>
    ///     Builds the folder-to-CBZ conversion into a sibling temp archive without publishing it.
    ///     The caller must hold the destination's chapter write gate (or a covering permit) and
    ///     publish or dispose the returned rewrite. Returning null (the default for minimal
    ///     implementations and test substitutes) asks the caller to fall back to the inline
    ///     <see cref="ConvertToCbz" /> mutation under its final held gates.
    /// </summary>
    StagedCbzRewrite? TryStageConvertToCbz(
        FoundChapter chapter,
        string foundIn,
        CancellationToken cancellationToken = default
    ) => null;

    /// <summary>
    ///     Builds the image-extension correction into a sibling temp archive without publishing it,
    ///     removing its private extraction directory before returning. Returns a no-change rewrite
    ///     when no extension needs correcting, or null (the default for minimal implementations and
    ///     test substitutes) so the caller falls back to the inline
    ///     <see cref="FixImageExtensionsInCbz" /> mutation under its final held gates.
    /// </summary>
    StagedCbzRewrite? TryStageImageExtensionFix(
        string cbzPath,
        CancellationToken cancellationToken = default
    ) => null;
}
