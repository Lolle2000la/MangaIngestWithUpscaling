using System;
using System.Collections.Generic;
using MangaIngestWithUpscaling.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
/// Shared, best-effort helpers for reading and resetting tracked-entity state on the circuit's
/// shared <see cref="ApplicationDbContext" />.
/// </summary>
internal static class TrackedEntityState
{
    public static EntityState GetState(ApplicationDbContext dbContext, object entity)
    {
        try
        {
            return dbContext.Entry(entity).State;
        }
        catch (InvalidOperationException)
        {
            // The entity is not tracked by this context; there is no tracker state to restore.
            return EntityState.Detached;
        }
    }

    public static void SetState(ApplicationDbContext dbContext, object entity, EntityState state)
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

    /// <summary>
    ///     Marks only the given properties as clean (OriginalValue = CurrentValue, IsModified =
    ///     false) while leaving unrelated pending edits on the caller's tracked entity intact.
    /// </summary>
    public static void MarkPropertiesClean(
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
                // Key properties are never marked modified; touching them can break identity.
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
