using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
/// Shared ownership and title policy for a manga: which series titles a chapter's upscaled target
/// may legitimately carry, loaded from both the in-memory graph and stored alternative titles.
/// </summary>
public static class MangaOwnership
{
    /// <summary>
    /// Loads the series titles owned by <paramref name="chapter" />'s manga: its primary title,
    /// loaded alternative titles, stored <c>MangaAlternativeTitles</c> rows and
    /// <paramref name="expectedTitle" />. A database failure logs a warning and falls back to the
    /// loaded titles; cancellation is rethrown.
    /// </summary>
    public static Task<IReadOnlyCollection<string>> LoadOwnedSeriesTitlesAsync(
        ApplicationDbContext dbContext,
        Chapter chapter,
        ILogger logger,
        CancellationToken cancellationToken,
        string? expectedTitle = null
    )
    {
        ArgumentNullException.ThrowIfNull(chapter);
        int mangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
        return LoadOwnedSeriesTitlesAsync(
            dbContext,
            chapter.Manga,
            mangaId,
            logger,
            cancellationToken,
            expectedTitle
        );
    }

    /// <summary>
    /// Loads the series titles owned by <paramref name="manga" />; see
    /// <see cref="LoadOwnedSeriesTitlesAsync(ApplicationDbContext, Chapter, ILogger, CancellationToken, string?)" />.
    /// </summary>
    public static Task<IReadOnlyCollection<string>> LoadOwnedSeriesTitlesAsync(
        ApplicationDbContext dbContext,
        Manga manga,
        ILogger logger,
        CancellationToken cancellationToken,
        string? expectedTitle = null
    )
    {
        ArgumentNullException.ThrowIfNull(manga);
        return LoadOwnedSeriesTitlesAsync(
            dbContext,
            manga,
            manga.Id,
            logger,
            cancellationToken,
            expectedTitle
        );
    }

    private static async Task<IReadOnlyCollection<string>> LoadOwnedSeriesTitlesAsync(
        ApplicationDbContext dbContext,
        Manga? manga,
        int mangaId,
        ILogger? logger,
        CancellationToken cancellationToken,
        string? expectedTitle
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var titles = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(manga?.PrimaryTitle))
        {
            titles.Add(manga.PrimaryTitle);
        }

        if (!string.IsNullOrWhiteSpace(expectedTitle))
        {
            titles.Add(expectedTitle);
        }

        foreach (MangaAlternativeTitle alternative in manga?.OtherTitles ?? [])
        {
            if (!string.IsNullOrWhiteSpace(alternative.Title))
            {
                titles.Add(alternative.Title);
            }
        }

        if (dbContext is not null && mangaId != 0)
        {
            try
            {
                List<string> storedTitles = await dbContext
                    .MangaAlternativeTitles.Where(t => t.MangaId == mangaId)
                    .Select(t => t.Title)
                    .ToListAsync(cancellationToken);
                foreach (string title in storedTitles)
                {
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        titles.Add(title);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(
                    ex,
                    "Could not load stored alternative titles for manga {MangaId}; using loaded titles.",
                    mangaId
                );
            }
        }

        return titles;
    }

    /// <summary>
    /// Builds the owned-series-title set for <paramref name="chapter" /> as the union of any
    /// caller-supplied titles, the chapter manga's primary/alternative titles and
    /// <paramref name="expectedTitle" />. A caller-supplied collection never replaces the chapter's
    /// own titles.
    /// </summary>
    public static HashSet<string> BuildOwnedSeriesTitles(
        Chapter chapter,
        IEnumerable<string>? ownedSeriesTitles = null,
        string? expectedTitle = null
    )
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        if (ownedSeriesTitles is not null)
        {
            foreach (string? title in ownedSeriesTitles)
            {
                if (!string.IsNullOrWhiteSpace(title))
                {
                    owned.Add(title);
                }
            }
        }

        Manga? manga = chapter.Manga;
        if (!string.IsNullOrWhiteSpace(manga?.PrimaryTitle))
        {
            owned.Add(manga.PrimaryTitle);
        }

        foreach (MangaAlternativeTitle alternative in manga?.OtherTitles ?? [])
        {
            if (!string.IsNullOrWhiteSpace(alternative.Title))
            {
                owned.Add(alternative.Title);
            }
        }

        if (!string.IsNullOrWhiteSpace(expectedTitle))
        {
            owned.Add(expectedTitle);
        }

        return owned;
    }
}
