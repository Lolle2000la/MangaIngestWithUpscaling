using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using LibrariesPage = MangaIngestWithUpscaling.Components.Libraries.Libraries;

namespace MangaIngestWithUpscaling.Tests.UI.Libraries;

/// <summary>
/// Covers the manual grayscale-routing recheck action on the Libraries page: clicking the
/// InvertColors button must enqueue exactly one <see cref="GrayscaleRoutingRecheckTask" />
/// carrying the library's id and name.
/// </summary>
public class LibrariesGrayscaleRecheckTests : BunitContext
{
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private readonly TestDatabase _database;
    private readonly TestDbContextFactory _factory;

    public LibrariesGrayscaleRecheckTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        _factory = new TestDbContextFactory(_database);

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(_factory);
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton(Substitute.For<IDialogService>());
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddSingleton(Substitute.For<ILogger<LibrariesPage>>());

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.connect").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.updatekey").SetVoidResult();
        JSInterop.SetupVoid("mudScrollManager.lockScroll").SetVoidResult();
        JSInterop.SetupVoid("mudScrollListener.listenForScroll").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusFirst").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.focusLast").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.saveFocus").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.restoreFocus").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnFocusEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnFocusEvent").SetVoidResult();
        JSInterop.Setup<bool>("mudElementRef.focusFirst").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.focusLast").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.saveFocus").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.restoreFocus").SetResult(true);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);
        await _database.DisposeAsync().ConfigureAwait(false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ClickGrayscaleRoutingRecheckButton_EnqueuesRecheckTaskForLibrary()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        int libraryId = await SeedLibraryAsync("Grayscale Library", ct);

        IRenderedComponent<LibrariesPage> component = Render<LibrariesPage>();
        component.WaitForAssertion(() => Assert.Contains("Grayscale Library", component.Markup));

        IRenderedComponent<MudIconButton> button = component
            .FindComponents<MudIconButton>()
            .Single(b => b.Instance.Icon == Icons.Material.Filled.InvertColors);
        button.Find("button").Click();

        // The handler enqueues directly (like OnCheckIntegrity): exactly one task, carrying the
        // clicked library's id and name.
        await _taskQueue
            .Received(1)
            .EnqueueAsync(
                Arg.Is<GrayscaleRoutingRecheckTask>(t =>
                    t.LibraryId == libraryId && t.LibraryName == "Grayscale Library"
                )
            );
    }

    private async Task<int> SeedLibraryAsync(string name, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = _factory.CreateDbContext();
        Library library = new()
        {
            Name = name,
            NotUpscaledLibraryPath = "/test/not-upscaled",
            UpscaledLibraryPath = "/test/upscaled",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest", SortOrder = 0 }],
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(cancellationToken);
        return library.Id;
    }
}
