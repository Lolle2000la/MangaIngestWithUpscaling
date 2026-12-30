using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.Pages;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class BrokenPagesTests : BunitContext, IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb = TestDatabaseHelper.CreateDatabase();

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new SimpleFactory(() => _testDb.CreateContext())
        );
        Services.AddSingleton(Substitute.For<IChapterPageIndexingService>());
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddSingleton(Substitute.For<ILogger<BrokenPages>>());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public async Task LoadsServerPagedBrokenChaptersAndTotals()
    {
        RegisterServices();
        var lib = new Library
        {
            Name = "Main Lib",
            IngestPaths = [],
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        _testDb.Context.Libraries.Add(lib);
        await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        var manga = new Manga { PrimaryTitle = "Long Series", LibraryId = lib.Id };
        _testDb.Context.MangaSeries.Add(manga);
        await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        for (int i = 1; i <= 27; i++)
        {
            var ch = new Chapter
            {
                Manga = manga,
                MangaId = manga.Id,
                FileName = $"Ch {i:D2}.cbz",
                RelativePath = $"Long Series/Ch {i:D2}.cbz",
            };
            _testDb.Context.Chapters.Add(ch);
            await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

            _testDb.Context.ChapterPages.Add(
                new ChapterPage
                {
                    ChapterId = ch.Id,
                    PageIndex = 0,
                    EntryName = "0001.jpg",
                    ErrorKind =
                        i <= 20
                            ? ChapterPageErrorKind.EmptyFile
                            : ChapterPageErrorKind.UnreadableImage,
                }
            );
        }

        await _testDb.Context.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

        IRenderedComponent<BrokenPages> cut = Render<BrokenPages>();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Ch 01.cbz", cut.Markup);
            Assert.Contains("Ch 25.cbz", cut.Markup);
        });

        Assert.DoesNotContain("Ch 26.cbz", cut.Markup);
        Assert.DoesNotContain("Ch 27.cbz", cut.Markup);

        IRenderedComponent<MudPagination> pager = cut.FindComponent<MudPagination>();
        Assert.Equal(2, pager.Instance.GetState(x => x.Count));

        await cut.InvokeAsync(() => pager.Instance.SelectedChanged.InvokeAsync(2));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Ch 26.cbz", cut.Markup);
            Assert.Contains("Ch 27.cbz", cut.Markup);
        });
        Assert.DoesNotContain("Ch 01.cbz", cut.Markup);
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
