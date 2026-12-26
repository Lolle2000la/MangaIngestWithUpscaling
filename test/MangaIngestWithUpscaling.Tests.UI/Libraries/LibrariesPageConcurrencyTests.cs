using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using LibrariesPage = MangaIngestWithUpscaling.Components.Libraries.Libraries;

namespace MangaIngestWithUpscaling.Tests.UI.Libraries;

public class LibrariesPageConcurrencyTests : BunitContext
{
    private readonly DeleteFailureInterceptor _deleteFailure = new();
    private readonly IDialogService _dialog = Substitute.For<IDialogService>();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();
    private readonly RecordingLogger<LibrariesPage> _logger = new();
    private readonly TaskQueue _taskQueue = Substitute.For<TaskQueue>(
        Substitute.For<IServiceScopeFactory>(),
        Substitute.For<ILogger<TaskQueue>>()
    );
    private readonly TestDatabase _database;
    private readonly TestDbContextFactory _factory;

    public LibrariesPageConcurrencyTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        _factory = new TestDbContextFactory(_database, _deleteFailure);

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(_factory);
        Services.AddSingleton(_dialog);
        Services.AddSingleton(_snackbar);
        Services.AddSingleton<ILogger<LibrariesPage>>(_logger);
        // The page injects ITaskQueue; the concrete registration stays for any collaborator that
        // still resolves the concrete queue, and both point at the same substitute.
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton<ITaskQueue>(_taskQueue);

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
    public async Task DeleteLibrary_WhenRowAlreadyDeletedConcurrently_DoesNotThrowAndRowDisappears()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        int id = await SeedLibraryAsync("Concurrent Delete", ct);
        ConfirmDialog(true);
        IRenderedComponent<LibrariesPage> component = RenderLibraries("Concurrent Delete");

        // A concurrent writer removes the row before the page's delete runs.
        await using (ApplicationDbContext db = _factory.CreateDbContext())
        {
            await db.Libraries.Where(l => l.Id == id).ExecuteDeleteAsync(ct);
        }

        ClickDelete(component);

        component.WaitForAssertion(() =>
            Assert.DoesNotContain("Concurrent Delete", component.Markup)
        );
        Assert.Null(await FindLibraryAsync(id, ct));
        Assert.Empty(_snackbar.ReceivedCalls());
        Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteLibrary_WhenSaveFails_ReportsErrorKeepsRowAndLeavesNoStaleTrackedDeletion()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        int id = await SeedLibraryAsync("Failing Delete", ct);
        ConfirmDialog(true);
        IRenderedComponent<LibrariesPage> component = RenderLibraries("Failing Delete");

        _deleteFailure.Enabled = true;
        try
        {
            ClickDelete(component);

            component.WaitForAssertion(() =>
                Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Error)
            );
        }
        finally
        {
            _deleteFailure.Enabled = false;
        }

        _snackbar
            .Received(1)
            .Add(
                Arg.Is<string>(message => message.Contains("Error_DeleteLibrary")),
                Severity.Error
            );
        Assert.NotNull(await FindLibraryAsync(id, ct));
        component.WaitForAssertion(() =>
        {
            Assert.Contains("Failing Delete", component.Markup);
            IRenderedComponent<MudIconButton> deleteButton = component
                .FindComponents<MudIconButton>()
                .Single(b => b.Instance.Icon == Icons.Material.Filled.Delete);
            Assert.False(deleteButton.Instance.Disabled);
        });

        // A later, unrelated SaveChanges must not flush a stale deletion from a shared context.
        await using (ApplicationDbContext db = _factory.CreateDbContext())
        {
            db.Libraries.Add(CreateLibrary("Unrelated Save"));
            await db.SaveChangesAsync(ct);
        }

        Assert.NotNull(await FindLibraryAsync(id, ct));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteLibrary_DoubleInvocation_ConfirmsOnceAndDeletesOnce()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        int id = await SeedLibraryAsync("Double Click", ct);
        var pendingConfirmation = new TaskCompletionSource<bool?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _dialog
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(_ => pendingConfirmation.Task);
        IRenderedComponent<LibrariesPage> component = RenderLibraries("Double Click");
        Library library = (await FindLibraryAsync(id, ct))!;
        MethodInfo deleteMethod = typeof(LibrariesPage).GetMethod(
            "OnDeleteLibraryEntry",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;

        // First invocation blocks on the confirmation dialog; the second must hit the guard.
        Task<Task> firstStart = component.InvokeAsync(() =>
            Task.FromResult((Task)deleteMethod.Invoke(component.Instance, [library])!)
        );
        Task first = await firstStart;
        Assert.False(first.IsCompleted);

        Task<Task> secondStart = component.InvokeAsync(() =>
            Task.FromResult((Task)deleteMethod.Invoke(component.Instance, [library])!)
        );
        Task second = await secondStart;
        Assert.True(second.IsCompleted);

        _ = _dialog
            .Received(1)
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DialogOptions>()
            );

        pendingConfirmation.SetResult(true);
        await first;

        Assert.Null(await FindLibraryAsync(id, ct));
    }

    private void ConfirmDialog(bool? result)
    {
        _dialog
            .ShowMessageBoxAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DialogOptions>()
            )
            .Returns(Task.FromResult(result));
    }

    private IRenderedComponent<LibrariesPage> RenderLibraries(string libraryName)
    {
        IRenderedComponent<LibrariesPage> component = Render<LibrariesPage>();
        component.WaitForAssertion(() => Assert.Contains(libraryName, component.Markup));
        return component;
    }

    private static void ClickDelete(IRenderedComponent<LibrariesPage> component)
    {
        IRenderedComponent<MudIconButton> button = component
            .FindComponents<MudIconButton>()
            .Single(b => b.Instance.Icon == Icons.Material.Filled.Delete);
        button.Find("button").Click();
    }

    private async Task<int> SeedLibraryAsync(string name, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = _factory.CreateDbContext();
        Library library = CreateLibrary(name);
        db.Libraries.Add(library);
        await db.SaveChangesAsync(cancellationToken);
        return library.Id;
    }

    private static Library CreateLibrary(string name) =>
        new()
        {
            Name = name,
            NotUpscaledLibraryPath = "/test/not-upscaled",
            UpscaledLibraryPath = "/test/upscaled",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest", SortOrder = 0 }],
        };

    private async Task<Library?> FindLibraryAsync(int id, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext db = _factory.CreateDbContext();
        return await db
            .Libraries.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == id, cancellationToken);
    }

    private sealed class DeleteFailureInterceptor : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Enabled
                && eventData.Context is { } context
                && context.ChangeTracker.Entries<Library>().Any(e => e.State == EntityState.Deleted)
            )
            {
                throw new DbUpdateException("Simulated library delete failure.");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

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
