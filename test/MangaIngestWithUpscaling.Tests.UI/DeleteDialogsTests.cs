using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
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
    private readonly RecordingLogger<DeleteMangasDialog> _mangasLogger = new();
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _dbContext;

    public DeleteDialogsTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;
        Services.AddMudServices();
        Services.RemoveAll<IDialogService>();
        Services.AddScoped<IDialogService, DialogService>();
        Services.RemoveAll<ISnackbar>();
        Services.AddSingleton(_snackbar);
        Services.AddLogging();
        Services.AddSingleton<ILogger<DeleteMangasDialog>>(_mangasLogger);
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_deletion);
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(new CircuitDbContextGate());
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

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenMangaRowAlreadyAbsentAndFilesPreserved_ReportsOnlyFilePreservation()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        const string reason =
            "the manga and chapter rows no longer exist; the archive was preserved because it cannot be attributed to a live chapter row";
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
                                5,
                                true,
                                new[]
                                {
                                    new ChapterFileDeletionResult(
                                        ChapterDeletionFileKind.Normal,
                                        null,
                                        ChapterFileDeletionStatus.PreservedRefused,
                                        reason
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
                $"Error: the original file of chapter 5 was not deleted (preserved because deletion was refused): {reason}",
                Severity.Error
            );
        _snackbar
            .DidNotReceive()
            .Add(
                Arg.Is<string>(message => message.Contains("failed to delete manga 1")),
                Arg.Any<Severity>(),
                Arg.Any<Action<SnackbarOptions>?>()
            );
        _snackbar
            .DidNotReceive()
            .Add(
                Arg.Is<string>(message => message.Contains("the chapter row was not removed")),
                Arg.Any<Severity>(),
                Arg.Any<Action<SnackbarOptions>?>()
            );
        Assert.Contains(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message
                == $"Failed to delete original file (null) for chapter 5 (preserved because deletion was refused): {reason}"
        );
        Assert.DoesNotContain(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message.StartsWith("Failed to delete manga 1")
        );
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenMangaRowRemoved_ReconcilesTrackedGraph()
    {
        Library library = new()
        {
            Name = "Tracked Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };
        Manga manga = new() { PrimaryTitle = "Tracked Manga", Library = library };
        Chapter chapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = "Tracked Manga/chapter1.cbz",
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        int libraryId = library.Id;
        int mangaId = manga.Id;
        int chapterId = chapter.Id;
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(manga).State);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(chapter).State);
        Assert.False(_dbContext.ChangeTracker.HasChanges());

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
                        mangaId,
                        true,
                        new[]
                        {
                            new ChapterDeletionResult(
                                chapterId,
                                true,
                                Array.Empty<ChapterFileDeletionResult>()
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
        Assert.True(Assert.IsType<bool>(result.Data));

        // The service deleted the rows on a fresh context; the circuit's tracked graph must drop
        // them without EF fixup corrupting the deleted entities' keys/navigations.
        Assert.Equal(EntityState.Detached, _dbContext.Entry(chapter).State);
        Assert.Equal(EntityState.Detached, _dbContext.Entry(manga).State);
        Assert.DoesNotContain(chapter, manga.Chapters);
        Assert.DoesNotContain(manga, library.MangaSeries);
        Assert.Equal(mangaId, chapter.MangaId);
        Assert.Same(manga, chapter.Manga);
        Assert.Equal(libraryId, manga.LibraryId);
        Assert.Same(library, manga.Library);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenChapterFilesPreservedButRowsRemoved_StillReconcilesTrackedGraph()
    {
        Library library = new()
        {
            Name = "Tracked Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };
        Manga manga = new() { PrimaryTitle = "Tracked Manga", Library = library };
        Chapter chapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = "Tracked Manga/chapter1.cbz",
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        int mangaId = manga.Id;
        int chapterId = chapter.Id;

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
                        mangaId,
                        true,
                        new[]
                        {
                            new ChapterDeletionResult(
                                chapterId,
                                true,
                                new[]
                                {
                                    new ChapterFileDeletionResult(
                                        ChapterDeletionFileKind.Normal,
                                        "/test/library/chapter1.cbz",
                                        ChapterFileDeletionStatus.PreservedRefused,
                                        "refused"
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
        Assert.False(Assert.IsType<bool>(result.Data));

        Assert.Equal(EntityState.Detached, _dbContext.Entry(chapter).State);
        Assert.Equal(EntityState.Detached, _dbContext.Entry(manga).State);
        Assert.DoesNotContain(chapter, manga.Chapters);
        Assert.DoesNotContain(manga, library.MangaSeries);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenRowRemovalFails_LeavesTrackedGraphIntact()
    {
        Library library = new()
        {
            Name = "Tracked Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };
        Manga manga = new() { PrimaryTitle = "Tracked Manga", Library = library };
        Chapter chapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = "Tracked Manga/chapter1.cbz",
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);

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
        Assert.False(Assert.IsType<bool>(result.Data));

        // The row was not removed, so the tracked graph must be left untouched.
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(chapter).State);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(manga).State);
        Assert.Contains(chapter, manga.Chapters);
        Assert.Contains(manga, library.MangaSeries);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_DoubleClickRunsServiceOnceAndDisablesButtons()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource<MangaDeletionResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _deletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                started.TrySetResult(true);
                return release.Task;
            });

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        try
        {
            IRenderedComponent<MudButton> deleteButton = provider
                .FindComponents<MudButton>()
                .First(button => button.Markup.Contains("Button_Delete"));
            await provider.InvokeAsync(() =>
            {
                _ = deleteButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
                _ = deleteButton.Instance.OnClick.InvokeAsync(new MouseEventArgs());
            });

            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            provider.WaitForAssertion(() =>
            {
                IRenderedComponent<MudButton> cancelButton = provider
                    .FindComponents<MudButton>()
                    .First(button => button.Markup.Contains("Cancel"));
                Assert.Contains("disabled", deleteButton.Markup);
                Assert.Contains("disabled", cancelButton.Markup);
                _deletion
                    .Received(1)
                    .DeleteMangaAsync(manga, false, false, Arg.Any<CancellationToken>());
            });

            release.TrySetResult(
                new MangaDeletionResult(manga.Id, true, Array.Empty<ChapterDeletionResult>())
            );

            DialogResult? result = await dialog.Result.WaitAsync(
                TimeSpan.FromSeconds(5),
                CancellationToken.None
            );
            Assert.NotNull(result);
            Assert.False(result.Canceled);
            Assert.True(Assert.IsType<bool>(result.Data));
            provider.WaitForAssertion(() => Assert.Empty(provider.FindComponents<MudButton>()));
            _ = _deletion
                .Received(1)
                .DeleteMangaAsync(manga, false, false, Arg.Any<CancellationToken>());
        }
        finally
        {
            release.TrySetResult(
                new MangaDeletionResult(manga.Id, true, Array.Empty<ChapterDeletionResult>())
            );
        }
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenServiceThrows_ReportsAndClosesNotOk()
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
                Task.FromException<MangaDeletionResult>(
                    new InvalidOperationException("delete boom")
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
        Assert.Empty(provider.FindComponents<MudButton>());
        _snackbar.Received(1).Add("Error_Unexpected", Severity.Error);
        Assert.Contains(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message == "Failed to delete manga 1"
        );
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenFirstMangaFails_ContinuesRemainingAndReconcilesRemoved()
    {
        Library library = new()
        {
            Name = "Tracked Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };
        Manga failing = new() { PrimaryTitle = "Failing Manga", Library = library };
        Manga removed = new() { PrimaryTitle = "Removed Manga", Library = library };
        Chapter removedChapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = "Removed Manga/chapter1.cbz",
            Manga = removed,
            IsUpscaled = false,
        };
        removed.Chapters.Add(removedChapter);
        library.MangaSeries.Add(failing);
        library.MangaSeries.Add(removed);
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        int failingId = failing.Id;
        int removedId = removed.Id;
        int removedChapterId = removedChapter.Id;

        _deletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                Manga target = (Manga)call[0];
                if (target.Id == failingId)
                {
                    return Task.FromResult(
                        new MangaDeletionResult(
                            target.Id,
                            false,
                            Array.Empty<ChapterDeletionResult>(),
                            "first failed"
                        )
                    );
                }
                return Task.FromResult(
                    new MangaDeletionResult(
                        target.Id,
                        true,
                        new[]
                        {
                            new ChapterDeletionResult(
                                removedChapterId,
                                true,
                                Array.Empty<ChapterFileDeletionResult>()
                            ),
                        }
                    )
                );
            });

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog>
            {
                { x => x.Mangas, new[] { failing, removed } },
            }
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

        _ = _deletion
            .Received(1)
            .DeleteMangaAsync(failing, false, false, Arg.Any<CancellationToken>());
        _ = _deletion
            .Received(1)
            .DeleteMangaAsync(removed, false, false, Arg.Any<CancellationToken>());
        _snackbar
            .Received(1)
            .Add($"Error: failed to delete manga {failingId}: first failed", Severity.Error);

        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(failing).State);
        Assert.Equal(EntityState.Detached, _dbContext.Entry(removed).State);
        Assert.Equal(EntityState.Detached, _dbContext.Entry(removedChapter).State);
        Assert.DoesNotContain(removed, library.MangaSeries);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task DeleteMangasDialog_Submit_WhenLaterMangaThrows_ReconcilesAlreadyRemovedRows()
    {
        Library library = new()
        {
            Name = "Tracked Library",
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
        };
        Manga removed = new() { PrimaryTitle = "Removed Manga", Library = library };
        Manga throwing = new() { PrimaryTitle = "Throwing Manga", Library = library };
        Chapter removedChapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = "Removed Manga/chapter1.cbz",
            Manga = removed,
            IsUpscaled = false,
        };
        removed.Chapters.Add(removedChapter);
        library.MangaSeries.Add(removed);
        library.MangaSeries.Add(throwing);
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        int removedId = removed.Id;
        int removedChapterId = removedChapter.Id;
        int throwingId = throwing.Id;

        _deletion
            .DeleteMangaAsync(
                Arg.Any<Manga>(),
                Arg.Any<bool>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                Manga target = (Manga)call[0];
                if (target.Id == throwingId)
                {
                    return Task.FromException<MangaDeletionResult>(
                        new InvalidOperationException("second delete boom")
                    );
                }
                return Task.FromResult(
                    new MangaDeletionResult(
                        target.Id,
                        true,
                        new[]
                        {
                            new ChapterDeletionResult(
                                removedChapterId,
                                true,
                                Array.Empty<ChapterFileDeletionResult>()
                            ),
                        }
                    )
                );
            });

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog>
            {
                { x => x.Mangas, new[] { removed, throwing } },
            }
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

        // The first row was removed before the second deletion threw; it must already have been
        // detached from the circuit's tracked graph instead of remaining selected/tracked.
        Assert.Equal(EntityState.Detached, _dbContext.Entry(removed).State);
        Assert.Equal(EntityState.Detached, _dbContext.Entry(removedChapter).State);
        Assert.DoesNotContain(removed, library.MangaSeries);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(throwing).State);
        Assert.False(_dbContext.ChangeTracker.HasChanges());
        _snackbar.Received(1).Add("Error_Unexpected", Severity.Error);
        Assert.Contains(_mangasLogger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message == $"Failed to delete manga {throwingId}"
        );
    }

    [Fact]
    public async Task DeleteMangasDialog_DeclaresNonDismissibleDefaultOptionsAndCancelStillCloses()
    {
        Library library = CreateLibrary();
        Manga manga = CreateManga(library);

        IRenderedComponent<MudDialogProvider> provider = Render<MudDialogProvider>();
        IDialogService dialogs = Services.GetRequiredService<IDialogService>();
        IDialogReference dialog = await dialogs.ShowAsync<DeleteMangasDialog>(
            null,
            new DialogParameters<DeleteMangasDialog> { { x => x.Mangas, new[] { manga } } }
        );
        provider.WaitForAssertion(() =>
            Assert.Equal(2, provider.FindComponents<MudCheckBox<bool>>().Count)
        );

        MudDialog mudDialog = provider.FindComponents<MudDialog>().Single().Instance;
        Assert.NotNull(mudDialog.Options);
        Assert.False(mudDialog.Options.BackdropClick ?? true);
        Assert.False(mudDialog.Options.CloseOnEscapeKey ?? true);
        Assert.False(mudDialog.Options.CloseOnNavigation ?? true);
        Assert.False(mudDialog.Options.CloseButton ?? true);

        await provider.InvokeAsync(() =>
            provider
                .FindAll("button")
                .First(button => button.TextContent.Trim() == "Cancel")
                .Click(new MouseEventArgs())
        );
        DialogResult? result = await dialog.Result.WaitAsync(
            TimeSpan.FromSeconds(5),
            CancellationToken.None
        );
        Assert.NotNull(result);
        Assert.True(result.Canceled);
    }

    [Fact]
    public void NonDismissibleDialogOptions_DefaultAndCreateDisableEveryDismissal()
    {
        foreach (
            DialogOptions options in new[]
            {
                NonDismissibleDialogOptions.Default,
                NonDismissibleDialogOptions.Create(),
            }
        )
        {
            Assert.False(options.BackdropClick ?? true);
            Assert.False(options.CloseOnEscapeKey ?? true);
            Assert.False(options.CloseOnNavigation ?? true);
            Assert.False(options.CloseButton ?? true);
        }

        Assert.Equal(NonDismissibleDialogOptions.Default, NonDismissibleDialogOptions.Create());
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        // Run the whole teardown on the thread pool: bUnit's service-provider disposal (which
        // disposes the shared ApplicationDbContext) and the database drop both resume async
        // continuations, and resuming them on the renderer's synchronization context can deadlock.
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);

        TestDatabaseHelper.TestDbContext testDb = _testDb;
        await testDb.DisposeAsync().ConfigureAwait(false);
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
