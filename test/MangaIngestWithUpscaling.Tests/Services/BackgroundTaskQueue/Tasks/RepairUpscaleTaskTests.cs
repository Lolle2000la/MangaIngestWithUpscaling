using System.Data.Common;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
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
/// Regression guard for <see cref="RepairUpscaleTask"/>: when the original archive is missing,
/// <c>AnalyzePageDifferencesAsync</c> reads it as an empty archive, so every upscaled page looks like
/// an extra page. The repair then rebuilt the upscaled CBZ from nothing, and the failure handler
/// deleted it. A missing source must fail without touching the upscaled file.
/// </summary>
public class RepairUpscaleTaskTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IMangaMetadataChanger _metadataChanger;
    private readonly ITaskQueue _taskQueue;
    private readonly IndexLoadCountingInterceptor _indexLoads = new();

    public RepairUpscaleTaskTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            options.AddInterceptors(_indexLoads);
        });
        _metadataChanger = Substitute.For<IMangaMetadataChanger>();
        _taskQueue = Substitute.For<ITaskQueue>();
        services.AddSingleton(_metadataChanger);
        services.AddSingleton(_taskQueue);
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

            _indexLoads.Reset();
            await task.ProcessAsync(_provider, ct);

            // The merge reused the task's pre-flight protected-original snapshot, so the whole
            // original-archive index was loaded exactly once during the repair.
            Assert.Equal(1, _indexLoads.Count);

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

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenLibraryRootsAreEqual_RefusesWithoutMutatingFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sharedRoot = Directory.CreateTempSubdirectory("repair-equal-root-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string sourcePath = Path.Combine(sharedRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            CreateCbz(sourcePath, ("a.png", Encoding.UTF8.GetBytes("original a")));
            byte[] originalBytes = await File.ReadAllBytesAsync(sourcePath, ct);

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
                    NotUpscaledLibraryPath = sharedRoot,
                    UpscaledLibraryPath = sharedRoot,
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

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("same path or aliased", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
            await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        }
        finally
        {
            Directory.Delete(sharedRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenMetadataApplicationThrows_PreservesRepairedArchiveAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory.CreateTempSubdirectory("repair-meta-original-").FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-meta-upscaled-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("a.png", Encoding.UTF8.GetBytes("original a")));
            CreateCbz(
                upscaledPath,
                ("a.png", Encoding.UTF8.GetBytes("upscaled a")),
                ("extra.png", Encoding.UTF8.GetBytes("extra page"))
            );

            int chapterId;
            int profileId;
            int libraryId;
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
                libraryId = library.Id;
            }

            _metadataChanger
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                )
                .Returns(_ =>
                    Task.FromException(new InvalidOperationException("metadata failure"))
                );

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };
            string?[] roots = [notUpscaledRoot, upscaledRoot];
            long versionBefore = MutationGateTestSupport.Version(roots);

            await task.ProcessAsync(_provider, ct);

            // The task routed the repair through the library mutation gate/session with roots.
            Assert.True(MutationGateTestSupport.Version(roots) > versionBefore);
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(notUpscaledRoot));
            Assert.True(File.Exists(originalPath));
            Assert.True(File.Exists(upscaledPath));
            using (ZipArchive repaired = ZipFile.OpenRead(upscaledPath))
            {
                Assert.Equal(new[] { "a.png" }, repaired.Entries.Select(e => e.FullName).ToArray());
            }

            await _taskQueue
                .Received(1)
                .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == libraryId));
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenUpscaledTargetSymlinkAliasesOriginal_RefusesWithoutAnalysisOrMutations()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-alias-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-alias-upscaled-").FullName;
        string? upscaledPath = null;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("a.png", Encoding.UTF8.GetBytes("original a")));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            bool linked = true;
            try
            {
                File.CreateSymbolicLink(upscaledPath, originalPath);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                linked = false;
            }

            Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");
            Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, upscaledPath));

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

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("not verified as physically distinct", exception.Message);
            Assert.Contains(originalPath, exception.Message);
            Assert.Contains(upscaledPath, exception.Message);
            Assert.True(File.Exists(originalPath));
            Assert.True(File.Exists(upscaledPath));
            Assert.NotNull(new FileInfo(upscaledPath).LinkTarget);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
            await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        }
        finally
        {
            if (upscaledPath is not null && File.Exists(upscaledPath))
            {
                File.Delete(upscaledPath);
            }

            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenUpscaledRootIsUnavailable_RefusesWithoutMutatingFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-unavailable-original-")
            .FullName;
        string missingUpscaledRoot = Path.Combine(
            Path.GetTempPath(),
            "repair-missing-upscaled-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            CreateCbz(originalPath, ("a.png", Encoding.UTF8.GetBytes("original a")));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);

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
                    UpscaledLibraryPath = missingUpscaledRoot,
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

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("unavailable", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
            await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            if (Directory.Exists(missingUpscaledRoot))
            {
                Directory.Delete(missingUpscaledRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WhenUpscaledTargetIsCrossChapterOriginalSymlink_RefusesWithoutRepairOrMetadata()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-cross-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-cross-upscaled-").FullName;
        string? upscaledPath = null;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            const string otherRelative = "Series/Other.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string otherOriginalPath = Path.Combine(notUpscaledRoot, otherRelative);
            upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("a.png", Encoding.UTF8.GetBytes("original a")));
            CreateCbz(otherOriginalPath, ("a.png", Encoding.UTF8.GetBytes("other original a")));
            byte[] otherBytes = await File.ReadAllBytesAsync(otherOriginalPath, ct);
            bool linked = true;
            try
            {
                File.CreateSymbolicLink(upscaledPath, otherOriginalPath);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                linked = false;
            }

            Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");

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
                var otherChapter = new Chapter
                {
                    Manga = manga,
                    FileName = "Other.cbz",
                    RelativePath = otherRelative,
                };
                manga.Chapters.Add(chapter);
                manga.Chapters.Add(otherChapter);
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

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("original archive protection", exception.Message);
            Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginalPath, ct));
            Assert.NotNull(new FileInfo(upscaledPath).LinkTarget);
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
            await _taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
        }
        finally
        {
            if (upscaledPath is not null && File.Exists(upscaledPath))
            {
                File.Delete(upscaledPath);
            }

            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenMutationAdvancesDuringPreflightIndexLoad_RetriesUnderHeldGateAndRepairsArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-preflight-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-preflight-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("a.png", Encoding.UTF8.GetBytes("original a")));
            CreateCbz(
                upscaledPath,
                ("a.png", Encoding.UTF8.GetBytes("upscaled a")),
                ("extra.png", Encoding.UTF8.GetBytes("extra page"))
            );
            byte[] originalFileBytes = await File.ReadAllBytesAsync(originalPath, ct);
            (int chapterId, int profileId) = await SeedRepairChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            string?[] roots = [notUpscaledRoot, upscaledRoot];
            int loadCallbacks = 0;
            int mutations = 0;
            _indexLoads.Reset();
            _indexLoads.OnIndexLoad = () =>
            {
                if (Interlocked.Increment(ref loadCallbacks) == 1)
                {
                    Interlocked.Increment(ref mutations);
                    LibraryArchiveMutationGate.MarkLibraryMutated(roots);
                }
            };
            try
            {
                long versionBefore = MutationGateTestSupport.Version(roots);
                var task = new RepairUpscaleTask
                {
                    ChapterId = chapterId,
                    UpscalerProfileId = profileId,
                };

                await task.ProcessAsync(_provider, ct);

                Assert.Equal(2, _indexLoads.Count);
                Assert.Equal(2, loadCallbacks);
                Assert.Equal(1, mutations);
                Assert.True(MutationGateTestSupport.Version(roots) > versionBefore);
                Assert.Equal(originalFileBytes, await File.ReadAllBytesAsync(originalPath, ct));
                using (ZipArchive repaired = ZipFile.OpenRead(upscaledPath))
                {
                    Assert.Equal(
                        ["a.png"],
                        repaired
                            .Entries.Select(e => e.FullName)
                            .OrderBy(n => n, StringComparer.Ordinal)
                    );
                }

                await _metadataChanger
                    .Received(1)
                    .ApplyMangaTitleToUpscaledAsync(
                        Arg.Any<Chapter>(),
                        Arg.Any<string>(),
                        Arg.Any<string>()
                    );
                Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
                Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            }
            finally
            {
                _indexLoads.OnIndexLoad = null;
            }
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenRenameCommitsDuringPreflightIndexLoad_RefreshesChapterRowsAndRepairsAtNewPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-preflight-rename-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-preflight-rename-upscaled-")
            .FullName;
        try
        {
            const string oldRelativePath = "Series/Chapter 1.cbz";
            const string newRelativePath = "Series/Chapter 1 (renamed).cbz";
            string oldOriginalPath = Path.Combine(notUpscaledRoot, oldRelativePath);
            string oldUpscaledPath = Path.Combine(upscaledRoot, oldRelativePath);
            string newOriginalPath = Path.Combine(notUpscaledRoot, newRelativePath);
            string newUpscaledPath = Path.Combine(upscaledRoot, newRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(oldOriginalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(oldUpscaledPath)!);
            CreateCbz(oldOriginalPath, ("a.png", Encoding.UTF8.GetBytes("original a")));
            CreateCbz(
                oldUpscaledPath,
                ("a.png", Encoding.UTF8.GetBytes("upscaled a")),
                ("extra.png", Encoding.UTF8.GetBytes("extra page"))
            );
            byte[] originalBytes = await File.ReadAllBytesAsync(oldOriginalPath, ct);
            (int chapterId, int profileId) = await SeedRepairChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                oldRelativePath,
                ct
            );
            string?[] roots = [notUpscaledRoot, upscaledRoot];
            int hookCalls = 0;
            _indexLoads.Reset();
            _indexLoads.BeforeIndexLoad = () =>
            {
                if (Interlocked.Increment(ref hookCalls) != 1)
                {
                    return;
                }

                using LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(roots);
                batch.MarkMutationStarting();
                File.Move(oldOriginalPath, newOriginalPath);
                File.Move(oldUpscaledPath, newUpscaledPath);
                using var scope = _provider.CreateScope();
                ApplicationDbContext db =
                    scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                Chapter chapter = db.Chapters.Include(c => c.Manga).First(c => c.Id == chapterId);
                chapter.RelativePath = newRelativePath;
                chapter.FileName = Path.GetFileName(newRelativePath);
                chapter.Manga.PrimaryTitle = "Renamed Series";
                db.SaveChanges();
                batch.Dispose();
            };
            try
            {
                var task = new RepairUpscaleTask
                {
                    ChapterId = chapterId,
                    UpscalerProfileId = profileId,
                };

                await task.ProcessAsync(_provider, ct);

                Assert.Equal(2, hookCalls);
                Assert.Equal(2, _indexLoads.Count);
                Assert.False(File.Exists(oldOriginalPath));
                Assert.False(File.Exists(oldUpscaledPath));
                Assert.Equal(originalBytes, await File.ReadAllBytesAsync(newOriginalPath, ct));
                using (ZipArchive repaired = ZipFile.OpenRead(newUpscaledPath))
                {
                    Assert.Equal(
                        ["a.png"],
                        repaired
                            .Entries.Select(e => e.FullName)
                            .OrderBy(n => n, StringComparer.Ordinal)
                    );
                }

                await _metadataChanger
                    .Received(1)
                    .ApplyMangaTitleToUpscaledAsync(
                        Arg.Any<Chapter>(),
                        "Renamed Series",
                        newUpscaledPath
                    );
                Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
                Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            }
            finally
            {
                _indexLoads.BeforeIndexLoad = null;
            }
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenEveryPreflightIndexLoadAdvancesMutation_FailsClosedAfterBoundedAttempts()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-preflight-fail-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-preflight-fail-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] originalBytes = Encoding.UTF8.GetBytes("original a");
            byte[] upscaledBytes = Encoding.UTF8.GetBytes("upscaled a");
            CreateCbz(originalPath, ("a.png", originalBytes));
            CreateCbz(upscaledPath, ("a.png", upscaledBytes));
            byte[] originalFileBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledFileBytes = await File.ReadAllBytesAsync(upscaledPath, ct);
            (int chapterId, int profileId) = await SeedRepairChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            string?[] roots = [notUpscaledRoot, upscaledRoot];
            _indexLoads.Reset();
            _indexLoads.OnIndexLoad = () => LibraryArchiveMutationGate.MarkLibraryMutated(roots);
            try
            {
                var task = new RepairUpscaleTask
                {
                    ChapterId = chapterId,
                    UpscalerProfileId = profileId,
                };

                InvalidOperationException exception =
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        task.ProcessAsync(_provider, ct)
                    );

                Assert.Contains("original archive protection", exception.Message);
                Assert.Contains(LibraryMutationStamp.StaleLibraryMutationReason, exception.Message);
                Assert.Equal(OriginalArchiveProtectionPreflight.MaxLoadAttempts, _indexLoads.Count);
                Assert.Equal(originalFileBytes, await File.ReadAllBytesAsync(originalPath, ct));
                Assert.Equal(upscaledFileBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
                await _metadataChanger
                    .DidNotReceive()
                    .ApplyMangaTitleToUpscaledAsync(
                        Arg.Any<Chapter>(),
                        Arg.Any<string>(),
                        Arg.Any<string>()
                    );
                Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
                Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
            }
            finally
            {
                _indexLoads.OnIndexLoad = null;
            }
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithForcedPageStem_ReplacesTheOldOutputPageWithoutDuplicate()
    {
        // A forced stem names a page present in BOTH archives (the raw difference looks equal), so
        // the repair must still re-upscale it. Its stale upscaled file may carry an older output
        // extension (001.jpg while the engine now writes .webp); preparation removes that file from
        // the temp output before merging, so the merged archive holds the page exactly once.
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-forced-upscaled-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

            CreateCbz(
                originalPath,
                ("001.jpg", Encoding.UTF8.GetBytes("original 001")),
                ("002.jpg", Encoding.UTF8.GetBytes("original 002")),
                ("003.jpg", Encoding.UTF8.GetBytes("original 003"))
            );
            CreateCbz(
                upscaledPath,
                ("001.jpg", Encoding.UTF8.GetBytes("stale 001, old extension")),
                ("002.webp", Encoding.UTF8.GetBytes("upscaled 002")),
                ("003.webp", Encoding.UTF8.GetBytes("upscaled 003"))
            );
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);

            (int chapterId, int profileId) = await SeedRepairChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );

            // Stand-in for the engine: records the input pages and writes .webp outputs regardless
            // of the input extension, like a profile change from jpg to webp.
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
                        pages
                            .Select(n =>
                                (
                                    Path.ChangeExtension(n, ".webp"),
                                    Encoding.UTF8.GetBytes($"upscaled {n}")
                                )
                            )
                            .ToArray()
                    );
                    return Task.CompletedTask;
                });

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };
            task.ReupscalePageStems.AddRange(["001"]);

            await task.ProcessAsync(_provider, ct);

            // Only the forced page was upscaled, exactly once.
            string[] upscaledPages = Assert.Single(upscaledPageSets);
            Assert.Equal(["001.jpg"], upscaledPages);
            // The effective difference (forced stem joins the empty raw missing set) drives the
            // progress total.
            Assert.Equal(1, task.Progress.Total);

            using ZipArchive repaired = ZipFile.OpenRead(upscaledPath);
            Assert.Equal(
                ["001.webp", "002.webp", "003.webp"],
                repaired.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
            );
            // The stale old-extension entry is gone and the page exists exactly once.
            Assert.Null(repaired.GetEntry("001.jpg"));
            Assert.Equal(
                Encoding.UTF8.GetBytes("upscaled 001.jpg"),
                await ReadEntryBytesAsync(repaired, "001.webp", ct)
            );
            // Untouched pages kept their existing upscaled bytes; the source was not modified.
            Assert.Equal(
                Encoding.UTF8.GetBytes("upscaled 002"),
                await ReadEntryBytesAsync(repaired, "002.webp", ct)
            );
            Assert.Equal(
                Encoding.UTF8.GetBytes("upscaled 003"),
                await ReadEntryBytesAsync(repaired, "003.webp", ct)
            );
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithForcedStemAbsentFromSource_IgnoresItAndLeavesArchivesUntouched()
    {
        // A forced stem the source archive does not hold must never be upscaled from nothing: the
        // raw difference stays equal, the task completes without upscaling and neither archive is
        // rewritten.
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-absent-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-absent-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

            CreateCbz(
                originalPath,
                ("001.jpg", Encoding.UTF8.GetBytes("original 001")),
                ("002.jpg", Encoding.UTF8.GetBytes("original 002"))
            );
            CreateCbz(
                upscaledPath,
                ("001.webp", Encoding.UTF8.GetBytes("upscaled 001")),
                ("002.webp", Encoding.UTF8.GetBytes("upscaled 002"))
            );
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            (int chapterId, int profileId) = await SeedRepairChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };
            task.ReupscalePageStems.AddRange(["999"]);

            await task.ProcessAsync(_provider, ct);

            await _provider
                .GetRequiredService<IUpscaler>()
                .DidNotReceive()
                .Upscale(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<UpscalerProfile>(),
                    Arg.Any<CancellationToken>()
                );
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithForcedStemPlusMissingAndExtraPages_RepairsTheUnionAndDropsExtra()
    {
        // The union case: "001" is genuinely missing, "002" exists in both archives but is forced,
        // "999" exists only in the upscaled archive. The effective difference upscales 001 and 002
        // (each exactly once), removes 999, and leaves 003 untouched.
        CancellationToken ct = TestContext.Current.CancellationToken;

        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-union-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-union-upscaled-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

            CreateCbz(
                originalPath,
                ("001.jpg", Encoding.UTF8.GetBytes("original 001")),
                ("002.jpg", Encoding.UTF8.GetBytes("original 002")),
                ("003.jpg", Encoding.UTF8.GetBytes("original 003"))
            );
            CreateCbz(
                upscaledPath,
                ("002.webp", Encoding.UTF8.GetBytes("old upscaled 002")),
                ("003.webp", Encoding.UTF8.GetBytes("upscaled 003")),
                ("999.webp", Encoding.UTF8.GetBytes("extra page"))
            );

            (int chapterId, int profileId) = await SeedRepairChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );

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
                        pages
                            .Select(n =>
                                (
                                    Path.ChangeExtension(n, ".webp"),
                                    Encoding.UTF8.GetBytes($"upscaled {n}")
                                )
                            )
                            .ToArray()
                    );
                    return Task.CompletedTask;
                });

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
            };
            task.ReupscalePageStems.AddRange(["002"]);

            await task.ProcessAsync(_provider, ct);

            // Missing (001) and forced (002) were upscaled together, each exactly once.
            string[] upscaledPages = Assert.Single(upscaledPageSets);
            Assert.Equal(["001.jpg", "002.jpg"], upscaledPages);
            Assert.Equal(2, task.Progress.Total);

            using ZipArchive repaired = ZipFile.OpenRead(upscaledPath);
            Assert.Equal(
                ["001.webp", "002.webp", "003.webp"],
                repaired.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
            );
            // The extra page is gone; the re-upscaled forced page replaced the old one exactly once.
            Assert.Null(repaired.GetEntry("999.webp"));
            Assert.Equal(
                Encoding.UTF8.GetBytes("upscaled 002.jpg"),
                await ReadEntryBytesAsync(repaired, "002.webp", ct)
            );
            // The untouched page kept its existing upscaled bytes.
            Assert.Equal(
                Encoding.UTF8.GetBytes("upscaled 003"),
                await ReadEntryBytesAsync(repaired, "003.webp", ct)
            );
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    private static async Task<byte[]> ReadEntryBytesAsync(
        ZipArchive archive,
        string name,
        CancellationToken ct
    )
    {
        ZipArchiveEntry entry = archive.GetEntry(name)!;
        await using Stream stream = entry.Open();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        return memory.ToArray();
    }

    private async Task<(int ChapterId, int ProfileId)> SeedRepairChapterAsync(
        string notUpscaledRoot,
        string upscaledRoot,
        string relativePath,
        CancellationToken cancellationToken
    )
    {
        await using var setup = _provider.CreateAsyncScope();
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
            FileName = Path.GetFileName(relativePath),
            RelativePath = relativePath,
            UpscalerProfile = profile,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        db.UpscalerProfiles.Add(profile);
        await db.SaveChangesAsync(cancellationToken);
        return (chapter.Id, profile.Id);
    }

    /// <summary>
    ///     Counts the SQL query <see cref="OriginalArchiveIndex.LoadForLibraryAsync" /> issues for the
    ///     chapter rows, so a repair test can prove the merge reused its pre-flight snapshot.
    /// </summary>
    private sealed class IndexLoadCountingInterceptor : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Action? OnIndexLoad { get; set; }
        public Action? BeforeIndexLoad { get; set; }

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            if (IsChapterIndexProjection(command.CommandText))
            {
                BeforeIndexLoad?.Invoke();
            }

            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (IsChapterIndexProjection(command.CommandText))
            {
                BeforeIndexLoad?.Invoke();
            }

            return ValueTask.FromResult(result);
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
            if (IsChapterIndexProjection(command.CommandText))
            {
                Interlocked.Increment(ref _count);
                OnIndexLoad?.Invoke();
            }
        }

        /// <summary>
        ///     Matches the chapter-index projection query regardless of provider quoting or
        ///     whitespace: SQLite quotes every identifier, PostgreSQL only quotes those that need it.
        ///     The exact four-column projection distinguishes it from full chapter entity queries.
        /// </summary>
        private static bool IsChapterIndexProjection(string commandText)
        {
            var builder = new StringBuilder(commandText.Length);
            bool pendingSpace = false;
            foreach (char character in commandText)
            {
                if (char.IsWhiteSpace(character))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }

                if (character is '"' or '`' or '[' or ']')
                {
                    continue;
                }

                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }

                builder.Append(char.ToLowerInvariant(character));
            }

            string normalized = builder.ToString();
            return ChapterIndexProjectionPattern.IsMatch(normalized)
                && normalized.Contains("join mangaseries", StringComparison.Ordinal)
                && normalized.Contains("libraryid", StringComparison.Ordinal);
        }

        private static readonly Regex ChapterIndexProjectionPattern = new(
            @"^select (?:[a-z_][a-z0-9_]*\.)?id, (?:[a-z_][a-z0-9_]*\.)?mangaid, (?:[a-z_][a-z0-9_]*\.)?relativepath, (?:[a-z_][a-z0-9_]*\.)?filename from (?:[a-z_][a-z0-9_]*\.)?chapters ",
            RegexOptions.CultureInvariant
        );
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
