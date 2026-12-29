using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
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
                    "Title_UpscaleTask" => "Upscaling {0} of {1} with {2}",
                    "Title_RepairUpscaleTask" => "Repairing {0} of {1} with {2}",
                    "Title_MergeMangaTask" => "Merging {0} into {1}",
                    "Title_DeleteMangaTask" => "Deleting {0}",
                    "Title_ScanIngestTask" => "Scanning {0}",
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
    public async Task TaskTitleBatchLoader_ResolvesMultipleDescribers_WithSingleDbContext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter1 = await SeedChapterAsync("Alpha Manga", "第１話.cbz");
        Chapter chapter2 = await SeedChapterAsync("Beta Manga", "第２話.cbz");
        await using ApplicationDbContext seedDb = await _dbFactory.CreateDbContextAsync(ct);
        var profile = new UpscalerProfile
        {
            Name = "Fast2x",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        var deletedProfile = new UpscalerProfile
        {
            Name = "Deleted2x",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
            Deleted = true,
        };
        seedDb.UpscalerProfiles.AddRange(profile, deletedProfile);
        var library = new Library { Name = "MainLib" };
        seedDb.Libraries.Add(library);
        await seedDb.SaveChangesAsync(ct);

        int createCount = 0;
        IDbContextFactory<ApplicationDbContext> countingFactory = Substitute.For<
            IDbContextFactory<ApplicationDbContext>
        >();
        countingFactory
            .CreateDbContextAsync(Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                Interlocked.Increment(ref createCount);
                return _dbFactory.CreateDbContextAsync(ci.Arg<CancellationToken>());
            });

        var workflowDescriber = new WorkflowStepTaskDescriber(_localizer, countingFactory);
        var upscaleDescriber = new UpscaleTaskDescriber(_localizer, countingFactory);
        var repairDescriber = new RepairUpscaleTaskDescriber(_localizer, countingFactory);
        var detectDescriber = new DetectSplitCandidatesTaskDescriber(_localizer, countingFactory);
        var applySplitsDescriber = new ApplySplitsTaskDescriber(_localizer, countingFactory);
        var renameDescriber = new RenameMangaTaskDescriber(_localizer, countingFactory);
        var mergeDescriber = new MergeMangaTaskDescriber(_localizer, countingFactory);
        var deleteDescriber = new DeleteMangaTaskDescriber(_localizer, countingFactory);
        var scanDescriber = new ScanIngestTaskDescriber(_localizer, countingFactory);

        ITaskDescriberFactory describerFactory = Substitute.For<ITaskDescriberFactory>();
        describerFactory
            .GetDescriber(Arg.Any<BaseTask>())
            .Returns(ci =>
                ci.Arg<BaseTask>() switch
                {
                    FinalizeUpscaleTask => workflowDescriber,
                    UpscaleTask => upscaleDescriber,
                    RepairUpscaleTask => repairDescriber,
                    DetectSplitCandidatesTask => detectDescriber,
                    ApplySplitsTask => applySplitsDescriber,
                    RenameMangaTask => renameDescriber,
                    MergeMangaTask => mergeDescriber,
                    DeleteMangaTask => deleteDescriber,
                    ScanIngestTask => scanDescriber,
                    _ => workflowDescriber,
                }
            );

        var t1 = new FinalizeUpscaleTask(chapter1.Id, profile.Id, "fallback1.cbz");
        var t2 = new UpscaleTask(chapter2, profile);
        var tRepair = new RepairUpscaleTask(chapter2, deletedProfile);
        var t3 = new DetectSplitCandidatesTask(chapter1.Id, detectorVersion: 1);
        var tApplySplits = new ApplySplitsTask(chapter1.Id, detectorVersion: 1);
        var t4 = new RenameMangaTask(
            chapter1.MangaId,
            "New Name",
            addOldTitleToOtherTitles: true,
            "reason",
            originalTitle: null
        );
        var tMerge = new MergeMangaTask(chapter1.Manga, [chapter2.Manga]);
        var tDelete = new DeleteMangaTask(
            chapter2.MangaId,
            deleteOriginalFiles: false,
            deleteUpscaledFiles: false
        );
        var tScan = new ScanIngestTask { LibraryId = library.Id, LibraryName = string.Empty };
        var tMissing = new FinalizeUpscaleTask(chapterId: 99999, profile.Id, "Missing.cbz");

        var loader = new TaskTitleBatchLoader(describerFactory, countingFactory);

        // Empty batch must short-circuit without opening a DbContext.
        TaskTitleLookupData empty = await loader.LoadAsync([], ct);
        Assert.Same(TaskTitleLookupData.Empty, empty);
        Assert.Equal(0, createCount);

        TaskTitleLookupData data = await loader.LoadAsync(
            [t1, t2, tRepair, t3, tApplySplits, t4, tMerge, tDelete, tScan, tMissing],
            ct
        );

        Assert.Equal(1, createCount);
        Assert.Equal(
            "Finalize upscale: 第１話.cbz of Alpha Manga",
            workflowDescriber.TryFormatTitle(t1, data)
        );
        Assert.Equal(
            "Upscaling 第２話.cbz of Beta Manga with Fast2x",
            upscaleDescriber.TryFormatTitle(t2, data)
        );
        Assert.Equal(
            "Repairing 第２話.cbz of Beta Manga with Deleted2x",
            repairDescriber.TryFormatTitle(tRepair, data)
        );
        Assert.Equal(
            "Detecting splits for 第１話.cbz of Alpha Manga",
            detectDescriber.TryFormatTitle(t3, data)
        );
        Assert.Equal(
            "Applying splits for 第１話.cbz of Alpha Manga",
            applySplitsDescriber.TryFormatTitle(tApplySplits, data)
        );
        Assert.Equal("Renaming Alpha Manga to New Name", renameDescriber.TryFormatTitle(t4, data));
        Assert.Equal("Merging 1 into Alpha Manga", mergeDescriber.TryFormatTitle(tMerge, data));
        Assert.Equal("Deleting Beta Manga", deleteDescriber.TryFormatTitle(tDelete, data));
        Assert.Equal("Scanning MainLib", scanDescriber.TryFormatTitle(tScan, data));
        // Queried-and-missing chapter still formats synchronously without a second DB query.
        Assert.Equal(
            "Finalize upscale: Missing.cbz",
            workflowDescriber.TryFormatTitle(tMissing, data)
        );
        Assert.Equal(1, createCount);
        Assert.Equal(chapter1.MangaId, data.Chapters[chapter1.Id].MangaId);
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
