using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using MangaIngestWithUpscaling.Components.MangaManagement;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

public class MangasRenameTests : BunitContext
{
    private readonly BlockingQueryInterceptor _interceptor = new();
    private TestDatabaseHelper.TestDbContext _testDb = null!;
    private ApplicationDbContext _dbContext = null!;
    private IMangaMetadataChanger _metadataChanger = null!;
    private ITaskQueue _taskQueue = null!;
    private IDialogService _dialogService = null!;
    private ISnackbar _snackbar = null!;

    // Real (unstarted) registry: nothing flushes until a test pushes a task through the
    // registry's change hooks, so the lock-driven tests stay deterministic while the
    // enqueue-only tests keep seeing "nothing locked".
    private TaskRegistry _taskRegistry = null!;

    public MangasRenameTests()
    {
        _metadataChanger = Substitute.For<IMangaMetadataChanger>();
        _taskQueue = Substitute.For<ITaskQueue>();
        _dialogService = Substitute.For<IDialogService>();
        _snackbar = Substitute.For<ISnackbar>();
        _taskRegistry = TaskQueueUiTestSupport.CreateUnstartedRegistry();

        _testDb = TestDatabaseHelper.CreateDatabase(_interceptor);
        _dbContext = _testDb.Context;

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<ILogger<Mangas>>(Substitute.For<ILogger<Mangas>>());
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(_metadataChanger);
        Services.AddSingleton(_taskQueue);
        Services.AddSingleton(_taskRegistry);
        Services.AddSingleton(TaskQueueUiTestSupport.CreateSchedulerSubstitute());
        Services.AddSingleton(_dialogService);
        Services.AddSingleton(_snackbar);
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
    }

    private async Task<Manga> SeedMangaAsync(string title = "Old Title", bool? shouldUpscale = null)
    {
        var library = new Library
        {
            Id = 1,
            Name = "Test Library",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
            NotUpscaledLibraryPath = "/test/library",
            UpscaledLibraryPath = "/test/upscaled",
            FilterRules = new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(),
        };
        var manga = new Manga
        {
            Id = 1,
            PrimaryTitle = title,
            ShouldUpscale = shouldUpscale,
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return manga;
    }

    private async Task SeedChapterAsync()
    {
        Manga manga = await _dbContext
            .MangaSeries.Include(m => m.Chapters)
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        _dbContext.Chapters.Add(
            new Chapter
            {
                Id = 1,
                FileName = "Chapter 1.cbz",
                RelativePath = "Old Title/Chapter 1.cbz",
                Manga = manga,
                MangaId = manga.Id,
                IsUpscaled = false,
            }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SeedAlternativeTitleAsync()
    {
        _dbContext.MangaAlternativeTitles.Add(
            new MangaAlternativeTitle { MangaId = 1, Title = "Existing Alt" }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<Manga> SeedSecondMangaAsync(string title = "Second Title")
    {
        Library library = await _dbContext.Libraries.SingleAsync(
            l => l.Id == 1,
            CancellationToken.None
        );
        var manga = new Manga
        {
            Id = 2,
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
        };
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return manga;
    }

    /// <summary>
    /// Commits changes through a dedicated context, like a background rename task writes the
    /// row it processes, so the component-scoped context can be reconciled against the
    /// persisted state without racing it.
    /// </summary>
    private async Task CommitThroughBackendAsync(Func<ApplicationDbContext, Task> commit)
    {
        await Task.Run(async () =>
        {
            await using ApplicationDbContext backendContext = _testDb.CreateContext();
            await commit(backendContext).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Commits through the backend (like a background rename task writes the row it processes)
    /// and then fails the commit path, for use as the collision-prompt resolver stub: the prompt
    /// is where the commit window lives now that the inline changer is never called. The named
    /// method keeps the typed <see cref="Task`1" /> — an async lambda passed straight to
    /// NSubstitute's Returns infers a plain Task and fails to cast at invocation time.
    /// </summary>
    private async Task<RenameResult?> CommitBackendThenThrowAsync(
        Func<ApplicationDbContext, Task> commit,
        Exception exceptionToThrow
    )
    {
        await CommitThroughBackendAsync(commit);
        throw exceptionToThrow;
    }

    /// <summary>
    /// Pushes a pending rename task locking manga 1 into the registry and flushes it, so the
    /// page observes it as a live resource lock. Deterministic: nothing else notifies the
    /// registry, so every lock transition in a test comes from an explicit call here.
    /// </summary>
    private async Task<PersistedTask> QueuePendingRenameLockAsync(int taskId = 42)
    {
        PersistedTask task = new()
        {
            Id = taskId,
            Data = new RenameMangaTask(1, "New Title", true, $"operation-{taskId}"),
            Status = PersistedTaskStatus.Pending,
            Order = 1,
            CreatedAt = DateTime.UtcNow,
        };
        await TaskQueueUiTestSupport.NotifyTaskChangedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
        return task;
    }

    /// <summary>Removes a task from the registry view, like a completed/cancelled task does.</summary>
    private async Task ReleaseLockAsync(PersistedTask task)
    {
        await TaskQueueUiTestSupport.NotifyTaskRemovedAsync(_taskRegistry, task);
        TaskQueueUiTestSupport.FlushRegistry(_taskRegistry);
    }

    private static IElement? FindCancelEditButton(IRenderedComponent<Mangas> component) =>
        component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Cancel edit") == true);

    private static async Task OpenRowEditorAsync(
        IRenderedComponent<Mangas> component,
        string rowTitle
    )
    {
        component.WaitForAssertion(
            () => Assert.Contains(component.FindAll("td"), td => td.TextContent.Contains(rowTitle)),
            TimeSpan.FromSeconds(10)
        );

        IElement row = component
            .FindAll("tr")
            .First(tr => tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains(rowTitle));
        await component.InvokeAsync(() => row.ClickAsync(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
                Assert.True(
                    component.FindComponents<MudTextField<string>>().Count >= 2,
                    "Expected the row title editor to appear"
                ),
            TimeSpan.FromSeconds(10)
        );
    }

    private IRenderedComponent<Mangas> RenderMangas()
    {
        RenderFragment popover = builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
        };
        Render(popover);
        return Render<Mangas>();
    }

    private static async Task BeginRenameAsync(
        IRenderedComponent<Mangas> component,
        string newTitle,
        bool? toggleShouldUpscaleTo = null
    )
    {
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                ),
            TimeSpan.FromSeconds(10)
        );

        IElement row = component
            .FindAll("tr")
            .First(tr => tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains("Old Title"));
        await component.InvokeAsync(() => row.ClickAsync(new MouseEventArgs()));

        // The toolbar search box is always a MudTextField; the row enters edit mode once a second
        // one (the title editor) appears.
        component.WaitForAssertion(
            () =>
                Assert.True(
                    component.FindComponents<MudTextField<string>>().Count >= 2,
                    "Expected the row title editor to appear"
                ),
            TimeSpan.FromSeconds(10)
        );

        IRenderedComponent<MudTextField<string>> titleField = component
            .FindComponents<MudTextField<string>>()
            .Last();
        await component.InvokeAsync(() => titleField.Instance.ValueChanged.InvokeAsync(newTitle));

        if (toggleShouldUpscaleTo is bool shouldUpscale)
        {
            IRenderedComponent<MudCheckBox<bool?>> shouldUpscaleField = component
                .FindComponents<MudCheckBox<bool?>>()
                .Last();
            await component.InvokeAsync(() =>
                shouldUpscaleField.Instance.ValueChanged.InvokeAsync(shouldUpscale)
            );
        }

        IElement? commitButton = component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
        Assert.NotNull(commitButton);
        // Fire-and-forget click: the commit handler blocks until the fake changer returns.
        await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));
    }

    [Fact]
    public async Task Mangas_RenameCommitEnqueuesRenameTaskAndLeavesTrackedTitleUnchanged()
    {
        await SeedMangaAsync();

        RenameMangaTask? queuedTask = null;
        _taskQueue
            .EnqueueAsync(Arg.Any<RenameMangaTask>())
            .Returns(call =>
            {
                queuedTask = call.Arg<RenameMangaTask>();
                return Task.CompletedTask;
            });

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title");

        // The commit no longer runs the rename inline: it queues the task and restores the
        // tracked title, so the row keeps showing the old title until the task commits.
        component.WaitForAssertion(
            () =>
            {
                _snackbar
                    .Received(1)
                    .Add("Rename to \"New Title\" added to the task queue.", Severity.Info);
                Assert.NotNull(queuedTask);
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.Equal(1, queuedTask!.MangaId);
        Assert.Equal("New Title", queuedTask.TargetTitle);
        Assert.True(queuedTask.AddOldTitleToOtherTitles);
        Assert.True(Guid.TryParse(queuedTask.OperationId, out _));

        _ = _metadataChanger
            .DidNotReceive()
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );

        Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.False(_dbContext.ChangeTracker.HasChanges());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedManga.PrimaryTitle);
    }

    [Fact]
    public async Task Mangas_QueuedRenameTaskLocksRowAndCompletionReleasesIt()
    {
        await SeedMangaAsync();

        IRenderedComponent<Mangas> component = RenderMangas();
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                ),
            TimeSpan.FromSeconds(10)
        );
        Assert.Contains(component.FindAll("a"), a => a.GetAttribute("href") == "mangas/1");

        // The queued rename task locks the row: the edit link is replaced by a disabled
        // button and the pending task offers the cancel affordance.
        PersistedTask task = await QueuePendingRenameLockAsync();
        component.WaitForAssertion(
            () =>
            {
                Assert.DoesNotContain(component.FindAll("a"), a =>
                    a.GetAttribute("href") == "mangas/1"
                );
                Assert.Contains(component.FindAll("button"), b =>
                    b.GetAttribute("title") == "Cancel the queued task for this manga"
                );
            },
            TimeSpan.FromSeconds(10)
        );

        // The task completed and left the queue: the lock releases and the row reloads.
        await ReleaseLockAsync(task);
        component.WaitForAssertion(
            () =>
            {
                Assert.Contains(component.FindAll("a"), a => a.GetAttribute("href") == "mangas/1");
                Assert.DoesNotContain(component.FindAll("button"), b =>
                    b.GetAttribute("title") == "Cancel the queued task for this manga"
                );
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task Mangas_DisposingRenderer_CancelsInFlightCommitCleanupQuery()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(shouldUpscale: false);
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                Task.FromException<RenameResult?>(new InvalidOperationException("preflight boom"))
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                ),
            TimeSpan.FromSeconds(10)
        );

        IElement row = component
            .FindAll("tr")
            .First(tr => tr.QuerySelectorAll("td").Any() && tr.TextContent.Contains("Old Title"));
        await component.InvokeAsync(() => row.ClickAsync(new MouseEventArgs()));
        component.WaitForAssertion(
            () =>
                Assert.True(
                    component.FindComponents<MudTextField<string>>().Count >= 2,
                    "Expected the row title editor to appear"
                ),
            TimeSpan.FromSeconds(10)
        );
        IRenderedComponent<MudTextField<string>> titleField = component
            .FindComponents<MudTextField<string>>()
            .Last();
        await component.InvokeAsync(() =>
            titleField.Instance.ValueChanged.InvokeAsync("New Title")
        );

        IElement? commitButton = component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
        Assert.NotNull(commitButton);

        // Hold the cleanup query so disposal lands while it is in flight.
        _interceptor.ResetObservedQueries();
        QueryGate gate = _interceptor.Block(c =>
            c.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );
        await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));

        await gate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, _interceptor.ActiveQueries);

