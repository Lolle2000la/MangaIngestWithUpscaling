using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MangaIngestWithUpscaling.Helpers;

/// <summary>
///     Serialises database-only chapter-graph changes with the library mutation gate and publishes
///     one mutation version bump while that gate is still held, but only after the save committed.
/// </summary>
/// <remarks>
///     A loader racing the save either runs before the commit (capturing old rows and the old
///     version, which the publish then invalidates), captures the old version and any committed
///     rows between commit and publish (invalidated by the publish), or runs after the publish
///     (capturing current rows and the new version). A loader waiting on the gate sees the new
///     rows and new version together. A failed save throws before publication, so a rolled-back
///     transaction does not advance the version.
/// </remarks>
internal static class LibraryGraphMutationVersioning
{
    public static string?[] ConfiguredRoots(params Library?[] libraries)
    {
        var roots = new List<string?>();
        foreach (Library? library in libraries)
        {
            if (library is null)
            {
                continue;
            }

            foreach (string? root in LibraryMutationValidation.ConfiguredRoots(library))
            {
                if (
                    !roots.Any(existing =>
                        string.Equals(existing, root, StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    roots.Add(root);
                }
            }
        }

        return roots.ToArray();
    }

    public static bool HasGraphChanges(ApplicationDbContext dbContext)
    {
        dbContext.ChangeTracker.DetectChanges();
        foreach (EntityEntry entry in dbContext.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Added or EntityState.Deleted)
            {
                if (entry.Entity is Chapter or Manga or MangaAlternativeTitle)
                {
                    return true;
                }

                continue;
            }

            if (entry.State != EntityState.Modified)
            {
                continue;
            }

            switch (entry.Entity)
            {
                case Chapter:
                    if (
                        entry.Property(nameof(Chapter.RelativePath)).IsModified
                        || entry.Property(nameof(Chapter.FileName)).IsModified
                        || entry.Property(nameof(Chapter.IsUpscaled)).IsModified
                        || entry.Property(nameof(Chapter.MangaId)).IsModified
                    )
                    {
                        return true;
                    }

                    break;
                case Manga:
                    if (
                        entry.Property(nameof(Manga.PrimaryTitle)).IsModified
                        || entry.Property(nameof(Manga.LibraryId)).IsModified
                    )
                    {
                        return true;
                    }

                    break;
                case MangaAlternativeTitle:
                    if (
                        entry.Property(nameof(MangaAlternativeTitle.Title)).IsModified
                        || entry.Property(nameof(MangaAlternativeTitle.MangaId)).IsModified
                    )
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    public static async Task SaveGraphChangesAsync(
        ApplicationDbContext dbContext,
        IEnumerable<string?> libraryRoots,
        Func<CancellationToken, Task> saveAsync,
        CancellationToken cancellationToken
    )
    {
        if (!HasGraphChanges(dbContext))
        {
            await saveAsync(cancellationToken);
            return;
        }

        string?[] roots = libraryRoots.ToArray();
        await using LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            roots,
            cancellationToken
        );
        await saveAsync(cancellationToken);
        batch.PublishMutationVersion();
    }
}
