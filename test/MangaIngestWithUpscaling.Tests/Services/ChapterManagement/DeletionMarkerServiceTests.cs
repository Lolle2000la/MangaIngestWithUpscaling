using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.Extensions.DependencyInjection;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     Unit coverage for the in-memory deletion marker service: task-keyed manga markers (two
///     concurrent tasks cannot clear each other's markers, re-marking replaces rather than merges),
///     the inline chapter deletion scopes (idempotent disposal), the derived read indexes
///     (manga/chapter/library queries, fail closed on an unknown library), wholesale startup
///     seeding, <see cref="IDeletionMarkerManager.Clear" />, the DI wiring that exposes one
///     singleton under both the manager and the query interface, and a concurrent
///     read/write smoke test.
/// </summary>
public class DeletionMarkerServiceTests
{
    [Fact]
    public void MarkMangaForDeletion_KeyedByTaskId_TwoTasksForTheSameMangaDoNotClearEachOther()
    {
        DeletionMarkerService markers = new();

        markers.MarkMangaForDeletion(taskId: 1, mangaId: 10, libraryId: 5);
        markers.MarkMangaForDeletion(taskId: 2, mangaId: 10, libraryId: 5);
        Assert.True(markers.IsMangaMarkedForDeletion(10));

        markers.UnmarkMangaForDeletion(1);
        Assert.True(markers.IsMangaMarkedForDeletion(10));

        markers.UnmarkMangaForDeletion(2);
        Assert.False(markers.IsMangaMarkedForDeletion(10));
        Assert.False(markers.HasAnyActiveMarker);
    }

    [Fact]
    public void MarkMangaForDeletion_ReMarkReplacesLibraryAndChapterIdsInsteadOfMerging()
    {
        DeletionMarkerService markers = new();

        markers.MarkMangaForDeletion(1, 10, libraryId: 5, chapterIds: [1, 2, 3]);
        markers.MarkMangaForDeletion(1, 10, libraryId: 7, chapterIds: [4]);

        // The re-mark replaced the earlier attempt's chapter ids and library instead of keeping
        // them: the marker belongs to this task row alone.
        Assert.Equivalent(new[] { 4 }, markers.GetMarkedChapterIds());
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(7));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.False(markers.IsChapterMarkedForDeletion(1));
        Assert.False(markers.IsChapterMarkedForDeletion(2));
        Assert.False(markers.IsChapterMarkedForDeletion(3));
    }

    [Fact]
    public void MarkMangaForDeletion_NonPositiveMangaId_IsANoOp()
    {
        DeletionMarkerService markers = new();

        markers.MarkMangaForDeletion(1, 0, libraryId: 5);
        markers.MarkMangaForDeletion(1, -3, libraryId: 5);

        Assert.False(markers.HasAnyActiveMarker);
        Assert.Empty(markers.GetMarkedMangaIds());
    }

    [Fact]
    public void MarkMangaForDeletion_NonPositiveTaskId_Throws()
    {
        DeletionMarkerService markers = new();

        // The task id is the owner key and must be positive so markers cannot collide across
        // tasks; a non-positive manga id is checked first and stays a silent no-op.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            markers.MarkMangaForDeletion(0, 10, libraryId: 5)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            markers.MarkMangaForDeletion(-1, 10, libraryId: 5)
        );
        Assert.False(markers.HasAnyActiveMarker);
    }

    [Fact]
    public void MarkMangaForDeletion_ChapterIdsAreFilteredToPositiveDistinctValues()
    {
        DeletionMarkerService markers = new();

        markers.MarkMangaForDeletion(1, 10, chapterIds: [1, -2, 0, 3, 1]);

        Assert.Equivalent(new[] { 1, 3 }, markers.GetMarkedChapterIds());
    }

    [Fact]
    public void MarkMangaForDeletion_NonPositiveLibraryId_CountsAsAnUnscopedMarker()
    {
        DeletionMarkerService markers = new();

        markers.MarkMangaForDeletion(1, 10, libraryId: 0);

        // "Unknown" must not read as "nothing to block here": an unscoped marker fails closed and
        // blocks every positive library query, while non-positive library ids never match.
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(1));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(99));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(0));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(-1));
    }

    [Fact]
    public void UnmarkMangaForDeletion_UnknownTaskId_IsANoOp()
    {
        DeletionMarkerService markers = new();

        markers.UnmarkMangaForDeletion(999);

        Assert.False(markers.HasAnyActiveMarker);
    }

    [Fact]
    public void Queries_NonPositiveIdsAreNeverMarked()
    {
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(1, 10, libraryId: 5, chapterIds: [20]);

        Assert.False(markers.IsMangaMarkedForDeletion(0));
        Assert.False(markers.IsMangaMarkedForDeletion(-5));
        Assert.False(markers.IsChapterMarkedForDeletion(0));
        Assert.False(markers.IsChapterMarkedForDeletion(-5));
    }

    [Fact]
    public void HasActiveDeletionMarkerInLibrary_ScopedMarkerMatchesOnlyItsLibrary()
    {
        DeletionMarkerService markers = new();

        markers.MarkMangaForDeletion(1, 10, libraryId: 5);

        Assert.True(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(6));

        // A second marker with an unknown library fails closed for every library.
        markers.MarkMangaForDeletion(2, 11);

        Assert.True(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(6));

        markers.UnmarkMangaForDeletion(2);
        // Removing the unscoped marker ends the fail-closed block for every library; the
        // surviving scoped marker still blocks only its own library.
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(6));

        markers.UnmarkMangaForDeletion(1);
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(6));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(5));
    }

    [Fact]
    public void BeginChapterDeletion_MarksChapterAndParentManga_ScopeDisposalIsIdempotent()
    {
        DeletionMarkerService markers = new();

        IDisposable scope = markers.BeginChapterDeletion(10, 20, libraryId: 5);
        Assert.True(markers.IsChapterMarkedForDeletion(20));
        Assert.True(markers.IsMangaMarkedForDeletion(10));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.True(markers.HasAnyActiveMarker);

        // Disposing twice must remove the marker exactly once without throwing.
        scope.Dispose();
        scope.Dispose();
        Assert.False(markers.IsChapterMarkedForDeletion(20));
        Assert.False(markers.IsMangaMarkedForDeletion(10));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.False(markers.HasAnyActiveMarker);
    }

    [Fact]
    public void BeginChapterDeletion_TwoScopes_DisposingOneKeepsTheOther()
    {
        DeletionMarkerService markers = new();

        IDisposable first = markers.BeginChapterDeletion(10, 20, libraryId: 5);
        IDisposable second = markers.BeginChapterDeletion(11, 21, libraryId: 6);

        first.Dispose();

        Assert.False(markers.IsChapterMarkedForDeletion(20));
        Assert.True(markers.IsChapterMarkedForDeletion(21));
        Assert.True(markers.IsMangaMarkedForDeletion(11));

        second.Dispose();
        Assert.False(markers.HasAnyActiveMarker);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(-1, 20)]
    [InlineData(10, 0)]
    [InlineData(10, -1)]
    public void BeginChapterDeletion_NonPositiveMangaOrChapterId_Throws(int mangaId, int chapterId)
    {
        DeletionMarkerService markers = new();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            markers.BeginChapterDeletion(mangaId, chapterId, libraryId: 5)
        );
        Assert.False(markers.HasAnyActiveMarker);
    }

    [Fact]
    public void BeginChapterDeletion_NonPositiveLibraryId_FailsClosedForEveryLibrary()
    {
        DeletionMarkerService markers = new();

        using IDisposable scope = markers.BeginChapterDeletion(10, 20, libraryId: 0);

        Assert.True(markers.HasActiveDeletionMarkerInLibrary(1));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(99));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(0));
    }

    [Fact]
    public void SeedMangaDeletionTasks_ReplacesTaskMarkersOnly_LeavesChapterScopesUntouched()
    {
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(1, 10, libraryId: 5, chapterIds: [100]);
        using IDisposable chapterScope = markers.BeginChapterDeletion(20, 200, libraryId: 6);

        markers.SeedMangaDeletionTasks([
            new MangaDeletionTaskMarkerSeed(2, 30, 7, [300]),
            new MangaDeletionTaskMarkerSeed(1, 999, 8, [999]),
        ]);

        // The seeded task markers replaced the earlier ones wholesale (task 1 now points at 999).
        Assert.False(markers.IsMangaMarkedForDeletion(10));
        Assert.False(markers.IsChapterMarkedForDeletion(100));
        Assert.True(markers.IsMangaMarkedForDeletion(30));
        Assert.True(markers.IsMangaMarkedForDeletion(999));
        Assert.True(markers.IsChapterMarkedForDeletion(300));
        Assert.True(markers.IsChapterMarkedForDeletion(999));
        Assert.Equivalent(new[] { 30, 999 }, markers.GetMarkedMangaIds());

        // The inline chapter scope survived the wholesale replacement.
        Assert.True(markers.IsChapterMarkedForDeletion(200));
        Assert.True(markers.IsMangaMarkedForDeletion(20));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(6));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(7));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(8));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(5));

        chapterScope.Dispose();
        Assert.False(markers.IsChapterMarkedForDeletion(200));
    }

    [Fact]
    public void SeedMangaDeletionTasks_IgnoresInvalidSeedsAndDuplicateTaskIdsFirstWins()
    {
        DeletionMarkerService markers = new();

        markers.SeedMangaDeletionTasks([
            new MangaDeletionTaskMarkerSeed(1, 0),
            new MangaDeletionTaskMarkerSeed(2, 10, 5),
            new MangaDeletionTaskMarkerSeed(2, 99, 6),
            new MangaDeletionTaskMarkerSeed(3, -1),
        ]);

        // A non-positive manga id is skipped; the first seed per task id wins over later ones.
        Assert.Equivalent(new[] { 10 }, markers.GetMarkedMangaIds());
        Assert.True(markers.IsMangaMarkedForDeletion(10));
        Assert.False(markers.IsMangaMarkedForDeletion(99));
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(6));
    }

    [Fact]
    public void SeedMangaDeletionTasks_EmptySequence_ClearsEveryTaskMarker()
    {
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(1, 10, libraryId: 5);

        markers.SeedMangaDeletionTasks([]);

        Assert.False(markers.HasAnyActiveMarker);
        Assert.False(markers.IsMangaMarkedForDeletion(10));
    }

    [Fact]
    public void Clear_RemovesTaskAndChapterMarkers()
    {
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(1, 10, libraryId: 5, chapterIds: [100]);
        IDisposable chapterScope = markers.BeginChapterDeletion(20, 200, libraryId: 6);

        markers.Clear();

        Assert.False(markers.HasAnyActiveMarker);
        Assert.False(markers.IsMangaMarkedForDeletion(10));
        Assert.False(markers.IsChapterMarkedForDeletion(100));
        Assert.False(markers.IsChapterMarkedForDeletion(200));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(5));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(6));

        // The already-cleared scope disposes without affecting the (now empty) state.
        chapterScope.Dispose();
        Assert.False(markers.HasAnyActiveMarker);
    }

    [Fact]
    public void ServiceRegistrationMirroring_BothMarkerInterfacesResolveTheSameSingleton()
    {
        // Mirrors ServiceRegistration.RegisterAppServices: one singleton registered under both
        // its read and write interfaces.
        ServiceCollection services = new();
        services.AddSingleton<DeletionMarkerService>();
        services.AddSingleton<IDeletionMarkerManager>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        services.AddSingleton<IDeletionMarkerQuery>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );

        using ServiceProvider provider = services.BuildServiceProvider();
        IDeletionMarkerManager manager = provider.GetRequiredService<IDeletionMarkerManager>();
        IDeletionMarkerQuery query = provider.GetRequiredService<IDeletionMarkerQuery>();

        Assert.Same(manager, query);
        Assert.IsType<DeletionMarkerService>(manager);

        // One instance: a mark through the write side is immediately visible on the read side.
        manager.MarkMangaForDeletion(taskId: 1, mangaId: 10, libraryId: 5, chapterIds: [20]);
        Assert.True(query.IsMangaMarkedForDeletion(10));
        Assert.True(query.IsChapterMarkedForDeletion(20));
        Assert.True(query.HasActiveDeletionMarkerInLibrary(5));
        Assert.True(query.HasAnyActiveMarker);
    }

    [Fact]
    public void ConcurrentMarkUnmarkAndQueries_NeverThrow()
    {
        DeletionMarkerService markers = new();

        // Smoke test for the lock-protected indexes: concurrent writers, readers, chapter scopes,
        // wholesale seeds and unmarks must never throw (a race in the index rebuild would surface
        // here as an exception from Parallel.For).
        Parallel.For(0, 500, i =>
        {
            int taskId = i % 16 + 1;
            int mangaId = i % 8 + 1;
            int? libraryId = i % 3 == 0 ? null : i % 4 + 1;
            IReadOnlyCollection<int>? chapterIds = i % 2 == 0 ? [i % 5 + 1] : null;
            markers.MarkMangaForDeletion(taskId, mangaId, libraryId, chapterIds);
            markers.IsMangaMarkedForDeletion(mangaId);
            markers.IsChapterMarkedForDeletion(i % 5 + 1);
            markers.HasActiveDeletionMarkerInLibrary(i % 4 + 1);
            markers.GetMarkedMangaIds();
            markers.GetMarkedChapterIds();
            if (i % 7 == 0)
            {
                markers.UnmarkMangaForDeletion(taskId);
            }
            if (i % 11 == 0)
            {
                using IDisposable scope = markers.BeginChapterDeletion(
                    mangaId,
                    i % 5 + 1,
                    i % 2 + 1
                );
            }
            if (i % 50 == 0)
            {
                markers.SeedMangaDeletionTasks([new MangaDeletionTaskMarkerSeed(taskId, mangaId)]);
            }
        });

        // The service stays fully usable after the concurrent hammering.
        markers.Clear();
        Assert.False(markers.HasAnyActiveMarker);
        markers.MarkMangaForDeletion(1, 10, libraryId: 5);
        Assert.True(markers.IsMangaMarkedForDeletion(10));
    }
}
