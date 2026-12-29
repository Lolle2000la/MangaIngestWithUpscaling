using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
/// Persists per-page upscale metadata rows (<see cref="ChapterPageUpscale" />) for upscaled
/// chapters, together with the per-chapter <see cref="ChapterUpscaleSyncState" /> bookkeeping.
/// </summary>
public interface IChapterUpscaleMetadataService
{
    /// <summary>
    /// Replaces the chapter's per-page rows with <paramref name="pages" /> as an exact set: rows
    /// are sorted by <see cref="PageUpscaleMetadata.PageIndex" /> and a repeated index keeps its
    /// first occurrence in the input (later duplicates are dropped). When
    /// <paramref name="upscaledArchivePath" /> is given, the chapter's sync state is upserted to
    /// <see cref="ChapterUpscaleSyncStatus.Synced" /> with the archive's current fingerprint in the
    /// same atomic step. A chapter that does not exist is a no-op.
    /// </summary>
    Task ReplaceChapterPageMetadataAsync(
        int chapterId,
        IReadOnlyList<PageUpscaleMetadata> pages,
        string? upscaledArchivePath = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes the chapter's page rows and its sync-state row (used when an archive becomes
    /// genuinely original/reverted). A chapter that does not exist is a no-op.
    /// </summary>
    Task ClearChapterPageMetadataAsync(
        int chapterId,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// What to do with the chapter's <see cref="ChapterUpscaleSyncState" /> row inside an atomic
/// replacement. Shared by the metadata service and the sync service so both keep the exact
/// failure-count/fingerprint behaviour in one place.
/// </summary>
internal enum ChapterUpscaleSyncStateIntent
{
    /// <summary>Leave the state row untouched.</summary>
    None,

    /// <summary>Status <see cref="ChapterUpscaleSyncStatus.Synced" />, failures reset.</summary>
    Synced,

    /// <summary>Status <see cref="ChapterUpscaleSyncStatus.LegacyMarker" />, failures reset.</summary>
    LegacyMarker,

    /// <summary>Status <see cref="ChapterUpscaleSyncStatus.NoMarker" />, failures reset.</summary>
    NoMarker,

    /// <summary>
    /// Status <see cref="ChapterUpscaleSyncStatus.Unreadable" />; the failure count increments
    /// (or resets to 1 when the previous status was not Unreadable) and the failure message is set.
    /// </summary>
    Unreadable,
}

/// <summary>
/// The one place that turns shared <see cref="PageUpscaleMetadata" /> records into
/// <see cref="ChapterPageUpscale" /> rows and writes them (plus the model-file lookup and the sync
/// state) atomically. Both the public metadata service and the marker sync service go through
/// here, so the replacement, lookup-reuse and state semantics cannot diverge between them.
/// </summary>
internal static class ChapterUpscaleMetadataPersistence
{
    /// <summary>The lookup column is capped at 255 characters; longer names are ignored, not truncated.</summary>
    internal const int MaxModelFileNameLength = 255;

    /// <summary>Failure messages are stored truncated to this many characters.</summary>
    internal const int MaxFailureMessageLength = 1000;

    /// <summary>
    /// How many attempts a replacement makes when a concurrent writer inserted the same model file
    /// name first (unique-index race). After a rollback the existing filenames are re-queried, so
    /// the retry reuses the winner's row instead of conflicting again.
    /// </summary>
    private const int MaxUniqueRetryAttempts = 5;

    /// <summary>
    /// Writes <paramref name="pages" /> (or, when null, leaves the page rows untouched) and applies
    /// the <paramref name="stateIntent" /> in one atomic step. Returns the number of page rows
    /// written (0 when <paramref name="pages" /> is null or the chapter does not exist).
    /// </summary>
    /// <param name="testHookBeforeWriteAttempts">
    ///     Test-only seam: invoked once after the chapter-existence pre-check and before the first
    ///     write attempt — the exact window in which a concurrent chapter deletion can land. It
    ///     never affects production behaviour (callers leave it null); see the concurrency tests in
    ///     <c>ChapterUpscaleMetadataServiceTests</c>.
    /// </param>
    /// <param name="testHookBeforeSaveChanges">
    ///     Test-only seam: invoked before each attempt's <c>SaveChangesAsync</c> flush, so a test
    ///     can fail (or inspect) the flush at the deterministic point where the transaction holds
    ///     every staged row. Never affects production behaviour.
    /// </param>
    internal static async Task<int> ReplaceWithSyncStateAsync(
        ApplicationDbContext dbContext,
        int chapterId,
        IReadOnlyList<PageUpscaleMetadata>? pages,
        ChapterUpscaleSyncStateIntent stateIntent,
        long? archiveLength = null,
        DateTime? archiveLastWriteUtc = null,
        string? failureMessage = null,
        CancellationToken cancellationToken = default,
        Func<ApplicationDbContext, CancellationToken, Task>? testHookBeforeWriteAttempts = null,
        Func<ApplicationDbContext, CancellationToken, Task>? testHookBeforeSaveChanges = null
    )
    {
        // The chapter is the lifecycle owner of both tables: a missing chapter is a no-op, never
        // an error and never orphan rows.
        if (!await ChapterExistsAsync(dbContext, chapterId, cancellationToken))
        {
            return 0;
        }

        IReadOnlyList<PageUpscaleMetadata>? normalized = pages is null
            ? null
            : NormalizePages(pages);
        // The state row stores microsecond-precision timestamps: PostgreSQL truncates sub-microsecond
        // ticks on write, so storing an untruncated value would never compare equal to a fresh stat
        // on that backend. Truncate once, here, and every reader compares on the same precision.
        DateTime? fingerprintWriteUtc = archiveLastWriteUtc is DateTime write
            ? TruncateToMicroseconds(write)
            : null;

        // Test-only: the concurrent-deletion race window is between the pre-check above and the
        // first write; no production caller passes a hook.
        if (testHookBeforeWriteAttempts is not null)
        {
            await testHookBeforeWriteAttempts(dbContext, cancellationToken);
        }

        for (int attempt = 0; ; attempt++)
        {
            var addedEntities = new List<object>();
            IDbContextTransaction? transaction = dbContext.Database.CurrentTransaction is null
                ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;
            try
            {
                int written = 0;
                if (normalized is not null)
                {
                    written = await WritePageRowsAsync(
                        dbContext,
                        chapterId,
                        normalized,
                        addedEntities,
                        cancellationToken
                    );
                }

                await ApplySyncStateAsync(
                    dbContext,
                    chapterId,
                    stateIntent,
                    archiveLength,
                    fingerprintWriteUtc,
                    failureMessage,
                    addedEntities,
                    cancellationToken
                );

                // Test-only: the deterministic point at which the transaction holds every staged
                // row, before anything is flushed. No production caller passes a hook.
                if (testHookBeforeSaveChanges is not null)
                {
                    await testHookBeforeSaveChanges(dbContext, cancellationToken);
                }

                await dbContext.SaveChangesAsync(cancellationToken);
                if (transaction is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                // Detach exactly what this attempt inserted: ExecuteDelete/ExecuteUpdate never
                // detach, and the backfill reuses one context across chapters, so leaving even
                // the inserted rows tracked would grow the change tracker linearly (and make
                // every per-chapter tracker scan slower).
                DetachAll(dbContext, addedEntities);
                return written;
            }
            catch (DbUpdateException ex)
            {
                try
                {
                    if (transaction is not null)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }
                }
                finally
                {
                    // Undo this attempt's tracker state so a retry starts clean.
                    DetachAll(dbContext, addedEntities);
                }

                // A concurrent chapter deletion (the FK cascade) surfaces here as a constraint
                // violation on the page/state inserts. The rollback removed every partial row, so
                // finishing quietly is the correct outcome.
                if (!await ChapterExistsAsync(dbContext, chapterId, CancellationToken.None))
                {
                    return 0;
                }

                if (
                    attempt >= MaxUniqueRetryAttempts - 1
                    || !UpscaleModelFileResolver.IsUniqueViolation(ex)
                )
                {
                    throw;
                }

                // Otherwise loop: the re-query below now sees the concurrent writer's row.
            }
            catch
            {
                try
                {
                    if (transaction is not null)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }
                }
                finally
                {
                    DetachAll(dbContext, addedEntities);
                }

                throw;
            }
            finally
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync();
                }
            }
        }
    }

