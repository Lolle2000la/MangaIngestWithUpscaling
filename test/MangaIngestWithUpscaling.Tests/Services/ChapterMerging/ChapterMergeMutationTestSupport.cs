using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Shared helpers for the chapter-merge/repair mutation tests: builds versioned complete original
///     archive indexes covering the required library roots and synchronous fresh loaders bound to a
///     test database context.
/// </summary>
internal static class ChapterMergeMutationTestSupport
{
    public static string?[] Roots(Library library) =>
        [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

    public static string?[] Roots(params string?[] roots) =>
        roots.Where(root => !string.IsNullOrWhiteSpace(root)).ToArray();

    public static OriginalArchiveIndex VersionedIndex(
        IEnumerable<OriginalArchiveEntry> entries,
        params string?[] libraryRoots
    ) => OriginalArchiveIndex.FromEntries(entries, libraryRoots: Roots(libraryRoots));

    public static int VersionIncrement(IEnumerable<string?> roots) =>
        LibraryArchiveMutationGate.GetGateKeysForRoots(roots).Count;

    public static Func<OriginalArchiveIndex?> SyncLoader(
        ApplicationDbContext dbContext,
        Library library
    ) =>
        () =>
            OriginalArchiveIndex
                .LoadForLibraryAsync(dbContext, library, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
}
