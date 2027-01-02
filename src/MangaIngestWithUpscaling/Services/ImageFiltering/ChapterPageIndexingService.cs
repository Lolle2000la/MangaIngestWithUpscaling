using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using Microsoft.EntityFrameworkCore;
using ChapterPage = MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Summary returned by <see cref="IChapterPageIndexingService.IndexChapterWithResultAsync" /> so
/// interactive callers can report whether indexing succeeded and whether broken pages remain.
/// </summary>
public sealed record ChapterPageIndexResult(
    bool Succeeded,
    int TotalPages,
    int BrokenPages,
    string? ErrorMessage = null
);

/// <summary>
/// Indexes original chapter CBZ entries into <see cref="ChapterPage" /> rows with
/// <see cref="ChapterPage.PerceptualHash" />, <see cref="ChapterPage.CoarseDescriptor" /> and
/// <see cref="ChapterPage.ContentHash" /> so downstream tasks such as
/// <see cref="BackgroundTaskQueue.Tasks.ApplyImageFiltersTask" /> can match purely against the
/// database without opening CBZ archives.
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
    /// Same as <see cref="IndexChapterAsync" />, returning a structured result indicating whether
    /// the archive was opened and saved plus how many broken pages remain.
    /// </summary>
    async Task<ChapterPageIndexResult> IndexChapterWithResultAsync(
        int chapterId,
        string originalCbzPath,
        CancellationToken cancellationToken = default
    )
    {
        await IndexChapterAsync(chapterId, originalCbzPath, cancellationToken);
        return new ChapterPageIndexResult(true, 0, 0);
    }

    /// <summary>
    /// Checks whether all healthy existing <see cref="ChapterPage" /> rows for
    /// <paramref name="chapterId" /> already carry <see cref="ChapterPage.PerceptualHash" />,
    /// <see cref="ChapterPage.ContentHash" /> and <see cref="ChapterPage.CoarseDescriptor" />.
    /// If so, returns immediately without opening <paramref name="originalCbzPath" />; otherwise
    /// delegates to <see cref="IndexChapterAsync" /> so library integrity scans re-index legacy
    /// pages that predate the coarse descriptor.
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
        await IndexChapterWithResultAsync(chapterId, originalCbzPath, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ChapterPageIndexResult> IndexChapterWithResultAsync(
        int chapterId,
        string originalCbzPath,
        CancellationToken cancellationToken = default
    )
    {
        if (chapterId <= 0 || string.IsNullOrWhiteSpace(originalCbzPath))
        {
            return new ChapterPageIndexResult(false, 0, 0, "Invalid chapter or archive path.");
        }

        if (!File.Exists(originalCbzPath))
        {
            return new ChapterPageIndexResult(false, 0, 0, "Original archive file not found.");
        }

        const int MaxPreallocBytes = 64 * 1024 * 1024;
        string? currentEntryName = null;
        try
        {
            var computed = new List<ComputedChapterPage>();
            int brokenCount = 0;

            using (ZipArchive archive = ZipFile.OpenRead(originalCbzPath))
            {
                var imageEntries = archive
                    .Entries.Where(e =>
                        !string.IsNullOrEmpty(e.Name) && IsSupportedImageExtension(e.FullName)
                    )
                    .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // The zip archive is not thread-safe, so entries are read one at a time, but the
                // CPU-bound decode + hash of each page runs on a small bounded window of workers.
                ComputedChapterPage?[] results = new ComputedChapterPage?[imageEntries.Count];
                int maxParallelHashes = Math.Clamp(Environment.ProcessorCount, 1, 4);
                var inFlight = new List<Task>(maxParallelHashes);

                using var ms = new MemoryStream();
                bool primaryFaulted = false;
                try
                {
                    for (int i = 0; i < imageEntries.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // Drain a completed worker before reading the next entry so peak memory
                        // stays strictly bounded to maxParallelHashes buffers.
                        if (inFlight.Count >= maxParallelHashes)
                        {
                            Task finished = await Task.WhenAny(inFlight);
                            inFlight.Remove(finished);
                            await finished;
                        }

                        ZipArchiveEntry entry = imageEntries[i];
                        currentEntryName = entry.FullName;
                        string normalizedEntryName = entry.FullName.Replace('\\', '/');
                        string ext = Path.GetExtension(entry.FullName)
                            .TrimStart('.')
                            .ToLowerInvariant();
                        string? format = string.IsNullOrEmpty(ext) ? null : ext;

                        ms.SetLength(0);
                        byte[] bytes;
                        try
                        {
                            if (
                                entry.Length > 0
                                && ms.Capacity < Math.Min(entry.Length, MaxPreallocBytes)
                            )
                            {
                                ms.Capacity = (int)Math.Min(entry.Length, MaxPreallocBytes);
                            }

                            using Stream stream = entry.Open();
                            await stream.CopyToAsync(ms, cancellationToken);

                            if (ms.Length == 0)
                            {
                                logger.LogWarning(
                                    "Recorded empty (0-byte) page in chapter {ChapterId} ({ArchivePath}) at entry {EntryName}",
                                    chapterId,
                                    originalCbzPath,
                                    normalizedEntryName
                                );
                                results[i] = new ComputedChapterPage(
                                    i,
                                    normalizedEntryName,
                                    null,
                                    null,
                                    null,
                                    0,
                                    format,
                                    ChapterPageErrorKind.EmptyFile,
                                    null
                                );
                                continue;
                            }

                            // NetVips Image.NewFromBuffer requires an exact-sized byte[]. Empty entries
                            // are handled above and the MemoryStream is reused across entries so only
                            // one copy is made per non-empty image.
                            bytes = ms.ToArray();
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(
                                ex,
                                "Recorded unreadable page in chapter {ChapterId} ({ArchivePath}) at entry {EntryName}",
                                chapterId,
                                originalCbzPath,
                                normalizedEntryName
                            );
                            results[i] = new ComputedChapterPage(
                                i,
                                normalizedEntryName,
                                null,
                                null,
                                null,
                                ms.Length,
                                format,
                                ChapterPageErrorKind.UnreadableImage,
                                TruncateErrorMessage(ex.Message)
                            );
                            continue;
                        }

                        int pageIndex = i;
                        inFlight.Add(
                            Task.Run(
                                () =>
                                    results[pageIndex] = HashPage(
                                        pageIndex,
                                        normalizedEntryName,
                                        format,
                                        bytes,
                                        chapterId,
                                        originalCbzPath
                                    ),
                                CancellationToken.None
                            )
                        );
                    }
                }
                catch
                {
                    primaryFaulted = true;
                    throw;
                }
                finally
                {
                    if (inFlight.Count > 0)
                    {
                        try
                        {
                            await Task.WhenAll(inFlight);
                        }
                        catch when (primaryFaulted)
                        {
                            // Preserve the primary exception already unwinding.
                        }
                    }
                }

                foreach (ComputedChapterPage? page in results)
                {
                    if (page is null)
                    {
                        continue;
                    }

                    if (page.ErrorKind is not null)
                    {
                        brokenCount++;
                    }

                    computed.Add(page);
                }
            }

            await UpsertPagesAsync(chapterId, computed, cancellationToken);
            return new ChapterPageIndexResult(true, computed.Count, brokenCount);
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
            return new ChapterPageIndexResult(false, 0, 0, TruncateErrorMessage(ex.Message));
        }
    }

    private ComputedChapterPage HashPage(
        int pageIndex,
        string normalizedEntryName,
        string? format,
        byte[] bytes,
        int chapterId,
        string originalCbzPath
    )
    {
        try
        {
            // One decode produces both the perceptual hash and the coarse dense descriptor.
            PageFingerprint fingerprint = imageFilterService.CalculatePageFingerprint(bytes);
            return new ComputedChapterPage(
                pageIndex,
                normalizedEntryName,
                fingerprint.PerceptualHash,
                imageFilterService.CalculateContentHash(bytes),
                fingerprint.CoarseDescriptor,
                bytes.Length,
                format,
                null,
                null
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Recorded unreadable page in chapter {ChapterId} ({ArchivePath}) at entry {EntryName}",
                chapterId,
                originalCbzPath,
                normalizedEntryName
            );
            return new ComputedChapterPage(
                pageIndex,
                normalizedEntryName,
                null,
                null,
                null,
                bytes.Length,
                format,
                ChapterPageErrorKind.UnreadableImage,
                TruncateErrorMessage(ex.Message)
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
                        && (
                            !p.PerceptualHash.HasValue
                            || p.ContentHash == null
                            || p.CoarseDescriptor == null
                        )
                        && !p.ErrorKind.HasValue,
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
        IReadOnlyList<ComputedChapterPage> computed,
        CancellationToken cancellationToken
    )
    {
        async Task SaveAsync(ApplicationDbContext ctx)
        {
            Dictionary<int, ChapterPage> existingByIndex = await ctx
                .ChapterPages.Where(p => p.ChapterId == chapterId)
                .ToDictionaryAsync(p => p.PageIndex, cancellationToken);

            foreach (ComputedChapterPage item in computed)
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
                            CoarseDescriptor = item.CoarseDescriptor,
                            FileSizeBytes = item.FileSizeBytes,
                            Format = item.Format,
                            ErrorKind = item.ErrorKind,
                            ErrorMessage = item.ErrorMessage,
                        }
                    );
                }
                else
                {
                    page.EntryName = item.EntryName;
                    page.PerceptualHash = item.PerceptualHash;
                    page.ContentHash = item.ContentHash;
                    page.CoarseDescriptor = item.CoarseDescriptor;
                    page.FileSizeBytes = item.FileSizeBytes;
                    page.Format = item.Format;
                    page.ErrorKind = item.ErrorKind;
                    page.ErrorMessage = item.ErrorMessage;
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

    private const int MaxErrorMessageLength = 512;

    private static string? TruncateErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        string trimmed = message.Trim();
        return trimmed.Length <= MaxErrorMessageLength ? trimmed : trimmed[..MaxErrorMessageLength];
    }

    private sealed record ComputedChapterPage(
        int PageIndex,
        string EntryName,
        ulong? PerceptualHash,
        string? ContentHash,
        byte[]? CoarseDescriptor,
        long FileSizeBytes,
        string? Format,
        ChapterPageErrorKind? ErrorKind,
        string? ErrorMessage
    );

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