    /// <summary>True when the chapter row exists.</summary>
    internal static Task<bool> ChapterExistsAsync(
        ApplicationDbContext dbContext,
        int chapterId,
        CancellationToken cancellationToken
    ) => dbContext.Chapters.AnyAsync(c => c.Id == chapterId, cancellationToken);

    /// <summary>
    /// Deletes the chapter's page rows and its sync-state row (used when an archive becomes
    /// genuinely original/reverted, or when the chapter stops being marked upscaled). A chapter
    /// that does not exist is a no-op. Takes the caller's context on purpose: the deletion and
    /// integrity flows run this on a short-lived context of their own, so the scoped metadata
    /// service (and its circuit-scoped context) never has to enter those flows.
    /// </summary>
    internal static async Task ClearChapterRowsAsync(
        ApplicationDbContext dbContext,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        if (!await ChapterExistsAsync(dbContext, chapterId, cancellationToken))
        {
            return;
        }

        IDbContextTransaction? transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        try
        {
            await dbContext
                .ChapterPageUpscales.Where(p => p.ChapterPage.ChapterId == chapterId)
                .ExecuteDeleteAsync(cancellationToken);
            await dbContext
                .ChapterUpscaleSyncStates.Where(s => s.ChapterId == chapterId)
                .ExecuteDeleteAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        catch (DbUpdateException)
        {
            // Concurrent deletion: the cascade already removed the rows and nothing partial can
            // remain. Any other constraint failure must surface.
            if (!await ChapterExistsAsync(dbContext, chapterId, CancellationToken.None))
            {
                return;
            }

            throw;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Sorts by <see cref="PageUpscaleMetadata.PageIndex" /> and drops later duplicates of an index
    /// (the first occurrence in input order wins). The sort is stable, so the documented drop rule
    /// is deterministic for any input ordering.
    /// </summary>
    internal static IReadOnlyList<PageUpscaleMetadata> NormalizePages(
        IReadOnlyList<PageUpscaleMetadata> pages
    )
    {
        var seen = new HashSet<int>();
        var result = new List<PageUpscaleMetadata>(pages.Count);
        foreach (PageUpscaleMetadata page in pages.OrderBy(p => p.PageIndex))
        {
            if (seen.Add(page.PageIndex))
            {
                result.Add(page);
            }
        }

        return result;
    }

    /// <summary>
    /// Reduces a model file name to its base name, trimmed, or null when empty. Names longer than
    /// the lookup column's 255-character cap are ignored (treated as absent) rather than truncated:
    /// a degraded marker must not mint a wrong lookup row that a later, correct name would reuse.
    /// </summary>
    internal static string? NormalizeModelFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string normalized = fileName!.Trim().Replace('\\', '/');
        normalized = normalized[(normalized.LastIndexOf('/') + 1)..].Trim();
        if (normalized.Length == 0 || normalized.Length > MaxModelFileNameLength)
        {
            return null;
        }

        return normalized;
    }

    private static async Task<int> WritePageRowsAsync(
        ApplicationDbContext dbContext,
        int chapterId,
        IReadOnlyList<PageUpscaleMetadata> pages,
        List<object> addedEntities,
        CancellationToken cancellationToken
    )
    {
        // Drop any rows the change tracker still holds for this chapter so the exact replace
        // cannot collide with client-side duplicate-key detection (ExecuteDelete only touches the
        // database).
        foreach (
            Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<ChapterPageUpscale> entry in dbContext
                .ChangeTracker.Entries<ChapterPageUpscale>()
                .Where(e => e.Entity.ChapterPage?.ChapterId == chapterId)
                .ToList()
        )
        {
            entry.State = EntityState.Detached;
        }

        foreach (
            Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<ChapterPage> entry in dbContext
                .ChangeTracker.Entries<ChapterPage>()
                .Where(e => e.Entity.ChapterId == chapterId)
                .ToList()
        )
        {
            entry.State = EntityState.Detached;
        }

        await dbContext
            .ChapterPageUpscales.Where(p => p.ChapterPage.ChapterId == chapterId)
            .ExecuteDeleteAsync(cancellationToken);

        // Load existing ChapterPage rows by PageIndex so we preserve any previously computed
        // PerceptualHash / ContentHash / FileSizeBytes / Format on pages that are being upserted.
        Dictionary<int, ChapterPage> existingPagesByIndex = await dbContext
            .ChapterPages.Where(p => p.ChapterId == chapterId)
            .ToDictionaryAsync(p => p.PageIndex, cancellationToken);

        var activePageIndices = new HashSet<int>(pages.Select(p => p.PageIndex));
        List<ChapterPage> obsoletePages = existingPagesByIndex
            .Where(kvp => !activePageIndices.Contains(kvp.Key))
            .Select(kvp => kvp.Value)
            .ToList();
        if (obsoletePages.Count > 0)
        {
            dbContext.ChapterPages.RemoveRange(obsoletePages);
        }

        // Resolve each page's normalized model identity (known shipped model first, then the
        // normalized file name) and ensure its shared lookup row exists. The resolver saves its
        // inserts inside the caller's transaction (this method is always called inside one) so the
        // ids are available for the page rows below; those inserts are added to addedEntities so
        // both the success and failure paths detach them.
        var pageIdentities = new List<(PageUpscaleMetadata Page, PageModelIdentity Identity)>(
            pages.Count
        );
        foreach (PageUpscaleMetadata page in pages)
        {
            string? normalizedFileName = NormalizeModelFileName(page.ModelFileName);
            pageIdentities.Add((page, UpscaleModelFileResolver.Classify(page, normalizedFileName)));
        }

        List<UpscaleModel> knownModels = pageIdentities
            .Where(entry => entry.Identity.KnownModel is not null)
            .Select(entry => entry.Identity.KnownModel!.Value)
            .Distinct()
            .ToList();
        List<string> customFileNames = pageIdentities
            .Where(entry =>
                entry.Identity.KnownModel is null && entry.Identity.LookupFileName is not null
            )
            .Select(entry => entry.Identity.LookupFileName!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Dictionary<string, int> fileIds = await UpscaleModelFileResolver.ResolveAsync(
            dbContext,
            knownModels,
            customFileNames,
            addedEntities,
            cancellationToken
        );

        var rows = new List<ChapterPageUpscale>(pageIdentities.Count);
        foreach ((PageUpscaleMetadata page, PageModelIdentity identity) in pageIdentities)
        {
            string? normalizedSourceEntryName = NormalizeEntryName(page.SourceEntryName);
            if (!existingPagesByIndex.TryGetValue(page.PageIndex, out ChapterPage? chapterPage))
            {
                chapterPage = new ChapterPage
                {
                    ChapterId = chapterId,
                    PageIndex = page.PageIndex,
                    EntryName = normalizedSourceEntryName,
                    Width = page.OriginalWidth,
                    Height = page.OriginalHeight,
                    IsGrayscale = page.IsGrayscale,
                };
                dbContext.ChapterPages.Add(chapterPage);
                addedEntities.Add(chapterPage);
            }
            else
            {
                chapterPage.EntryName = normalizedSourceEntryName ?? chapterPage.EntryName;
                chapterPage.Width = page.OriginalWidth ?? chapterPage.Width;
                chapterPage.Height = page.OriginalHeight ?? chapterPage.Height;
                chapterPage.IsGrayscale = page.IsGrayscale ?? chapterPage.IsGrayscale;
                addedEntities.Add(chapterPage);
            }

            int? modelFileId =
                identity.LookupFileName is { } lookupName
                && fileIds.TryGetValue(lookupName, out int id)
                    ? id
                    : null;
            ChapterPageUpscale row = ToRow(chapterPage, page, identity.KnownModel, modelFileId);
            rows.Add(row);
        }

        await dbContext.ChapterPageUpscales.AddRangeAsync(rows, cancellationToken);
        foreach (ChapterPageUpscale row in rows)
        {
            addedEntities.Add(row);
        }

        return rows.Count;
    }

    private static ChapterPageUpscale ToRow(
        ChapterPage chapterPage,
        PageUpscaleMetadata page,
        UpscaleModel? knownModel,
        int? modelFileId
    ) =>
        new()
        {
            ChapterPage = chapterPage,
            Model =
                knownModel is UpscaleModel known
                && Enum.IsDefined(known)
                && known != UpscaleModel.Unknown
                    ? known
                    : null,
            ModelFileId = modelFileId,
            UpscalerVersion = page.UpscalerVersion,
            ExecutionSide = NormalizeEnum(page.ExecutionSide),
            UpscaledAtUtc = page.UpscaledAtUtc,
            PreprocessedWidth = page.PreprocessedWidth,
            PreprocessedHeight = page.PreprocessedHeight,
            UpscaledWidth = page.UpscaledWidth,
            UpscaledHeight = page.UpscaledHeight,
            ScaleFactor = NormalizeEnum(page.ScaleFactor),
            MaxDimension = page.MaxDimension,
            MaxDimensionSelected = page.MaxDimensionSelected,
            MaxDimensionApplied = page.MaxDimensionApplied,
            SmartDownscaleFactor = page.SmartDownscaleFactor,
            OutputEntryName = NormalizeEntryName(page.OutputEntryName),
            CompressionFormat = NormalizeCompressionFormat(page.CompressionFormat),
            Quality = page.Quality,
        };

    private static async Task ApplySyncStateAsync(
        ApplicationDbContext dbContext,
        int chapterId,
        ChapterUpscaleSyncStateIntent intent,
        long? archiveLength,
        DateTime? archiveLastWriteUtc,
        string? failureMessage,
        List<object> addedEntities,
        CancellationToken cancellationToken
    )
    {
        if (intent == ChapterUpscaleSyncStateIntent.None)
        {
            return;
        }

        // The state row may already be tracked (an earlier unsaved write); detach it so the
        // existence query and the insert/update below act on the database, not the tracker.
        foreach (
            Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<ChapterUpscaleSyncState> entry in dbContext
                .ChangeTracker.Entries<ChapterUpscaleSyncState>()
                .Where(e => e.Entity.ChapterId == chapterId)
                .ToList()
        )
        {
            entry.State = EntityState.Detached;
        }

        ChapterUpscaleSyncState? existing = await dbContext
            .ChapterUpscaleSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapterId, cancellationToken);

        ChapterUpscaleSyncStatus status = intent switch
        {
            ChapterUpscaleSyncStateIntent.Synced => ChapterUpscaleSyncStatus.Synced,
            ChapterUpscaleSyncStateIntent.LegacyMarker => ChapterUpscaleSyncStatus.LegacyMarker,
            ChapterUpscaleSyncStateIntent.NoMarker => ChapterUpscaleSyncStatus.NoMarker,
            ChapterUpscaleSyncStateIntent.Unreadable => ChapterUpscaleSyncStatus.Unreadable,
            _ => throw new ArgumentOutOfRangeException(nameof(intent), intent, null),
        };

        if (existing is null)
        {
            var state = new ChapterUpscaleSyncState
            {
                ChapterId = chapterId,
                Status = status,
                ArchiveLength = archiveLength,
                ArchiveLastWriteUtc = archiveLastWriteUtc,
                LastAttemptUtc = DateTime.UtcNow,
                FailureCount = intent == ChapterUpscaleSyncStateIntent.Unreadable ? 1 : 0,
                LastFailureMessage =
                    intent == ChapterUpscaleSyncStateIntent.Unreadable
                        ? TruncateFailureMessage(failureMessage)
                        : null,
            };
            dbContext.ChapterUpscaleSyncStates.Add(state);
            addedEntities.Add(state);
            return;
        }

        // Unreadable failures accumulate across attempts; every other outcome resets the counter.
        int failureCount =
            intent == ChapterUpscaleSyncStateIntent.Unreadable
                ? existing.Status == ChapterUpscaleSyncStatus.Unreadable
                    ? existing.FailureCount + 1
                    : 1
                : 0;
        string? message =
            intent == ChapterUpscaleSyncStateIntent.Unreadable
                ? TruncateFailureMessage(failureMessage)
                : null;

        await dbContext
            .ChapterUpscaleSyncStates.Where(s => s.ChapterId == chapterId)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.Status, status)
                        .SetProperty(x => x.ArchiveLength, archiveLength)
                        .SetProperty(x => x.ArchiveLastWriteUtc, archiveLastWriteUtc)
                        .SetProperty(x => x.LastAttemptUtc, DateTime.UtcNow)
                        .SetProperty(x => x.FailureCount, failureCount)
                        .SetProperty(x => x.LastFailureMessage, message),
                cancellationToken
            );
    }

