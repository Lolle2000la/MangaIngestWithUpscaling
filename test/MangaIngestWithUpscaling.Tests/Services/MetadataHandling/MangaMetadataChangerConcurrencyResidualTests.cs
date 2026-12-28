using System.Data.Common;
using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

/// <summary>
///     Pins the residual service-layer concurrency hardening: fresh short-lived contexts, no
///     SaveChanges on the scoped context, guarded writes, under-held-gate validation and clean
///     caller-tracked state.
/// </summary>
public class MangaMetadataChangerConcurrencyResidualTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("metadata-concurrency-")
        .FullName;

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WithUnrelatedPendingEdit_DoesNotFlushItAndLeavesTitleGraphClean()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: false,
            ct
        );
        Library unrelatedLibrary = CreateLibrary("unrelated");
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(unrelatedLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string oldPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            "Old Title",
            chapter.FileName
        );
        CreateCbz(oldPath, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedUnrelated = await db.Libraries.FirstAsync(
            l => l.Id == unrelatedLibrary.Id,
            ct
        );
        trackedUnrelated.Name = "Pending Name";
        Assert.True(db.ChangeTracker.HasChanges());
        IMetadataHandlingService metadata = CreateMetadata();
        var changer = CreateChanger(db, metadata);

        RenameResult result = await changer
            .ChangeMangaTitle(trackedManga, "New Title", addOldToAlternative: true, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal("New Title", trackedManga.PrimaryTitle);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        Assert.Equal(
            ChapterArchivePath.Relative("New Title", chapter.FileName),
            trackedChapter.RelativePath
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);

        // The unrelated pending edit is neither flushed nor lost by the rename.
        Assert.Equal("Pending Name", trackedUnrelated.Name);
        Assert.Equal(EntityState.Modified, db.Entry(trackedUnrelated).State);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Library storedUnrelated = await verify
                .Libraries.AsNoTracking()
                .SingleAsync(l => l.Id == unrelatedLibrary.Id, ct);
            Assert.Equal("Unrelated", storedUnrelated.Name);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenSaveFails_DoesNotFlushUnrelatedEditAndRollsBackTitleGraph()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: false,
            ct
        );
        Library unrelatedLibrary = CreateLibrary("unrelated");
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(unrelatedLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string oldPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            "Old Title",
            chapter.FileName
        );
        CreateCbz(oldPath, "Old Title");

        var saveInterceptor = new ThrowingSaveChangesInterceptor(
            new InvalidOperationException("injected save failure")
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            saveInterceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Library trackedUnrelated = await db.Libraries.FirstAsync(
            l => l.Id == unrelatedLibrary.Id,
            ct
        );
        trackedUnrelated.Name = "Pending Name";
        var changer = CreateChanger(db, CreateMetadata());

        RenameResult result = await changer
            .ChangeMangaTitle(trackedManga, "New Title", addOldToAlternative: true, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Cancelled, result);
        Assert.True(saveInterceptor.Triggered);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        Assert.Equal(Path.Combine("Old Title", chapter.FileName), trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.True(File.Exists(oldPath));

        var modified = db
            .ChangeTracker.Entries()
            .Where(entry => entry.State == EntityState.Modified)
            .Select(entry => entry.Entity)
            .ToList();
        Assert.Single(modified);
        Assert.Same(trackedUnrelated, modified[0]);

        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga stored = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal("Old Title", stored.PrimaryTitle);
            Library storedUnrelated = await verify
                .Libraries.AsNoTracking()
                .SingleAsync(l => l.Id == unrelatedLibrary.Id, ct);
            Assert.Equal("Unrelated", storedUnrelated.Name);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenRowSaveFails_LeavesCallerGraphCleanAndRestoresFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Test Title",
            isUpscaled: false,
            ct
        );
        string oldRelative = Path.Combine("Test Title", chapter.FileName);
        string oldPath = Path.Combine(library.NotUpscaledLibraryPath!, oldRelative);
        CreateCbz(oldPath, "Old Title");
        string newRelative = ChapterArchivePath.Relative("Test Title", "renamed.cbz");
        string newPath = Path.Combine(library.NotUpscaledLibraryPath!, newRelative);

        var interceptor = new FailingChapterUpdateInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        var changer = CreateChanger(db, fileSystem: new GenericFileSystem());

        ChapterRenameResult result = await changer
            .RenameChapterFileAsync(trackedChapter, "renamed.cbz", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.False(result.Succeeded);
        Assert.Equal(1, interceptor.TriggerCount);
        Assert.True(result.RolledBack);
        Assert.False(result.RollbackFailed);
        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(newPath));
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(
            db.ChangeTracker.HasChanges(),
            string.Join(
                ", ",
                db.ChangeTracker.Entries()
                    .Where(e => e.State != EntityState.Unchanged)
                    .Select(e => $"{e.Metadata.ClrType.Name}:{e.State}")
            )
        );
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("old.cbz", stored.FileName);
            Assert.Equal(oldRelative, stored.RelativePath);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WhenPersistedRowChangesBeforeSave_RefusesAndRollsBackFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Test Title",
            isUpscaled: false,
            ct
        );
        string oldRelative = Path.Combine("Test Title", chapter.FileName);
        string oldPath = Path.Combine(library.NotUpscaledLibraryPath!, oldRelative);
        CreateCbz(oldPath, "Old Title");
        string newRelative = ChapterArchivePath.Relative("Test Title", "renamed.cbz");
        string newPath = Path.Combine(library.NotUpscaledLibraryPath!, newRelative);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        bool changed = false;
        var fileSystem = new HookedFileSystem(
            (_, destination) =>
            {
                if (changed || !PathsEqual(destination, newPath))
                {
                    return;
                }

                changed = true;
                using ApplicationDbContext external = new ApplicationDbContext(
                    _database.CreateOptions()
                );
                Chapter stored = external.Chapters.Single(c => c.Id == chapter.Id);
                stored.FileName = "external.cbz";
                stored.RelativePath = Path.Combine("Test Title", "external.cbz");
                external.SaveChanges();
            }
        );
        var changer = CreateChanger(db, fileSystem: fileSystem);

        ChapterRenameResult result = await changer
            .RenameChapterFileAsync(trackedChapter, "renamed.cbz", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(changed);
        Assert.False(result.Succeeded);
        Assert.True(result.RolledBack);
        Assert.False(result.RollbackFailed);
        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(newPath));
        Assert.Equal("old.cbz", trackedChapter.FileName);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(
            db.ChangeTracker.HasChanges(),
            string.Join(
                ", ",
                db.ChangeTracker.Entries()
                    .Where(e => e.State != EntityState.Unchanged)
                    .Select(e => $"{e.Metadata.ClrType.Name}:{e.State}")
            )
        );
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("external.cbz", stored.FileName);
            Assert.Equal(Path.Combine("Test Title", "external.cbz"), stored.RelativePath);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_KeepsAutoDetectChangesEnabledDuringNavigationLoad()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Test Title",
            isUpscaled: false,
            ct
        );
        string oldRelative = Path.Combine("Test Title", chapter.FileName);
        await WriteFileAsync(
            Path.Combine(library.NotUpscaledLibraryPath!, oldRelative),
            "original bytes",
            ct
        );

        var interceptor = new AutoDetectFlagInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        Chapter trackedChapter = await db.Chapters.FirstAsync(c => c.Id == chapter.Id, ct);
        Assert.Null(trackedChapter.Manga);
        interceptor.Reset();
        var changer = CreateChanger(db, fileSystem: new GenericFileSystem());

        ChapterRenameResult result = await changer
            .RenameChapterFileAsync(trackedChapter, "renamed.cbz", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(result.Succeeded, result.Reason);
        Assert.True(interceptor.QueryCount >= 1);
        Assert.DoesNotContain(false, interceptor.AutoDetectFlags);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WithUnrelatedPendingEdit_DoesNotFlushIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        Library unrelatedLibrary = CreateLibrary("unrelated");
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(unrelatedLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldUpscaled, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedUnrelated = await db.Libraries.FirstAsync(
            l => l.Id == unrelatedLibrary.Id,
            ct
        );
        trackedUnrelated.Name = "Pending Name";
        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", oldUpscaled)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        Assert.Equal(expectedRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.ModifiedAt).IsModified);
        Assert.Equal("Pending Name", trackedUnrelated.Name);
        Assert.Equal(EntityState.Modified, db.Entry(trackedUnrelated).State);
        var modifiedEntries = db
            .ChangeTracker.Entries()
            .Where(entry => entry.State == EntityState.Modified)
            .Select(entry => entry.Entity)
            .ToList();
        Assert.Single(modifiedEntries);
        Assert.Same(trackedUnrelated, modifiedEntries[0]);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(expectedRelative, stored.RelativePath);
            Library storedUnrelated = await verify
                .Libraries.AsNoTracking()
                .SingleAsync(l => l.Id == unrelatedLibrary.Id, ct);
            Assert.Equal("Unrelated", storedUnrelated.Name);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WithPendingSameEntityEdit_PreservesItAndCleansOnlyPersistedPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldUpscaled, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        DateTime pendingCreatedAt = new(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        trackedChapter.CreatedAt = pendingCreatedAt;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", oldUpscaled)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        Assert.Equal(expectedRelative, trackedChapter.RelativePath);
        Assert.Equal(pendingCreatedAt, trackedChapter.CreatedAt);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        Assert.True(db.Entry(trackedChapter).Property(c => c.CreatedAt).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.ModifiedAt).IsModified);

        Assert.Equal(1, await db.SaveChangesAsync(ct));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(expectedRelative, stored.RelativePath);
            Assert.Equal(pendingCreatedAt, stored.CreatedAt);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenPersistedRowChangesBeforeSave_RefusesAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldUpscaled, "Old Title");
        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(library.UpscaledLibraryPath!, expectedRelative);

        bool externallyChanged = false;
        var metadata = new HookableMetadataHandling(CreateMetadata(), () =>
        {
            if (externallyChanged)
            {
                return;
            }

            externallyChanged = true;
            using ApplicationDbContext external = new ApplicationDbContext(
                _database.CreateOptions()
            );
            Chapter stored = external.Chapters.Single(c => c.Id == chapter.Id);
            stored.FileName = "external.cbz";
            stored.RelativePath = Path.Combine("Old Title", "external.cbz");
            external.SaveChanges();
        });

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var changer = CreateChanger(db, metadata, taskQueue: taskQueue);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            changer
                .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", oldUpscaled)
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.True(externallyChanged);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(oldUpscaled));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            List<PersistedTask> pendingRecovery = await verify
                .PersistedTasks.AsNoTracking()
                .Where(t =>
                    t.TaskType == nameof(LibraryIntegrityCheckTask)
                    && t.Status == PersistedTaskStatus.Pending
                )
                .ToListAsync(ct);
            Assert.Single(pendingRecovery, t =>
                t.Data is LibraryIntegrityCheckTask task && task.LibraryId == library.Id
            );
            Chapter stored = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal("external.cbz", stored.FileName);
            Assert.Equal(Path.Combine("Old Title", "external.cbz"), stored.RelativePath);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenLibraryRootsChangeWhileWaitingForGate_RefusesWithoutMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldUpscaled, "Old Title");
        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(library.UpscaledLibraryPath!, expectedRelative);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        OriginalArchiveIndex snapshot = await OriginalArchiveIndex.LoadForLibraryAsync(
            db,
            trackedChapter.Manga!.Library!,
            ct
        );
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var changer = CreateChanger(db, CreateMetadata(), taskQueue: taskQueue);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task applyTask = changer.ApplyMangaTitleToUpscaledAsync(
            trackedChapter,
            "New Title",
            oldUpscaled,
            snapshot
        );
        try
        {
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath!, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            await using ApplicationDbContext external = new ApplicationDbContext(
                _database.CreateOptions()
            );
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            storedLibrary.UpscaledLibraryPath = Path.Combine(_tempRoot, "changed-upscaled");
            await external.SaveChangesAsync(ct);
        }
        finally
        {
            held.Dispose();
        }

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                applyTask.WaitAsync(TimeSpan.FromSeconds(30), ct)
        );
        Assert.Contains(
            "current library roots changed",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenSourceLibraryRootsChangeWhileWaitingForGate_RefusesWithoutMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library sourceLibrary = CreateLibrary("source");
        Library currentLibrary = CreateLibrary("current");
        var manga = new Manga
        {
            PrimaryTitle = "Series Title",
            Library = currentLibrary,
            Chapters = [],
            OtherTitles = [],
        };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "old.cbz",
            RelativePath = ChapterArchivePath.Relative("Series Title", "old.cbz"),
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(sourceLibrary, currentLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string oldSourceRelative = Path.Combine("Old Title", chapter.FileName);
        string oldSourceUpscaled = Path.Combine(
            sourceLibrary.UpscaledLibraryPath!,
            oldSourceRelative
        );
        CreateCbz(oldSourceUpscaled, "Old Title");
        string expectedTarget = Path.Combine(
            currentLibrary.UpscaledLibraryPath!,
            ChapterArchivePath.Relative("Series Title", chapter.FileName)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        OriginalArchiveIndex snapshot = await OriginalArchiveIndex.LoadForLibraryAsync(
            db,
            trackedChapter.Manga!.Library!,
            ct
        );
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var changer = CreateChanger(db, CreateMetadata(), taskQueue: taskQueue);
        string?[] roots =
        [
            currentLibrary.NotUpscaledLibraryPath,
            currentLibrary.UpscaledLibraryPath,
            sourceLibrary.UpscaledLibraryPath,
        ];

        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task applyTask = changer.ApplyMangaTitleToUpscaledAsync(
            trackedChapter,
            "Series Title",
            oldSourceUpscaled,
            snapshot
        );
        try
        {
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(
                    currentLibrary.NotUpscaledLibraryPath!,
                    expectedReferences: 2,
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            await using ApplicationDbContext external = new ApplicationDbContext(
                _database.CreateOptions()
            );
            Library storedSource = await external.Libraries.SingleAsync(
                l => l.Id == sourceLibrary.Id,
                ct
            );
            storedSource.UpscaledLibraryPath = Path.Combine(_tempRoot, "changed-source-upscaled");
            await external.SaveChangesAsync(ct);
        }
        finally
        {
            held.Dispose();
        }

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                applyTask.WaitAsync(TimeSpan.FromSeconds(30), ct)
        );
        Assert.Contains(
            "source library roots changed",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.True(File.Exists(oldSourceUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Equal(
            ChapterArchivePath.Relative("Series Title", chapter.FileName),
            trackedChapter.RelativePath
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        Assert.False(LibraryArchiveMutationGate.IsTracked(currentLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(sourceLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_PreflightRetriesStaleIndexLoadAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldUpscaled, "Old Title");
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("RelativePath", StringComparison.OrdinalIgnoreCase)
                && !command.CommandText.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase)
        )
        {
            Enabled = false,
        };
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        var changer = CreateChanger(db, CreateMetadata());
        interceptor.Enabled = true;

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", oldUpscaled)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(interceptor.TriggerCount >= 1);
        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        Assert.Equal(expectedRelative, trackedChapter.RelativePath);
        Assert.True(File.Exists(Path.Combine(library.UpscaledLibraryPath!, expectedRelative)));
        Assert.False(File.Exists(oldUpscaled));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_PreflightFailsClosedWhenIndexKeepsGoingStale()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldUpscaled, "Old Title");
        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(library.UpscaledLibraryPath!, expectedRelative);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        var interceptor = new EveryMatchVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("RelativePath", StringComparison.OrdinalIgnoreCase)
                && !command.CommandText.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase)
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        var changer = CreateChanger(db, CreateMetadata());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            changer
                .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", oldUpscaled)
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.True(interceptor.TriggerCount >= 2);
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_PreservesPendingSameEntityEditsAndMapsCommittedAltTitlesWithoutKeyCollision()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: false,
            ct
        );
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            // Seed the old title as an alternative row so the caller can hold a pending Deleted
            // entry for exactly the key the title transaction keeps committed.
            seed.MangaAlternativeTitles.Add(
                new MangaAlternativeTitle { Title = "Old Title", MangaId = manga.Id }
            );
            await seed.SaveChangesAsync(ct);
        }

        DateTime committedCreatedAt;
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            committedCreatedAt = await verify
                .MangaAlternativeTitles.AsNoTracking()
                .Where(t => t.MangaId == manga.Id && t.Title == "Old Title")
                .Select(t => t.CreatedAt)
                .SingleAsync(ct);
        }

        string oldPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            "Old Title",
            chapter.FileName
        );
        CreateCbz(oldPath, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == manga.Id, ct);
        trackedManga.MergeChapterParts = true;
        MangaAlternativeTitle deletedAlt = trackedManga.OtherTitles.Single(t =>
            t.Title == "Old Title"
        );
        trackedManga.OtherTitles.Remove(deletedAlt);
        var pendingDraft = new MangaAlternativeTitle
        {
            Title = "Draft Alt",
            MangaId = trackedManga.Id,
            Manga = trackedManga,
            CreatedAt = new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc),
        };
        trackedManga.OtherTitles.Add(pendingDraft);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Deleted, db.Entry(deletedAlt).State);
        Assert.Equal(EntityState.Added, db.Entry(pendingDraft).State);
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);

        var changer = CreateChanger(db, CreateMetadata());

        RenameResult result = await changer
            .ChangeMangaTitle(trackedManga, "New Title", addOldToAlternative: true, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal("New Title", trackedManga.PrimaryTitle);
        Assert.True(trackedManga.MergeChapterParts);
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.True(db.Entry(trackedManga).Property(m => m.MergeChapterParts).IsModified);
        Assert.False(db.Entry(trackedManga).Property(m => m.PrimaryTitle).IsModified);

        Chapter trackedChapter = trackedManga.Chapters.Single();
        Assert.Equal(
            ChapterArchivePath.Relative("New Title", chapter.FileName),
            trackedChapter.RelativePath
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);

        Assert.Contains(pendingDraft, trackedManga.OtherTitles);
        Assert.Equal(EntityState.Added, db.Entry(pendingDraft).State);
        Assert.DoesNotContain(deletedAlt, trackedManga.OtherTitles);
        Assert.Equal(EntityState.Detached, db.Entry(deletedAlt).State);
        MangaAlternativeTitle committedOldTitle = trackedManga.OtherTitles.Single(t =>
            t.Title == "Old Title"
        );
        Assert.NotSame(deletedAlt, committedOldTitle);
        Assert.Equal(EntityState.Unchanged, db.Entry(committedOldTitle).State);
        Assert.Equal(committedCreatedAt, committedOldTitle.CreatedAt);

        // The isolated rename transaction did not flush the caller's pending manga edits or draft
        // alternative title.
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga stored = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal("New Title", stored.PrimaryTitle);
            Assert.Null(stored.MergeChapterParts);
            List<string> storedTitles = await verify
                .MangaAlternativeTitles.AsNoTracking()
                .Where(t => t.MangaId == manga.Id)
                .Select(t => t.Title)
                .ToListAsync(ct);
            Assert.Equal(["Old Title"], storedTitles);
        }

        // A later SaveChanges on the caller context persists both pending edits without any key
        // collision on the committed alternative title row.
        int saved = await db.SaveChangesAsync(ct);
        Assert.Equal(2, saved);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga stored = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal("New Title", stored.PrimaryTitle);
            Assert.True(stored.MergeChapterParts);
            List<string> storedTitles = await verify
                .MangaAlternativeTitles.AsNoTracking()
                .Where(t => t.MangaId == manga.Id)
                .OrderBy(t => t.Title)
                .Select(t => t.Title)
                .ToListAsync(ct);
            Assert.Equal(["Draft Alt", "Old Title"], storedTitles);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenSaveFails_PreservesPendingSameEntityEditsAndRestoresOperationFields()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: false,
            ct
        );
        string oldPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            "Old Title",
            chapter.FileName
        );
        CreateCbz(oldPath, "Old Title");

        var saveInterceptor = new ThrowingSaveChangesInterceptor(
            new InvalidOperationException("injected save failure")
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            saveInterceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == manga.Id, ct);
        trackedManga.MergeChapterParts = true;
        var pendingDraft = new MangaAlternativeTitle
        {
            Title = "Draft Alt",
            MangaId = trackedManga.Id,
            Manga = trackedManga,
        };
        trackedManga.OtherTitles.Add(pendingDraft);
        db.ChangeTracker.DetectChanges();
        var changer = CreateChanger(db, CreateMetadata());

        RenameResult result = await changer
            .ChangeMangaTitle(trackedManga, "New Title", addOldToAlternative: true, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Cancelled, result);
        Assert.True(saveInterceptor.Triggered);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.True(trackedManga.MergeChapterParts);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        Assert.Equal(Path.Combine("Old Title", chapter.FileName), trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.Contains(pendingDraft, trackedManga.OtherTitles);
        Assert.Equal(EntityState.Added, db.Entry(pendingDraft).State);

        // Only the caller's own pending edit stays modified; no operation field lingers dirty.
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        List<string> modifiedProperties = db.Entry(trackedManga)
            .Properties.Where(property => property.IsModified)
            .Select(property => property.Metadata.Name)
            .ToList();
        Assert.Equal(["MergeChapterParts"], modifiedProperties);
        var modifiedEntries = db
            .ChangeTracker.Entries()
            .Where(entry => entry.State == EntityState.Modified)
            .Select(entry => entry.Entity)
            .ToList();
        Assert.Single(modifiedEntries);
        Assert.Same(trackedManga, modifiedEntries[0]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeChapterTitle_WhenChapterMangaIdChanges_RefreshesNewMangaWithoutTouchingOldManga()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library oldLibrary, Manga oldManga, Chapter oldChapter) = await SeedAsync(
            "Old Series",
            isUpscaled: false,
            ct
        );
        Library newLibrary = CreateLibrary("new-library");
        var newManga = new Manga
        {
            PrimaryTitle = "New Series",
            Library = newLibrary,
            Chapters = [],
            OtherTitles = [],
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(newLibrary);
            seed.MangaSeries.Add(newManga);
            await seed.SaveChangesAsync(ct);
        }

        string oldPath = Path.Combine(
            oldLibrary.NotUpscaledLibraryPath!,
            "Old Series",
            oldChapter.FileName
        );
        CreateCbz(oldPath, "Old Series");
        string newRelative = Path.Combine("New Series", oldChapter.FileName);
        string newPath = Path.Combine(newLibrary.NotUpscaledLibraryPath!, newRelative);
        CreateCbz(newPath, "New Series");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Library trackedNewLibrary = await db.Libraries.FirstAsync(l => l.Id == newLibrary.Id, ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m!.Library)
            .FirstAsync(c => c.Id == oldChapter.Id, ct);
        Manga trackedOldManga = trackedChapter.Manga!;
        Assert.Equal(oldManga.Id, trackedOldManga.Id);
        Assert.Equal("Old Series", trackedOldManga.PrimaryTitle);

        // The chapter row moves to another manga before ChangeChapterTitle runs.
        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Chapter stored = await external.Chapters.SingleAsync(c => c.Id == oldChapter.Id, ct);
            stored.MangaId = newManga.Id;
            stored.RelativePath = newRelative;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ChangeChapterTitle(trackedChapter, "Changed Chapter", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(newManga.Id, trackedChapter.MangaId);
        Assert.NotNull(trackedChapter.Manga);
        Assert.Equal(newManga.Id, trackedChapter.Manga!.Id);
        Assert.Equal("New Series", trackedChapter.Manga.PrimaryTitle);
        Assert.Same(trackedNewLibrary, trackedChapter.Manga.Library);
        Assert.Equal(newLibrary.Id, trackedChapter.Manga.Library.Id);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedNewLibrary).State);
        Assert.Equal(newRelative, trackedChapter.RelativePath);

        Assert.Equal(oldManga.Id, trackedOldManga.Id);
        Assert.Equal("Old Series", trackedOldManga.PrimaryTitle);
        Assert.Equal(oldLibrary.Id, trackedOldManga.LibraryId);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedOldManga).State);
        Assert.False(db.Entry(trackedOldManga).Property(m => m.PrimaryTitle).IsModified);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(
            db.ChangeTracker.HasChanges(),
            string.Join(
                ", ",
                db.ChangeTracker.Entries()
                    .Where(entry => entry.State != EntityState.Unchanged)
                    .Select(entry =>
                        $"{entry.Metadata.ClrType.Name}:{entry.State}:{string.Join("|", entry.Properties.Where(p => p.IsModified).Select(p => $"{p.Metadata.Name}={p.CurrentValue}"))}"
                    )
            )
        );

        ExtractedMetadata newMetadata = await CreateMetadata()
            .GetSeriesAndTitleFromComicInfoAsync(newPath);
        Assert.Equal("Changed Chapter", newMetadata.ChapterTitle);
        ExtractedMetadata oldMetadata = await CreateMetadata()
            .GetSeriesAndTitleFromComicInfoAsync(oldPath);
        Assert.NotEqual("Changed Chapter", oldMetadata.ChapterTitle);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeChapterTitle_WhenTrackedTargetMangaLacksLibrary_RefreshesTargetAndWritesMetadata()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library oldLibrary, Manga oldManga, Chapter oldChapter) = await SeedAsync(
            "Old Series",
            isUpscaled: false,
            ct
        );
        Library newLibrary = CreateLibrary("new-library");
        var newManga = new Manga
        {
            PrimaryTitle = "New Series",
            Library = newLibrary,
            Chapters = [],
            OtherTitles = [],
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(newLibrary);
            seed.MangaSeries.Add(newManga);
            await seed.SaveChangesAsync(ct);
        }

        string oldPath = Path.Combine(
            oldLibrary.NotUpscaledLibraryPath!,
            "Old Series",
            oldChapter.FileName
        );
        CreateCbz(oldPath, "Old Series");
        string newRelative = Path.Combine("New Series", oldChapter.FileName);
        string newPath = Path.Combine(newLibrary.NotUpscaledLibraryPath!, newRelative);
        CreateCbz(newPath, "New Series");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m!.Library)
            .FirstAsync(c => c.Id == oldChapter.Id, ct);
        Manga trackedOldManga = trackedChapter.Manga!;
        Assert.Equal(oldManga.Id, trackedOldManga.Id);
        // The target manga is already tracked by the caller context, but without its Library
        // navigation loaded and without that Library itself being tracked.
        Manga trackedNewManga = await db.MangaSeries.FirstAsync(m => m.Id == newManga.Id, ct);
        Assert.Null(trackedNewManga.Library);
        Assert.False(db.Entry(trackedNewManga).Reference(m => m.Library).IsLoaded);
        Assert.DoesNotContain(db.Libraries.Local, library => library.Id == newLibrary.Id);

        // The chapter row moves to the target manga before ChangeChapterTitle runs.
        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Chapter stored = await external.Chapters.SingleAsync(c => c.Id == oldChapter.Id, ct);
            stored.MangaId = newManga.Id;
            stored.RelativePath = newRelative;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ChangeChapterTitle(trackedChapter, "Changed Chapter", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(newManga.Id, trackedChapter.MangaId);
        Assert.Same(trackedNewManga, trackedChapter.Manga);
        Assert.Equal("New Series", trackedNewManga.PrimaryTitle);
        Assert.NotNull(trackedNewManga.Library);
        Assert.Equal(newLibrary.Id, trackedNewManga.Library.Id);
        Assert.Equal("new-library", trackedNewManga.Library.Name);
        Assert.Same(
            trackedNewManga.Library,
            db.Libraries.Local.Single(library => library.Id == newLibrary.Id)
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedNewManga.Library).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedNewManga).State);
        Assert.Equal(newRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);

        Assert.Equal("Old Series", trackedOldManga.PrimaryTitle);
        Assert.Equal(oldLibrary.Id, trackedOldManga.LibraryId);
        Assert.NotNull(trackedOldManga.Library);
        Assert.Equal(oldLibrary.Id, trackedOldManga.Library.Id);
        Assert.Equal("library", trackedOldManga.Library.Name);
        Assert.Same(
            trackedOldManga.Library,
            db.Libraries.Local.Single(library => library.Id == oldLibrary.Id)
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedOldManga).State);
        Assert.False(db.Entry(trackedOldManga).Property(m => m.PrimaryTitle).IsModified);
        Assert.False(db.ChangeTracker.HasChanges());

        ExtractedMetadata newMetadata = await CreateMetadata()
            .GetSeriesAndTitleFromComicInfoAsync(newPath);
        Assert.Equal("Changed Chapter", newMetadata.ChapterTitle);
        ExtractedMetadata oldMetadata = await CreateMetadata()
            .GetSeriesAndTitleFromComicInfoAsync(oldPath);
        Assert.NotEqual("Changed Chapter", oldMetadata.ChapterTitle);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeChapterTitle_WithPendingChapterEditAndMidGateRowChange_PreservesPendingEditAndCleansRefreshedFields()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: false,
            ct
        );
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldPath = Path.Combine(library.NotUpscaledLibraryPath!, oldRelative);
        CreateCbz(oldPath, "Old Title");
        string movedRelative = Path.Combine("Old Title", "moved.cbz");
        string movedPath = Path.Combine(library.NotUpscaledLibraryPath!, movedRelative);

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        trackedChapter.UpscalerProfileId = 5;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        var changer = CreateChanger(db, CreateMetadata());
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task changeTask = changer.ChangeChapterTitle(trackedChapter, "New Chapter", ct);
        try
        {
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath!, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            await using ApplicationDbContext external = new ApplicationDbContext(
                _database.CreateOptions()
            );
            Chapter stored = await external.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            stored.FileName = "moved.cbz";
            stored.RelativePath = movedRelative;
            await external.SaveChangesAsync(ct);
            CreateCbz(movedPath, "Old Title");
        }
        finally
        {
            held.Dispose();
        }

        await changeTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal("moved.cbz", trackedChapter.FileName);
        Assert.Equal(movedRelative, trackedChapter.RelativePath);
        Assert.Equal(5, trackedChapter.UpscalerProfileId);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        Assert.True(db.Entry(trackedChapter).Property(c => c.UpscalerProfileId).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.FileName).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.IsUpscaled).IsModified);

        ExtractedMetadata movedMetadata = await CreateMetadata()
            .GetSeriesAndTitleFromComicInfoAsync(movedPath);
        Assert.Equal("New Chapter", movedMetadata.ChapterTitle);
        ExtractedMetadata oldMetadata = await CreateMetadata()
            .GetSeriesAndTitleFromComicInfoAsync(oldPath);
        Assert.NotEqual("New Chapter", oldMetadata.ChapterTitle);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WithPendingChapterEditAndMidGateRowChange_PreservesPendingEditAndCleansCommittedFieldsOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: false,
            ct
        );
        string oldPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            "Old Title",
            chapter.FileName
        );
        CreateCbz(oldPath, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        Chapter trackedChapter = trackedManga.Chapters.Single();
        trackedChapter.UpscalerProfileId = 7;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        var changer = CreateChanger(db, CreateMetadata());
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task<RenameResult> renameTask = changer.ChangeMangaTitle(
            trackedManga,
            "New Title",
            addOldToAlternative: true,
            ct
        );
        try
        {
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath!, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            await using ApplicationDbContext external = new ApplicationDbContext(
                _database.CreateOptions()
            );
            Chapter stored = await external.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            stored.FileName = "renamed.cbz";
            await external.SaveChangesAsync(ct);
        }
        finally
        {
            held.Dispose();
        }

        RenameResult result = await renameTask.WaitAsync(TimeSpan.FromSeconds(30), ct);

        // The pending chapter edit is validated against the fresh row under the gate: the rename
        // must refuse without overwriting the pending edit or moving files.
        Assert.Equal(RenameResult.Cancelled, result);
        Assert.Equal("renamed.cbz", trackedChapter.FileName);
        Assert.Equal("Old Title", trackedChapter.Manga!.PrimaryTitle);
        Assert.Equal(Path.Combine("Old Title", chapter.FileName), trackedChapter.RelativePath);
        Assert.Equal(7, trackedChapter.UpscalerProfileId);
        Assert.Equal(EntityState.Modified, db.Entry(trackedChapter).State);
        Assert.True(db.Entry(trackedChapter).Property(c => c.UpscalerProfileId).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.FileName).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.False(db.Entry(trackedChapter).Property(c => c.IsUpscaled).IsModified);
        Assert.True(File.Exists(oldPath));
        Assert.False(
            File.Exists(
                Path.Combine(
                    library.NotUpscaledLibraryPath!,
                    ChapterArchivePath.Relative("New Title", "renamed.cbz")
                )
            )
        );
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter storedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(Path.Combine("Old Title", chapter.FileName), storedChapter.RelativePath);
        Manga storedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal("Old Title", storedManga.PrimaryTitle);
    }

    [Theory]
    [InlineData("is-upscaled")]
    [InlineData("upscaler-profile")]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenChapterUpscaledStateChangesMidGate_RefusesBeforeMovingFile(
        string mutation
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string oldUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(oldUpscaled, "Old Title");
        int profileId;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "profile-for-gate",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 80,
            };
            seed.UpscalerProfiles.Add(profile);
            await seed.SaveChangesAsync(ct);
            profileId = profile.Id;
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        OriginalArchiveIndex snapshot = await OriginalArchiveIndex.LoadForLibraryAsync(
            db,
            trackedChapter.Manga!.Library!,
            ct
        );
        var changer = CreateChanger(db, CreateMetadata());
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task applyTask = changer.ApplyMangaTitleToUpscaledAsync(
            trackedChapter,
            "New Title",
            oldUpscaled,
            snapshot
        );
        try
        {
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(library.NotUpscaledLibraryPath!, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(30), ct);
            await using ApplicationDbContext external = new ApplicationDbContext(
                _database.CreateOptions()
            );
            Chapter stored = await external.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
            if (mutation == "is-upscaled")
            {
                stored.IsUpscaled = false;
            }
            else
            {
                stored.UpscalerProfileId = profileId;
            }

            await external.SaveChangesAsync(ct);
        }
        finally
        {
            held.Dispose();
        }

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                applyTask.WaitAsync(TimeSpan.FromSeconds(30), ct)
        );
        Assert.Contains(
            "upscaled state changed",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        string expectedTarget = Path.Combine(
            library.UpscaledLibraryPath!,
            ChapterArchivePath.Relative("New Title", chapter.FileName)
        );
        Assert.True(File.Exists(oldUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter storedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(oldRelative, storedChapter.RelativePath);
        if (mutation == "is-upscaled")
        {
            Assert.False(storedChapter.IsUpscaled);
        }
        else
        {
            Assert.Equal(profileId, storedChapter.UpscalerProfileId);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WithStaleCallerLibraryRoots_UsesFreshLibraryRootsAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string freshNotUpscaled = Path.Combine(_tempRoot, "fresh-not-upscaled");
        string freshUpscaled = Path.Combine(_tempRoot, "fresh-upscaled");
        Directory.CreateDirectory(freshNotUpscaled);
        Directory.CreateDirectory(freshUpscaled);
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(freshUpscaled, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library staleCallerLibrary = trackedChapter.Manga!.Library!;
        Assert.Equal(library.UpscaledLibraryPath, staleCallerLibrary.UpscaledLibraryPath);
        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNotUpscaled;
            storedLibrary.UpscaledLibraryPath = freshUpscaled;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(freshUpscaled, expectedRelative);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.False(File.Exists(Path.Combine(library.UpscaledLibraryPath!, expectedRelative)));
        Assert.Equal(expectedRelative, trackedChapter.RelativePath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.False(db.Entry(trackedChapter).Property(c => c.RelativePath).IsModified);
        Assert.Equal(freshUpscaled, staleCallerLibrary.UpscaledLibraryPath);
        Assert.Equal(EntityState.Unchanged, db.Entry(staleCallerLibrary).State);
        Assert.False(db.Entry(staleCallerLibrary).Property(l => l.UpscaledLibraryPath).IsModified);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter storedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(expectedRelative, storedChapter.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WithSuppliedSnapshotAndStaleCallerRoots_UsesFreshRootsAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string freshNotUpscaled = Path.Combine(_tempRoot, "supplied-fresh-not-upscaled");
        string freshUpscaled = Path.Combine(_tempRoot, "supplied-fresh-upscaled");
        Directory.CreateDirectory(freshNotUpscaled);
        Directory.CreateDirectory(freshUpscaled);
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(freshUpscaled, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library staleCallerLibrary = trackedChapter.Manga!.Library!;
        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNotUpscaled;
            storedLibrary.UpscaledLibraryPath = freshUpscaled;
            await external.SaveChangesAsync(ct);
        }

        OriginalArchiveIndex snapshot;
        await using (ApplicationDbContext snapshotContext = await _database.CreateContextAsync(ct))
        {
            Library freshLibrary = await snapshotContext
                .Libraries.AsNoTracking()
                .SingleAsync(l => l.Id == library.Id, ct);
            snapshot = await OriginalArchiveIndex.LoadForLibraryAsync(
                snapshotContext,
                freshLibrary,
                ct
            );
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled, snapshot)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(freshUpscaled, expectedRelative);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.False(File.Exists(Path.Combine(library.UpscaledLibraryPath!, expectedRelative)));
        Assert.Equal(expectedRelative, trackedChapter.RelativePath);
        Assert.Equal(freshUpscaled, staleCallerLibrary.UpscaledLibraryPath);
        Assert.Equal(freshNotUpscaled, staleCallerLibrary.NotUpscaledLibraryPath);
        Assert.Equal(EntityState.Unchanged, db.Entry(staleCallerLibrary).State);
        Assert.False(db.Entry(staleCallerLibrary).Property(l => l.UpscaledLibraryPath).IsModified);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("alias")]
    [InlineData("empty")]
    public async Task ApplyMangaTitleToUpscaled_WithSuppliedSnapshotAndAliasedOrEmptyCallerRoots_UsesFreshRoots(
        string callerRootState
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string freshNotUpscaled = Path.Combine(_tempRoot, $"caller-{callerRootState}-fresh-not");
        string freshUpscaled = Path.Combine(_tempRoot, $"caller-{callerRootState}-fresh-up");
        Directory.CreateDirectory(freshNotUpscaled);
        Directory.CreateDirectory(freshUpscaled);

        // Persist a stale aliased/empty caller root state first so the tracked caller sees it as
        // unchanged (not a pending edit), then move the stored row to valid fresh roots.
        await using (
            ApplicationDbContext stale = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await stale.Libraries.SingleAsync(l => l.Id == library.Id, ct);
            if (callerRootState == "alias")
            {
                storedLibrary.UpscaledLibraryPath = storedLibrary.NotUpscaledLibraryPath;
            }
            else
            {
                storedLibrary.UpscaledLibraryPath = string.Empty;
            }
            await stale.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library staleCallerLibrary = trackedChapter.Manga!.Library!;
        Assert.Equal(EntityState.Unchanged, db.Entry(staleCallerLibrary).State);

        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(freshUpscaled, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");

        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == library.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNotUpscaled;
            storedLibrary.UpscaledLibraryPath = freshUpscaled;
            await external.SaveChangesAsync(ct);
        }

        OriginalArchiveIndex snapshot;
        await using (ApplicationDbContext snapshotContext = await _database.CreateContextAsync(ct))
        {
            Library freshLibrary = await snapshotContext
                .Libraries.AsNoTracking()
                .SingleAsync(l => l.Id == library.Id, ct);
            snapshot = await OriginalArchiveIndex.LoadForLibraryAsync(
                snapshotContext,
                freshLibrary,
                ct
            );
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled, snapshot)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(freshUpscaled, expectedRelative);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.Equal(freshUpscaled, staleCallerLibrary.UpscaledLibraryPath);
        Assert.Equal(freshNotUpscaled, staleCallerLibrary.NotUpscaledLibraryPath);
        Assert.Equal(EntityState.Unchanged, db.Entry(staleCallerLibrary).State);
        Assert.False(db.Entry(staleCallerLibrary).Property(l => l.UpscaledLibraryPath).IsModified);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenMangaMovedToDifferentLibrary_LeavesOldTrackedLibraryUntouchedAndRebindsToResolvedLibrary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library oldLibrary, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        Library newLibrary = CreateLibrary("new-library");
        string sourceRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(newLibrary.UpscaledLibraryPath!, sourceRelative);
        CreateCbz(sourceUpscaled, "Old Title");

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedOldLibrary = trackedChapter.Manga!.Library!;
        string oldNotUpscaled = trackedOldLibrary.NotUpscaledLibraryPath!;
        string oldUpscaled = trackedOldLibrary.UpscaledLibraryPath!;
        Assert.Equal(oldLibrary.Id, trackedOldLibrary.Id);

        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            external.Libraries.Add(newLibrary);
            await external.SaveChangesAsync(ct);
            Manga storedManga = await external.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            storedManga.LibraryId = newLibrary.Id;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(newLibrary.UpscaledLibraryPath!, expectedRelative);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.Equal(oldNotUpscaled, trackedOldLibrary.NotUpscaledLibraryPath);
        Assert.Equal(oldUpscaled, trackedOldLibrary.UpscaledLibraryPath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedOldLibrary).State);
        Assert.False(db.Entry(trackedOldLibrary).Property(l => l.UpscaledLibraryPath).IsModified);
        Assert.Equal(newLibrary.Id, trackedChapter.Manga!.Library.Id);
        Assert.Equal(
            newLibrary.UpscaledLibraryPath,
            trackedChapter.Manga.Library.UpscaledLibraryPath
        );
        Assert.Equal(
            newLibrary.NotUpscaledLibraryPath,
            trackedChapter.Manga.Library.NotUpscaledLibraryPath
        );
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter.Manga).State);
        Assert.Equal(newLibrary.Id, trackedChapter.Manga.LibraryId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenResolvedLibraryAlreadyTrackedWithStaleRoots_SyncsRootsAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library oldLibrary, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string staleNot = Path.Combine(_tempRoot, $"tracked-stale-not-{Guid.NewGuid():N}");
        string staleUp = Path.Combine(_tempRoot, $"tracked-stale-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staleNot);
        Directory.CreateDirectory(staleUp);
        var newLibrary = new Library
        {
            Name = "tracked-resolved-library",
            NotUpscaledLibraryPath = staleNot,
            UpscaledLibraryPath = staleUp,
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(newLibrary);
            await seed.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedResolvedLibrary = await db.Libraries.FirstAsync(
            l => l.Id == newLibrary.Id,
            ct
        );
        Assert.Equal(oldLibrary.Id, trackedChapter.Manga!.LibraryId);
        Assert.Equal(staleUp, trackedResolvedLibrary.UpscaledLibraryPath);

        string freshNot = Path.Combine(_tempRoot, $"tracked-fresh-not-{Guid.NewGuid():N}");
        string freshUp = Path.Combine(_tempRoot, $"tracked-fresh-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(freshNot);
        Directory.CreateDirectory(freshUp);
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(freshUp, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");

        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == newLibrary.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNot;
            storedLibrary.UpscaledLibraryPath = freshUp;
            Manga storedManga = await external.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            storedManga.LibraryId = newLibrary.Id;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(freshUp, expectedRelative);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.Equal(freshNot, trackedResolvedLibrary.NotUpscaledLibraryPath);
        Assert.Equal(freshUp, trackedResolvedLibrary.UpscaledLibraryPath);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedResolvedLibrary).State);
        Assert.False(
            db.Entry(trackedResolvedLibrary).Property(l => l.UpscaledLibraryPath).IsModified
        );
        Manga trackedManga = trackedChapter.Manga!;
        Assert.Same(trackedResolvedLibrary, trackedManga.Library);
        Assert.Equal(newLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.Equal(expectedRelative, trackedChapter.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenResolvedLibraryHasPendingRootEdits_RefusesWithoutOverwritingOrMoving()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library oldLibrary, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string initialNot = Path.Combine(_tempRoot, $"pending-root-init-not-{Guid.NewGuid():N}");
        string initialUp = Path.Combine(_tempRoot, $"pending-root-init-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(initialNot);
        Directory.CreateDirectory(initialUp);
        var newLibrary = new Library
        {
            Name = "pending-root-library",
            NotUpscaledLibraryPath = initialNot,
            UpscaledLibraryPath = initialUp,
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(newLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string pendingNot = Path.Combine(_tempRoot, $"pending-root-edit-{Guid.NewGuid():N}");
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedResolvedLibrary = await db.Libraries.FirstAsync(
            l => l.Id == newLibrary.Id,
            ct
        );
        trackedResolvedLibrary.NotUpscaledLibraryPath = pendingNot;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedResolvedLibrary).State);
        Assert.True(
            db.Entry(trackedResolvedLibrary).Property(l => l.NotUpscaledLibraryPath).IsModified
        );

        string freshNot = Path.Combine(_tempRoot, $"pending-fresh-not-{Guid.NewGuid():N}");
        string freshUp = Path.Combine(_tempRoot, $"pending-fresh-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(freshNot);
        Directory.CreateDirectory(freshUp);
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(freshUp, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");
        string expectedTarget = Path.Combine(
            freshUp,
            ChapterArchivePath.Relative("New Title", chapter.FileName)
        );

        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == newLibrary.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNot;
            storedLibrary.UpscaledLibraryPath = freshUp;
            Manga storedManga = await external.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            storedManga.LibraryId = newLibrary.Id;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                changer
                    .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains("pending edit", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourceUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Equal(pendingNot, trackedResolvedLibrary.NotUpscaledLibraryPath);
        Assert.Equal(initialUp, trackedResolvedLibrary.UpscaledLibraryPath);
        Assert.Equal(EntityState.Modified, db.Entry(trackedResolvedLibrary).State);
        Assert.True(
            db.Entry(trackedResolvedLibrary).Property(l => l.NotUpscaledLibraryPath).IsModified
        );
        Assert.Equal(oldLibrary.Id, trackedChapter.Manga!.LibraryId);
        Assert.Equal(oldLibrary.Id, trackedChapter.Manga.Library.Id);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenCallerHasPendingLibraryIdEdit_RefusesWithoutOverwritingPendingEdit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        Library pendingLibrary = CreateLibrary("pending-assignment");
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(pendingLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");
        string expectedTarget = Path.Combine(
            library.UpscaledLibraryPath!,
            ChapterArchivePath.Relative("New Title", chapter.FileName)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedPendingLibrary = await db.Libraries.FirstAsync(
            l => l.Id == pendingLibrary.Id,
            ct
        );
        Manga trackedManga = trackedChapter.Manga!;
        trackedManga.Library = trackedPendingLibrary;
        trackedManga.LibraryId = trackedPendingLibrary.Id;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.True(db.Entry(trackedManga).Property(m => m.LibraryId).IsModified);
        Assert.Equal(pendingLibrary.Id, trackedManga.LibraryId);

        var changer = CreateChanger(db, CreateMetadata());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                changer
                    .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "pending library assignment",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.True(File.Exists(sourceUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Same(trackedPendingLibrary, trackedManga.Library);
        Assert.Equal(pendingLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.True(db.Entry(trackedManga).Property(m => m.LibraryId).IsModified);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga storedManga = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal(library.Id, storedManga.LibraryId);
            Chapter storedChapter = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, storedChapter.RelativePath);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenCallerHasScalarOnlyPendingLibraryIdEditToTrackedLibrary_RefusesWithoutFixupOrMutation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        Library pendingLibrary = CreateLibrary("pending-scalar-tracked");
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(pendingLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");
        string expectedTarget = Path.Combine(
            library.UpscaledLibraryPath!,
            ChapterArchivePath.Relative("New Title", chapter.FileName)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedPendingLibrary = await db.Libraries.FirstAsync(
            l => l.Id == pendingLibrary.Id,
            ct
        );
        Manga trackedManga = trackedChapter.Manga!;
        Library trackedOriginalLibrary = trackedManga.Library!;
        // Scalar-only edit: the navigation still points at the original library until fixup runs.
        trackedManga.LibraryId = trackedPendingLibrary.Id;
        Assert.Same(trackedOriginalLibrary, trackedManga.Library);

        var changer = CreateChanger(db, CreateMetadata());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                changer
                    .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "pending library assignment",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.True(File.Exists(sourceUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Same(trackedOriginalLibrary, trackedManga.Library);
        Assert.Equal(trackedPendingLibrary.Id, trackedManga.LibraryId);
        Assert.True(db.ChangeTracker.AutoDetectChangesEnabled);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.True(db.Entry(trackedManga).Property(m => m.LibraryId).IsModified);
        Assert.Equal(
            trackedPendingLibrary.Id,
            db.Entry(trackedManga).Property(m => m.LibraryId).CurrentValue
        );
        Assert.Equal(
            trackedOriginalLibrary.Id,
            db.Entry(trackedManga).Property(m => m.LibraryId).OriginalValue
        );
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga storedManga = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal(library.Id, storedManga.LibraryId);
            Chapter storedChapter = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, storedChapter.RelativePath);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenCallerHasScalarOnlyPendingLibraryIdEditToUntrackedLibrary_RefusesWithoutNullingNavigation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        Library pendingLibrary = CreateLibrary("pending-scalar-untracked");
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(pendingLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(library.UpscaledLibraryPath!, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");
        string expectedTarget = Path.Combine(
            library.UpscaledLibraryPath!,
            ChapterArchivePath.Relative("New Title", chapter.FileName)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Manga trackedManga = trackedChapter.Manga!;
        Library trackedOriginalLibrary = trackedManga.Library!;
        // The pending target is deliberately not tracked: DetectChanges fixup would null the
        // navigation and previously let the apply succeed with a null Library.
        trackedManga.LibraryId = pendingLibrary.Id;
        Assert.Same(trackedOriginalLibrary, trackedManga.Library);

        var changer = CreateChanger(db, CreateMetadata());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                changer
                    .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "pending library assignment",
            exception.Message,
            StringComparison.OrdinalIgnoreCase
        );
        Assert.True(File.Exists(sourceUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Same(trackedOriginalLibrary, trackedManga.Library);
        Assert.Equal(pendingLibrary.Id, trackedManga.LibraryId);
        Assert.True(db.ChangeTracker.AutoDetectChangesEnabled);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedManga).State);
        Assert.True(db.Entry(trackedManga).Property(m => m.LibraryId).IsModified);
        Assert.Equal(
            pendingLibrary.Id,
            db.Entry(trackedManga).Property(m => m.LibraryId).CurrentValue
        );
        Assert.Equal(
            trackedOriginalLibrary.Id,
            db.Entry(trackedManga).Property(m => m.LibraryId).OriginalValue
        );
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga storedManga = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal(library.Id, storedManga.LibraryId);
            Chapter storedChapter = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(oldRelative, storedChapter.RelativePath);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenResolvedLibraryHasPendingUpscaledRootEdit_RefusesWithoutOverwritingOrMoving()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library oldLibrary, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string initialNot = Path.Combine(
            _tempRoot,
            $"pending-upscaled-root-init-not-{Guid.NewGuid():N}"
        );
        string initialUp = Path.Combine(
            _tempRoot,
            $"pending-upscaled-root-init-up-{Guid.NewGuid():N}"
        );
        Directory.CreateDirectory(initialNot);
        Directory.CreateDirectory(initialUp);
        var newLibrary = new Library
        {
            Name = "pending-upscaled-root-library",
            NotUpscaledLibraryPath = initialNot,
            UpscaledLibraryPath = initialUp,
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(newLibrary);
            await seed.SaveChangesAsync(ct);
        }

        string pendingUp = Path.Combine(
            _tempRoot,
            $"pending-upscaled-root-edit-{Guid.NewGuid():N}"
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedResolvedLibrary = await db.Libraries.FirstAsync(
            l => l.Id == newLibrary.Id,
            ct
        );
        trackedResolvedLibrary.UpscaledLibraryPath = pendingUp;
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Modified, db.Entry(trackedResolvedLibrary).State);
        Assert.True(
            db.Entry(trackedResolvedLibrary).Property(l => l.UpscaledLibraryPath).IsModified
        );

        string freshNot = Path.Combine(_tempRoot, $"pending-upscaled-fresh-not-{Guid.NewGuid():N}");
        string freshUp = Path.Combine(_tempRoot, $"pending-upscaled-fresh-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(freshNot);
        Directory.CreateDirectory(freshUp);
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(freshUp, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");
        string expectedTarget = Path.Combine(
            freshUp,
            ChapterArchivePath.Relative("New Title", chapter.FileName)
        );

        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == newLibrary.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNot;
            storedLibrary.UpscaledLibraryPath = freshUp;
            Manga storedManga = await external.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            storedManga.LibraryId = newLibrary.Id;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                changer
                    .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains("pending edit", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourceUpscaled));
        Assert.False(File.Exists(expectedTarget));
        Assert.Equal(pendingUp, trackedResolvedLibrary.UpscaledLibraryPath);
        Assert.Equal(initialNot, trackedResolvedLibrary.NotUpscaledLibraryPath);
        Assert.Equal(EntityState.Modified, db.Entry(trackedResolvedLibrary).State);
        Assert.True(
            db.Entry(trackedResolvedLibrary).Property(l => l.UpscaledLibraryPath).IsModified
        );
        Assert.Equal(oldLibrary.Id, trackedChapter.Manga!.LibraryId);
        Assert.Equal(oldLibrary.Id, trackedChapter.Manga.Library.Id);
        Assert.Equal(oldRelative, trackedChapter.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaled_WhenTrackedResolvedLibraryHasUnrelatedPendingEdit_SyncsRootsAndPreservesPendingEdit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library oldLibrary, Manga manga, Chapter chapter) = await SeedAsync(
            "Old Title",
            isUpscaled: true,
            ct
        );
        string staleNot = Path.Combine(_tempRoot, $"preserve-stale-not-{Guid.NewGuid():N}");
        string staleUp = Path.Combine(_tempRoot, $"preserve-stale-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staleNot);
        Directory.CreateDirectory(staleUp);
        const string initialName = "tracked-resolved-preserve-library";
        var newLibrary = new Library
        {
            Name = initialName,
            NotUpscaledLibraryPath = staleNot,
            UpscaledLibraryPath = staleUp,
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(newLibrary);
            await seed.SaveChangesAsync(ct);
        }

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        Library trackedResolvedLibrary = await db.Libraries.FirstAsync(
            l => l.Id == newLibrary.Id,
            ct
        );
        trackedResolvedLibrary.Name = "Pending Library Name";
        Assert.Equal(oldLibrary.Id, trackedChapter.Manga!.LibraryId);
        Assert.Equal(staleUp, trackedResolvedLibrary.UpscaledLibraryPath);

        string freshNot = Path.Combine(_tempRoot, $"preserve-fresh-not-{Guid.NewGuid():N}");
        string freshUp = Path.Combine(_tempRoot, $"preserve-fresh-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(freshNot);
        Directory.CreateDirectory(freshUp);
        string oldRelative = Path.Combine("Old Title", chapter.FileName);
        string sourceUpscaled = Path.Combine(freshUp, oldRelative);
        CreateCbz(sourceUpscaled, "Old Title");

        await using (
            ApplicationDbContext external = new ApplicationDbContext(_database.CreateOptions())
        )
        {
            Library storedLibrary = await external.Libraries.SingleAsync(
                l => l.Id == newLibrary.Id,
                ct
            );
            storedLibrary.NotUpscaledLibraryPath = freshNot;
            storedLibrary.UpscaledLibraryPath = freshUp;
            Manga storedManga = await external.MangaSeries.SingleAsync(m => m.Id == manga.Id, ct);
            storedManga.LibraryId = newLibrary.Id;
            await external.SaveChangesAsync(ct);
        }

        var changer = CreateChanger(db, CreateMetadata());

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, "New Title", sourceUpscaled)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        string expectedRelative = ChapterArchivePath.Relative("New Title", chapter.FileName);
        string expectedTarget = Path.Combine(freshUp, expectedRelative);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(sourceUpscaled));
        Assert.Equal(freshNot, trackedResolvedLibrary.NotUpscaledLibraryPath);
        Assert.Equal(freshUp, trackedResolvedLibrary.UpscaledLibraryPath);
        Assert.Equal("Pending Library Name", trackedResolvedLibrary.Name);
        Assert.Equal(EntityState.Modified, db.Entry(trackedResolvedLibrary).State);
        Assert.True(db.Entry(trackedResolvedLibrary).Property(l => l.Name).IsModified);
        Assert.False(
            db.Entry(trackedResolvedLibrary).Property(l => l.NotUpscaledLibraryPath).IsModified
        );
        Assert.False(
            db.Entry(trackedResolvedLibrary).Property(l => l.UpscaledLibraryPath).IsModified
        );
        Manga trackedManga = trackedChapter.Manga!;
        Assert.Same(trackedResolvedLibrary, trackedManga.Library);
        Assert.Equal(newLibrary.Id, trackedManga.LibraryId);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.Equal(expectedRelative, trackedChapter.RelativePath);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Library storedLibrary = await verify
                .Libraries.AsNoTracking()
                .SingleAsync(l => l.Id == newLibrary.Id, ct);
            Assert.Equal(initialName, storedLibrary.Name);
        }
    }

    private Library CreateLibrary(string name)
    {
        string notUpscaled = Path.Combine(_tempRoot, $"{name}-not-{Guid.NewGuid():N}");
        string upscaled = Path.Combine(_tempRoot, $"{name}-up-{Guid.NewGuid():N}");
        Directory.CreateDirectory(notUpscaled);
        Directory.CreateDirectory(upscaled);
        return new Library
        {
            Name = name == "unrelated" ? "Unrelated" : name,
            NotUpscaledLibraryPath = notUpscaled,
            UpscaledLibraryPath = upscaled,
        };
    }

    private async Task<(Library Library, Manga Manga, Chapter Chapter)> SeedAsync(
        string title,
        bool isUpscaled,
        CancellationToken ct
    )
    {
        Library library = CreateLibrary("library");
        var manga = new Manga
        {
            PrimaryTitle = title,
            Library = library,
            Chapters = [],
            OtherTitles = [],
        };
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "old.cbz",
            RelativePath = Path.Combine(title, "old.cbz"),
            IsUpscaled = isUpscaled,
        };
        manga.Chapters.Add(chapter);
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);
        return (library, manga, chapter);
    }

    private static IMetadataHandlingService CreateMetadata() =>
        new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );

    private MangaMetadataChanger CreateChanger(
        ApplicationDbContext db,
        IMetadataHandlingService? metadata = null,
        IFileSystem? fileSystem = null,
        ITaskQueue? taskQueue = null,
        IChapterChangedNotifier? notifier = null
    )
    {
        var localizer = Substitute.For<IStringLocalizer<MangaMetadataChanger>>();
        localizer["Error_ChapterFileNotFound"]
            .Returns(new LocalizedString("Error_ChapterFileNotFound", "Chapter file not found"));
        localizer["Error_MangaOrLibraryNotFound"]
            .Returns(
                new LocalizedString(
                    "Error_MangaOrLibraryNotFound",
                    "Chapter manga or library not found"
                )
            );
        localizer["Error_UpscaledLibraryPathNotSet"]
            .Returns(
                new LocalizedString(
                    "Error_UpscaledLibraryPathNotSet",
                    "Upscaled library path not set"
                )
            );
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddTestUnifiedTaskScheduler();
        return new MangaMetadataChanger(
            metadata ?? CreateMetadata(),
            db,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            taskQueue ?? Substitute.For<ITaskQueue>(),
            fileSystem ?? new GenericFileSystem(),
            notifier ?? Substitute.For<IChapterChangedNotifier>(),
            localizer,
            TestSchedulerFactory.Create(services.BuildServiceProvider())
        );
    }

    private static void CreateCbz(string path, string series)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        ZipArchiveEntry page = archive.CreateEntry("001.png");
        using (Stream entryStream = page.Open())
        {
            entryStream.Write([1, 2, 3]);
        }

        ZipArchiveEntry comicInfo = archive.CreateEntry("ComicInfo.xml");
        using Stream infoStream = comicInfo.Open();
        infoStream.Write(
            System.Text.Encoding.UTF8.GetBytes(
                $"<ComicInfo><Series>{series}</Series><Title>Chapter 1</Title><Number>1</Number></ComicInfo>"
            )
        );
    }

    private static async Task WriteFileAsync(
        string path,
        string content,
        CancellationToken cancellationToken
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, cancellationToken);
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );

    private sealed class HookableMetadataHandling(IMetadataHandlingService inner, Action afterRead)
        : IMetadataHandlingService
    {
        public async Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file)
        {
            ExtractedMetadata result = await inner.GetSeriesAndTitleFromComicInfoAsync(file);
            afterRead();
            return result;
        }

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(file, metadata);

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
            string file,
            ExtractedMetadata metadata,
            CancellationToken cancellationToken = default
        ) => inner.TryStageComicInfoWriteAsync(file, metadata, cancellationToken);

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }

    private sealed class HookedFileSystem(Action<string, string> afterMove) : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public void Move(string sourceFileName, string destFileName) =>
            _inner.Move(sourceFileName, destFileName);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            _inner.Move(sourceFileName, destFileName, overwrite);
            afterMove(sourceFileName, destFileName);
        }

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }

    private sealed class FailingChapterUpdateInterceptor : DbCommandInterceptor
    {
        public int TriggerCount { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            FailIfChapterUpdate(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            FailIfChapterUpdate(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            FailIfChapterUpdate(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            FailIfChapterUpdate(command);
            return result;
        }

        private void FailIfChapterUpdate(DbCommand command)
        {
            if (
                !command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
            )
            {
                return;
            }

            TriggerCount++;
            throw new InvalidOperationException("injected chapter update failure");
        }
    }

    private sealed class ThrowingSaveChangesInterceptor(Exception exception)
        : SaveChangesInterceptor
    {
        private int _triggered;

        public bool Triggered => Volatile.Read(ref _triggered) != 0;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Trigger();
            return ValueTask.FromResult(result);
        }

        private void Trigger()
        {
            if (Interlocked.Exchange(ref _triggered, 1) != 0)
            {
                return;
            }

            throw exception;
        }
    }

    private sealed class EveryMatchVersionBumpInterceptor(
        Action bump,
        Func<DbCommand, bool> predicate
    ) : DbCommandInterceptor
    {
        public int TriggerCount { get; private set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            TryBump(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            TryBump(command);
            return result;
        }

        private void TryBump(DbCommand command)
        {
            if (!predicate(command))
            {
                return;
            }

            TriggerCount++;
            bump();
        }
    }

    private sealed class AutoDetectFlagInterceptor : DbCommandInterceptor
    {
        private readonly List<bool> _flags = [];

        public int QueryCount { get; private set; }

        public IReadOnlyList<bool> AutoDetectFlags
        {
            get
            {
                lock (_flags)
                {
                    return _flags.ToList();
                }
            }
        }

        public void Reset()
        {
            lock (_flags)
            {
                _flags.Clear();
            }

            QueryCount = 0;
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            Observe(command, eventData);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            Observe(command, eventData);
            return ValueTask.FromResult(result);
        }

        private void Observe(DbCommand command, CommandEventData eventData)
        {
            if (
                !command
                    .CommandText.TrimStart()
                    .StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            )
            {
                return;
            }

            QueryCount++;
            lock (_flags)
            {
                _flags.Add(eventData.Context?.ChangeTracker.AutoDetectChangesEnabled ?? true);
            }
        }
    }
}
