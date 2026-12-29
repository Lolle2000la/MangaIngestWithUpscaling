using System.IO.Compression;
using System.Security.Cryptography;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Library mutation-gate regression tests for <see cref="ApplyImageFiltersTask"/>: each destructive
/// filter rewrite must hold the library mutation gate with a validated fresh versioned original
/// archive index, serialize with other writers, publish its version on success or partial failure,
/// and leave the archive and version untouched on refusal or no-op.
/// </summary>
public class ApplyImageFiltersTaskMutationGateTests : IAsyncDisposable
{
    private static readonly byte[] BlockedBytes = [0x01, 0x02, 0x03, 0x04];
    private readonly TestDatabase _database;
    private readonly string _tempRoot;

    public ApplyImageFiltersTaskMutationGateTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("apply-filters-mutation-").FullName;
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
    public async Task ProcessAsync_SerializesWithLibraryGateHolderAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync(
            "serialize",
            chapterCount: 1,
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string?[] roots = [root];
        long before = MutationGateTestSupport.Version(root);
        ChapterArchive archive = fixture.Archives.Single();
        byte[] originalBefore = File.ReadAllBytes(archive.OriginalPath);
        await using ServiceProvider provider = BuildProvider();

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task process;
        try
        {
            process = Task.Run(() => CreateTask(fixture.Library).ProcessAsync(provider, ct), ct);
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(root, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(process.IsCompleted);
            Assert.Equal(originalBefore, File.ReadAllBytes(archive.OriginalPath));
            Assert.Equal(before, MutationGateTestSupport.Version(root));
        }
        finally
        {
            holder.Dispose();
        }

        await process.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal([archive.KeepOriginalEntry], ReadEntryNames(archive.OriginalPath));
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(root);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenFreshSnapshotStale_RefusesRewriteWithoutPublishingVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync("stale", chapterCount: 1, upscaled: false);
        string root = fixture.Library.NotUpscaledLibraryPath;
        string?[] roots = [root];
        long before = MutationGateTestSupport.Version(root);
        ChapterArchive archive = fixture.Archives.Single();
        byte[] originalBefore = File.ReadAllBytes(archive.OriginalPath);
        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains(
                    "MangaAlternativeTitles",
                    StringComparison.OrdinalIgnoreCase
                )
        )
        {
            Enabled = true,
        };
        await using ServiceProvider provider = BuildProvider(interceptor: interceptor);

        await CreateTask(fixture.Library)
            .ProcessAsync(provider, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(interceptor.TriggerCount >= 1);
        // Only the interceptor's epoch bump; the refused rewrite must not publish another version.
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.Equal(originalBefore, File.ReadAllBytes(archive.OriginalPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(root);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_LoadsFreshIndexUnderHeldLibraryGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync(
            "loader-gate",
            chapterCount: 1,
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);
        int referencesDuringLoad = -1;
        long versionDuringLoad = -1;
        var interceptor = new ObservedCommandInterceptor(
            command =>
                command.CommandText.Contains(
                    "MangaAlternativeTitles",
                    StringComparison.OrdinalIgnoreCase
                ),
            () =>
            {
                referencesDuringLoad = LibraryArchiveMutationGate.ReferencesFor(root);
                versionDuringLoad = MutationGateTestSupport.Version(root);
            }
        );
        await using ServiceProvider provider = BuildProvider(observed: interceptor);

        await CreateTask(fixture.Library)
            .ProcessAsync(provider, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        ChapterArchive archive = fixture.Archives.Single();
        Assert.True(referencesDuringLoad >= 1);
        Assert.Equal(before, versionDuringLoad);
        Assert.Equal([archive.KeepOriginalEntry], ReadEntryNames(archive.OriginalPath));
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_OnMultipleArchives_DoesNotDeadlockAndVersionsEach()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync(
            "parallel",
            chapterCount: 3,
            upscaled: true
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string upscaledRoot = fixture.Library.UpscaledLibraryPath!;
        long before = MutationGateTestSupport.Version(root);
        long beforeUpscaled = MutationGateTestSupport.Version(upscaledRoot);
        await using ServiceProvider provider = BuildProvider();

        await CreateTask(fixture.Library)
            .ProcessAsync(provider, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        foreach (ChapterArchive archive in fixture.Archives)
        {
            Assert.Equal([archive.KeepOriginalEntry], ReadEntryNames(archive.OriginalPath));
            Assert.Equal([archive.KeepUpscaledEntry!], ReadEntryNames(archive.UpscaledPath!));
        }

        // One session per chapter, serialized on the shared library gate and published once each.
        Assert.Equal(before + fixture.Archives.Count, MutationGateTestSupport.Version(root));
        Assert.Equal(
            beforeUpscaled + fixture.Archives.Count,
            MutationGateTestSupport.Version(upscaledRoot)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        AssertNoTempSiblings(root);
        AssertNoTempSiblings(upscaledRoot);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WithMultipleChapters_LoadsLibraryIndexOnceAndVersionsEachChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync(
            "workspace-load-count",
            chapterCount: 4,
            upscaled: true
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string upscaledRoot = fixture.Library.UpscaledLibraryPath!;
        long before = MutationGateTestSupport.Version(root);
        long beforeUpscaled = MutationGateTestSupport.Version(upscaledRoot);
        var loadCounter = new IndexLoadCountingInterceptor();
        await using ServiceProvider provider = BuildProvider(commandInterceptor: loadCounter);

        await CreateTask(fixture.Library)
            .ProcessAsync(provider, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        foreach (ChapterArchive archive in fixture.Archives)
        {
            Assert.Equal([archive.KeepOriginalEntry], ReadEntryNames(archive.OriginalPath));
            Assert.Equal([archive.KeepUpscaledEntry!], ReadEntryNames(archive.UpscaledPath!));
        }

        // One full library index load for the whole batch, independent of the chapter count:
        // every chapter reuses the settled operation workspace snapshot. The per-chapter code
        // loaded the whole library index once per chapter (4 loads here).
        Assert.Equal(1, loadCounter.Count);
        // Per-chapter publication semantics are preserved: each chapter owns a batch that marks
        // and publishes exactly one mutation version for both configured roots.
        Assert.Equal(before + fixture.Archives.Count, MutationGateTestSupport.Version(root));
        Assert.Equal(
            beforeUpscaled + fixture.Archives.Count,
            MutationGateTestSupport.Version(upscaledRoot)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        AssertNoTempSiblings(root);
        AssertNoTempSiblings(upscaledRoot);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenPublishFailsAfterMark_PublishesVersionAndPreservesArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync(
            "partial-failure",
            chapterCount: 1,
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);
        ChapterArchive archive = fixture.Archives.Single();
        byte[] originalBefore = File.ReadAllBytes(archive.OriginalPath);
        await using ServiceProvider provider = BuildProvider(
            fileSystem: new FailingMoveFileSystem()
        );

        await CreateTask(fixture.Library)
            .ProcessAsync(provider, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(originalBefore, File.ReadAllBytes(archive.OriginalPath));
        // The mutation was marked before the first write; a failed publish still advances the epoch.
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(root);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_AggregatesOccurrenceCountsAndLastMatchedAt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync(
            "occurrence-aggregation",
            chapterCount: 3,
            upscaled: true
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string upscaledRoot = fixture.Library.UpscaledLibraryPath!;
        long before = MutationGateTestSupport.Version(root);
        long beforeUpscaled = MutationGateTestSupport.Version(upscaledRoot);
        DateTime startedAt = DateTime.UtcNow;
        await using ServiceProvider provider = BuildProvider();

        await CreateTask(fixture.Library)
            .ProcessAsync(provider, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);
        DateTime finishedAt = DateTime.UtcNow;

        foreach (ChapterArchive archive in fixture.Archives)
        {
            Assert.Equal([archive.KeepOriginalEntry], ReadEntryNames(archive.OriginalPath));
            Assert.Equal([archive.KeepUpscaledEntry!], ReadEntryNames(archive.UpscaledPath!));
        }

        await using ApplicationDbContext verify = _database.CreateContext();
        FilteredImage filter = await verify.FilteredImages.SingleAsync(
            image => image.LibraryId == fixture.Library.Id,
            ct
        );
        Assert.Equal(fixture.Archives.Count, filter.OccurrenceCount);
        Assert.NotNull(filter.LastMatchedAt);
        Assert.InRange(
            filter.LastMatchedAt!.Value,
            startedAt.AddSeconds(-1),
            finishedAt.AddSeconds(1)
        );
        Assert.Equal(before + fixture.Archives.Count, MutationGateTestSupport.Version(root));
        Assert.Equal(
            beforeUpscaled + fixture.Archives.Count,
            MutationGateTestSupport.Version(upscaledRoot)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_WhenNoImageMatches_DoesNotTakeGateOrBumpVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LibraryFixture fixture = await SeedLibraryAsync(
            "no-op",
            chapterCount: 1,
            upscaled: false,
            matchBlockedBytes: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);
        ChapterArchive archive = fixture.Archives.Single();
        byte[] originalBefore = File.ReadAllBytes(archive.OriginalPath);
        await using ServiceProvider provider = BuildProvider();

        await CreateTask(fixture.Library)
            .ProcessAsync(provider, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.Equal(originalBefore, File.ReadAllBytes(archive.OriginalPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(root);
    }

    private static ApplyImageFiltersTask CreateTask(Library library) =>
        new() { LibraryId = library.Id, LibraryName = library.Name };

    private ServiceProvider BuildProvider(
        MutationGateTestSupport.LibraryVersionBumpInterceptor? interceptor = null,
        ObservedCommandInterceptor? observed = null,
        IFileSystem? fileSystem = null,
        Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor? commandInterceptor = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            _database.Configure(options);
            if (interceptor is not null)
            {
                options.AddInterceptors(interceptor);
            }

            if (observed is not null)
            {
                options.AddInterceptors(observed);
            }

            if (commandInterceptor is not null)
            {
                options.AddInterceptors(commandInterceptor);
            }
        });
        services.AddSingleton<IFileSystem>(fileSystem ?? new GenericFileSystem());
        services.AddSingleton<IImageFilterService>(sp => new ImageFilterService(
            sp.GetRequiredService<ILogger<ImageFilterService>>(),
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            sp.GetRequiredService<IFileSystem>()
        ));
        return services.BuildServiceProvider();
    }

    private async Task<LibraryFixture> SeedLibraryAsync(
        string name,
        int chapterCount,
        bool upscaled,
        bool matchBlockedBytes = true
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string libraryRoot = Path.Combine(_tempRoot, name, "original");
        string? upscaledRoot = upscaled ? Path.Combine(_tempRoot, name, "upscaled") : null;
        Directory.CreateDirectory(libraryRoot);
        if (upscaledRoot is not null)
        {
            Directory.CreateDirectory(upscaledRoot);
        }

        await using ApplicationDbContext db = _database.CreateContext();
        string filterHash = Convert.ToHexString(MD5.HashData(BlockedBytes)).ToLowerInvariant();
        var library = new Library
        {
            Name = name,
            NotUpscaledLibraryPath = libraryRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        library.FilteredImages.Add(
            new FilteredImage
            {
                Library = library,
                OriginalFileName = "blocked.jpg",
                ContentHash = filterHash,
            }
        );
        var manga = new Manga
        {
            PrimaryTitle = $"{name} Series",
            Library = library,
            LibraryId = library.Id,
        };
        library.MangaSeries.Add(manga);
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);

        var chapters = new List<Chapter>();
        for (int i = 1; i <= chapterCount; i++)
        {
            var chapter = new Chapter
            {
                FileName = $"Chapter {i}.cbz",
                RelativePath = Path.Combine("Series", $"Chapter {i}.cbz"),
                Manga = manga,
                MangaId = manga.Id,
                IsUpscaled = upscaled,
            };
            db.Chapters.Add(chapter);
            chapters.Add(chapter);
        }

        await db.SaveChangesAsync(ct);

        FilteredImage seededFilter = library.FilteredImages.First();
        foreach (Chapter chapter in chapters)
        {
            db.ChapterPages.Add(
                new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                    EntryName = "blocked.jpg",
                    ContentHash = matchBlockedBytes
                        ? seededFilter.ContentHash ?? "blocked-hash"
                        : "non-matching-hash",
                    PerceptualHash = matchBlockedBytes
                        ? seededFilter.PerceptualHash ?? 0xCAFEUL
                        : 0x1234UL,
                }
            );
        }

        await db.SaveChangesAsync(ct);

        var archives = new List<ChapterArchive>();
        for (int i = 0; i < chapters.Count; i++)
        {
            Chapter chapter = chapters[i];
            string keepOriginalEntry = $"page{i + 1}.jpg";
            string originalPath = Path.Combine(libraryRoot, chapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            byte[] pageBytes = CreateValidImageBytes(i + 1);
            byte[] blockedToWrite = matchBlockedBytes
                ? BlockedBytes
                : CreateValidImageBytes(i + 50);
            CreateCbz(
                originalPath,
                ("blocked.jpg", blockedToWrite),
                (keepOriginalEntry, pageBytes)
            );

            string? upscaledPath = null;
            string? keepUpscaledEntry = null;
            if (upscaledRoot is not null)
            {
                upscaledPath = Path.Combine(upscaledRoot, chapter.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
                keepUpscaledEntry = $"page{i + 1}.png";
                CreateCbz(upscaledPath, ("blocked.png", pageBytes), (keepUpscaledEntry, pageBytes));
            }

            archives.Add(
                new ChapterArchive(
                    chapter.Id,
                    originalPath,
                    upscaledPath,
                    keepOriginalEntry,
                    keepUpscaledEntry
                )
            );
        }

        return new LibraryFixture(library, archives);
    }

    private static byte[] CreateValidImageBytes(int variant)
    {
        using Image image = Image.Black(8, 8) + (100 + variant * 10);
        return image.JpegsaveBuffer();
    }

    private static void CreateCbz(string path, params (string Name, byte[] Data)[] entries)
    {
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }
    }

    private static string[] ReadEntryNames(string cbzPath)
    {
        using ZipArchive archive = ZipFile.OpenRead(cbzPath);
        return archive
            .Entries.Select(e => e.FullName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static void AssertNoTempSiblings(string directory)
    {
        string[] strays = Directory
            .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".tmp", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(strays);
    }

    private sealed record ChapterArchive(
        int ChapterId,
        string OriginalPath,
        string? UpscaledPath,
        string KeepOriginalEntry,
        string? KeepUpscaledEntry
    );

    private sealed record LibraryFixture(Library Library, IReadOnlyList<ChapterArchive> Archives);

    private sealed class FailingMoveFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public void Move(string sourceFileName, string destFileName) =>
            throw new IOException($"simulated publish failure for {destFileName}");

        public void Move(string sourceFileName, string destFileName, bool overwrite) =>
            throw new IOException($"simulated publish failure for {destFileName}");

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }

    /// <summary>
    ///     Counts full library original-archive index loads. The loader is the only SELECT in this
    ///     flow that reads the library's manga alternative titles (part of the title-graph load).
    /// </summary>
    private sealed class IndexLoadCountingInterceptor
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIndexLoad(command);
            return ValueTask.FromResult(result);
        }

        public override System.Data.Common.DbDataReader ReaderExecuted(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result
        )
        {
            CountIndexLoad(command);
            return result;
        }

        private void CountIndexLoad(System.Data.Common.DbCommand command)
        {
            string text = command.CommandText;
            if (
                text.AsSpan().TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains(
                    "FROM \"MangaAlternativeTitles\"",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                Interlocked.Increment(ref _count);
            }
        }
    }

    private sealed class ObservedCommandInterceptor
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private readonly Func<System.Data.Common.DbCommand, bool> _predicate;
        private readonly Action _onMatch;

        public ObservedCommandInterceptor(
            Func<System.Data.Common.DbCommand, bool> predicate,
            Action onMatch
        )
        {
            _predicate = predicate;
            _onMatch = onMatch;
        }

        public override ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            if (_predicate(command))
            {
                _onMatch();
            }

            return ValueTask.FromResult(result);
        }

        public override System.Data.Common.DbDataReader ReaderExecuted(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result
        )
        {
            if (_predicate(command))
            {
                _onMatch();
            }

            return result;
        }
    }
}
