using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
/// The merge manager cancels the chapter-scoped tasks it finds. <see cref="ApplySplitsTask"/> is no
/// longer an upscale-family task, so it runs on the standard processor: cancelling it through the
/// upscale processor matched nothing and silently did nothing, which let a live apply keep rewriting
/// the original CBZ a merge was manipulating.
/// </summary>
public class ChapterMergeTaskCancellationTests : IAsyncDisposable
{
    private readonly TestDatabase _database;

    public ChapterMergeTaskCancellationTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
    }

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelsEachRunningChapterTaskOnTheProcessorThatOwnsIt()
    {
        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );

        var library = new Library { Name = "Merge Library" };
        context.Libraries.Add(library);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var manga = new Manga { PrimaryTitle = "Merge Manga", LibraryId = library.Id };
        context.MangaSeries.Add(manga);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "chapter1.cbz",
            MangaId = manga.Id,
            Manga = manga,
        };
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var apply = new PersistedTask
        {
            Data = new ApplySplitsTask(chapter.Id, 1),
            Status = PersistedTaskStatus.Processing,
            Order = 1,
        };
        var upscale = new PersistedTask
        {
            Data = new UpscaleTask { ChapterId = chapter.Id, UpscalerProfileId = 1 },
            Status = PersistedTaskStatus.Processing,
            Order = 2,
        };
        context.PersistedTasks.AddRange(apply, upscale);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(context);
        services.AddTestUnifiedTaskScheduler();
        using ServiceProvider provider = services.BuildServiceProvider();
        var scheduler = TestSchedulerFactory.CreateSubstitute();

        var manager = new ChapterMergeUpscaleTaskManager(
            context,
            Substitute.For<ITaskQueue>(),
            Substitute.For<ISplitProcessingCoordinator>(),
            NullLogger<ChapterMergeUpscaleTaskManager>.Instance,
            scheduler
        );

        await manager.HandleUpscaleTaskManagementAsync(
            [chapter],
            new MergeInfo(
                new FoundChapter(
                    "chapter1.cbz",
                    "chapter1.cbz",
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Merge Manga", "Chapter 1", "1")
                ),
                new List<OriginalChapterPart>(),
                "1"
            ),
            library,
            null,
            TestContext.Current.CancellationToken
        );

        // At least once: the manager re-cancels after its cancellation wait when the task is still
        // Processing. Both upscale and apply tasks are now cancelled through the unified scheduler.
        await scheduler.Received().TryCancelRunningAsync(upscale.Id, Arg.Any<CancellationToken>());
        await scheduler.Received().TryCancelRunningAsync(apply.Id, Arg.Any<CancellationToken>());
    }
}
