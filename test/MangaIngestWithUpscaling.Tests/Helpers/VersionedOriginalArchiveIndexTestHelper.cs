using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
/// Builds deterministic versioned, root-covering original archive indexes and fresh loaders for
/// tests that exercise the library mutation protocol without a database. Each loader call creates a
/// new snapshot so an invalidated instance is never reused across attempts.
/// </summary>
internal static class VersionedOriginalArchiveIndexTestHelper
{
    public static string[] RootsFor(Chapter chapter, IEnumerable<string?>? extraRoots = null)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
            {
                return;
            }

            if (seen.Add(normalized))
            {
                roots.Add(root);
            }
        }

        Add(chapter.Manga?.Library?.NotUpscaledLibraryPath);
        Add(chapter.Manga?.Library?.UpscaledLibraryPath);
        if (extraRoots is not null)
        {
            foreach (string? root in extraRoots)
            {
                Add(root);
            }
        }

        return roots.ToArray();
    }

    public static OriginalArchiveIndex Create(
        Chapter chapter,
        IEnumerable<OriginalArchiveEntry>? extraEntries = null,
        IEnumerable<string?>? extraRoots = null
    )
    {
        string? notRoot = chapter.Manga?.Library?.NotUpscaledLibraryPath;
        string[] roots = RootsFor(chapter, extraRoots);
        var entries = new List<OriginalArchiveEntry>();
        var seen = new HashSet<(int ChapterId, string Path)>();
        void AddEntry(int chapterId, string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            string keyPath;
            try
            {
                keyPath = Path.GetFullPath(path);
            }
            catch
            {
                keyPath = path;
            }

            if (seen.Add((chapterId, keyPath)))
            {
                entries.Add(new OriginalArchiveEntry(chapterId, path));
            }
        }

        if (!string.IsNullOrWhiteSpace(notRoot))
        {
            if (!string.IsNullOrWhiteSpace(chapter.RelativePath))
            {
                AddEntry(chapter.Id, Path.Combine(notRoot, chapter.RelativePath));
            }

            if (
                !string.IsNullOrWhiteSpace(chapter.Manga?.PrimaryTitle)
                && !string.IsNullOrWhiteSpace(chapter.FileName)
            )
            {
                try
                {
                    AddEntry(
                        chapter.Id,
                        Path.Combine(
                            notRoot,
                            ChapterArchivePath.Relative(
                                chapter.Manga.PrimaryTitle,
                                chapter.FileName
                            )
                        )
                    );
                }
                catch
                {
                    // An unconstructable canonical path cannot identify a real archive.
                }
            }
        }

        if (extraEntries is not null)
        {
            foreach (OriginalArchiveEntry entry in extraEntries)
            {
                AddEntry(entry.ChapterId, entry.Path);
            }
        }

        return OriginalArchiveIndex.FromEntries(
            entries,
            isComplete: true,
            failureReason: null,
            libraryRoots: roots
        );
    }

    public static FreshOriginalArchiveIndexLoader FreshLoaderFor(
        Chapter chapter,
        IEnumerable<string?>? extraRoots = null,
        IEnumerable<OriginalArchiveEntry>? extraEntries = null
    ) => _ => Task.FromResult(Create(chapter, extraEntries, extraRoots));

    public static Func<CancellationToken, Task<OriginalArchiveIndex>> AsyncLoaderFor(
        Chapter chapter,
        IEnumerable<string?>? extraRoots = null,
        IEnumerable<OriginalArchiveEntry>? extraEntries = null
    ) => _ => Task.FromResult(Create(chapter, extraEntries, extraRoots));

    public static Func<OriginalArchiveIndex?> SyncLoaderFor(
        Chapter chapter,
        IEnumerable<string?>? extraRoots = null,
        IEnumerable<OriginalArchiveEntry>? extraEntries = null
    ) => () => Create(chapter, extraEntries, extraRoots);
}
