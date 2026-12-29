using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

/// <summary>Cached chapter display metadata used by task describers.</summary>
public sealed record ChapterTitleEntry(string FileName, string? MangaTitle);

/// <summary>
/// Short-TTL singleton cache and concurrency gate for chapter title lookups performed by
/// <see cref="WorkflowStepTaskDescriber" />. Prevents rendering many active job cards on
/// <c>/tasks</c> from opening dozens of simultaneous PostgreSQL connections.
/// </summary>
[RegisterSingleton]
public sealed class ChapterTitleCache
{
    private static readonly TimeSpan EntryTtl = TimeSpan.FromSeconds(60);
    private const int MaxConcurrentLookups = 4;

    private readonly ConcurrentDictionary<
        int,
        (ChapterTitleEntry? Entry, DateTimeOffset ExpiresAt)
    > _entries = new();
    private readonly SemaphoreSlim _lookupGate = new(MaxConcurrentLookups, MaxConcurrentLookups);

    /// <summary>Seeds or refreshes cached entries from a batched query.</summary>
    public void Set(int chapterId, string fileName, string? mangaTitle)
    {
        _entries[chapterId] = (
            new ChapterTitleEntry(fileName, mangaTitle),
            DateTimeOffset.UtcNow + EntryTtl
        );
    }

    /// <summary>Returns a cached entry (including negative hits) if still fresh.</summary>
    public bool TryGet(int chapterId, out ChapterTitleEntry? entry)
    {
        if (
            _entries.TryGetValue(chapterId, out var cached)
            && cached.ExpiresAt > DateTimeOffset.UtcNow
        )
        {
            entry = cached.Entry;
            return true;
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// Looks up chapter title metadata with caching and bounded concurrency so simultaneous UI
    /// renders never exhaust the database connection pool.
    /// </summary>
    public async Task<ChapterTitleEntry?> GetOrLoadAsync(
        int chapterId,
        IDbContextFactory<ApplicationDbContext> dbFactory,
        CancellationToken cancellationToken = default
    )
    {
        if (TryGet(chapterId, out ChapterTitleEntry? hit))
        {
            return hit;
        }

        await _lookupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGet(chapterId, out hit))
            {
                return hit;
            }

            await using ApplicationDbContext db = await dbFactory
                .CreateDbContextAsync(cancellationToken)
                .ConfigureAwait(false);
            var chapter = await db
                .Chapters.AsNoTracking()
                .Where(c => c.Id == chapterId)
                .Select(c => new { c.FileName, MangaTitle = c.Manga.PrimaryTitle })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            ChapterTitleEntry? loaded = chapter is null
                ? null
                : new ChapterTitleEntry(chapter.FileName, chapter.MangaTitle);
            _entries[chapterId] = (loaded, DateTimeOffset.UtcNow + EntryTtl);
            return loaded;
        }
        finally
        {
            _lookupGate.Release();
        }
    }
}
