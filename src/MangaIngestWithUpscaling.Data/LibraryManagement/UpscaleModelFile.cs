using System.ComponentModel.DataAnnotations;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Normalized lookup of upscaler model file names shared across chapters. Per-page upscale rows
/// reference a file name through this table instead of repeating the string, so a rename or a
/// corrected spelling is one row, and the unique constraint keeps duplicates from accumulating.
/// <para>
/// A row for a shipped model carries its explicit <see cref="UpscaleModel" /> identity and the
/// deterministic row id <c>(int)Model</c> (1..64); every other row is a custom/unknown model file
/// with <see cref="Model" /> null and an id at or above
/// <see cref="UpscalerMarkerSchemaLimits.CustomModelIdMinimum" /> (1_000_000). The nullable
/// converter stores unknown/undefined models as DB <c>NULL</c>, never 0, and the filtered unique
/// index on <see cref="Model" /> keeps at most one row per shipped model.
/// </para>
/// <para>
/// The table deliberately has no timestamps and no cascade relationship to chapters: a model file
/// name outlives every chapter that referenced it, so deleting a chapter must never remove a
/// lookup row (the FK from <see cref="ChapterPageUpscale" /> restricts deletion while referenced).
/// </para>
/// </summary>
public class UpscaleModelFile
{
    public int Id { get; set; }

    /// <summary>
    /// The model file's base name (e.g. <c>4x_MangaJaNai_2048p_V1_ESRGAN_95k.onnx</c>). Unique
    /// across all chapters; case sensitivity follows the database collation.
    /// </summary>
    [Required]
    public required string FileName { get; set; }

    /// <summary>
    /// The shipped model this row identifies, or <c>null</c> when the file is a custom/unknown
    /// model. A known shipped row uses <c>(int)Model</c> as its <see cref="Id" /> as well.
    /// </summary>
    public UpscaleModel? Model { get; set; }
}