    /// <summary>
    /// Maps an enum value to its nullable column form: undefined numbers and the Unknown (0) member
    /// both become DB NULL, never 0. The entity converters enforce the same rule, but normalizing
    /// here keeps the in-memory entity honest for callers that read rows before/without a save.
    /// </summary>
    internal static T? NormalizeEnum<T>(T value)
        where T : struct, Enum =>
        Enum.IsDefined(value) && !EqualityComparer<T>.Default.Equals(value, default) ? value : null;

    /// <summary>
    /// Maps a nullable <see cref="CompressionFormat" /> to its column form. Unlike
    /// <see cref="NormalizeEnum{T}" /> this enum has no Unknown member: Avif (0) is a defined
    /// value and is kept as 0 — only null and an undefined number become NULL.
    /// </summary>
    internal static CompressionFormat? NormalizeCompressionFormat(CompressionFormat? value) =>
        value is CompressionFormat format && Enum.IsDefined(format) ? format : null;

    /// <summary>
    /// Normalizes a relative archive entry name to the canonical form (forward slashes, no
    /// leading <c>./</c> or <c>/</c>), or null when empty. The name columns carry no length cap,
    /// so the normalized name is stored as-is.
    /// </summary>
    internal static string? NormalizeEntryName(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return null;
        }

