using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.MangaManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.MangaManagement;

public class MangaLibraryMoverWorkspaceReuseTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("mover-workspace-reuse-")
        .FullName;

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
    public async Task Move_WhenTargetSeriesDirectoriesMissing_ReusesPreflightTargetSnapshot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new IndexLoadCountInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        (Library source, Library target, Manga manga, Chapter chapter) = await SeedMoveAsync(
            db,
            ct,
            "TargetDirReuse"
        );

        // Leave the target series directories missing, and keep a stray file in the source
        // series directory so post-move cleanup does not acquire a source session.
        string sourceSeriesDir = Path.Combine(source.NotUpscaledLibraryPath!, manga.PrimaryTitle);
        await File.WriteAllTextAsync(Path.Combine(sourceSeriesDir, "stray.txt"), "stray", ct);
        Assert.False(
            Directory.Exists(Path.Combine(target.NotUpscaledLibraryPath!, manga.PrimaryTitle))
        );
        Assert.False(
            Directory.Exists(Path.Combine(target.UpscaledLibraryPath!, manga.PrimaryTitle))
        );

        MangaLibraryMover mover = new(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await mover.MoveMangaAsync(manga, target, ct);

        Assert.True(
            Directory.Exists(Path.Combine(target.NotUpscaledLibraryPath!, manga.PrimaryTitle))
        );
        Assert.True(
            Directory.Exists(Path.Combine(target.UpscaledLibraryPath!, manga.PrimaryTitle))
        );
        Assert.Equal(2, interceptor.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Move_WhenSourceDirectoriesBecomeEmpty_ReloadsOnceForCleanupSession()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new IndexLoadCountInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        (Library source, Library target, Manga manga, Chapter chapter) = await SeedMoveAsync(
            db,
            ct,
            "SourceCleanupReuse"
        );

        string sourceSeriesDir = Path.Combine(source.NotUpscaledLibraryPath!, manga.PrimaryTitle);
        Directory.CreateDirectory(Path.Combine(target.NotUpscaledLibraryPath!, manga.PrimaryTitle));
        Directory.CreateDirectory(Path.Combine(target.UpscaledLibraryPath!, manga.PrimaryTitle));

        MangaLibraryMover mover = new(
            Substitute.For<ILogger<MangaLibraryMover>>(),
            db,
            Substitute.For<ITaskQueue>(),
            new GenericFileSystem(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await mover.MoveMangaAsync(manga, target, ct);

        Assert.False(Directory.Exists(sourceSeriesDir));
        // Two preflight loads plus exactly one fresh reload for the post-save source cleanup.
        Assert.Equal(3, interceptor.Count);
    }

    private async Task<(
        Library Source,
        Library Target,
        Manga Manga,
        Chapter Chapter
    )> SeedMoveAsync(ApplicationDbContext db, CancellationToken ct, string name)
    {
        string sourceNot = Path.Combine(_tempRoot, name, "source-not");
        string sourceUp = Path.Combine(_tempRoot, name, "source-up");
        string targetNot = Path.Combine(_tempRoot, name, "target-not");
        string targetUp = Path.Combine(_tempRoot, name, "target-up");
        foreach (string root in new[] { sourceNot, sourceUp, targetNot, targetUp })
        {
            Directory.CreateDirectory(root);
        }

        var source = new Library
        {
            Name = $"{name} Source",
            NotUpscaledLibraryPath = sourceNot,
            UpscaledLibraryPath = sourceUp,
        };
        var target = new Library
        {
            Name = $"{name} Target",
            NotUpscaledLibraryPath = targetNot,
            UpscaledLibraryPath = targetUp,
        };
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = source };
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine("Test Manga", "chapter1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        source.MangaSeries.Add(manga);
        db.Libraries.AddRange(source, target);
        await db.SaveChangesAsync(ct);
        string sourcePath = Path.Combine(sourceNot, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, "chapter-content", ct);
        return (source, target, manga, chapter);
    }

    private sealed class IndexLoadCountInterceptor : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIndexLoad(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            CountIndexLoad(command);
            return result;
        }

        private void CountIndexLoad(DbCommand command)
        {
            string text = command.CommandText;
            if (
                text.AsSpan().TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains("FROM \"Chapters\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("JOIN \"MangaSeries\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("\"LibraryId\"", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _count);
            }
        }
    }
}
