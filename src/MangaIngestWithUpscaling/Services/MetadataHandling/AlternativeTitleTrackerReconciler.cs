using System;
using System.Collections.Generic;
using System.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
/// Reconciles an entity's tracked alternative-title graph with the row persisted in the database.
/// Shared by the metadata changer (after the title transaction commits in its own context) and
/// the manga table's persisted-state reconciliation so both apply the same key normalization and
/// draft-preservation rules.
/// </summary>
internal static class AlternativeTitleTrackerReconciler
{
    public static void Reconcile(
        ApplicationDbContext dbContext,
        Manga manga,
        Manga persisted,
        bool preservePendingCallerEdits
    )
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(manga);
        ArgumentNullException.ThrowIfNull(persisted);

        if (preservePendingCallerEdits)
        {
            ReconcilePreservingPendingCallerEdits(dbContext, manga, persisted);
            return;
        }

        ReconcileCommitted(dbContext, manga, persisted);
    }

    private static void ReconcileCommitted(
        ApplicationDbContext dbContext,
        Manga manga,
        Manga persisted
    )
    {
        int mangaId = persisted.Id;
        var committedTitles = new Dictionary<string, MangaAlternativeTitle>(StringComparer.Ordinal);
        foreach (MangaAlternativeTitle committedTitle in persisted.OtherTitles)
        {
            committedTitles[committedTitle.Title] = committedTitle;
        }

        List<MangaAlternativeTitle> callerTitles = manga.OtherTitles.ToList();
        var trackedEntries = dbContext
            .ChangeTracker.Entries<MangaAlternativeTitle>()
            .Where(entry =>
                entry.Entity.MangaId == mangaId
                || ReferenceEquals(entry.Entity.Manga, manga)
                || callerTitles.Contains(entry.Entity)
            )
            .ToList();

        var mapped = new List<MangaAlternativeTitle>();
        foreach (MangaAlternativeTitle committedTitle in committedTitles.Values)
        {
            MangaAlternativeTitle? instance = callerTitles.FirstOrDefault(candidate =>
                string.Equals(candidate.Title, committedTitle.Title, StringComparison.Ordinal)
                && !IsTrackedDeleted(dbContext, candidate)
                && (
                    candidate.MangaId == mangaId
                    || candidate.MangaId == 0
                    || ReferenceEquals(candidate.Manga, manga)
                )
            );
            instance ??= trackedEntries
                .Where(entry =>
                    entry.State
                        is EntityState.Unchanged
                            or EntityState.Modified
                            or EntityState.Added
                    && string.Equals(
                        entry.Entity.Title,
                        committedTitle.Title,
                        StringComparison.Ordinal
                    )
                    && (
                        entry.Entity.MangaId == mangaId
                        || entry.Entity.MangaId == 0
                        || ReferenceEquals(entry.Entity.Manga, manga)
                    )
                )
                .Select(entry => entry.Entity)
                .FirstOrDefault();

            // A tracked Deleted (or duplicate same-key) row for the same title would collide with
            // the committed row's (MangaId, Title) key when it is attached/handled.
            foreach (
                EntityEntry<MangaAlternativeTitle> conflicting in trackedEntries.Where(entry =>
                    !ReferenceEquals(entry.Entity, instance)
                    && (
                        (
                            string.Equals(
                                entry.Entity.Title,
                                committedTitle.Title,
                                StringComparison.Ordinal
                            )
                            && (
                                entry.Entity.MangaId == mangaId
                                || entry.Entity.MangaId == 0
                                || ReferenceEquals(entry.Entity.Manga, manga)
                            )
                        )
                        || (
                            entry.State == EntityState.Deleted
                            && string.Equals(
                                entry.Entity.Title,
                                committedTitle.Title,
                                StringComparison.Ordinal
                            )
                        )
                    )
                )
            )
            {
                TrySetTrackedEntityState(dbContext, conflicting.Entity, EntityState.Detached);
            }

            if (instance is null)
            {
                instance = new MangaAlternativeTitle
                {
                    Title = committedTitle.Title,
                    MangaId = mangaId,
                    Manga = manga,
                    CreatedAt = committedTitle.CreatedAt,
                };
                dbContext.MangaAlternativeTitles.Attach(instance);
            }
            else
            {
                instance.Title = committedTitle.Title;
                instance.MangaId = mangaId;
                instance.Manga = manga;
                instance.CreatedAt = committedTitle.CreatedAt;
                EntityEntry<MangaAlternativeTitle> entry = dbContext.Entry(instance);
                if (entry.State == EntityState.Detached)
                {
                    dbContext.MangaAlternativeTitles.Attach(instance);
                }
                else if (entry.State == EntityState.Added)
                {
                    entry.State = EntityState.Unchanged;
                }
            }

            EntityEntry<MangaAlternativeTitle> instanceEntry = dbContext.Entry(instance);
            if (instanceEntry.State != EntityState.Unchanged)
            {
                instanceEntry.State = EntityState.Unchanged;
            }

            MarkTrackedPropertiesClean(
                dbContext,
                instance,
                nameof(MangaAlternativeTitle.Title),
                nameof(MangaAlternativeTitle.MangaId),
                nameof(MangaAlternativeTitle.CreatedAt)
            );
            mapped.Add(instance);
        }

        var finalTitles = new List<MangaAlternativeTitle>();
        foreach (MangaAlternativeTitle existing in callerTitles)
        {
            if (mapped.Contains(existing))
            {
                if (!finalTitles.Contains(existing))
                {
                    finalTitles.Add(existing);
                }

                continue;
            }

            if (committedTitles.ContainsKey(existing.Title))
            {
                // A conflicting tracked row for a committed title that could not represent it.
                TrySetTrackedEntityState(dbContext, existing, EntityState.Detached);
                continue;
            }

            EntityState state = TryGetTrackedEntityState(dbContext, existing);
            if (state is EntityState.Unchanged or EntityState.Modified or EntityState.Deleted)
            {
                // An existing persisted row removed from the committed graph: detach it so it is
                // not saved as a stale deletion. Pending Added/Detached drafts are preserved.
                TrySetTrackedEntityState(dbContext, existing, EntityState.Detached);
                continue;
            }

            if (!finalTitles.Contains(existing))
            {
                finalTitles.Add(existing);
            }
        }

        // Tracked existing rows of this manga that are no longer in the committed graph and are
        // not in the caller navigation list (for example a pending deletion) must not linger.
        foreach (EntityEntry<MangaAlternativeTitle> entry in trackedEntries)
        {
            if (mapped.Contains(entry.Entity))
            {
                continue;
            }

            if (entry.State == EntityState.Detached || entry.State == EntityState.Added)
            {
                continue;
            }

            if (committedTitles.ContainsKey(entry.Entity.Title))
            {
                continue;
            }

            if (entry.Entity.MangaId == mangaId || ReferenceEquals(entry.Entity.Manga, manga))
            {
                TrySetTrackedEntityState(dbContext, entry.Entity, EntityState.Detached);
            }
        }

        foreach (MangaAlternativeTitle title in mapped)
        {
            if (!finalTitles.Contains(title))
            {
                finalTitles.Add(title);
            }
        }

        manga.OtherTitles.Clear();
        manga.OtherTitles.AddRange(finalTitles);
    }

    private static void ReconcilePreservingPendingCallerEdits(
        ApplicationDbContext dbContext,
        Manga manga,
        Manga persisted
    )
    {
        int mangaId = manga.Id;
        List<MangaAlternativeTitle> persistedTitles = persisted.OtherTitles.ToList();
        var trackedEntries = dbContext
            .ChangeTracker.Entries<MangaAlternativeTitle>()
            .Where(entry =>
                entry.Entity.MangaId == mangaId
                || ReferenceEquals(entry.Entity.Manga, manga)
                || manga.OtherTitles.Contains(entry.Entity)
            )
            .ToList();

        var retained = new List<MangaAlternativeTitle>();
        foreach (EntityEntry<MangaAlternativeTitle> entry in trackedEntries)
        {
            MangaAlternativeTitle entity = entry.Entity;
            switch (entry.State)
            {
                case EntityState.Added:
                case EntityState.Modified:
                    // Normalize ownership keys without touching the caller's pending values.
                    entity.MangaId = mangaId;
                    entity.Manga = manga;
                    if (!manga.OtherTitles.Contains(entity))
                    {
                        manga.OtherTitles.Add(entity);
                    }

                    retained.Add(entity);
                    break;
                case EntityState.Deleted:
                    // Preserve a pending deletion: keep the tracked Deleted row out of the
                    // navigation collection instead of resurrecting it as Unchanged.
                    if (manga.OtherTitles.Contains(entity))
                    {
                        manga.OtherTitles.Remove(entity);
                    }

                    break;
                case EntityState.Unchanged:
                    entity.MangaId = mangaId;
                    entity.Manga = manga;
                    retained.Add(entity);
                    break;
            }
        }

        // Keep detached drafts that only live in the caller's navigation collection (the
        // committed reconciler treats those as drafts too) and normalize their owner keys.
        foreach (MangaAlternativeTitle existing in manga.OtherTitles.ToList())
        {
            if (trackedEntries.Any(entry => ReferenceEquals(entry.Entity, existing)))
            {
                continue;
            }

            existing.MangaId = mangaId;
            existing.Manga = manga;
            if (!retained.Contains(existing))
            {
                retained.Add(existing);
            }
        }

        // Drop Unchanged rows whose persisted row disappeared externally.
        foreach (EntityEntry<MangaAlternativeTitle> entry in trackedEntries)
        {
            if (entry.State != EntityState.Unchanged)
            {
                continue;
            }

            MangaAlternativeTitle entity = entry.Entity;
            bool exists = persistedTitles.Any(persistedTitle =>
                string.Equals(persistedTitle.Title, entity.Title, StringComparison.Ordinal)
            );
            if (!exists)
            {
                retained.Remove(entity);
                TrySetTrackedEntityState(dbContext, entity, EntityState.Detached);
            }
        }

        // Re-add persisted titles that no tracked/caller row represents, including pending
        // Deleted or Modified rows (matched by title/original title) so pending edits are not
        // undone.
        foreach (MangaAlternativeTitle persistedTitle in persistedTitles)
        {
            bool represented =
                retained.Any(entity =>
                    string.Equals(entity.Title, persistedTitle.Title, StringComparison.Ordinal)
                )
                || trackedEntries.Any(entry =>
                    entry.State != EntityState.Detached
                    && (
                        string.Equals(
                            entry.Entity.Title,
                            persistedTitle.Title,
                            StringComparison.Ordinal
                        )
                        || (
                            entry.State == EntityState.Modified
                            && string.Equals(
                                entry.Property(nameof(MangaAlternativeTitle.Title)).OriginalValue
                                    as string,
                                persistedTitle.Title,
                                StringComparison.Ordinal
                            )
                        )
                    )
                );
            if (represented)
            {
                continue;
            }

            var restoredTitle = new MangaAlternativeTitle
            {
                Title = persistedTitle.Title,
                MangaId = mangaId,
                Manga = manga,
                CreatedAt = persistedTitle.CreatedAt,
            };
            manga.OtherTitles.Add(restoredTitle);
            EntityEntry<MangaAlternativeTitle> restoredEntry = dbContext.Entry(restoredTitle);
            if (restoredEntry.State == EntityState.Detached)
            {
                dbContext.MangaAlternativeTitles.Attach(restoredTitle);
            }

            dbContext.Entry(restoredTitle).State = EntityState.Unchanged;
            retained.Add(restoredTitle);
        }

        var finalTitles = new List<MangaAlternativeTitle>();
        foreach (MangaAlternativeTitle entity in manga.OtherTitles)
        {
            if (TryGetTrackedEntityState(dbContext, entity) == EntityState.Deleted)
            {
                continue;
            }

            if (!finalTitles.Contains(entity))
            {
                finalTitles.Add(entity);
            }
        }

        foreach (MangaAlternativeTitle entity in retained)
        {
            if (
                TryGetTrackedEntityState(dbContext, entity) == EntityState.Deleted
                || finalTitles.Contains(entity)
            )
            {
                continue;
            }

            finalTitles.Add(entity);
        }

        manga.OtherTitles.Clear();
        manga.OtherTitles.AddRange(finalTitles);
    }

    private static bool IsTrackedDeleted(
        ApplicationDbContext dbContext,
        MangaAlternativeTitle title
    )
    {
        try
        {
            return dbContext.Entry(title).State == EntityState.Deleted;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static EntityState TryGetTrackedEntityState(
        ApplicationDbContext dbContext,
        object entity
    )
    {
        try
        {
            return dbContext.Entry(entity).State;
        }
        catch (InvalidOperationException)
        {
            return EntityState.Detached;
        }
    }

    private static void TrySetTrackedEntityState(
        ApplicationDbContext dbContext,
        object entity,
        EntityState state
    )
    {
        try
        {
            dbContext.Entry(entity).State = state;
        }
        catch (InvalidOperationException)
        {
            // The entity left the tracker meanwhile; there is nothing to restore.
        }
    }

    private static void MarkTrackedPropertiesClean(
        ApplicationDbContext dbContext,
        object entity,
        params string[] propertyNames
    )
    {
        if (propertyNames.Length == 0)
        {
            return;
        }

        EntityEntry entry = dbContext.Entry(entity);
        if (entry.State is EntityState.Detached or EntityState.Added or EntityState.Deleted)
        {
            return;
        }

        var names = new HashSet<string>(propertyNames, StringComparer.Ordinal);
        bool otherModified = false;
        foreach (PropertyEntry property in entry.Properties)
        {
            if (names.Contains(property.Metadata.Name))
            {
                continue;
            }

            if (property.IsModified)
            {
                otherModified = true;
                break;
            }
        }

        foreach (string name in propertyNames)
        {
            PropertyEntry property = entry.Property(name);
            if (property.Metadata.IsKey())
            {
                property.IsModified = false;
                continue;
            }

            property.OriginalValue = property.CurrentValue;
            property.IsModified = false;
        }

        if (entry.State == EntityState.Modified && !otherModified)
        {
            entry.State = EntityState.Unchanged;
        }
    }
}
