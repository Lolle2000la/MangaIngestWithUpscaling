using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// The normalized model identity of one page: a shipped model (carrying both its enum identity and
/// canonical file name) or a custom model file name (only a lookup file name). A page with neither
/// has no lookup row at all.
/// </summary>
internal readonly record struct PageModelIdentity(UpscaleModel? KnownModel, string? LookupFileName)
{
    internal bool HasLookup => LookupFileName is not null;
}

/// <summary>
/// Shared lookup allocation for <see cref="ChapterUpscaleMetadataPersistence" /> and
/// <see cref="UpscaleModelFileLookupService" />. Both go through here so a known model always maps
/// to its deterministic id <c>(int)Model</c> and a custom file always maps to an id at or above
/// <see cref="UpscalerMarkerSchemaLimits.CustomModelIdMinimum" />, and so the marker resolver and
/// the stored page rows agree on every id.
/// </summary>
internal static class UpscaleModelFileResolver
{
    internal const int CustomModelIdMinimum = UpscalerMarkerSchemaLimits.CustomModelIdMinimum;

    /// <summary>
    /// Classifies a page's model identity from the normalized model file name: an explicit
    /// defined non-Unknown <see cref="PageUpscaleMetadata.Model" /> wins, otherwise the shipped
    /// model is derived from the file name. A known model yields its canonical file name; anything
    /// else with a non-empty name is a custom model.
    /// </summary>
    internal static PageModelIdentity Classify(PageUpscaleMetadata page, string? normalizedFileName)
    {
        UpscaleModel model = UpscaleModel.Unknown;
        if (
            page.Model is UpscaleModel declared
            && declared != UpscaleModel.Unknown
            && Enum.IsDefined(declared)
        )
        {
            model = declared;
        }
        else if (normalizedFileName is not null)
        {
            model = UpscaleModelMapping.FromFileNameOrUnknown(normalizedFileName);
        }

        if (
            model != UpscaleModel.Unknown
            && UpscaleModelMapping.GetFileName(model) is { } canonical
        )
        {
            return new PageModelIdentity(model, canonical);
        }

        return normalizedFileName is not null
            ? new PageModelIdentity(null, normalizedFileName)
            : default;
    }

    /// <summary>
    /// Ensures a lookup row exists for every requested known model and custom file name, saves the
    /// new rows (inside the caller's transaction), and returns the lookup file name -> row id map.
    /// Inserted entities are added to <paramref name="addedEntities" /> so the caller can detach
    /// exactly them after commit or rollback. Any legacy row that violates the id invariant
    /// (custom id below the custom minimum, or a known row with a non-deterministic id whose
    /// deterministic id is free) is renumbered in place while its referring page rows follow it.
    /// </summary>
    internal static async Task<Dictionary<string, int>> ResolveAsync(
        ApplicationDbContext dbContext,
        IReadOnlyCollection<UpscaleModel> knownModels,
        IReadOnlyCollection<string> customFileNames,
        List<object> addedEntities,
        CancellationToken cancellationToken
    )
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        List<UpscaleModel> orderedKnown = knownModels
            .Where(m => m != UpscaleModel.Unknown && Enum.IsDefined(m))
            .Distinct()
            .OrderBy(m => (int)m)
            .ToList();
        List<string> distinctCustom = customFileNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        if (orderedKnown.Count == 0 && distinctCustom.Count == 0)
        {
            return result;
        }

