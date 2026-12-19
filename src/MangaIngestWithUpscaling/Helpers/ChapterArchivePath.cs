using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;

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
    /// Read-side only: this does not validate containment — use
    /// <see cref="TryResolveForMutation(string, string, out string, out string)" /> before any
    /// mutation.
    /// </summary>
    public static string In(Chapter chapter, string libraryRoot)
    {
        return Path.Combine(libraryRoot, chapter.RelativePath);
    }

    /// <summary>
    /// Absolute path of a file the library scan located, before it has a chapter row. The scan's
    /// relative path is the only record of where the file is, so it is resolved as-is. Read-side
    /// only; see <see cref="TryResolveForMutation(string, string, out string, out string)" />.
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
    /// Validated mutation resolution of a stored relative path under <paramref name="libraryRoot" />.
    /// Rejects an empty/whitespace root or relative path, rooted/UNC/drive-qualified relative paths,
    /// any <c>.</c> or <c>..</c> segment, and any normalized full path that is not strictly inside
    /// the normalized root (at or below the root is not enough: the root itself is rejected, and a
    /// symlink that resolves outside the root fails containment).
    /// </summary>
    public static bool TryResolveForMutation(
        string libraryRoot,
        string relativePath,
        out string fullPath,
        out string error
    )
    {
        fullPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(libraryRoot))
        {
            error = "the library root is empty or whitespace";
            return false;
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "the relative path is empty or whitespace";
            return false;
        }

        if (IsRootedOrDriveQualified(relativePath))
        {
            error =
                $"the relative path '{relativePath}' is rooted, UNC-qualified or drive-qualified";
            return false;
        }

        string[] segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\\', '/'],
            StringSplitOptions.RemoveEmptyEntries
        );
        if (segments.Any(segment => segment is "." or ".."))
        {
            error = $"the relative path '{relativePath}' contains a '.' or '..' segment";
            return false;
        }

        try
        {
            if (!PhysicalPathResolver.TryNormalizeFullPath(libraryRoot, out string fullRoot))
            {
                error = $"the library root '{libraryRoot}' is not a valid file system path";
                return false;
            }

            string combined = Path.Combine(fullRoot, relativePath);
            if (!PhysicalPathResolver.TryNormalizeFullPath(combined, out string normalizedFullPath))
            {
                error = $"the relative path '{relativePath}' does not resolve to a valid full path";
                return false;
            }

            if (!ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedFullPath, fullRoot))
            {
                error =
                    $"the path '{normalizedFullPath}' is not strictly inside the library root '{fullRoot}'";
                return false;
            }

            fullPath = normalizedFullPath;
            return true;
        }
        catch (Exception ex)
        {
            error =
                $"could not resolve relative path '{relativePath}' under '{libraryRoot}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Validated mutation resolution of a chapter's stored relative path; see
    /// <see cref="TryResolveForMutation(string, string, out string, out string)" />.
    /// </summary>
    public static bool TryResolveForMutation(
        Chapter chapter,
        string libraryRoot,
        out string fullPath,
        out string error
    )
    {
        if (chapter is null)
        {
            fullPath = string.Empty;
            error = "the chapter is null";
            return false;
        }

        return TryResolveForMutation(libraryRoot, chapter.RelativePath, out fullPath, out error);
    }

    /// <summary>
    /// Throwing mutation resolution companion to
    /// <see cref="TryResolveForMutation(string, string, out string, out string)" />. Throws
    /// <see cref="InvalidOperationException" /> carrying the validation error when the path is
    /// rejected.
    /// </summary>
    public static string ResolveForMutation(string libraryRoot, string relativePath)
    {
        if (
            !TryResolveForMutation(libraryRoot, relativePath, out string fullPath, out string error)
        )
        {
            throw new InvalidOperationException(error);
        }

        return fullPath;
    }

    /// <summary>Throwing mutation resolution companion for a chapter row.</summary>
    public static string ResolveForMutation(Chapter chapter, string libraryRoot)
    {
        if (!TryResolveForMutation(chapter, libraryRoot, out string fullPath, out string error))
        {
            throw new InvalidOperationException(error);
        }

        return fullPath;
    }

    private static bool IsRootedOrDriveQualified(string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
        {
            return true;
        }

        if (relativePath.StartsWith('/') || relativePath.StartsWith('\\'))
        {
            return true;
        }

        return relativePath.Length >= 2 && char.IsLetter(relativePath[0]) && relativePath[1] == ':';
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
