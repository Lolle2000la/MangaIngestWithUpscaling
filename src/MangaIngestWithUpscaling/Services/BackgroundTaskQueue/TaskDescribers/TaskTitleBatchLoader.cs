using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;

/// <summary>Projected chapter display metadata needed to format task titles.</summary>
public sealed record ChapterTitleInfo(string FileName, string? MangaTitle);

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

    /// <summary>Copies all IDs from <paramref name="other" /> into this set.</summary>
    public void MergeFrom(TaskTitleLookupKeys other)
    {
        ChapterIds.UnionWith(other.ChapterIds);
        MangaIds.UnionWith(other.MangaIds);
        UpscalerProfileIds.UnionWith(other.UpscalerProfileIds);
        LibraryIds.UnionWith(other.LibraryIds);
    }

    /// <summary>Returns true when every ID required by <paramref name="required" /> is present.</summary>
    public bool Covers(TaskTitleLookupKeys required) =>
        required.ChapterIds.IsSubsetOf(ChapterIds)
        && required.MangaIds.IsSubsetOf(MangaIds)
        && required.UpscalerProfileIds.IsSubsetOf(UpscalerProfileIds)
        && required.LibraryIds.IsSubsetOf(LibraryIds);
}

/// <summary>
/// Immutable snapshot of title metadata loaded for a specific set of keys. Keeping
/// <see cref="LoadedKeys" /> lets formatters distinguish "queried and deleted" from "not yet
/// loaded in this batch".
/// </summary>
public sealed class TaskTitleLookupData
{
    public static TaskTitleLookupData Empty { get; } =
        new(
            new TaskTitleLookupKeys(),
            new Dictionary<int, ChapterTitleInfo>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>()
        );

    public TaskTitleLookupData(
        TaskTitleLookupKeys loadedKeys,
        IReadOnlyDictionary<int, ChapterTitleInfo> chapters,
        IReadOnlyDictionary<int, string> mangaTitles,
        IReadOnlyDictionary<int, string> upscalerProfileNames,
        IReadOnlyDictionary<int, string> libraryNames
    )
    {
        LoadedKeys = loadedKeys;
        Chapters = chapters;
        MangaTitles = mangaTitles;
        UpscalerProfileNames = upscalerProfileNames;
        LibraryNames = libraryNames;
    }

    public TaskTitleLookupKeys LoadedKeys { get; }
    public IReadOnlyDictionary<int, ChapterTitleInfo> Chapters { get; }
    public IReadOnlyDictionary<int, string> MangaTitles { get; }
    public IReadOnlyDictionary<int, string> UpscalerProfileNames { get; }
    public IReadOnlyDictionary<int, string> LibraryNames { get; }

    public bool HasChapter(int chapterId) => LoadedKeys.ChapterIds.Contains(chapterId);

    public bool HasManga(int mangaId) => LoadedKeys.MangaIds.Contains(mangaId);

    public bool HasUpscalerProfile(int profileId) =>
        LoadedKeys.UpscalerProfileIds.Contains(profileId);

    public bool HasLibrary(int libraryId) => LoadedKeys.LibraryIds.Contains(libraryId);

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
            describerFactory.GetDescriber(task).CollectLookupKeys(task, keys);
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

        await using ApplicationDbContext db = await dbFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        var chapters = new Dictionary<int, ChapterTitleInfo>();
        if (keys.ChapterIds.Count > 0)
        {
            List<int> chapterIds = [.. keys.ChapterIds];
            var rows = await db
                .Chapters.AsNoTracking()
                .Where(c => chapterIds.Contains(c.Id))
                .Select(c => new
                {
                    c.Id,
                    c.FileName,
                    MangaTitle = c.Manga.PrimaryTitle,
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                chapters[row.Id] = new ChapterTitleInfo(row.FileName, row.MangaTitle);
            }
        }

        var mangaTitles = new Dictionary<int, string>();
        if (keys.MangaIds.Count > 0)
        {
            List<int> mangaIds = [.. keys.MangaIds];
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
        if (keys.UpscalerProfileIds.Count > 0)
        {
            List<int> profileIds = [.. keys.UpscalerProfileIds];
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
        if (keys.LibraryIds.Count > 0)
        {
            List<int> libraryIds = [.. keys.LibraryIds];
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

        var loadedKeys = new TaskTitleLookupKeys();
        loadedKeys.MergeFrom(keys);

        return new TaskTitleLookupData(
            loadedKeys,
            chapters,
            mangaTitles,
            profileNames,
            libraryNames
        );
    }
}
