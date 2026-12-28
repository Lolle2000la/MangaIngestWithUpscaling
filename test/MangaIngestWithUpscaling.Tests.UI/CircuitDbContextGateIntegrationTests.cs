using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.FileSystem;
using MangaIngestWithUpscaling.Components.Libraries;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class CircuitDbContextGateIntegrationTests : BunitContext
{
    private readonly BlockingQueryInterceptor _interceptor = new();
    private readonly CircuitDbContextGate _gate = new();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly RecordingLogger<Mangas> _mangasLogger = new();
    private readonly RecordingLogger<MoveMangasToLibraryDialog> _moveDialogLogger = new();
    private InterceptingTestDatabase _testDb = null!;
    private ApplicationDbContext _dbContext = null!;

    public CircuitDbContextGateIntegrationTests()
    {
        _testDb = InterceptingTestDatabase.Create(_interceptor, _interceptor.ReleaseAll);
        _dbContext = _testDb.Context;
        RegisterServices();
    }

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.RemoveAll<ISnackbar>();
        Services.AddSingleton(_snackbar);
        Services.AddLogging();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<ILogger<Mangas>>(_mangasLogger);
        Services.AddSingleton<ILogger<MoveMangasToLibraryDialog>>(_moveDialogLogger);
        Services.AddOptions<KavitaConfiguration>();
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(_gate);
        Services.AddSingleton(Substitute.For<IMangaMetadataChanger>());
        Services.AddSingleton(Substitute.For<ITaskQueue>());
        Services.AddSingleton(TaskQueueUiTestSupport.CreateInertTaskRegistry());
        Services.AddSingleton(TaskQueueUiTestSupport.CreateSchedulerSubstitute());
        Services.AddSingleton(Substitute.For<IMangaLibraryMover>());
        Services.AddSingleton(Substitute.For<FolderPickerViewModel>());

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.connect").SetVoidResult();
        JSInterop.SetupVoid("mudKeyInterceptor.updatekey").SetVoidResult();
        JSInterop.SetupVoid("mudScrollManager.lockScroll").SetVoidResult();
        JSInterop.SetupVoid("mudScrollListener.listenForScroll").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnBlurEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.addOnFocusEvent").SetVoidResult();
        JSInterop.SetupVoid("mudElementRef.removeOnFocusEvent").SetVoidResult();
        JSInterop.Setup<bool>("mudElementRef.focusFirst").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.focusLast").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.saveFocus").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.restoreFocus").SetResult(true);
    }

    private static bool IsUpscalerProfilesQuery(DbCommand command) =>
        command.CommandText.Contains("UpscalerProfiles", StringComparison.OrdinalIgnoreCase);

    private static bool IsMangaSeriesQuery(DbCommand command) =>
        command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task TwoPageComponents_OverlappingLoadsOnSharedScopedContext_SerializeWithoutOverlap()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        _dbContext.UpscalerProfiles.Add(
            new UpscalerProfile
            {
                Name = "Seed Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            }
        );
        await _dbContext.SaveChangesAsync(ct);
        _dbContext.ChangeTracker.Clear();
        _interceptor.ResetObservedQueries();

        QueryGate profilesGate = _interceptor.Block(IsUpscalerProfilesQuery);

        IRenderedComponent<CreateLibrary> first = Render<CreateLibrary>();
        IRenderedComponent<CreateLibrary>? second = null;
        try
        {
            await profilesGate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, _interceptor.QueryCount);

            second = Render<CreateLibrary>();
            // Give a gate-bypassing second query a chance to surface; the gate must keep it queued.
            await Task.Delay(100, ct);

            Assert.Equal(1, _interceptor.QueryCount);
            Assert.Equal(1, _interceptor.MaxConcurrentQueries);
            first.WaitForAssertion(
                () =>
                {
                    Assert.Empty(first.FindComponents<EditLibraryForm>());
                    Assert.Contains("Loading...", first.Markup, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10)
            );
            second.WaitForAssertion(
                () =>
                {
                    Assert.Empty(second.FindComponents<EditLibraryForm>());
                    Assert.Contains("Loading...", second.Markup, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10)
            );

            profilesGate.Release();

            first.WaitForAssertion(
                () =>
                {
                    IRenderedComponent<EditLibraryForm> form = Assert.Single(
                        first.FindComponents<EditLibraryForm>()
                    );
                    Assert.Contains(form.Instance.UpscalerProfiles, profile =>
                        profile.Name == "Seed Profile"
                    );
                },
                TimeSpan.FromSeconds(10)
            );
            second.WaitForAssertion(
                () =>
                {
                    IRenderedComponent<EditLibraryForm> form = Assert.Single(
                        second.FindComponents<EditLibraryForm>()
                    );
                    Assert.Contains(form.Instance.UpscalerProfiles, profile =>
                        profile.Name == "Seed Profile"
                    );
                },
                TimeSpan.FromSeconds(10)
            );

            Assert.Equal(2, _interceptor.QueryCount);
            Assert.Equal(1, _interceptor.MaxConcurrentQueries);
        }
        finally
        {
            profilesGate.Release();
        }

        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Fact]
    public async Task PageAndDialog_OverlappingLoadsOnSharedScopedContext_SerializeWithoutOverlap()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        var library = new Library
        {
            Name = "Test Library",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        var manga = new Manga
        {
            PrimaryTitle = "Old Title",
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);
        _dbContext.ChangeTracker.Clear();
        _interceptor.ResetObservedQueries();

        QueryGate mangaSeriesGate = _interceptor.Block(IsMangaSeriesQuery);

        Render<MudPopoverProvider>();
        IRenderedComponent<MudDialogProvider> dialogProvider = Render<MudDialogProvider>();
        IRenderedComponent<Mangas> page = Render<Mangas>();
        try
        {
            await mangaSeriesGate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            int queriesBeforeDialog = _interceptor.QueryCount;
            int commandsBeforeDialog = _interceptor.CommandTexts.Count;

            IDialogService dialogs = Services.GetRequiredService<IDialogService>();
            _ = await dialogs.ShowAsync<MoveMangasToLibraryDialog>(
                null,
                new DialogParameters<MoveMangasToLibraryDialog>
                {
                    {
                        x => x.Mangas,
                        new List<Manga> { manga }
                    },
                }
            );

            // The MangaSeries query still holds the gate, so the dialog's Libraries load must be
            // queued behind it rather than starting a second query on the shared context.
            Assert.Equal(queriesBeforeDialog, _interceptor.QueryCount);
            Assert.Equal(commandsBeforeDialog, _interceptor.CommandTexts.Count);
            Assert.Equal(1, _interceptor.MaxConcurrentQueries);

            mangaSeriesGate.Release();

            page.WaitForAssertion(
                () =>
                    Assert.Contains(page.FindAll("td"), td =>
                        td.TextContent.Contains("Old Title", StringComparison.Ordinal)
                    ),
                TimeSpan.FromSeconds(10)
            );
            dialogProvider.WaitForAssertion(
                () =>
                {
                    IReadOnlyList<IRenderedComponent<MudSelectItem<Library>>> items =
                        dialogProvider.FindComponents<MudSelectItem<Library>>();
                    Assert.Contains(items, item => item.Instance.Value?.Name == "Test Library");
                },
                TimeSpan.FromSeconds(10)
            );

            Assert.Equal(1, _interceptor.MaxConcurrentQueries);
            Assert.Contains(_interceptor.CommandTexts, sql => IsMangaSeriesQueryText(sql));
            Assert.Contains(_interceptor.CommandTexts, sql => IsLibrariesQueryText(sql));
        }
        finally
        {
            mangaSeriesGate.Release();
        }

        Assert.DoesNotContain(_mangasLogger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.DoesNotContain(_moveDialogLogger.Entries, entry => entry.Level == LogLevel.Error);
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    private static bool IsMangaSeriesQueryText(string sql) =>
        sql.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase);

    private static bool IsLibrariesQueryText(string sql) =>
        sql.Contains("Libraries", StringComparison.OrdinalIgnoreCase);

    protected override async ValueTask DisposeAsyncCore()
    {
        _interceptor.ReleaseAll();
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);

        if (_testDb is not null)
        {
            InterceptingTestDatabase testDb = _testDb;
            _testDb = null!;
            await testDb.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