        List<string> knownFileNames = orderedKnown
            .Select(m => UpscaleModelMapping.GetFileName(m)!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<string> lookupNames = knownFileNames
            .Concat(distinctCustom)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<int> knownIds = orderedKnown.Select(m => (int)m).Distinct().ToList();

        var existing = await dbContext
            .UpscaleModelFiles.AsNoTracking()
            .Where(f => lookupNames.Contains(f.FileName) || knownIds.Contains(f.Id))
            .ToListAsync(cancellationToken);
        foreach (UpscaleModel model in orderedKnown)
        {
            List<UpscaleModelFile> rowsForModel = await dbContext
                .UpscaleModelFiles.AsNoTracking()
                .Where(f => f.Model == model)
                .ToListAsync(cancellationToken);
            foreach (UpscaleModelFile row in rowsForModel)
            {
                if (!existing.Any(e => e.Id == row.Id))
                {
                    existing.Add(row);
                }
            }
        }

        var byId = existing.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First());
        var byFileName = existing
            .GroupBy(f => f.FileName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var byModel = new Dictionary<UpscaleModel, UpscaleModelFile>();
        foreach (UpscaleModelFile row in existing)
        {
            if (
                row.Model is UpscaleModel rowModel
                && rowModel != UpscaleModel.Unknown
                && Enum.IsDefined(rowModel)
                && !byModel.ContainsKey(rowModel)
            )
            {
                byModel[rowModel] = row;
            }
        }

        int maxId = await dbContext.UpscaleModelFiles.MaxAsync(f => (int?)f.Id, cancellationToken)
            ?? 0;
        int nextCustomId = maxId >= CustomModelIdMinimum ? maxId + 1 : CustomModelIdMinimum;

        bool pendingInserts = false;

        void AddToSnapshot(UpscaleModelFile row)
        {
            byId[row.Id] = row;
            byFileName[row.FileName] = row;
            if (
                row.Model is UpscaleModel rowModel
                && rowModel != UpscaleModel.Unknown
                && Enum.IsDefined(rowModel)
            )
            {
                byModel[rowModel] = row;
            }
        }

        void RemoveFromSnapshot(UpscaleModelFile row)
        {
            byId.Remove(row.Id);
            if (
                byFileName.TryGetValue(row.FileName, out UpscaleModelFile? mapped)
                && ReferenceEquals(mapped, row)
            )
            {
                byFileName.Remove(row.FileName);
            }

            if (
                row.Model is UpscaleModel rowModel
                && byModel.TryGetValue(rowModel, out UpscaleModelFile? modelRow)
                && ReferenceEquals(modelRow, row)
            )
            {
                byModel.Remove(rowModel);
            }
        }

        int AllocateCustomId()
        {
            while (byId.ContainsKey(nextCustomId))
            {
                nextCustomId++;
            }

            int allocated = nextCustomId;
            nextCustomId++;
            return allocated;
        }

        async Task UpdateExistingRowAsync(
            UpscaleModelFile row,
            UpscaleModel? model,
            string fileName
        )
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"UpscaleModelFiles\" SET \"Model\" = {(int?)model}, \"FileName\" = {fileName} WHERE \"Id\" = {row.Id}",
                cancellationToken
            );

