using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Coverage for the enqueue/execution guards: manga-mutation tasks conflict on their manga
///     resources, chapter-scoped tasks are checked against an in-flight deletion of their chapter
///     or parent manga (resolved fresh from the database), deletion markers block the mangas they
///     cover, and self/exclude/ambient identities never lock themselves out.
/// </summary>
public class TaskLockServiceTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;
    private readonly TaskLockService _service;
    private int _order;

    public TaskLockServiceTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;
        _service = new TaskLockService(
            _testDb.CreateFactory(),
            Substitute.For<ILogger<TaskLockService>>()
        );
    }

    public async ValueTask DisposeAsync() => await _testDb.DisposeAsync();

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("merge")]
    public async Task EnsureCanEnqueue_ActiveMangaMutation_BlocksSameMangaEnqueue(string activeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);

        await SeedTaskAsync(
            MutationTask(activeKind, manga.Id, manga.Id),
            PersistedTaskStatus.Pending,
            ct
        );

        // A rename of the same manga conflicts with every active mutation of it.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(Rename(manga.Id), ct)
        );

        // The chapter belongs to the manga, so the chapter-scope guard sees the same conflict
        // only when the active task is a deletion; rename/merge leave chapter enqueues alone.
        if (activeKind == "delete")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct)
            );
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("merge")]
    public async Task EnsureCanEnqueue_ActiveMangaMutation_AllowsDifferentManga(string activeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, _) = await SeedMangaWithChapterAsync(ct);
        Manga other = await SeedMangaAsync(library, "Other", ct);
        Chapter otherChapter = await SeedChapterAsync(other, "other-ch1.zip", ct);

        await SeedTaskAsync(
            MutationTask(activeKind, manga.Id, manga.Id),
            PersistedTaskStatus.Pending,
            ct
        );

        await _service.EnsureCanEnqueueAsync(Rename(other.Id), ct);
        await _service.EnsureCanEnqueueAsync(Delete(other.Id), ct);
        await _service.EnsureCanEnqueueAsync(Merge(other.Id), ct);
        // The chapter belongs to the *other* manga, so the chapter-scope guard sees no conflict.
        await _service.EnsureCanEnqueueAsync(Upscale(otherChapter.Id), ct);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("rename")]
    [InlineData("merge")]
    public async Task EnsureCanEnqueue_ChapterUpscaleAllowed_DuringRenameOrMergeOnParentManga(
        string activeKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);

        await SeedTaskAsync(
            MutationTask(activeKind, manga.Id, manga.Id),
            PersistedTaskStatus.Pending,
            ct
        );

        // Chapter-scoped tasks are not manga-mutation tasks: a rename or merge on the parent
        // manga does not block them (only an in-flight deletion does, see the other tests).
        await _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Pending)]
    [InlineData(PersistedTaskStatus.Processing)]
    public async Task EnsureCanEnqueue_ChapterUpscaleBlocked_ByActiveDeleteMangaTask(
        PersistedTaskStatus status
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);

        await SeedTaskAsync(
            new DeleteMangaTask(manga.Id, deleteOriginalFiles: true, deleteUpscaledFiles: true),
            status,
            ct
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_ChapterUpscaleBlocked_ByDeletionMarkerOnChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);

        // A chapter-scoped deletion marker with no task row (the rows may already be gone).
        await SeedMarkerAsync(mangaId: null, chapterId: chapter.Id, library.Id, ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_ChapterUpscaleBlocked_ByDeletionMarkerOnParentManga()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);

        await SeedMarkerAsync(mangaId: manga.Id, chapterId: null, library.Id, ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_ChapterUpscaleAllowed_WhenNothingActive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);

        await _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_UnknownChapter_NoMangaCheck_MarkerByChapterStillBlocks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, _, _) = await SeedMangaWithChapterAsync(ct);

        // A chapter row that does not exist contributes no manga; only the marker-by-chapter
        // query can still see it.
        await _service.EnsureCanEnqueueAsync(Upscale(9999), ct);

        await SeedMarkerAsync(mangaId: null, chapterId: 9999, library.Id, ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(Upscale(9999), ct)
        );
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("rename")]
    [InlineData("merge")]
    public async Task EnsureCanEnqueue_StructuralMutationBlocked_ByDeletionMarkerOnManga(
        string queuedKind
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, _) = await SeedMangaWithChapterAsync(ct);

        await SeedMarkerAsync(mangaId: manga.Id, chapterId: null, library.Id, ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(MutationTask(queuedKind, manga.Id, manga.Id), ct)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_DeleteMangaTaskAllowed_WhenActiveMarkerCoversItsManga()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, _) = await SeedMangaWithChapterAsync(ct);

        // The marker is the deletion state a DeleteMangaTask resumes through: a retry must not be
        // refused by the very marker it recovers from.
        await SeedMarkerAsync(mangaId: manga.Id, chapterId: null, library.Id, ct);

        await _service.EnsureCanEnqueueAsync(Delete(manga.Id), ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_DeleteMangaTask_StillRefusedByAnotherLockingTaskOnItsManga()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, _) = await SeedMangaWithChapterAsync(ct);

        // The marker exemption covers the marker rule only: the mutation lock still refuses the
        // deletion while another locking task owns the same manga.
        await SeedTaskAsync(Rename(manga.Id), PersistedTaskStatus.Pending, ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(Delete(manga.Id), ct)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_ChapterUpscaleBlocked_ByMarkerSnapshot_AfterChapterRowGone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);

        // A marker whose columns reference neither the chapter nor the manga, but whose snapshot
        // lists the chapter: once the chapter row is gone the column checks see nothing, so the
        // serialized snapshot is the only coverage signal left.
        string snapshot = JsonSerializer.Serialize(
            new List<DeletionMarkerChapterSnapshot>
            {
                new(chapter.Id, chapter.RelativePath, chapter.FileName, IsUpscaled: false),
            }
        );
        await SeedMarkerAsync(mangaId: null, chapterId: null, library.Id, ct, snapshot);

        // The deletion removed the chapter row (marker-recovery mode): the enqueue must still be
        // refused because the marker snapshot covers the chapter.
        _dbContext.Chapters.Remove(chapter);
        await _dbContext.SaveChangesAsync(ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanEnqueue_ChapterUpscaleAllowed_MarkerSnapshotCoversDifferentChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);
        Chapter other = await SeedChapterAsync(manga, "ch2.zip", ct);

        // The snapshot covers a different chapter, so it says nothing about this enqueue.
        string snapshot = JsonSerializer.Serialize(
            new List<DeletionMarkerChapterSnapshot>
            {
                new(other.Id, other.RelativePath, other.FileName, IsUpscaled: false),
            }
        );
        await SeedMarkerAsync(mangaId: null, chapterId: null, library.Id, ct, snapshot);

        await _service.EnsureCanEnqueueAsync(Upscale(chapter.Id), ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanExecute_ExcludesSelfByAmbientExecutionContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, _) = await SeedMangaWithChapterAsync(ct);

        PersistedTask self = await SeedTaskAsync(
            Rename(manga.Id),
            PersistedTaskStatus.Processing,
            ct
        );

        // Outside a processing context the running task conflicts with itself.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanExecuteMangaMutationAsync([manga.Id], null, ct)
        );

        // Inside the task's own execution flow it never locks itself out (a retry re-checks its
        // own resources).
        using (TaskExecutionContext.Begin(self.Id))
        {
            await _service.EnsureCanExecuteMangaMutationAsync([manga.Id], null, ct);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanExecute_ExcludesExplicitTaskId()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, _) = await SeedMangaWithChapterAsync(ct);

        PersistedTask self = await SeedTaskAsync(
            Rename(manga.Id),
            PersistedTaskStatus.Processing,
            ct
        );

        await _service.EnsureCanExecuteMangaMutationAsync(
            [manga.Id],
            excludeTaskId: self.Id,
            cancellationToken: ct
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureCanExecute_RetryableFailedLocks_BudgetExhaustedDoesNot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (_, Manga manga, _) = await SeedMangaWithChapterAsync(ct);

        // RenameMangaTask.RetryFor is 2: one failure keeps the lock, two release it.
        PersistedTask failed = await SeedTaskAsync(
            Rename(manga.Id),
            PersistedTaskStatus.Failed,
            ct,
            retryCount: 1
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.EnsureCanExecuteMangaMutationAsync([manga.Id], null, ct)
        );

        failed.RetryCount = 2;
        await _dbContext.SaveChangesAsync(ct);
        await _service.EnsureCanExecuteMangaMutationAsync([manga.Id], null, ct);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HasActiveDeletionForManga_MatchesMangaAndChapterMarkers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedMangaWithChapterAsync(ct);
        Manga other = await SeedMangaAsync(library, "Other", ct);

        Assert.False(await _service.HasActiveDeletionForMangaAsync(manga.Id, ct));

        // The deletion service sets MangaId on chapter-scoped markers too, so a chapter marker
        // counts for its manga.
        await SeedMarkerAsync(mangaId: manga.Id, chapterId: chapter.Id, library.Id, ct);
        Assert.True(await _service.HasActiveDeletionForMangaAsync(manga.Id, ct));
        Assert.False(await _service.HasActiveDeletionForMangaAsync(other.Id, ct));

        await SeedMarkerAsync(mangaId: other.Id, chapterId: null, library.Id, ct);
        Assert.True(await _service.HasActiveDeletionForMangaAsync(other.Id, ct));

        // A non-positive id never matches.
        Assert.False(await _service.HasActiveDeletionForMangaAsync(0, ct));
    }

    private static BaseTask Rename(int mangaId) =>
        new RenameMangaTask(mangaId, "New Title", false, "op-" + mangaId);

    private static BaseTask Delete(int mangaId) =>
        new DeleteMangaTask(mangaId, deleteOriginalFiles: true, deleteUpscaledFiles: true);

    private static BaseTask Merge(int intoMangaId, params int[] mergeIds) =>
        new MergeMangaTask(
            new Manga { Id = intoMangaId },
            [.. mergeIds.Select(id => new Manga { Id = id })]
        );

    private static BaseTask Upscale(int chapterId) =>
        new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = 1 };

    private static BaseTask MutationTask(string kind, int mangaId, int secondMangaId) =>
        kind switch
        {
            "rename" => Rename(mangaId),
            "delete" => Delete(mangaId),
            "merge" => Merge(mangaId, secondMangaId),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

    private async Task<(Library, Manga, Chapter)> SeedMangaWithChapterAsync(CancellationToken ct)
    {
        Library library = await SeedLibraryAsync(ct);
        Manga manga = await SeedMangaAsync(library, "Test Manga", ct);
        Chapter chapter = await SeedChapterAsync(manga, "ch1.zip", ct);
        return (library, manga, chapter);
    }

    private async Task<Library> SeedLibraryAsync(CancellationToken ct)
    {
        var library = new Library
        {
            Name = "Test Lib",
            NotUpscaledLibraryPath = Path.GetTempPath(),
        };
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(ct);
        return library;
    }

    private async Task<Manga> SeedMangaAsync(Library library, string title, CancellationToken ct)
    {
        var manga = new Manga
        {
            PrimaryTitle = title,
            LibraryId = library.Id,
            Library = library,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);
        return manga;
    }

    private async Task<Chapter> SeedChapterAsync(Manga manga, string fileName, CancellationToken ct)
    {
        var chapter = new Chapter
        {
            FileName = fileName,
            RelativePath = fileName,
            MangaId = manga.Id,
            Manga = manga,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);
        return chapter;
    }

    private async Task<PersistedTask> SeedTaskAsync(
        BaseTask data,
        PersistedTaskStatus status,
        CancellationToken ct,
        int retryCount = 0
    )
    {
        var task = new PersistedTask
        {
            Data = data,
            Status = status,
            RetryCount = retryCount,
            Order = ++_order,
        };
        _dbContext.PersistedTasks.Add(task);
        await _dbContext.SaveChangesAsync(ct);
        return task;
    }

    private async Task SeedMarkerAsync(
        int? mangaId,
        int? chapterId,
        int libraryId,
        CancellationToken ct,
        string? relativePathsJson = null
    )
    {
        _dbContext.DeletionMarkers.Add(
            new DeletionMarker
            {
                MangaId = mangaId,
                ChapterId = chapterId,
                LibraryId = libraryId,
                RelativePathsJson = relativePathsJson,
                CreatedAt = DateTime.UtcNow,
            }
        );
        await _dbContext.SaveChangesAsync(ct);
    }
}
