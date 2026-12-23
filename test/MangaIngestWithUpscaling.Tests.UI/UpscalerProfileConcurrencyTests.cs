using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.Upscaling;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class UpscalerProfileConcurrencyTests : BunitContext
{
    private readonly TestDatabase _database;
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly IDialogService _dialogService = Substitute.For<IDialogService>();

    public UpscalerProfileConcurrencyTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        Services.AddMudServices();
        Services.AddLogging();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_snackbar);
        Services.AddSingleton(_dialogService);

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

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private TestDbContextFactory UseFactory(params IInterceptor[] interceptors)
    {
        var factory = new TestDbContextFactory(_database, interceptors);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(factory);
        return factory;
    }

    private static async Task SetProfileNameAsync<T>(IRenderedComponent<T> component, string name)
        where T : class, Microsoft.AspNetCore.Components.IComponent
    {
        IRenderedComponent<MudTextField<string>> field = component
            .FindComponents<MudTextField<string>>()
            .First();
        await component.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(name));
    }

    private static IRenderedComponent<MudButton> SaveButtonOf<T>(IRenderedComponent<T> component)
        where T : class, Microsoft.AspNetCore.Components.IComponent =>
        component
            .FindComponents<MudButton>()
            .Single(b => b.Instance.StartIcon == Icons.Material.Filled.Save);

    private async Task<int> CountProfilesAsync(bool ignoreFilters = false)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        return ignoreFilters
            ? await db.UpscalerProfiles.IgnoreQueryFilters().CountAsync(Ct)
            : await db.UpscalerProfiles.CountAsync(Ct);
    }

    private int CountProfilesSync(bool ignoreFilters = false)
    {
        using ApplicationDbContext db = _database.CreateContext();
        return ignoreFilters
            ? db.UpscalerProfiles.IgnoreQueryFilters().Count()
            : db.UpscalerProfiles.Count();
    }

    private async Task<int> SeedProfileAsync(string name = "Old Profile")
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        var profile = new UpscalerProfile
        {
            Name = name,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
            CreatedAt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            ModifiedAt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
        };
        db.UpscalerProfiles.Add(profile);
        await db.SaveChangesAsync(Ct);
        return profile.Id;
    }

    private async Task<SeedData> SeedProfileWithReferencesAsync()
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        var profile = new UpscalerProfile
        {
            Name = "Old Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
            CreatedAt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            ModifiedAt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
        };
        db.UpscalerProfiles.Add(profile);
        await db.SaveChangesAsync(Ct);

        var library = new Library
        {
            Name = "Profile Library",
            NotUpscaledLibraryPath = "/test/originals",
            UpscaledLibraryPath = "/test/upscaled",
            UpscalerProfileId = profile.Id,
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(Ct);

        var manga = new Manga
        {
            PrimaryTitle = "Profile Manga",
            LibraryId = library.Id,
            Library = library,
            UpscalerProfilePreferenceId = profile.Id,
        };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(Ct);

        return new SeedData(profile.Id, profile.CreatedAt, library.Id, manga.Id);
    }

    // ----- CreateUpscalerProfile -----

    [Fact]
    public async Task CreateUpscalerProfile_DoubleClickWhileSaving_InsertsOnlyOneProfile()
    {
        var gateStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var interceptor = new BlockingSaveInterceptor
        {
            OnSavingAsync = async (_, ct) =>
            {
                gateStarted.TrySetResult(true);
                await release.Task.WaitAsync(ct);
            },
        };
        TestDbContextFactory factory = UseFactory(interceptor);

        IRenderedComponent<CreateUpscalerProfile> component = Render<CreateUpscalerProfile>();
        await SetProfileNameAsync(component, "Profile One");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));

        await component.InvokeAsync(() =>
        {
            _ = SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, factory.CreatedCount);

        // A second click while the first save is in flight must be rejected by the guard.
        await component.InvokeAsync(() =>
        {
            _ = SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        release.TrySetResult(true);
        component.WaitForAssertion(
            () =>
            {
                Assert.Equal(1, CountProfilesSync());
                Assert.EndsWith(
                    "/upscaling/profiles",
                    Services.GetRequiredService<NavigationManager>().Uri
                );
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);
        Assert.Equal(1, await CountProfilesAsync());
    }

    [Fact]
    public async Task CreateUpscalerProfile_SaveFailure_ReportsErrorAndStaysOnPage()
    {
        var interceptor = new BlockingSaveInterceptor
        {
            OnSavingAsync = (_, _) => Task.FromException(new InvalidOperationException("boom")),
        };
        UseFactory(interceptor);

        IRenderedComponent<CreateUpscalerProfile> component = Render<CreateUpscalerProfile>();
        await SetProfileNameAsync(component, "Profile One");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));

        await component.InvokeAsync(() =>
            SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error_CreateFailed", Severity.Error);
                Assert.False(SaveButtonOf(component).Instance.Disabled);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.DoesNotContain(
            "/upscaling/profiles",
            Services.GetRequiredService<NavigationManager>().Uri,
            StringComparison.Ordinal
        );
        Assert.Equal(0, await CountProfilesAsync());
    }

    // ----- EditUpscalerProfile -----

    [Fact]
    public async Task EditUpscalerProfile_Save_ReplacesProfileAndRepointsReferences()
    {
        SeedData seed = await SeedProfileWithReferencesAsync();
        UseFactory();

        IRenderedComponent<EditUpscalerProfile> component = Render<EditUpscalerProfile>(
            parameters => parameters.Add(p => p.ProfileId, seed.ProfileId)
        );
        component.WaitForAssertion(() =>
            Assert.Equal("Old Profile", component.Instance.Profile.Name)
        );

        await SetProfileNameAsync(component, "Renamed Profile");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));
        await component.InvokeAsync(() =>
            SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
                Assert.EndsWith(
                    "/upscaling/profiles",
                    Services.GetRequiredService<NavigationManager>().Uri
                ),
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        List<UpscalerProfile> profiles = await db
            .UpscalerProfiles.IgnoreQueryFilters()
            .ToListAsync(Ct);
        Assert.Equal(2, profiles.Count);
        UpscalerProfile old = profiles.Single(p => p.Id == seed.ProfileId);
        Assert.True(old.Deleted);
        UpscalerProfile replacement = profiles.Single(p => p.Id != seed.ProfileId);
        Assert.False(replacement.Deleted);
        Assert.Equal("Renamed Profile", replacement.Name);
        Assert.Equal(old.CreatedAt, replacement.CreatedAt);

        Library library = await db.Libraries.SingleAsync(l => l.Id == seed.LibraryId, Ct);
        Assert.Equal(replacement.Id, library.UpscalerProfileId);
        Manga manga = await db.MangaSeries.SingleAsync(m => m.Id == seed.MangaId, Ct);
        Assert.Equal(replacement.Id, manga.UpscalerProfilePreferenceId);
    }

    [Fact]
    public async Task EditUpscalerProfile_SaveFailure_RollsBackAndLeavesOldProfileActive()
    {
        SeedData seed = await SeedProfileWithReferencesAsync();
        var interceptor = new FailingCommandInterceptor
        {
            FailWhen = cmd =>
                cmd.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && cmd.CommandText.Contains("\"Libraries\"", StringComparison.OrdinalIgnoreCase),
        };
        UseFactory(interceptor);

        IRenderedComponent<EditUpscalerProfile> component = Render<EditUpscalerProfile>(
            parameters => parameters.Add(p => p.ProfileId, seed.ProfileId)
        );
        component.WaitForAssertion(() =>
            Assert.Equal("Old Profile", component.Instance.Profile.Name)
        );

        await SetProfileNameAsync(component, "Should Not Persist");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));
        await component.InvokeAsync(() =>
            SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error_SaveFailed", Severity.Error);
                Assert.False(SaveButtonOf(component).Instance.Disabled);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.DoesNotContain(
            "/upscaling/profiles",
            Services.GetRequiredService<NavigationManager>().Uri,
            StringComparison.Ordinal
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        List<UpscalerProfile> profiles = await db
            .UpscalerProfiles.IgnoreQueryFilters()
            .ToListAsync(Ct);
        UpscalerProfile only = Assert.Single(profiles);
        Assert.Equal(seed.ProfileId, only.Id);
        Assert.False(only.Deleted);
        Assert.Equal("Old Profile", only.Name);

        Library library = await db.Libraries.SingleAsync(l => l.Id == seed.LibraryId, Ct);
        Assert.Equal(seed.ProfileId, library.UpscalerProfileId);
        Manga manga = await db.MangaSeries.SingleAsync(m => m.Id == seed.MangaId, Ct);
        Assert.Equal(seed.ProfileId, manga.UpscalerProfilePreferenceId);
    }

    [Fact]
    public async Task EditUpscalerProfile_DoubleSubmit_SavesOnlyOneReplacement()
    {
        SeedData seed = await SeedProfileWithReferencesAsync();
        var gateStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var interceptor = new BlockingSaveInterceptor
        {
            OnSavingAsync = async (_, ct) =>
            {
                gateStarted.TrySetResult(true);
                await release.Task.WaitAsync(ct);
            },
        };
        TestDbContextFactory factory = UseFactory(interceptor);

        IRenderedComponent<EditUpscalerProfile> component = Render<EditUpscalerProfile>(
            parameters => parameters.Add(p => p.ProfileId, seed.ProfileId)
        );
        component.WaitForAssertion(() =>
            Assert.Equal("Old Profile", component.Instance.Profile.Name)
        );
        await SetProfileNameAsync(component, "Renamed Profile");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));

        await component.InvokeAsync(() =>
        {
            _ = SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(2, factory.CreatedCount); // load + first save
        Assert.Equal(1, interceptor.SaveCount);

        await component.InvokeAsync(() =>
        {
            _ = SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        Assert.Equal(2, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        release.TrySetResult(true);
        component.WaitForAssertion(
            () =>
            {
                Assert.Equal(2, CountProfilesSync(ignoreFilters: true));
                Assert.Equal(1, CountProfilesSync());
                Assert.EndsWith(
                    "/upscaling/profiles",
                    Services.GetRequiredService<NavigationManager>().Uri
                );
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.Equal(2, factory.CreatedCount);
        Assert.Equal(2, interceptor.SaveCount); // first flow: insert/delete + trailing save
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        List<UpscalerProfile> profiles = await db
            .UpscalerProfiles.IgnoreQueryFilters()
            .ToListAsync(Ct);
        Assert.Equal(2, profiles.Count);
        Assert.Single(profiles, p => !p.Deleted);
    }

    [Fact]
    public async Task EditUpscalerProfile_ProfileDeletedByOtherWriter_ReportsErrorAndNavigates()
    {
        int profileId = await SeedProfileAsync();
        UseFactory();

        IRenderedComponent<EditUpscalerProfile> component = Render<EditUpscalerProfile>(
            parameters => parameters.Add(p => p.ProfileId, profileId)
        );
        component.WaitForAssertion(() =>
            Assert.Equal("Old Profile", component.Instance.Profile.Name)
        );

        await using (ApplicationDbContext other = await _database.CreateContextAsync(Ct))
        {
            UpscalerProfile row = await other.UpscalerProfiles.SingleAsync(
                p => p.Id == profileId,
                Ct
            );
            row.Deleted = true;
            await other.SaveChangesAsync(Ct);
        }

        await SetProfileNameAsync(component, "Renamed Profile");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));
        await component.InvokeAsync(() =>
            SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error_ProfileNotFound", Severity.Error);
                Assert.EndsWith(
                    "/upscaling/profiles",
                    Services.GetRequiredService<NavigationManager>().Uri
                );
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        List<UpscalerProfile> profiles = await db
            .UpscalerProfiles.IgnoreQueryFilters()
            .ToListAsync(Ct);
        UpscalerProfile only = Assert.Single(profiles);
        Assert.Equal(profileId, only.Id);
        Assert.True(only.Deleted);
    }

    // ----- UpscalerProfiles -----

    private void ConfirmDeleteDialogReturns(bool? answer)
    {
        _dialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(Task.FromResult(answer));
    }

    private static IRenderedComponent<MudIconButton> DeleteButton(
        IRenderedComponent<UpscalerProfiles> component
    ) =>
        component
            .FindComponents<MudIconButton>()
            .Single(b => b.Instance.Icon == Icons.Material.Filled.Delete);

    [Fact]
    public async Task UpscalerProfiles_Delete_WhenAlreadyDeletedByOtherWriter_SucceedsWithoutError()
    {
        int profileId = await SeedProfileAsync("Alpha Profile");
        UseFactory();
        ConfirmDeleteDialogReturns(true);

        IRenderedComponent<UpscalerProfiles> component = Render<UpscalerProfiles>();
        component.WaitForAssertion(() => Assert.Contains("Alpha Profile", component.Markup));

        await using (ApplicationDbContext other = await _database.CreateContextAsync(Ct))
        {
            UpscalerProfile row = await other.UpscalerProfiles.SingleAsync(
                p => p.Id == profileId,
                Ct
            );
            row.Deleted = true;
            await other.SaveChangesAsync(Ct);
        }

        await component.InvokeAsync(() =>
            DeleteButton(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Snackbar_Deleted", Severity.Success);
                Assert.DoesNotContain("Alpha Profile", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar.DidNotReceive().Add("Error_DeleteFailed", Severity.Error);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        UpscalerProfile deleted = await db
            .UpscalerProfiles.IgnoreQueryFilters()
            .SingleAsync(p => p.Id == profileId, Ct);
        Assert.True(deleted.Deleted);
    }

    [Fact]
    public async Task UpscalerProfiles_DoubleClickDelete_OpensOneConfirmationAndDeletesOnce()
    {
        int profileId = await SeedProfileAsync("Alpha Profile");
        UseFactory();
        var dialogStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        async Task<bool?> WaitForReleaseAsync()
        {
            dialogStarted.TrySetResult(true);
            await release.Task.WaitAsync(Ct);
            return true;
        }

        _dialogService
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(_ => WaitForReleaseAsync());

        IRenderedComponent<UpscalerProfiles> component = Render<UpscalerProfiles>();
        component.WaitForAssertion(() => Assert.Contains("Alpha Profile", component.Markup));

        await component.InvokeAsync(() =>
        {
            _ = DeleteButton(component).Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The second click while the first confirmation is open must not open another dialog.
        await component.InvokeAsync(() =>
        {
            _ = DeleteButton(component).Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        _ = _dialogService
            .Received(1)
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DialogOptions>()
            );

        release.TrySetResult(true);
        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Snackbar_Deleted", Severity.Success);
                Assert.DoesNotContain("Alpha Profile", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.Equal(0, await CountProfilesAsync());
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        UpscalerProfile deleted = await db
            .UpscalerProfiles.IgnoreQueryFilters()
            .SingleAsync(p => p.Id == profileId, Ct);
        Assert.True(deleted.Deleted);
    }

    [Fact]
    public async Task UpscalerProfiles_CancelDelete_LeavesProfileAndDoesNotReload()
    {
        int profileId = await SeedProfileAsync("Alpha Profile");
        TestDbContextFactory factory = UseFactory();
        ConfirmDeleteDialogReturns(false);

        IRenderedComponent<UpscalerProfiles> component = Render<UpscalerProfiles>();
        component.WaitForAssertion(() => Assert.Contains("Alpha Profile", component.Markup));
        int contextsAfterLoad = factory.CreatedCount;

        await component.InvokeAsync(() =>
            DeleteButton(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        Assert.Equal(contextsAfterLoad, factory.CreatedCount);
        Assert.DoesNotContain(_snackbar.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(ISnackbar.Add)
        );
        Assert.Contains("Alpha Profile", component.Markup);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        UpscalerProfile row = await db.UpscalerProfiles.SingleAsync(p => p.Id == profileId, Ct);
        Assert.False(row.Deleted);
    }

    [Fact]
    public async Task UpscalerProfiles_DeleteFailure_ReportsErrorAndKeepsProfile()
    {
        int profileId = await SeedProfileAsync("Alpha Profile");
        var interceptor = new BlockingSaveInterceptor
        {
            OnSavingAsync = (_, _) => Task.FromException(new InvalidOperationException("boom")),
        };
        UseFactory(interceptor);
        ConfirmDeleteDialogReturns(true);

        IRenderedComponent<UpscalerProfiles> component = Render<UpscalerProfiles>();
        component.WaitForAssertion(() => Assert.Contains("Alpha Profile", component.Markup));

        await component.InvokeAsync(() =>
            DeleteButton(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () => _snackbar.Received(1).Add("Error_DeleteFailed", Severity.Error),
            TimeSpan.FromSeconds(10)
        );
        _snackbar.DidNotReceive().Add("Snackbar_Deleted", Severity.Success);
        component.WaitForAssertion(() => Assert.Contains("Alpha Profile", component.Markup));

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        UpscalerProfile row = await db.UpscalerProfiles.SingleAsync(p => p.Id == profileId, Ct);
        Assert.False(row.Deleted);
    }

    [Fact]
    public async Task UpscalerProfiles_DeleteReloadFailure_StillReportsSuccessWithoutMutationError()
    {
        int profileId = await SeedProfileAsync("Alpha Profile");
        var failing = new FailingCommandInterceptor();
        var arming = new BlockingSaveInterceptor
        {
            // Arm after the delete's own row read: the next SELECT is the post-delete reload.
            OnSavingAsync = (_, _) =>
            {
                failing.FailWhen = cmd =>
                    cmd.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase);
                return Task.CompletedTask;
            },
        };
        UseFactory(failing, arming);
        ConfirmDeleteDialogReturns(true);

        IRenderedComponent<UpscalerProfiles> component = Render<UpscalerProfiles>();
        component.WaitForAssertion(() => Assert.Contains("Alpha Profile", component.Markup));

        await component.InvokeAsync(() =>
            DeleteButton(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Snackbar_Deleted", Severity.Success);
                _snackbar.Received(1).Add("Error_RefreshFailed", Severity.Error);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar.DidNotReceive().Add("Error_DeleteFailed", Severity.Error);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        UpscalerProfile deleted = await db
            .UpscalerProfiles.IgnoreQueryFilters()
            .SingleAsync(p => p.Id == profileId, Ct);
        Assert.True(deleted.Deleted);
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

    private sealed record SeedData(int ProfileId, DateTime CreatedAt, int LibraryId, int MangaId);
}
