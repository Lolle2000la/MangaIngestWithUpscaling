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
    private readonly RecordingLogger<DeleteChaptersDialog> _chaptersLogger = new();
    private readonly RecordingLogger<DeleteMangasDialog> _mangasLogger = new();

    public DeleteDialogsTests()
    {
        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.RemoveAll<ISnackbar>();
        Services.AddSingleton(_snackbar);
        Services.AddLogging();
        Services.AddSingleton<ILogger<DeleteChaptersDialog>>(_chaptersLogger);
        Services.AddSingleton<ILogger<DeleteMangasDialog>>(_mangasLogger);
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
        IDialogReference dialog = await dialogs.ShowAsync<DeleteChaptersDialog>(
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
        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.True(Assert.IsType<bool>(result.Data));
        Assert.Empty(provider.FindAll("button"));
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
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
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
        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.True(Assert.IsType<bool>(result.Data));
        Assert.Empty(provider.FindAll("button"));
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
        _snackbar
            .Received(1)
            .Add("Error: failed to delete chapter 1: database save failed", Severity.Error);
        Assert.Contains(_chaptersLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message == "Failed to delete chapter 1: database save failed"
        );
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
        _snackbar
            .Received(1)
            .Add("Error: failed to delete manga 1: database save failed", Severity.Error);
        Assert.Contains(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message == "Failed to delete manga 1: database save failed"
        );
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenMangaRowRemovalFailsWithManyChapters_ReportsMangaFailureOnceAndOnlyDistinctFileOutcomes()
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
                        new[]
                        {
                            new ChapterDeletionResult(
                                1,
                                false,
                                Array.Empty<ChapterFileDeletionResult>()
                            ),
                            new ChapterDeletionResult(
                                2,
                                false,
                                Array.Empty<ChapterFileDeletionResult>()
                            ),
                            new ChapterDeletionResult(
                                3,
                                false,
                                new[]
                                {
                                    new ChapterFileDeletionResult(
                                        ChapterDeletionFileKind.Upscaled,
                                        "/test/upscaled/chapter3.cbz",
                                        ChapterFileDeletionStatus.PreservedForRecovery,
                                        "the upscaled archive aliases another chapter's original"
                                    ),
                                }
                            ),
                        },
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
        _snackbar
            .Received(1)
            .Add("Error: failed to delete manga 1: database save failed", Severity.Error);
        _snackbar
            .Received(1)
            .Add(
                "Error: the upscaled file of chapter 3 was not deleted (preserved for recovery): the upscaled archive aliases another chapter's original",
                Severity.Error
            );
        _snackbar.Received(2).Add(Arg.Any<string>(), Severity.Error);
        _snackbar
            .DidNotReceive()
            .Add(
                Arg.Is<string>(message => message.Contains("the chapter row was not removed")),
                Arg.Any<Severity>()
            );
        Assert.Equal(
            1,
            _mangasLogger.Entries.Count(entry =>
                entry.Level == LogLevel.Error
                && entry.Message == "Failed to delete manga 1: database save failed"
            )
        );
        Assert.Equal(
            1,
            _mangasLogger.Entries.Count(entry =>
                entry.Level == LogLevel.Error
                && entry.Message
                    == "Failed to delete upscaled file /test/upscaled/chapter3.cbz for chapter 3 (preserved for recovery): the upscaled archive aliases another chapter's original"
            )
        );
        Assert.DoesNotContain(_mangasLogger.Entries, entry =>
            entry.Message.Contains("the chapter row was not removed", StringComparison.Ordinal)
        );
        Assert.Equal(2, _mangasLogger.Entries.Count(entry => entry.Level == LogLevel.Error));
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
        _snackbar
            .Received(1)
            .Add("Error: failed to delete chapter 7: chapter delete failed", Severity.Error);
    }

    [Fact]
    public async Task DeleteChaptersDialog_Submit_WhenNormalFilePreservedAndUpscaledFileFailed_ReportsErrorsAndClosesNotOk()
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
                            new ChapterFileDeletionResult(
                                ChapterDeletionFileKind.Upscaled,
                                "/test/upscaled/chapter1.cbz",
                                ChapterFileDeletionStatus.Failed,
                                "disk full"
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

        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        Assert.Empty(provider.FindAll("button"));
        _snackbar
            .Received(1)
            .Add(
                "Error: the original file of chapter 1 was not deleted (preserved because deletion was refused): the original archive index could not be loaded",
                Severity.Error
            );
        _snackbar
            .Received(1)
            .Add(
                "Error: the upscaled file of chapter 1 was not deleted (deletion failed): disk full",
                Severity.Error
            );
        Assert.Contains(_chaptersLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == "Failed to delete original file /test/library/chapter1.cbz for chapter 1 (preserved because deletion was refused): the original archive index could not be loaded"
        );
        Assert.Contains(_chaptersLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == "Failed to delete upscaled file /test/upscaled/chapter1.cbz for chapter 1 (deletion failed): disk full"
        );
    }

    [Fact]
    public async Task DeleteChaptersDialog_Submit_WhenUpscaledFilePreservedForRecovery_ReportsErrorAndClosesNotOk()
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
                                ChapterFileDeletionStatus.AlreadyAbsent,
                                null
                            ),
                            new ChapterFileDeletionResult(
                                ChapterDeletionFileKind.Upscaled,
                                "/test/upscaled/chapter1.cbz",
                                ChapterFileDeletionStatus.PreservedForRecovery,
                                "the upscaled archive aliases another chapter's original"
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

        await ClickDeleteAsync(provider);

        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.False(result.Canceled);
        Assert.False(Assert.IsType<bool>(result.Data));
        _snackbar.Received(1).Add(Arg.Any<string>(), Severity.Error);
        _snackbar
            .Received(1)
            .Add(
                "Error: the upscaled file of chapter 1 was not deleted (preserved for recovery): the upscaled archive aliases another chapter's original",
                Severity.Error
            );
        Assert.DoesNotContain(_chaptersLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message.Contains("original file")
        );
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenChapterFilesPreservedOrFailed_ReportsErrorsAndClosesNotOk()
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
                                1,
                                true,
                                new[]
                                {
                                    new ChapterFileDeletionResult(
                                        ChapterDeletionFileKind.Normal,
                                        "/test/library/chapter1.cbz",
                                        ChapterFileDeletionStatus.PreservedRefused,
                                        "the chapter's original archive could not be verified"
                                    ),
                                }
                            ),
                            new ChapterDeletionResult(
                                2,
                                true,
                                new[]
                                {
                                    new ChapterFileDeletionResult(
                                        ChapterDeletionFileKind.Upscaled,
                                        "/test/upscaled/chapter2.cbz",
                                        ChapterFileDeletionStatus.Failed,
                                        "access denied"
                                    ),
                                }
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
        _snackbar
            .Received(1)
            .Add(
                "Error: the original file of chapter 1 was not deleted (preserved because deletion was refused): the chapter's original archive could not be verified",
                Severity.Error
            );
        _snackbar
            .Received(1)
            .Add(
                "Error: the upscaled file of chapter 2 was not deleted (deletion failed): access denied",
                Severity.Error
            );
        Assert.Contains(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == "Failed to delete original file /test/library/chapter1.cbz for chapter 1 (preserved because deletion was refused): the chapter's original archive could not be verified"
        );
        Assert.Contains(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == "Failed to delete upscaled file /test/upscaled/chapter2.cbz for chapter 2 (deletion failed): access denied"
        );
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
