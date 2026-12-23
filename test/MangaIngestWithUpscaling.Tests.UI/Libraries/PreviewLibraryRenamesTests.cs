using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.Libraries;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using ReactiveUI.Builder;

namespace MangaIngestWithUpscaling.Tests.UI.Libraries;

public class PreviewLibraryRenamesTests : BunitContext
{
    static PreviewLibraryRenamesTests()
    {
        RxAppBuilder.CreateReactiveUIBuilder().WithBlazor().BuildApp();
    }

    private TestDatabaseHelper.TestDbContext _testDb = null!;
    private ApplicationDbContext _dbContext = null!;
    private ISnackbar _snackbar = null!;
    private IMetadataHandlingService _metadataHandler = null!;
    private IChapterInIngestRecognitionService _chapterRecognition = null!;
    private RecordingLogger<PreviewLibraryRenames> _logger = null!;

    public PreviewLibraryRenamesTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;
        _snackbar = Substitute.For<ISnackbar>();
        _metadataHandler = Substitute.For<IMetadataHandlingService>();
        _chapterRecognition = Substitute.For<IChapterInIngestRecognitionService>();
        _logger = new RecordingLogger<PreviewLibraryRenames>();
        RegisterServices();
    }

    private void RegisterServices()
    {
        Services.AddMudServices();
        Services.AddSingleton(typeof(IStringLocalizer<>), typeof(MockStringLocalizer<>));
        Services.AddSingleton(_dbContext);
        Services.AddSingleton(_snackbar);
        Services.AddSingleton(_metadataHandler);
        Services.AddSingleton(_chapterRecognition);
        Services.AddSingleton<ILogger<PreviewLibraryRenames>>(_logger);
        Services.AddSingleton<ILibraryRenamingService>(
            new LibraryRenamingService(Substitute.For<ILogger<LibraryRenamingService>>())
        );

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

    private static async IAsyncEnumerable<FoundChapter> FoundIngestChaptersAsync(
        string relativePath,
        ExtractedMetadata metadata
    )
    {
        await Task.CompletedTask;
        yield return new FoundChapter(
            Path.GetFileName(relativePath),
            relativePath,
            ChapterStorageType.Cbz,
            metadata
        );
    }

    private async Task<Library> SeedLibraryAsync(
        IEnumerable<LibraryRenameRule> renameRules,
        bool withIngestPath = false,
        string? ingestPath = null,
        IEnumerable<LibraryFilterRule>? filterRules = null
    )
    {
        Library library = new()
        {
            Name = "Preview Library",
            NotUpscaledLibraryPath = "/test/preview-library",
            UpscaledLibraryPath = "/test/preview-upscaled",
            IngestPaths =
                withIngestPath || ingestPath is not null
                    ?
                    [
                        new LibraryIngestPath
                        {
                            Path = ingestPath ?? Path.GetTempPath(),
                            SortOrder = 0,
                        },
                    ]
                    : [],
            FilterRules = filterRules?.ToList() ?? new List<LibraryFilterRule>(),
            RenameRules = new ObservableCollection<LibraryRenameRule>(renameRules),
        };
        foreach (LibraryFilterRule filterRule in library.FilterRules)
        {
            filterRule.Library = library;
        }
        Manga manga = new()
        {
            PrimaryTitle = "Old Series",
            Library = library,
            LibraryId = library.Id,
        };
        Chapter chapter = new()
        {
            FileName = "Old Chapter.cbz",
            RelativePath = "Old Series/Old Chapter.cbz",
            Manga = manga,
            MangaId = manga.Id,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        _dbContext.Libraries.Add(library);
        await _dbContext.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        return library;
    }

    private static LibraryRenameRule[] DefaultRenameRules(
        string seriesReplacement,
        string chapterReplacement
    ) =>
        [
            new()
            {
                Pattern = "Old Series",
                PatternType = LibraryRenamePatternType.Contains,
                TargetField = LibraryRenameTargetField.SeriesTitle,
                Replacement = seriesReplacement,
            },
            new()
            {
                Pattern = "Old Chapter",
                PatternType = LibraryRenamePatternType.Contains,
                TargetField = LibraryRenameTargetField.ChapterTitle,
                Replacement = chapterReplacement,
            },
        ];

    private static async Task ExpandAllPanelsAsync(
        IRenderedComponent<PreviewLibraryRenames> component
    )
    {
        await component.InvokeAsync(async () =>
        {
            foreach (
                IRenderedComponent<MudExpansionPanel> panel in component.FindComponents<MudExpansionPanel>()
            )
            {
                await panel.Instance.ExpandAsync();
            }
        });
    }

    private static List<string> CellTexts(IRenderedComponent<PreviewLibraryRenames> component) =>
        component.FindAll("td").Select(cell => cell.TextContent.Trim()).ToList();

    private static Task WaitForGenerationsAsync(
        IRenderedComponent<PreviewLibraryRenames> component
    ) =>
        component
            .Instance.WaitForPreviewGenerationsAsync(Xunit.TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), Xunit.TestContext.Current.CancellationToken);

    [Fact]
    public async Task PreviewLibraryRenames_RendersSeriesChapterAndFilePreviews()
    {
        // Arrange
        Library library = await SeedLibraryAsync(
            new[]
            {
                new LibraryRenameRule
                {
                    Pattern = "Old Series",
                    PatternType = LibraryRenamePatternType.Contains,
                    TargetField = LibraryRenameTargetField.SeriesTitle,
                    Replacement = "New Series",
                },
                new LibraryRenameRule
                {
                    Pattern = "Old Chapter",
                    PatternType = LibraryRenamePatternType.Contains,
                    TargetField = LibraryRenameTargetField.ChapterTitle,
                    Replacement = "New Chapter",
                },
                new LibraryRenameRule
                {
                    Pattern = "Old Chapter",
                    PatternType = LibraryRenamePatternType.Contains,
                    TargetField = LibraryRenameTargetField.FileName,
                    Replacement = "New Chapter",
                },
            }
        );
        _metadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Old Chapter", "1")));

        // Act
        IRenderedComponent<PreviewLibraryRenames> component = Render<PreviewLibraryRenames>(
            parameters => parameters.Add(p => p.Library, library)
        );
        await ExpandAllPanelsAsync(component);
        await WaitForGenerationsAsync(component);

        // Assert: original and renamed series, chapter title and file name all reach the tables.
        component.WaitForAssertion(
            () =>
            {
                List<string> texts = CellTexts(component);
                Assert.Contains(texts, text => text == "Old Series");
                Assert.Contains(texts, text => text == "New Series");
                Assert.Contains(texts, text => text == "Old Chapter");
                Assert.Contains(texts, text => text == "New Chapter");
                Assert.Contains(texts, text => text == "Old Chapter.cbz");
                Assert.Contains(texts, text => text == "New Chapter.cbz");
            },
            TimeSpan.FromSeconds(10)
        );

        await _metadataHandler
            .Received()
            .GetSeriesAndTitleFromComicInfoAsync(
                Arg.Is<string>(path => path.EndsWith("Old Chapter.cbz", StringComparison.Ordinal))
            );
        _snackbar
            .DidNotReceive()
            .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
        Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task PreviewLibraryRenames_IngestPath_RendersIngestPreviewsWithSnapshotFilterRules()
    {
        string ingestRoot = Directory.CreateTempSubdirectory("preview-rename-ingest-").FullName;
        try
        {
            Library library = await SeedLibraryAsync(
                DefaultRenameRules("Renamed Series", "Renamed Chapter"),
                ingestPath: ingestRoot,
                filterRules:
                [
                    new LibraryFilterRule
                    {
                        Pattern = "^Skip",
                        PatternType = LibraryFilterPatternType.Regex,
                        TargetField = LibraryFilterTargetField.MangaTitle,
                        Action = FilterAction.Exclude,
                        Library = null!,
                    },
                ]
            );
            string? capturedIngestPath = null;
            IReadOnlyList<LibraryFilterRule>? capturedRules = null;
            _metadataHandler
                .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
                .Returns(Task.FromResult(new ExtractedMetadata("Old Series", "Old Chapter", "1")));
            _chapterRecognition
                .FindAllChaptersAt(
                    Arg.Any<string>(),
                    Arg.Any<IReadOnlyList<LibraryFilterRule>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    capturedIngestPath = (string)call[0];
                    capturedRules = (IReadOnlyList<LibraryFilterRule>?)call[1];
                    return FoundIngestChaptersAsync(
                        "Old Series/Old Chapter.cbz",
                        new ExtractedMetadata("Old Series", "Old Chapter", "1")
                    );
                });

            IRenderedComponent<PreviewLibraryRenames> component = Render<PreviewLibraryRenames>(
                parameters => parameters.Add(p => p.Library, library)
            );
            await ExpandAllPanelsAsync(component);
            await WaitForGenerationsAsync(component);

            string expectedSourcePath = Path.Combine(ingestRoot, "Old Series/Old Chapter.cbz");
            component.WaitForAssertion(
                () =>
                {
                    Assert.Equal(ingestRoot, capturedIngestPath);
                    List<string> ingestRows = component
                        .FindAll("tr")
                        .Where(row =>
                            row.TextContent.Contains(expectedSourcePath, StringComparison.Ordinal)
                        )
                        .Select(row => row.TextContent)
                        .ToList();
                    Assert.Contains(ingestRows, row =>
                        row.Contains("Renamed Series", StringComparison.Ordinal)
                    );
                    Assert.Contains(ingestRows, row =>
                        row.Contains("Renamed Chapter", StringComparison.Ordinal)
                    );
                },
                TimeSpan.FromSeconds(10)
            );

            // The recognition service receives the ingest path and the filter-rule snapshot; the
            // snapshot rules carry no back-reference to the live tracked Library graph.
            Assert.Equal(ingestRoot, capturedIngestPath);
            LibraryFilterRule rule = Assert.Single(capturedRules!);
            Assert.Equal("^Skip", rule.Pattern);
            Assert.Equal(LibraryFilterPatternType.Regex, rule.PatternType);
            Assert.Equal(LibraryFilterTargetField.MangaTitle, rule.TargetField);
            Assert.Equal(FilterAction.Exclude, rule.Action);
            Assert.Null(rule.Library);
            _snackbar
                .DidNotReceive()
                .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            if (Directory.Exists(ingestRoot))
            {
                Directory.Delete(ingestRoot, true);
            }
        }
    }

    [Fact]
    public async Task PreviewLibraryRenames_SupersedingRefresh_KeepsOnlyLatestPreviews()
    {
        // Arrange
        Library library = await SeedLibraryAsync(
            DefaultRenameRules("First Series", "First Chapter")
        );
        var firstMetadataStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondMetadataStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        // Deliberately completes inline on the releasing thread so the superseded generation's
        // continuation (and any stale preview it tries to publish) is fully attempted before the
        // assertions run.
        var firstMetadataGate = new TaskCompletionSource<ExtractedMetadata>();
        int metadataCalls = 0;
        _metadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(_ =>
            {
                int call = Interlocked.Increment(ref metadataCalls);
                if (call == 1)
                {
                    firstMetadataStarted.TrySetResult(true);
                    return firstMetadataGate.Task;
                }

                secondMetadataStarted.TrySetResult(true);
                return Task.FromResult(new ExtractedMetadata("Old Series", "Old Chapter", "1"));
            });

        IRenderedComponent<PreviewLibraryRenames> component = Render<PreviewLibraryRenames>(
            parameters => parameters.Add(p => p.Library, library)
        );
        try
        {
            await ExpandAllPanelsAsync(component);
            await firstMetadataStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            // The first generation snapshotted the rule replacements; mutate the live rules so a
            // superseding generation must preview "Latest" instead.
            library.RenameRules[0].Replacement = "Latest Series";
            library.RenameRules[1].Replacement = "Latest Chapter";
            await component.InvokeAsync(async () =>
                await component.Instance.RefreshPreviewsAsync()
            );
            await secondMetadataStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            firstMetadataGate.TrySetResult(new ExtractedMetadata("Old Series", "Old Chapter", "1"));
            await WaitForGenerationsAsync(component);

            component.WaitForAssertion(
                () =>
                {
                    List<string> texts = CellTexts(component);
                    Assert.Contains(texts, text => text == "Latest Series");
                    Assert.Contains(texts, text => text == "Latest Chapter");
                    Assert.DoesNotContain(texts, text => text == "First Series");
                    Assert.DoesNotContain(texts, text => text == "First Chapter");
                },
                TimeSpan.FromSeconds(10)
            );

            _snackbar
                .DidNotReceive()
                .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            firstMetadataGate.TrySetResult(new ExtractedMetadata("Old Series", "Old Chapter", "1"));
            await WaitForGenerationsAsync(component);
        }
    }

    [Fact]
    public async Task PreviewLibraryRenames_DisposeWhileGenerationInFlight_ReportsNoError()
    {
        // Arrange
        Library library = await SeedLibraryAsync(DefaultRenameRules("New Series", "New Chapter"));
        var metadataStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var metadataReturned = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        // Inline completion lets the disposed component's continuation run to completion on the
        // releasing thread, so no fixed sleep is needed to observe error reporting.
        var metadataGate = new TaskCompletionSource<ExtractedMetadata>();
        _metadataHandler
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(async _ =>
            {
                metadataStarted.TrySetResult(true);
                ExtractedMetadata metadata = await metadataGate.Task;
                metadataReturned.TrySetResult(true);
                return metadata;
            });

        IRenderedComponent<PreviewLibraryRenames> component = Render<PreviewLibraryRenames>(
            parameters => parameters.Add(p => p.Library, library)
        );
        try
        {
            await metadataStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );

            component.Instance.Dispose();
            metadataGate.TrySetResult(new ExtractedMetadata("Old Series", "Old Chapter", "1"));
            await metadataReturned.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                Xunit.TestContext.Current.CancellationToken
            );
            await WaitForGenerationsAsync(component);

            _snackbar
                .DidNotReceive()
                .Add(Arg.Any<string>(), Arg.Any<Severity>(), Arg.Any<Action<SnackbarOptions>?>());
            Assert.DoesNotContain(_logger.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            metadataGate.TrySetResult(new ExtractedMetadata("Old Series", "Old Chapter", "1"));
            await WaitForGenerationsAsync(component);
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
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
            TestDatabaseHelper.TestDbContext testDb = _testDb;
            _testDb = null!;
            await testDb.DisposeAsync().ConfigureAwait(false);
        }
    }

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
