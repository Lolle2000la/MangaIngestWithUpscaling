using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.FileSystem;
using MangaIngestWithUpscaling.Components.Libraries;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.Extensions.Localization;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI.Libraries;

public class EditLibraryPageTests : BunitContext
{
    private readonly BlockingQueryInterceptor _interceptor = new();
    private InterceptingTestDatabase _testDb = null!;
    private ApplicationDbContext _dbContext = null!;

    public EditLibraryPageTests()
    {
        _testDb = InterceptingTestDatabase.Create(_interceptor, _interceptor.ReleaseAll);
        _dbContext = _testDb.Context;
        RegisterServices();
    }

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(Substitute.For<IDialogService>());
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddSingleton(Substitute.For<FolderPickerViewModel>());
        Services.AddSingleton(new CircuitDbContextGate());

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

    private static bool IsLibrariesQuery(DbCommand command) =>
        command.CommandText.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase);

    private static bool IsUpscalerProfilesQuery(DbCommand command) =>
        command.CommandText.Contains("\"UpscalerProfiles\"", StringComparison.OrdinalIgnoreCase);

    private SeedData SeedLibraryWithProfiles()
    {
        UpscalerProfile primaryProfile = new()
        {
            Name = "Profile Alpha",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        UpscalerProfile secondaryProfile = new()
        {
            Name = "Profile Beta",
            ScalingFactor = ScaleFactor.FourX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
        };
        _dbContext.UpscalerProfiles.AddRange(primaryProfile, secondaryProfile);
        _dbContext.SaveChanges();

        const string ingestPath = "/test/library-ingest";
        Library library = new()
        {
            Name = "Portal Library",
            IngestPaths = [new LibraryIngestPath { Path = ingestPath, SortOrder = 0 }],
            NotUpscaledLibraryPath = "/test/library-originals",
            UpscaledLibraryPath = "/test/library-upscaled",
            UpscaleOnIngest = true,
            UpscalerProfileId = primaryProfile.Id,
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        _dbContext.Libraries.Add(library);
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        return new SeedData(
            library.Id,
            library.Name,
            ingestPath,
            primaryProfile.Id,
            primaryProfile.Name,
            secondaryProfile.Id,
            secondaryProfile.Name
        );
    }

    private int SeedProfilesOnly()
    {
        UpscalerProfile profile = new()
        {
            Name = "Create Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        _dbContext.UpscalerProfiles.Add(profile);
        _dbContext.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        return profile.Id;
    }

    [Fact]
    public async Task EditLibrary_WhileLoadsAreInFlight_ShowsLoadingAndDoesNotRenderForm()
    {
        SeedData seed = SeedLibraryWithProfiles();
        QueryGate libraryGate = _interceptor.Block(IsLibrariesQuery);
        QueryGate profilesGate = _interceptor.Block(IsUpscalerProfilesQuery);

        IRenderedComponent<EditLibrary> component = Render<EditLibrary>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );

        try
        {
            // Render has committed the initial loading render: OnInitializedAsync ran up to the
            // first gated query and yielded, so the load task is in flight and the markup already
            // shows the loading state. Assert that state directly - WaitForAssertion would poll
            // within its one-second default window, which can expire before the load continuations
            // run on a loaded machine. The gate waits are only failure safety bounds; the gate
            // signals are what the test actually synchronizes on.
            await libraryGate.Started.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );
            Assert.False(component.Instance.LoadingTask.IsCompleted);
            Assert.Empty(component.FindComponents<EditLibraryForm>());
            Assert.Contains("Loading...", component.Markup);
            Assert.False(profilesGate.Started.IsCompleted);

            libraryGate.Release();
            await profilesGate.Started.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            // The library query finished but the profiles query is still in flight: the form must
            // still be gated so nothing can touch the scoped context concurrently.
            Assert.False(component.Instance.LoadingTask.IsCompleted);
            Assert.Empty(component.FindComponents<EditLibraryForm>());
            Assert.Contains("Loading...", component.Markup);

            // Releasing the profiles gate lets the load finish, which drives the remaining
            // initialization continuations and ends with the page re-rendering the form. Wait for
            // both pushed signals - the load task and the render it triggers - instead of polling
            // the markup.
            TaskCompletionSource<bool> formRendered = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            void OnFormRendered(object? sender, EventArgs args) => formRendered.TrySetResult(true);
            component.OnAfterRender += OnFormRendered;
            try
            {
                profilesGate.Release();

                await component.Instance.LoadingTask.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    Xunit.TestContext.Current.CancellationToken
                );
                await formRendered.Task.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    Xunit.TestContext.Current.CancellationToken
                );
            }
            finally
            {
                component.OnAfterRender -= OnFormRendered;
            }

            // The form render is committed; assert the final state directly.
            IRenderedComponent<EditLibraryForm> form = Assert.Single(
                component.FindComponents<EditLibraryForm>()
            );
            Assert.Equal(seed.LibraryId, form.Instance.Library.Id);
            Assert.Equal(seed.LibraryName, form.Instance.Library.Name);
            Assert.Contains(form.Instance.Library.IngestPaths, path =>
                path.Path == seed.IngestPath
            );
            Assert.Contains(form.Instance.UpscalerProfiles, profile =>
                profile.Id == seed.PrimaryProfileId && profile.Name == seed.PrimaryProfileName
            );
            Assert.Contains(form.Instance.UpscalerProfiles, profile =>
                profile.Name == seed.SecondaryProfileName
            );
            // Query the committed render tree through the page's own markup: a descendant
            // component's cached markup may lag the batch that first rendered it.
            Assert.Contains(component.FindAll("input"), input =>
                input.GetAttribute("value") == seed.LibraryName
            );
            Assert.Contains(component.FindComponents<FolderPicker>(), picker =>
                picker.Instance.SelectedPath == seed.IngestPath
            );
            Assert.DoesNotContain("Library not found.", component.Markup);

            // Upscaling is not the active tab, so its MudSelectItem children only exist once the
            // tab content is initialized. Visit it and verify the profile options are bound by id.
            IRenderedComponent<MudTabs> tabs = component.FindComponent<MudTabs>();
            TaskCompletionSource<bool> tabRendered = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            void OnTabRendered(object? sender, EventArgs args) => tabRendered.TrySetResult(true);
            component.OnAfterRender += OnTabRendered;
            try
            {
                await component.InvokeAsync(() => tabs.Instance.ActivatePanelAsync(2));
                await tabRendered.Task.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    Xunit.TestContext.Current.CancellationToken
                );
            }
            finally
            {
                component.OnAfterRender -= OnTabRendered;
            }

            var profileItems = component.FindComponents<MudSelectItem<int?>>();
            Assert.Contains(profileItems, item => item.Instance.Value == seed.PrimaryProfileId);
            Assert.Contains(profileItems, item => item.Instance.Value == seed.SecondaryProfileId);
        }
        finally
        {
            libraryGate.Release();
            profilesGate.Release();
        }
    }

    [Fact]
    public void EditLibrary_MissingLibraryId_ShowsNotFoundWithoutRenderingFormOrQuerying()
    {
        _interceptor.ThrowOnQuery = true;

        IRenderedComponent<EditLibrary> component = Render<EditLibrary>(parameters =>
            parameters.Add(p => p.LibraryId, (int?)null)
        );

        component.WaitForAssertion(() =>
        {
            Assert.Contains("Library not found.", component.Markup);
            Assert.Contains("Back to Libraries", component.Markup);
            Assert.NotEmpty(component.FindAll("a[href='/libraries']"));
            Assert.Empty(component.FindComponents<EditLibraryForm>());
            Assert.Empty(component.FindComponents<FolderPicker>());
        });
        Assert.Equal(0, _interceptor.QueryCount);
    }

    [Fact]
    public void EditLibrary_NonexistentLibraryId_ShowsNotFoundWithoutRenderingFormOrLoadingProfiles()
    {
        SeedLibraryWithProfiles();
        _interceptor.ResetObservedQueries();
        _interceptor.ThrowWhen = IsUpscalerProfilesQuery;

        IRenderedComponent<EditLibrary> component = Render<EditLibrary>(parameters =>
            parameters.Add(p => p.LibraryId, 987654321)
        );

        component.WaitForAssertion(() =>
        {
            Assert.Contains("Library not found.", component.Markup);
            Assert.Contains("Back to Libraries", component.Markup);
            Assert.NotEmpty(component.FindAll("a[href='/libraries']"));
            Assert.Empty(component.FindComponents<EditLibraryForm>());
            Assert.Empty(component.FindComponents<FolderPicker>());
        });

        Assert.Contains(_interceptor.CommandTexts, sql =>
            sql.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase)
        );
        Assert.DoesNotContain(_interceptor.CommandTexts, sql =>
            sql.Contains("\"UpscalerProfiles\"", StringComparison.OrdinalIgnoreCase)
        );
    }

    [Fact]
    public void EditLibraryForm_DoesNotQueryContextAndRendersProvidedProfiles()
    {
        _interceptor.ThrowOnQuery = true;

        Library library = new()
        {
            Id = 42,
            Name = "Direct Library",
            IngestPaths = [new LibraryIngestPath { Path = "/direct/ingest", SortOrder = 0 }],
            NotUpscaledLibraryPath = "/direct/library",
            UpscaledLibraryPath = "/direct/upscaled",
            UpscaleOnIngest = false,
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        List<UpscalerProfile> profiles =
        [
            new()
            {
                Id = 7,
                Name = "Direct Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            },
        ];

        IRenderedComponent<EditLibraryForm> component = Render<EditLibraryForm>(parameters =>
        {
            parameters.Add(p => p.Library, library);
            parameters.Add(p => p.UpscalerProfiles, profiles);
        });

        Assert.Same(profiles, component.Instance.UpscalerProfiles);
        Assert.Equal("Direct Profile", component.Instance.UpscalerProfiles[0].Name);
        Assert.Contains(component.FindComponents<MudInput<string>>(), input =>
            input.Find("input").GetAttribute("value") == "Direct Library"
        );
        Assert.Contains(component.FindComponents<FolderPicker>(), picker =>
            picker.Instance.SelectedPath == "/direct/ingest"
        );
        Assert.Equal(0, _interceptor.QueryCount);
    }

    [Fact]
    public async Task CreateLibrary_WhileProfilesLoad_DoesNotRenderFormUntilProfilesAreReady()
    {
        int profileId = SeedProfilesOnly();
        _interceptor.ResetObservedQueries();
        QueryGate profilesGate = _interceptor.Block(IsUpscalerProfilesQuery);

        IRenderedComponent<CreateLibrary> component = Render<CreateLibrary>();
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;

        try
        {
            // Render has committed the initial loading render: OnInitializedAsync ran up to the
            // gated profiles query and yielded, so the markup already shows the loading state.
            // Assert that state directly - WaitForAssertion runs its check on the renderer's
            // dispatcher, and under thread-pool starvation the check may never run before its
            // default wait window expires. The gate waits are only failure safety bounds; the gate
            // signals are what the test actually synchronizes on.
            await profilesGate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Empty(component.FindComponents<EditLibraryForm>());
            Assert.Contains("Loading...", component.Markup);

            // Releasing the profiles gate lets the load finish and trigger the render that shows
            // the form. Wait for that pushed render signal instead of polling the markup.
            TaskCompletionSource<bool> formRendered = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            void OnFormRendered(object? sender, EventArgs args) => formRendered.TrySetResult(true);
            component.OnAfterRender += OnFormRendered;
            try
            {
                profilesGate.Release();
                await formRendered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            finally
            {
                component.OnAfterRender -= OnFormRendered;
            }

            // The form render is committed; assert the final state directly.
            IRenderedComponent<EditLibraryForm> form = Assert.Single(
                component.FindComponents<EditLibraryForm>()
            );
            Assert.Contains(form.Instance.UpscalerProfiles, profile =>
                profile.Id == profileId && profile.Name == "Create Profile"
            );
            // The form's OnInitialized adds the default ingest path once it is finally rendered.
            Assert.Single(form.Instance.Library.IngestPaths);
        }
        finally
        {
            profilesGate.Release();
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _interceptor.ReleaseAll();
        // Run the whole teardown on the thread pool: bUnit's service-provider disposal (which disposes
        // the shared ApplicationDbContext) and the database drop both resume async continuations, and
        // resuming them on the renderer's synchronization context can deadlock - the same reason
        // TestDatabaseFactory.Create runs on the thread pool.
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

    private sealed record SeedData(
        int LibraryId,
        string LibraryName,
        string IngestPath,
        int PrimaryProfileId,
        string PrimaryProfileName,
        int SecondaryProfileId,
        string SecondaryProfileName
    );
}
