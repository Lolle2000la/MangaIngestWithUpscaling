using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.Libraries.FilteredImages;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class FilteredImagesConcurrencyTests : BunitContext
{
    private readonly TestDatabase _database;
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly IDialogService _dialogService = Substitute.For<IDialogService>();
    private readonly IImageFilterService _imageFilterService =
        Substitute.For<IImageFilterService>();
    private readonly ITaskQueue _taskQueue = Substitute.For<ITaskQueue>();
    private DialogOptions? _capturedDialogOptions;

    public FilteredImagesConcurrencyTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        Services.AddMudServices();
        Services.AddLogging();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_snackbar);
        Services.AddSingleton(_dialogService);
        Services.AddSingleton(_imageFilterService);
        Services.AddSingleton(_taskQueue);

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

    private async Task<SeededLibrary> SeedLibraryWithFilteredImageAsync(
        string description = "Old description",
        string fileName = "bad.png"
    )
    {
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        var library = new Library
        {
            Name = "Filter Library",
            NotUpscaledLibraryPath = "/test/originals",
            UpscaledLibraryPath = "/test/upscaled",
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(Ct);

        var image = new FilteredImage
        {
            LibraryId = library.Id,
            Library = library,
            OriginalFileName = fileName,
            Description = description,
            ContentHash = "hash1",
            MimeType = "image/png",
            DateAdded = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        };
        db.FilteredImages.Add(image);
        await db.SaveChangesAsync(Ct);

        return new SeededLibrary(library.Id, image.Id);
    }

    private static async Task SetDescriptionAsync<T>(IRenderedComponent<T> component, string value)
        where T : class, Microsoft.AspNetCore.Components.IComponent
    {
        IRenderedComponent<MudTextField<string>> field = component
            .FindComponents<MudTextField<string>>()
            .Single(f => f.Instance.Label == "Label_Description");
        await component.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(value));
    }

    private static async Task SetCbzPathAsync<T>(IRenderedComponent<T> component, string value)
        where T : class, Microsoft.AspNetCore.Components.IComponent
    {
        IRenderedComponent<MudTextField<string>> field = component
            .FindComponents<MudTextField<string>>()
            .Single(f => f.Instance.Label == "Label_CbzPath");
        await component.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(value));
    }

    private static IRenderedComponent<MudButton> ButtonByText<T>(
        IRenderedComponent<T> component,
        string text
    )
        where T : class, Microsoft.AspNetCore.Components.IComponent =>
        component
            .FindComponents<MudButton>()
            .Single(b => b.Markup.Contains(text, StringComparison.Ordinal));

    private static IRenderedComponent<MudIconButton> RowButton<T>(
        IRenderedComponent<T> component,
        string icon
    )
        where T : class, Microsoft.AspNetCore.Components.IComponent =>
        component.FindComponents<MudIconButton>().Single(b => b.Instance.Icon == icon);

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

    private IDialogReference SetupDialogResult<TDialog>(DialogResult result)
        where TDialog : Microsoft.AspNetCore.Components.IComponent
    {
        IDialogReference dialogReference = Substitute.For<IDialogReference>();
        dialogReference.Result.Returns(Task.FromResult<DialogResult?>(result));
        _dialogService
            .ShowAsync<TDialog>(
                Arg.Any<string>(),
                Arg.Any<DialogParameters>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(ci =>
            {
                _capturedDialogOptions = ci.ArgAt<DialogOptions>(2);
                return Task.FromResult(dialogReference);
            });
        return dialogReference;
    }

    private async Task<(
        IRenderedComponent<MudDialogProvider> Provider,
        IDialogReference Dialog
    )> ShowDialogAsync<TDialog>(DialogParameters parameters)
        where TDialog : Microsoft.AspNetCore.Components.IComponent
    {
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<TDialog>(title: null, parameters);
        return (provider, dialog);
    }

    private void SetupImageFilterService()
    {
        _imageFilterService.CalculateContentHash(Arg.Any<byte[]>()).Returns("hash1");
        _imageFilterService
            .GenerateThumbnailBase64Async(Arg.Any<byte[]>(), Arg.Any<int>())
            .Returns("thumb");
        _imageFilterService
            .CreateFilteredImageFromBytesAsync(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(ci =>
            {
                Library library = ci.ArgAt<Library>(2);
                // Mirror the real service: the 4th argument is the mime type and the 5th the
                // description, so passing them in the wrong order changes the returned entity.
                string? mimeType = ci.ArgAt<string?>(3);
                string? description = ci.ArgAt<string?>(4);
                return new FilteredImage
                {
                    Library = library,
                    LibraryId = library.Id,
                    OriginalFileName = ci.ArgAt<string>(1),
                    Description = description ?? string.Empty,
                    ContentHash = "hash1",
                    MimeType = string.IsNullOrEmpty(mimeType) ? "image/png" : mimeType,
                    ThumbnailBase64 = "thumb",
                    DateAdded = DateTime.UtcNow,
                };
            });
    }

    private static async Task SelectFileAsync<T>(
        IRenderedComponent<T> component,
        string fileName,
        byte[] bytes
    )
        where T : class, Microsoft.AspNetCore.Components.IComponent
    {
        IBrowserFile file = Substitute.For<IBrowserFile>();
        file.Name.Returns(fileName);
        file.Size.Returns(bytes.Length);
        file.OpenReadStream(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream(bytes));

        IRenderedComponent<MudFileUpload<IBrowserFile>> upload = component.FindComponent<
            MudFileUpload<IBrowserFile>
        >();
        await component.InvokeAsync(() => upload.Instance.FilesChanged.InvokeAsync(file));
    }

    // ----- EditImageFilterDialog -----

    [Fact]
    public async Task EditImageFilterDialog_Cancel_LeavesTrackedEntityAndDatabaseUnchanged()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        UseFactory();
        await using ApplicationDbContext shared = await _database.CreateContextAsync(Ct);
        FilteredImage tracked = await shared.FilteredImages.SingleAsync(
            f => f.Id == seed.ImageId,
            Ct
        );

        var (provider, dialog) = await ShowDialogAsync<EditImageFilterDialog>(
            new DialogParameters { ["FilteredImage"] = tracked }
        );

        await SetDescriptionAsync(provider, "Draft description");
        await provider.InvokeAsync(() =>
            ButtonByText(provider, "Cancel").Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogResult? result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(result);
        Assert.True(result!.Canceled);
        Assert.Equal("Old description", tracked.Description);
        Assert.All(shared.ChangeTracker.Entries(), entry =>
            Assert.Equal(EntityState.Unchanged, entry.State)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        FilteredImage row = await db.FilteredImages.SingleAsync(f => f.Id == seed.ImageId, Ct);
        Assert.Equal("Old description", row.Description);
    }

    [Fact]
    public async Task EditImageFilterDialog_Save_UpdatesDatabaseThroughFreshContext()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        UseFactory();
        await using ApplicationDbContext shared = await _database.CreateContextAsync(Ct);
        FilteredImage tracked = await shared.FilteredImages.SingleAsync(
            f => f.Id == seed.ImageId,
            Ct
        );

        var (provider, dialog) = await ShowDialogAsync<EditImageFilterDialog>(
            new DialogParameters { ["FilteredImage"] = tracked }
        );

        await SetDescriptionAsync(provider, "New description");
        await provider.InvokeAsync(() =>
            ButtonByText(provider, "Save").Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogResult? result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        Assert.Equal(true, result.Data);
        Assert.Equal("Old description", tracked.Description);
        Assert.All(shared.ChangeTracker.Entries(), entry =>
            Assert.Equal(EntityState.Unchanged, entry.State)
        );
        Assert.DoesNotContain(_snackbar.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(ISnackbar.Add)
        );

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        FilteredImage row = await db.FilteredImages.SingleAsync(f => f.Id == seed.ImageId, Ct);
        Assert.Equal("New description", row.Description);
    }

    [Fact]
    public async Task EditImageFilterDialog_SaveFailure_LeavesDatabaseUnchangedAndStaysOpen()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        var interceptor = new BlockingSaveInterceptor
        {
            OnSavingAsync = (_, _) => Task.FromException(new InvalidOperationException("boom")),
        };
        UseFactory(interceptor);
        await using ApplicationDbContext shared = await _database.CreateContextAsync(Ct);
        FilteredImage tracked = await shared.FilteredImages.SingleAsync(
            f => f.Id == seed.ImageId,
            Ct
        );

        var (provider, dialog) = await ShowDialogAsync<EditImageFilterDialog>(
            new DialogParameters { ["FilteredImage"] = tracked }
        );

        await SetDescriptionAsync(provider, "New description");
        await provider.InvokeAsync(() =>
            ButtonByText(provider, "Save").Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        provider.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error_SaveFailed", Severity.Error);
                Assert.False(ButtonByText(provider, "Save").Instance.Disabled);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.False(dialog.Result.IsCompleted);
        Assert.Equal("Old description", tracked.Description);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        FilteredImage row = await db.FilteredImages.SingleAsync(f => f.Id == seed.ImageId, Ct);
        Assert.Equal("Old description", row.Description);
    }

    [Fact]
    public async Task EditImageFilterDialog_RowMissing_ClosesWithOkFalseAndReportsError()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        UseFactory();
        await using ApplicationDbContext shared = await _database.CreateContextAsync(Ct);
        FilteredImage tracked = await shared
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == seed.ImageId, Ct);

        var (provider, dialog) = await ShowDialogAsync<EditImageFilterDialog>(
            new DialogParameters { ["FilteredImage"] = tracked }
        );

        await using (ApplicationDbContext other = await _database.CreateContextAsync(Ct))
        {
            FilteredImage row = await other.FilteredImages.SingleAsync(
                f => f.Id == seed.ImageId,
                Ct
            );
            other.FilteredImages.Remove(row);
            await other.SaveChangesAsync(Ct);
        }

        await SetDescriptionAsync(provider, "New description");
        await provider.InvokeAsync(() =>
            ButtonByText(provider, "Save").Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogResult? result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        Assert.Equal(false, result.Data);
        provider.WaitForAssertion(
            () => _snackbar.Received(1).Add("Error_NotFound", Severity.Error),
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task EditImageFilterDialog_DoubleClickSave_SavesOnce()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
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
        await using ApplicationDbContext shared = await _database.CreateContextAsync(Ct);
        FilteredImage tracked = await shared
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == seed.ImageId, Ct);

        var (provider, dialog) = await ShowDialogAsync<EditImageFilterDialog>(
            new DialogParameters { ["FilteredImage"] = tracked }
        );

        await SetDescriptionAsync(provider, "New description");
        await provider.InvokeAsync(() =>
        {
            _ = ButtonByText(provider, "Save").Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        await provider.InvokeAsync(() =>
        {
            _ = ButtonByText(provider, "Save").Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        release.TrySetResult(true);
        DialogResult? result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        Assert.Equal(true, result.Data);
        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        FilteredImage row = await db.FilteredImages.SingleAsync(f => f.Id == seed.ImageId, Ct);
        Assert.Equal("New description", row.Description);
    }

    // ----- AddImageFilterDialog -----

    [Fact]
    public async Task AddImageFilterDialog_Submit_SavesSingleRowAndDoesNotTouchParentLibrary()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        UseFactory();
        SetupImageFilterService();
        await using ApplicationDbContext shared = await _database.CreateContextAsync(Ct);
        Library trackedLibrary = await shared.Libraries.SingleAsync(
            l => l.Id == seed.LibraryId,
            Ct
        );

        var (provider, dialog) = await ShowDialogAsync<AddImageFilterDialog>(
            new DialogParameters { ["Library"] = trackedLibrary }
        );

        await SetDescriptionAsync(provider, "Why filtered");
        await SelectFileAsync(provider, "bad2.png", [1, 2, 3]);
        provider.WaitForAssertion(() =>
            Assert.False(ButtonByText(provider, "Button_AddFilter").Instance.Disabled)
        );

        await provider.InvokeAsync(() =>
            ButtonByText(provider, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogResult? result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        Assert.Equal(true, result.Data);

        // The 4th argument is the mime type and the 5th the description: the dialog must leave the
        // mime type to be inferred from the file name and pass the description separately.
        _ = _imageFilterService
            .Received(1)
            .CreateFilteredImageFromBytesAsync(
                Arg.Any<byte[]>(),
                "bad2.png",
                Arg.Any<Library>(),
                Arg.Is<string?>(m => string.IsNullOrEmpty(m)),
                Arg.Is<string?>(d => d == "Why filtered")
            );

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(1, await db.Libraries.CountAsync(Ct));
        FilteredImage saved = await db.FilteredImages.SingleAsync(
            f => f.OriginalFileName == "bad2.png",
            Ct
        );
        Assert.Equal(seed.LibraryId, saved.LibraryId);
        Assert.Equal("Why filtered", saved.Description);
        Assert.Equal("image/png", saved.MimeType);

        // The parent's tracked library graph was not touched by the dialog's save.
        Assert.Empty(trackedLibrary.FilteredImages);
        Assert.All(shared.ChangeTracker.Entries(), entry =>
            Assert.Equal(EntityState.Unchanged, entry.State)
        );
        Assert.DoesNotContain(_snackbar.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(ISnackbar.Add)
        );
    }

    [Fact]
    public async Task AddImageFilterDialog_SaveFailure_ReportsErrorAndStaysOpen()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        var interceptor = new BlockingSaveInterceptor
        {
            OnSavingAsync = (_, _) => Task.FromException(new InvalidOperationException("boom")),
        };
        UseFactory(interceptor);
        SetupImageFilterService();
        var library = new Library { Id = seed.LibraryId, Name = "Filter Library" };

        var (provider, dialog) = await ShowDialogAsync<AddImageFilterDialog>(
            new DialogParameters { ["Library"] = library }
        );

        await SelectFileAsync(provider, "bad2.png", [1, 2, 3]);
        provider.WaitForAssertion(() =>
            Assert.False(ButtonByText(provider, "Button_AddFilter").Instance.Disabled)
        );

        await provider.InvokeAsync(() =>
            ButtonByText(provider, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        provider.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error_SaveFailed", Severity.Error);
                Assert.False(ButtonByText(provider, "Button_AddFilter").Instance.Disabled);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.False(dialog.Result.IsCompleted);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(
            0,
            await db.FilteredImages.CountAsync(f => f.OriginalFileName == "bad2.png", Ct)
        );
    }

    [Fact]
    public async Task AddImageFilterDialog_DoubleClickSubmit_SavesOnce()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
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
        SetupImageFilterService();
        var library = new Library { Id = seed.LibraryId, Name = "Filter Library" };

        var (provider, dialog) = await ShowDialogAsync<AddImageFilterDialog>(
            new DialogParameters { ["Library"] = library }
        );

        await SelectFileAsync(provider, "bad2.png", [1, 2, 3]);
        provider.WaitForAssertion(() =>
            Assert.False(ButtonByText(provider, "Button_AddFilter").Instance.Disabled)
        );

        await provider.InvokeAsync(() =>
        {
            _ = ButtonByText(provider, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        await gateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        await provider.InvokeAsync(() =>
        {
            _ = ButtonByText(provider, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        release.TrySetResult(true);
        DialogResult? result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        Assert.Equal(true, result.Data);
        Assert.Equal(1, factory.CreatedCount);
        Assert.Equal(1, interceptor.SaveCount);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(
            1,
            await db.FilteredImages.CountAsync(
                f => f.LibraryId == seed.LibraryId && f.OriginalFileName == "bad2.png",
                Ct
            )
        );
    }

    [Fact]
    public async Task AddImageFilterDialog_CbzImageWithClearedCbzPath_DoesNotSubmitOrSave()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        SetupImageFilterService();
        var library = new Library { Id = seed.LibraryId, Name = "Filter Library" };
        var (provider, dialog) = await ShowDialogAsync<AddImageFilterDialog>(
            new DialogParameters { ["Library"] = library }
        );

        string cbzPath = Path.Combine(Path.GetTempPath(), $"cbz-{Guid.NewGuid():N}.cbz");
        try
        {
            using (ZipArchive archive = ZipFile.Open(cbzPath, ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = archive.CreateEntry("page.png");
                using Stream stream = entry.Open();
                stream.Write([1, 2, 3]);
            }

            IRenderedComponent<MudTabs> tabs = provider.FindComponent<MudTabs>();
            await provider.InvokeAsync(() => tabs.Instance.ActivatePanelAsync(1));
            await SetCbzPathAsync(provider, cbzPath);
            provider.WaitForAssertion(() =>
                Assert.False(ButtonByText(provider, "Button_LoadCbzImages").Instance.Disabled)
            );
            await provider.InvokeAsync(() =>
                ButtonByText(provider, "Button_LoadCbzImages")
                    .Instance.OnClick.InvokeAsync(new MouseEventArgs())
            );
            provider.WaitForAssertion(() => Assert.Contains("page.png", provider.Markup));

            // Select the CBZ image by clicking its card.
            IElement card = provider
                .FindAll(".mud-card")
                .First(e => e.TextContent.Contains("page.png"));
            await provider.InvokeAsync(() => card.Click());
            provider.WaitForAssertion(() =>
                Assert.False(ButtonByText(provider, "Button_AddFilter").Instance.Disabled)
            );

            // Clearing the CBZ path removes the source: submit must be disabled, and invoking the
            // handler directly must neither save nor close the dialog with success.
            await SetCbzPathAsync(provider, "");
            provider.WaitForAssertion(() =>
                Assert.True(ButtonByText(provider, "Button_AddFilter").Instance.Disabled)
            );
            await provider.InvokeAsync(() =>
                ButtonByText(provider, "Button_AddFilter")
                    .Instance.OnClick.InvokeAsync(new MouseEventArgs())
            );

            Assert.False(dialog.Result.IsCompleted);
            Assert.Equal(0, factory.CreatedCount);
            Assert.DoesNotContain(_snackbar.ReceivedCalls(), call =>
                call.GetMethodInfo().Name == nameof(ISnackbar.Add)
            );
            await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
            Assert.Equal(
                0,
                await db.FilteredImages.CountAsync(f => f.OriginalFileName == "page.png", Ct)
            );
        }
        finally
        {
            if (File.Exists(cbzPath))
            {
                File.Delete(cbzPath);
            }
        }
    }

    [Fact]
    public async Task AddImageFilterDialog_ServiceReturnsNull_ReportsErrorAndStaysOpen()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        _imageFilterService.CalculateContentHash(Arg.Any<byte[]>()).Returns("hash1");
        _imageFilterService
            .GenerateThumbnailBase64Async(Arg.Any<byte[]>(), Arg.Any<int>())
            .Returns("thumb");
        _imageFilterService
            .CreateFilteredImageFromBytesAsync(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(Task.FromResult<FilteredImage>(null!));
        var library = new Library { Id = seed.LibraryId, Name = "Filter Library" };
        var (provider, dialog) = await ShowDialogAsync<AddImageFilterDialog>(
            new DialogParameters { ["Library"] = library }
        );

        await SelectFileAsync(provider, "bad2.png", [1, 2, 3]);
        provider.WaitForAssertion(() =>
            Assert.False(ButtonByText(provider, "Button_AddFilter").Instance.Disabled)
        );
        await provider.InvokeAsync(() =>
            ButtonByText(provider, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        provider.WaitForAssertion(
            () => _snackbar.Received(1).Add("Error_NoImage", Severity.Error),
            TimeSpan.FromSeconds(10)
        );
        Assert.False(dialog.Result.IsCompleted);
        Assert.Equal(0, factory.CreatedCount);
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(
            0,
            await db.FilteredImages.CountAsync(f => f.OriginalFileName == "bad2.png", Ct)
        );
    }

    [Fact]
    public async Task AddImageFilterDialog_DefaultsDisableBackdropEscapeAndCloseButton()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        UseFactory();
        SetupImageFilterService();
        var library = new Library { Id = seed.LibraryId, Name = "Filter Library" };

        var (provider, _) = await ShowDialogAsync<AddImageFilterDialog>(
            new DialogParameters { ["Library"] = library }
        );

        MudDialog mudDialog = provider.FindComponent<MudDialog>().Instance;
        Assert.NotNull(mudDialog.Options);
        Assert.False(mudDialog.Options!.BackdropClick);
        Assert.False(mudDialog.Options.CloseOnEscapeKey);
        Assert.False(mudDialog.Options.CloseOnNavigation);
        Assert.False(mudDialog.Options.CloseButton);
        Assert.DoesNotContain(provider.FindComponents<MudIconButton>(), button =>
            button.Instance.Icon == Icons.Material.Filled.Close
        );
    }

    [Fact]
    public async Task EditImageFilterDialog_DefaultsDisableBackdropEscapeAndCloseButton()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        UseFactory();
        await using ApplicationDbContext shared = await _database.CreateContextAsync(Ct);
        FilteredImage tracked = await shared
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == seed.ImageId, Ct);

        var (provider, _) = await ShowDialogAsync<EditImageFilterDialog>(
            new DialogParameters { ["FilteredImage"] = tracked }
        );

        MudDialog mudDialog = provider.FindComponent<MudDialog>().Instance;
        Assert.NotNull(mudDialog.Options);
        Assert.False(mudDialog.Options!.BackdropClick);
        Assert.False(mudDialog.Options.CloseOnEscapeKey);
        Assert.False(mudDialog.Options.CloseOnNavigation);
        Assert.False(mudDialog.Options.CloseButton);
        Assert.DoesNotContain(provider.FindComponents<MudIconButton>(), button =>
            button.Instance.Icon == Icons.Material.Filled.Close
        );
    }

    // ----- FilteredImages page -----

    [Fact]
    public async Task FilteredImages_DeleteRowAlreadyDeletedInOtherContext_SucceedsWithoutError()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        UseFactory();
        ConfirmDeleteDialogReturns(true);

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));

        await using (ApplicationDbContext other = await _database.CreateContextAsync(Ct))
        {
            FilteredImage row = await other.FilteredImages.SingleAsync(
                f => f.Id == seed.ImageId,
                Ct
            );
            other.FilteredImages.Remove(row);
            await other.SaveChangesAsync(Ct);
        }

        await component.InvokeAsync(() =>
            RowButton(component, Icons.Material.Filled.Delete)
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Snackbar_FilterDeleted", Severity.Success);
                Assert.DoesNotContain("bad.png", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar.DidNotReceive().Add("Error_DeleteFailed", Severity.Error);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(0, await db.FilteredImages.CountAsync(Ct));
    }

    [Fact]
    public async Task FilteredImages_DoubleClickDelete_OpensOneConfirmationAndDeletesOnce()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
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

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));

        await component.InvokeAsync(() =>
        {
            _ = RowButton(component, Icons.Material.Filled.Delete)
                .Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        await dialogStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await component.InvokeAsync(() =>
        {
            _ = RowButton(component, Icons.Material.Filled.Delete)
                .Instance.OnClick.InvokeAsync(new MouseEventArgs());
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
                _snackbar.Received(1).Add("Snackbar_FilterDeleted", Severity.Success);
                Assert.DoesNotContain("bad.png", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(0, await db.FilteredImages.CountAsync(Ct));
    }

    [Fact]
    public async Task FilteredImages_EditCancel_DoesNotReloadOrReportSuccess()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        SetupDialogResult<EditImageFilterDialog>(DialogResult.Cancel());

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));
        int contextsAfterLoad = factory.CreatedCount;

        await component.InvokeAsync(() =>
            RowButton(component, Icons.Material.Filled.Edit)
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        Assert.Equal(contextsAfterLoad, factory.CreatedCount);
        Assert.DoesNotContain(_snackbar.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(ISnackbar.Add)
        );
        Assert.Contains("bad.png", component.Markup);
    }

    [Fact]
    public async Task FilteredImages_EditSuccess_ReloadsFromFreshContextAndReportsSuccess()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        SetupDialogResult<EditImageFilterDialog>(DialogResult.Ok(true));

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));
        int contextsAfterLoad = factory.CreatedCount;

        // Change the row behind the page's back: only a reload through a fresh context shows it,
        // and the page has no scoped context on which a parent-side SaveChanges could act.
        await using (ApplicationDbContext other = await _database.CreateContextAsync(Ct))
        {
            FilteredImage row = await other.FilteredImages.SingleAsync(
                f => f.Id == seed.ImageId,
                Ct
            );
            row.Description = "Changed externally";
            await other.SaveChangesAsync(Ct);
        }

        await component.InvokeAsync(() =>
            RowButton(component, Icons.Material.Filled.Edit)
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Snackbar_FilterUpdated", Severity.Success);
                Assert.Contains("Changed externally", component.Markup);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.True(factory.CreatedCount > contextsAfterLoad);
    }

    [Fact]
    public async Task FilteredImages_AddDialog_OptionsPreventDismissalAndBusyResetsAfterCompletion()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        SetupDialogResult<AddImageFilterDialog>(DialogResult.Cancel());

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));

        await component.InvokeAsync(() =>
            ButtonByText(component, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogOptions? options = _capturedDialogOptions;
        Assert.NotNull(options);
        Assert.False(options!.BackdropClick);
        Assert.False(options.CloseOnEscapeKey);
        Assert.False(options.CloseOnNavigation);
        Assert.False(options.CloseButton);

        // The cancel completion must release the busy guard so another dialog can be opened.
        component.WaitForAssertion(() =>
            Assert.False(ButtonByText(component, "Button_AddFilter").Instance.Disabled)
        );
        await component.InvokeAsync(() =>
            ButtonByText(component, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );
        _ = _dialogService
            .Received(2)
            .ShowAsync<AddImageFilterDialog>(
                Arg.Any<string>(),
                Arg.Any<DialogParameters>(),
                Arg.Any<DialogOptions>()
            );
        Assert.Equal(1, factory.CreatedCount); // initial load only; cancels never reload
    }

    [Fact]
    public async Task FilteredImages_EditDialog_OptionsPreventDismissalAndBusyResetsAfterSuccess()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        SetupDialogResult<EditImageFilterDialog>(DialogResult.Ok(true));

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));
        int contextsAfterLoad = factory.CreatedCount;

        await component.InvokeAsync(() =>
            RowButton(component, Icons.Material.Filled.Edit)
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        DialogOptions? options = _capturedDialogOptions;
        Assert.NotNull(options);
        Assert.False(options!.BackdropClick);
        Assert.False(options.CloseOnEscapeKey);
        Assert.False(options.CloseOnNavigation);
        Assert.False(options.CloseButton);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Snackbar_FilterUpdated", Severity.Success);
                Assert.False(RowButton(component, Icons.Material.Filled.Edit).Instance.Disabled);
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.True(factory.CreatedCount > contextsAfterLoad);
    }

    [Fact]
    public async Task FilteredImages_AddDialogInFlight_IgnoresSecondClickAndResetsBusy()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        IDialogReference dialogReference = Substitute.For<IDialogReference>();
        dialogReference.Result.Returns(Task.FromResult<DialogResult?>(DialogResult.Cancel()));
        async Task<IDialogReference> WaitForDialogAsync()
        {
            started.TrySetResult(true);
            await release.Task.WaitAsync(Ct);
            return dialogReference;
        }

        _dialogService
            .ShowAsync<AddImageFilterDialog>(
                Arg.Any<string>(),
                Arg.Any<DialogParameters>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(_ => WaitForDialogAsync());

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));

        await component.InvokeAsync(() =>
        {
            _ = ButtonByText(component, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // While the dialog is open, a second click must not open another dialog or save.
        await component.InvokeAsync(() =>
        {
            _ = ButtonByText(component, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs());
        });
        _ = _dialogService
            .Received(1)
            .ShowAsync<AddImageFilterDialog>(
                Arg.Any<string>(),
                Arg.Any<DialogParameters>(),
                Arg.Any<DialogOptions>()
            );
        Assert.Equal(1, factory.CreatedCount);

        release.TrySetResult(true);
        component.WaitForAssertion(
            () =>
            {
                Assert.False(ButtonByText(component, "Button_AddFilter").Instance.Disabled);
                Assert.DoesNotContain(_snackbar.ReceivedCalls(), call =>
                    call.GetMethodInfo().Name == nameof(ISnackbar.Add)
                );
            },
            TimeSpan.FromSeconds(10)
        );
        Assert.Equal(1, factory.CreatedCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilteredImages_AddDialogCancelOrErrorResult_DoesNotReloadOrReportSuccess(
        bool canceled
    )
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        SetupDialogResult<AddImageFilterDialog>(
            canceled ? DialogResult.Cancel() : DialogResult.Ok(false)
        );

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));
        int contextsAfterLoad = factory.CreatedCount;

        await component.InvokeAsync(() =>
            ButtonByText(component, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        Assert.Equal(contextsAfterLoad, factory.CreatedCount);
        Assert.DoesNotContain(_snackbar.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(ISnackbar.Add)
        );
    }

    [Fact]
    public async Task FilteredImages_AddDialogSuccess_ReloadsAndReportsSuccess()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        SetupDialogResult<AddImageFilterDialog>(DialogResult.Ok(true));

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));
        int contextsAfterLoad = factory.CreatedCount;

        await component.InvokeAsync(() =>
            ButtonByText(component, "Button_AddFilter")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () => _snackbar.Received(1).Add("Snackbar_FilterAdded", Severity.Success),
            TimeSpan.FromSeconds(10)
        );
        Assert.True(factory.CreatedCount > contextsAfterLoad);
    }

    [Fact]
    public async Task FilteredImages_UpdateFingerprints_EnqueuesTaskAndDoesNotMutateRows()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
        TestDbContextFactory factory = UseFactory();
        _taskQueue.EnqueueAsync(Arg.Any<UpdatePerceptualHashesTask>()).Returns(Task.CompletedTask);

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));
        int contextsAfterLoad = factory.CreatedCount;

        await component.InvokeAsync(() =>
            ButtonByText(component, "Button_UpdateFilterFingerprints")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).EnqueueAsync(Arg.Any<UpdatePerceptualHashesTask>());
                _snackbar.Received(1).Add("Snackbar_TaskQueued", Severity.Info);
                Assert.False(
                    ButtonByText(component, "Button_UpdateFilterFingerprints").Instance.Disabled
                );
            },
            TimeSpan.FromSeconds(10)
        );

        // Enqueuing the task must not reload or save anything.
        Assert.Equal(contextsAfterLoad, factory.CreatedCount);
        await using (ApplicationDbContext db = await _database.CreateContextAsync(Ct))
        {
            FilteredImage row = await db.FilteredImages.SingleAsync(f => f.Id == seed.ImageId, Ct);
            Assert.Equal("Old description", row.Description);
        }

        // The busy guard is released after completion so another click enqueues again.
        await component.InvokeAsync(() =>
            ButtonByText(component, "Button_UpdateFilterFingerprints")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );
        component.WaitForAssertion(
            () => _taskQueue.Received(2).EnqueueAsync(Arg.Any<UpdatePerceptualHashesTask>()),
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task FilteredImages_UpdateFingerprints_EnabledAndEnqueuesWhenLibraryHasNoFilters()
    {
        int libraryId;
        await using (ApplicationDbContext db = await _database.CreateContextAsync(Ct))
        {
            var library = new Library
            {
                Name = "Empty Filter Library",
                NotUpscaledLibraryPath = "/test/originals",
                UpscaledLibraryPath = "/test/upscaled",
            };
            db.Libraries.Add(library);
            await db.SaveChangesAsync(Ct);
            libraryId = library.Id;
        }

        UseFactory();
        _taskQueue.EnqueueAsync(Arg.Any<UpdatePerceptualHashesTask>()).Returns(Task.CompletedTask);

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, libraryId)
        );
        component.WaitForAssertion(() =>
            Assert.False(
                ButtonByText(component, "Button_UpdateFilterFingerprints").Instance.Disabled
            )
        );

        await component.InvokeAsync(() =>
            ButtonByText(component, "Button_UpdateFilterFingerprints")
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );
        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).EnqueueAsync(Arg.Any<UpdatePerceptualHashesTask>());
                _snackbar.Received(1).Add("Snackbar_TaskQueued", Severity.Info);
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task FilteredImages_DeleteReloadFailure_StillReportsSuccessWithoutMutationError()
    {
        SeededLibrary seed = await SeedLibraryWithFilteredImageAsync();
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

        IRenderedComponent<FilteredImages> component = Render<FilteredImages>(parameters =>
            parameters.Add(p => p.LibraryId, seed.LibraryId)
        );
        component.WaitForAssertion(() => Assert.Contains("bad.png", component.Markup));

        await component.InvokeAsync(() =>
            RowButton(component, Icons.Material.Filled.Delete)
                .Instance.OnClick.InvokeAsync(new MouseEventArgs())
        );

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Snackbar_FilterDeleted", Severity.Success);
                _snackbar.Received(1).Add("Error_RefreshFailed", Severity.Error);
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar.DidNotReceive().Add("Error_DeleteFailed", Severity.Error);

        await using ApplicationDbContext db = await _database.CreateContextAsync(Ct);
        Assert.Equal(0, await db.FilteredImages.CountAsync(Ct));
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

    private sealed record SeededLibrary(int LibraryId, int ImageId);
}
