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

        (string source, string destination) = Assert.Single(moves);
        // A staging file under the system temp directory makes the publish a cross-device copy that
        // rewrites the chapter in place; beside the chapter it is a rename.
        Assert.Equal(_mergedPath, destination);
        Assert.Equal(_seriesDir, Path.GetDirectoryName(source));
        Assert.StartsWith(".Chapter 12.merge.", Path.GetFileName(source));
        Assert.EndsWith(".tmp", source, StringComparison.Ordinal);
        AssertNoTempSibling();

        using var archive = ZipFile.OpenRead(_mergedPath);
        Assert.Equal(
            ["0001.png", "0002.png", "0003.png", "0004.png"],
            archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
        );
        // The parts were consumed exactly as before: the new part is gone and its pages were copied.
        Assert.False(File.Exists(_newPartPath));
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
            Substitute.For<ILogger<ChapterMergeCoordinator>>()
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
        (_, string destination) = Assert.Single(moves);
        Assert.Equal(ChapterArchivePath.In(chapter, _library.NotUpscaledLibraryPath), destination);
        using var archive = ZipFile.OpenRead(mergedPath);
        Assert.Equal(2, archive.Entries.Count);
    }

    private Chapter CreateChapterEntity(string path, string mangaTitle) =>
        new()
        {
            FileName = Path.GetFileName(path),
            RelativePath = Path.GetRelativePath(_libraryRoot, path),
            Manga = new Manga { PrimaryTitle = mangaTitle },
        };

    private async Task InvokeAddPartsAsync(
        ChapterMergeCoordinator coordinator,
        Chapter? chapter = null,
        IEnumerable<OriginalChapterPart>? newParts = null
    )
    {
        chapter ??= CreateChapterEntity(_mergedPath, "Test Manga");
        List<OriginalChapterPart> parts =
            newParts?.ToList()
            ?? [new OriginalChapterPart { FileName = Path.GetFileName(_newPartPath) }];

        MethodInfo method =
            typeof(ChapterMergeCoordinator).GetMethod(
                "AddPartsToExistingMergedChapterAsync",
                BindingFlags.NonPublic | BindingFlags.Instance
            )
            ?? throw new InvalidOperationException("AddPartsToExistingMergedChapterAsync is gone");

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
                        PathEscaper.EscapeFileName(chapter.Manga.PrimaryTitle!)
                    ),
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
            stream.Write(System.Text.Encoding.UTF8.GetBytes($"page bytes for {name}"));
        }
    }

    private void AssertNoTempSibling()
    {
        Assert.DoesNotContain(
            Directory.GetFiles(_seriesDir),
            path => path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }
}
