using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using Microsoft.EntityFrameworkCore;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Indexes original chapter CBZ entries into <see cref="ChapterPage" /> rows with both
/// <see cref="ChapterPage.PerceptualHash" /> and <see cref="ChapterPage.ContentHash" /> so
/// downstream tasks such as <see cref="BackgroundTaskQueue.Tasks.ApplyImageFiltersTask" /> can
/// match purely against the database without opening CBZ archives.
/// </summary>
public interface IChapterPageIndexingService
{
    /// <summary>
    /// Computes and upserts <see cref="ChapterPage" /> hashes and file metadata for every supported
    /// image entry in <paramref name="originalCbzPath" />. Best-effort: unreadable archives are
    /// logged and swallowed rather than failing the caller.
    /// </summary>
    Task IndexChapterAsync(
        int chapterId,
        string originalCbzPath,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Checks whether all existing <see cref="ChapterPage" /> rows for
    /// <paramref name="chapterId" /> already carry both <see cref="ChapterPage.PerceptualHash" />
    /// and <see cref="ChapterPage.ContentHash" />. If so, returns immediately without opening
    /// <paramref name="originalCbzPath" />; otherwise delegates to <see cref="IndexChapterAsync" />.
    /// </summary>
    Task IndexChapterIfMissingHashesAsync(
        int chapterId,
        string originalCbzPath,
        CancellationToken cancellationToken = default
    );
}

/// <inheritdoc cref="IChapterPageIndexingService" />
[RegisterScoped]
public sealed class ChapterPageIndexingService(
    IImageFilterService imageFilterService,
    ILogger<ChapterPageIndexingService> logger,
    IDbContextFactory<ApplicationDbContext>? dbContextFactory = null,
    ApplicationDbContext? fallbackDbContext = null
) : IChapterPageIndexingService
{
    /// <inheritdoc />
    public async Task IndexChapterIfMissingHashesAsync(
        int chapterId,
        string originalCbzPath,
        CancellationToken cancellationToken = default
    )
    {
        if (chapterId <= 0 || string.IsNullOrWhiteSpace(originalCbzPath))
        {
            return;
        }

        try
        {
            bool allHashed = await HasCompleteHashesAsync(chapterId, cancellationToken);
            if (allHashed)
            {
                return;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to check existing ChapterPage hashes for chapter {ChapterId}; skipping indexing",
                chapterId
            );
            return;
        }

        await IndexChapterAsync(chapterId, originalCbzPath, cancellationToken);
    }

    /// <inheritdoc />
    public async Task IndexChapterAsync(
        int chapterId,
        string originalCbzPath,
        CancellationToken cancellationToken = default
    )
    {
        if (
            chapterId <= 0
            || string.IsNullOrWhiteSpace(originalCbzPath)
            || !File.Exists(originalCbzPath)
        )
        {
            return;
        }

        string? currentEntryName = null;
        try
        {
            var computed =
                new List<(
                    int PageIndex,
                    string EntryName,
                    ulong PerceptualHash,
                    string ContentHash,
                    long FileSizeBytes,
                    string? Format
                )>();

            using (ZipArchive archive = ZipFile.OpenRead(originalCbzPath))
            {
                var imageEntries = archive
                    .Entries.Where(e =>
                        !string.IsNullOrEmpty(e.Name) && IsSupportedImageExtension(e.FullName)
                    )
                    .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                using var ms = new MemoryStream();
                for (int i = 0; i < imageEntries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ZipArchiveEntry entry = imageEntries[i];
                    currentEntryName = entry.FullName;
                    ms.SetLength(0);
                    if (
                        entry.Length > 0
                        && entry.Length <= int.MaxValue
                        && ms.Capacity < entry.Length
                    )
                    {
                        ms.Capacity = (int)entry.Length;
                    }

                    using Stream stream = entry.Open();
                    await stream.CopyToAsync(ms, cancellationToken);
                    byte[] bytes = ms.ToArray();
                    ulong pHash = imageFilterService.CalculatePerceptualHash(bytes);
                    string contentHash = imageFilterService.CalculateContentHash(bytes);
                    string ext = Path.GetExtension(entry.FullName)
                        .TrimStart('.')
                        .ToLowerInvariant();
                    computed.Add(
                        (
                            i,
                            entry.FullName.Replace('\\', '/'),
                            pHash,
                            contentHash,
                            entry.Length,
                            string.IsNullOrEmpty(ext) ? null : ext
                        )
                    );
                }
            }

            if (computed.Count == 0)
            {
                return;
            }

            await UpsertPagesAsync(chapterId, computed, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Best-effort ChapterPage indexing failed for chapter {ChapterId} ({ArchivePath}) at entry {EntryName}",
                chapterId,
                originalCbzPath,
                currentEntryName ?? "(archive)"
            );
        }
    }

    private async Task<bool> HasCompleteHashesAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        async Task<bool> QueryAsync(ApplicationDbContext ctx)
        {
            bool hasAny = await ctx
                .ChapterPages.AsNoTracking()
                .AnyAsync(p => p.ChapterId == chapterId, cancellationToken);
            if (!hasAny)
            {
                return false;
            }

            bool hasMissing = await ctx
                .ChapterPages.AsNoTracking()
                .AnyAsync(
                    p =>
                        p.ChapterId == chapterId
                        && (!p.PerceptualHash.HasValue || p.ContentHash == null),
                    cancellationToken
                );
            return !hasMissing;
        }

        if (dbContextFactory is not null)
        {
            await using ApplicationDbContext ctx = await dbContextFactory.CreateDbContextAsync(
                cancellationToken
            );
            return await QueryAsync(ctx);
        }

        if (fallbackDbContext is not null)
        {
            return await QueryAsync(fallbackDbContext);
        }

        return false;
    }

