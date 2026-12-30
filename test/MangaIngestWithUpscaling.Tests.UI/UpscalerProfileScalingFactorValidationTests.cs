using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.Upscaling;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
/// The scale-factor rule on the profile create/edit surfaces: <see cref="ScaleFactor.Unknown" />
/// must never validate into a save (the form disables the button and the save path re-checks),
/// while every defined 1x..4x member saves unchanged.
/// </summary>
public class UpscalerProfileScalingFactorValidationTests : BunitContext
{
    private readonly TestDatabase _database;
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();

    public UpscalerProfileScalingFactorValidationTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        Services.AddMudServices();
        Services.AddLogging();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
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
        JSInterop.Setup<bool>("mudElementRef.focusFirst").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.focusLast").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.saveFocus").SetResult(true);
        JSInterop.Setup<bool>("mudElementRef.restoreFocus").SetResult(true);
    }

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private void UseFactory()
    {
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(
            new TestDbContextFactory(_database)
        );
    }

    private static async Task SetProfileNameAsync<T>(IRenderedComponent<T> component, string name)
        where T : class, IComponent
    {
        IRenderedComponent<MudTextField<string>> field = component
            .FindComponents<MudTextField<string>>()
            .First();
        await component.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(name));
    }

    /// <summary>
    /// Drives the scaling-factor dropdown through the same bound event a selection uses, so a
    /// value the options list never offers (Unknown) can still be forced into the profile.
    /// </summary>
    private static async Task SetScalingFactorAsync<T>(
        IRenderedComponent<T> component,
        ScaleFactor factor
    )
        where T : class, IComponent
    {
        IRenderedComponent<MudSelect<ScaleFactor>> select = component
            .FindComponents<MudSelect<ScaleFactor>>()
            .Single();
        await component.InvokeAsync(() => select.Instance.ValueChanged.InvokeAsync(factor));
    }

    private static IRenderedComponent<MudButton> SaveButtonOf<T>(IRenderedComponent<T> component)
        where T : class, IComponent =>
        component
            .FindComponents<MudButton>()
            .Single(b => b.Instance.StartIcon == Icons.Material.Filled.Save);

    private async Task<int> SeedProfileAsync(ScaleFactor factor)
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        UpscalerProfile profile = new()
        {
            Name = "Seeded Profile",
            ScalingFactor = factor,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
            CreatedAt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            ModifiedAt = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
        };
        db.UpscalerProfiles.Add(profile);
        await db.SaveChangesAsync(Ct);
        return profile.Id;
    }

    [Fact]
    public async Task CreateUpscalerProfile_UnknownScalingFactor_DisablesSaveAndCannotInsert()
    {
        UseFactory();
        IRenderedComponent<CreateUpscalerProfile> component = Render<CreateUpscalerProfile>();
        await SetProfileNameAsync(component, "Profile One");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));

        // Force the value the dropdown never offers through the bound selection event.
        await SetScalingFactorAsync(component, ScaleFactor.Unknown);

        // The form's validation rejects Unknown, so the button goes disabled …
        component.WaitForAssertion(() => Assert.True(SaveButtonOf(component).Instance.Disabled));

        // … and even a click that bypasses the disabled state cannot insert anything.
        await component.InvokeAsync(() =>
            SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        Assert.Equal(0, await CountProfilesAsync());
        Assert.DoesNotContain(
            "/upscaling/profiles",
            Services.GetRequiredService<NavigationManager>().Uri,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData(ScaleFactor.OneX)]
    [InlineData(ScaleFactor.TwoX)]
    [InlineData(ScaleFactor.ThreeX)]
    [InlineData(ScaleFactor.FourX)]
    public async Task CreateUpscalerProfile_EveryDefinedScalingFactor_SavesUnchanged(
        ScaleFactor factor
    )
    {
        UseFactory();
        IRenderedComponent<CreateUpscalerProfile> component = Render<CreateUpscalerProfile>();
        await SetProfileNameAsync(component, "Profile One");
        await SetScalingFactorAsync(component, factor);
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
        UpscalerProfile saved = await db.UpscalerProfiles.SingleAsync(Ct);
        Assert.Equal(factor, saved.ScalingFactor);
    }

    [Fact]
    public async Task EditUpscalerProfile_UnknownScalingFactor_KeepsSaveDisabledAndCannotReplace()
    {
        UseFactory();
        int profileId = await SeedProfileAsync(ScaleFactor.Unknown);

        IRenderedComponent<EditUpscalerProfile> component = Render<EditUpscalerProfile>(
            parameters => parameters.Add(p => p.ProfileId, profileId)
        );
        component.WaitForAssertion(() =>
            Assert.Equal("Seeded Profile", component.Instance.Profile.Name)
        );

        // A valid name on its own would enable the button; the Unknown factor must keep it
        // disabled — the same rule the create surface applies.
        await SetProfileNameAsync(component, "Renamed Profile");
        component.WaitForAssertion(() => Assert.True(SaveButtonOf(component).Instance.Disabled));

        await component.InvokeAsync(() =>
            SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        Assert.DoesNotContain(
            "/upscaling/profiles",
            Services.GetRequiredService<NavigationManager>().Uri,
            StringComparison.Ordinal
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(1, await db.UpscalerProfiles.CountAsync(Ct));
        UpscalerProfile stored = await db.UpscalerProfiles.SingleAsync(Ct);
        Assert.Equal(profileId, stored.Id);
        // The blocked save must not have touched the row: the replacement path (soft-delete +
        // re-insert) never ran.
        Assert.Equal("Seeded Profile", stored.Name);
        Assert.False(stored.Deleted);
    }

    [Fact]
    public async Task EditUpscalerProfile_LoadsAndPreservesPreprocessingOverrides()
    {
        UseFactory();
        int profileId;
        await using (ApplicationDbContext seedDb = await _database.CreateContextAsync(Ct))
        {
            UpscalerProfile seeded = new()
            {
                Name = "Override Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Avif,
                Quality = 85,
                MaxDimensionBeforeUpscaling = 4000,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 14.5,
                SmartDownscaleFactor = 0.65,
                GrayscaleDetectionThreshold = 6.0,
            };
            seedDb.UpscalerProfiles.Add(seeded);
            await seedDb.SaveChangesAsync(Ct);
            profileId = seeded.Id;
        }

        IRenderedComponent<EditUpscalerProfile> component = Render<EditUpscalerProfile>(
            parameters => parameters.Add(p => p.ProfileId, profileId)
        );
        component.WaitForAssertion(() =>
        {
            UpscalerProfile loaded = component.Instance.Profile;
            Assert.Equal("Override Profile", loaded.Name);
            Assert.Equal(4000, loaded.MaxDimensionBeforeUpscaling);
            Assert.True(loaded.EnableSmartDownscale);
            Assert.Equal(14.5, loaded.SmartDownscaleThreshold);
            Assert.Equal(0.65, loaded.SmartDownscaleFactor);
            Assert.Equal(6.0, loaded.GrayscaleDetectionThreshold);
        });

        await SetProfileNameAsync(component, "Renamed Override Profile");
        component.WaitForAssertion(() => Assert.False(SaveButtonOf(component).Instance.Disabled));
        await component.InvokeAsync(() =>
            SaveButtonOf(component).Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        await using ApplicationDbContext verifyDb = await _database.CreateContextAsync(Ct);
        UpscalerProfile saved = await verifyDb.UpscalerProfiles.SingleAsync(p => !p.Deleted, Ct);
        Assert.Equal("Renamed Override Profile", saved.Name);
        Assert.Equal(4000, saved.MaxDimensionBeforeUpscaling);
        Assert.True(saved.EnableSmartDownscale);
        Assert.Equal(14.5, saved.SmartDownscaleThreshold);
        Assert.Equal(0.65, saved.SmartDownscaleFactor);
        Assert.Equal(6.0, saved.GrayscaleDetectionThreshold);
    }

    private async Task<int> CountProfilesAsync()
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        return await db.UpscalerProfiles.CountAsync(Ct);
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
}
