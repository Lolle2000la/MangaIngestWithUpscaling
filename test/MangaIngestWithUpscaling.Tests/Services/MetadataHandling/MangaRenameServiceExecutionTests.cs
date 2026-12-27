using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.MetadataHandling;

/// <summary>
///     Execution of the journaled whole-manga rename against real CBZ archives: the happy path
///     moves the original (and its upscaled twin), rewrites the ComicInfo Series and commits the
///     title/relative-path change; every injected pre-commit failure and cancellation rolls the
///     filesystem back byte-for-byte; the commit seam drives the commit-then-throw, pre-commit-throw
///     and ambiguous outcomes through the database witness; a failed rollback or a failed backup
///     cleanup preserves the journal for recovery; and a foreign journal is refused before anything
///     is touched.
/// </summary>
public class MangaRenameServiceExecutionTests : IAsyncDisposable
{
    private const string OldTitle = "Old Series";
    private const string TargetTitle = "New Series";
    private const string ChapterFileName = "chapter1.cbz";

    private readonly TestDatabase _database;
    private readonly TestDbContextFactory _factory;

    public MangaRenameServiceExecutionTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        _factory = new TestDbContextFactory(_database);
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private MangaRenameService CreateService(IDeletionMarkerQuery? deletionMarkers = null) =>
        new(
            NullLogger<MangaRenameService>.Instance,
            new GenericFileSystem(),
            new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                new GenericFileSystem()
            ),
            new TaskLockService(_factory, NullLogger<TaskLockService>.Instance),
            _factory,
            deletionMarkers
        );

    private sealed record RenameSeed(
        int LibraryId,
        int MangaId,
        int ChapterId,
        string NotRoot,
        string? UpscaledRoot,
        string OldRelativePath,
        string NewRelativePath,
        string OldOriginalPath,
        string NewOriginalPath,
        string? OldUpscaledPath,
        string? NewUpscaledPath,
        string OriginalBackupPath,
        string? UpscaledBackupPath,
        string JournalPath,
        byte[] OriginalBytes,
        byte[]? UpscaledOriginalBytes
    );

    /// <summary>
    ///     Seeds a library, one manga (<see cref="OldTitle" />) and one chapter with a real CBZ
    ///     archive at its stored relative path, plus an upscaled twin when requested. Returns the
    ///     deterministic artifact paths (new locations, backups, journal) the rename must produce.
    /// </summary>
    private async Task<RenameSeed> SeedAsync(
        string operationId,
        bool withUpscaledTwin,
        CancellationToken ct
    )
    {
        string notRoot = Directory.CreateTempSubdirectory("rename-exec-not-").FullName;
        string? upscaledRoot = withUpscaledTwin
            ? Directory.CreateTempSubdirectory("rename-exec-up-").FullName
            : null;

        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        var library = new Library { Name = "Library", NotUpscaledLibraryPath = notRoot };
        if (upscaledRoot is not null)
        {
            library.UpscaledLibraryPath = upscaledRoot;
        }

        var manga = new Manga { PrimaryTitle = OldTitle, Library = library };
        var chapter = new Chapter
        {
            FileName = ChapterFileName,
            RelativePath = ChapterArchivePath.Relative(OldTitle, ChapterFileName),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);

        string oldOriginalPath = Path.Combine(notRoot, chapter.RelativePath);
        CreateCbz(oldOriginalPath, ["001.png"], ComicInfoXml(OldTitle, "Chapter 1", "1"));
        byte[] originalBytes = await File.ReadAllBytesAsync(oldOriginalPath, ct);

        string? oldUpscaledPath = null;
        byte[]? upscaledOriginalBytes = null;
        if (upscaledRoot is not null)
        {
            oldUpscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
            CreateCbz(oldUpscaledPath, ["001.png"], ComicInfoXml(OldTitle, "Chapter 1", "1"));
            upscaledOriginalBytes = await File.ReadAllBytesAsync(oldUpscaledPath, ct);
        }

        string newRelativePath = ChapterArchivePath.Relative(TargetTitle, ChapterFileName);
        string newOriginalPath = Path.Combine(notRoot, newRelativePath);
        string? newUpscaledPath = upscaledRoot is null
            ? null
            : Path.Combine(upscaledRoot, newRelativePath);

        return new RenameSeed(
            library.Id,
            manga.Id,
            chapter.Id,
            notRoot,
            upscaledRoot,
            chapter.RelativePath,
            newRelativePath,
            oldOriginalPath,
            newOriginalPath,
            oldUpscaledPath,
            newUpscaledPath,
            BuildBackupPath(operationId, chapter.Id, oldOriginalPath, upscaled: false),
            oldUpscaledPath is null
                ? null
                : BuildBackupPath(operationId, chapter.Id, oldUpscaledPath, upscaled: true),
            MangaRenameJournal.JournalPath(notRoot, operationId),
            originalBytes,
            upscaledOriginalBytes
        );
    }

    private static string BuildBackupPath(
        string operationId,
        int chapterId,
        string sourcePath,
        bool upscaled
    )
    {
        string directory = Path.GetDirectoryName(sourcePath)!;
        string extension = Path.GetExtension(sourcePath);
        return Path.Combine(
            directory,
            MangaRenameJournal.BackupFileName(operationId, chapterId, upscaled) + extension
        );
    }

    private static string ComicInfoXml(string? series, string? title, string? number)
    {
        var root = new XElement("ComicInfo");
        if (series is not null)
        {
            root.Add(new XElement("Series", series));
        }

        if (title is not null)
        {
            root.Add(new XElement("Title", title));
        }

        if (number is not null)
        {
            root.Add(new XElement("Number", number));
        }

        return new XDocument(root).ToString(SaveOptions.DisableFormatting);
    }

    private static void CreateCbz(string path, IReadOnlyList<string> pages, string? comicInfoXml)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (string page in pages)
        {
            ZipArchiveEntry entry = archive.CreateEntry(page);
            using Stream entryStream = entry.Open();
            entryStream.Write([1, 2, 3]);
        }

        if (comicInfoXml is not null)
        {
            ZipArchiveEntry entry = archive.CreateEntry("ComicInfo.xml");
            using Stream entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(comicInfoXml));
        }
    }

    private static string ReadComicInfoSeries(string cbzPath)
    {
        using ZipArchive archive = ZipFile.OpenRead(cbzPath);
        ZipArchiveEntry? entry = archive.GetEntry("ComicInfo.xml");
        Assert.NotNull(entry);
        using Stream stream = entry.Open();
        XDocument document = XDocument.Load(stream);
        return (string?)document.Root?.Element("Series") ?? string.Empty;
    }

    private async Task AssertMangaRowAsync(
        RenameSeed seed,
        string expectedPrimaryTitle,
        string expectedChapterRelativePath,
        IReadOnlyList<string> expectedOtherTitles,
        CancellationToken ct
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        Manga manga = await db
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == seed.MangaId, ct);
        Assert.Equal(expectedPrimaryTitle, manga.PrimaryTitle);
        Assert.Equal(
            expectedOtherTitles,
            manga.OtherTitles.Select(t => t.Title).OrderBy(t => t, StringComparer.Ordinal).ToArray()
        );
        Chapter chapter = Assert.Single(manga.Chapters);
        Assert.Equal(expectedChapterRelativePath, chapter.RelativePath);
    }

    private Task AssertCommittedRowAsync(RenameSeed seed, CancellationToken ct) =>
        AssertMangaRowAsync(seed, TargetTitle, seed.NewRelativePath, [OldTitle], ct);

    private Task AssertOldRowAsync(RenameSeed seed, CancellationToken ct) =>
        AssertMangaRowAsync(seed, OldTitle, seed.OldRelativePath, [], ct);

    /// <summary>
    ///     Asserts that no rename journal or backup artifact (or any sibling of either) remains
    ///     under either configured root.
    /// </summary>
    private void AssertNoRenameArtifacts(RenameSeed seed)
    {
        foreach (string? root in new[] { seed.NotRoot, seed.UpscaledRoot })
        {
            if (root is null || !Directory.Exists(root))
            {
                continue;
            }

            foreach (
                string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            )
            {
                string name = Path.GetFileName(path);
                Assert.False(
                    MangaRenameJournal.IsRenameJournalName(name)
                        || MangaRenameJournal.IsRenameBackupName(name),
                    $"a rename artifact was left behind: {path}"
                );
            }
        }
    }

    private static void CleanupRoots(RenameSeed seed)
    {
        if (Directory.Exists(seed.NotRoot))
        {
            Directory.Delete(seed.NotRoot, recursive: true);
        }

        if (seed.UpscaledRoot is not null && Directory.Exists(seed.UpscaledRoot))
        {
            Directory.Delete(seed.UpscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_WithoutUpscaledRoot_RenamesEndToEndAndCleansUp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-plain";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            ProgressInfo progress = new();
            MangaRenameService service = CreateService();
            await service.ExecuteAsync(
                seed.MangaId,
                TargetTitle,
                addOldTitleToOtherTitles: true,
                operationId,
                progress,
                ct
            );

            Assert.Equal("Completed", progress.Phase);
            Assert.True(progress.Total > 0);
            Assert.Equal(progress.Total, progress.Current);

            // The archive moved to the target directory with its ComicInfo Series rewritten.
            Assert.True(File.Exists(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.OldOriginalPath));
            Assert.Equal(TargetTitle, ReadComicInfoSeries(seed.NewOriginalPath));

            // The emptied source directory is gone and no journal/backup artifact remains.
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.OldOriginalPath)));
            Assert.False(File.Exists(seed.JournalPath));
            AssertNoRenameArtifacts(seed);

            // The library mutation gate is released.
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));

            // The database carries the committed rename: target title, old title kept as an
            // alternative, target absent from the alternatives, and the new relative path.
            await AssertCommittedRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_WhenDeletionMarkerCoversTheManga_RefusesWithoutChanges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-deletion-marker";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            // An in-memory deletion marker owns the manga: the rename must refuse before it
            // touches any file, journal or database row.
            DeletionMarkerService markers = new();
            markers.MarkMangaForDeletion(1, seed.MangaId, seed.LibraryId);
            MangaRenameService service = CreateService(markers);

            InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    service.ExecuteAsync(
                        seed.MangaId,
                        TargetTitle,
                        addOldTitleToOtherTitles: true,
                        operationId,
                        new ProgressInfo(),
                        ct
                    )
            );
            Assert.Contains(
                "a deletion marker covers it or one of its chapters",
                thrown.Message,
                StringComparison.Ordinal
            );

            // The archive stayed at its original path and the rows carry the original titles.
            Assert.True(File.Exists(seed.OldOriginalPath));
            Assert.False(File.Exists(seed.NewOriginalPath));
            AssertNoRenameArtifacts(seed);
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_WithUpscaledTwin_RenamesBothSidesAndCleansUp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-twin";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: true, ct);
        try
        {
            ProgressInfo progress = new();
            MangaRenameService service = CreateService();
            await service.ExecuteAsync(
                seed.MangaId,
                TargetTitle,
                addOldTitleToOtherTitles: true,
                operationId,
                progress,
                ct
            );

            Assert.Equal("Completed", progress.Phase);

            // Original side.
            Assert.True(File.Exists(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.OldOriginalPath));
            Assert.Equal(TargetTitle, ReadComicInfoSeries(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.OldOriginalPath)));

            // Upscaled twin side.
            Assert.True(File.Exists(seed.NewUpscaledPath));
            Assert.False(File.Exists(seed.OldUpscaledPath));
            Assert.Equal(TargetTitle, ReadComicInfoSeries(seed.NewUpscaledPath!));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.OldUpscaledPath)));

            Assert.False(File.Exists(seed.JournalPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.UpscaledRoot));
            await AssertCommittedRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Theory]
    [InlineData("mutation:OriginalMetadata:done")]
    [InlineData("mutation:OriginalMove:done")]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_InjectedFailureAtMutationPoint_RollsBackToOriginalState(
        string failurePoint
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-injected";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            Action<string>? previousHook = MangaRenameTestSeams.Hook;
            try
            {
                MangaRenameTestSeams.Hook = point =>
                {
                    if (string.Equals(point, failurePoint, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"injected failure at {point}");
                    }
                };

                MangaRenameService service = CreateService();
                InvalidOperationException exception =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        service.ExecuteAsync(
                            seed.MangaId,
                            TargetTitle,
                            addOldTitleToOtherTitles: true,
                            operationId,
                            new ProgressInfo(),
                            ct
                        )
                    );
                // The injected exception escapes after the rollback completed.
                Assert.Contains("injected failure", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                MangaRenameTestSeams.Hook = previousHook;
            }

            // Exact-byte rollback: the original archive carries its pre-rename bytes again.
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.Equal(OldTitle, ReadComicInfoSeries(seed.OldOriginalPath));

            // No target file, no created directory, no leftover artifacts; the old directory
            // survives with the restored file.
            Assert.False(File.Exists(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));
            Assert.True(Directory.Exists(Path.GetDirectoryName(seed.OldOriginalPath)));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));

            // The database never saw the rename.
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_InjectedFailureAtUpscaledMoveDone_RollsBackBothSides()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-twin-fail";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: true, ct);
        try
        {
            Action<string>? previousHook = MangaRenameTestSeams.Hook;
            try
            {
                MangaRenameTestSeams.Hook = point =>
                {
                    if (
                        string.Equals(point, "mutation:UpscaledMove:done", StringComparison.Ordinal)
                    )
                    {
                        throw new InvalidOperationException($"injected failure at {point}");
                    }
                };

                MangaRenameService service = CreateService();
                InvalidOperationException exception =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        service.ExecuteAsync(
                            seed.MangaId,
                            TargetTitle,
                            addOldTitleToOtherTitles: true,
                            operationId,
                            new ProgressInfo(),
                            ct
                        )
                    );
                Assert.Contains("injected failure", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                MangaRenameTestSeams.Hook = previousHook;
            }

            // Both sides are restored byte-for-byte to their pre-rename state.
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.Equal(OldTitle, ReadComicInfoSeries(seed.OldOriginalPath));
            Assert.False(File.Exists(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));

            Assert.Equal(
                seed.UpscaledOriginalBytes,
                await File.ReadAllBytesAsync(seed.OldUpscaledPath!, ct)
            );
            Assert.Equal(OldTitle, ReadComicInfoSeries(seed.OldUpscaledPath!));
            Assert.False(File.Exists(seed.NewUpscaledPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewUpscaledPath)));

            Assert.True(Directory.Exists(Path.GetDirectoryName(seed.OldOriginalPath)));
            Assert.True(Directory.Exists(Path.GetDirectoryName(seed.OldUpscaledPath)));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            Assert.False(File.Exists(seed.UpscaledBackupPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.UpscaledRoot));
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_CancellationAtOriginalMoveIntent_RollsBackAndThrowsCanceled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-cancel";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            using CancellationTokenSource cts = new();
            Action<string>? previousHook = MangaRenameTestSeams.Hook;
            try
            {
                MangaRenameTestSeams.Hook = point =>
                {
                    if (
                        string.Equals(
                            point,
                            "mutation:OriginalMove:intent",
                            StringComparison.Ordinal
                        )
                    )
                    {
                        cts.Cancel();
                    }
                };

                MangaRenameService service = CreateService();
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    service.ExecuteAsync(
                        seed.MangaId,
                        TargetTitle,
                        addOldTitleToOtherTitles: true,
                        operationId,
                        new ProgressInfo(),
                        cts.Token
                    )
                );
            }
            finally
            {
                MangaRenameTestSeams.Hook = previousHook;
            }

            // The rewrite had completed but the move never ran: rollback restores the backup
            // bytes over the rewritten file and removes the created directory.
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.Equal(OldTitle, ReadComicInfoSeries(seed.OldOriginalPath));
            Assert.False(File.Exists(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));
            Assert.True(Directory.Exists(Path.GetDirectoryName(seed.OldOriginalPath)));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_CancellationRequestedBeforeCommit_WinsTheRaceAndRollsBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-race";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            ProgressInfo progress = new();
            bool cancelAccepted = false;
            Action<string>? previousHook = MangaRenameTestSeams.Hook;
            try
            {
                MangaRenameTestSeams.Hook = point =>
                {
                    if (string.Equals(point, "phase:Committing", StringComparison.Ordinal))
                    {
                        // A cancel requested before the non-cancellable phase is entered wins the
                        // race: TryEnterNonCancellablePhase must refuse.
                        cancelAccepted = progress.TryRequestCancellation();
                    }
                };

                MangaRenameService service = CreateService();
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    service.ExecuteAsync(
                        seed.MangaId,
                        TargetTitle,
                        addOldTitleToOtherTitles: true,
                        operationId,
                        progress,
                        ct
                    )
                );
            }
            finally
            {
                MangaRenameTestSeams.Hook = previousHook;
            }

            Assert.True(cancelAccepted);
            Assert.True(progress.CancellationRequested);
            Assert.False(progress.IsFinalizing);

            // No commit happened: the filesystem is rolled back and the database is untouched.
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.False(File.Exists(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_CancellationRequestedDuringFinalize_IsRefusedAndCommitCompletes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-finalize-wins";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            ProgressInfo progress = new();
            bool cancelRefused = false;
            Func<MangaRenameCommitFaultContext, Task>? previousCommitFault =
                MangaRenameTestSeams.CommitFault;
            try
            {
                MangaRenameTestSeams.CommitFault = _ =>
                {
                    // The task already won the non-cancellable phase: a cancel requested now must
                    // be refused and the commit must still complete.
                    cancelRefused = !progress.TryRequestCancellation();
                    return Task.CompletedTask;
                };

                MangaRenameService service = CreateService();
                await service.ExecuteAsync(
                    seed.MangaId,
                    TargetTitle,
                    addOldTitleToOtherTitles: true,
                    operationId,
                    progress,
                    ct
                );
            }
            finally
            {
                MangaRenameTestSeams.CommitFault = previousCommitFault;
            }

            Assert.True(cancelRefused);
            Assert.True(progress.IsFinalizing);
            Assert.Equal("Completed", progress.Phase);

            await AssertCommittedRowAsync(seed, ct);
            Assert.True(File.Exists(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.OldOriginalPath));
            Assert.Equal(TargetTitle, ReadComicInfoSeries(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_RollbackFailure_PreservesArtifactsThenRecoveryCompletesRequestedRollback()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-rb-fail";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        string rollbackPoint = $"rollback:chapter:{seed.ChapterId}";
        MangaRenameService service = CreateService();
        try
        {
            Action<string>? previousHook = MangaRenameTestSeams.Hook;
            try
            {
                MangaRenameTestSeams.Hook = point =>
                {
                    if (
                        string.Equals(point, "mutation:OriginalMove:done", StringComparison.Ordinal)
                    )
                    {
                        throw new InvalidOperationException("injected pre-commit failure");
                    }

                    if (string.Equals(point, rollbackPoint, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("injected rollback failure");
                    }
                };

                InvalidOperationException exception =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        service.ExecuteAsync(
                            seed.MangaId,
                            TargetTitle,
                            addOldTitleToOtherTitles: true,
                            operationId,
                            new ProgressInfo(),
                            ct
                        )
                    );
                // The loud rollback failure replaces the injected pre-commit failure.
                Assert.Contains("did not complete", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                MangaRenameTestSeams.Hook = previousHook;
            }

            // The journal and its backup are preserved with the rollback request recorded.
            Assert.True(File.Exists(seed.JournalPath));
            Assert.True(File.Exists(seed.OriginalBackupPath));
            MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(
                seed.JournalPath,
                ct
            );
            Assert.Equal(MangaRenameJournalReadStatus.Valid, read.Status);
            Assert.True(read.Record!.RollbackRequested);

            // The chapter rollback never ran: the file still sits at its new path.
            Assert.True(File.Exists(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.OldOriginalPath));
            await AssertOldRowAsync(seed, ct);

            // Recovery routes the requested rollback (the journal recorded RollbackRequested) to
            // completion instead of re-running the rename.
            await service.RecoverPendingJournalsAsync(ct);
            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            Assert.Equal(new[] { operationId }, result.RolledBackRequestedOperationIds);
            Assert.Empty(result.RolledBackForRetryOperationIds);
            Assert.Empty(result.Failures);

            // The rollback now completes: files restored, artifacts gone.
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.False(File.Exists(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            AssertNoRenameArtifacts(seed);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_CommitThenThrow_WitnessesCommittedStateAndFinalizesForward()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-commit-throw";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            Func<MangaRenameCommitFaultContext, Task>? previousCommitFault =
                MangaRenameTestSeams.CommitFault;
            try
            {
                MangaRenameTestSeams.CommitFault = async fault =>
                {
                    // A commit that reached the database and then failed: the fresh-context
                    // witness must prove the committed state and finalize forward.
                    await fault.Transaction.CommitAsync(CancellationToken.None);
                    throw new InvalidOperationException("injected post-commit failure");
                };

                MangaRenameService service = CreateService();
                ProgressInfo progress = new();
                await service.ExecuteAsync(
                    seed.MangaId,
                    TargetTitle,
                    addOldTitleToOtherTitles: true,
                    operationId,
                    progress,
                    ct
                );
                Assert.Equal("Completed", progress.Phase);
            }
            finally
            {
                MangaRenameTestSeams.CommitFault = previousCommitFault;
            }

            await AssertCommittedRowAsync(seed, ct);
            Assert.True(File.Exists(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.OldOriginalPath));
            Assert.Equal(TargetTitle, ReadComicInfoSeries(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_ThrowBeforeCommit_RollsBackFilesystemAndThrows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-precommit-throw";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            Func<MangaRenameCommitFaultContext, Task>? previousCommitFault =
                MangaRenameTestSeams.CommitFault;
            try
            {
                MangaRenameTestSeams.CommitFault = _ =>
                    throw new InvalidOperationException("injected pre-commit failure");

                MangaRenameService service = CreateService();
                InvalidOperationException exception =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        service.ExecuteAsync(
                            seed.MangaId,
                            TargetTitle,
                            addOldTitleToOtherTitles: true,
                            operationId,
                            new ProgressInfo(),
                            ct
                        )
                    );
                Assert.Contains("database commit", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                MangaRenameTestSeams.CommitFault = previousCommitFault;
            }

            // The database witness proved the pre-commit state, so the filesystem rolled back.
            await AssertOldRowAsync(seed, ct);
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.Equal(OldTitle, ReadComicInfoSeries(seed.OldOriginalPath));
            Assert.False(File.Exists(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));
            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            AssertNoRenameArtifacts(seed);
            Assert.False(LibraryArchiveMutationGate.IsTracked(seed.NotRoot));
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_AmbiguousCommitState_FailsClosedWithoutTouchingFilesystem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-ambiguous";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            Func<MangaRenameCommitFaultContext, Task>? previousCommitFault =
                MangaRenameTestSeams.CommitFault;
            try
            {
                MangaRenameTestSeams.CommitFault = async fault =>
                {
                    // Discard the staged commit, then move the row to a third title: the witness
                    // can prove neither the old nor the target state.
                    await fault.Transaction.RollbackAsync(CancellationToken.None);
                    await using ApplicationDbContext fresh = await _database.CreateContextAsync(
                        CancellationToken.None
                    );
                    Manga manga = await fresh.MangaSeries.SingleAsync(
                        m => m.Id == fault.Operation.MangaId,
                        CancellationToken.None
                    );
                    manga.PrimaryTitle = "Third Title";
                    await fresh.SaveChangesAsync(CancellationToken.None);
                    throw new InvalidOperationException("injected ambiguous commit");
                };

                MangaRenameService service = CreateService();
                InvalidOperationException exception =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        service.ExecuteAsync(
                            seed.MangaId,
                            TargetTitle,
                            addOldTitleToOtherTitles: true,
                            operationId,
                            new ProgressInfo(),
                            ct
                        )
                    );
                Assert.Contains("ambiguous", exception.Message, StringComparison.Ordinal);
            }
            finally
            {
                MangaRenameTestSeams.CommitFault = previousCommitFault;
            }

            // Fail closed: the journal and backups are preserved and the filesystem is NOT rolled
            // back (the files stay at their moved, rewritten locations).
            await using (ApplicationDbContext db = await _database.CreateContextAsync(ct))
            {
                Manga row = await db
                    .MangaSeries.AsNoTracking()
                    .SingleAsync(m => m.Id == seed.MangaId, ct);
                Assert.Equal("Third Title", row.PrimaryTitle);
            }

            Assert.True(File.Exists(seed.JournalPath));
            Assert.True(File.Exists(seed.OriginalBackupPath));
            Assert.True(File.Exists(seed.NewOriginalPath));
            Assert.Equal(TargetTitle, ReadComicInfoSeries(seed.NewOriginalPath));
            Assert.False(File.Exists(seed.OldOriginalPath));
            Assert.True(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_BackupDeleteFailureDuringFinalize_KeepsJournalAndRecoveryCompletesCleanup()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-seal";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        string oldSeriesDirectory = Path.GetDirectoryName(seed.OldOriginalPath)!;
        bool sealHeld = false;
        UnixFileMode originalMode = default;
        if (!OperatingSystem.IsWindows())
        {
            originalMode = File.GetUnixFileMode(oldSeriesDirectory);
        }

        try
        {
            ProgressInfo progress = new();
            MangaRenameService service = CreateService();
            Action<string>? previousHook = MangaRenameTestSeams.Hook;
            bool firstFinalizeFailed;
            try
            {
                MangaRenameTestSeams.Hook = point =>
                {
                    if (
                        string.Equals(point, "phase:Committing", StringComparison.Ordinal)
                        && !OperatingSystem.IsWindows()
                    )
                    {
                        // Seal the backup's directory after the moves: the committed finalization
                        // can then no longer delete the backup artifact.
                        File.SetUnixFileMode(
                            oldSeriesDirectory,
                            UnixFileMode.UserRead | UnixFileMode.UserExecute
                        );
                        sealHeld = true;
                    }
                };

                Exception? failure = await Record.ExceptionAsync(() =>
                    service.ExecuteAsync(
                        seed.MangaId,
                        TargetTitle,
                        addOldTitleToOtherTitles: true,
                        operationId,
                        progress,
                        ct
                    )
                );

                // A root account (CAP_DAC_OVERRIDE) defeats the seal, so the failure path is only
                // asserted while the backup genuinely survived.
                firstFinalizeFailed = sealHeld && File.Exists(seed.OriginalBackupPath);
                if (firstFinalizeFailed)
                {
                    InvalidOperationException exception = Assert.IsType<InvalidOperationException>(
                        failure
                    );
                    Assert.Contains("backup", exception.Message, StringComparison.Ordinal);
                    Assert.True(File.Exists(seed.JournalPath));
                    Assert.True(File.Exists(seed.OriginalBackupPath));
                    await AssertCommittedRowAsync(seed, ct);
                    Assert.True(File.Exists(seed.NewOriginalPath));
                }
                else
                {
                    Assert.Null(failure);
                    await AssertCommittedRowAsync(seed, ct);
                    Assert.False(File.Exists(seed.JournalPath));
                    Assert.False(File.Exists(seed.OriginalBackupPath));
                }
            }
            finally
            {
                MangaRenameTestSeams.Hook = previousHook;
                if (!OperatingSystem.IsWindows() && sealHeld)
                {
                    File.SetUnixFileMode(oldSeriesDirectory, originalMode);
                }
            }

            // Recovery witnesses the committed rename and completes the leftover cleanup.
            await service.RecoverPendingJournalsAsync(ct);
            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            Assert.Empty(result.Failures);
            if (firstFinalizeFailed)
            {
                Assert.Equal(new[] { operationId }, result.CompletedOperationIds);
            }
            else
            {
                Assert.Empty(result.CompletedOperationIds);
            }

            Assert.False(File.Exists(seed.JournalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            Assert.False(Directory.Exists(oldSeriesDirectory));
            AssertNoRenameArtifacts(seed);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExecuteAsync_ExistingJournalWithForeignPath_RefusesWithoutTouchingAnything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-foreign";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        string outsideDirectory = Directory.CreateTempSubdirectory("rename-exec-outside-").FullName;
        try
        {
            string outsidePath = Path.Combine(outsideDirectory, "Chapter 1.cbz");
            await File.WriteAllTextAsync(outsidePath, "foreign-bytes", ct);

            // A valid journal whose chapter source path points OUTSIDE the configured library root
            // (a sibling of the root, not a descendant of it): ExecuteAsync must refuse before
            // touching any file and leave the journal, the foreign file and the database alone.
            var record = new MangaRenameJournalRecord
            {
                OperationId = operationId,
                MangaId = seed.MangaId,
                LibraryId = seed.LibraryId,
                NotUpscaledRoot = seed.NotRoot,
                UpscaledRoot = null,
                OldTitle = OldTitle,
                TargetTitle = TargetTitle,
                Phase = MangaRenameJournalPhase.Committing,
                RollbackRequested = false,
                Chapters =
                [
                    new MangaRenameJournalChapterEntry
                    {
                        ChapterId = seed.ChapterId,
                        FileName = ChapterFileName,
                        OldRelativePath = seed.OldRelativePath,
                        NewRelativePath = seed.NewRelativePath,
                        OldOriginalFullPath = outsidePath,
                        NewOriginalFullPath = seed.NewOriginalPath,
                        OriginalBackupPath = seed.OriginalBackupPath,
                        Actions =
                        [
                            MangaRenameJournalAction.BackupCreated,
                            MangaRenameJournalAction.OriginalMoved,
                        ],
                    },
                ],
            };
            await MangaRenameJournal.WriteAsync(seed.JournalPath, record, ct);
            byte[] journalBytes = await File.ReadAllBytesAsync(seed.JournalPath, ct);

            MangaRenameService service = CreateService();
            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    service.ExecuteAsync(
                        seed.MangaId,
                        TargetTitle,
                        addOldTitleToOtherTitles: true,
                        operationId,
                        new ProgressInfo(),
                        ct
                    )
                );
            Assert.Contains("not strictly under", exception.Message, StringComparison.Ordinal);

            // Nothing was touched.
            Assert.Equal(journalBytes, await File.ReadAllBytesAsync(seed.JournalPath, ct));
            Assert.Equal("foreign-bytes", await File.ReadAllTextAsync(outsidePath, ct));
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.False(File.Exists(seed.NewOriginalPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(seed.NewOriginalPath)));
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            Directory.Delete(outsideDirectory, recursive: true);
            CleanupRoots(seed);
        }
    }

    /// <summary>
    ///     Writes the journal a rename would have left behind if the process crashed while the
    ///     backup of the single seeded chapter was still being copied: no mutation intent and no
    ///     completion action were durably recorded.
    /// </summary>
    private static async Task WriteCrashedMidBackupJournalAsync(
        RenameSeed seed,
        string operationId,
        CancellationToken ct
    )
    {
        MangaRenameJournalFingerprint originalFingerprint =
            await MangaRenameJournal.ComputeFingerprintAsync(seed.OldOriginalPath, ct)
            ?? throw new InvalidOperationException("original fingerprint");
        var record = new MangaRenameJournalRecord
        {
            OperationId = operationId,
            MangaId = seed.MangaId,
            LibraryId = seed.LibraryId,
            NotUpscaledRoot = seed.NotRoot,
            UpscaledRoot = null,
            OldTitle = OldTitle,
            TargetTitle = TargetTitle,
            Phase = MangaRenameJournalPhase.Prepared,
            RollbackRequested = false,
            Chapters =
            [
                new MangaRenameJournalChapterEntry
                {
                    ChapterId = seed.ChapterId,
                    FileName = ChapterFileName,
                    OldRelativePath = seed.OldRelativePath,
                    NewRelativePath = seed.NewRelativePath,
                    OldOriginalFullPath = seed.OldOriginalPath,
                    NewOriginalFullPath = seed.NewOriginalPath,
                    OriginalBackupPath = seed.OriginalBackupPath,
                    OriginalBackupFingerprint = originalFingerprint,
                    Actions = [],
                },
            ],
        };
        await MangaRenameJournal.WriteAsync(seed.JournalPath, record, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_PartialBackupWithoutMutationIntent_RollsBackAndCleansUp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-partial-backup";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            // A crash mid-backup-copy left a truncated backup file at the deterministic path,
            // with no mutation intent journaled; the original archive is still untouched.
            await File.WriteAllBytesAsync(
                seed.OriginalBackupPath,
                seed.OriginalBytes.AsSpan(0, seed.OriginalBytes.Length / 2).ToArray(),
                ct
            );
            await WriteCrashedMidBackupJournalAsync(seed, operationId, ct);

            MangaRenameService service = CreateService();
            await service.RecoverPendingJournalsAsync(ct);

            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            // An interrupted journal (no requested rollback) is rolled back FOR RETRY.
            Assert.Equal(new[] { operationId }, result.RolledBackForRetryOperationIds);
            Assert.Empty(result.Failures);

            // The destination already carries the recorded pre-rewrite bytes, so the partial
            // backup never blocks the rollback: the original survives byte-for-byte and the
            // partial backup and journal are cleaned up.
            Assert.Equal(
                seed.OriginalBytes,
                await File.ReadAllBytesAsync(seed.OldOriginalPath, ct)
            );
            Assert.Equal(OldTitle, ReadComicInfoSeries(seed.OldOriginalPath));
            Assert.False(File.Exists(seed.OriginalBackupPath));
            Assert.False(File.Exists(seed.JournalPath));
            AssertNoRenameArtifacts(seed);
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoverPendingJournals_PartialBackupWithUnknownDestinationBytes_FailsClosedPreservingArtifacts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string operationId = "op-exec-partial-backup-unknown";
        RenameSeed seed = await SeedAsync(operationId, withUpscaledTwin: false, ct);
        try
        {
            // The same mid-backup crash, but the destination now carries bytes that match
            // neither the recorded pre-rewrite fingerprint nor any recorded mutation intent:
            // the rollback state is genuinely ambiguous and must fail closed. The journal is
            // written FIRST so its recorded backup fingerprint is the untouched original's.
            await WriteCrashedMidBackupJournalAsync(seed, operationId, ct);
            byte[] unknownBytes = "unknown-bytes"u8.ToArray();
            await File.WriteAllBytesAsync(seed.OldOriginalPath, unknownBytes, ct);
            await File.WriteAllBytesAsync(
                seed.OriginalBackupPath,
                seed.OriginalBytes.AsSpan(0, seed.OriginalBytes.Length / 2).ToArray(),
                ct
            );

            MangaRenameService service = CreateService();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.RecoverPendingJournalsAsync(ct)
            );

            MangaRenameRecoveryResult result = service.LastRecoveryResult;
            MangaRenameRecoveryFailure failure = Assert.Single(result.Failures);
            Assert.Equal(operationId, failure.OperationId);

            // Fail closed: everything is preserved and the ambiguous destination is untouched.
            Assert.True(File.Exists(seed.JournalPath));
            Assert.True(File.Exists(seed.OriginalBackupPath));
            Assert.Equal(unknownBytes, await File.ReadAllBytesAsync(seed.OldOriginalPath, ct));
            await AssertOldRowAsync(seed, ct);
        }
        finally
        {
            CleanupRoots(seed);
        }
    }
}
