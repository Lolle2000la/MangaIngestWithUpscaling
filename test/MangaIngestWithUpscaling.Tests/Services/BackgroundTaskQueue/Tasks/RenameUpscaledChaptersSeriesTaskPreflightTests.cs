using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Pins that the rename-upscaled task evaluates its pre-flight protection against a fresh
///     versioned index loaded under the held library mutation gate rather than a stale snapshot
///     captured before a completed mutation, while still failing closed when no fresh snapshot is
///     available.
/// </summary>
public class RenameUpscaledChaptersSeriesTaskPreflightTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempRoot;
    private readonly string _notUpscaledRoot;
    private readonly string _upscaledRoot;

    public RenameUpscaledChaptersSeriesTaskPreflightTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("rename-preflight-").FullName;
        _notUpscaledRoot = Path.Combine(_tempRoot, "not-upscaled");
        _upscaledRoot = Path.Combine(_tempRoot, "upscaled");
        Directory.CreateDirectory(_notUpscaledRoot);
        Directory.CreateDirectory(_upscaledRoot);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenInitialSnapshotIsStale_PreflightReloadsFreshUnderGateAndAppliesTitle()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, string upscaledPath) = await SeedUpscaledChapterAsync(ct);
        string?[] roots = [_notUpscaledRoot, _upscaledRoot];
        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            IsIndexChapterProjectionQuery
        )
        {
            Enabled = true,
        };
        var metadataChanger = Substitute.For<IMangaMetadataChanger>();
        await using ServiceProvider provider = BuildProvider(interceptor, metadataChanger);
        var task = new RenameUpscaledChaptersSeriesTask(chapterId, upscaledPath, "New Title");

        await task.ProcessAsync(provider, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(interceptor.TriggerCount >= 1);
        await metadataChanger
            .Received(1)
            .ApplyMangaTitleToUpscaledAsync(
                Arg.Is<Chapter>(c => c.Id == chapterId),
                "New Title",
                upscaledPath,
                // The task must hand Apply the pre-flight-validated snapshot it just loaded under
                // the gate so the relocation reuses one load per library instead of reloading.
                // Pin that by freshness, not mere non-nullity: the stale pre-bump snapshot (or an
                // unversioned synthetic index) answers a non-null stale reason here, while the
                // fresh under-gate load whose captured versions still match the bumped gate
                // answers null.
                Arg.Is<OriginalArchiveIndex>(i =>
                    i.GetMutationStaleReason() == null && i.IsComplete
                )
            );
        Assert.False(
            LibraryArchiveMutationGate.IsTracked(_notUpscaledRoot),
            "the pre-flight session must release the library gate before Apply"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenFreshPreflightSnapshotCannotBeValidated_RefusesFailClosedBeforeApply()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int chapterId, string upscaledPath) = await SeedUpscaledChapterAsync(ct);
        string?[] roots = [_notUpscaledRoot, _upscaledRoot];
        var interceptor = new EveryMatchVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            IsIndexChapterProjectionQuery
        );
        var metadataChanger = Substitute.For<IMangaMetadataChanger>();
        await using ServiceProvider provider = BuildProvider(interceptor, metadataChanger);
        var task = new RenameUpscaledChaptersSeriesTask(chapterId, upscaledPath, "New Title");

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                task.ProcessAsync(provider, ct)
        );

        Assert.Contains("original archive index", exception.Message);
        Assert.True(interceptor.TriggerCount >= 2);
        await metadataChanger
            .DidNotReceive()
            .ApplyMangaTitleToUpscaledAsync(
                Arg.Any<Chapter>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<OriginalArchiveIndex>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(_notUpscaledRoot));
    }

    private async Task<(int ChapterId, string UpscaledPath)> SeedUpscaledChapterAsync(
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = _notUpscaledRoot,
            UpscaledLibraryPath = _upscaledRoot,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        const string relativePath = "Series/Chapter 1.cbz";
        var chapter = new Chapter
        {
            Manga = manga,
            FileName = "Chapter 1.cbz",
            RelativePath = relativePath,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        seed.Libraries.Add(library);
        seed.MangaSeries.Add(manga);
        await seed.SaveChangesAsync(cancellationToken);
        string upscaledPath = Path.Combine(_upscaledRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(upscaledPath, "upscaled archive", cancellationToken);
        return (chapter.Id, upscaledPath);
    }

    private ServiceProvider BuildProvider(
        IInterceptor interceptor,
        IMangaMetadataChanger metadataChanger
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            options.AddInterceptors(interceptor);
        });
        services.AddSingleton(Substitute.For<IStringLocalizer<RenameUpscaledChaptersSeriesTask>>());
        services.AddSingleton(Substitute.For<IFileSystem>());
        services.AddSingleton(metadataChanger);
        return services.BuildServiceProvider();
    }

    private static bool IsIndexChapterProjectionQuery(DbCommand command)
    {
        string text = command.CommandText;
        return text.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
            && text.Contains("RelativePath", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class EveryMatchVersionBumpInterceptor(
        Action bump,
        Func<DbCommand, bool> predicate
    ) : DbCommandInterceptor
    {
        public int TriggerCount { get; private set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            TryBump(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            TryBump(command);
            return result;
        }

        private void TryBump(DbCommand command)
        {
            if (!predicate(command))
            {
                return;
            }

            TriggerCount++;
            bump();
        }
    }
}