    private async Task UpsertPagesAsync(
        int chapterId,
        IReadOnlyList<(
            int PageIndex,
            string EntryName,
            ulong PerceptualHash,
            string ContentHash,
            long FileSizeBytes,
            string? Format
        )> computed,
        CancellationToken cancellationToken
    )
    {
        async Task SaveAsync(ApplicationDbContext ctx)
        {
            Dictionary<int, ChapterPage> existingByIndex = await ctx
                .ChapterPages.Where(p => p.ChapterId == chapterId)
                .ToDictionaryAsync(p => p.PageIndex, cancellationToken);

            foreach (var item in computed)
            {
                if (!existingByIndex.TryGetValue(item.PageIndex, out ChapterPage? page))
                {
                    ctx.ChapterPages.Add(
                        new ChapterPage
                        {
                            ChapterId = chapterId,
                            PageIndex = item.PageIndex,
                            EntryName = item.EntryName,
                            PerceptualHash = item.PerceptualHash,
                            ContentHash = item.ContentHash,
                            FileSizeBytes = item.FileSizeBytes,
                            Format = item.Format,
                        }
                    );
                }
                else
                {
                    page.EntryName = item.EntryName;
                    page.PerceptualHash = item.PerceptualHash;
                    page.ContentHash = item.ContentHash;
                    page.FileSizeBytes = item.FileSizeBytes;
                    page.Format = item.Format;
                }
            }

            // Drop stale trailing pages when the archive shrank (e.g. removed ad or replaced CBZ).
            foreach (
                ChapterPage stale in existingByIndex.Values.Where(p =>
                    p.PageIndex >= computed.Count
                )
            )
            {
                ctx.ChapterPages.Remove(stale);
            }

            await ctx.SaveChangesAsync(cancellationToken);
        }

        if (dbContextFactory is not null)
        {
            await using ApplicationDbContext ctx = await dbContextFactory.CreateDbContextAsync(
                cancellationToken
            );
            await SaveAsync(ctx);
        }
        else if (fallbackDbContext is not null)
        {
            await SaveAsync(fallbackDbContext);
        }
    }

    /// <summary>True when the archive entry has a supported image extension.</summary>
    internal static bool IsSupportedImageExtension(string entryName)
    {
        string ext = Path.GetExtension(entryName);
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".avif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jxl", StringComparison.OrdinalIgnoreCase);
    }
}
