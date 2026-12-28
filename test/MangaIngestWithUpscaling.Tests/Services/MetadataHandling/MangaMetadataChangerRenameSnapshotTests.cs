using System.Collections.Concurrent;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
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
///     Pins the near-linear protected-original snapshot deltas, fail-closed delta loss, rename
///     cancellation, preflight-metadata reuse and bounded empty-directory cleanup of
///     <see cref="MangaMetadataChanger" />.
/// </summary>
public class MangaMetadataChangerRenameSnapshotTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempDir;

    public MangaMetadataChangerRenameSnapshotTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempDir = Directory.CreateTempSubdirectory("metadata-rename-snapshot-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_LargeLibrary_UpdatesProtectedSnapshotWithBoundedDeltaWorkPerChapter()
    {
        const int chapterCount = 300;
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("large");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        var seededChapters = new List<Chapter>(chapterCount);
        for (int i = 0; i < chapterCount; i++)
        {
            string fileName = $"chapter-{i:D3}.cbz";
            var chapter = new Chapter
            {
                FileName = fileName,
                RelativePath = Path.Combine(oldTitle, fileName),
                IsUpscaled = false,
                Manga = manga,
            };
            seededChapters.Add(chapter);
            manga.Chapters.Add(chapter);
        }

        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string notUpscaledRoot = library.NotUpscaledLibraryPath!;
        foreach (Chapter chapter in seededChapters)
        {
            string oldPath = Path.Combine(notUpscaledRoot, oldTitle, chapter.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
            await File.WriteAllTextAsync(oldPath, "original bytes", ct);
        }

        var queryCounter = new ChaptersSelectCounterInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            queryCounter
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        queryCounter.Reset();

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var changer = CreateChanger(db, metadata, taskQueue);

        var observations = new ConcurrentQueue<(long Resolved, long Operations)>();
        OriginalArchiveIndex? latestSnapshot = null;
        bool lastSnapshotUsableInsideGate = false;
        changer.OnProtectedOriginalsSnapshotChanged = snapshot =>
        {
            latestSnapshot = snapshot;
            lastSnapshotUsableInsideGate = snapshot.IsChapterPathLookupUsable;
            observations.Enqueue(
                (snapshot.ResolvedEntryPathCallCount, snapshot.IndexedEntryOperationsCount)
            );
        };

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                newTitle,
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(60), ct);

        Assert.Equal(RenameResult.Ok, result);
        // One chapter select is the versioned original archive index loaded under the gate; the
        // second is the fresh manga/chapter row reload under that same held gate so a concurrent
        // merge/revert committed while waiting cannot be pre-flighted through stale rows; the
        // third is the dedicated fresh write-context transaction row load. Any per-chapter query
        // would grow this with chapterCount.
        Assert.Equal(3, queryCounter.Count);
        Assert.Equal(chapterCount, observations.Count);
        Assert.All(observations, entry =>
        {
            // WithEntries would rebuild every entry per chapter (both counters ~ chapterCount).
            Assert.InRange(entry.Resolved, 0, 4);
            Assert.InRange(entry.Operations, 1, 12);
        });
        Assert.True(observations.Max(entry => entry.Resolved) < chapterCount / 4);
        Assert.True(observations.Max(entry => entry.Operations) < chapterCount / 4);

        Assert.NotNull(latestSnapshot);
        // The snapshot was usable under the held gate; after disposal the published mutation
        // version makes it stale relative to the new epoch, which is expected.
        Assert.True(lastSnapshotUsableInsideGate);
        IReadOnlyList<OriginalArchiveEntry> finalEntries = latestSnapshot!.Entries;
        foreach (Chapter chapter in trackedManga.Chapters)
        {
            string oldPath = Path.Combine(notUpscaledRoot, oldTitle, chapter.FileName);
            string newPath = Path.Combine(
                notUpscaledRoot,
                ChapterArchivePath.Relative(newTitle, chapter.FileName)
            );
            Assert.DoesNotContain(finalEntries, entry =>
                entry.ChapterId == chapter.Id
                && ArchiveFileSafety.PathsAreExactlyEqual(entry.Path, oldPath)
            );
            Assert.Contains(finalEntries, entry =>
                entry.ChapterId == chapter.Id
                && ArchiveFileSafety.PathsAreExactlyEqual(entry.Path, newPath)
            );
            Assert.False(File.Exists(oldPath));
            Assert.True(File.Exists(newPath));
        }

        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenProtectedOriginalDeltaFails_StopsFurtherMutationsAndEnqueuesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("delta-failure");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter1 = AddChapter(manga, "chapter1.cbz");
        Chapter chapter2 = AddChapter(manga, "chapter2.cbz");
        await SeedAsync(library, manga, ct);

        string notUpscaledRoot = library.NotUpscaledLibraryPath!;
        string oldPath1 = Path.Combine(notUpscaledRoot, oldTitle, chapter1.FileName);
        string oldPath2 = Path.Combine(notUpscaledRoot, oldTitle, chapter2.FileName);
        string newPath1 = Path.Combine(
            notUpscaledRoot,
            ChapterArchivePath.Relative(newTitle, chapter1.FileName)
        );
        string newPath2 = Path.Combine(
            notUpscaledRoot,
            ChapterArchivePath.Relative(newTitle, chapter2.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath1)!);
        await File.WriteAllTextAsync(oldPath1, "chapter1 bytes", ct);
        await File.WriteAllTextAsync(oldPath2, "chapter2 bytes", ct);

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata, taskQueue);
        int deltaAttempts = 0;
        int snapshotChanges = 0;
        changer.BeforeApplyingProtectedOriginalDeltaForTests = snapshot =>
        {
            if (Interlocked.Increment(ref deltaAttempts) == 1)
            {
                snapshot?.Invalidate();
            }
        };
        changer.OnProtectedOriginalsSnapshotChanged = _ =>
            Interlocked.Increment(ref snapshotChanges);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                newTitle,
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        Assert.Equal(1, deltaAttempts);
        Assert.Equal(0, snapshotChanges);
        // The first chapter's file moved before its delta failed, and the rename then stopped: the
        // second chapter's file is preserved at its old path and no later mutation was attempted.
        Assert.True(File.Exists(newPath1));
        Assert.False(File.Exists(oldPath1));
        Assert.True(File.Exists(oldPath2));
        Assert.False(File.Exists(newPath2));
        Assert.Equal("chapter2 bytes", await File.ReadAllTextAsync(oldPath2, ct));
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Chapter stored2 = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter2.Id, ct);
            // Rows stay as committed; integrity recovery reconciles the preserved old file.
            Assert.Equal(
                ChapterArchivePath.Relative(newTitle, chapter2.FileName),
                stored2.RelativePath
            );
        }

        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhileWaitingForGate_WhenCancelled_PropagatesAndReleasesWaitWithoutChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("cancel-wait");
        string oldTitle = "Old Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(oldTitle, "Chapter 1", "1")));
        var changer = CreateChanger(db, metadata);
        long versionBefore = MutationGateTestSupport.Version(roots);

        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var waitingForGate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var progress = new RecordingProgress(report =>
            {
                if (report.Phase == RenamePhase.WaitingForGate)
                {
                    waitingForGate.TrySetResult(true);
                }
            });

            Task<RenameResult> renameTask = changer.ChangeMangaTitle(
                trackedManga,
                "New Title",
                addOldToAlternative: true,
                cancellationToken: cts.Token,
                progress: progress
            );

            await waitingForGate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(root, 2, ct);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                renameTask.WaitAsync(TimeSpan.FromSeconds(10), ct)
            );
            Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
            Assert.Equal(oldTitle, trackedManga.PrimaryTitle);
            Assert.Equal(Path.Combine(oldTitle, chapter.FileName), chapter.RelativePath);
            Assert.True(File.Exists(oldPath));
            Assert.False(File.Exists(Path.Combine(root, "New Title", chapter.FileName)));
        }
        finally
        {
            held.Dispose();
        }

        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        LibraryMutationBatch? reacquired = LibraryArchiveMutationGate.TryAcquireBatch(roots);
        Assert.NotNull(reacquired);
        reacquired!.Dispose();
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Manga stored = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(oldTitle, stored.PrimaryTitle);
        Chapter storedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(Path.Combine(oldTitle, chapter.FileName), storedChapter.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenCancelledInsideGateDuringPreflight_ReleasesSessionWithoutChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("cancel-preflight");
        string oldTitle = "Old Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromResult(new ExtractedMetadata(oldTitle, "Chapter 1", "1"));
            });
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata);
        long versionBefore = MutationGateTestSupport.Version(roots);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            changer
                .ChangeMangaTitle(
                    trackedManga,
                    "New Title",
                    addOldToAlternative: true,
                    cancellationToken: cts.Token
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct)
        );

        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Equal(oldTitle, trackedManga.PrimaryTitle);
        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(Path.Combine(root, "New Title", chapter.FileName)));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Manga stored = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(oldTitle, stored.PrimaryTitle);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenCancelledAfterCommitAndMetadataWrite_EnqueuesRecoveryAndRethrows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("cancel-commit");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        string newPath = Path.Combine(
            root,
            ChapterArchivePath.Relative(newTitle, chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ExtractedMetadata? written = null;
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(oldTitle, "Chapter 1", "1")));
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(call =>
            {
                written = call.ArgAt<ExtractedMetadata>(1);
                cts.Cancel();
                return Task.CompletedTask;
            });
        metadata
            .ReadComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
                Task.FromResult(
                    written is null
                        ? default(ComicInfoReadResult)
                        : new ComicInfoReadResult(true, written)
                )
            );
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata, taskQueue);
        long versionBefore = MutationGateTestSupport.Version(roots);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            changer
                .ChangeMangaTitle(
                    trackedManga,
                    newTitle,
                    addOldToAlternative: true,
                    cancellationToken: cts.Token
                )
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(newPath));
        Assert.True(MutationGateTestSupport.Version(roots) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapter.Id, ct);
        Assert.Equal(ChapterArchivePath.Relative(newTitle, chapter.FileName), stored.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenSaveChangesCancelled_RestoresTrackedGraphAndPersistsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("save-cancelled");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        // An alternative title equal to the new title is removed by ChangePrimaryTitle, and the
        // old title is added back as an alternative: both list mutations must be undone.
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = newTitle, Manga = manga });
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var saveInterceptor = new ThrowingSaveChangesInterceptor(cts, null);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            saveInterceptor
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .Include(m => m.OtherTitles)
            .FirstAsync(m => m.Id == manga.Id, ct);
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(oldTitle, "Chapter 1", "1")));
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var changer = CreateChanger(db, metadata, taskQueue);
        long versionBefore = MutationGateTestSupport.Version(roots);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            changer
                .ChangeMangaTitle(
                    trackedManga,
                    newTitle,
                    addOldToAlternative: true,
                    cancellationToken: cts.Token
                )
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.True(saveInterceptor.Triggered);
        // The rolled-back transaction never committed: the database keeps the old title, the old
        // chapter path and no alternative-title rows.
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga stored = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal(oldTitle, stored.PrimaryTitle);
            // The alternative title equal to the new title was seeded before the transaction and
            // must still be there; the old title added by ChangePrimaryTitle must not have been
            // committed.
            Assert.Equal(
                1,
                await verify
                    .MangaAlternativeTitles.AsNoTracking()
                    .CountAsync(t => t.MangaId == manga.Id && t.Title == newTitle, ct)
            );
            Assert.Equal(
                0,
                await verify
                    .MangaAlternativeTitles.AsNoTracking()
                    .CountAsync(t => t.MangaId == manga.Id && t.Title == oldTitle, ct)
            );
            Chapter storedChapter = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(Path.Combine(oldTitle, chapter.FileName), storedChapter.RelativePath);
        }

        // The pre-commit failure never reached the file-moving step.
        Assert.True(File.Exists(oldPath));
        Assert.Equal("original bytes", await File.ReadAllTextAsync(oldPath, ct));
        Assert.False(File.Exists(Path.Combine(root, newTitle, chapter.FileName)));

        // Nothing was published and the library gate was released.
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));

        // A pre-commit failure needs no integrity recovery.
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        // The tracked graph was restored in place: no dirty entries, original values intact and
        // the alternative-title list back to its pre-transaction contents. The tracked chapter is
        // the instance the changer mutated, not the seeding-time instance.
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(oldTitle, trackedManga.PrimaryTitle);
        Chapter trackedChapter = trackedManga.Chapters.Single(c => c.Id == chapter.Id);
        Assert.Equal(Path.Combine(oldTitle, chapter.FileName), trackedChapter.RelativePath);
        var restoredTitle = Assert.Single(trackedManga.OtherTitles);
        Assert.Equal(newTitle, restoredTitle.Title);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedManga).State);

        // An explicit save after the restore persists nothing.
        Assert.Equal(0, await db.SaveChangesAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenSaveChangesFails_RestoresTrackedGraphAndCancelsWithoutPersisting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("save-failed");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        manga.OtherTitles.Add(new MangaAlternativeTitle { Title = newTitle, Manga = manga });
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        var saveInterceptor = new ThrowingSaveChangesInterceptor(
            null,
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
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(oldTitle, "Chapter 1", "1")));
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var changer = CreateChanger(db, metadata, taskQueue);
        long versionBefore = MutationGateTestSupport.Version(roots);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                newTitle,
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Cancelled, result);
        Assert.True(saveInterceptor.Triggered);
        await using (ApplicationDbContext verify = await _database.CreateContextAsync(ct))
        {
            Manga stored = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == manga.Id, ct);
            Assert.Equal(oldTitle, stored.PrimaryTitle);
            Assert.Equal(
                1,
                await verify
                    .MangaAlternativeTitles.AsNoTracking()
                    .CountAsync(t => t.MangaId == manga.Id && t.Title == newTitle, ct)
            );
            Assert.Equal(
                0,
                await verify
                    .MangaAlternativeTitles.AsNoTracking()
                    .CountAsync(t => t.MangaId == manga.Id && t.Title == oldTitle, ct)
            );
            Chapter storedChapter = await verify
                .Chapters.AsNoTracking()
                .SingleAsync(c => c.Id == chapter.Id, ct);
            Assert.Equal(Path.Combine(oldTitle, chapter.FileName), storedChapter.RelativePath);
        }

        Assert.True(File.Exists(oldPath));
        Assert.False(File.Exists(Path.Combine(root, newTitle, chapter.FileName)));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());

        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(oldTitle, trackedManga.PrimaryTitle);
        Chapter trackedChapter = trackedManga.Chapters.Single(c => c.Id == chapter.Id);
        Assert.Equal(Path.Combine(oldTitle, chapter.FileName), trackedChapter.RelativePath);
        var restoredTitle = Assert.Single(trackedManga.OtherTitles);
        Assert.Equal(newTitle, restoredTitle.Title);
        Assert.Equal(EntityState.Unchanged, db.Entry(trackedChapter).State);
        Assert.Equal(0, await db.SaveChangesAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenOriginalsAlreadyMatchNewSeries_ReusesPreflightMetadataWithoutRewriting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("metadata-noop");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        string newPath = Path.Combine(
            root,
            ChapterArchivePath.Relative(newTitle, chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(oldPath)
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                newTitle,
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        await metadata.Received(1).GetSeriesAndTitleFromComicInfoAsync(oldPath);
        await metadata
            .DidNotReceive()
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>());
        await metadata.DidNotReceive().ReadComicInfoAsync(Arg.Any<string>());
        Assert.False(File.Exists(oldPath));
        Assert.True(File.Exists(newPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenOriginalMetadataDiffers_ReadsPreflightOnceAndVerifiesReadback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("metadata-write");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        string newPath = Path.Combine(
            root,
            ChapterArchivePath.Relative(newTitle, chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);

        ExtractedMetadata? written = null;
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(oldPath)
            .Returns(_ => Task.FromResult(new ExtractedMetadata(oldTitle, "Chapter 1", "1")));
        metadata
            .WriteComicInfoAsync(oldPath, Arg.Any<ExtractedMetadata>())
            .Returns(call =>
            {
                written = call.ArgAt<ExtractedMetadata>(1);
                return Task.CompletedTask;
            });
        metadata
            .ReadComicInfoAsync(oldPath)
            .Returns(_ =>
                Task.FromResult(
                    written is null
                        ? default(ComicInfoReadResult)
                        : new ComicInfoReadResult(true, written)
                )
            );
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                newTitle,
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        await metadata.Received(1).GetSeriesAndTitleFromComicInfoAsync(oldPath);
        await metadata
            .Received(1)
            .WriteComicInfoAsync(oldPath, Arg.Is<ExtractedMetadata>(m => m.Series == newTitle));
        await metadata.Received(1).ReadComicInfoAsync(oldPath);
        Assert.NotNull(written);
        Assert.Equal(newTitle, written!.Series);
        Assert.False(File.Exists(oldPath));
        Assert.True(File.Exists(newPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_RemovesEmptiedSourceTreeButPreservesUnrelatedEmptyDirectoriesAndRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("cleanup");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter1 = new()
        {
            FileName = "chapter-1.cbz",
            RelativePath = Path.Combine(oldTitle, "Volume 1", "chapter-1.cbz"),
            IsUpscaled = false,
            Manga = manga,
        };
        Chapter chapter2 = new()
        {
            FileName = "chapter-2.cbz",
            RelativePath = Path.Combine(oldTitle, "Volume 1", "chapter-2.cbz"),
            IsUpscaled = false,
            Manga = manga,
        };
        manga.Chapters.Add(chapter1);
        manga.Chapters.Add(chapter2);
        await SeedAsync(library, manga, ct);

        string notRoot = library.NotUpscaledLibraryPath!;
        string upRoot = library.UpscaledLibraryPath!;
        string oldSourceTree = Path.Combine(notRoot, oldTitle);
        string oldVolume = Path.Combine(oldSourceTree, "Volume 1");
        Directory.CreateDirectory(oldVolume);
        await File.WriteAllTextAsync(Path.Combine(oldVolume, chapter1.FileName), "one", ct);
        await File.WriteAllTextAsync(Path.Combine(oldVolume, chapter2.FileName), "two", ct);
        string unrelatedEmptyOriginal = Path.Combine(notRoot, "Unrelated Original Empty");
        string unrelatedEmptyUpscaled = Path.Combine(upRoot, "Unrelated Upscaled Empty");
        Directory.CreateDirectory(unrelatedEmptyOriginal);
        Directory.CreateDirectory(unrelatedEmptyUpscaled);

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata);

        RenameResult result = await changer
            .ChangeMangaTitle(
                trackedManga,
                newTitle,
                addOldToAlternative: true,
                cancellationToken: ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        string newPath1 = Path.Combine(
            notRoot,
            ChapterArchivePath.Relative(newTitle, chapter1.FileName)
        );
        string newPath2 = Path.Combine(
            notRoot,
            ChapterArchivePath.Relative(newTitle, chapter2.FileName)
        );
        Assert.True(File.Exists(newPath1));
        Assert.True(File.Exists(newPath2));
        Assert.False(Directory.Exists(oldSourceTree));
        Assert.True(Directory.Exists(unrelatedEmptyOriginal));
        Assert.True(Directory.Exists(unrelatedEmptyUpscaled));
        Assert.True(Directory.Exists(notRoot));
        Assert.True(Directory.Exists(upRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenCancelledAfterCommitBeforeOwnedTitlesLoad_EnqueuesRecoveryAndRethrows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("cancel-owned-titles");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        await SeedAsync(library, manga, ct);

        string root = library.NotUpscaledLibraryPath!;
        string oldPath = Path.Combine(root, oldTitle, chapter.FileName);
        string newPath = Path.Combine(
            root,
            ChapterArchivePath.Relative(newTitle, chapter.FileName)
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
        await File.WriteAllTextAsync(oldPath, "original bytes", ct);
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var commit = new TransactionCommittedFlagInterceptor();
        var cancel = new CancelOnSelectAfterCommitInterceptor(
            () => commit.Committed,
            cts,
            "MangaAlternativeTitles"
        );
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        _database.Configure(builder);
        builder.AddInterceptors(commit, cancel);
        await using ApplicationDbContext db = new ApplicationDbContext(builder.Options);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata, taskQueue);
        long versionBefore = MutationGateTestSupport.Version(roots);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            changer
                .ChangeMangaTitle(trackedManga, newTitle, true, cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.True(commit.Committed);
        Assert.True(cancel.Triggered);
        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
        Assert.True(MutationGateTestSupport.Version(roots) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Manga stored = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == manga.Id, ct);
        Assert.Equal(newTitle, stored.PrimaryTitle);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WhenUpscaledHelperFailsForOneChapter_ContinuesLaterChapterOriginalAndUpscaledMoves()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("upscaled-failure-isolation");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter1 = AddChapter(manga, "chapter-1.cbz");
        chapter1.IsUpscaled = true;
        Chapter chapter2 = AddChapter(manga, "chapter-2.cbz");
        chapter2.IsUpscaled = true;
        await SeedAsync(library, manga, ct);

        string notRoot = library.NotUpscaledLibraryPath!;
        string upRoot = library.UpscaledLibraryPath!;
        string newUpscaled1 = Path.Combine(
            upRoot,
            ChapterArchivePath.Relative(newTitle, chapter1.FileName)
        );
        foreach (Chapter chapter in new[] { chapter1, chapter2 })
        {
            string oldOriginal = Path.Combine(notRoot, oldTitle, chapter.FileName);
            string oldUpscaled = Path.Combine(upRoot, oldTitle, chapter.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
            Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaled)!);
            await File.WriteAllTextAsync(oldOriginal, "original bytes", ct);
            await File.WriteAllTextAsync(oldUpscaled, "upscaled bytes", ct);
        }

        var fileSystem = new FailingMoveFileSystem
        {
            ShouldFailMove = (_, destination, _) => PathsEqual(destination, newUpscaled1),
        };
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var changer = CreateChanger(db, metadata, taskQueue, fileSystem);
        int snapshotChanges = 0;
        changer.OnProtectedOriginalsSnapshotChanged = _ =>
            Interlocked.Increment(ref snapshotChanges);

        RenameResult result = await changer
            .ChangeMangaTitle(trackedManga, newTitle, true, cancellationToken: ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(RenameResult.Ok, result);
        // Both original moves still updated the working snapshot: the failed upscaled helper
        // only invalidated its own derived snapshot.
        Assert.Equal(2, snapshotChanges);
        foreach (Chapter chapter in new[] { chapter1, chapter2 })
        {
            string oldOriginal = Path.Combine(notRoot, oldTitle, chapter.FileName);
            string oldUpscaled = Path.Combine(upRoot, oldTitle, chapter.FileName);
            string newOriginal = Path.Combine(
                notRoot,
                ChapterArchivePath.Relative(newTitle, chapter.FileName)
            );
            string newUpscaled = Path.Combine(
                upRoot,
                ChapterArchivePath.Relative(newTitle, chapter.FileName)
            );
            Assert.False(File.Exists(oldOriginal));
            Assert.True(File.Exists(newOriginal));
            if (ReferenceEquals(chapter, chapter1))
            {
                Assert.True(File.Exists(oldUpscaled));
                Assert.False(File.Exists(newUpscaled));
            }
            else
            {
                Assert.False(File.Exists(oldUpscaled));
                Assert.True(File.Exists(newUpscaled));
            }
        }

        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeChapterTitle_WhenCancelledAfterOriginalMetadataWrite_EnqueuesRecoveryAndRethrows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("chapter-title-cancel");
        const string oldTitle = "Old Title";
        const string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter1.cbz");
        chapter.IsUpscaled = true;
        await SeedAsync(library, manga, ct);

        string originalPath = Path.Combine(
            library.NotUpscaledLibraryPath!,
            oldTitle,
            chapter.FileName
        );
        string upscaledPath = Path.Combine(
            library.UpscaledLibraryPath!,
            oldTitle,
            chapter.FileName
        );
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(originalPath, "original bytes", ct);
        await File.WriteAllTextAsync(upscaledPath, "upscaled bytes", ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writtenPaths = new List<string>();
        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(oldTitle, "Chapter 1", "1")));
        metadata
            .WriteComicInfoAsync(Arg.Any<string>(), Arg.Any<ExtractedMetadata>())
            .Returns(call =>
            {
                writtenPaths.Add(call.ArgAt<string>(0));
                cts.Cancel();
                return Task.CompletedTask;
            });
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        var changer = CreateChanger(db, metadata, taskQueue);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            changer
                .ChangeChapterTitle(trackedChapter, newTitle, cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(originalPath, writtenPaths);
        Assert.DoesNotContain(upscaledPath, writtenPaths);
        await AssertPendingRecoveryCountAsync(library.Id, 1, ct);
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RenameChapterFileAsync_WithNestedRelativePath_CleansEmptiedOriginalAndUpscaledParentsAndPreservesRoots()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("chapter-rename-nested");
        const string mangaTitle = "NewTitle";
        Manga manga = CreateManga(library, mangaTitle);
        var chapter = new Chapter
        {
            FileName = "old.cbz",
            RelativePath = Path.Combine("OldTitle", "Volume", "old.cbz"),
            IsUpscaled = true,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        await SeedAsync(library, manga, ct);

        string notRoot = library.NotUpscaledLibraryPath!;
        string upRoot = library.UpscaledLibraryPath!;
        string oldOriginalDirectory = Path.Combine(notRoot, "OldTitle", "Volume");
        string oldUpscaledDirectory = Path.Combine(upRoot, "OldTitle", "Volume");
        Directory.CreateDirectory(oldOriginalDirectory);
        Directory.CreateDirectory(oldUpscaledDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(oldOriginalDirectory, chapter.FileName),
            "original bytes",
            ct
        );
        await File.WriteAllTextAsync(
            Path.Combine(oldUpscaledDirectory, chapter.FileName),
            "upscaled bytes",
            ct
        );

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(mangaTitle, "Chapter 1", "1")));
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        var changer = CreateChanger(db, metadata);

        ChapterRenameResult result = await changer
            .RenameChapterFileAsync(trackedChapter, "new.cbz", ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(result.Succeeded, result.Reason);
        string newRelative = ChapterArchivePath.Relative(mangaTitle, "new.cbz");
        Assert.Equal(newRelative, trackedChapter.RelativePath);
        Assert.True(File.Exists(Path.Combine(notRoot, newRelative)));
        Assert.True(File.Exists(Path.Combine(upRoot, newRelative)));
        Assert.False(Directory.Exists(Path.Combine(notRoot, "OldTitle")));
        Assert.False(Directory.Exists(Path.Combine(upRoot, "OldTitle")));
        Assert.True(Directory.Exists(notRoot));
        Assert.True(Directory.Exists(upRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaledAsync_WithSuppliedValidatedSnapshot_LoadsLibraryIndexOnlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("apply-supplied");
        const string oldTitle = "Old Title";
        const string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        Chapter chapter = AddChapter(manga, "chapter-1.cbz");
        chapter.IsUpscaled = true;
        await SeedAsync(library, manga, ct);

        string upRoot = library.UpscaledLibraryPath!;
        string oldUpscaled = Path.Combine(upRoot, oldTitle, chapter.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaled)!);
        await File.WriteAllTextAsync(oldUpscaled, "upscaled bytes", ct);

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        var counter = new ChaptersSelectCounterInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            counter
        );
        Chapter trackedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        counter.Reset();

        // The preflight load is the operation's single full original-archive index load; the move
        // session must reuse the supplied validated snapshot instead of reloading it.
        OriginalArchiveIndex preflight = await OriginalArchiveIndex.LoadForLibraryAsync(
            db,
            trackedChapter.Manga!.Library!,
            ct
        );
        Assert.Equal(1, counter.Count);
        var changer = CreateChanger(db, metadata);

        await changer
            .ApplyMangaTitleToUpscaledAsync(trackedChapter, newTitle, oldUpscaled, preflight)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        // The supplied snapshot is still the operation's only original-archive index load; the two
        // additional chapter selects are the under-held-gate row/root validation and the dedicated
        // fresh write-context row update.
        Assert.Equal(3, counter.Count);
        string expectedUpscaled = Path.Combine(
            upRoot,
            ChapterArchivePath.Relative(newTitle, chapter.FileName)
        );
        Assert.True(File.Exists(expectedUpscaled));
        Assert.False(File.Exists(oldUpscaled));
        Assert.Equal(
            ChapterArchivePath.Relative(newTitle, chapter.FileName),
            trackedChapter.RelativePath
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyMangaTitleToUpscaledAsync_CrossLibraryWithoutSuppliedSnapshot_LoadsEachLibraryIndexOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library oldLibrary = CreateLibrary("apply-cross-old");
        Library currentLibrary = CreateLibrary("apply-cross-current");
        const string title = "Series Title";
        const string oldTitle = "Old Title";
        Manga manga = CreateManga(oldLibrary, title);
        Chapter chapter = AddChapter(manga, "chapter-1.cbz");
        chapter.IsUpscaled = true;
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.AddRange(oldLibrary, currentLibrary);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        // Simulate a library move: the row points at the new library while the upscaled archive
        // still sits under the old library's upscaled root.
        await using (ApplicationDbContext move = await _database.CreateContextAsync(ct))
        {
            Manga tracked = await move
                .MangaSeries.Include(m => m.Chapters)
                .FirstAsync(m => m.Id == manga.Id, ct);
            tracked.Library = currentLibrary;
            tracked.LibraryId = currentLibrary.Id;
            Chapter trackedChapter = tracked.Chapters.Single();
            trackedChapter.RelativePath = ChapterArchivePath.Relative(
                title,
                trackedChapter.FileName
            );
            await move.SaveChangesAsync(ct);
        }

        string oldUpscaledSource = Path.Combine(
            oldLibrary.UpscaledLibraryPath!,
            oldTitle,
            chapter.FileName
        );
        Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledSource)!);
        await File.WriteAllTextAsync(oldUpscaledSource, "upscaled bytes", ct);
        string expectedTarget = Path.Combine(
            currentLibrary.UpscaledLibraryPath!,
            ChapterArchivePath.Relative(title, chapter.FileName)
        );

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(title, "Chapter 1", "1")));
        var counter = new ChaptersSelectCounterInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            counter
        );
        Chapter loadedChapter = await db
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .FirstAsync(c => c.Id == chapter.Id, ct);
        counter.Reset();
        var changer = CreateChanger(db, metadata);

        await changer
            .ApplyMangaTitleToUpscaledAsync(loadedChapter, title, oldUpscaledSource)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        // One full index load for the current library and one for the cross-library source; the
        // move session reuses the combined snapshot instead of reloading both a second time. The
        // remaining chapter selects are the fresh preflight resolution, under-gate row/root
        // validation and dedicated fresh write-context row update.
        Assert.Equal(5, counter.Count);
        Assert.True(File.Exists(expectedTarget));
        Assert.False(File.Exists(oldUpscaledSource));
        Assert.Equal(
            ChapterArchivePath.Relative(title, chapter.FileName),
            loadedChapter.RelativePath
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(oldLibrary.NotUpscaledLibraryPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(currentLibrary.UpscaledLibraryPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ChangeMangaTitle_WithUpscaledChapters_LoadsLibraryIndexOncePerOperation()
    {
        const int chapterCount = 3;
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary("upscaled-rename-count");
        string oldTitle = "Old Title";
        string newTitle = "New Title";
        Manga manga = CreateManga(library, oldTitle);
        var seededChapters = new List<Chapter>(chapterCount);
        for (int i = 0; i < chapterCount; i++)
        {
            Chapter chapter = AddChapter(manga, $"chapter-{i:D2}.cbz");
            chapter.IsUpscaled = true;
            seededChapters.Add(chapter);
        }

        await SeedAsync(library, manga, ct);
        string notRoot = library.NotUpscaledLibraryPath!;
        string upRoot = library.UpscaledLibraryPath!;
        foreach (Chapter chapter in seededChapters)
        {
            string oldOriginal = Path.Combine(notRoot, oldTitle, chapter.FileName);
            string oldUpscaled = Path.Combine(upRoot, oldTitle, chapter.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginal)!);
            Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaled)!);
            await File.WriteAllTextAsync(oldOriginal, "original bytes", ct);
            await File.WriteAllTextAsync(oldUpscaled, "upscaled bytes", ct);
        }

        IMetadataHandlingService metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ => Task.FromResult(new ExtractedMetadata(newTitle, "Chapter 1", "1")));
        ITaskQueue taskQueue = Substitute.For<ITaskQueue>();
        var counter = new ChaptersSelectCounterInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            counter
        );
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        counter.Reset();
        var changer = CreateChanger(db, metadata, taskQueue);

        RenameResult result = await changer
            .ChangeMangaTitle(trackedManga, newTitle, addOldToAlternative: true, ct)
            .WaitAsync(TimeSpan.FromSeconds(60), ct);

        Assert.Equal(RenameResult.Ok, result);
        // One versioned original-archive index load, the fresh chapter-row reload under the held
        // rename gate, and the dedicated fresh write-context transaction row load, independent of
        // the chapter count and of the upscaled reconciliations.
        Assert.Equal(3, counter.Count);
        foreach (Chapter chapter in seededChapters)
        {
            string oldRelative = Path.Combine(oldTitle, chapter.FileName);
            string newRelative = ChapterArchivePath.Relative(newTitle, chapter.FileName);
            Assert.False(File.Exists(Path.Combine(notRoot, oldRelative)));
            Assert.True(File.Exists(Path.Combine(notRoot, newRelative)));
            Assert.False(File.Exists(Path.Combine(upRoot, oldRelative)));
            Assert.True(File.Exists(Path.Combine(upRoot, newRelative)));
        }

        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        Assert.False(LibraryArchiveMutationGate.IsTracked(notRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upRoot));
    }

    private Library CreateLibrary(string name)
    {
        string notUpscaledPath = Path.Combine(_tempDir, $"{name}_not_{Guid.NewGuid():N}");
        string upscaledPath = Path.Combine(_tempDir, $"{name}_up_{Guid.NewGuid():N}");
        Directory.CreateDirectory(notUpscaledPath);
        Directory.CreateDirectory(upscaledPath);
        return new Library
        {
            Name = name,
            NotUpscaledLibraryPath = notUpscaledPath,
            UpscaledLibraryPath = upscaledPath,
        };
    }

    private static Manga CreateManga(Library library, string title) =>
        new()
        {
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
            Chapters = [],
            OtherTitles = [],
        };

    private static Chapter AddChapter(Manga manga, string fileName)
    {
        var chapter = new Chapter
        {
            FileName = fileName,
            RelativePath = Path.Combine(manga.PrimaryTitle, fileName),
            IsUpscaled = false,
            Manga = manga,
        };
        manga.Chapters.Add(chapter);
        return chapter;
    }

    private async Task SeedAsync(Library library, Manga manga, CancellationToken ct)
    {
        await using ApplicationDbContext seed = await _database.CreateContextAsync(ct);
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(ct);
    }

    private static MangaMetadataChanger CreateChanger(
        ApplicationDbContext db,
        IMetadataHandlingService metadata,
        ITaskQueue? taskQueue = null,
        IFileSystem? fileSystem = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddTestUnifiedTaskScheduler();
        return new MangaMetadataChanger(
            metadata,
            db,
            Substitute.For<IDialogService>(),
            Substitute.For<ILogger<MangaMetadataChanger>>(),
            taskQueue ?? Substitute.For<ITaskQueue>(),
            fileSystem ?? new GenericFileSystem(),
            Substitute.For<IChapterChangedNotifier>(),
            Substitute.For<IStringLocalizer<MangaMetadataChanger>>(),
            TestSchedulerFactory.Create(services.BuildServiceProvider())
        );
    }

    private async Task AssertPendingRecoveryCountAsync(
        int libraryId,
        int expectedCount,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<PersistedTask> pending = await verify
            .PersistedTasks.AsNoTracking()
            .Where(t =>
                t.TaskType == nameof(LibraryIntegrityCheckTask)
                && t.Status == PersistedTaskStatus.Pending
            )
            .ToListAsync(ct);
        int count = pending.Count(t =>
            t.Data is LibraryIntegrityCheckTask task && task.LibraryId == libraryId
        );
        Assert.Equal(expectedCount, count);
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal
        );

    private sealed class RecordingProgress(Action<MangaRenameProgress> onReport)
        : IProgress<MangaRenameProgress>
    {
        public void Report(MangaRenameProgress value) => onReport(value);
    }

    private sealed class TransactionCommittedFlagInterceptor : DbTransactionInterceptor
    {
        private int _committed;

        public bool Committed => Volatile.Read(ref _committed) != 0;

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Exchange(ref _committed, 1);
            return Task.CompletedTask;
        }

        public override void TransactionCommitted(
            DbTransaction transaction,
            TransactionEndEventData eventData
        )
        {
            Interlocked.Exchange(ref _committed, 1);
        }
    }

    private sealed class CancelOnSelectAfterCommitInterceptor(
        Func<bool> shouldCancel,
        CancellationTokenSource cts,
        string tableName
    ) : DbCommandInterceptor
    {
        private int _triggered;

        public bool Triggered => Volatile.Read(ref _triggered) != 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            CancelIfMatch(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            CancelIfMatch(command);
            return result;
        }

        private void CancelIfMatch(DbCommand command)
        {
            if (
                !shouldCancel()
                || command.CommandText.IndexOf(tableName, StringComparison.OrdinalIgnoreCase) < 0
                || Interlocked.Exchange(ref _triggered, 1) != 0
            )
            {
                return;
            }

            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
    }

    private sealed class ThrowingSaveChangesInterceptor(
        CancellationTokenSource? cancel,
        Exception? throwInstead
    ) : SaveChangesInterceptor
    {
        private int _triggered;

        public bool Triggered => Volatile.Read(ref _triggered) != 0;

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result
        )
        {
            Trigger();
            return result;
        }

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

            if (cancel is not null)
            {
                cancel.Cancel();
                throw new OperationCanceledException(cancel.Token);
            }

            if (throwInstead is not null)
            {
                throw throwInstead;
            }
        }
    }

    private sealed class FailingMoveFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Func<string, string, bool, bool>? ShouldFailMove { get; set; }

        public void Move(string sourceFileName, string destFileName) =>
            MoveCore(sourceFileName, destFileName, overwrite: false, twoArgument: true);

        public void Move(string sourceFileName, string destFileName, bool overwrite) =>
            MoveCore(sourceFileName, destFileName, overwrite, twoArgument: false);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);

        private void MoveCore(
            string sourceFileName,
            string destFileName,
            bool overwrite,
            bool twoArgument
        )
        {
            if (ShouldFailMove?.Invoke(sourceFileName, destFileName, overwrite) == true)
            {
                throw new IOException("injected move failure");
            }

            if (twoArgument)
            {
                _inner.Move(sourceFileName, destFileName);
            }
            else
            {
                _inner.Move(sourceFileName, destFileName, overwrite);
            }
        }
    }

    private sealed class ChaptersSelectCounterInterceptor : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIfChapterSelect(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            CountIfChapterSelect(command);
            return result;
        }

        private void CountIfChapterSelect(DbCommand command)
        {
            string commandText = command.CommandText.TrimStart();
            if (
                commandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("RelativePath", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
