using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Components.Upscaling;

/// <summary>
///     The scale-factor rule shared by the profile form's validation and the create/edit save
///     paths: <see cref="ScaleFactor.Unknown" /> is not a selectable profile scale factor — it
///     has no display-name resource, and a chapter upscaled with it would carry markers the
///     marker's own strict root validation (scalingFactor >= 1) rejects — while every defined
///     1x..4x member is valid. Undefined in-memory enum numbers are rejected as well.
/// </summary>
internal static class UpscalerProfileValidation
{
    internal static bool IsSelectableScalingFactor(ScaleFactor factor) =>
        factor != ScaleFactor.Unknown && Enum.IsDefined(factor);
}
