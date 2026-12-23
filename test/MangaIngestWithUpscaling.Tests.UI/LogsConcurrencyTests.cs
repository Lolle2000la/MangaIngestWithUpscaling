using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.Pages;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LogModel;
using MangaIngestWithUpscaling.Tests.UI.Helpers;
using Microsoft.AspNetCore.Components;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI;

/// <summary>
/// Guards the logs page against overlapping <see cref="MudTable{T}"/> server-data loads sharing one
/// <see cref="LoggingDbContext"/>. Two simultaneous loads must each get an independent context, so
/// neither the two queries inside a load nor two loads in flight can collide on EF's
/// "a second operation was started on this context instance" guard.
/// </summary>
public class LogsConcurrencyTests : BunitContext
{
    private readonly string _directory;
    private readonly BlockingQueryInterceptor _interceptor = new();
    private readonly CountingLoggingDbContextFactory _factory;
    private readonly LoggingDbContext _scopedContext;

    public LogsConcurrencyTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"logs-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        string databasePath = Path.Combine(_directory, "logs.db");

        var optionsBuilder = new DbContextOptionsBuilder<LoggingDbContext>();
        optionsBuilder.UseSqlite($"Data Source={databasePath}");
        optionsBuilder.AddInterceptors(_interceptor);
        _factory = new CountingLoggingDbContextFactory(optionsBuilder.Options);
        // Program.cs registers both the scoped context and the factory. The scoped one must stay
        // unused by the page; if ServerData resolved it, overlapping loads would collide on it.
        _scopedContext = new LoggingDbContext(optionsBuilder.Options);

        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton<IDbContextFactory<LoggingDbContext>>(_factory);
        Services.AddSingleton(_scopedContext);
        Services.AddSingleton(Substitute.For<IDialogService>());
        Services.AddSingleton(Substitute.For<ISnackbar>());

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

        SeedLogs();
    }

    private void SeedLogs()
    {
        using LoggingDbContext db = _factory.CreateDbContext();
        db.Database.ExecuteSqlRaw(
            """
            CREATE TABLE "Logs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Logs" PRIMARY KEY AUTOINCREMENT,
                "Timestamp" TEXT NOT NULL,
                "Level" TEXT NOT NULL,
                "Exception" TEXT NULL,
                "RenderedMessage" TEXT NOT NULL,
                "Properties" TEXT NULL
            );
            """
        );
        DateTime now = DateTime.UtcNow;
        db.LogEntries.AddRange(
            new Log
            {
                Timestamp = now.AddMinutes(-3),
                Level = "Information",
                RenderedMessage = "info message",
            },
            new Log
            {
                Timestamp = now.AddMinutes(-2),
                Level = "Warning",
                RenderedMessage = "warning one",
            },
            new Log
            {
                Timestamp = now.AddMinutes(-1),
                Level = "Error",
                RenderedMessage = "error one",
            }
        );
        db.SaveChanges();
    }

    private static bool IsLogsCountQuery(System.Data.Common.DbCommand command) =>
        command.CommandText.Contains("COUNT", StringComparison.OrdinalIgnoreCase)
        && command.CommandText.Contains("Logs", StringComparison.OrdinalIgnoreCase);

    private IRenderedComponent<Logs> RenderLogsPage()
    {
        RenderFragment popover = builder =>
        {
            builder.OpenComponent<MudPopoverProvider>(0);
            builder.CloseComponent();
        };
        Render(popover);
        return Render<Logs>();
    }

    [Fact]
    public async Task Logs_OverlappingServerDataLoads_UseIndependentContextsAndBothReturnFilteredLogs()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        IRenderedComponent<Logs> page = RenderLogsPage();
        page.WaitForAssertion(() =>
            Assert.Contains("warning one", page.Markup, StringComparison.Ordinal)
        );

        MudTable<Log> table = page.FindComponent<MudTable<Log>>().Instance;
        int contextsBefore = _factory.CreatedCount;
        QueryGate firstCountGate = _interceptor.Block(IsLogsCountQuery);
        var state = new TableState { Page = 0, PageSize = 10 };

        Task<TableData<Log>> first = table.ServerData!(state, ct);
        try
        {
            await firstCountGate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // The second load starts while the first is still blocked inside its Count query. With
            // a shared scoped context EF rejects the overlap with "second operation started"; each
            // load must instead run on its own short-lived context.
            Task<TableData<Log>> second = table.ServerData!(state, ct);
            TableData<Log> secondData = await second.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(2, secondData.TotalItems);
            Assert.Equal(
                new[] { "error one", "warning one" },
                secondData.Items!.Select(log => log.RenderedMessage).ToArray()
            );

            firstCountGate.Release();
            TableData<Log> firstData = await first.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(2, firstData.TotalItems);
            Assert.Equal(
                new[] { "error one", "warning one" },
                firstData.Items!.Select(log => log.RenderedMessage).ToArray()
            );
            Assert.True(
                _factory.CreatedCount >= contextsBefore + 2,
                "Each overlapping server-data load must create its own LoggingDbContext."
            );
        }
        finally
        {
            firstCountGate.Release();
            await first;
        }
    }

    [Fact]
    public async Task Logs_ServerDataCancellation_PropagatesAndDoesNotLeaveQueryBlocked()
    {
        CancellationToken ct = Xunit.TestContext.Current.CancellationToken;
        IRenderedComponent<Logs> page = RenderLogsPage();
        page.WaitForAssertion(() =>
            Assert.Contains("warning one", page.Markup, StringComparison.Ordinal)
        );

        MudTable<Log> table = page.FindComponent<MudTable<Log>>().Instance;
        QueryGate gate = _interceptor.Block(IsLogsCountQuery);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<TableData<Log>> load = table.ServerData!(
            new TableState { Page = 0, PageSize = 10 },
            cts.Token
        );
        try
        {
            await gate.Started.WaitAsync(TimeSpan.FromSeconds(10), ct);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                load.WaitAsync(TimeSpan.FromSeconds(10), ct)
            );
        }
        finally
        {
            gate.Release();
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _interceptor.ReleaseAll();
        await base.DisposeAsyncCore().ConfigureAwait(false);
        await _scopedContext.DisposeAsync().ConfigureAwait(false);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException) { }
    }

    private sealed class CountingLoggingDbContextFactory(DbContextOptions<LoggingDbContext> options)
        : IDbContextFactory<LoggingDbContext>
    {
        private int _createdCount;

        public int CreatedCount => Volatile.Read(ref _createdCount);

        public LoggingDbContext CreateDbContext()
        {
            Interlocked.Increment(ref _createdCount);
            return new LoggingDbContext(options);
        }

        public Task<LoggingDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default
        ) => Task.FromResult(CreateDbContext());
    }
}
