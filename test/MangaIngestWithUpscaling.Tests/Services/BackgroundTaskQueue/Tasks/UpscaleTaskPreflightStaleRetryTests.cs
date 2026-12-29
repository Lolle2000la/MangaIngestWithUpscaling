using System.Data.Common;
using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
///     Regression tests for the stale original-archive preflight race where concurrent library
///     mutations advance the mutation generation across all 3 optimistic attempts.
///     <see cref="LocalChapterUpscaleExecutor" /> must recover under a brief shared read lease
///     instead of aborting with <see cref="InvalidOperationException" /> ("must not be overwritten").
/// </summary>
public sealed class UpscaleTaskPreflightStaleRetryTests : IAsyncDisposable
{
    private readonly TestDatabase _database = TestDatabaseFactory.Create();
    private readonly string _root = Directory
        .CreateTempSubdirectory("upscale-preflight-stale-")
        .FullName;
    private readonly MutatingIndexInterceptor _interceptor = new();
    private readonly ServiceProvider _provider;
    private readonly IUpscaler _upscaler;

    public UpscaleTaskPreflightStaleRetryTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            options.AddInterceptors(_interceptor);
        });
        services.AddSingleton<IFileSystem>(new GenericFileSystem());
        var realMetadata = new MetadataHandlingService(
            Substitute.For<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        );
        services.AddSingleton<IMetadataHandlingService>(realMetadata);
        services.AddSingleton<IPreprocessedInputCache>(new PreprocessedInputCache());
        _upscaler = Substitute.For<IUpscaler>();
        services.AddSingleton(_upscaler);
        services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        services.AddSingleton(Substitute.For<ITaskQueue>());
        services.AddSingleton(Substitute.For<IStringLocalizer<UpscaleTask>>());
        services.AddSingleton<DeletionMarkerService>();
        services.AddSingleton<IDeletionMarkerQuery>(sp =>
            sp.GetRequiredService<DeletionMarkerService>()
        );
        _provider = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessAsync_WhenThreeOptimisticPreflightsAreStale_RecoversUnderReadLease()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaled = Path.Combine(_root, "not-upscaled");
        string upscaled = Path.Combine(_root, "upscaled");
        string relPath = Path.Combine("Series A", "Chapter 1.cbz");
        Directory.CreateDirectory(Path.Combine(notUpscaled, "Series A"));
        Directory.CreateDirectory(Path.Combine(upscaled, "Series A"));

        string sourcePath = Path.Combine(notUpscaled, relPath);
        CreateMinimalCbz(sourcePath);

        _upscaler
            .Upscale(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<UpscalerProfile>(),
                Arg.Any<IProgress<UpscaleProgress>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string output = ci.ArgAt<string>(1);
                File.Copy(sourcePath, output, overwrite: true);
                return Task.CompletedTask;
            });

        int chapterId;
        int profileId;
        await using (ApplicationDbContext ctx = await _database.CreateContextAsync(ct))
        {
            var profile = new UpscalerProfile
            {
                Name = "Test",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Webp,
                Quality = 80,
            };
            var library = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = notUpscaled,
                UpscaledLibraryPath = upscaled,
                UpscalerProfile = profile,
            };
            var manga = new Manga { PrimaryTitle = "Series A", Library = library };
            var chapter = new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = relPath,
                Manga = manga,
            };
            ctx.AddRange(profile, library, manga, chapter);
            await ctx.SaveChangesAsync(ct);
            chapterId = chapter.Id;
            profileId = profile.Id;
        }

        // Simulate 3 consecutive library-wide mutations landing right after each optimistic index load.
        // The 4th load runs under a shared read lease (so MarkLibraryMutated is not triggered again)
        // and must succeed without throwing InvalidOperationException.
        string?[] roots = [notUpscaled, upscaled];
        _interceptor.MutationsRemaining = 3;
        _interceptor.OnIndexLoaded = () => LibraryArchiveMutationGate.MarkLibraryMutated(roots);

        var task = new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        await task.ProcessAsync(_provider, ct);

        Assert.True(_interceptor.IndexLoads >= 4);
        Assert.True(File.Exists(Path.Combine(upscaled, relPath)));
    }

    private static void CreateMinimalCbz(string path)
    {
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        ZipArchiveEntry entry = zip.CreateEntry("001.png");
        using Stream s = entry.Open();
        s.Write([137, 80, 78, 71, 13, 10, 26, 10]);
    }

    private sealed class MutatingIndexInterceptor : DbCommandInterceptor
    {
        public int MutationsRemaining;
        public int IndexLoads;
        public Action? OnIndexLoaded { get; set; }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            RecordIfIndexLoad(command.CommandText);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            RecordIfIndexLoad(command.CommandText);
            return ValueTask.FromResult(result);
        }

        private void RecordIfIndexLoad(string sql)
        {
            if (
                sql.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("RelativePath", StringComparison.OrdinalIgnoreCase)
                && !sql.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
            )
            {
                Interlocked.Increment(ref IndexLoads);
                if (Interlocked.Decrement(ref MutationsRemaining) >= 0)
                {
                    OnIndexLoaded?.Invoke();
                }
            }
        }
    }
}
