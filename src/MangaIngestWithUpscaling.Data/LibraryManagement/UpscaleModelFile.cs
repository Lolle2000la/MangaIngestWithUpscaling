using System.ComponentModel.DataAnnotations;

namespace MangaIngestWithUpscaling.Data.LibraryManagement;

/// <summary>
/// Normalized lookup of upscaler model file names shared across chapters. Per-page upscale rows
/// reference a file name through this table instead of repeating the string, so a rename or a
/// corrected spelling is one row, and the unique constraint keeps duplicates from accumulating.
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
}
