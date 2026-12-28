using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     Integration coverage for <see cref="DeletionMarkerSeeder" />: the startup seed re-derives
///     the in-memory manga deletion markers from the persisted task rows, so only active
///     (Pending, Processing, Failed) <see cref="DeleteMangaTask" /> rows mark their manga, the
///     task payload's recovery snapshot scopes the marker to its library and chapters, an earlier
///     (stale) marking is replaced wholesale, repeat seeding is idempotent, and a restart
///     re-derives every marker from the rows that survived the process.
/// </summary>
public class DeletionMarkerSeederTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _db;

    public DeletionMarkerSeederTests()
    {
        _db = TestDatabaseHelper.CreateDatabase();
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task SeedAsync_MarksOnlyActiveDeleteMangaRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await AddTaskAsync(new DeleteMangaTask(10, true, true), PersistedTaskStatus.Pending, ct);
        await AddTaskAsync(new DeleteMangaTask(11, true, true), PersistedTaskStatus.Processing, ct);
        await AddTaskAsync(new DeleteMangaTask(12, true, true), PersistedTaskStatus.Failed, ct);
        await AddTaskAsync(new DeleteMangaTask(13, true, true), PersistedTaskStatus.Completed, ct);
        await AddTaskAsync(new DeleteMangaTask(14, true, true), PersistedTaskStatus.Canceled, ct);
        // Non-delete task types never mark, whatever their status.
        await AddTaskAsync(
            new RenameMangaTask(15, "Renamed", false, "op-1"),
            PersistedTaskStatus.Pending,
            ct
        );
        await AddTaskAsync(new LoggingTask { Message = "x" }, PersistedTaskStatus.Pending, ct);

        DeletionMarkerService markers = new();
        await CreateSeeder(markers).SeedAsync(ct);

        Assert.Equivalent(new[] { 10, 11, 12 }, markers.GetMarkedMangaIds());
        Assert.True(markers.IsMangaMarkedForDeletion(10));
        Assert.True(markers.IsMangaMarkedForDeletion(11));
        Assert.True(markers.IsMangaMarkedForDeletion(12));
        Assert.False(markers.IsMangaMarkedForDeletion(13));
        Assert.False(markers.IsMangaMarkedForDeletion(14));
        Assert.False(markers.IsMangaMarkedForDeletion(15));
        Assert.True(markers.HasAnyActiveMarker);
    }

    [Fact]
    public async Task SeedAsync_ScopesTheMarkerFromTheRecoverySnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        MangaDeletionRecoverySnapshot snapshot = new(
            7,
            [
                new MangaDeletionRecoveryChapter(100, "Test Manga/a.cbz", "a.cbz", false),
                new MangaDeletionRecoveryChapter(101, "Test Manga/b.cbz", "b.cbz", true),
            ]
        );
        await AddTaskAsync(
            new DeleteMangaTask(20, true, true) { RecoverySnapshot = snapshot },
            PersistedTaskStatus.Pending,
            ct
        );

        DeletionMarkerService markers = new();
        await CreateSeeder(markers).SeedAsync(ct);

        Assert.True(markers.IsMangaMarkedForDeletion(20));
        Assert.Equivalent(new[] { 100, 101 }, markers.GetMarkedChapterIds());
        Assert.True(markers.IsChapterMarkedForDeletion(100));
        Assert.True(markers.IsChapterMarkedForDeletion(101));
        // The marker carries the snapshot's library, so only that library is blocked.
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(7));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(8));
    }

    [Fact]
    public async Task SeedAsync_ReplacesEarlierTaskMarkersWholesale()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A marker from an earlier attempt (or a hand-marked row) that no longer matches any
        // active persisted row must not survive the seed: the rows are the source of truth.
        DeletionMarkerService markers = new();
        markers.MarkMangaForDeletion(taskId: 900, mangaId: 77, libraryId: 3, chapterIds: [500]);
        await AddTaskAsync(
            new DeleteMangaTask(20, true, true)
            {
                RecoverySnapshot = new MangaDeletionRecoverySnapshot(9, []),
            },
            PersistedTaskStatus.Pending,
            ct
        );

        await CreateSeeder(markers).SeedAsync(ct);

        Assert.False(markers.IsMangaMarkedForDeletion(77));
        Assert.False(markers.IsChapterMarkedForDeletion(500));
        Assert.False(markers.HasActiveDeletionMarkerInLibrary(3));
        // The seeded task's snapshot library (9) is marked too: a bare unscoped fail-closed
        // marker would block the wrong library or none at all.
        Assert.True(markers.HasActiveDeletionMarkerInLibrary(9));
        Assert.True(markers.IsMangaMarkedForDeletion(20));
        Assert.Equivalent(new[] { 20 }, markers.GetMarkedMangaIds());
    }

    [Fact]
    public async Task SeedAsync_Repeated_IsIdempotent()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await AddTaskAsync(new DeleteMangaTask(10, true, true), PersistedTaskStatus.Pending, ct);
        await AddTaskAsync(new DeleteMangaTask(11, true, true), PersistedTaskStatus.Failed, ct);

        DeletionMarkerService markers = new();
        IDeletionMarkerSeeder seeder = CreateSeeder(markers);
        await seeder.SeedAsync(ct);
        IReadOnlyCollection<int> first = markers.GetMarkedMangaIds();

        await seeder.SeedAsync(ct);

        Assert.Equivalent(new[] { 10, 11 }, markers.GetMarkedMangaIds());
        Assert.Equal(first.Count, markers.GetMarkedMangaIds().Count);
        Assert.True(markers.HasAnyActiveMarker);
    }

    [Fact]
    public async Task SeedAsync_AfterRestart_ReDerivesMarkersFromThePersistedRows()
    {
        // A deletion row that survived the crash (Failed, with a recovery snapshot) must
        // re-derive its marker in a brand-new service instance: the in-memory markers die with
        // the process and the persisted rows are the source of truth across restarts.
        CancellationToken ct = TestContext.Current.CancellationToken;
        MangaDeletionRecoverySnapshot snapshot = new(
            5,
            [new MangaDeletionRecoveryChapter(50, "Test Manga/a.cbz", "a.cbz", false)]
        );
        await AddTaskAsync(
            new DeleteMangaTask(30, true, false) { RecoverySnapshot = snapshot },
            PersistedTaskStatus.Failed,
            ct
        );

        DeletionMarkerService beforeRestart = new();
        await CreateSeeder(beforeRestart).SeedAsync(ct);
        Assert.True(beforeRestart.IsMangaMarkedForDeletion(30));

        DeletionMarkerService restarted = new();
        Assert.False(restarted.HasAnyActiveMarker);
        await CreateSeeder(restarted).SeedAsync(ct);

        Assert.True(restarted.IsMangaMarkedForDeletion(30));
        Assert.True(restarted.IsChapterMarkedForDeletion(50));
        Assert.True(restarted.HasActiveDeletionMarkerInLibrary(5));
        Assert.False(restarted.HasActiveDeletionMarkerInLibrary(6));
    }

    private DeletionMarkerSeeder CreateSeeder(DeletionMarkerService markers) =>
        new(_db.CreateFactory(), markers, NullLogger<DeletionMarkerSeeder>.Instance);

    private async Task<int> AddTaskAsync(
        BaseTask data,
        PersistedTaskStatus status,
        CancellationToken ct
    )
    {
        PersistedTask row = new() { Data = data, Status = status };
        _db.Context.PersistedTasks.Add(row);
        await _db.Context.SaveChangesAsync(ct);
        return row.Id;
    }
}