        await DisposeComponentsAsync();

        // The cleanup query must observe disposal instead of outliving the renderer.
        await gate.Canceled.WaitAsync(TimeSpan.FromSeconds(10), ct);
        for (int attempt = 0; attempt < 200 && _interceptor.ActiveQueries > 0; attempt++)
        {
            await Task.Delay(10, ct);
        }
        Assert.Equal(0, _interceptor.ActiveQueries);
    }

    [Fact]
    public async Task Mangas_DisposingRenderer_DoesNotCancelInFlightCommitSave()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        IRenderedComponent<MudCheckBox<bool?>> shouldUpscaleField = component
            .FindComponents<MudCheckBox<bool?>>()
            .Last();
        await component.InvokeAsync(() =>
            shouldUpscaleField.Instance.ValueChanged.InvokeAsync(true)
        );

        // Hold the pre-save's UPDATE and dispose during it: a user save must not observe the
        // disposal token.
        QueryGate gate = _interceptor.Block(c =>
            c.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && c.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );

        IElement? commitButton = component
            .FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
        Assert.NotNull(commitButton);
        try
        {
            await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));
            await gate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, _interceptor.ActiveQueries);

            await DisposeComponentsAsync();
        }
        finally
        {
            gate.Release();
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga? persisted = null;
        for (int attempt = 0; attempt < 200; attempt++)
        {
            persisted = await verify
                .MangaSeries.AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == 1, ct);
            if (persisted?.ShouldUpscale == true && _interceptor.ActiveQueries == 0)
            {
                break;
            }
            await Task.Delay(50, ct);
        }
        Assert.True(
            persisted?.ShouldUpscale == true,
            "The in-flight commit save must persist after the renderer is disposed"
        );
        Assert.Equal(0, _interceptor.ActiveQueries);
    }

    [Fact]
    public async Task Mangas_DisposingRenderer_DiscardsDirtyRowFromFailedCommitCleanup()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        await SeedAlternativeTitleAsync();

        bool failSaves = false;
        EventHandler<SavingChangesEventArgs> failSaveHandler = (_, _) =>
        {
            if (failSaves)
            {
                throw new InvalidOperationException("save boom");
            }
        };
        _dbContext.SavingChanges += failSaveHandler;
        // Let the save-failure snackbar throw so the failure escapes into the outer commit catch
        // and reaches the cleanup reconcile.
        _snackbar
            .When(s =>
                s.Add("Error: save boom", Severity.Error, Arg.Any<Action<SnackbarOptions>?>())
            )
            .Do(_ =>
            {
                throw new InvalidOperationException("snackbar boom");
            });

        QueryGate? cleanupGate = null;
        try
        {
            failSaves = true;
            IRenderedComponent<Mangas> component = RenderMangas();
            await OpenRowEditorAsync(component, "Old Title");
            IRenderedComponent<MudTextField<string>> titleField = component
                .FindComponents<MudTextField<string>>()
                .Last();
            await component.InvokeAsync(() =>
                titleField.Instance.ValueChanged.InvokeAsync("New Title")
            );
            IRenderedComponent<MudCheckBox<bool?>> shouldUpscaleField = component
                .FindComponents<MudCheckBox<bool?>>()
                .Last();
            await component.InvokeAsync(() =>
                shouldUpscaleField.Instance.ValueChanged.InvokeAsync(true)
            );

            // Hold the cleanup reconcile SELECT so disposal lands while it is in flight.
            _interceptor.ResetObservedQueries();
            cleanupGate = _interceptor.Block(c =>
                c.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
            );

            IElement? commitButton = component
                .FindAll("button")
                .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
            Assert.NotNull(commitButton);
            await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));

            await cleanupGate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, _interceptor.ActiveQueries);
            Assert.True(_dbContext.ChangeTracker.HasChanges());

            CircuitDbContextGate dbGate = Services.GetRequiredService<CircuitDbContextGate>();
            await DisposeComponentsAsync();
            await cleanupGate.Canceled.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Wait for the cleanup to leave the gate: its discard runs while holding it.
            await dbGate
                .RunDetachedAsync(() => Task.CompletedTask, ct)
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, _interceptor.ActiveQueries);
            Assert.False(_dbContext.ChangeTracker.HasChanges());
            Assert.DoesNotContain(_dbContext.ChangeTracker.Entries<Manga>(), entry =>
                entry.Entity.Id == 1
            );
            Assert.Equal(
                EntityState.Unchanged,
                _dbContext.ChangeTracker.Entries<Chapter>().Single(e => e.Entity.Id == 1).State
            );
            Assert.Equal(
                EntityState.Unchanged,
                _dbContext
                    .ChangeTracker.Entries<MangaAlternativeTitle>()
                    .Single(e => e.Entity.MangaId == 1 && e.Entity.Title == "Existing Alt")
                    .State
            );

            await using ApplicationDbContext verify = _testDb.CreateContext();
            Manga persisted = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == 1, ct);
            Assert.Equal("Old Title", persisted.PrimaryTitle);
            Assert.False(persisted.ShouldUpscale);
        }
        finally
        {
            cleanupGate?.Release();
            failSaves = false;
            _dbContext.SavingChanges -= failSaveHandler;
        }
    }

    [Fact]
    public async Task Mangas_DisposeBeforeFailedCommitCleanupGateAcquired_StillDiscardsDirtyRow()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        await SeedAlternativeTitleAsync();

        bool failSaves = false;
        EventHandler<SavingChangesEventArgs> failSaveHandler = (_, _) =>
        {
            if (failSaves)
            {
                throw new InvalidOperationException("save boom");
            }
        };
        _dbContext.SavingChanges += failSaveHandler;
        // Let the pre-save's error snackbar throw so the failure escapes into the outer commit
        // catch and reaches CleanupFailedRowEditAsync.
        _snackbar
            .When(s =>
                s.Add("Error: save boom", Severity.Error, Arg.Any<Action<SnackbarOptions>?>())
            )
            .Do(_ => throw new InvalidOperationException("snackbar boom"));

        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        IRenderedComponent<Mangas>? component = null;
        TaskCompletionSource<bool>? releaseGate = null;
        Task? holder = null;
        Task? commit = null;
        bool disposed = false;
        try
        {
            failSaves = true;
            component = RenderMangas();
            await OpenRowEditorAsync(component, "Old Title");
            IRenderedComponent<MudTextField<string>> titleField = component
                .FindComponents<MudTextField<string>>()
                .Last();
            await component.InvokeAsync(() =>
                titleField.Instance.ValueChanged.InvokeAsync("New Title")
            );
            IRenderedComponent<MudCheckBox<bool?>> shouldUpscaleField = component
                .FindComponents<MudCheckBox<bool?>>()
                .Last();
            await component.InvokeAsync(() =>
                shouldUpscaleField.Instance.ValueChanged.InvokeAsync(true)
            );

            // Hold the gate so the commit's uncancelled pre-save queues behind it.
            (holder, releaseGate) = await HoldGateAsync(gate, ct);

            Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);

            // Run the commit handler directly instead of clicking: the returned task completes only
            // after the failure cleanup and its discard finished, so the ChangeTracker below is
            // never read concurrently with the commit's own SaveChanges/detach work.
            Task commitTask = component.InvokeAsync(() =>
                InvokePrivateTask(component.Instance, "OnCommitEdit", trackedManga)
            );
            commit = commitTask;
            Assert.True(_dbContext.ChangeTracker.HasChanges());

            // Dispose while the pre-save is still queued: its uncancelled gate acquisition still
            // runs, fails, and the cleanup's gate call observes an already-cancelled token.
            await DisposeComponentsAsync();
            disposed = true;
            releaseGate.TrySetResult(true);

            await commitTask.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, _interceptor.ActiveQueries);
            Assert.False(_dbContext.ChangeTracker.HasChanges());
            Assert.DoesNotContain(_dbContext.ChangeTracker.Entries<Manga>(), e => e.Entity.Id == 1);
            Assert.Equal(
                EntityState.Unchanged,
                _dbContext.ChangeTracker.Entries<Chapter>().Single(e => e.Entity.Id == 1).State
            );
            Assert.Equal(
                EntityState.Unchanged,
                _dbContext
                    .ChangeTracker.Entries<MangaAlternativeTitle>()
                    .Single(e => e.Entity.MangaId == 1 && e.Entity.Title == "Existing Alt")
                    .State
            );

            // Only the pre-save's save-error snackbar was shown; the disposal cleanup reported
            // nothing.
            _snackbar
                .Received(1)
                .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
            _snackbar
                .Received(1)
                .Add("Error: save boom", Severity.Error, Arg.Any<Action<SnackbarOptions>?>());

            await using ApplicationDbContext verify = _testDb.CreateContext();
            Manga persisted = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == 1, ct);
            Assert.Equal("Old Title", persisted.PrimaryTitle);
            Assert.False(persisted.ShouldUpscale);
        }
        finally
        {
            releaseGate?.TrySetResult(true);
            if (component is not null && !disposed)
            {
                await DisposeComponentsAsync();
            }

            // Never leave the commit task running into the next test.
            if (commit is not null)
            {
                try
                {
                    await commit.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
                catch (Exception) { }
            }

            failSaves = false;
            _dbContext.SavingChanges -= failSaveHandler;
        }
    }

    [Fact]
    public async Task Mangas_PendingRenameCancelRequestsQueueCancellationAndReportsNotPendingAsWarning()
    {
        await SeedMangaAsync();

        const int TaskId = 42;
        await QueuePendingRenameLockAsync(TaskId);
        _taskQueue
            .TryCancelPendingAsync(TaskId)
            .Returns(Task.FromResult(PendingCancelOutcome.NotPending));

        IRenderedComponent<Mangas> component = RenderMangas();
        component.WaitForAssertion(
            () =>
                Assert.Contains(component.FindAll("button"), b =>
                    b.GetAttribute("title") == "Cancel the queued task for this manga"
                ),
            TimeSpan.FromSeconds(10)
        );

        IElement cancelButton = component
            .FindAll("button")
            .First(b => b.GetAttribute("title") == "Cancel the queued task for this manga");
        await component.InvokeAsync(() => cancelButton.Click(new MouseEventArgs()));

        // Cancelling the queued task no longer cancels an inline rename token: the page asks
        // the queue to pull the pending task, and a refused cancellation warns instead of
        // failing with an error.
        component.WaitForAssertion(
            () =>
            {
                _taskQueue.Received(1).TryCancelPendingAsync(TaskId);
                _snackbar
                    .Received(1)
                    .Add(
                        "The task is no longer pending; it may have started or already finished. The manga stays locked until it completes.",
                        Severity.Warning
                    );
            },
            TimeSpan.FromSeconds(10)
        );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Severity.Error, Arg.Any<Action<SnackbarOptions>?>());
    }

    [Theory]
    [InlineData(
        RenameResult.Merged,
        "A manga with this title already exists; merge queued",
        Severity.Info
    )]
    [InlineData(RenameResult.Cancelled, "Rename cancelled", Severity.Warning)]
    public async Task Mangas_RowRename_TitleCollisionPromptRunsOutsideCircuitGateAndKeepsPersistedState(
        RenameResult collisionResolution,
        string expectedMessage,
        Severity expectedSeverity
    )
    {
        await SeedMangaAsync(shouldUpscale: false);

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        var promptStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var promptRelease = new TaskCompletionSource<RenameResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                promptStarted.TrySetResult(true);
                return promptRelease.Task;
            });

        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // While the collision prompt is open, a gated operation on the circuit must proceed:
            // the component must not be holding the circuit-wide gate across the prompt.
            CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
            await gate.RunAsync(() => Task.CompletedTask, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            promptRelease.TrySetResult(collisionResolution);

            component.WaitForAssertion(
                () =>
                {
                    _snackbar.Received(1).Add(expectedMessage, expectedSeverity);
                    Assert.Contains(component.FindAll("td"), td =>
                        td.TextContent.Contains("Old Title")
                    );
                },
                TimeSpan.FromSeconds(10)
            );

            // Neither the collision outcomes rename inline nor queue a rename task; the
            // resolver already queued the merge task for Merged.
            _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());
            _ = _metadataChanger
                .DidNotReceive()
                .ChangeMangaTitle(
                    Arg.Any<Manga>(),
                    Arg.Any<string>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<IProgress<MangaRenameProgress>>()
                );

            // The non-title edit was saved before the prompt ran, so it stays persisted (and
            // tracked) while the title goes back to the old one.
            Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
            Assert.Equal("Old Title", trackedManga.PrimaryTitle);
            Assert.True(trackedManga.ShouldUpscale);
            Assert.False(_dbContext.ChangeTracker.HasChanges());

            await using ApplicationDbContext verify = _testDb.CreateContext();
            Manga persisted = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == 1, CancellationToken.None);
            Assert.Equal("Old Title", persisted.PrimaryTitle);
            Assert.True(persisted.ShouldUpscale);
        }
        finally
        {
            promptRelease.TrySetResult(collisionResolution);
        }
    }

    [Fact]
    public async Task Mangas_RowRename_PromptCancelled_KeepsSavedNonTitleEditsAndQueuesNothing()
    {
        await SeedMangaAsync(shouldUpscale: false);

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<RenameResult?>(RenameResult.Cancelled));

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _metadataChanger
                    .Received(1)
                    .ResolveTitleCollisionAsync(1, "New Title", Arg.Any<CancellationToken>());
                _snackbar.Received(1).Add("Rename cancelled", Severity.Warning);
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        // The prompt decided the rename must not run: nothing is queued and the inline
        // changer is never called.
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());
        _ = _metadataChanger
            .DidNotReceive()
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );

        // The non-title edit was saved before the prompt ran, so declining the rename keeps
        // it persisted while the title stays at the old one.
        component.WaitForAssertion(
            () =>
            {
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.True(trackedManga.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify.MangaSeries.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.True(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PromptThrows_ReportsErrorKeepsSavedNonTitleEditsAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromException<RenameResult?>(new InvalidOperationException("preflight boom"))
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        _ = _metadataChanger
            .DidNotReceive()
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );

        // The non-title edit was saved before the prompt ran, so the failed prompt keeps it
        // persisted while the title stays at the old one.
        Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
        Assert.Equal("Old Title", trackedManga.PrimaryTitle);
        Assert.True(trackedManga.ShouldUpscale);
        Assert.False(_dbContext.ChangeTracker.HasChanges());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify.MangaSeries.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.True(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_ExternalCommitThenPreflightCancellationReconcilesPersistedState()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();

        // The component never commits a title inline any more: the rename runs as a task.
        // Simulate the equivalent failure window — a rename task commits the new title and
        // the chapter paths through its own context, then the commit path fails with a
        // cancellation — by committing inside the collision prompt and throwing after it.
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                CommitBackendThenThrowAsync(
                    async backendContext =>
                    {
                        Manga persistedManga = await backendContext
                            .MangaSeries.Include(m => m.OtherTitles)
                            .SingleAsync(m => m.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persistedManga.ChangePrimaryTitle("New Title", true);
                        Chapter persistedChapter = await backendContext
                            .Chapters.SingleAsync(c => c.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persistedChapter.RelativePath = "New Title/Chapter 1.cbz";
                        await backendContext
                            .SaveChangesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    },
                    new OperationCanceledException("post-commit cancellation")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: post-commit cancellation", Severity.Error);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("New Title", trackedManga.PrimaryTitle);
                // The non-title edit was saved before the prompt ran, so it survives the
                // post-commit cancellation.
                Assert.True(trackedManga.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("New Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("New Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.Include(m => m.OtherTitles)
            .AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("New Title", persistedManga.PrimaryTitle);
        Assert.Contains(persistedManga.OtherTitles, title => title.Title == "Old Title");
        Chapter persistedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == 1, CancellationToken.None);
        Assert.Equal("New Title/Chapter 1.cbz", persistedChapter.RelativePath);
    }

    [Fact]
    public async Task Mangas_RowRename_ExternalCommitThenPreflightExceptionShowsPersistedTitle()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();

        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                CommitBackendThenThrowAsync(
                    async backendContext =>
                    {
                        Manga persistedManga = await backendContext
                            .MangaSeries.Include(m => m.OtherTitles)
                            .SingleAsync(m => m.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persistedManga.ChangePrimaryTitle("New Title", true);
                        Chapter persistedChapter = await backendContext
                            .Chapters.SingleAsync(c => c.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persistedChapter.RelativePath = "New Title/Chapter 1.cbz";
                        await backendContext
                            .SaveChangesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    },
                    new InvalidOperationException("post-commit boom")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: post-commit boom", Severity.Error);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("New Title", trackedManga.PrimaryTitle);
                // The non-title edit was saved before the prompt ran, so it survives the
                // post-commit failure.
                Assert.True(trackedManga.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("New Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("New Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("New Title", persistedManga.PrimaryTitle);
        // The pre-save persisted the non-title edit before the prompt ran, so it survives
        // the post-commit failure alongside the externally committed title.
        Assert.True(persistedManga.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PromptCancellationAfterPreSave_KeepsSavedNonTitleEdits()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();

        // The pre-save persists the non-title edits before the collision prompt runs: when the
        // prompt itself fails with a cancellation and nothing committed, the saved non-title
        // edit stays persisted, the title stays old and nothing is queued.
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromException<RenameResult?>(
                    new OperationCanceledException("pre-commit cancellation")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: pre-commit cancellation", Severity.Error);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.True(trackedManga.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("Old Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );
        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedManga.PrimaryTitle);
        Assert.True(persistedManga.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_DisposeWhileRowEditCancelQueued_DiscardsDirtyTrackedRow()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        await SeedAlternativeTitleAsync();

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        IRenderedComponent<MudTextField<string>> titleField = component
            .FindComponents<MudTextField<string>>()
            .Last();
        await component.InvokeAsync(() =>
            titleField.Instance.ValueChanged.InvokeAsync("New Title")
        );

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        (Task holder, TaskCompletionSource<bool> releaseGate) = await HoldGateAsync(gate, ct);
        try
        {
            IElement? cancelButton = FindCancelEditButton(component);
            Assert.NotNull(cancelButton);
            await component.InvokeAsync(() => cancelButton!.Click(new MouseEventArgs()));

            // The restore is queued behind the held gate, leaving the row dirty.
            Assert.Equal(
                "New Title",
                _dbContext.MangaSeries.Local.Single(m => m.Id == 1).PrimaryTitle
            );
            Assert.True(_dbContext.ChangeTracker.HasChanges());

            await DisposeComponentsAsync();
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);
        for (int attempt = 0; attempt < 200 && _dbContext.ChangeTracker.HasChanges(); attempt++)
        {
            await Task.Delay(10, ct);
        }

        Assert.False(_dbContext.ChangeTracker.HasChanges());

        // Two post-disposal outcomes are valid: the disposal cancel detached the row, or the
        // restore won the race against disposal and left the old snapshot tracked and clean.
        // If it is still tracked, it must not carry the abandoned edit.
        EntityEntry<Manga>? tracked = _dbContext
            .ChangeTracker.Entries<Manga>()
            .SingleOrDefault(entry => entry.Entity.Id == 1);
        if (tracked is not null)
        {
            Assert.Equal(EntityState.Unchanged, tracked.State);
            Assert.Equal("Old Title", tracked.Entity.PrimaryTitle);
            Assert.False(tracked.Entity.ShouldUpscale);
        }

        // The discard must only detach the Manga entry: related tracked rows stay attached.
        Assert.Equal(
            EntityState.Unchanged,
            _dbContext.ChangeTracker.Entries<Chapter>().Single(e => e.Entity.Id == 1).State
        );
        Assert.Equal(
            EntityState.Unchanged,
            _dbContext
                .ChangeTracker.Entries<MangaAlternativeTitle>()
                .Single(e => e.Entity.MangaId == 1 && e.Entity.Title == "Existing Alt")
                .State
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify.MangaSeries.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.False(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_QueueRejectionRestoresTitleAndKeepsPersistedNonTitleEdits()
    {
        await SeedMangaAsync(shouldUpscale: false);

        // The queue refuses the rename (for example another mutation task already locks the
        // manga): the commit restores the tracked title, but the non-title edits saved before
        // the rejected enqueue stay persisted.
        _taskQueue
            .EnqueueAsync(Arg.Any<RenameMangaTask>())
            .Returns(call => Task.FromException(new InvalidOperationException("queue boom")));

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar
                    .Received(1)
                    .Add("Error: the rename could not be queued: queue boom", Severity.Error);
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.True(trackedManga.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        _ = _metadataChanger
            .DidNotReceive()
            .ChangeMangaTitle(
                Arg.Any<Manga>(),
                Arg.Any<string>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<IProgress<MangaRenameProgress>>()
            );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedManga = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedManga.PrimaryTitle);
        Assert.True(persistedManga.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_SaveChangesFailure_DoesNotQueueRenameAndLeavesContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        // Fail the pre-save's SaveChanges through the context's SavingChanges event: the commit
        // must report the error, reconcile the row back to the persisted state and queue nothing.
        bool failSaves = false;
        EventHandler<SavingChangesEventArgs> failSaveHandler = (_, _) =>
        {
            if (failSaves)
            {
                throw new InvalidOperationException("save boom");
            }
        };
        _dbContext.SavingChanges += failSaveHandler;
        try
        {
            failSaves = true;

            IRenderedComponent<Mangas> component = RenderMangas();
            await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

            component.WaitForAssertion(
                () =>
                {
                    _snackbar.Received(1).Add("Error: save boom", Severity.Error);
                    Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                    Assert.False(trackedManga.ShouldUpscale);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                    Assert.Contains(component.FindAll("td"), td =>
                        td.TextContent.Contains("Old Title")
                    );
                },
                TimeSpan.FromSeconds(10)
            );

            // The failed save must not reach the collision prompt or the task queue.
            _ = _metadataChanger
                .DidNotReceive()
                .ResolveTitleCollisionAsync(
                    Arg.Any<int>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                );
            _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

            await using ApplicationDbContext verify = _testDb.CreateContext();
            Manga persisted = await verify
                .MangaSeries.AsNoTracking()
                .SingleAsync(m => m.Id == 1, CancellationToken.None);
            Assert.Equal("Old Title", persisted.PrimaryTitle);
            Assert.False(persisted.ShouldUpscale);
        }
        finally
        {
            failSaves = false;
            _dbContext.SavingChanges -= failSaveHandler;
        }
    }

    [Fact]
    public async Task Mangas_RowEditCancel_SerializesTrackerRestoreThroughCircuitGate()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        IRenderedComponent<MudTextField<string>> titleField = component
            .FindComponents<MudTextField<string>>()
            .Last();
        await component.InvokeAsync(() =>
            titleField.Instance.ValueChanged.InvokeAsync("New Title")
        );

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        var gateHeld = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task holder = Task.Run(
            async () =>
            {
                await gate.RunAsync(async () =>
                {
                    gateHeld.TrySetResult(true);
                    await releaseGate.Task;
                });
            },
            ct
        );

        try
        {
            await gateHeld.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            IElement? cancelButton = FindCancelEditButton(component);
            Assert.NotNull(cancelButton);
            await component.InvokeAsync(() => cancelButton!.Click(new MouseEventArgs()));

            // The synchronous cancel callback must not mutate the shared tracker while the gate
            // is held by another operation; its restore is queued behind the gate.
            Manga trackedWhileHeld = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
            Assert.Equal("New Title", trackedWhileHeld.PrimaryTitle);
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);
        component.WaitForAssertion(
            () =>
            {
                Manga trackedManga = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", trackedManga.PrimaryTitle);
                Assert.False(trackedManga.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task Mangas_RowRename_SecondRowEditDuringTitlePreflightDoesNotClobberFirstCommit()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedSecondMangaAsync();

        var promptStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var promptRelease = new TaskCompletionSource<RenameResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                promptStarted.TrySetResult(true);
                return promptRelease.Task;
            });
        RenameMangaTask? queuedTask = null;
        _taskQueue
            .EnqueueAsync(Arg.Any<RenameMangaTask>())
            .Returns(call =>
            {
                queuedTask = call.Arg<RenameMangaTask>();
                return Task.CompletedTask;
            });

        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title");
            await promptStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            // While the first row's title-collision preflight is awaiting the user, start and
            // cancel an edit on a second row. The first commit must keep its own pre-edit
            // snapshot and finish.
            await OpenRowEditorAsync(component, "Second Title");
            IRenderedComponent<MudTextField<string>> secondTitleField = component
                .FindComponents<MudTextField<string>>()
                .Last();
            await component.InvokeAsync(() =>
                secondTitleField.Instance.ValueChanged.InvokeAsync("Second Edited")
            );
            IElement? cancelButton = FindCancelEditButton(component);
            Assert.NotNull(cancelButton);
            await component.InvokeAsync(() => cancelButton!.Click(new MouseEventArgs()));

            component.WaitForAssertion(
                () =>
                {
                    Manga second = _dbContext.MangaSeries.Local.Single(m => m.Id == 2);
                    Assert.Equal("Second Title", second.PrimaryTitle);
                    Assert.Equal(EntityState.Unchanged, _dbContext.Entry(second).State);
                },
                TimeSpan.FromSeconds(10)
            );

            promptRelease.TrySetResult(null);

            // The confirmed commit queues the rename instead of running it inline: the first
            // row's tracked title goes back to the old one and the task carries the new title.
            component.WaitForAssertion(
                () =>
                {
                    Assert.NotNull(queuedTask);
                    _snackbar
                        .Received(1)
                        .Add("Rename to \"New Title\" added to the task queue.", Severity.Info);
                    Manga first = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", first.PrimaryTitle);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );

            Assert.Equal(1, queuedTask!.MangaId);
            Assert.Equal("New Title", queuedTask.TargetTitle);
            _ = _metadataChanger
                .DidNotReceive()
                .ChangeMangaTitle(
                    Arg.Any<Manga>(),
                    Arg.Any<string>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<IProgress<MangaRenameProgress>>()
                );
        }
        finally
        {
            promptRelease.TrySetResult(null);
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
    }

    [Fact]
    public async Task Mangas_RowEdit_ShouldUpscaleOnly_IsPersistedAndContextClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "Old Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                using ApplicationDbContext verify = _testDb.CreateContext();
                Manga persisted = verify.MangaSeries.AsNoTracking().Single(m => m.Id == 1);
                Assert.True(persisted.ShouldUpscale);
                Assert.Equal("Old Title", persisted.PrimaryTitle);
            },
            TimeSpan.FromSeconds(10)
        );

        Assert.False(_dbContext.ChangeTracker.HasChanges());
    }

    [Fact]
    public async Task Mangas_RowEditCancelQueued_SameRowReEditAndCancelLeavesTrackerClean()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudTextField<string>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync("New Title")
        );
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudCheckBox<bool?>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync(true)
        );

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        (Task holder, TaskCompletionSource<bool> releaseGate) = await HoldGateAsync(gate, ct);
        try
        {
            IElement? firstCancelButton = FindCancelEditButton(component);
            Assert.NotNull(firstCancelButton);
            await component.InvokeAsync(() => firstCancelButton!.Click(new MouseEventArgs()));

            // The restore is queued behind the held gate, so the row still shows the
            // cancelled edit's values.
            Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
            Assert.Equal("New Title", tracked.PrimaryTitle);

            // Re-open the same row while the restore is still queued, change the editor, then
            // cancel this second session before the first restore can run.
            await OpenRowEditorAsync(component, "New Title");
            await component.InvokeAsync(() =>
                component
                    .FindComponents<MudTextField<string>>()
                    .Last()
                    .Instance.ValueChanged.InvokeAsync("Third Title")
            );
            IElement? secondCancelButton = FindCancelEditButton(component);
            Assert.NotNull(secondCancelButton);
            await component.InvokeAsync(() => secondCancelButton!.Click(new MouseEventArgs()));
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);
        component.WaitForAssertion(
            () =>
            {
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify.MangaSeries.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.False(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowEditCancelQueued_SameRowReEditKeepsNewEditsUntilCancel()
    {
        await SeedMangaAsync(shouldUpscale: false);

        IRenderedComponent<Mangas> component = RenderMangas();
        await OpenRowEditorAsync(component, "Old Title");
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudTextField<string>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync("New Title")
        );
        await component.InvokeAsync(() =>
            component
                .FindComponents<MudCheckBox<bool?>>()
                .Last()
                .Instance.ValueChanged.InvokeAsync(true)
        );

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        CircuitDbContextGate gate = Services.GetRequiredService<CircuitDbContextGate>();
        (Task holder, TaskCompletionSource<bool> releaseGate) = await HoldGateAsync(gate, ct);
        try
        {
            IElement? firstCancelButton = FindCancelEditButton(component);
            Assert.NotNull(firstCancelButton);
            await component.InvokeAsync(() => firstCancelButton!.Click(new MouseEventArgs()));

            await OpenRowEditorAsync(component, "New Title");
            await component.InvokeAsync(() =>
                component
                    .FindComponents<MudTextField<string>>()
                    .Last()
                    .Instance.ValueChanged.InvokeAsync("Third Title")
            );
        }
        finally
        {
            releaseGate.TrySetResult(true);
        }

        await holder.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // The queued restore must not overwrite the field the newer editor changed, while restoring
        // the newer editor's untouched field from the cancelled edit's baseline.
        component.WaitForAssertion(
            () =>
            {
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Third Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.True(_dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified);
                Assert.False(_dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified);
            },
            TimeSpan.FromSeconds(10)
        );

        IElement? secondCancelButton = FindCancelEditButton(component);
        Assert.NotNull(secondCancelButton);
        await component.InvokeAsync(() => secondCancelButton!.Click(new MouseEventArgs()));

        component.WaitForAssertion(
            () =>
            {
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.False(tracked.ShouldUpscale);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );
    }

    [Fact]
    public async Task Mangas_RowRename_PreflightThrowsAfterSameRowReEdit_ReconcilesReplacedSession()
    {
        await SeedMangaAsync(shouldUpscale: false);

        var promptStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var promptRelease = new TaskCompletionSource<RenameResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                promptStarted.TrySetResult(true);
                return promptRelease.Task;
            });

        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);
            await promptStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            // Start a newer edit on the same row while the first commit is still awaiting its
            // preflight prompt, then fail that preflight. The pre-save already put the tracked
            // title back to the old one, so the row editor opens on it.
            await OpenRowEditorAsync(component, "Old Title");
            promptRelease.TrySetException(new InvalidOperationException("preflight boom"));

            component.WaitForAssertion(
                () =>
                {
                    _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", tracked.PrimaryTitle);
                    // The pre-save persisted the non-title edit before the prompt ran.
                    Assert.True(tracked.ShouldUpscale);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            if (!promptRelease.Task.IsCompleted)
            {
                promptRelease.TrySetException(
                    new InvalidOperationException("test teardown preflight failure")
                );
            }
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.True(persisted.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PreSavePersistsPendingAlternativeTitleEdits_FailingPromptLeavesThemCommitted()
    {
        await SeedMangaAsync(shouldUpscale: false);
        _dbContext.MangaAlternativeTitles.Add(
            new MangaAlternativeTitle { MangaId = 1, Title = "Existing Alt" }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _dbContext.ChangeTracker.Clear();

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga tracked = await _dbContext
            .MangaSeries.Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, ct);
        MangaAlternativeTitle toDelete = tracked.OtherTitles.Single(t => t.Title == "Existing Alt");
        tracked.OtherTitles.Remove(toDelete);
        var draft = new MangaAlternativeTitle
        {
            Title = "Unsaved Draft",
            Manga = tracked,
            MangaId = tracked.Id,
        };
        tracked.OtherTitles.Add(draft);
        _dbContext.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Deleted, _dbContext.Entry(toDelete).State);
        Assert.Equal(EntityState.Added, _dbContext.Entry(draft).State);

        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                Task.FromException<RenameResult?>(new InvalidOperationException("preflight boom"))
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.True(tracked.ShouldUpscale);
                Assert.Equal(EntityState.Unchanged, _dbContext.Entry(tracked).State);
            },
            TimeSpan.FromSeconds(10)
        );

        // The pre-save runs before the collision prompt, so the pending alternative-title
        // deletion and draft are committed with it even though the prompt then fails: the
        // draft is persisted (Unchanged) and the deleted row is detached.
        Assert.Contains(draft, tracked.OtherTitles);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(draft).State);
        Assert.DoesNotContain(toDelete, tracked.OtherTitles);
        Assert.Equal(EntityState.Detached, _dbContext.Entry(toDelete).State);
        Assert.False(_dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified);
        Assert.False(_dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified);

        await using ApplicationDbContext verify = _testDb.CreateContext();
        List<string> persistedTitles = await verify
            .MangaAlternativeTitles.AsNoTracking()
            .Where(t => t.MangaId == 1)
            .Select(t => t.Title)
            .ToListAsync(ct);
        Assert.Equal(["Unsaved Draft"], persistedTitles);
    }

    [Fact]
    public async Task Mangas_RowRename_ExternalTitleCommitReconcilesCommittedAlternativeTitlesAndKeepsDraft()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();
        _dbContext.ChangeTracker.Clear();

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga tracked = await _dbContext
            .MangaSeries.Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, ct);
        var draft = new MangaAlternativeTitle
        {
            Title = "Unsaved Draft",
            Manga = tracked,
            MangaId = tracked.Id,
        };
        tracked.OtherTitles.Add(draft);
        _dbContext.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Added, _dbContext.Entry(draft).State);

        // A rename task committed the new title through its own context — keeping the old
        // title as an alternative — and then the commit path failed.
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                CommitBackendThenThrowAsync(
                    async backendContext =>
                    {
                        Manga persistedManga = await backendContext
                            .MangaSeries.Include(m => m.OtherTitles)
                            .SingleAsync(m => m.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persistedManga.ChangePrimaryTitle("New Title", true);
                        await backendContext
                            .SaveChangesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    },
                    new OperationCanceledException("post-commit cancellation")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: post-commit cancellation", Severity.Error);
                Assert.Equal("New Title", tracked.PrimaryTitle);
                // The pre-save persisted the non-title edit and the draft before the prompt
                // ran, so both survive the post-commit cancellation.
                Assert.True(tracked.ShouldUpscale);
                Assert.False(_dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified);
                Assert.False(_dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified);
            },
            TimeSpan.FromSeconds(10)
        );

        // The draft was committed by the pre-save; the committed alternative title
        // reconciles as unchanged alongside it.
        Assert.Contains(draft, tracked.OtherTitles);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(draft).State);
        MangaAlternativeTitle committedOldTitle = tracked.OtherTitles.Single(t =>
            t.Title == "Old Title"
        );
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(committedOldTitle).State);
        Assert.False(_dbContext.Entry(committedOldTitle).Property(t => t.Title).IsModified);
        Assert.Equal(EntityState.Unchanged, _dbContext.Entry(tracked).State);
    }

    [Fact]
    public async Task Mangas_RowRename_RowDeletedDuringOperation_DetachesTrackedRowAndSelection()
    {
        await SeedMangaAsync(shouldUpscale: false);

        // The row disappears (a delete task removed it) while the commit path is between the
        // collision prompt and the gated save, and then the commit path fails.
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                CommitBackendThenThrowAsync(
                    async backend =>
                    {
                        Manga? persisted = await backend
                            .MangaSeries.SingleOrDefaultAsync(
                                m => m.Id == 1,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                        if (persisted is not null)
                        {
                            backend.MangaSeries.Remove(persisted);
                            await backend
                                .SaveChangesAsync(CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    },
                    new InvalidOperationException("row deleted during rename")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        component.WaitForAssertion(
            () =>
            {
                var selected =
                    (HashSet<Manga>)GetPrivateField(component.Instance, "selectedMangas");
                selected.Add(_dbContext.MangaSeries.Local.Single(m => m.Id == 1));
            },
            TimeSpan.FromSeconds(10)
        );

        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: row deleted during rename", Severity.Error);
                Assert.DoesNotContain(_dbContext.MangaSeries.Local, m => m.Id == 1);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.DoesNotContain(component.FindAll("td"), td =>
                    td.TextContent.Contains("Old Title") || td.TextContent.Contains("New Title")
                );
                var selected =
                    (HashSet<Manga>)GetPrivateField(component.Instance, "selectedMangas");
                Assert.DoesNotContain(selected, m => m.Id == 1);
            },
            TimeSpan.FromSeconds(10)
        );

        _ = _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RenameMangaTask>());

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Assert.Null(
            await verify
                .MangaSeries.AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == 1, CancellationToken.None)
        );
    }

    [Fact]
    public async Task Mangas_RowRename_ExternalScalarCommitThenPreflightFailureRefreshesTrackedScalars()
    {
        await SeedMangaAsync(shouldUpscale: false);

        // An unrelated actor changed the row's scalars while the commit path was awaiting the
        // collision prompt; the failure must reconcile the tracked row onto the persisted
        // values instead of reverting them to the pre-edit snapshot.
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                CommitBackendThenThrowAsync(
                    async backendContext =>
                    {
                        Manga persisted = await backendContext
                            .MangaSeries.SingleAsync(m => m.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persisted.ShouldUpscale = true;
                        persisted.Author = "External Author";
                        await backendContext
                            .SaveChangesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    },
                    new InvalidOperationException("external edit failure")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: external edit failure", Severity.Error);
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                Assert.True(tracked.ShouldUpscale);
                Assert.Equal("External Author", tracked.Author);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td => td.TextContent.Trim() == "True");
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persisted = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persisted.PrimaryTitle);
        Assert.True(persisted.ShouldUpscale);
        Assert.Equal("External Author", persisted.Author);
    }

    [Fact]
    public async Task Mangas_RowRename_ExternalTitleCommitWithRolledBackChapterReconcilesPersistedChapter()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedChapterAsync();

        // The rename committed only the title before the chapter phase failed: the chapter
        // paths on disk/database still carry the old title.
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                CommitBackendThenThrowAsync(
                    async backendContext =>
                    {
                        Manga persistedManga = await backendContext
                            .MangaSeries.Include(m => m.OtherTitles)
                            .SingleAsync(m => m.Id == 1, CancellationToken.None)
                            .ConfigureAwait(false);
                        persistedManga.ChangePrimaryTitle("New Title", true);
                        await backendContext
                            .SaveChangesAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                    },
                    new OperationCanceledException("chapter phase rolled back")
                )
            );

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: chapter phase rolled back", Severity.Error);
                Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                Assert.Equal("New Title", tracked.PrimaryTitle);
                // The pre-save persisted the non-title edit before the prompt ran.
                Assert.True(tracked.ShouldUpscale);
                Chapter trackedChapter = _dbContext.Chapters.Local.Single(c => c.Id == 1);
                Assert.Equal("Old Title/Chapter 1.cbz", trackedChapter.RelativePath);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
                Assert.Contains(component.FindAll("td"), td =>
                    td.TextContent.Contains("New Title")
                );
            },
            TimeSpan.FromSeconds(10)
        );

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Chapter persistedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title/Chapter 1.cbz", persistedChapter.RelativePath);
    }

    [Fact]
    public async Task Mangas_RowRename_QueuedCommitDuringSameRowReEditLeavesConsistentState()
    {
        await SeedMangaAsync(shouldUpscale: false);

        var promptStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var promptRelease = new TaskCompletionSource<RenameResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                promptStarted.TrySetResult(true);
                return promptRelease.Task;
            });
        RenameMangaTask? queuedTask = null;
        _taskQueue
            .EnqueueAsync(Arg.Any<RenameMangaTask>())
            .Returns(call =>
            {
                queuedTask = call.Arg<RenameMangaTask>();
                return Task.CompletedTask;
            });

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title");
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Start a replacement edit on the same row while the first commit awaits the
            // collision prompt, then let the first commit finish: it queues the rename task
            // instead of committing the title inline. The pre-save already restored the
            // tracked title, so the replacement editor opens on the old one.
            await OpenRowEditorAsync(component, "Old Title");
            promptRelease.TrySetResult(null);

            component.WaitForAssertion(
                () =>
                {
                    Assert.NotNull(queuedTask);
                    _snackbar
                        .Received(1)
                        .Add("Rename to \"New Title\" added to the task queue.", Severity.Info);
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", tracked.PrimaryTitle);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );

            Assert.Equal(1, queuedTask!.MangaId);
            Assert.Equal("New Title", queuedTask.TargetTitle);
            _ = _metadataChanger
                .DidNotReceive()
                .ChangeMangaTitle(
                    Arg.Any<Manga>(),
                    Arg.Any<string>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<IProgress<MangaRenameProgress>>()
                );

            // Cancelling the replacement editor must not leave the row dirty: the queued
            // commit restored the tracked title before it saved, so the restore lands clean.
            MethodInfo restoreOnCancel = typeof(Mangas).GetMethod(
                "RestoreOnCancel",
                BindingFlags.Instance | BindingFlags.NonPublic
            )!;
            Manga trackedForCancel = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
            await component.InvokeAsync(() =>
                restoreOnCancel.Invoke(component.Instance, new object[] { trackedForCancel })
            );

            component.WaitForAssertion(
                () =>
                {
                    Assert.Empty(
                        (System.Collections.ICollection)GetPrivateField(
                            component.Instance,
                            "_pendingRowRestores"
                        )
                    );
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", tracked.PrimaryTitle);
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                    using ApplicationDbContext verify = _testDb.CreateContext();
                    Manga persisted = verify.MangaSeries.AsNoTracking().Single(m => m.Id == 1);
                    Assert.Equal("Old Title", persisted.PrimaryTitle);
                    Assert.False(persisted.ShouldUpscale);
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            promptRelease.TrySetResult(null);
        }
    }

    [Fact]
    public async Task Mangas_RowRename_PreflightFailureAfterReplacementCommitted_DoesNotRevertReplacementSave()
    {
        await SeedMangaAsync(shouldUpscale: false);
        await SeedSecondMangaAsync();

        var promptStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var promptRelease = new TaskCompletionSource<RenameResult?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                promptStarted.TrySetResult(true);
                return promptRelease.Task;
            });

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        IRenderedComponent<Mangas> component = RenderMangas();
        try
        {
            await BeginRenameAsync(component, "New Title");
            await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Replacement editor opens on the same row during the first commit's prompt. The
            // first commit's pre-save already restored the tracked title, so the editor opens
            // on the old one. The replacement saves its non-title edit through its own commit
            // before the stale preflight fails.
            await OpenRowEditorAsync(component, "Old Title");
            IRenderedComponent<MudCheckBox<bool?>> shouldUpscaleField = component
                .FindComponents<MudCheckBox<bool?>>()
                .Last();
            await component.InvokeAsync(() =>
                shouldUpscaleField.Instance.ValueChanged.InvokeAsync(true)
            );
            IElement? commitButton = component
                .FindAll("button")
                .FirstOrDefault(b => b.GetAttribute("aria-label")?.Contains("Commit edit") == true);
            Assert.NotNull(commitButton);
            await component.InvokeAsync(() => commitButton!.Click(new MouseEventArgs()));

            component.WaitForAssertion(
                () =>
                {
                    using ApplicationDbContext verify = _testDb.CreateContext();
                    Manga persisted = verify.MangaSeries.AsNoTracking().Single(m => m.Id == 1);
                    Assert.Equal("Old Title", persisted.PrimaryTitle);
                    Assert.True(persisted.ShouldUpscale);
                    Assert.False((bool)GetPrivateField(component.Instance, "_isProcessing"));
                },
                TimeSpan.FromSeconds(10)
            );

            promptRelease.TrySetException(new InvalidOperationException("preflight boom"));

            component.WaitForAssertion(
                () =>
                {
                    _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                    Manga tracked = _dbContext.MangaSeries.Local.Single(m => m.Id == 1);
                    Assert.Equal("Old Title", tracked.PrimaryTitle);
                    // The replacement's save survived the stale preflight failure.
                    Assert.True(tracked.ShouldUpscale);
                    Assert.False(
                        _dbContext.Entry(tracked).Property(m => m.PrimaryTitle).IsModified
                    );
                    Assert.False(
                        _dbContext.Entry(tracked).Property(m => m.ShouldUpscale).IsModified
                    );
                    Assert.False(_dbContext.ChangeTracker.HasChanges());
                },
                TimeSpan.FromSeconds(10)
            );
        }
        finally
        {
            if (!promptRelease.Task.IsCompleted)
            {
                promptRelease.TrySetException(
                    new InvalidOperationException("test teardown preflight failure")
                );
            }
        }

        await using ApplicationDbContext verify = _testDb.CreateContext();
        Manga persistedRow = await verify
            .MangaSeries.AsNoTracking()
            .SingleAsync(m => m.Id == 1, CancellationToken.None);
        Assert.Equal("Old Title", persistedRow.PrimaryTitle);
        Assert.True(persistedRow.ShouldUpscale);
    }

    [Fact]
    public async Task Mangas_RowRename_PreCommitFailureAfterExternalAltTitleDelete_DropsDetachedGhost()
    {
        await SeedMangaAsync(shouldUpscale: false);
        _dbContext.MangaAlternativeTitles.AddRange(
            new MangaAlternativeTitle { MangaId = 1, Title = "Old Title" },
            new MangaAlternativeTitle { MangaId = 1, Title = "Existing Alt" }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        _dbContext.ChangeTracker.Clear();

        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        Manga tracked = await _dbContext
            .MangaSeries.Include(m => m.OtherTitles)
            .SingleAsync(m => m.Id == 1, ct);
        MangaAlternativeTitle ghost = tracked.OtherTitles.Single(t => t.Title == "Old Title");

        async Task<RenameResult?> DeleteAltTitleThenFailAsync()
        {
            await Task.Run(async () =>
            {
                await using ApplicationDbContext backend = _testDb.CreateContext();
                MangaAlternativeTitle row = await backend.MangaAlternativeTitles.SingleAsync(
                    t => t.MangaId == 1 && t.Title == "Old Title",
                    CancellationToken.None
                );
                backend.MangaAlternativeTitles.Remove(row);
                await backend.SaveChangesAsync(CancellationToken.None);
            });
            throw new InvalidOperationException("preflight boom");
        }

        _metadataChanger
            .ResolveTitleCollisionAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => DeleteAltTitleThenFailAsync());

        IRenderedComponent<Mangas> component = RenderMangas();
        await BeginRenameAsync(component, "New Title", toggleShouldUpscaleTo: true);

        component.WaitForAssertion(
            () =>
            {
                _snackbar.Received(1).Add("Error: preflight boom", Severity.Error);
                Assert.Equal("Old Title", tracked.PrimaryTitle);
                // The pre-save persisted the non-title edit before the prompt ran.
                Assert.True(tracked.ShouldUpscale);
                Assert.DoesNotContain(tracked.OtherTitles, t => ReferenceEquals(t, ghost));
                Assert.DoesNotContain(tracked.OtherTitles, t => t.Title == "Old Title");
                Assert.Contains(tracked.OtherTitles, t => t.Title == "Existing Alt");
                Assert.Equal(EntityState.Detached, _dbContext.Entry(ghost).State);
                Assert.False(_dbContext.ChangeTracker.HasChanges());
            },
            TimeSpan.FromSeconds(10)
        );

        // ChangePrimaryTitle checks OtherTitles for the old title before adding it as an
        // alternative; a leftover detached ghost must not suppress the real addition.
        tracked.ChangePrimaryTitle("New Title", true);

        Assert.Equal("New Title", tracked.PrimaryTitle);
        Assert.Contains(tracked.OtherTitles, t =>
            t.Title == "Old Title" && !ReferenceEquals(t, ghost)
        );
        Assert.Contains(tracked.OtherTitles, t => t.Title == "Existing Alt");
        Assert.DoesNotContain(tracked.OtherTitles, t => ReferenceEquals(t, ghost));
    }

    private static Task InvokePrivateTask(object target, string methodName, params object[] args)
    {
        MethodInfo method = target
            .GetType()
            .GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)(
            method.Invoke(target, args)
            ?? throw new InvalidOperationException($"Method {methodName} returned null")
        );
    }

    private static async Task<(Task Holder, TaskCompletionSource<bool> Release)> HoldGateAsync(
        CircuitDbContextGate gate,
        CancellationToken ct
    )
    {
        var gateHeld = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseGate = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task holder = Task.Run(
            async () =>
            {
                await gate.RunAsync(async () =>
                {
                    gateHeld.TrySetResult(true);
                    await releaseGate.Task;
                });
            },
            ct
        );
        await gateHeld.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        return (holder, releaseGate);
    }

    private static object GetPrivateField(object target, string name) =>
        target
            .GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target)!;

    protected override async ValueTask DisposeAsyncCore()
    {
        // Run teardown on the thread pool: see ChapterListMergingTests for why resuming the
        // database drop on the renderer synchronization context can hang on PostgreSQL.
        await Task.Run(DisposeCoreAsync).ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        await base.DisposeAsyncCore().ConfigureAwait(false);

        if (_testDb is not null)
        {
            TestDatabaseHelper.TestDbContext testDb = _testDb;
            _testDb = null!;
            await testDb.DisposeAsync().ConfigureAwait(false);
        }
    }
}
