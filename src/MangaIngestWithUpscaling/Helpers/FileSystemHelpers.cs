namespace MangaIngestWithUpscaling.Helpers;

public class FileSystemHelpers
{
    public static void DeleteEmptySubfolders(string startLocation, ILogger logger)
    {
        EmptyDirectoryCleanup.DeleteEmptySubdirectories(startLocation, logger);
    }

    public static bool DeleteIfEmpty(string path, ILogger logger)
    {
        return EmptyDirectoryCleanup.DeleteIfEmpty(path, logger);
    }
}