            RemoveFromSnapshot(row);
            row.Model = model;
            row.FileName = fileName;
            AddToSnapshot(row);
        }

        async Task<UpscaleModelFile> RenumberRowAsync(
            UpscaleModelFile oldRow,
            int newId,
            UpscaleModel? newModel,
            string finalFileName
        )
        {
            // The new row starts under a temporary unique file name and with a null Model so it
            // cannot collide with the old row's unique file name or unique-model index while both
            // rows coexist. The new row is inserted first (so page FKs can point at it), then its
            // references move, the old row is deleted, and only then the final identity is set.
            string temporaryFileName = "__renumber_" + Guid.NewGuid().ToString("N");
            var newRow = new UpscaleModelFile
            {
                Id = newId,
                FileName = temporaryFileName,
                Model = null,
            };
            dbContext.UpscaleModelFiles.Add(newRow);
            addedEntities.Add(newRow);
            await dbContext.SaveChangesAsync(cancellationToken);

            await dbContext
                .ChapterPageUpscales.Where(p => p.ModelFileId == oldRow.Id)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(p => p.ModelFileId, (int?)newId),
                    cancellationToken
                );
            await dbContext
                .UpscaleModelFiles.Where(f => f.Id == oldRow.Id)
                .ExecuteDeleteAsync(cancellationToken);

            newRow.Model = newModel;
            newRow.FileName = finalFileName;
            await dbContext.SaveChangesAsync(cancellationToken);

            RemoveFromSnapshot(oldRow);
            AddToSnapshot(newRow);
            return newRow;
        }

        bool IsLegacyCustomRow(UpscaleModelFile row) =>
            row.Model is null
            && UpscaleModelMapping.FromFileNameOrUnknown(row.FileName) == UpscaleModel.Unknown;

        // Resolve shipped models first: this also frees a deterministic enum id from a legacy
        // low-id custom row before allocating the known row that owns it.
        foreach (UpscaleModel model in orderedKnown)
        {
            string canonical = UpscaleModelMapping.GetFileName(model)!;
            int targetId = (int)model;

            UpscaleModelFile? canonicalRow = byFileName.TryGetValue(
                canonical,
                out UpscaleModelFile? foundCanonical
            )
                ? foundCanonical
                : null;
            UpscaleModelFile? modelRow = byModel.TryGetValue(
                model,
                out UpscaleModelFile? foundModel
            )
                ? foundModel
                : null;

            // A row claiming the same model under another name is a legacy draft: fold it into the
            // canonical row only when distinct; if it is the only row, normalize its file name.
            if (canonicalRow is null && modelRow is not null)
            {
                canonicalRow = modelRow;
            }
            else if (
                canonicalRow is not null
                && modelRow is not null
                && !ReferenceEquals(canonicalRow, modelRow)
            )
            {
                // Clear the duplicate's model first so the canonical row can claim the unique
                // Model index; the duplicate keeps its own id and file name.
                await UpdateExistingRowAsync(modelRow, null, modelRow.FileName);
            }

            if (canonicalRow is not null)
            {
                if (canonicalRow.Id == targetId)
                {
                    if (
                        canonicalRow.Model != model
                        || !string.Equals(
                            canonicalRow.FileName,
                            canonical,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        await UpdateExistingRowAsync(canonicalRow, model, canonical);
                    }

                    result[canonical] = targetId;
                    continue;
                }

                // Prefer the deterministic id; free its current occupant if that occupant is a
                // legacy custom row (its allocated id is below the custom minimum).
                if (
                    byId.TryGetValue(targetId, out UpscaleModelFile? occupant)
                    && !ReferenceEquals(occupant, canonicalRow)
                    && IsLegacyCustomRow(occupant)
                )
                {
                    UpscaleModelFile renumberedOccupant = await RenumberRowAsync(
                        occupant,
                        AllocateCustomId(),
                        null,
                        occupant.FileName
                    );
                    _ = renumberedOccupant;
                }

                if (!byId.ContainsKey(targetId))
                {
                    UpscaleModelFile renumbered = await RenumberRowAsync(
                        canonicalRow,
                        targetId,
                        model,
                        canonical
                    );
                    result[canonical] = renumbered.Id;
                    continue;
                }

                // The deterministic id is held by another legitimate row; keep the existing row id
                // rather than corrupting that row's identity.
                await UpdateExistingRowAsync(canonicalRow, model, canonical);
                result[canonical] = canonicalRow.Id;
                continue;
            }

            // No row exists for this known model yet. If the deterministic id is occupied by a
            // legacy custom row, renumber that row out of the reserved range first.
            if (byId.TryGetValue(targetId, out UpscaleModelFile? existingOccupant))
            {
                if (IsLegacyCustomRow(existingOccupant))
                {
                    UpscaleModelFile moved = await RenumberRowAsync(
                        existingOccupant,
                        AllocateCustomId(),
                        null,
                        existingOccupant.FileName
                    );
                    _ = moved;
                }
            }

            if (byId.ContainsKey(targetId))
            {
                throw new InvalidOperationException(
                    $"UpscaleModelFiles id {targetId} (for shipped model {model}) is occupied by another row; "
                        + "the lookup table violates the deterministic known-model id contract."
                );
            }

            var insertedKnown = new UpscaleModelFile
            {
                Id = targetId,
                FileName = canonical,
                Model = model,
            };
            dbContext.UpscaleModelFiles.Add(insertedKnown);
            addedEntities.Add(insertedKnown);
            AddToSnapshot(insertedKnown);
            pendingInserts = true;
            result[canonical] = targetId;
        }

        foreach (string fileName in distinctCustom)
        {
            if (byFileName.TryGetValue(fileName, out UpscaleModelFile? existingRow))
            {
                if (existingRow.Model is not null)
                {
                    await UpdateExistingRowAsync(existingRow, null, fileName);
                }

                if (existingRow.Id < CustomModelIdMinimum)
                {
                    UpscaleModelFile renumbered = await RenumberRowAsync(
                        existingRow,
                        AllocateCustomId(),
                        null,
                        fileName
                    );
                    result[fileName] = renumbered.Id;
                }
                else
                {
                    result[fileName] = existingRow.Id;
                }

                continue;
            }

            int id = AllocateCustomId();
            var insertedCustom = new UpscaleModelFile
            {
                Id = id,
                FileName = fileName,
                Model = null,
            };
            dbContext.UpscaleModelFiles.Add(insertedCustom);
            addedEntities.Add(insertedCustom);
            AddToSnapshot(insertedCustom);
            pendingInserts = true;
            result[fileName] = id;
        }

        if (pendingInserts)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Heuristic match for a model-file lookup race: any unique/primary-key violation on the
    /// <c>UpscaleModelFiles</c> table (SQLite "UNIQUE constraint failed: UpscaleModelFiles.…",
    /// PostgreSQL "23505 duplicate key value violates unique constraint …") on either provider.
    /// The retry re-queries the winner's row and reuses it.
    /// </summary>
    internal static bool IsUniqueViolation(DbUpdateException ex)
    {
        string text = ex.ToString();
        bool unique =
            text.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unique constraint", StringComparison.OrdinalIgnoreCase)
            || text.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
            || text.Contains("23505", StringComparison.Ordinal);
        bool modelFile = text.Contains("UpscaleModelFiles", StringComparison.OrdinalIgnoreCase);
        return unique && modelFile;
    }
}

