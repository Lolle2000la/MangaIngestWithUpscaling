using System.IO.Compression;
using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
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
    private readonly string _seriesDir;
    private readonly string _mergedPath;
    private readonly string _newPartPath;

    public ChapterMergeCoordinatorPublishTests()
    {
        _seriesDir = Path.Combine(
            Path.GetTempPath(),
            "merge_publish_test_" + Guid.NewGuid().ToString("N")[..8],
            "Test Manga"
        );
        Directory.CreateDirectory(_seriesDir);
        _mergedPath = Path.Combine(_seriesDir, "Chapter 12.cbz");
        _newPartPath = Path.Combine(_seriesDir, "Chapter 13.cbz");
    }

    public void Dispose()
    {
        if (Directory.Exists(_seriesDir))
        {
            Directory.Delete(_seriesDir, true);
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

    private async Task InvokeAddPartsAsync(ChapterMergeCoordinator coordinator)
    {
        var chapter = new Chapter
        {
            FileName = Path.GetFileName(_mergedPath),
            Manga = new Manga { PrimaryTitle = "Test Manga" },
        };
        var newParts = new List<OriginalChapterPart>
        {
            new() { FileName = Path.GetFileName(_newPartPath) },
        };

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
                    newParts,
                    _seriesDir,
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
