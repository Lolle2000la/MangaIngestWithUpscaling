using System.IO.Compression;
using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins how <see cref="ChapterMergeCoordinator" /> publishes a merged chapter it extends: the
///     staging file must live beside the chapter so the swap is a rename.
/// </summary>
public class ChapterMergeCoordinatorPublishTests : IDisposable
{
    private readonly string _libraryRoot;
    private readonly string _seriesDir;
    private readonly string _mergedPath;
    private readonly string _newPartPath;
    private readonly Library _library;

    public ChapterMergeCoordinatorPublishTests()
    {
        _libraryRoot = Path.Combine(
            Path.GetTempPath(),
            "merge_publish_test_" + Guid.NewGuid().ToString("N")[..8]
        );
        _seriesDir = Path.Combine(_libraryRoot, "Test Manga");
        Directory.CreateDirectory(_seriesDir);
        _mergedPath = Path.Combine(_seriesDir, "Chapter 12.cbz");
        _newPartPath = Path.Combine(_seriesDir, "Chapter 13.cbz");
        _library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = _libraryRoot,
            UpscaledLibraryPath = Path.Combine(_libraryRoot, "upscaled"),
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_libraryRoot))
        {
            Directory.Delete(_libraryRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_PublishesFromASiblingTempBesideTheChapter()
    {
        CreateChapter(_mergedPath, "0001.png", "0002.png");
        CreateChapter(_newPartPath, "0001.png", "0002.png");
        var moves = new List<(string Source, string Destination)>();
        ChapterMergeCoordinator coordinator = CreateCoordinator(CreateRecordingFileSystem(moves));

        await InvokeAddPartsAsync(coordinator);

        (string source, string destination) = Assert.Single(moves, move =>
            move.Destination == _mergedPath
        );
        // A staging file under the system temp directory makes the publish a cross-device copy that
        // rewrites the chapter in place; beside the chapter it is a rename.
        Assert.Equal(_seriesDir, Path.GetDirectoryName(source));
        Assert.StartsWith(".Chapter 12.merge.", Path.GetFileName(source));
        Assert.EndsWith(".tmp", source, StringComparison.Ordinal);

        // The previous merged archive is preserved recoverably as a durable backup before publish;
        // a failed publish can restore it. This legacy append primitive finishes its publish without
        // a database commit, so it removes the backup and journal after a successful publish.
        (string backupSource, string backupDestination) = Assert.Single(moves, move =>
            move.Destination != _mergedPath
        );
        Assert.Equal(_mergedPath, backupSource);
        Assert.Equal(_seriesDir, Path.GetDirectoryName(backupDestination));
        Assert.StartsWith(
            TempSiblingPath.BackupSafetyPrefix,
            Path.GetFileName(backupDestination),
            StringComparison.Ordinal
        );
        Assert.False(File.Exists(backupDestination));
        AssertNoTempSibling();
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_libraryRoot));

        using var archive = ZipFile.OpenRead(_mergedPath);
        Assert.Equal(
            ["0001.png", "0002.png", "0003.png", "0004.png"],
            archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
        );
        // The new part's pages were copied into the merged archive. Its file is only deleted by the
        // caller after the database save succeeds, so it still exists here.
        Assert.True(File.Exists(_newPartPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_ReclaimsAStaleTempBesideTheChapter()
    {
        CreateChapter(_mergedPath, "0001.png");
        CreateChapter(_newPartPath, "0001.png");
        string stale = Path.Combine(_seriesDir, ".Chapter 12.splits.abcd0123.cbz.tmp");
        await File.WriteAllTextAsync(
            stale,
            "half a chapter",
            TestContext.Current.CancellationToken
        );
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));
        ChapterMergeCoordinator coordinator = CreateCoordinator(
            CreateRecordingFileSystem(new List<(string, string)>())
        );

        await InvokeAddPartsAsync(coordinator);

        Assert.False(File.Exists(stale));
        AssertNoTempSibling();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        CreateChapter(_mergedPath, "0001.png");
        CreateChapter(_newPartPath, "0001.png");
        byte[] before = File.ReadAllBytes(_mergedPath);
        ChapterMergeCoordinator coordinator = CreateCoordinator(
            CreateRecordingFileSystem(new List<(string, string)>())
        );
        using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
            _mergedPath,
            TestContext.Current.CancellationToken
        );

        Task merge = Task.Run(
            () => InvokeAddPartsAsync(coordinator),
            TestContext.Current.CancellationToken
        );

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        // It must sit behind the gate rather than publishing its own copy over the chapter.
        Assert.False(merge.IsCompleted);
        Assert.Equal(before, File.ReadAllBytes(_mergedPath));

        held.Dispose();
        await merge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        using var archive = ZipFile.OpenRead(_mergedPath);
        Assert.Equal(2, archive.Entries.Count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhenAnotherRewriteHoldsTheNewPartSourceGate_WaitsForTheGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(_mergedPath, "0001.png");
        CreateChapter(_newPartPath, "0001.png");
        byte[] before = await File.ReadAllBytesAsync(_mergedPath, ct);
        ChapterMergeCoordinator coordinator = CreateCoordinator(
            CreateRecordingFileSystem(new List<(string, string)>())
        );
        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [_newPartPath],
            ct
        );

        Task merge = Task.Run(
            () => InvokeAddPartsAsync(coordinator),
            TestContext.Current.CancellationToken
        );
        await ChapterArchiveWriteGate
            .WaitForReferencesAtLeastAsync([_newPartPath], expected: 2, ct)
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.False(merge.IsCompleted);
        Assert.Equal(before, await File.ReadAllBytesAsync(_mergedPath, ct));

        held.Dispose();
        await merge.WaitAsync(TimeSpan.FromSeconds(30), ct);
        using var archive = ZipFile.OpenRead(_mergedPath);
        Assert.Equal(2, archive.Entries.Count);
        Assert.True(File.Exists(_newPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_libraryRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhenProtectedMergedPathAliasesAnotherOriginal_RefusesAndPreserves()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CreateChapter(_newPartPath, "0001.png");
        string otherOriginalPath = Path.Combine(_seriesDir, "Other.cbz");
        CreateChapter(otherOriginalPath, "0001.png");
        byte[] otherBefore = File.ReadAllBytes(otherOriginalPath);
        try
        {
            File.CreateSymbolicLink(_mergedPath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        byte[] mergedBefore = File.ReadAllBytes(_mergedPath);
        Chapter chapter = CreateChapterEntity(_mergedPath, "Test Manga");
        OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex(
            [
                new OriginalArchiveEntry(chapter.Id, _mergedPath),
                new OriginalArchiveEntry(chapter.Id + 1, otherOriginalPath),
            ],
            ChapterMergeMutationTestSupport.Roots(_library)
        );
        ChapterMergeCoordinator coordinator = CreateCoordinator(
            CreateRecordingFileSystem(new List<(string, string)>())
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InvokeAddPartsAsync(coordinator, chapter, protectedOriginals: index)
        );

        Assert.Equal(mergedBefore, File.ReadAllBytes(_mergedPath));
        Assert.Equal(otherBefore, File.ReadAllBytes(otherOriginalPath));
        Assert.Empty(Directory.GetFiles(_seriesDir, TempSiblingPath.BackupSafetyPrefix + "*"));
        AssertNoTempSibling();
        Assert.True(File.Exists(_newPartPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhenIndexBecomesStaleWhileWaitingForGate_RefusesWithoutOverwriting()
    {
        CreateChapter(_mergedPath, "0001.png");
        CreateChapter(_newPartPath, "0001.png");
        byte[] before = File.ReadAllBytes(_mergedPath);
        Chapter chapter = CreateChapterEntity(_mergedPath, "Test Manga");
        OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex(
            [new OriginalArchiveEntry(chapter.Id, _mergedPath)],
            ChapterMergeMutationTestSupport.Roots(_library)
        );
        ChapterMergeCoordinator coordinator = CreateCoordinator(
            CreateRecordingFileSystem(new List<(string, string)>())
        );
        using IDisposable held = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [_mergedPath],
            TestContext.Current.CancellationToken
        );

        Task merge = Task.Run(
            () => InvokeAddPartsAsync(coordinator, chapter, protectedOriginals: index),
            TestContext.Current.CancellationToken
        );
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        Assert.False(merge.IsCompleted);

        // The index goes stale while the merge sits behind the gate; the in-lock re-evaluation must
        // reload (here impossible without a database) and refuse rather than overwrite the chapter.
        index.Invalidate();
        held.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            merge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
        );
        Assert.Equal(before, File.ReadAllBytes(_mergedPath));
        Assert.Empty(Directory.GetFiles(_seriesDir, TempSiblingPath.BackupSafetyPrefix + "*"));
        AssertNoTempSibling();
        Assert.True(File.Exists(_newPartPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhileLibraryMutationHoldsTheGate_WaitsAndAdvancesVersionOnCompletion()
    {
        CreateChapter(_mergedPath, "0001.png");
        CreateChapter(_newPartPath, "0001.png");
        byte[] before = File.ReadAllBytes(_mergedPath);
        ChapterMergeCoordinator coordinator = CreateCoordinator(
            CreateRecordingFileSystem(new List<(string, string)>())
        );
        string?[] roots = ChapterMergeMutationTestSupport.Roots(_library);
        long versionBefore = MutationGateTestSupport.Version(roots);
        using LibraryArchiveMutationBatchHolder holder =
            await LibraryArchiveMutationBatchHolder.AcquireAsync(
                roots,
                TestContext.Current.CancellationToken
            );

        Task merge = Task.Run(
            () => InvokeAddPartsAsync(coordinator),
            TestContext.Current.CancellationToken
        );
        await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
            _libraryRoot,
            expected: 2,
            TestContext.Current.CancellationToken
        );

        Assert.False(merge.IsCompleted);
        Assert.Equal(before, File.ReadAllBytes(_mergedPath));

        holder.Dispose();
        await merge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_libraryRoot));
        using var archive = ZipFile.OpenRead(_mergedPath);
        Assert.Equal(2, archive.Entries.Count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhenProtectedIndexIsPreEpoch_RefusesWithoutOverwritingOrBumping()
    {
        CreateChapter(_mergedPath, "0001.png");
        CreateChapter(_newPartPath, "0001.png");
        byte[] before = File.ReadAllBytes(_mergedPath);
        Chapter chapter = CreateChapterEntity(_mergedPath, "Test Manga");
        string?[] roots = ChapterMergeMutationTestSupport.Roots(_library);
        OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex(
            [new OriginalArchiveEntry(chapter.Id, _mergedPath)],
            roots
        );
        // A completed library-wide mutation predates the snapshot.
        using (LibraryMutationBatch epoch = LibraryArchiveMutationGate.AcquireBatch(roots))
        {
            epoch.MarkMutationStarting();
        }
        long versionBefore = MutationGateTestSupport.Version(roots);
        ChapterMergeCoordinator coordinator = CreateCoordinator(
            CreateRecordingFileSystem(new List<(string, string)>())
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InvokeAddPartsAsync(coordinator, chapter, protectedOriginals: index)
        );

        Assert.Equal(before, File.ReadAllBytes(_mergedPath));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
        Assert.Empty(Directory.GetFiles(_seriesDir, TempSiblingPath.BackupSafetyPrefix + "*"));
        AssertNoTempSibling();
        Assert.True(File.Exists(_newPartPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhenBackupMoveFailsAfterTempWrite_AdvancesVersionAndPreservesDestination()
    {
        CreateChapter(_mergedPath, "0001.png");
        CreateChapter(_newPartPath, "0001.png");
        byte[] before = File.ReadAllBytes(_mergedPath);
        string?[] roots = ChapterMergeMutationTestSupport.Roots(_library);
        long versionBefore = MutationGateTestSupport.Version(roots);
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(f => f.Move(_mergedPath, Arg.Any<string>(), Arg.Any<bool>()))
            .Do(_ => throw new IOException("injected backup failure"));
        ChapterMergeCoordinator coordinator = CreateCoordinator(fileSystem);

        await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeAddPartsAsync(coordinator));

        Assert.Equal(before, File.ReadAllBytes(_mergedPath));
        Assert.Equal(
            versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
            MutationGateTestSupport.Version(roots)
        );
        Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(_libraryRoot));
        AssertNoTempSibling();
        Assert.True(File.Exists(_newPartPath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_WhenPublishFailsAfterBackup_RollsBackWithoutDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CreateChapter(_mergedPath, "0001.png", "0002.png");
        CreateChapter(_newPartPath, "0001.png");
        byte[] before = await File.ReadAllBytesAsync(_mergedPath, ct);
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(f => f.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
            {
                string source = call.ArgAt<string>(0);
                string destination = call.ArgAt<string>(1);
                if (
                    string.Equals(destination, _mergedPath, StringComparison.Ordinal)
                    && source.Contains(".merge.", StringComparison.Ordinal)
                )
                {
                    throw new IOException("injected publish failure after backup");
                }

                File.Move(source, destination, call.ArgAt<bool>(2));
            });
        ChapterMergeCoordinator coordinator = CreateCoordinator(fileSystem);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InvokeAddPartsAsync(coordinator).WaitAsync(TimeSpan.FromSeconds(5), ct)
        );

        Assert.Equal(before, await File.ReadAllBytesAsync(_mergedPath, ct));
        Assert.True(File.Exists(_newPartPath));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(_libraryRoot));
        Assert.Empty(Directory.GetFiles(_seriesDir, TempSiblingPath.BackupSafetyPrefix + "*"));
        AssertNoTempSibling();
        Assert.Equal(0, ChapterArchiveWriteGate.ReferencesFor(_mergedPath));
        Assert.False(ChapterArchiveWriteGate.IsTracked(_mergedPath));
    }

    private sealed class LibraryArchiveMutationBatchHolder : IDisposable
    {
        private readonly LibraryMutationBatch _batch;

        private LibraryArchiveMutationBatchHolder(LibraryMutationBatch batch) => _batch = batch;

        public static async Task<LibraryArchiveMutationBatchHolder> AcquireAsync(
            IEnumerable<string?> roots,
            CancellationToken cancellationToken
        ) => new(await LibraryArchiveMutationGate.AcquireBatchAsync(roots, cancellationToken));

        public void Dispose() => _batch.Dispose();
    }

    private ChapterMergeCoordinator CreateCoordinator(IFileSystem fileSystem) =>
        new(
            null!,
            Substitute.For<IChapterPartMerger>(),
            Substitute.For<IChapterMergeUpscaleTaskManager>(),
            Substitute.For<ITaskQueue>(),
            Substitute.For<IMetadataHandlingService>(),
            fileSystem,
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            Substitute.For<ILogger<ChapterMergeCoordinator>>(),
            TestSchedulerFactory.CreateSubstitute()
        );

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AddPartsToExistingMergedChapter_PublishesToTheChaptersStoredPath_NotOneRebuiltFromTheTitle()
    {
        // A title the escaper rewrites, with the chapter stored unescaped — the shape the integrity
        // checker's repair writes (LibraryIntegrityChecker.MoveOrphanedOriginalFileToCorrectLocation
        // combines the raw title). The revert gates on the stored path, so the merge must publish to
        // the same string or the two gates cover different files.
        const string title = "Fate/stay night";
        string escapedTitle = PathEscaper.EscapeFileName(title);
        Assert.NotEqual(title, escapedTitle);

        string storedSeriesDir = Path.Combine(_libraryRoot, title);
        Directory.CreateDirectory(storedSeriesDir);
        Directory.CreateDirectory(Path.Combine(_libraryRoot, escapedTitle));
        string mergedPath = Path.Combine(storedSeriesDir, "Chapter 12.cbz");
        CreateChapter(mergedPath, "0001.png");
        // Parts are still looked up through the title-derived series directory.
        string newPartPath = Path.Combine(_libraryRoot, escapedTitle, "Chapter 13.cbz");
        CreateChapter(newPartPath, "0001.png");
        Chapter chapter = CreateChapterEntity(mergedPath, title);

        Assert.Equal(
            ChapterArchivePath.In(chapter, _library.NotUpscaledLibraryPath),
            Path.Combine(_libraryRoot, title, "Chapter 12.cbz")
        );
        Assert.NotEqual(
            ChapterArchivePath.In(chapter, _library.NotUpscaledLibraryPath),
            Path.Combine(_libraryRoot, escapedTitle, "Chapter 12.cbz")
        );

        var moves = new List<(string Source, string Destination)>();
        ChapterMergeCoordinator coordinator = CreateCoordinator(CreateRecordingFileSystem(moves));

        await InvokeAddPartsAsync(
            coordinator,
            chapter,
            [new OriginalChapterPart { FileName = Path.GetFileName(newPartPath) }]
        );

        // The same string the revert acquires its gate on.
        (_, string destination) = Assert.Single(moves, move => move.Destination == mergedPath);
        Assert.Equal(ChapterArchivePath.In(chapter, _library.NotUpscaledLibraryPath), destination);
        using var archive = ZipFile.OpenRead(mergedPath);
        Assert.Equal(2, archive.Entries.Count);
    }

    private Chapter CreateChapterEntity(string path, string mangaTitle) =>
        new()
        {
            Id = 42,
            FileName = Path.GetFileName(path),
            RelativePath = Path.GetRelativePath(_libraryRoot, path),
            Manga = new Manga { PrimaryTitle = mangaTitle },
        };

    private async Task InvokeAddPartsAsync(
        ChapterMergeCoordinator coordinator,
        Chapter? chapter = null,
        IEnumerable<OriginalChapterPart>? newParts = null,
        OriginalArchiveIndex? protectedOriginals = null
    )
    {
        chapter ??= CreateChapterEntity(_mergedPath, "Test Manga");
        List<OriginalChapterPart> parts = newParts?.ToList()
            ?? [new OriginalChapterPart { FileName = Path.GetFileName(_newPartPath) }];

        MethodInfo method = typeof(ChapterMergeCoordinator).GetMethod(
            "AddPartsToExistingMergedChapterAsync",
            BindingFlags.NonPublic | BindingFlags.Instance
        ) ?? throw new InvalidOperationException("AddPartsToExistingMergedChapterAsync is gone");

        protectedOriginals ??= ChapterMergeMutationTestSupport.VersionedIndex(
            [new OriginalArchiveEntry(chapter.Id, ChapterArchivePath.In(chapter, _libraryRoot))],
            ChapterMergeMutationTestSupport.Roots(_library)
        );

        var task = (Task)
            method.Invoke(
                coordinator,
                new object[]
                {
                    chapter,
                    parts,
                    _library,
                    false,
                    // Exactly what the coordinator's callers pass: the series directory rebuilt from
                    // the title, which is the spelling this test exists to keep out of the gate key.
                    Path.Combine(
                        _libraryRoot,
                        PathEscaper.EscapeDirectoryName(chapter.Manga.PrimaryTitle!)
                    ),
                    protectedOriginals,
                    TestContext.Current.CancellationToken,
                }
            )!;
        await task;
    }

    private static IFileSystem CreateRecordingFileSystem(
        List<(string Source, string Destination)> moves
    )
    {
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(f => f.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
            {
                moves.Add((call.ArgAt<string>(0), call.ArgAt<string>(1)));
                File.Move(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<bool>(2));
            });
        return fileSystem;
    }

    private static void CreateChapter(string path, params string[] entryNames)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string name in entryNames)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            byte[] pageBytes = MergeTestPageFixtures.FromText(name, $"page bytes for {name}");
            stream.Write(pageBytes, 0, pageBytes.Length);
        }
    }

    private void AssertNoTempSibling()
    {
        Assert.DoesNotContain(Directory.GetFiles(_seriesDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }
}
