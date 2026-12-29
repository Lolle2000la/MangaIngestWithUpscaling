using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public class TaskDescriberTests : IDisposable
{
    private readonly DbContextOptions<ApplicationDbContext> _options;
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IStringLocalizer<TaskStrings> _localizer;

    public TaskDescriberTests()
    {
        string dbName = $"task-describers-{Guid.NewGuid():N}";
        _options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        _dbFactory = Substitute.For<IDbContextFactory<ApplicationDbContext>>();
        _dbFactory
            .CreateDbContextAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new ApplicationDbContext(_options)));

        _localizer = Substitute.For<IStringLocalizer<TaskStrings>>();
        _localizer[Arg.Any<string>()]
            .Returns(call => new LocalizedString(call.Arg<string>(), call.Arg<string>()));
        _localizer[Arg.Any<string>(), Arg.Any<object[]>()]
            .Returns(call =>
            {
                string key = call.ArgAt<string>(0);
                object[] args = call.ArgAt<object[]>(1);
                string template = key switch
                {
                    "Title_ChapterOfManga" => "{0} of {1}",
                    "Title_PrepareRepairTask" => "Prepare repair: {0}",
                    "Title_PrepareRepairTask_Chapter" => "Prepare repair (chapter {0})",
                    "Title_UpscalePagesTask" => "Upscale pages: {0}",
                    "Title_UpscalePagesTask_Chapter" => "Upscale pages (chapter {0})",
                    "Title_CommitRepairTask" => "Commit repair: {0}",
                    "Title_CommitRepairTask_Chapter" => "Commit repair (chapter {0})",
                    "Title_FinalizeUpscaleTask" => "Finalize upscale: {0}",
                    "Title_FinalizeUpscaleTask_Chapter" => "Finalize upscale (chapter {0})",
                    "Title_DetectSplitCandidatesTask_Resolved" => "Detecting splits for {0} of {1}",
                    "Title_DetectSplitCandidatesTask" => "Detecting Splits for Chapter {0}",
                    "Title_ApplySplitsTask_Resolved" => "Applying splits for {0} of {1}",
                    "Title_ApplySplitsTask" => "Applying Splits for Chapter {0}",
                    "Title_RenameMangaTask" => "Renaming {0} to {1}",
                    "Title_RenameMangaTask_To" => "Rename manga to {0}",
                    _ => key,
                };
                return new LocalizedString(key, string.Format(template, args));
            });
    }

    public void Dispose() { }

    private async Task<Chapter> SeedChapterAsync(string mangaTitle, string fileName)
    {
        await using var db = new ApplicationDbContext(_options);
        var library = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = "/tmp/orig",
            UpscaledLibraryPath = "/tmp/up",
        };
        var manga = new Manga { PrimaryTitle = mangaTitle, Library = library };
        var chapter = new Chapter
        {
            FileName = fileName,
            RelativePath = $"{mangaTitle}/{fileName}",
            Manga = manga,
        };
        db.Add(chapter);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return chapter;
    }

    [Fact]
    public async Task WorkflowStepTaskDescriber_IncludesMangaTitleAndFileName()
    {
        Chapter chapter = await SeedChapterAsync("Sample Manga", "第１話.cbz");
        var describer = new WorkflowStepTaskDescriber(_localizer, _dbFactory);

        Assert.Equal(
            "Prepare repair: 第１話.cbz of Sample Manga",
            await describer.GetTitleAsync(
                new PrepareRepairTask(chapter.Id, upscalerProfileId: 1, "第１話.cbz")
            )
        );
        Assert.Equal(
            "Upscale pages: 第１話.cbz of Sample Manga",
            await describer.GetTitleAsync(
                new UpscalePagesTask(
                    chapter.Id,
                    upscalerProfileId: 1,
                    isRepair: false,
                    updateIfProfileNew: false,
                    "第１話.cbz"
                )
            )
        );
        Assert.Equal(
            "Commit repair: 第１話.cbz of Sample Manga",
            await describer.GetTitleAsync(
                new CommitRepairTask(chapter.Id, upscalerProfileId: 1, "第１話.cbz")
            )
        );
        Assert.Equal(
            "Finalize upscale: 第１話.cbz of Sample Manga",
            await describer.GetTitleAsync(
                new FinalizeUpscaleTask(chapter.Id, upscalerProfileId: 1, "第１話.cbz")
            )
        );
    }

    [Fact]
    public async Task WorkflowStepTaskDescriber_WhenChapterMissing_FallsBackToFriendlyNameOrId()
    {
        var describer = new WorkflowStepTaskDescriber(_localizer, _dbFactory);

        Assert.Equal(
            "Finalize upscale: Chapter 9.cbz",
            await describer.GetTitleAsync(
                new FinalizeUpscaleTask(chapterId: 999, upscalerProfileId: 1, "Chapter 9.cbz")
            )
        );
        Assert.Equal(
            "Finalize upscale (chapter 999)",
            await describer.GetTitleAsync(
                new FinalizeUpscaleTask(chapterId: 999, upscalerProfileId: 1, "")
            )
        );
    }

    [Fact]
    public async Task WorkflowStepTaskDescriber_UsesChapterTitleCache_WithoutHittingDbWhenWarm()
    {
        var cache = new ChapterTitleCache();
        cache.Set(chapterId: 42, fileName: "第４話.cbz", mangaTitle: "Cached Manga");

        IDbContextFactory<ApplicationDbContext> factory = Substitute.For<
            IDbContextFactory<ApplicationDbContext>
        >();
        var describer = new WorkflowStepTaskDescriber(_localizer, factory, cache);

        string title = await describer.GetTitleAsync(
            new FinalizeUpscaleTask(chapterId: 42, upscalerProfileId: 1, "fallback.cbz")
        );

        Assert.Equal("Finalize upscale: 第４話.cbz of Cached Manga", title);
        await factory.DidNotReceive().CreateDbContextAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SplitTaskDescribers_IncludeMangaTitleAndFileName()
    {
        Chapter chapter = await SeedChapterAsync("Another Manga", "第２話.cbz");
        var detectDescriber = new DetectSplitCandidatesTaskDescriber(_localizer, _dbFactory);
        var applyDescriber = new ApplySplitsTaskDescriber(_localizer, _dbFactory);

        Assert.Equal(
            "Detecting splits for 第２話.cbz of Another Manga",
            await detectDescriber.GetTitleAsync(
                new DetectSplitCandidatesTask(chapter.Id, detectorVersion: 1)
            )
        );
        Assert.Equal(
            "Applying splits for 第２話.cbz of Another Manga",
            await applyDescriber.GetTitleAsync(new ApplySplitsTask(chapter.Id, detectorVersion: 1))
        );
    }

    [Fact]
    public async Task RenameMangaTaskDescriber_DoesNotDuplicateTitleAfterCompletion()
    {
        Chapter chapter = await SeedChapterAsync("New Name", "1.cbz");
        var describer = new RenameMangaTaskDescriber(_localizer, _dbFactory);

        // Captured OriginalTitle keeps showing old -> new even after the rename committed.
        Assert.Equal(
            "Renaming Old Name to New Name",
            await describer.GetTitleAsync(
                new RenameMangaTask(chapter.MangaId, "New Name", true, "op-1", "Old Name")
            )
        );

        // Legacy row without OriginalTitle falls back to single target title instead of "New Name to New Name".
        Assert.Equal(
            "Rename manga to New Name",
            await describer.GetTitleAsync(
                new RenameMangaTask(chapter.MangaId, "New Name", true, "op-2")
            )
        );
    }
}
