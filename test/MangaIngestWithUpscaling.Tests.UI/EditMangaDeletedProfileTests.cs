using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Components.MangaManagement.Chapters;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class EditMangaDeletedProfileTests : BunitContext, IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb = TestDatabaseHelper.CreateDatabase();

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_testDb.Context);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new SimpleFactory(() => _testDb.CreateContext())
        );
        Services.AddSingleton(Substitute.For<IDialogService>());
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddSingleton(new CircuitDbContextGate());
        Services.AddSingleton<ILogger<EditManga>>(Substitute.For<ILogger<EditManga>>());
        Services.AddSingleton<ILogger<ChapterList>>(Substitute.For<ILogger<ChapterList>>());
        Services.AddSingleton(Substitute.For<IMangaMetadataChanger>());
        Services.AddSingleton(Substitute.For<IMetadataHandlingService>());
        Services.AddSingleton(Substitute.For<IChapterDeletion>());
        Services.AddSingleton(Substitute.For<ITaskQueue>());
        Services.AddSingleton(TaskQueueUiTestSupport.CreateUnstartedRegistry());
        Services.AddSingleton(TaskQueueUiTestSupport.CreateSchedulerSubstitute());
        Services.AddSingleton(Substitute.For<IFileSystem>());
        Services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        Services.AddSingleton(Substitute.For<IChapterMergeRevertService>());
        Services.AddSingleton(Substitute.For<IChapterMergeCoordinator>());
        var env = Substitute.For<IWebHostEnvironment>();
        env.EnvironmentName.Returns("Test");
        Services.AddSingleton(env);
        Services.AddSingleton(Substitute.For<ILibraryIntegrityChecker>());
        Services.AddSingleton(Substitute.For<ISplitProcessingService>());
        Services.AddSingleton(Substitute.For<ISplitProcessingCoordinator>());
        Services.AddSingleton(Substitute.For<ISplitProcessingStateManager>());
        Services.AddSingleton(Substitute.For<IManualSplitService>());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public async Task ReferencedDeletedProfile_IsShownDisabledWithFallbackWarning()
    {
        RegisterServices();
        var lib = new Library
        {
            Name = "Lib",
            IngestPaths = [],
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        var active = new UpscalerProfile
        {
            Name = "Active Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
        };
        var referencedDeleted = new UpscalerProfile
        {
            Name = "Old Deleted Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            Deleted = true,
        };
        var unreferencedDeleted = new UpscalerProfile
        {
            Name = "Unused Deleted Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            Deleted = true,
        };
        _testDb.Context.Libraries.Add(lib);
        _testDb.Context.UpscalerProfiles.AddRange(active, referencedDeleted, unreferencedDeleted);
        await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            LibraryId = lib.Id,
            UpscalerProfilePreferenceId = referencedDeleted.Id,
        };
        _testDb.Context.MangaSeries.Add(manga);
        await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        IRenderedComponent<EditManga> cut = Render<EditManga>(p => p.Add(x => x.MangaId, manga.Id));
        cut.WaitForAssertion(() => Assert.Contains("Test Manga", cut.Markup));

        Assert.Contains("Warning_DeletedProfileFallback", cut.Markup);
        IRenderedComponent<MudSelect<int?>> select = cut.FindComponent<MudSelect<int?>>();
        Assert.Equal(referencedDeleted.Id, select.Instance.GetState(x => x.Value));
        Assert.Contains(select.FindComponents<MudSelectItem<int?>>(), item =>
            item.Instance.Value == referencedDeleted.Id && item.Instance.Disabled
        );
        Assert.DoesNotContain(select.FindComponents<MudSelectItem<int?>>(), item =>
            item.Instance.Value == unreferencedDeleted.Id
        );
    }

    [Fact]
    public async Task ActiveProfile_DoesNotShowDeletedWarningOrDeletedProfiles()
    {
        RegisterServices();
        var lib = new Library
        {
            Name = "Lib",
            IngestPaths = [],
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        var active = new UpscalerProfile
        {
            Name = "Active Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
        };
        var deleted = new UpscalerProfile
        {
            Name = "Deleted Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            Deleted = true,
        };
        _testDb.Context.Libraries.Add(lib);
        _testDb.Context.UpscalerProfiles.AddRange(active, deleted);
        await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var manga = new Manga
        {
            PrimaryTitle = "Active Manga",
            LibraryId = lib.Id,
            UpscalerProfilePreferenceId = active.Id,
        };
        _testDb.Context.MangaSeries.Add(manga);
        await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        IRenderedComponent<EditManga> cut = Render<EditManga>(p => p.Add(x => x.MangaId, manga.Id));
        cut.WaitForAssertion(() => Assert.Contains("Active Manga", cut.Markup));

        Assert.DoesNotContain("Warning_DeletedProfileFallback", cut.Markup);
        IRenderedComponent<MudSelect<int?>> select = cut.FindComponent<MudSelect<int?>>();
        Assert.DoesNotContain(select.FindComponents<MudSelectItem<int?>>(), item =>
            item.Instance.Value == deleted.Id
        );
    }

    public new async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        await base.DisposeAsync();
    }

    private sealed class SimpleFactory(Func<ApplicationDbContext> create)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => create();
    }
}
