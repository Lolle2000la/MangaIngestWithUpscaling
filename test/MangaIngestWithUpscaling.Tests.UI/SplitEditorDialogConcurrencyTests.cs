using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.MangaManagement.Chapters;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class SplitEditorDialogConcurrencyTests : BunitContext
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly TestDbContextFactory _factory;
    private readonly ApplicationDbContext _observerContext;
    private readonly BlockingQueryInterceptor _observerInterceptor = new();
    private readonly int _chapterId;
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly GatedSplitProcessingService _splitService;

    public SplitEditorDialogConcurrencyTests()
    {
        _factory = new TestDbContextFactory(_database);
        using (ApplicationDbContext seed = _database.CreateContext())
        {
            var library = new Library
            {
                Name = "Split Editor Library",
                NotUpscaledLibraryPath = "/test/path",
            };
            var manga = new Manga
            {
                PrimaryTitle = "Test Series",
                Library = library,
                LibraryId = library.Id,
            };
            var chapter = new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = "Series/Chapter 1.cbz",
                Manga = manga,
                MangaId = manga.Id,
            };
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            seed.Chapters.Add(chapter);
            seed.SaveChanges();
            _chapterId = chapter.Id;
        }

        var observerOptions = new DbContextOptionsBuilder<ApplicationDbContext>();
        _database.Configure(observerOptions);
        observerOptions.AddInterceptors(_observerInterceptor);
        _observerContext = new ApplicationDbContext(observerOptions.Options);
        var stateManager = new SplitProcessingStateManager(
            _factory,
            NullLogger<SplitProcessingStateManager>.Instance
        );
        var realService = new SplitProcessingService(
            _factory,
            NullLogger<SplitProcessingService>.Instance,
            Substitute.For<MangaIngestWithUpscaling.Shared.Services.FileSystem.IFileSystem>(),
            stateManager,
            new MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.UnifiedTaskScheduler(
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                new MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.TaskDefinitionCatalog(),
                new MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.TaskHandlerRegistry(),
                new MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.SpoolAdmissionController(
                    () => 0L,
                    () => long.MaxValue
                ),
                NullLogger<MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.UnifiedTaskScheduler>.Instance
            )
        );
        _splitService = new GatedSplitProcessingService(realService);
        RegisterServices();
    }

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        // Stand-in for the circuit-scoped context: the dialog must not resolve or track entities on
        // it, it must use the service's factory contexts instead.
        Services.AddSingleton(_observerContext);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(_factory);
        Services.AddSingleton<ISplitProcessingService>(_splitService);
        Services.AddSingleton(_snackbar);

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
    }

    private sealed record DialogHarness(
        IRenderedComponent<MudDialogProvider> Provider,
        IRenderedComponent<SplitEditorDialog> Dialog,
        IDialogReference Reference
    );

    private async Task<DialogHarness> OpenDialogAsync(CancellationToken ct)
    {
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference reference = await dialogs.ShowAsync<SplitEditorDialog>(
            null,
            new DialogParameters { { "ChapterId", _chapterId } },
            new DialogOptions()
        );
        provider.WaitForAssertion(
            () => Assert.NotEmpty(provider.FindComponents<SplitEditorDialog>()),
            TimeSpan.FromSeconds(10)
        );
        IRenderedComponent<SplitEditorDialog> dialog = provider.FindComponent<SplitEditorDialog>();
        return new DialogHarness(provider, dialog, reference);
    }

    private static T GetField<T>(object instance, string name) =>
        (T)(
            instance.GetType().GetField(name, PrivateInstance)?.GetValue(instance)
            ?? throw new InvalidOperationException($"Missing field {name}")
        );

    private static void InvokeSave(SplitEditorDialog dialog)
    {
        MethodInfo method = typeof(SplitEditorDialog).GetMethod("Save", PrivateInstance)
            ?? throw new InvalidOperationException("Missing Save method");
        method.Invoke(dialog, null);
    }

    private static void InvokeCancel(SplitEditorDialog dialog)
    {
        MethodInfo method = typeof(SplitEditorDialog).GetMethod("Cancel", PrivateInstance)
            ?? throw new InvalidOperationException("Missing Cancel method");
        method.Invoke(dialog, null);
    }

    private static IElement FindSaveButton(IRenderedComponent<SplitEditorDialog> component) =>
        component.FindAll("button").Last(button => button.TextContent.Trim() == "Save");

    private static bool IsDisabled(IElement button) =>
        button.HasAttribute("disabled") || button.ClassList.Contains("mud-disabled");

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not reached within the timeout.");
            }

            await Task.Delay(10, ct);
        }
    }

    [Fact]
    public async Task SplitEditorDialog_WhileLoading_SaveIsDisabledAndIgnored()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _splitService.Gate = gate.Task;

        DialogHarness harness = await OpenDialogAsync(ct);
        IRenderedComponent<SplitEditorDialog> component = harness.Dialog;
        SplitEditorDialog dialogInstance = component.Instance;
        try
        {
            component.WaitForAssertion(
                () => Assert.NotNull(_splitService.LastToken),
                TimeSpan.FromSeconds(10)
            );
            Assert.True(GetField<bool>(dialogInstance, "_isLoading"));
            component.Render();
            Assert.True(IsDisabled(FindSaveButton(component)));

            await component.InvokeAsync(() => InvokeSave(dialogInstance));
            Assert.False(harness.Reference.Result.IsCompleted);

            await component.InvokeAsync(() => InvokeCancel(dialogInstance));
            DialogResult? closeResult = await harness.Reference.Result.WaitAsync(
                TimeSpan.FromSeconds(10),
                ct
            );
            Assert.NotNull(closeResult);
            Assert.True(closeResult.Canceled);

            await WaitUntilAsync(() => _splitService.LastToken!.Value.IsCancellationRequested, ct);
            // The load task observes cancellation and clears the loading flag without reporting an
            // error snackbar after disposal.
            await WaitUntilAsync(() => !GetField<bool>(dialogInstance, "_isLoading"), ct);
            _snackbar.DidNotReceive().Add(Arg.Any<string>(), Arg.Any<Severity>());
        }
        finally
        {
            gate.TrySetResult();
            if (!harness.Reference.Result.IsCompleted)
            {
                await harness.Provider.InvokeAsync(() => InvokeCancel(harness.Dialog.Instance));
                await harness.Reference.Result.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    [Fact]
    public async Task SplitEditorDialog_LoadsThroughFactoryServiceAndReturnsFindingsOnSave()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        using (ApplicationDbContext seed = _database.CreateContext())
        {
            seed.StripSplitFindings.Add(
                new StripSplitFinding
                {
                    ChapterId = _chapterId,
                    PageFileName = "001",
                    SplitJson =
                        """{"ImagePath":"/pages/001.png","OriginalHeight":1000,"OriginalWidth":500,"Splits":[],"Count":0}""",
                    DetectorVersion = 1,
                    CreatedAt = DateTime.UtcNow,
                }
            );
            seed.SaveChanges();
        }

        DialogHarness harness = await OpenDialogAsync(ct);
        IRenderedComponent<SplitEditorDialog> component = harness.Dialog;
        try
        {
            component.WaitForAssertion(
                () =>
                {
                    bool isLoading = GetField<bool>(component.Instance, "_isLoading");
                    List<StripSplitFinding> findings = GetField<List<StripSplitFinding>>(
                        component.Instance,
                        "_findings"
                    );
                    Assert.True(!isLoading && findings.Count == 1);
                },
                TimeSpan.FromSeconds(10)
            );

            Assert.NotNull(_splitService.LastToken);
            Assert.False(_splitService.LastToken!.Value.IsCancellationRequested);
            Assert.Empty(_observerContext.ChangeTracker.Entries());
            Assert.True(
                _factory.CreatedCount >= 1,
                "The dialog's findings load must use a short-lived factory context."
            );

            component.Render();
            Assert.False(IsDisabled(FindSaveButton(component)));
            await component.InvokeAsync(() => InvokeSave(component.Instance));

            DialogResult? closeResult = await harness.Reference.Result.WaitAsync(
                TimeSpan.FromSeconds(10),
                ct
            );
            Assert.NotNull(closeResult);
            Assert.False(closeResult.Canceled);
            List<StripSplitFinding> returned = Assert.IsType<List<StripSplitFinding>>(
                closeResult.Data
            );
            Assert.Equal("001", Assert.Single(returned).PageFileName);

            // Closing the dialog disposes the component and cancels its lifetime token.
            await WaitUntilAsync(() => _splitService.LastToken!.Value.IsCancellationRequested, ct);
        }
        finally
        {
            if (!harness.Reference.Result.IsCompleted)
            {
                await harness.Provider.InvokeAsync(() => InvokeCancel(harness.Dialog.Instance));
                await harness.Reference.Result.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    [Fact]
    public async Task SplitEditorDialog_WhileSharedCircuitContextHasInFlightQuery_InitializesWithoutTouchingIt()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        using (ApplicationDbContext seed = _database.CreateContext())
        {
            seed.StripSplitFindings.Add(
                new StripSplitFinding
                {
                    ChapterId = _chapterId,
                    PageFileName = "001",
                    SplitJson =
                        """{"ImagePath":"/pages/001.png","OriginalHeight":1000,"OriginalWidth":500,"Splits":[],"Count":0}""",
                    DetectorVersion = 1,
                    CreatedAt = DateTime.UtcNow,
                }
            );
            seed.SaveChanges();
        }

        // Hold a query in flight on the circuit-scoped context. The split editor must initialize
        // through its service's factory contexts without touching or waiting on the shared one.
        QueryGate sharedGate = _observerInterceptor.Block(_ => true);
        Task<List<Chapter>> sharedQuery = _observerContext.Chapters.AsNoTracking().ToListAsync(ct);
        await sharedGate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
        _observerInterceptor.ResetObservedQueries();

        DialogHarness harness = await OpenDialogAsync(ct);
        IRenderedComponent<SplitEditorDialog> component = harness.Dialog;
        try
        {
            component.WaitForAssertion(
                () =>
                {
                    bool isLoading = GetField<bool>(component.Instance, "_isLoading");
                    List<StripSplitFinding> findings = GetField<List<StripSplitFinding>>(
                        component.Instance,
                        "_findings"
                    );
                    Assert.True(!isLoading && findings.Count == 1);
                },
                TimeSpan.FromSeconds(10)
            );

            Assert.False(sharedQuery.IsCompleted);
            Assert.Equal(0, _observerInterceptor.QueryCount);
            Assert.Empty(_observerContext.ChangeTracker.Entries());
            Assert.True(_factory.CreatedCount >= 1);
        }
        finally
        {
            sharedGate.Release();
            await sharedQuery.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (!harness.Reference.Result.IsCompleted)
            {
                await harness.Provider.InvokeAsync(() => InvokeCancel(harness.Dialog.Instance));
                await harness.Reference.Result.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);
        await _database.DisposeAsync().ConfigureAwait(false);
        await _observerContext.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Wraps the real service so a test can hold the findings load open and observe the lifetime
    /// token the dialog passes through.
    /// </summary>
    private sealed class GatedSplitProcessingService(ISplitProcessingService inner)
        : ISplitProcessingService
    {
        public Task? Gate { get; set; }

        public CancellationToken? LastToken { get; private set; }

        public async Task<List<StripSplitFinding>> GetSplitFindingsAsync(
            int chapterId,
            CancellationToken cancellationToken = default
        )
        {
            LastToken = cancellationToken;
            if (Gate is not null)
            {
                await Gate.WaitAsync(cancellationToken);
            }

            return await inner.GetSplitFindingsAsync(chapterId, cancellationToken);
        }

        public Task ProcessDetectionResultAsync(
            int chapterId,
            SplitDetectionResult result,
            int detectorVersion,
            CancellationToken cancellationToken
        ) =>
            inner.ProcessDetectionResultAsync(
                chapterId,
                result,
                detectorVersion,
                cancellationToken
            );

        public Task ProcessDetectionResultsAsync(
            int chapterId,
            IEnumerable<SplitDetectionResult> results,
            int detectorVersion,
            CancellationToken cancellationToken
        ) =>
            inner.ProcessDetectionResultsAsync(
                chapterId,
                results,
                detectorVersion,
                cancellationToken
            );

        public Task QueueSplitDetectionAsync(int chapterId) =>
            inner.QueueSplitDetectionAsync(chapterId);
    }
}
