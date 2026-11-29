using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     The file a chapter lives at, derived from its persisted <see cref="Chapter.RelativePath" />.
/// </summary>
/// <remarks>
///     Merge and revert gate on this path, so it is derived here and nowhere else: recomputing it from
///     the manga's current title gives a different string whenever the stored path was written with a
///     different title spelling — a title the escaper rewrites, or a file the integrity checker moved —
///     and the two operations would then hold different gates for one file.
/// </remarks>
public static class ChapterArchivePath
{
    public static string In(Chapter chapter, string libraryRoot) =>
        Path.Combine(libraryRoot, chapter.RelativePath);
}