/// <summary>
/// Resolves custom model file names to stable custom model ids (at or above
/// <see cref="UpscalerMarkerSchemaLimits.CustomModelIdMinimum" />) through the same allocation path
/// the per-page metadata persistence uses, so a marker's <c>modelsUsed</c> id and the stored
/// <see cref="UpscaleModelFile" /> row id always match. A marker write can run while the caller's
/// scoped <see cref="ApplicationDbContext" /> has unrelated tracked changes; when the context
/// factory is available the lookup runs on its own short-lived context so its transaction and saves
/// can never flush the caller's pending changes.
/// </summary>
public sealed class UpscaleModelFileLookupService(
    ApplicationDbContext dbContext,
    IDbContextFactory<ApplicationDbContext>? dbContextFactory = null
) : IUpscaleModelFileLookup
{
    private const int MaxRaceRetryAttempts = 5;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, int>> ResolveAsync(
        IReadOnlyCollection<string> customFileNames,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(customFileNames);

        var originalToNormalized = new List<(string Original, string Normalized)>();
        var normalizedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (string original in customFileNames)
        {
            string? normalized = ChapterUpscaleMetadataPersistence.NormalizeModelFileName(original);
            // The interface resolves custom/user model files only; a shipped canonical name is
            // statically mapped (1..64) and must never be demoted into a custom lookup row.
            if (
                normalized is null
                || UpscaleModelMapping.FromFileNameOrUnknown(normalized) != UpscaleModel.Unknown
            )
            {
                continue;
            }

            originalToNormalized.Add((original, normalized));
            normalizedNames.Add(normalized);
        }

        if (normalizedNames.Count == 0)
        {
            return new Dictionary<string, int>(StringComparer.Ordinal);
        }

        Dictionary<string, int> resolved = await ResolveWithRetryAsync(
            normalizedNames,
            cancellationToken
        );

        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach ((string original, string normalized) in originalToNormalized)
        {
            if (resolved.TryGetValue(normalized, out int id))
            {
                result[original] = id;
            }
        }

        return result;
    }

    private async Task<Dictionary<string, int>> ResolveWithRetryAsync(
        IReadOnlyCollection<string> normalizedNames,
        CancellationToken cancellationToken
    )
    {
        for (int attempt = 0; ; attempt++)
        {
            // A fresh context per attempt keeps the lookup's transaction and saves off the
            // caller's shared scoped context; without a factory (direct construction in tests) the
            // injected context is the only option.
            ApplicationDbContext? ownedContext = dbContextFactory is null
                ? null
                : await dbContextFactory.CreateDbContextAsync(cancellationToken);
            try
            {
                Dictionary<string, int>? resolved = await TryResolveOnceAsync(
                    ownedContext ?? dbContext,
                    normalizedNames,
                    attempt,
                    cancellationToken
                );
                if (resolved is not null)
                {
                    return resolved;
                }
            }
            finally
            {
                if (ownedContext is not null)
                {
                    await ownedContext.DisposeAsync();
                }
            }
        }
    }

    private static async Task<Dictionary<string, int>?> TryResolveOnceAsync(
        ApplicationDbContext context,
        IReadOnlyCollection<string> normalizedNames,
        int attempt,
        CancellationToken cancellationToken
    )
    {
        var addedEntities = new List<object>();
        IDbContextTransaction? transaction = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            Dictionary<string, int> resolved = await UpscaleModelFileResolver.ResolveAsync(
                context,
                Array.Empty<UpscaleModel>(),
                normalizedNames,
                addedEntities,
                cancellationToken
            );
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return resolved;
        }
        catch (DbUpdateException ex)
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            if (
                attempt >= MaxRaceRetryAttempts - 1
                || !UpscaleModelFileResolver.IsUniqueViolation(ex)
            )
            {
                throw;
            }

            return null;
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
        finally
        {
            DetachAll(context, addedEntities);
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    private static void DetachAll(ApplicationDbContext dbContext, List<object> entities)
    {
        foreach (object entity in entities)
        {
            var entry = dbContext.Entry(entity);
            if (entry.State != EntityState.Detached)
            {
                entry.State = EntityState.Detached;
            }
        }
    }
}
