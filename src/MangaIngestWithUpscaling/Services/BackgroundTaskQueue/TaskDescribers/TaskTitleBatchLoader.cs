using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

/// <summary>Projected chapter display metadata needed to format task titles and manga grouping.</summary>
public sealed record ChapterTitleInfo(string FileName, string? MangaTitle, int MangaId = 0);

/// <summary>
/// Entity IDs collected across a batch of tasks so <see cref="TaskTitleBatchLoader" /> can load
/// all title metadata using a single database context and at most one query per entity type.
/// </summary>
public sealed class TaskTitleLookupKeys
{
    public HashSet<int> ChapterIds { get; } = [];
    public HashSet<int> MangaIds { get; } = [];
    public HashSet<int> UpscalerProfileIds { get; } = [];
    public HashSet<int> LibraryIds { get; } = [];

    public bool IsEmpty =>
        ChapterIds.Count == 0
        && MangaIds.Count == 0
        && UpscalerProfileIds.Count == 0
        && LibraryIds.Count == 0;
}

/// <summary>
/// Immutable snapshot of title metadata loaded for a specific set of keys. Tracks which IDs were
/// queried so formatters can distinguish "queried and deleted" from "not yet loaded in this batch".
/// </summary>
public sealed class TaskTitleLookupData
{
    private readonly HashSet<int> _loadedChapterIds;
    private readonly HashSet<int> _loadedMangaIds;
    private readonly HashSet<int> _loadedUpscalerProfileIds;
    private readonly HashSet<int> _loadedLibraryIds;

    public static TaskTitleLookupData Empty { get; } =
        new(
            [],
            [],
            [],
            [],
            new Dictionary<int, ChapterTitleInfo>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>()
        );

    public TaskTitleLookupData(
        IEnumerable<int> loadedChapterIds,
        IEnumerable<int> loadedMangaIds,
        IEnumerable<int> loadedUpscalerProfileIds,
        IEnumerable<int> loadedLibraryIds,
        IReadOnlyDictionary<int, ChapterTitleInfo> chapters,
        IReadOnlyDictionary<int, string> mangaTitles,
        IReadOnlyDictionary<int, string> upscalerProfileNames,
        IReadOnlyDictionary<int, string> libraryNames
    )
    {
        _loadedChapterIds = [.. loadedChapterIds];
        _loadedMangaIds = [.. loadedMangaIds];
        _loadedUpscalerProfileIds = [.. loadedUpscalerProfileIds];
        _loadedLibraryIds = [.. loadedLibraryIds];
        Chapters = chapters;
        MangaTitles = mangaTitles;
        UpscalerProfileNames = upscalerProfileNames;
        LibraryNames = libraryNames;
    }

    public IReadOnlyDictionary<int, ChapterTitleInfo> Chapters { get; }
    public IReadOnlyDictionary<int, string> MangaTitles { get; }
    public IReadOnlyDictionary<int, string> UpscalerProfileNames { get; }
    public IReadOnlyDictionary<int, string> LibraryNames { get; }

    public bool HasChapter(int chapterId) => _loadedChapterIds.Contains(chapterId);

    public bool HasManga(int mangaId) => _loadedMangaIds.Contains(mangaId);

    public bool HasUpscalerProfile(int profileId) => _loadedUpscalerProfileIds.Contains(profileId);

    public bool HasLibrary(int libraryId) => _loadedLibraryIds.Contains(libraryId);

    public bool TryGetChapter(int chapterId, out ChapterTitleInfo? info) =>
        Chapters.TryGetValue(chapterId, out info);

    public bool TryGetMangaTitle(int mangaId, out string? title) =>
        MangaTitles.TryGetValue(mangaId, out title);

    public bool TryGetUpscalerProfileName(int profileId, out string? name) =>
        UpscalerProfileNames.TryGetValue(profileId, out name);

    public bool TryGetLibraryName(int libraryId, out string? name) =>
        LibraryNames.TryGetValue(libraryId, out name);
}

