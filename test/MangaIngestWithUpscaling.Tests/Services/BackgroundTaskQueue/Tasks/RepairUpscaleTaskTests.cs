using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Regression guard for <see cref="RepairUpscaleTask"/>: when the original archive is missing,
/// <c>AnalyzePageDifferencesAsync</c> reads it as an empty archive, so every upscaled page looks like
/// an extra page. The repair then rebuilt the upscaled CBZ from nothing, and the failure handler
/// deleted it. A missing source must fail without touching the upscaled file.
/// </summary>
public class RepairUpscaleTaskTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;

    public RepairUpscaleTaskTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton(Substitute.For<IMangaMetadataChanger>());
        services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        services.AddSingleton(Substitute.For<IUpscaler>());
        // The real analysis and merge services: these tests are about what the task does to the
        // archives, which a substituted IRepairService would only pretend to do.
        services.AddSingleton<IMetadataHandlingService>(sp => new MetadataHandlingService(
            sp.GetRequiredService<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        ));
        services.AddSingleton<IRepairService>(_ => new RepairService(new GenericFileSystem()));
        services.AddSingleton(Substitute.For<IStringLocalizer<RepairUpscaleTask>>());
        _provider = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_AfterASplit_ReupscalesOnlyThePagesTheSplitRenamed()
    {
        // The shape a split leaves behind: the original used to be {a, b} and both archives matched,
        // then splitting page "a" made the original {a_part1, a_part2, b} while the upscaled archive
        // still holds {a, b}. The repair has to upscale exactly the two new pages, drop the renamed-away
        // "a" and leave "b" alone -- re-upscaling the whole chapter is what it must not do.
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-resplit-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-resplit-upscaled-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

            byte[] bUpscaledContent = Encoding.UTF8.GetBytes("upscaled b, reused as is");
            CreateCbz(
                originalPath,
                ("a.png", Encoding.UTF8.GetBytes("original a")),
                ("b.png", Encoding.UTF8.GetBytes("original b"))
            );
            CreateCbz(
                upscaledPath,
                ("a.png", Encoding.UTF8.GetBytes("stale a")),
                ("b.png", bUpscaledContent)
            );

            // What applying the split did to the original.
            CreateCbz(
                originalPath,
                ("a_part1.png", Encoding.UTF8.GetBytes("original a part 1")),
                ("a_part2.png", Encoding.UTF8.GetBytes("original a part 2")),
                ("b.png", Encoding.UTF8.GetBytes("original b"))
            );

            int chapterId;
            int profileId;
            await using (var setup = _provider.CreateAsyncScope())
            {
                var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var profile = new UpscalerProfile
                {
                    Name = "Profile",
                    ScalingFactor = ScaleFactor.TwoX,
                    CompressionFormat = CompressionFormat.Png,
                    Quality = 90,
                };
                var library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var manga = new Manga
                {
                    PrimaryTitle = "Series",
                    Library = library,
                    UpscalerProfilePreference = profile,
                };
                var chapter = new Chapter
                {
                    Manga = manga,
                    FileName = "Chapter 1.cbz",
                    RelativePath = relativePath,
                    UpscalerProfile = profile,
                    IsUpscaled = true,
                };
                manga.Chapters.Add(chapter);
                library.MangaSeries.Add(manga);
                db.Libraries.Add(library);
                db.UpscalerProfiles.Add(profile);
                await db.SaveChangesAsync(ct);
                chapterId = chapter.Id;
                profileId = profile.Id;
            }

            // Stand-in for the engine: records which pages it was handed and writes a CBZ holding them.
            List<string[]> upscaledPageSets = [];
            _provider
                .GetRequiredService<IUpscaler>()
                .Upscale(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<UpscalerProfile>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(callInfo =>
                {
                    string inputPath = callInfo.ArgAt<string>(0);
                    string outputPath = callInfo.ArgAt<string>(1);
                    using ZipArchive input = ZipFile.OpenRead(inputPath);
                    string[] pages = input
                        .Entries.Select(e => e.FullName)
                        .OrderBy(n => n, StringComparer.Ordinal)
                        .ToArray();
                    upscaledPageSets.Add(pages);
                    CreateCbz(
                        outputPath,
                        pages.Select(n => (n, Encoding.UTF8.GetBytes($"upscaled {n}"))).ToArray()
                    );
                    return Task.CompletedTask;
                });

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };

            await task.ProcessAsync(_provider, ct);

            // Only the pages the split renamed were upscaled.
            string[] upscaledPages = Assert.Single(upscaledPageSets);
            Assert.Equal(["a_part1.png", "a_part2.png"], upscaledPages);

            using ZipArchive repaired = ZipFile.OpenRead(upscaledPath);
            Assert.Equal(
                ["a_part1.png", "a_part2.png", "b.png"],
                repaired.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
            );

            // The renamed-away page is gone and the untouched page kept its existing upscaled bytes.
            Assert.DoesNotContain(repaired.Entries, e => e.FullName == "a.png");
            ZipArchiveEntry reused = repaired.GetEntry("b.png")!;
            await using (Stream reusedStream = reused.Open())
            using (var memory = new MemoryStream())
            {
                await reusedStream.CopyToAsync(memory, ct);
                Assert.Equal(bUpscaledContent, memory.ToArray());
            }

            // The result's page set matches the (split) original's.
            using ZipArchive original = ZipFile.OpenRead(originalPath);
            Assert.Equal(
                original.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal),
                repaired.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenOriginalArchiveIsMissing_DoesNotDeleteTheUpscaledCbz()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Directory.CreateTempSubdirectory("repair-original-").FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-upscaled-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] upscaledContent = [1, 2, 3, 4, 5];
            await File.WriteAllBytesAsync(upscaledPath, upscaledContent, ct);
            // The original archive is deliberately absent.

            int chapterId;
            int profileId;
            await using (var setup = _provider.CreateAsyncScope())
            {
                var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var profile = new UpscalerProfile
                {
                    Name = "Profile",
                    ScalingFactor = ScaleFactor.TwoX,
                    CompressionFormat = CompressionFormat.Png,
                    Quality = 90,
                };
                var library = new Library
                {
                    Name = "Library",
                    NotUpscaledLibraryPath = notUpscaledRoot,
                    UpscaledLibraryPath = upscaledRoot,
                };
                var manga = new Manga
                {
                    PrimaryTitle = "Series",
                    Library = library,
                    UpscalerProfilePreference = profile,
                };
                var chapter = new Chapter
                {
                    Manga = manga,
                    FileName = "Chapter 1.cbz",
                    RelativePath = relativePath,
                    UpscalerProfile = profile,
                };
                manga.Chapters.Add(chapter);
                library.MangaSeries.Add(manga);
                db.Libraries.Add(library);
                db.UpscalerProfiles.Add(profile);
                await db.SaveChangesAsync(ct);
                chapterId = chapter.Id;
                profileId = profile.Id;
            }

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };

            await Assert.ThrowsAsync<FileNotFoundException>(() => task.ProcessAsync(_provider, ct));

            Assert.True(File.Exists(upscaledPath));
            Assert.Equal(upscaledContent, await File.ReadAllBytesAsync(upscaledPath, ct));
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    private static void CreateCbz(string path, params (string Name, byte[] Content)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(content);
        }
    }
}
