using MangaIngestWithUpscaling.Data.LibraryManagement;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
/// Shared validation helpers for flows that mutate library archives under the library mutation
/// gate: fail closed on missing, stale, incomplete, unversioned or root-uncovering snapshots.
/// </summary>
internal static class LibraryMutationValidation
{
    public static string?[] ConfiguredRoots(Library library)
    {
        ArgumentNullException.ThrowIfNull(library);
        return new[] { library.NotUpscaledLibraryPath, library.UpscaledLibraryPath }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
    }

    public static string? ValidateVersionedSnapshot(
        OriginalArchiveIndex? index,
        IReadOnlyCollection<string?> requiredRoots
    ) => OriginalArchiveIndex.ValidateVersionedSnapshot(index, requiredRoots);
}