/// <summary>
/// Batches task title metadata lookups across many tasks into a single
/// <see cref="ApplicationDbContext" /> / database connection, avoiding N+1 connection bursts when
/// rendering pages such as <c>/tasks</c>.
/// </summary>
[RegisterScoped]
public sealed class TaskTitleBatchLoader(
    ITaskDescriberFactory describerFactory,
    IDbContextFactory<ApplicationDbContext> dbFactory
)
{
    /// <summary>
    /// Collects all lookup keys needed by <paramref name="tasks" /> and loads them with one
    /// database context.
    /// </summary>
    public async Task<TaskTitleLookupData> LoadAsync(
        IEnumerable<BaseTask> tasks,
        CancellationToken cancellationToken = default
    )
    {
        var keys = new TaskTitleLookupKeys();
        CollectKeys(tasks, keys);
        return await LoadKeysAsync(keys, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Collects required lookup keys for <paramref name="tasks" /> into <paramref name="keys" />.</summary>
    public void CollectKeys(IEnumerable<BaseTask> tasks, TaskTitleLookupKeys keys)
    {
        foreach (BaseTask task in tasks)
        {
            try
            {
                describerFactory.GetDescriber(task).CollectLookupKeys(task, keys);
            }
            catch (NotImplementedException)
            {
                // Leave unknown task payloads to their own render path rather than failing the batch.
            }
        }
    }

    /// <summary>Loads all entity metadata listed in <paramref name="keys" /> using one database context.</summary>
    public Task<TaskTitleLookupData> LoadKeysAsync(
        TaskTitleLookupKeys keys,
        CancellationToken cancellationToken = default
    ) => LoadKeysAsync(dbFactory, keys, cancellationToken);

    /// <summary>
    /// Shared single-context loader usable directly by describers when resolving a single task
    /// outside a page batch.
    /// </summary>
    public static async Task<TaskTitleLookupData> LoadKeysAsync(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        TaskTitleLookupKeys keys,
        CancellationToken cancellationToken = default
    )
    {
        if (keys.IsEmpty)
        {
            return TaskTitleLookupData.Empty;
        }

        // Snapshot IDs upfront so concurrent caller mutation mid-await cannot skew the recorded loaded sets.
        List<int> chapterIds = [.. keys.ChapterIds];
        List<int> mangaIds = [.. keys.MangaIds];
        List<int> profileIds = [.. keys.UpscalerProfileIds];
        List<int> libraryIds = [.. keys.LibraryIds];

        await using ApplicationDbContext db = await dbFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        var chapters = new Dictionary<int, ChapterTitleInfo>();
        if (chapterIds.Count > 0)
        {
            var rows = await db
                .Chapters.AsNoTracking()
                .Where(c => chapterIds.Contains(c.Id))
                .Select(c => new
                {
                    c.Id,
                    c.FileName,
                    c.MangaId,
                    MangaTitle = c.Manga.PrimaryTitle,
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                chapters[row.Id] = new ChapterTitleInfo(row.FileName, row.MangaTitle, row.MangaId);
            }
        }

        var mangaTitles = new Dictionary<int, string>();
        if (mangaIds.Count > 0)
        {
            var rows = await db
                .MangaSeries.AsNoTracking()
                .Where(m => mangaIds.Contains(m.Id))
                .Select(m => new { m.Id, m.PrimaryTitle })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                mangaTitles[row.Id] = row.PrimaryTitle;
            }
        }

        var profileNames = new Dictionary<int, string>();
        if (profileIds.Count > 0)
        {
            var rows = await db
                .UpscalerProfiles.AsNoTracking()
                .IgnoreQueryFilters()
                .Where(p => profileIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Name })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                profileNames[row.Id] = row.Name;
            }
        }

        var libraryNames = new Dictionary<int, string>();
        if (libraryIds.Count > 0)
        {
            var rows = await db
                .Libraries.AsNoTracking()
                .Where(l => libraryIds.Contains(l.Id))
                .Select(l => new { l.Id, l.Name })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                libraryNames[row.Id] = row.Name;
            }
        }

        return new TaskTitleLookupData(
            chapterIds,
            mangaIds,
            profileIds,
            libraryIds,
            chapters,
            mangaTitles,
            profileNames,
            libraryNames
        );
    }
}
