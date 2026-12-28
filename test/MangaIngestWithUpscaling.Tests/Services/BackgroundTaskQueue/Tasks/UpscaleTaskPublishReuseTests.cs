using System.Data.Common;
using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

public class UpscaleTaskPublishReuseTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _tempRoot = Directory
        .CreateTempSubdirectory("upscale-publish-reuse-")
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
    public async Task Publish_ValidPreflightSnapshot_DoesNotReloadProtectedOriginals()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new IndexLoadInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        (Library library, Manga manga, Chapter chapter, UpscalerProfile profile) = await SeedAsync(
            db,
            ct
        );
        OriginalArchiveIndex preflight = await LoadIndexAsync(db, library, ct);
        interceptor.Reset();
        string staging = await CreateStagingAsync(library, chapter, ct);

        await InvokePublishAsync(
            db,
            library,
            chapter,
            profile,
            preflight,
            staging,
            "old-target.cbz",
            ct
        );

        Assert.True(File.Exists(Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath)));
        Assert.True(chapter.IsUpscaled);
        Assert.Equal(0, interceptor.Count);
        Assert.NotNull(manga);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Publish_ExternalVersionAdvanceBeforePublish_ReloadsOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new IndexLoadInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        (Library library, Manga manga, Chapter chapter, UpscalerProfile profile) = await SeedAsync(
            db,
            ct
        );
        OriginalArchiveIndex preflight = await LoadIndexAsync(db, library, ct);
        LibraryArchiveMutationGate.MarkLibraryMutated([
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
        ]);
        interceptor.Reset();

        await InvokePublishAsync(
            db,
            library,
            chapter,
            profile,
            preflight,
            await CreateStagingAsync(library, chapter, ct),
            "old-target.cbz",
            ct
        );

        Assert.True(File.Exists(Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath)));
        Assert.Equal(1, interceptor.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Publish_StaleReloadDuringPublish_FailsClosedWithoutWriting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new IndexLoadInterceptor(bumpVersionOnFirstLoad: true);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        (Library library, Manga manga, Chapter chapter, UpscalerProfile profile) = await SeedAsync(
            db,
            ct
        );
        OriginalArchiveIndex preflight = await LoadIndexAsync(db, library, ct);
        LibraryArchiveMutationGate.MarkLibraryMutated([
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
        ]);
        interceptor.PendingBump = () =>
            LibraryArchiveMutationGate.MarkLibraryMutated([
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
            ]);
        interceptor.Reset();
        string staging = await CreateStagingAsync(library, chapter, ct);

        await Assert.ThrowsAsync<IOException>(() =>
            InvokePublishAsync(
                db,
                library,
                chapter,
                profile,
                preflight,
                staging,
                "old-target.cbz",
                ct
            )
        );

        Assert.False(File.Exists(Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath)));
        Assert.Equal(1, interceptor.Count);
    }

    private static async Task InvokePublishAsync(
        ApplicationDbContext db,
        Library library,
        Chapter chapter,
        UpscalerProfile profile,
        OriginalArchiveIndex protectedOriginals,
        string stagingPath,
        string oldTargetPath,
        CancellationToken ct
    )
    {
        IServiceProvider services = Substitute.For<IServiceProvider>();
        var executor = new LocalChapterUpscaleExecutor(services);
        MethodInfo method = typeof(LocalChapterUpscaleExecutor).GetMethod(
            "PublishAndReconcileUpscaledOutputAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        ) ?? throw new InvalidOperationException("publish method not found");
        var metadata = Substitute.For<IMetadataHandlingService>();
        metadata
            .GetSeriesAndTitleFromComicInfoAsync(Arg.Any<string>())
            .Returns(
                Task.FromResult(new ExtractedMetadata(chapter.Manga!.PrimaryTitle, null, null))
            );
        Task publish = (Task)(
            method.Invoke(
                executor,
                [
                    services,
                    // The publish guard reads the in-memory marker service; an empty one keeps
                    // the marker clauses inert for these reuse tests.
                    new DeletionMarkerService(),
                    db,
                    metadata,
                    new GenericFileSystem(),
                    NullLogger.Instance,
                    chapter,
                    profile,
                    library,
                    protectedOriginals,
                    oldTargetPath,
                    stagingPath,
                    new List<string>(),
                    null,
                    false,
                    ct,
                ]
            ) ?? throw new InvalidOperationException("publish returned null")
        );
        await publish;
    }

    private static Task<OriginalArchiveIndex> LoadIndexAsync(
        ApplicationDbContext db,
        Library library,
        CancellationToken ct
    ) => OriginalArchiveIndex.LoadForLibraryAsync(db, library, ct);

    private async Task<(
        Library Library,
        Manga Manga,
        Chapter Chapter,
        UpscalerProfile Profile
    )> SeedAsync(ApplicationDbContext db, CancellationToken ct)
    {
        string notRoot = Path.Combine(_tempRoot, "not");
        string upscaledRoot = Path.Combine(_tempRoot, "up");
        Directory.CreateDirectory(notRoot);
        Directory.CreateDirectory(upscaledRoot);
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = notRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        var profile = new UpscalerProfile
        {
            Name = "Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Series", "Ch1.cbz"),
            Manga = manga,
            UpscalerProfile = profile,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        db.UpscalerProfiles.Add(profile);
        await db.SaveChangesAsync(ct);
        string originalPath = Path.Combine(notRoot, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        await File.WriteAllTextAsync(originalPath, "original", ct);
        return (library, manga, chapter, profile);
    }

    private static async Task<string> CreateStagingAsync(
        Library library,
        Chapter chapter,
        CancellationToken ct
    )
    {
        string staging = Path.Combine(
            library.UpscaledLibraryPath!,
            $".stage-{Guid.NewGuid():N}.cbz"
        );
        await File.WriteAllTextAsync(staging, "upscaled-output", ct);
        return staging;
    }

    private sealed class IndexLoadInterceptor(bool bumpVersionOnFirstLoad = false)
        : DbCommandInterceptor
    {
        private int _count;
        private int _bumped;

        public int Count => Volatile.Read(ref _count);

        public void Reset()
        {
            Interlocked.Exchange(ref _count, 0);
            Interlocked.Exchange(ref _bumped, 0);
        }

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
                && text.Contains("\"RelativePath\"", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref _count);
                if (bumpVersionOnFirstLoad && Interlocked.Exchange(ref _bumped, 1) == 0)
                {
                    PendingBump?.Invoke();
                }
            }
        }

        public Action? PendingBump { get; set; }
    }
}
