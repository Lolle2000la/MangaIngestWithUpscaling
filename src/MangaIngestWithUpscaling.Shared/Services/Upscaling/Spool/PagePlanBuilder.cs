using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     The session-shaping execution context shared by the local whole-CBZ planner and the streamed
///     worker planner. Pages planned with equal metadata and an equal context resolve to the same
///     <see cref="PagePlanKey" /> on either path.
/// </summary>
/// <param name="Scale">Output scale factor.</param>
/// <param name="Format">Output format token used in the key.</param>
/// <param name="IsFp16">Whether the session runs in fp16.</param>
/// <param name="Backend">Execution backend token used in the key.</param>
/// <param name="ModelHints">Optional provisional model-hint resolver; null leaves the hint empty.</param>
public sealed record PagePlanContext(
    int Scale,
    string Format,
    bool IsFp16,
    string Backend,
    ProvisionalModelHintResolver? ModelHints = null
);

/// <summary>
///     Single builder for a page's plan entry and session-shaping key, shared by the local engine and
///     the streamed worker so the two paths cannot drift. A page is confident only with trusted,
///     non-unknown grayscale metadata and a positive shape; anything else is low-confidence and stays
///     a singleton in the plan.
/// </summary>
public static class PagePlanBuilder
{
    /// <summary>Converts preprocessing metadata to the planner's shape, or null when unavailable.</summary>
    public static PageImageMetadata? FromPreprocessed(PreprocessedPageMetadata? metadata) =>
        metadata is null
            ? null
            : new PageImageMetadata(
                metadata.Width,
                metadata.Height,
                metadata.IsGrayscale,
                metadata.HasConfidence
            );

    /// <summary>Builds a plan entry for a page from its image metadata (or null when unknown).</summary>
    public static PagePlanEntry BuildEntry(
        int pageIndex,
        PageImageMetadata? metadata,
        PagePlanContext context
    )
    {
        bool confident =
            metadata is { HasConfidence: true, IsGrayscale: not null, Width: > 0, Height: > 0 };
        string? hint =
            confident && metadata is not null
                ? context.ModelHints?.Resolve(metadata.IsGrayscale!.Value, metadata.Height)
                : null;
        var key = new PagePlanKey(
            hint,
            metadata?.Width ?? 0,
            metadata?.Height ?? 0,
            context.Scale,
            metadata?.IsGrayscale,
            context.Format,
            context.IsFp16,
            context.Backend
        );
        return new PagePlanEntry(pageIndex, key, LowConfidence: !confident);
    }

    /// <summary>Builds a plan entry from preprocessing metadata (or null when unavailable).</summary>
    public static PagePlanEntry BuildEntry(
        int pageIndex,
        PreprocessedPageMetadata? metadata,
        PagePlanContext context
    ) => BuildEntry(pageIndex, FromPreprocessed(metadata), context);
}
