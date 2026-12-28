using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Resolves live <c>Library -&gt; Manga -&gt; Chapter</c> ancestor chains from the database for
///     lock conflict checks. Resolving at scheduling time (rather than storing parent ids on
///     <see cref="PersistedTaskLock" /> at enqueue time) ensures moves and merges never leave stale
///     conflict metadata behind.
/// </summary>
public static class TaskLockResolver
{
    public static async Task<IReadOnlyList<ResolvedLockTarget>> ResolveAsync(
        ApplicationDbContext dbContext,
        IReadOnlyCollection<TaskLockRequest> requests,
        CancellationToken cancellationToken = default
    )
    {
        if (requests.Count == 0)
        {
            return [];
        }

        Dictionary<int, (int MangaId, int LibraryId)> chapterParents = [];
        Dictionary<int, int> mangaLibraries = [];

        int[] chapterIds = requests
            .Where(r => r.ScopeKind == TaskLockScopeKind.Chapter && r.ScopeId > 0)
            .Select(r => r.ScopeId)
            .Distinct()
            .ToArray();
        if (chapterIds.Length > 0)
        {
            var rows = await dbContext
                .Chapters.AsNoTracking()
                .Where(c => chapterIds.Contains(c.Id))
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    LibraryId = c.Manga.LibraryId,
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                chapterParents[row.Id] = (row.MangaId, row.LibraryId);
            }
        }

        int[] mangaIds = requests
            .Where(r => r.ScopeKind == TaskLockScopeKind.Manga && r.ScopeId > 0)
            .Select(r => r.ScopeId)
            .Distinct()
            .ToArray();
        if (mangaIds.Length > 0)
        {
            var rows = await dbContext
                .MangaSeries.AsNoTracking()
                .Where(m => mangaIds.Contains(m.Id))
                .Select(m => new { m.Id, m.LibraryId })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                mangaLibraries[row.Id] = row.LibraryId;
            }
        }

        return Project(requests, chapterParents, mangaLibraries);
    }

    public static async Task<Dictionary<int, IReadOnlyList<ResolvedLockTarget>>> ResolveBatchAsync(
        ApplicationDbContext dbContext,
        IReadOnlyCollection<PersistedTask> tasks,
        CancellationToken cancellationToken = default
    )
    {
        var result = new Dictionary<int, IReadOnlyList<ResolvedLockTarget>>(tasks.Count);
        if (tasks.Count == 0)
        {
            return result;
        }

        var allRequests = tasks
            .SelectMany(t =>
                t.Locks.Select(l => new TaskLockRequest(l.ScopeKind, l.ScopeId, l.Mode))
            )
            .ToList();
        if (allRequests.Count == 0)
        {
            foreach (PersistedTask task in tasks)
            {
                result[task.Id] = [];
            }

            return result;
        }

        Dictionary<int, (int MangaId, int LibraryId)> chapterParents = [];
        Dictionary<int, int> mangaLibraries = [];

        int[] chapterIds = allRequests
            .Where(r => r.ScopeKind == TaskLockScopeKind.Chapter && r.ScopeId > 0)
            .Select(r => r.ScopeId)
            .Distinct()
            .ToArray();
        if (chapterIds.Length > 0)
        {
            var rows = await dbContext
                .Chapters.AsNoTracking()
                .Where(c => chapterIds.Contains(c.Id))
                .Select(c => new
                {
                    c.Id,
                    c.MangaId,
                    LibraryId = c.Manga.LibraryId,
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                chapterParents[row.Id] = (row.MangaId, row.LibraryId);
            }
        }

        int[] mangaIds = allRequests
            .Where(r => r.ScopeKind == TaskLockScopeKind.Manga && r.ScopeId > 0)
            .Select(r => r.ScopeId)
            .Distinct()
            .ToArray();
        if (mangaIds.Length > 0)
        {
            var rows = await dbContext
                .MangaSeries.AsNoTracking()
                .Where(m => mangaIds.Contains(m.Id))
                .Select(m => new { m.Id, m.LibraryId })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                mangaLibraries[row.Id] = row.LibraryId;
            }
        }

        foreach (PersistedTask task in tasks)
        {
            var reqs = task
                .Locks.Select(l => new TaskLockRequest(l.ScopeKind, l.ScopeId, l.Mode))
                .ToList();
            result[task.Id] = Project(reqs, chapterParents, mangaLibraries);
        }

        return result;
    }

    private static IReadOnlyList<ResolvedLockTarget> Project(
        IReadOnlyCollection<TaskLockRequest> requests,
        Dictionary<int, (int MangaId, int LibraryId)> chapterParents,
        Dictionary<int, int> mangaLibraries
    )
    {
        if (requests.Count == 0)
        {
            return [];
        }

        var resolved = new List<ResolvedLockTarget>(requests.Count);
        foreach (TaskLockRequest req in requests)
        {
            switch (req.ScopeKind)
            {
                case TaskLockScopeKind.Library:
                    resolved.Add(
                        new ResolvedLockTarget(
                            req.ScopeKind,
                            req.ScopeId,
                            req.Mode,
                            LibraryId: req.ScopeId,
                            MangaId: null,
                            ChapterId: null
                        )
                    );
                    break;
                case TaskLockScopeKind.Manga:
                    resolved.Add(
                        new ResolvedLockTarget(
                            req.ScopeKind,
                            req.ScopeId,
                            req.Mode,
                            LibraryId: mangaLibraries.TryGetValue(req.ScopeId, out int libId)
                                ? libId
                                : null,
                            MangaId: req.ScopeId,
                            ChapterId: null
                        )
                    );
                    break;
                case TaskLockScopeKind.Chapter:
                    if (chapterParents.TryGetValue(req.ScopeId, out var parents))
                    {
                        resolved.Add(
                            new ResolvedLockTarget(
                                req.ScopeKind,
                                req.ScopeId,
                                req.Mode,
                                LibraryId: parents.LibraryId,
                                MangaId: parents.MangaId,
                                ChapterId: req.ScopeId
                            )
                        );
                    }
                    else
                    {
                        // Chapter row may be gone (e.g. mid-delete); still lock the chapter id itself.
                        resolved.Add(
                            new ResolvedLockTarget(
                                req.ScopeKind,
                                req.ScopeId,
                                req.Mode,
                                LibraryId: null,
                                MangaId: null,
                                ChapterId: req.ScopeId
                            )
                        );
                    }

                    break;
                default:
                    resolved.Add(
                        new ResolvedLockTarget(
                            req.ScopeKind,
                            req.ScopeId,
                            req.Mode,
                            LibraryId: null,
                            MangaId: null,
                            ChapterId: null
                        )
                    );
                    break;
            }
        }

        return resolved;
    }
}
