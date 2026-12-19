using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Helpers;

public class FileSystemHelpers
{
    public static void DeleteEmptySubfolders(string startLocation, ILogger logger)
    {
        if (!Directory.Exists(startLocation))
        {
            return;
        }

        foreach (var directory in Directory.GetDirectories(startLocation))
        {
            DeleteEmptySubfolders(directory, logger);
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    var directoryInfo = new DirectoryInfo(directory);
                    directoryInfo.Attributes = FileAttributes.Normal;
                    directoryInfo.Delete();
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error deleting directory {directory}", directory);
            }
        }
    }

    public static bool DeleteIfEmpty(string path, ILogger logger)
    {
        if (!Directory.Exists(path))
            return false;
        try
        {
            // Safety artifacts (quarantined duplicates, staged/backup archives, probe markers) are
            // recovery or in-progress state, never throwaway content of an "empty" chapter folder.
            if (TempSiblingPath.ContainsSafetyArtifact(path))
                return false;
            if (!Directory.EnumerateFileSystemEntries(path).Any())
            {
                var directoryInfo = new DirectoryInfo(path);
                directoryInfo.Attributes = FileAttributes.Normal;
                directoryInfo.Delete();
                return true;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting directory {path}", path);
        }
        return false;
    }
}