        string normalized = PreprocessedPageMetadata.NormalizeEntryName(entryName);
        return normalized.Length == 0 ? null : normalized;
    }

    internal static string? TruncateFailureMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "upscaler.json could not be read";
        }

        message = message.Trim();
        return message.Length <= MaxFailureMessageLength
            ? message
            : message[..MaxFailureMessageLength];
    }

    private static DateTime TruncateToMicroseconds(DateTime value)
    {
        long ticks = value.Ticks;
        return new DateTime(ticks - ticks % 10, value.Kind);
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

/// <inheritdoc cref="IChapterUpscaleMetadataService" />
public sealed class ChapterUpscaleMetadataService(ApplicationDbContext dbContext)
    : IChapterUpscaleMetadataService
{
    /// <inheritdoc />
    public async Task ReplaceChapterPageMetadataAsync(
        int chapterId,
        IReadOnlyList<PageUpscaleMetadata> pages,
        string? upscaledArchivePath = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(pages);

        // Fingerprint from the current file when it exists; a missing archive still records the
        // Synced status, just without a fingerprint.
        long? archiveLength = null;
        DateTime? archiveLastWriteUtc = null;
        if (upscaledArchivePath is not null && File.Exists(upscaledArchivePath))
        {
            FileInfo info = new(upscaledArchivePath);
            archiveLength = info.Length;
            archiveLastWriteUtc = info.LastWriteTimeUtc;
        }

        await ChapterUpscaleMetadataPersistence.ReplaceWithSyncStateAsync(
            dbContext,
            chapterId,
            ChapterUpscaleMetadataPersistence.NormalizePages(pages),
            ChapterUpscaleSyncStateIntent.Synced,
            archiveLength,
            archiveLastWriteUtc,
            cancellationToken: cancellationToken
        );
    }

    /// <inheritdoc />
    public Task ClearChapterPageMetadataAsync(
        int chapterId,
        CancellationToken cancellationToken = default
    ) =>
        ChapterUpscaleMetadataPersistence.ClearChapterRowsAsync(
            dbContext,
            chapterId,
            cancellationToken
        );
}
