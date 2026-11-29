using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// The single answer to "where is this chapter's archive".
/// </summary>
/// <remarks>
/// A chapter row's <see cref="Chapter.RelativePath"/> is the record of where its file actually is;
/// a path rebuilt from <see cref="Manga.PrimaryTitle"/> is only a guess, and it is a different
/// guess for titles that need escaping. Readers therefore resolve the row
/// (<see cref="In(Chapter, string)"/>), and creators use <see cref="Relative"/> so that every one of
/// them writes the same spelling for the same title. Merge and revert gate on the row path, so they
/// must derive it here and nowhere else: recomputing it from the manga's current title gives a
/// different string whenever the stored path was written with another title spelling — a title the
/// escaper rewrites, or a file the integrity checker moved — and the two operations would then hold
/// different gates for one file.
/// </remarks>
public static class ChapterArchivePath
{
    /// <summary>
    /// Absolute path of an existing chapter: its stored relative path resolved against a library
    /// root. Works for both the original and the upscaled library, which share relative paths.
    /// </summary>
    public static string In(Chapter chapter, string libraryRoot)
    {
        return Path.Combine(libraryRoot, chapter.RelativePath);
    }

    /// <summary>
    /// Absolute path of a file the library scan located, before it has a chapter row. The scan's
    /// relative path is the only record of where the file is, so it is resolved as-is.
    /// </summary>
    public static string In(string libraryRoot, string relativePath)
    {
        return Path.Combine(libraryRoot, relativePath);
    }

    /// <summary>
    /// Directory an existing chapter's archive lives in, from the row. A caller that has to name a
    /// sibling of the chapter (a restored part, the merged archive it becomes) wants this rather
    /// than the series title, which is a different directory once the row was written differently.
    /// </summary>
    public static string DirectoryIn(Chapter chapter, string libraryRoot)
    {
        string? relativeDirectory = Path.GetDirectoryName(chapter.RelativePath);
        return string.IsNullOrEmpty(relativeDirectory)
            ? libraryRoot
            : Path.Combine(libraryRoot, relativeDirectory);
    }

    /// <summary>
    /// Absolute series directory inside a library root. Pass either library path; a library's
    /// series directories are named the same in both.
    /// </summary>
    public static string SeriesDirectory(string libraryRoot, string seriesTitle)
    {
        return Path.Combine(libraryRoot, SeriesDirectoryName(seriesTitle));
    }

    /// <summary>
    /// Relative path a newly created archive occupies, as stored in
    /// <see cref="Chapter.RelativePath"/>.
    /// </summary>
    public static string Relative(string seriesTitle, string fileName)
    {
        return Path.Combine(SeriesDirectoryName(seriesTitle), PathEscaper.EscapeFileName(fileName));
    }

    /// <summary>
    /// Relative path of an archive whose file name must stay exactly as written — a merged archive
    /// the merger already created under that name. Escaping the name here would record a path to a
    /// file that was never written; only the series directory is derived.
    /// </summary>
    public static string RelativeKeepingFileName(string seriesTitle, string fileName)
    {
        return Path.Combine(SeriesDirectoryName(seriesTitle), fileName);
    }

    /// <summary>
    /// A title becomes a directory segment, so it gets the directory escape rather than the file
    /// name escape: a title of "." or ".." would otherwise name the library root or its parent.
    /// </summary>
    private static string SeriesDirectoryName(string seriesTitle)
    {
        return PathEscaper.EscapeDirectoryName(seriesTitle);
    }
}
