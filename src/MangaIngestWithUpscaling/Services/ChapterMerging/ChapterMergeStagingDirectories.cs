using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Tracks directories a staging phase creates outside the library gate so a later refusal,
///     cancellation or failure can remove only those empty directories and never pre-existing ones.
/// </summary>
internal static class ChapterMergeStagingDirectories
{
    /// <summary>
    ///     Creates <paramref name="directory" /> (and any missing ancestors) and records each
    ///     directory it actually created, in creation order (shallowest first).
    /// </summary>
    public static void CreateDirectoryTracked(string directory, List<string> createdDirectories)
    {
        string fullPath = Path.GetFullPath(directory);
        var missing = new List<string>();
        string? current = fullPath;
        while (!string.IsNullOrEmpty(current) && !EntryExists(current))
        {
            missing.Add(current);
            string? parent = Path.GetDirectoryName(current);
            if (
                string.IsNullOrEmpty(parent)
                || string.Equals(parent, current, StringComparison.Ordinal)
            )
            {
                break;
            }

            current = parent;
        }

        // Create shallowest first so the recorded list mirrors the directories now owned by this
        // staging operation; cleanup walks it in reverse to remove deepest-first.
        for (int i = missing.Count - 1; i >= 0; i--)
        {
            Directory.CreateDirectory(missing[i]);
            createdDirectories.Add(missing[i]);
        }
    }

    /// <summary>
    ///     Best-effort removal of directories created by a staging phase: deepest-first and only
    ///     when empty, so a published or concurrently populated directory is preserved. A failure
    ///     is logged and never masks the original refusal or failure.
    /// </summary>
    public static void TryRemoveCreatedEmptyDirectories(
        IEnumerable<string>? createdDirectories,
        ILogger? logger = null
    )
    {
        if (createdDirectories is null)
        {
            return;
        }

        foreach (string directory in createdDirectories.Reverse())
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                if (Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    continue;
                }

                Directory.Delete(directory, recursive: false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(
                    ex,
                    "Could not remove staging-created directory {Directory}.",
                    directory
                );
            }
        }
    }

    private static bool EntryExists(string path)
    {
        try
        {
            return File.Exists(path)
                || Directory.Exists(path)
                || new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            // Fail closed: an entry that cannot be inspected is treated as pre-existing, so
            // cleanup never removes something this staging phase did not create.
            return true;
        }
    }
}
