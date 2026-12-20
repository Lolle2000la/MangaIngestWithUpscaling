using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class DeleteDialogsTests : BunitContext
{
    private readonly IChapterDeletion _deletion = Substitute.For<IChapterDeletion>();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();

    public DeleteDialogsTests()
    {
        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.RemoveAll<ISnackbar>();
        Services.AddSingleton(_snackbar);
        Services.AddLogging();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_deletion);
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

    [Fact]
    public async Task DeleteChaptersDialog_Submit_CallsVersionedAsyncDeletionService()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        Chapter chapter = CreateChapter(manga, "chapter1.cbz");
        _deletion
            .DeleteChapterAsync(
                Arg.Any<Chapter>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromResult(
                    new ChapterDeletionResult(
                        ((Chapter)call[0]).Id,
                        true,
                        System.Array.Empty<ChapterFileDeletionResult>()
                    )
                )
            );
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        _ = dialogs.ShowAsync<DeleteChaptersDialog>(
            null,
            new DialogParameters<DeleteChaptersDialog>
            {
                { dialog => dialog.Chapters, new[] { chapter } },
            }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        IReadOnlyList<IRenderedComponent<MudCheckBox<bool>>> checkboxes = provider.FindComponents<
            MudCheckBox<bool>
        >();
        await provider.InvokeAsync(async () =>
        {
            await checkboxes[0].Instance.ValueChanged.InvokeAsync(true);
            await checkboxes[1].Instance.ValueChanged.InvokeAsync(true);
        });
        await provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Contains("Button_Delete"))
                .Click()
        );

        provider.WaitForAssertion(() =>
            _deletion
                .Received(1)
                .DeleteChapterAsync(chapter, true, true, Arg.Any<CancellationToken>())
        );
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_CallsVersionedAsyncDeletionService()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        _deletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromResult(
                    new MangaDeletionResult(
                        ((Manga)call[0]).Id,
                        true,
                        System.Array.Empty<ChapterDeletionResult>()
                    )
                )
            );
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        _ = dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog>
            {
                { dialog => dialog.Mangas, new[] { manga } },
            }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        IReadOnlyList<IRenderedComponent<MudCheckBox<bool>>> checkboxes = provider.FindComponents<
            MudCheckBox<bool>
        >();
        await provider.InvokeAsync(async () =>
        {
            await checkboxes[0].Instance.ValueChanged.InvokeAsync(true);
            await checkboxes[1].Instance.ValueChanged.InvokeAsync(true);
        });
        await provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Contains("Button_Delete"))
                .Click()
        );

        provider.WaitForAssertion(() =>
            _deletion.Received(1).DeleteMangaAsync(manga, true, true, Arg.Any<CancellationToken>())
        );
    }

    [Fact]
    public async Task DeleteChaptersDialog_Cancel_DoesNotCallDeletionService()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        Chapter chapter = CreateChapter(manga, "chapter1.cbz");
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        _ = dialogs.ShowAsync<DeleteChaptersDialog>(
            null,
            new DialogParameters<DeleteChaptersDialog>
            {
                { dialog => dialog.Chapters, new[] { chapter } },
            }
        );
        provider.WaitForAssertion(() => Assert.NotEmpty(provider.FindAll("button")));

        await provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Contains("Button_Cancel"))
                .Click()
        );

        provider.WaitForAssertion(() => Assert.Empty(provider.FindAll("button")));
        _ = _deletion
            .DidNotReceive()
            .DeleteChapterAsync(
                Arg.Any<Chapter>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task DeleteChaptersDialog_Submit_WhenRowRemovalFails_ReportsErrorAndClosesNotOk()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        Chapter chapter = CreateChapter(manga, "chapter1.cbz");
        _deletion
            .DeleteChapterAsync(
                Arg.Any<Chapter>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    new ChapterDeletionResult(
                        chapter.Id,
                        false,
                        Array.Empty<ChapterFileDeletionResult>(),
                        "database save failed"
                    )
                )
            );
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteChaptersDialog>(
            null,
            new DialogParameters<DeleteChaptersDialog> { { x => x.Chapters, new[] { chapter } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        Assert.Empty(provider.FindAll("button"));
        _snackbar.Received(1).Add("Error: database save failed", Severity.Error);
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenRowRemovalFails_ReportsErrorAndClosesNotOk()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        _deletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    new MangaDeletionResult(
                        manga.Id,
                        false,
                        Array.Empty<ChapterDeletionResult>(),
                        "database save failed"
                    )
                )
            );
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        Assert.Empty(provider.FindAll("button"));
        _snackbar.Received(1).Add("Error: database save failed", Severity.Error);
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenChapterRowRemovalFails_ReportsErrorAndClosesNotOk()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        _deletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    new MangaDeletionResult(
                        manga.Id,
                        true,
                        new[]
                        {
                            new ChapterDeletionResult(
                                7,
                                false,
                                Array.Empty<ChapterFileDeletionResult>(),
                                "chapter delete failed"
                            ),
                        }
                    )
                )
            );
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        Assert.Empty(provider.FindAll("button"));
        _snackbar.Received(1).Add("Error: chapter delete failed", Severity.Error);
    }

    [Fact]
    public async Task DeleteChaptersDialog_Submit_WhenFileDeletionIsPreserved_ClosesSuccessfully()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        Chapter chapter = CreateChapter(manga, "chapter1.cbz");
        _deletion
            .DeleteChapterAsync(
                Arg.Any<Chapter>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    new ChapterDeletionResult(
                        chapter.Id,
                        true,
                        new[]
                        {
                            new ChapterFileDeletionResult(
                                ChapterDeletionFileKind.Normal,
                                "/test/library/chapter1.cbz",
                                ChapterFileDeletionStatus.PreservedRefused,
                                "the original archive index could not be loaded"
                            ),
                        }
                    )
                )
            );
        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteChaptersDialog>(
            null,
            new DialogParameters<DeleteChaptersDialog> { { x => x.Chapters, new[] { chapter } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        await provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Contains("Button_Delete"))
                .Click()
        );

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.True(Assert.IsType<bool>(result.Data));
        Assert.Empty(provider.FindAll("button"));
    }

    private static Task ClickDeleteAsync(IRenderedComponent<MudDialogProvider> provider) =>
        provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Contains("Button_Delete"))
                .Click()
        );

    private static Library CreateLibrary() =>
        new()
        {
            Id = 1,
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };

    private static Manga CreateManga(Library library) =>
        new()
        {
            Id = 1,
            PrimaryTitle = "Test Manga",
            Library = library,
            LibraryId = library.Id,
        };

    private static Chapter CreateChapter(Manga manga, string fileName) =>
        new()
        {
            Id = 1,
            FileName = fileName,
            RelativePath = $"Test Manga/{fileName}",
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = false,
        };
}
