using System.Data.Common;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryFiltering;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

public class IngestMutationGateTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ApplicationDbContext _dbContext;
    private readonly string _tempRoot;

    public IngestMutationGateTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _tempRoot = Directory.CreateTempSubdirectory("ingest-mutation-gate-").FullName;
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
    public async Task OriginalPlacement_SerializesWithLibraryGate_AndPublishesVersionAfterWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("serialize");
        long versionsBefore = MutationGateTestSupport.Version(regularRoot);
        string unit = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, unit);
        string targetPath = Path.Combine(regularRoot, unit);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        await CreateArchiveAsync(sourcePath, 1, ct);

        long versionDuringWrite = -1;
        int referencesDuringWrite = -1;
        Task<long>? waiter = null;
        var fileSystem = new HookedFileSystem
        {
            BeforeMove = (source, destination, _) =>
            {
                if (!PathEquals(destination, targetPath))
                {
                    return;
                }

                versionDuringWrite = MutationGateTestSupport.Version(regularRoot);
                referencesDuringWrite = LibraryArchiveMutationGate.ReferencesFor(regularRoot);
                waiter = Task.Run(async () =>
                {
                    using LibraryMutationBatch observed =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            [regularRoot],
                            CancellationToken.None
                        );
                    return MutationGateTestSupport.Version(regularRoot);
                });
                MutationGateTestSupport
                    .WaitForGateWaiterAsync(
                        regularRoot,
                        expectedReferences: 2,
                        CancellationToken.None
                    )
                    .GetAwaiter()
                    .GetResult();
            },
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            fileSystem
        );

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [regularRoot],
            ct
        );
        try
        {
            Task processTask = Task.Run(() => setup.Processor.ProcessAsync(library, ct), ct);
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(regularRoot, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(processTask.IsCompleted);
            Assert.True(File.Exists(sourcePath));
            Assert.False(File.Exists(targetPath));
            Assert.False(Directory.Exists(targetDirectory));

            holder.Dispose();
            await processTask.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            holder.Dispose();
        }

        Assert.NotNull(waiter);
        long versionObservedByWaiter = await waiter!.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.Equal(versionsBefore, versionDuringWrite);
        Assert.True(referencesDuringWrite >= 1);
        long versionsAfter = MutationGateTestSupport.Version(regularRoot);
        Assert.True(versionsAfter > versionsBefore);
        Assert.True(versionObservedByWaiter > versionsBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenFreshSnapshotIsStale_RefusesBeforeWriteAndPreservesSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "stale-original";
        string notUpscaledRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(ingestRoot);

        string root = notUpscaledRoot;
        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated([root]),
            command =>
                command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        Library? library = null;
        Manga? manga = null;
        // Ensure the schema exists, then seed with the interceptor disabled.
        await db.Database.EnsureCreatedAsync(ct);
        library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        db.Libraries.Add(library);
        manga = new Manga { PrimaryTitle = "Series", Library = library };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string unit = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, unit);
        string targetPath = Path.Combine(notUpscaledRoot, unit);
        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        await CreateArchiveAsync(sourcePath, 1, ct);
        IngestSetup setup = BuildIngestProcessor(
            db,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem()
        );

        long before = MutationGateTestSupport.Version(root);
        interceptor.Enabled = true;
        await setup.Processor.ProcessAsync(library, ct);

        Assert.True(interceptor.TriggerCount >= 1);
        Assert.True(
            File.Exists(sourcePath),
            $"before={before} after={MutationGateTestSupport.Version(root)} triggers={interceptor.TriggerCount} | "
                + string.Join(" | ", setup.Logger.Entries.Select(e => e.Message))
        );
        Assert.False(File.Exists(targetPath));
        Assert.False(Directory.Exists(targetDirectory));
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenMoveFailsAfterMarking_PublishesVersionAndPreservesSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("partial-failure");
        long versionsBefore = MutationGateTestSupport.Version(regularRoot);
        string unit = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, unit);
        string targetPath = Path.Combine(regularRoot, unit);
        await CreateArchiveAsync(sourcePath, 1, ct);

        Task<long>? waiter = null;
        var fileSystem = new HookedFileSystem();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, targetPath))
            {
                return;
            }

            waiter = Task.Run(async () =>
            {
                using LibraryMutationBatch observed =
                    await LibraryArchiveMutationGate.AcquireBatchAsync(
                        [regularRoot],
                        CancellationToken.None
                    );
                return MutationGateTestSupport.Version(regularRoot);
            });
            MutationGateTestSupport
                .WaitForGateWaiterAsync(regularRoot, expectedReferences: 2, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            throw new IOException("injected placement move failure");
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            fileSystem
        );

        await setup.Processor.ProcessAsync(library, ct);

        Assert.NotNull(waiter);
        long observed = await waiter!.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.True(MutationGateTestSupport.Version(regularRoot) > versionsBefore);
        Assert.True(observed > versionsBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Empty(await _dbContext.Chapters.ToListAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StagingPublishAndDuplicateCleanup_UseSeparateGatedBatchesAndVersionEachStep()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            _,
            string upscaledIngestRoot,
            string upscaledLibraryRoot,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("duplicate-flow");
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        long beforeRegular = MutationGateTestSupport.Version(library.NotUpscaledLibraryPath);
        long beforeUpscaled = MutationGateTestSupport.Version(library.UpscaledLibraryPath);
        long beforeIngest = MutationGateTestSupport.Version(upscaledIngestRoot);
        var events =
            new List<(string Kind, long RegularVersion, long UpscaledVersion, bool GateTracked)>();
        var fileSystem = new HookedFileSystem
        {
            CopyInsteadOfMove = (_, destination, _) =>
                Path.GetFileName(destination).Contains(".ingestupscale", StringComparison.Ordinal),
        };
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            string kind;
            if (Path.GetFileName(destination).Contains(".ingestupscale", StringComparison.Ordinal))
            {
                kind = "staging";
            }
            else if (PathEquals(destination, targetPath))
            {
                kind = "publish";
            }
            else if (
                Path.GetFileName(destination)
                    .StartsWith(TempSiblingPath.DeleteQuarantinePrefix, StringComparison.Ordinal)
            )
            {
                kind = "cleanup";
            }
            else
            {
                return;
            }

            events.Add(
                (
                    kind,
                    MutationGateTestSupport.Version(library.NotUpscaledLibraryPath),
                    MutationGateTestSupport.Version(library.UpscaledLibraryPath),
                    LibraryArchiveMutationGate.IsTracked(upscaledLibraryRoot)
                )
            );
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            fileSystem
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(3, events.Count);
        Assert.Equal(("staging", beforeRegular, beforeUpscaled, true), events[0]);
        Assert.Equal(("publish", beforeRegular + 1, beforeUpscaled + 1, true), events[1]);
        Assert.Equal(("cleanup", beforeRegular + 1, beforeUpscaled + 2, true), events[2]);
        // The final chapter-row save (IsUpscaled) commits under the library gate and publishes one
        // more version for each library root after the file-mutation batches above.
        Assert.Equal(
            beforeRegular + 3,
            MutationGateTestSupport.Version(library.NotUpscaledLibraryPath)
        );
        Assert.Equal(
            beforeUpscaled + 4,
            MutationGateTestSupport.Version(library.UpscaledLibraryPath)
        );
        // The duplicate cleanup session covers the owning ingest root as well as the library
        // roots, so its verified source deletion publishes that root's version too.
        Assert.Equal(beforeIngest + 1, MutationGateTestSupport.Version(upscaledIngestRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledIngestRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledLibraryRoot));
        Assert.False(File.Exists(upscaledSourcePath));
        Assert.True(File.Exists(targetPath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenChapterRenamedBeforeGuard_LeavesFreshRowUnmarkedPreservesFilesAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("upscaled-match-renamed");
        Chapter tracked = await _dbContext.Chapters.SingleAsync(c => c.MangaId == manga.Id, ct);
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        bool mutated = false;
        var fileSystem = new HookedFileSystem
        {
            BeforeMove = (_, destination, _) =>
            {
                if (!PathEquals(destination, targetPath) || mutated)
                {
                    return;
                }

                mutated = true;
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == tracked.Id);
                row.FileName = "Chapter 1-renamed.cbz";
                row.RelativePath = Path.Combine("Series", "Chapter 1-renamed.cbz");
                concurrent.SaveChanges();
            },
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: library.IngestPaths.Single().Path,
            upscaledRoot: library.IngestPaths.Single().Path,
            isUpscaled: true,
            fileSystem
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(mutated);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(originalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == tracked.Id, ct);
        Assert.Equal("Chapter 1-renamed.cbz", stored.FileName);
        Assert.Equal(Path.Combine("Series", "Chapter 1-renamed.cbz"), stored.RelativePath);
        Assert.False(stored.IsUpscaled);
        Assert.Null(stored.UpscalerProfileId);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains("changed concurrently", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenChapterDeletedBeforeGuard_PreservesFilesSchedulesRecoveryAndDoesNotThrow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("upscaled-match-deleted");
        Chapter tracked = await _dbContext.Chapters.SingleAsync(c => c.MangaId == manga.Id, ct);
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        bool mutated = false;
        var fileSystem = new HookedFileSystem
        {
            BeforeMove = (_, destination, _) =>
            {
                if (!PathEquals(destination, targetPath) || mutated)
                {
                    return;
                }

                mutated = true;
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == tracked.Id);
                concurrent.Chapters.Remove(row);
                concurrent.SaveChanges();
            },
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: library.IngestPaths.Single().Path,
            upscaledRoot: library.IngestPaths.Single().Path,
            isUpscaled: true,
            fileSystem
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(mutated);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(originalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(await verify.Chapters.AnyAsync(c => c.Id == tracked.Id, ct));
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains("deleted concurrently", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenProfileCreatedFromMetadata_FlushesProfileUnderGateBeforeGuardedUpdateWritesRealForeignKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            string upscaledRoot,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("upscaled-match-new-profile");
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = "New Ingest Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        string?[] roots = [regularRoot, upscaledRoot];
        var observer = new ProfileAndChapterWriteObserverInterceptor(roots);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            observer
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        int chapterId = trackedManga.Chapters.Single().Id;
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((true, (UpscalerProfileJsonDto?)profileDto)));
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(trackedManga));
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot: trackedLibrary.IngestPaths.Single().Path,
            upscaledRoot: trackedLibrary.IngestPaths.Single().Path,
            isUpscaled: true,
            new HookedFileSystem(),
            chapterProcessingService: chapterProcessing
        );
        observer.Enabled = true;

        await setup
            .Processor.ProcessAsync(trackedLibrary, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        // The newly created profile was inserted while the mark gate was held, and strictly before
        // the guarded chapter update wrote the foreign key.
        Assert.Equal(1, observer.ProfileInsertCount);
        Assert.True(observer.ProfileInsertGateHeld);
        Assert.True(observer.ChapterUpdateGateHeld);
        Assert.True(observer.ProfileInsertedBeforeChapterUpdate);
        Assert.Equal(1, observer.ChapterUpdateCount);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        UpscalerProfile persistedProfile = await verify
            .UpscalerProfiles.AsNoTracking()
            .SingleAsync(p => p.Name == profileDto.Name, ct);
        Assert.True(persistedProfile.Id > 0);
        Assert.Equal(ScaleFactor.TwoX, persistedProfile.ScalingFactor);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapterId, ct);
        Assert.True(stored.IsUpscaled);
        Assert.Equal(persistedProfile.Id, stored.UpscalerProfileId);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains("and marked chapter", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenChapterAddedEarlierInSameSweep_InsertCarriesUpscaleMarkAndPublishedFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "upscaled-match-same-sweep-added";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(ingestRoot);
        var profile = new UpscalerProfile
        {
            Name = "Existing Ingest Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.UpscalerProfiles.Add(profile);
        await _dbContext.SaveChangesAsync(ct);

        string regularRelative = Path.Combine("Series", "Chapter 1.cbz");
        string upscaledRelative = Path.Combine("Series", "upscaled", "Chapter 1.cbz");
        string nonUpscaledSourcePath = Path.Combine(ingestRoot, regularRelative);
        string upscaledSourcePath = Path.Combine(ingestRoot, upscaledRelative);
        string nonUpscaledTargetPath = Path.Combine(regularRoot, regularRelative);
        string upscaledTargetPath = Path.Combine(upscaledRoot, regularRelative);
        await CreateArchiveAsync(nonUpscaledSourcePath, 1, ct);
        await CreateArchiveAsync(upscaledSourcePath, 2, ct);
        byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        FoundChapter nonUpscaled = new(
            "Chapter 1.cbz",
            regularRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        FoundChapter upscaled = new(
            "Chapter 1.cbz",
            upscaledRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = profile.Name,
            UpscalerMethod = profile.UpscalerMethod,
            ScalingFactor = (int)profile.ScalingFactor,
            CompressionFormat = profile.CompressionFormat,
            Quality = profile.Quality,
        };
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string relativePath = (string)ci[1]!;
                bool isUpscaled = relativePath == upscaledRelative;
                return Task.FromResult(
                    (isUpscaled, isUpscaled ? (UpscalerProfileJsonDto?)profileDto : null)
                );
            });
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(manga));
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [nonUpscaled, upscaled],
            chapterProcessingService: chapterProcessing
        );
        EntityState? observedState = null;
        bool? observedIsUpscaled = null;
        int? observedProfileId = null;
        setup.Logger.OnLog = (_, message) =>
        {
            if (
                message.Contains("through the archive mutation boundary.", StringComparison.Ordinal)
                && !message.Contains("and marked chapter", StringComparison.Ordinal)
            )
            {
                var entry = _dbContext
                    .ChangeTracker.Entries<Chapter>()
                    .Single(e => e.Entity.FileName == "Chapter 1.cbz");
                observedState = entry.State;
                observedIsUpscaled = entry.Entity.IsUpscaled;
                observedProfileId = entry.Entity.UpscalerProfileId;
            }
        };

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // The Added branch ran on the in-memory row added by the non-upscaled placement earlier in
        // this same sweep: its insert, not a guarded update, carries the upscale mark and FK.
        Assert.Equal(EntityState.Added, observedState);
        Assert.True(observedIsUpscaled);
        Assert.Equal(profile.Id, observedProfileId);
        Assert.True(File.Exists(nonUpscaledTargetPath));
        Assert.Contains("001.jpg", ReadArchiveEntryNames(nonUpscaledTargetPath));
        Assert.True(File.Exists(upscaledTargetPath));
        Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.False(File.Exists(nonUpscaledSourcePath));
        Assert.False(File.Exists(upscaledSourcePath));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "through the archive mutation boundary.",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("and marked chapter", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.Equal("Chapter 1.cbz", stored.FileName);
        Assert.Equal(regularRelative, stored.RelativePath);
        Assert.True(stored.IsUpscaled);
        Assert.Equal(profile.Id, stored.UpscalerProfileId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenProfileFlushFailsAfterPublish_PreservesPublishedArchiveSchedulesRecoveryAndSurfacesFailure()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("upscaled-match-profile-flush-fails");
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = "Failing Flush Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "UpscalerProfiles",
                    StringComparison.OrdinalIgnoreCase
                ),
            () => new InvalidOperationException("injected upscaler profile insert failure")
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        int chapterId = trackedManga.Chapters.Single().Id;
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult((true, (UpscalerProfileJsonDto?)profileDto)));
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(trackedManga));
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot: trackedLibrary.IngestPaths.Single().Path,
            upscaledRoot: trackedLibrary.IngestPaths.Single().Path,
            isUpscaled: true,
            new HookedFileSystem(),
            chapterProcessingService: chapterProcessing
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "injected upscaler profile insert failure",
            thrown.InnerException?.Message ?? string.Empty
        );
        Assert.Equal(1, failure.TriggerCount);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(originalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Failed to mark ingest upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("chapter row remains unmarked", StringComparison.Ordinal)
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("no chapter state was changed", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapterId, ct);
        Assert.False(stored.IsUpscaled);
        Assert.Null(stored.UpscalerProfileId);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenMarkCancelledAfterPublish_PreservesPublishedArchiveSchedulesRecoveryAndPropagatesCancellation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("upscaled-match-mark-cancelled");
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancellation = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase),
            () =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            }
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            cancellation
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        int chapterId = trackedManga.Chapters.Single().Id;
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot: trackedLibrary.IngestPaths.Single().Path,
            upscaledRoot: trackedLibrary.IngestPaths.Single().Path,
            isUpscaled: true,
            new HookedFileSystem()
        );
        cancellation.Enabled = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            setup
                .Processor.ProcessAsync(trackedLibrary, cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Equal(1, cancellation.TriggerCount);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(originalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Cancellation interrupted marking ingest upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("chapter row remains unmarked", StringComparison.Ordinal)
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("no chapter state was changed", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("deleted concurrently", StringComparison.Ordinal)
            || entry.Message.Contains("changed concurrently", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == chapterId, ct);
        Assert.False(stored.IsUpscaled);
        Assert.Null(stored.UpscalerProfileId);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenCancelledDuringSettlementAfterPublish_ReportsSettlementPhaseSchedulesRecoveryAndDoesNotRestoreSource()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("upscaled-match-settle-cancelled");
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool cancelledAfterPublish = false;
        var fileSystem = new HookedFileSystem
        {
            AfterMove = (_, destination, _) =>
            {
                if (
                    !cancelledAfterPublish
                    && PathEquals(destination, targetPath)
                    && File.Exists(destination)
                )
                {
                    cancelledAfterPublish = true;
                    cts.Cancel();
                }
            },
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: library.IngestPaths.Single().Path,
            upscaledRoot: library.IngestPaths.Single().Path,
            isUpscaled: true,
            fileSystem
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            setup.Processor.ProcessAsync(library, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.True(cancelledAfterPublish);
        Assert.True(File.Exists(targetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(targetPath, ct));
        Assert.True(File.Exists(originalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Cancellation interrupted settling the workspace snapshot after publishing ingest upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("chapter row remains unmarked", StringComparison.Ordinal)
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("no chapter state was changed", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("Restored ingest upscaled source", StringComparison.Ordinal)
        );

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.False(stored.IsUpscaled);
        Assert.Null(stored.UpscalerProfileId);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenLaterMarkFailsAfterPublish_PersistsEarlierPlacedChapterAndContinuesRemainingWorkUnits()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga seriesA,
            Manga seriesB,
            string regularRoot,
            string ingestRoot,
            string earlierSourcePath,
            string earlierTargetPath,
            string upscaledSourcePath,
            string upscaledTargetPath,
            string existingOriginalPath,
            int existingChapterId
        ) = await SeedUpscaledSweepWithEarlierChapterAsync(
            "sweep-persist-earlier-db-failure",
            includeSecondSeries: true
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(existingOriginalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = "Sweep Failing Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "UpscalerProfiles",
                    StringComparison.OrdinalIgnoreCase
                ),
            () => new InvalidOperationException("injected sweep profile insert failure")
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedSeriesA = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == seriesA.Id, ct);
        Manga trackedSeriesB = await db
            .MangaSeries.Include(m => m.Library)
            .FirstAsync(m => m.Id == seriesB.Id, ct);
        string upscaledRelative = Path.Combine("SeriesA", "upscaled", "Chapter 2.cbz");
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string relativePath = (string)ci[1]!;
                bool isUpscaled = relativePath == upscaledRelative;
                return Task.FromResult(
                    (isUpscaled, isUpscaled ? (UpscalerProfileJsonDto?)profileDto : null)
                );
            });
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult((string)ci[1]! == "SeriesB" ? trackedSeriesB : trackedSeriesA)
            );
        FoundChapter earlier = new(
            "Chapter 1.cbz",
            Path.Combine("SeriesA", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesA", "Chapter 1", "1")
        );
        FoundChapter upscaled = new(
            "Chapter 2.cbz",
            upscaledRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesA", "Chapter 2", "2")
        );
        FoundChapter laterWorkUnit = new(
            "Chapter 1.cbz",
            Path.Combine("SeriesB", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesB", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedSeriesA,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [earlier, upscaled, laterWorkUnit],
            chapterProcessingService: chapterProcessing
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "injected sweep profile insert failure",
            thrown.InnerException?.Message ?? string.Empty
        );
        Assert.Equal(1, failure.TriggerCount);
        Assert.True(File.Exists(earlierTargetPath));
        Assert.False(File.Exists(earlierSourcePath));
        Assert.True(File.Exists(upscaledTargetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.True(File.Exists(existingOriginalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingOriginalPath, ct));
        string laterTargetPath = Path.Combine(
            regularRoot,
            Path.Combine("SeriesB", "Chapter 1.cbz")
        );
        Assert.True(File.Exists(laterTargetPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter earlierStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == seriesA.Id && c.FileName == "Chapter 1.cbz", ct);
        Assert.Equal(Path.Combine("SeriesA", "Chapter 1.cbz"), earlierStored.RelativePath);
        Assert.False(earlierStored.IsUpscaled);
        Chapter laterStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == seriesB.Id && c.FileName == "Chapter 1.cbz", ct);
        Assert.Equal(Path.Combine("SeriesB", "Chapter 1.cbz"), laterStored.RelativePath);
        Chapter existingStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == existingChapterId, ct);
        Assert.False(existingStored.IsUpscaled);
        Assert.Null(existingStored.UpscalerProfileId);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Failed to mark ingest upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("chapter row remains unmarked", StringComparison.Ordinal)
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("no chapter state was changed", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenMarkCancelledAfterPublish_PersistsEarlierPlacedChapterAndSurfacesCancellation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga seriesA,
            _,
            _,
            string ingestRoot,
            string earlierSourcePath,
            string earlierTargetPath,
            string upscaledSourcePath,
            string upscaledTargetPath,
            string existingOriginalPath,
            int existingChapterId
        ) = await SeedUpscaledSweepWithEarlierChapterAsync(
            "sweep-persist-earlier-cancelled",
            includeSecondSeries: false
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(existingOriginalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancellation = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase),
            () =>
            {
                cts.Cancel();
                return new OperationCanceledException(cts.Token);
            }
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            cancellation
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedSeriesA = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == seriesA.Id, ct);
        string upscaledRelative = Path.Combine("SeriesA", "upscaled", "Chapter 2.cbz");
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult(((string)ci[1]! == upscaledRelative, (UpscalerProfileJsonDto?)null))
            );
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(trackedSeriesA));
        FoundChapter earlier = new(
            "Chapter 1.cbz",
            Path.Combine("SeriesA", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesA", "Chapter 1", "1")
        );
        FoundChapter upscaled = new(
            "Chapter 2.cbz",
            upscaledRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesA", "Chapter 2", "2")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedSeriesA,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [earlier, upscaled],
            chapterProcessingService: chapterProcessing
        );
        cancellation.Enabled = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            setup
                .Processor.ProcessAsync(trackedLibrary, cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Equal(1, cancellation.TriggerCount);
        Assert.True(File.Exists(earlierTargetPath));
        Assert.False(File.Exists(earlierSourcePath));
        Assert.True(File.Exists(upscaledTargetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.True(File.Exists(existingOriginalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingOriginalPath, ct));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter earlierStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == seriesA.Id && c.FileName == "Chapter 1.cbz", ct);
        Assert.Equal(Path.Combine("SeriesA", "Chapter 1.cbz"), earlierStored.RelativePath);
        Assert.False(earlierStored.IsUpscaled);
        Chapter existingStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == existingChapterId, ct);
        Assert.False(existingStored.IsUpscaled);
        Assert.Null(existingStored.UpscalerProfileId);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Cancellation interrupted marking ingest upscaled chapter",
                StringComparison.Ordinal
            )
            && entry.Message.Contains("chapter row remains unmarked", StringComparison.Ordinal)
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("no chapter state was changed", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("Restored ingest upscaled source", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenProfileInsertFailsPersistently_DetachesFailedProfileSavesEarlierRowsAndContinuesSweep()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga seriesA,
            Manga seriesB,
            string regularRoot,
            string ingestRoot,
            string earlierSourcePath,
            string earlierTargetPath,
            string upscaledSourcePath,
            string upscaledTargetPath,
            string existingOriginalPath,
            int existingChapterId
        ) = await SeedUpscaledSweepWithEarlierChapterAsync(
            "sweep-persistent-profile-failure",
            includeSecondSeries: true
        );
        byte[] originalBytes = await File.ReadAllBytesAsync(existingOriginalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = "Sweep Persistently Failing Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "UpscalerProfiles",
                    StringComparison.OrdinalIgnoreCase
                ),
            () => new InvalidOperationException("injected persistent sweep profile insert failure"),
            persistent: true
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedSeriesA = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == seriesA.Id, ct);
        Manga trackedSeriesB = await db
            .MangaSeries.Include(m => m.Library)
            .FirstAsync(m => m.Id == seriesB.Id, ct);
        string upscaledRelative = Path.Combine("SeriesA", "upscaled", "Chapter 2.cbz");
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string relativePath = (string)ci[1]!;
                bool isUpscaled = relativePath == upscaledRelative;
                return Task.FromResult(
                    (isUpscaled, isUpscaled ? (UpscalerProfileJsonDto?)profileDto : null)
                );
            });
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult((string)ci[1]! == "SeriesB" ? trackedSeriesB : trackedSeriesA)
            );
        FoundChapter earlier = new(
            "Chapter 1.cbz",
            Path.Combine("SeriesA", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesA", "Chapter 1", "1")
        );
        FoundChapter upscaled = new(
            "Chapter 2.cbz",
            upscaledRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesA", "Chapter 2", "2")
        );
        FoundChapter laterWorkUnit = new(
            "Chapter 1.cbz",
            Path.Combine("SeriesB", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesB", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedSeriesA,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [earlier, upscaled, laterWorkUnit],
            chapterProcessingService: chapterProcessing
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "injected persistent sweep profile insert failure",
            thrown.InnerException?.Message ?? string.Empty
        );
        // The mark save fails once; the work-unit salvage save fails on the same profile, retries
        // the isolated profile once (bounded transient retry), detaches it, and saves the remaining
        // rows. Later work unit saves must not retry it.
        Assert.Equal(4, failure.TriggerCount);
        Assert.True(File.Exists(earlierTargetPath));
        Assert.False(File.Exists(earlierSourcePath));
        Assert.True(File.Exists(upscaledTargetPath));
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(upscaledTargetPath, ct));
        Assert.True(File.Exists(existingOriginalPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(existingOriginalPath, ct));
        string laterTargetPath = Path.Combine(
            regularRoot,
            Path.Combine("SeriesB", "Chapter 1.cbz")
        );
        Assert.True(File.Exists(laterTargetPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter earlierStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == seriesA.Id && c.FileName == "Chapter 1.cbz", ct);
        Assert.Equal(Path.Combine("SeriesA", "Chapter 1.cbz"), earlierStored.RelativePath);
        Assert.False(earlierStored.IsUpscaled);
        Chapter laterStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == seriesB.Id && c.FileName == "Chapter 1.cbz", ct);
        Assert.Equal(Path.Combine("SeriesB", "Chapter 1.cbz"), laterStored.RelativePath);
        Chapter existingStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.Id == existingChapterId, ct);
        Assert.False(existingStored.IsUpscaled);
        Assert.Null(existingStored.UpscalerProfileId);
        Assert.False(
            await verify
                .UpscalerProfiles.AsNoTracking()
                .AnyAsync(p => p.Name == "Sweep Persistently Failing Profile", ct)
        );
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "detached 1 unsavable entity entry(ies) and persisted the remaining pending rows",
                StringComparison.Ordinal
            )
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("may need library integrity recovery", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "Failed to publish ingest upscaled chapter",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Ingest_WhenChapterRowInsertFailsPersistently_DetachesFailedChapterSchedulesRecoveryAndSavesLaterWorkUnit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga seriesA,
            Manga seriesB,
            string regularRoot,
            string ingestRoot,
            string earlierSourcePath,
            string earlierTargetPath,
            _,
            _,
            _,
            _
        ) = await SeedUpscaledSweepWithEarlierChapterAsync(
            "sweep-persistent-chapter-failure",
            includeSecondSeries: true
        );
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command
                    .Parameters.Cast<DbParameter>()
                    .Any(p =>
                        p.Value is string value
                        && value.Contains("SeriesA", StringComparison.Ordinal)
                        && value.Contains("Chapter 1.cbz", StringComparison.Ordinal)
                    ),
            () => new InvalidOperationException("injected persistent sweep chapter insert failure"),
            persistent: true
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedSeriesA = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == seriesA.Id, ct);
        Manga trackedSeriesB = await db
            .MangaSeries.Include(m => m.Library)
            .FirstAsync(m => m.Id == seriesB.Id, ct);
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci => Task.FromResult((false, (UpscalerProfileJsonDto?)null)));
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                Task.FromResult((string)ci[1]! == "SeriesB" ? trackedSeriesB : trackedSeriesA)
            );
        FoundChapter earlier = new(
            "Chapter 1.cbz",
            Path.Combine("SeriesA", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesA", "Chapter 1", "1")
        );
        FoundChapter laterWorkUnit = new(
            "Chapter 1.cbz",
            Path.Combine("SeriesB", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("SeriesB", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedSeriesA,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [earlier, laterWorkUnit],
            chapterProcessingService: chapterProcessing
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "injected persistent sweep chapter insert failure",
            thrown.InnerException?.Message ?? string.Empty
        );
        // The initial work-unit save plus the isolated chapter's bounded retry fail on the same
        // persistent chapter insert; the chapter is then detached and only other rows save.
        Assert.Equal(3, failure.TriggerCount);
        Assert.True(File.Exists(earlierTargetPath));
        Assert.False(File.Exists(earlierSourcePath));
        string laterTargetPath = Path.Combine(
            regularRoot,
            Path.Combine("SeriesB", "Chapter 1.cbz")
        );
        Assert.True(File.Exists(laterTargetPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify
                .Chapters.AsNoTracking()
                .AnyAsync(c => c.MangaId == seriesA.Id && c.FileName == "Chapter 1.cbz", ct)
        );
        Chapter laterStored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == seriesB.Id && c.FileName == "Chapter 1.cbz", ct);
        Assert.Equal(Path.Combine("SeriesB", "Chapter 1.cbz"), laterStored.RelativePath);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Message.Contains(
                "Failed to persist pending chapter rows for series SeriesA",
                StringComparison.Ordinal
            )
            && entry.Message.Contains(
                "placed files may lack chapter rows",
                StringComparison.Ordinal
            )
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
        Assert.DoesNotContain(setup.Logger.Entries, entry =>
            entry.Message.Contains("may need library integrity recovery", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenChapterRowInsertFailsPersistently_AlsoDropsDependentMergedChapterInfoAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("chapter-failure-drops-merge-info");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveAsync(sourcePath, 1, ct);
        string mergePayload = JsonSerializer.Serialize(
            new MergedChapterInfo { MergedChapterNumber = "1", OriginalParts = [] }
        );
        FoundChapter foundChapter = new(
            "Chapter 1.cbz",
            relative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", $"Merged Chapter __MERGE_INFO__{mergePayload}", "1")
        );
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command
                    .Parameters.Cast<DbParameter>()
                    .Any(p =>
                        p.Value is string value
                        && value.Contains("Series", StringComparison.Ordinal)
                        && value.Contains("Chapter 1.cbz", StringComparison.Ordinal)
                    ),
            () => new InvalidOperationException("injected chapter insert failure"),
            persistent: true
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            foundChapter: foundChapter
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "injected chapter insert failure",
            thrown.InnerException?.Message ?? string.Empty
        );
        Assert.Equal(3, failure.TriggerCount);
        Assert.True(File.Exists(targetPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.False(
            await verify
                .Chapters.AsNoTracking()
                .AnyAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 1.cbz", ct)
        );
        Assert.Empty(await verify.MergedChapterInfos.AsNoTracking().ToListAsync(ct));
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "detached 2 unsavable entity entry(ies)",
                StringComparison.Ordinal
            )
            && entry.Message.Contains(
                "placed files may lack chapter rows",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_SalvageWithNewProfileGroupBeforeDependentAddedChapter_PersistsBothWithRealForeignKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "salvage-new-profile-dependent-chapter";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string regularRelative = Path.Combine("Series", "Chapter 1.cbz");
        string upscaledRelative = Path.Combine("Series", "upscaled", "Chapter 1.cbz");
        await CreateArchiveAsync(Path.Combine(ingestRoot, regularRelative), 1, ct);
        await CreateArchiveAsync(Path.Combine(ingestRoot, upscaledRelative), 2, ct);
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = "Salvage New Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        var failure = new TransientSaveChangesFailureInterceptor { FailuresRemaining = 1 };
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string relativePath = (string)ci[1]!;
                bool isUpscaled = relativePath == upscaledRelative;
                return Task.FromResult(
                    (isUpscaled, isUpscaled ? (UpscalerProfileJsonDto?)profileDto : null)
                );
            });
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(trackedManga));
        FoundChapter original = new(
            "Chapter 1.cbz",
            regularRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        FoundChapter upscaled = new(
            "Chapter 1.cbz",
            upscaledRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [original, upscaled],
            chapterProcessingService: chapterProcessing
        );

        await setup
            .Processor.ProcessAsync(trackedLibrary, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(1, failure.TriggerCount);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        UpscalerProfile storedProfile = await verify
            .UpscalerProfiles.AsNoTracking()
            .SingleAsync(p => p.Name == profileDto.Name, ct);
        Assert.True(storedProfile.Id > 0);
        Chapter storedChapter = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(storedChapter.IsUpscaled);
        Assert.Equal(storedProfile.Id, storedChapter.UpscalerProfileId);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.DoesNotContain(tasks, task => task.Data is LibraryIntegrityCheckTask);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "retrying persisted all pending rows without detaching",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenStandaloneMergedChapterInfoInsertFailsPersistently_PreservesConsumedPartsAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "merge-info-insert-failure-preserves-parts";
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        Directory.CreateDirectory(ingestRoot);
        Directory.CreateDirectory(regularRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
            MergeChapterParts = true,
        };
        var manga = new Manga
        {
            PrimaryTitle = "Series",
            Library = library,
            MergeChapterParts = true,
        };
        await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string part1Relative = Path.Combine("Series", "Chapter 1.1.cbz");
        string part2Relative = Path.Combine("Series", "Chapter 1.2.cbz");
        string part1SourcePath = Path.Combine(ingestRoot, part1Relative);
        string part2SourcePath = Path.Combine(ingestRoot, part2Relative);
        await CreateArchiveAsync(part1SourcePath, 1, ct);
        await CreateArchiveAsync(part2SourcePath, 2, ct);
        string mergedRelative = Path.Combine("Series", "Chapter 1.cbz");
        string mergedTargetPath = Path.Combine(regularRoot, mergedRelative);
        await CreateArchiveAsync(mergedTargetPath, 3, ct);
        FoundChapter part1 = new(
            "Chapter 1.1.cbz",
            part1Relative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1.1", "1.1")
        );
        FoundChapter part2 = new(
            "Chapter 1.2.cbz",
            part2Relative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1.2", "1.2")
        );
        FoundChapter merged = new(
            "Chapter 1.cbz",
            mergedRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        MergeInfo mergeInfo = new(
            merged,
            [
                new OriginalChapterPart
                {
                    FileName = part1.FileName,
                    ChapterNumber = "1.1",
                    Metadata = part1.Metadata,
                },
                new OriginalChapterPart
                {
                    FileName = part2.FileName,
                    ChapterNumber = "1.2",
                    Metadata = part2.Metadata,
                },
            ],
            "1"
        );
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "MergedChapterInfos",
                    StringComparison.OrdinalIgnoreCase
                ),
            () => new InvalidOperationException("injected merge-info insert failure"),
            persistent: true
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var merger = Substitute.For<IChapterPartMerger>();
        merger
            .ProcessChapterMergingAsync(
                Arg.Any<List<FoundChapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Func<FoundChapter, string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(new ChapterMergeResult([part1, part2, merged], [mergeInfo])));
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot: ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            foundChapters: [part1, part2],
            chapterPartMergerOverride: merger
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "injected merge-info insert failure",
            thrown.InnerException?.Message ?? string.Empty
        );
        Assert.True(File.Exists(part1SourcePath));
        Assert.True(File.Exists(part2SourcePath));
        Assert.True(File.Exists(mergedTargetPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter storedMerged = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.Equal("Chapter 1.cbz", storedMerged.FileName);
        Assert.Empty(await verify.MergedChapterInfos.AsNoTracking().ToListAsync(ct));
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "Preserving 2 merged ingest input part(s)",
                StringComparison.Ordinal
            )
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "detached 1 unsavable entity entry(ies)",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenChapterChangedConcurrentlyAndRecoveryEnqueueHangs_ReturnsBoundedAndLogsUnrecovered()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync(
            "upscaled-match-changed-hanging-enqueue",
            libraryId: 50914
        );
        Chapter tracked = await _dbContext.Chapters.SingleAsync(c => c.MangaId == manga.Id, ct);
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
        byte[] publishedBytes = await File.ReadAllBytesAsync(upscaledSourcePath, ct);
        bool mutated = false;
        var fileSystem = new HookedFileSystem
        {
            BeforeMove = (_, destination, _) =>
            {
                if (!PathEquals(destination, targetPath) || mutated)
                {
                    return;
                }

                mutated = true;
                using ApplicationDbContext concurrent = _database.CreateContext();
                Chapter row = concurrent.Chapters.Single(c => c.Id == tracked.Id);
                row.FileName = "Chapter 1-renamed.cbz";
                row.RelativePath = Path.Combine("Series", "Chapter 1-renamed.cbz");
                concurrent.SaveChanges();
            },
        };
        var hangingServices = new ServiceCollection();
        hangingServices.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        using ServiceProvider hangingProvider = hangingServices.BuildServiceProvider();
        var hangingScheduler = Substitute.For<UnifiedTaskScheduler>(
            hangingProvider.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0L, () => long.MaxValue),
            NullLogger<UnifiedTaskScheduler>.Instance,
            null,
            null,
            null
        );
        var pendingEnqueue = new TaskCompletionSource<(bool, PersistedTask?)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var enqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hangingScheduler
            .TryEnqueueDedupAsync(
                Arg.Any<LibraryIntegrityCheckTask>(),
                Arg.Any<string>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>()
            )
            .Returns(_ =>
            {
                enqueueEntered.TrySetResult(true);
                return pendingEnqueue.Task;
            });
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: library.IngestPaths.Single().Path,
            upscaledRoot: library.IngestPaths.Single().Path,
            isUpscaled: true,
            fileSystem,
            schedulerOverride: hangingScheduler
        );
        try
        {
            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(15), ct);

            Assert.True(mutated);
            Assert.True(File.Exists(targetPath));
            Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(targetPath, ct));
            Assert.True(File.Exists(originalPath));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.True(
                enqueueEntered.Task.IsCompletedSuccessfully,
                "The non-cancellation recovery enqueue must have been attempted before timing out."
            );
            await hangingScheduler
                .Received(1)
                .TryEnqueueDedupAsync(
                    Arg.Any<LibraryIntegrityCheckTask>(),
                    Arg.Any<string>(),
                    Arg.Any<int?>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>()
                );
            Assert.Contains(setup.Logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "could not be arranged within the integrity recovery scheduling grace period",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "the published upscaled archive remains unmarked",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(setup.Logger.Entries, entry =>
                entry.Message.Contains(
                    "library integrity recovery check was scheduled",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            pendingEnqueue.TrySetResult((false, null));
            LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenCancelledAndRecoveryEnqueueHangs_ReturnsWithinGracePeriodAndLogsUnrecovered()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            _,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync(
            "upscaled-match-cancelled-hanging-enqueue",
            libraryId: 50911
        );
        string originalPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool cancelledAfterPublish = false;
        var fileSystem = new HookedFileSystem
        {
            AfterMove = (_, destination, _) =>
            {
                if (
                    !cancelledAfterPublish
                    && PathEquals(destination, targetPath)
                    && File.Exists(destination)
                )
                {
                    cancelledAfterPublish = true;
                    cts.Cancel();
                }
            },
        };
        var hangingServices = new ServiceCollection();
        hangingServices.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        using ServiceProvider hangingProvider = hangingServices.BuildServiceProvider();
        var hangingScheduler = Substitute.For<UnifiedTaskScheduler>(
            hangingProvider.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0L, () => long.MaxValue),
            NullLogger<UnifiedTaskScheduler>.Instance,
            null,
            null,
            null
        );
        var pendingEnqueue = new TaskCompletionSource<(bool, PersistedTask?)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var enqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hangingScheduler
            .TryEnqueueDedupAsync(
                Arg.Any<LibraryIntegrityCheckTask>(),
                Arg.Any<string>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>()
            )
            .Returns(_ =>
            {
                enqueueEntered.TrySetResult(true);
                return pendingEnqueue.Task;
            });
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: library.IngestPaths.Single().Path,
            upscaledRoot: library.IngestPaths.Single().Path,
            isUpscaled: true,
            fileSystem,
            schedulerOverride: hangingScheduler
        );
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                setup
                    .Processor.ProcessAsync(library, cts.Token)
                    .WaitAsync(TimeSpan.FromSeconds(15), ct)
            );

            Assert.True(cancelledAfterPublish);
            Assert.True(
                enqueueEntered.Task.IsCompletedSuccessfully,
                "The recovery enqueue must have been entered before the grace-period timeout."
            );
            await hangingScheduler
                .Received(1)
                .TryEnqueueDedupAsync(
                    Arg.Any<LibraryIntegrityCheckTask>(),
                    Arg.Any<string>(),
                    Arg.Any<int?>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>()
                );
            Assert.Contains(setup.Logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "could not be arranged within the shutdown grace period",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "the published upscaled archive remains unmarked",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(setup.Logger.Entries, entry =>
                entry.Message.Contains(
                    "library integrity recovery check was scheduled",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            pendingEnqueue.TrySetResult((false, null));
            LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenBatchedSaveNamesGoodAndFailingChapter_PersistsGoodChapterAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("batched-chapter-selection");
        string goodRelative = Path.Combine("Series", "Chapter 1.cbz");
        string badRelative = Path.Combine("Series", "Chapter 2.cbz");
        string goodSourcePath = Path.Combine(ingestRoot, goodRelative);
        string badSourcePath = Path.Combine(ingestRoot, badRelative);
        string goodTargetPath = Path.Combine(regularRoot, goodRelative);
        string badTargetPath = Path.Combine(regularRoot, badRelative);
        await CreateArchiveAsync(goodSourcePath, 1, ct);
        await CreateArchiveAsync(badSourcePath, 1, ct);
        var failure = new BatchedChapterInsertFailureInterceptor
        {
            FailingFileName = "Chapter 2.cbz",
        };
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        FoundChapter good = new(
            "Chapter 1.cbz",
            goodRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        FoundChapter bad = new(
            "Chapter 2.cbz",
            badRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 2", "2")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            foundChapters: [good, bad]
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains("injected batched chapter insert failure", thrown.ToString());
        Assert.Equal(4, failure.TriggerCount);
        Assert.True(File.Exists(goodTargetPath));
        Assert.False(File.Exists(goodSourcePath));
        Assert.True(File.Exists(badTargetPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> stored = await verify
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
            .ToListAsync(ct);
        Chapter storedGood = Assert.Single(stored);
        Assert.Equal("Chapter 1.cbz", storedGood.FileName);
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "detached 1 unsavable entity entry(ies)",
                StringComparison.Ordinal
            )
            && entry.Message.Contains(
                "placed files may lack chapter rows",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenAddedChapterReferencesPersistentlyFailingProfile_SavesChapterAndClearsProfileReference()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "added-chapter-failing-profile";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);

        string originalRelative = Path.Combine("Series", "Chapter 1.cbz");
        string upscaledRelative = Path.Combine("Series", "upscaled", "Chapter 1.cbz");
        string originalSourcePath = Path.Combine(ingestRoot, originalRelative);
        string upscaledSourcePath = Path.Combine(ingestRoot, upscaledRelative);
        string originalTargetPath = Path.Combine(regularRoot, originalRelative);
        string upscaledTargetPath = Path.Combine(upscaledRoot, originalRelative);
        await CreateArchiveAsync(originalSourcePath, 1, ct);
        await CreateArchiveAsync(upscaledSourcePath, 2, ct);
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = "Added Chapter Failing Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(
                    "UpscalerProfiles",
                    StringComparison.OrdinalIgnoreCase
                ),
            () => new InvalidOperationException("injected added chapter profile failure"),
            persistent: true
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string relativePath = (string)ci[1]!;
                bool isUpscaled = relativePath == upscaledRelative;
                return Task.FromResult(
                    (isUpscaled, isUpscaled ? (UpscalerProfileJsonDto?)profileDto : null)
                );
            });
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(trackedManga));
        FoundChapter original = new(
            "Chapter 1.cbz",
            originalRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        FoundChapter upscaled = new(
            "Chapter 1.cbz",
            upscaledRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [original, upscaled],
            chapterProcessingService: chapterProcessing
        );
        failure.Enabled = true;

        DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains(
            "injected added chapter profile failure",
            thrown.InnerException?.Message ?? string.Empty
        );
        Assert.Equal(3, failure.TriggerCount);
        Assert.True(File.Exists(originalTargetPath));
        Assert.False(File.Exists(originalSourcePath));
        Assert.True(File.Exists(upscaledTargetPath));

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.Equal("Chapter 1.cbz", stored.FileName);
        Assert.True(stored.IsUpscaled);
        Assert.Null(stored.UpscalerProfileId);
        Assert.False(
            await verify
                .UpscalerProfiles.AsNoTracking()
                .AnyAsync(p => p.Name == "Added Chapter Failing Profile", ct)
        );
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "detached 1 unsavable entity entry(ies)",
                StringComparison.Ordinal
            )
            && entry.Message.Contains(
                "placed files may lack chapter rows",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenInitialSaveFailsTransientlyWithNonDbUpdateException_RetriesAndPersistsAllRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("transient-non-db-update-failure");
        string firstRelative = Path.Combine("Series", "Chapter 1.cbz");
        string secondRelative = Path.Combine("Series", "Chapter 2.cbz");
        await CreateArchiveAsync(Path.Combine(ingestRoot, firstRelative), 1, ct);
        await CreateArchiveAsync(Path.Combine(ingestRoot, secondRelative), 1, ct);
        var failure = new TransientSaveChangesFailureInterceptor { FailuresRemaining = 2 };
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        FoundChapter first = new(
            "Chapter 1.cbz",
            firstRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        FoundChapter second = new(
            "Chapter 2.cbz",
            secondRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 2", "2")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            foundChapters: [first, second]
        );

        await setup
            .Processor.ProcessAsync(trackedLibrary, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(2, failure.TriggerCount);
        Assert.True(File.Exists(Path.Combine(regularRoot, firstRelative)));
        Assert.True(File.Exists(Path.Combine(regularRoot, secondRelative)));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        List<Chapter> stored = await verify
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
            .OrderBy(c => c.FileName)
            .ToListAsync(ct);
        Assert.Equal(["Chapter 1.cbz", "Chapter 2.cbz"], stored.Select(c => c.FileName).ToArray());
        Assert.Empty(await verify.PersistedTasks.AsNoTracking().ToListAsync(ct));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(
                "failed transiently; retrying persisted all pending rows without detaching",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenNonDbUpdateExceptionPersistsPastBoundedRetries_DetachesRowsAndSchedulesRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("persistent-non-db-update-failure");
        string firstRelative = Path.Combine("Series", "Chapter 1.cbz");
        string secondRelative = Path.Combine("Series", "Chapter 2.cbz");
        await CreateArchiveAsync(Path.Combine(ingestRoot, firstRelative), 1, ct);
        await CreateArchiveAsync(Path.Combine(ingestRoot, secondRelative), 1, ct);
        var failure = new TransientSaveChangesFailureInterceptor { FailuresRemaining = 100 };
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        FoundChapter first = new(
            "Chapter 1.cbz",
            firstRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        FoundChapter second = new(
            "Chapter 2.cbz",
            secondRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 2", "2")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            foundChapters: [first, second]
        );

        TimeoutException thrown = await Assert.ThrowsAsync<TimeoutException>(() =>
            setup.Processor.ProcessAsync(trackedLibrary, ct).WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.Contains("injected transient non-db failure", thrown.Message);
        // One initial work-unit save plus three bounded salvage retries.
        Assert.Equal(4, failure.TriggerCount);
        Assert.True(File.Exists(Path.Combine(regularRoot, firstRelative)));
        Assert.True(File.Exists(Path.Combine(regularRoot, secondRelative)));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Empty(
            await verify.Chapters.AsNoTracking().Where(c => c.MangaId == manga.Id).ToListAsync(ct)
        );
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "detached 2 unsavable entity entry(ies)",
                StringComparison.Ordinal
            )
            && entry.Message.Contains(
                "placed files may lack chapter rows",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhenNonCancellationRecoveryEnqueueHangs_ReturnsBoundedAndLogsUnrecovered()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync(
                "non-cancel-hanging-recovery-enqueue",
                libraryId: 50913
            );
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveAsync(sourcePath, 1, ct);
        var failure = new OneShotCommandFailureInterceptor(
            command =>
                command
                    .CommandText.TrimStart()
                    .StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("Chapters", StringComparison.OrdinalIgnoreCase)
                && command
                    .Parameters.Cast<DbParameter>()
                    .Any(p =>
                        p.Value is string value
                        && value.Contains("Series", StringComparison.Ordinal)
                        && value.Contains("Chapter 1.cbz", StringComparison.Ordinal)
                    ),
            () => new InvalidOperationException("injected persistent chapter insert failure"),
            persistent: true
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var hangingServices = new ServiceCollection();
        hangingServices.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        using ServiceProvider hangingProvider = hangingServices.BuildServiceProvider();
        var hangingScheduler = Substitute.For<UnifiedTaskScheduler>(
            hangingProvider.GetRequiredService<IServiceScopeFactory>(),
            new TaskDefinitionCatalog(),
            new TaskHandlerRegistry(),
            new SpoolAdmissionController(() => 0L, () => long.MaxValue),
            NullLogger<UnifiedTaskScheduler>.Instance,
            null,
            null,
            null
        );
        var pendingEnqueue = new TaskCompletionSource<(bool, PersistedTask?)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var enqueueEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hangingScheduler
            .TryEnqueueDedupAsync(
                Arg.Any<LibraryIntegrityCheckTask>(),
                Arg.Any<string>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<bool>()
            )
            .Returns(_ =>
            {
                enqueueEntered.TrySetResult(true);
                return pendingEnqueue.Task;
            });
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            schedulerOverride: hangingScheduler
        );
        failure.Enabled = true;
        try
        {
            DbUpdateException thrown = await Assert.ThrowsAsync<DbUpdateException>(() =>
                setup
                    .Processor.ProcessAsync(trackedLibrary, ct)
                    .WaitAsync(TimeSpan.FromSeconds(15), ct)
            );

            Assert.Contains(
                "injected persistent chapter insert failure",
                thrown.InnerException?.Message ?? string.Empty
            );
            Assert.True(File.Exists(targetPath));
            Assert.True(
                enqueueEntered.Task.IsCompletedSuccessfully,
                "The non-cancellation recovery enqueue must have been attempted before timing out."
            );
            await hangingScheduler
                .Received(1)
                .TryEnqueueDedupAsync(
                    Arg.Any<LibraryIntegrityCheckTask>(),
                    Arg.Any<string>(),
                    Arg.Any<int?>(),
                    Arg.Any<CancellationToken>(),
                    Arg.Any<bool>()
                );
            Assert.Contains(setup.Logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "could not be arranged within the integrity recovery scheduling grace period",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "placed files may remain without chapter rows",
                    StringComparison.Ordinal
                )
            );
            Assert.DoesNotContain(setup.Logger.Entries, entry =>
                entry.Message.Contains(
                    "library integrity recovery check was scheduled",
                    StringComparison.Ordinal
                )
            );
        }
        finally
        {
            pendingEnqueue.TrySetResult((false, null));
            LibraryIntegrityRecoveryScheduler.ForgetLibrary(library.Id);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestMatch_WhenSalvageRetryIsCancelledAfterDetachingEntries_SchedulesRecoveryBeforeRethrow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "cancel-during-salvage-retry";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);

        string originalRelative = Path.Combine("Series", "Chapter 1.cbz");
        string upscaledRelative = Path.Combine("Series", "upscaled", "Chapter 1.cbz");
        await CreateArchiveAsync(Path.Combine(ingestRoot, originalRelative), 1, ct);
        await CreateArchiveAsync(Path.Combine(ingestRoot, upscaledRelative), 2, ct);
        var profileDto = new UpscalerProfileJsonDto
        {
            Name = "Cancel During Salvage Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = 2,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var failure = new ProfileFailureThenCancelInterceptor(cts);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            failure
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        var chapterProcessing = Substitute.For<IChapterProcessingService>();
        chapterProcessing
            .DetectUpscaledFileAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string relativePath = (string)ci[1]!;
                bool isUpscaled = relativePath == upscaledRelative;
                return Task.FromResult(
                    (isUpscaled, isUpscaled ? (UpscalerProfileJsonDto?)profileDto : null)
                );
            });
        chapterProcessing
            .GetOrCreateMangaSeriesAsync(
                Arg.Any<Library>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(trackedManga));
        FoundChapter original = new(
            "Chapter 1.cbz",
            originalRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        FoundChapter upscaled = new(
            "Chapter 1.cbz",
            upscaledRelative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot: ingestRoot,
            upscaledRoot: ingestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapters: [original, upscaled],
            chapterProcessingService: chapterProcessing
        );
        failure.Enabled = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            setup
                .Processor.ProcessAsync(trackedLibrary, cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(30), ct)
        );

        Assert.True(failure.CancelledAfterProfileFailure);
        Assert.Equal(3, failure.ProfileFailureCount);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Empty(
            await verify.Chapters.AsNoTracking().Where(c => c.MangaId == manga.Id).ToListAsync(ct)
        );
        List<PersistedTask> tasks = await verify.PersistedTasks.AsNoTracking().ToListAsync(ct);
        Assert.Contains(tasks, task =>
            task.Data is LibraryIntegrityCheckTask integrity && integrity.LibraryId == library.Id
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "after cancellation interrupted saving the failed work-unit rows",
                StringComparison.Ordinal
            )
        );
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "library integrity recovery check was scheduled",
                StringComparison.Ordinal
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DuplicateCleanup_WhenSourceReplacedAfterPublish_PreservesSourceAndTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            _,
            string upscaledIngestRoot,
            _,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("duplicate-source-replaced");
        var fileSystem = new HookedFileSystem
        {
            CopyInsteadOfMove = (_, destination, _) =>
                Path.GetFileName(destination).Contains(".ingestupscale", StringComparison.Ordinal),
        };
        fileSystem.AfterMove = (_, destination, _) =>
        {
            if (PathEquals(destination, targetPath))
            {
                File.WriteAllBytes(upscaledSourcePath, [9, 8, 7]);
            }
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            fileSystem
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(upscaledSourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.False(ArchiveFileSafety.FilesAreByteIdentical(upscaledSourcePath, targetPath));
        Assert.Equal([9, 8, 7], await File.ReadAllBytesAsync(upscaledSourcePath, ct));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledIngestRoot));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DuplicateCleanup_WhenIngestRootOverlapsUpscaledRoot_PreservesSourceAndTarget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "duplicate-overlapping-roots";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string nestedIngestRoot = Path.Combine(upscaledRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(nestedIngestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = nestedIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        await CreateArchiveAsync(Path.Combine(regularRoot, relative), 1, ct);
        string sourcePath = Path.Combine(nestedIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveAsync(sourcePath, 2, ct);
        var fileSystem = new HookedFileSystem
        {
            CopyInsteadOfMove = (_, destination, _) =>
                Path.GetFileName(destination).Contains(".ingestupscale", StringComparison.Ordinal),
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: nestedIngestRoot,
            upscaledRoot: nestedIngestRoot,
            isUpscaled: true,
            fileSystem
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.True(File.Exists(Path.Combine(regularRoot, relative)));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "is not owned by a configured ingest root",
                StringComparison.Ordinal
            )
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(nestedIngestRoot));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DuplicateCleanup_WhenExternalAdvanceDropsWorkspaceSnapshot_ReloadRaceRefuses()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "stale-cleanup";
        string notUpscaledRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(_tempRoot, name, "upscaled-ingest");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        string?[] roots = [notUpscaledRoot, upscaledRoot];

        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string upscaledSourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveAsync(Path.Combine(notUpscaledRoot, relative), 1, ct);
        await CreateArchiveAsync(upscaledSourcePath, 2, ct);
        long beforeRegular = MutationGateTestSupport.Version(notUpscaledRoot);
        long beforeUpscaled = MutationGateTestSupport.Version(upscaledRoot);

        var fileSystem = new HookedFileSystem
        {
            CopyInsteadOfMove = (_, destination, _) =>
                Path.GetFileName(destination).Contains(".ingestupscale", StringComparison.Ordinal),
        };
        fileSystem.AfterMove = (_, destination, _) =>
        {
            if (PathEquals(destination, targetPath))
            {
                // The publish committed another writer's publication as well as the boundary's,
                // so the settled workspace snapshot is no longer current; the cleanup's fresh
                // reload then races a second publication (the interceptor) and must refuse.
                LibraryArchiveMutationGate.MarkLibraryMutated(roots);
                interceptor.Enabled = true;
            }
        };
        IngestSetup setup = BuildIngestProcessor(
            db,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            fileSystem
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(interceptor.TriggerCount >= 1);
        Assert.True(File.Exists(upscaledSourcePath));
        Assert.True(File.Exists(targetPath));
        // Staging (+1), the external publication after the publish move (+1), the cleanup's
        // reload-race publication that made its fresh snapshot stale (+1) and the committed
        // IsUpscaled row save (+1). The cleanup itself refused and published nothing.
        Assert.Equal(beforeRegular + 4, MutationGateTestSupport.Version(notUpscaledRoot));
        Assert.Equal(beforeUpscaled + 5, MutationGateTestSupport.Version(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Chapter stored = await db
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DuplicateCleanup_WhenFreshSnapshotIsStale_RefusesWithoutExtraVersionBump()
    {
        // Direct cleanup acquisition with an empty workspace: the fresh library index load
        // captures the current version before querying MangaSeries, and the interceptor's
        // concurrent publication makes that freshly loaded snapshot stale. The cleanup must
        // refuse without publishing any version of its own or touching source/target.
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "stale-cleanup-direct";
        string notUpscaledRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(_tempRoot, name, "upscaled-ingest");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        string?[] roots = [notUpscaledRoot, upscaledRoot];

        var interceptor = new MutationGateTestSupport.LibraryVersionBumpInterceptor(
            () => LibraryArchiveMutationGate.MarkLibraryMutated(roots),
            command =>
                command.CommandText.Contains("MangaSeries", StringComparison.OrdinalIgnoreCase)
        );
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);

        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        string stagedPath = Path.Combine(upscaledRoot, "staged-copy.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        await CreateArchiveAsync(sourcePath, 2, ct);
        File.Copy(sourcePath, targetPath);
        File.Copy(sourcePath, stagedPath);
        IngestProcessor.SourceDuplicateSnapshot? snapshot =
            IngestProcessor.CaptureSourceDuplicateSnapshot(sourcePath, stagedPath);
        Assert.NotNull(snapshot);
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        byte[] targetBefore = await File.ReadAllBytesAsync(targetPath, ct);
        long beforeRegular = MutationGateTestSupport.Version(notUpscaledRoot);
        long beforeUpscaled = MutationGateTestSupport.Version(upscaledRoot);
        long beforeIngest = MutationGateTestSupport.Version(upscaledIngestRoot);

        IngestSetup setup = BuildIngestProcessor(
            db,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            new HookedFileSystem()
        );
        var workspace = new LibraryIndexWorkspace();
        interceptor.Enabled = true;

        await setup.Processor.RemoveVerifiedDuplicateIngestSourceAsync(
            library,
            sourcePath,
            targetPath,
            stagedPath,
            snapshot,
            "Chapter 1.cbz",
            upscaledIngestRoot,
            workspace,
            ct
        );

        Assert.True(interceptor.TriggerCount >= 1);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains(
                "could not acquire a validated library mutation session",
                StringComparison.Ordinal
            )
        );
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.Equal(targetBefore, await File.ReadAllBytesAsync(targetPath, ct));
        // Only the interceptor's concurrent publication advanced the library roots; the refused
        // cleanup published nothing and left the ingest root version untouched.
        Assert.Equal(beforeRegular + 1, MutationGateTestSupport.Version(notUpscaledRoot));
        Assert.Equal(beforeUpscaled + 1, MutationGateTestSupport.Version(upscaledRoot));
        Assert.Equal(beforeIngest, MutationGateTestSupport.Version(upscaledIngestRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledIngestRoot));
        File.Delete(stagedPath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_WhileLoaderLoadsAfterDatabaseCommit_InvalidatesCapturedSnapshotAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "placement-db-gap";
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        Directory.CreateDirectory(ingestRoot);
        Directory.CreateDirectory(regularRoot);
        await using TestDatabase database = TestDatabaseFactory.Create();
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        string unit = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, unit);
        string targetPath = Path.Combine(regularRoot, unit);
        await CreateArchiveAsync(sourcePath, 1, ct);

        var observer = new LibrarySaveGapObserver(database, () => library);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            observer
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem()
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);

        await setup
            .Processor.ProcessAsync(trackedLibrary, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Chapter stored = await db
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == trackedManga.Id, ct);
        OriginalArchiveIndex gapSnapshot = Assert.Single(observer.Snapshots);
        Assert.Contains(gapSnapshot.Entries, entry =>
            entry.ChapterId == stored.Id && PathEquals(entry.Path, targetPath)
        );
        GraphVersionAssertions.AssertSnapshotStale(gapSnapshot, targetPath);
        Assert.True(MutationGateTestSupport.Version(regularRoot) > versionBefore);
        await GraphVersionAssertions.AssertFreshIndexConsistentAsync(
            database,
            trackedLibrary,
            fresh =>
                fresh.Entries.Any(entry =>
                    entry.ChapterId == stored.Id && PathEquals(entry.Path, targetPath)
                ),
            ct
        );
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_MergeInfoCleanup_RunsGatedMarkedAndVersionsWithoutDeadlock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "merge-info-cleanup";
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        Directory.CreateDirectory(ingestRoot);
        Directory.CreateDirectory(regularRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);

        string unit = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, unit);
        string targetPath = Path.Combine(regularRoot, unit);
        await CreateArchiveAsync(sourcePath, 1, ct);
        string mergePayload = JsonSerializer.Serialize(
            new MergedChapterInfo { MergedChapterNumber = "1", OriginalParts = [] }
        );
        FoundChapter foundChapter = new(
            "Chapter 1.cbz",
            unit,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("Series", $"Merged Chapter __MERGE_INFO__{mergePayload}", "1")
        );
        var realMetadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        var observedMetadata = new ObservingMetadataHandlingService(
            realMetadata,
            targetPath,
            regularRoot
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            observedMetadata,
            foundChapter
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // The cleanup rewrite of the just-placed library archive happened inside the held
        // placement library session + chapter gate, before that session published its version.
        Assert.Equal(1, observedMetadata.TargetWriteCount);
        Assert.True(observedMetadata.TargetGateReferences >= 1);
        Assert.True(observedMetadata.TargetGateTracked);
        Assert.Equal(versionBefore, observedMetadata.TargetVersionDuringWrite);
        Assert.True(MutationGateTestSupport.Version(regularRoot) > versionBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));

        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        MergedChapterInfo persistedMergeInfo = await _dbContext
            .MergedChapterInfos.AsNoTracking()
            .SingleAsync(ct);
        Assert.Equal(stored.Id, persistedMergeInfo.ChapterId);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));

        ComicInfoReadResult cleaned = await realMetadata.ReadComicInfoAsync(targetPath);
        Assert.True(cleaned.HasComicInfo);
        Assert.DoesNotContain("__MERGE_INFO__", cleaned.Metadata.ChapterTitle ?? string.Empty);
        Assert.StartsWith("Merged Chapter", cleaned.Metadata.ChapterTitle ?? string.Empty);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_ImageFilter_SharesHeldSessionBatchWithoutDeadlockOrDoublePublication()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("placement-filter");
        long versionsBefore = MutationGateTestSupport.Version(regularRoot);
        string unit = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, unit);
        string targetPath = Path.Combine(regularRoot, unit);
        byte[] blocked = CreateValidImageBytes(2);
        byte[] keep = CreateValidImageBytes(1);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("blocked.jpg", blocked), ("keep.jpg", keep)],
            ct
        );
        library.FilteredImages.Add(
            new FilteredImage
            {
                Library = library,
                OriginalFileName = "blocked.jpg",
                ContentHash = Convert.ToHexString(MD5.HashData(blocked)).ToLowerInvariant(),
            }
        );
        await _dbContext.SaveChangesAsync(ct);

        var fileSystem = new HookedFileSystem();
        var targetWrites = new List<(long Version, bool GateTracked, int GateReferences)>();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, targetPath))
            {
                return;
            }

            lock (targetWrites)
            {
                targetWrites.Add(
                    (
                        MutationGateTestSupport.Version(regularRoot),
                        LibraryArchiveMutationGate.IsTracked(regularRoot),
                        LibraryArchiveMutationGate.ReferencesFor(regularRoot)
                    )
                );
            }
        };
        var imageFilter = new ImageFilterService(
            NullLogger<ImageFilterService>.Instance,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            fileSystem
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            fileSystem,
            imageFilterService: imageFilter
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // Placement move and the filter rewrite both target the just-placed archive under the same
        // held library session; neither re-acquires the library gate nor publishes a version early.
        Assert.Equal(2, targetWrites.Count);
        Assert.All(targetWrites, write =>
        {
            Assert.Equal(versionsBefore, write.Version);
            Assert.True(write.GateTracked);
            Assert.True(write.GateReferences >= 1);
        });
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.Equal(["ComicInfo.xml", "keep.jpg"], ReadArchiveEntryNames(targetPath));
        // One version for the shared placement + filter session, one for the final chapter-graph save.
        Assert.Equal(versionsBefore + 2, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(1, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_FilterMatchCounts_IncrementsOwnedFilterAndSetsLastMatchedAt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, _) = await SeedSingleOriginalLibraryAsync(
            "placement-filter-stats"
        );
        var filter = new FilteredImage
        {
            Library = library,
            OriginalFileName = "blocked.jpg",
            ContentHash = "blocked-content-hash",
        };
        library.FilteredImages.Add(filter);
        await _dbContext.SaveChangesAsync(ct);
        string sourcePath = Path.Combine(ingestRoot, "Series", "Chapter 1.cbz");
        await CreateArchiveAsync(sourcePath, 1, ct);
        var filterResult = new ImageFilterResult { FilteredCount = 3 };
        filterResult.FilterMatchCounts[filter] = 3;
        var imageFilter = Substitute.For<IImageFilterService>();
        imageFilter
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(filterResult));
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            imageFilterService: imageFilter
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(1, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        FilteredImage persisted = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Equal(3, persisted.OccurrenceCount);
        Assert.NotNull(persisted.LastMatchedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OriginalPlacement_FilterMatchCounts_IgnoresFilterNotOwnedByLibrary()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, _) = await SeedSingleOriginalLibraryAsync(
            "placement-filter-foreign"
        );
        var owned = new FilteredImage
        {
            Library = library,
            OriginalFileName = "owned.jpg",
            ContentHash = "owned-content-hash",
        };
        library.FilteredImages.Add(owned);
        await _dbContext.SaveChangesAsync(ct);
        string sourcePath = Path.Combine(ingestRoot, "Series", "Chapter 1.cbz");
        await CreateArchiveAsync(sourcePath, 1, ct);
        var foreign = new FilteredImage
        {
            Library = library,
            OriginalFileName = "foreign.jpg",
            ContentHash = "foreign-content-hash",
        };
        var filterResult = new ImageFilterResult { FilteredCount = 5 };
        filterResult.FilterMatchCounts[foreign] = 5;
        var imageFilter = Substitute.For<IImageFilterService>();
        imageFilter
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(filterResult));
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            imageFilterService: imageFilter
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        FilteredImage persisted = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == owned.Id, ct);
        Assert.Equal(0, persisted.OccurrenceCount);
        Assert.Null(persisted.LastMatchedAt);
        Assert.Equal(0, foreign.OccurrenceCount);
        Assert.Null(foreign.LastMatchedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngest_FilterMatchCounts_IncrementsOwnedFilterAndSetsLastMatchedAt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, _, _, _, _, string targetPath) =
            await SeedUpscaledOnlyLibraryAsync("upscaled-filter-stats");
        var filter = new FilteredImage
        {
            Library = library,
            OriginalFileName = "blocked.jpg",
            ContentHash = "blocked-content-hash",
        };
        library.FilteredImages.Add(filter);
        await _dbContext.SaveChangesAsync(ct);
        var filterResult = new ImageFilterResult { FilteredCount = 2 };
        filterResult.FilterMatchCounts[filter] = 2;
        var imageFilter = Substitute.For<IImageFilterService>();
        imageFilter
            .ApplyFiltersToChapterAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<IEnumerable<FilteredImage>>(),
                Arg.Any<ImageFilterLibraryMutationScope>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(filterResult));
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: library.IngestPaths.Single().Path,
            upscaledRoot: library.IngestPaths.Single().Path,
            isUpscaled: true,
            new HookedFileSystem(),
            imageFilterService: imageFilter
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.True(File.Exists(targetPath));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        FilteredImage persisted = await verify
            .FilteredImages.AsNoTracking()
            .SingleAsync(f => f.Id == filter.Id, ct);
        Assert.Equal(2, persisted.OccurrenceCount);
        Assert.NotNull(persisted.LastMatchedAt);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestFilter_WhenSourceIsInsideLibraryRoot_IsGatedUnderLibrarySession()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "upscaled-filter-inside-root";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(regularRoot, "upscaled-ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        byte[] blocked = CreateValidImageBytes(2);
        byte[] keep = CreateValidImageBytes(1);
        library.FilteredImages.Add(
            new FilteredImage
            {
                Library = library,
                OriginalFileName = "blocked.jpg",
                ContentHash = Convert.ToHexString(MD5.HashData(blocked)).ToLowerInvariant(),
            }
        );
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        await CreateArchiveAsync(Path.Combine(regularRoot, relative), 1, ct);
        string upscaledSourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveWithEntriesAsync(
            upscaledSourcePath,
            [("blocked.jpg", blocked), ("keep.jpg", keep)],
            ct
        );
        long regularBefore = MutationGateTestSupport.Version(regularRoot);
        long upscaledBefore = MutationGateTestSupport.Version(upscaledRoot);

        var fileSystem = new HookedFileSystem();
        var sourceFilterWrites = new List<(long RegularVersion, bool GateTracked)>();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, upscaledSourcePath))
            {
                return;
            }

            lock (sourceFilterWrites)
            {
                sourceFilterWrites.Add(
                    (
                        MutationGateTestSupport.Version(regularRoot),
                        LibraryArchiveMutationGate.IsTracked(regularRoot)
                    )
                );
            }
        };
        var imageFilter = new ImageFilterService(
            NullLogger<ImageFilterService>.Instance,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            fileSystem
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            fileSystem,
            imageFilterService: imageFilter
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        (long RegularVersion, bool GateTracked) filterWrite = Assert.Single(sourceFilterWrites);
        Assert.Equal(regularBefore, filterWrite.RegularVersion);
        Assert.True(filterWrite.GateTracked);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(upscaledSourcePath));
        Assert.Equal(["keep.jpg"], ReadArchiveEntryNames(targetPath));
        Assert.True(MutationGateTestSupport.Version(regularRoot) > regularBefore);
        Assert.True(MutationGateTestSupport.Version(upscaledRoot) > upscaledBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestFilter_WhenSourceIsOutsideLibraryRoots_RemainsUngatedIngestScratch()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            string upscaledIngestRoot,
            string upscaledRoot,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("upscaled-filter-outside-root");
        byte[] blocked = CreateValidImageBytes(2);
        byte[] keep = CreateValidImageBytes(1);
        File.Delete(upscaledSourcePath);
        await CreateArchiveWithEntriesAsync(
            upscaledSourcePath,
            [("blocked.jpg", blocked), ("keep.jpg", keep)],
            ct
        );
        library.FilteredImages.Add(
            new FilteredImage
            {
                Library = library,
                OriginalFileName = "blocked.jpg",
                ContentHash = Convert.ToHexString(MD5.HashData(blocked)).ToLowerInvariant(),
            }
        );
        await _dbContext.SaveChangesAsync(ct);

        var fileSystem = new HookedFileSystem();
        var sourceFilterWrites = new List<(bool RegularGateTracked, bool UpscaledGateTracked)>();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, upscaledSourcePath))
            {
                return;
            }

            lock (sourceFilterWrites)
            {
                sourceFilterWrites.Add(
                    (
                        LibraryArchiveMutationGate.IsTracked(regularRoot),
                        LibraryArchiveMutationGate.IsTracked(upscaledRoot)
                    )
                );
            }
        };
        var imageFilter = new ImageFilterService(
            NullLogger<ImageFilterService>.Instance,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            fileSystem
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            fileSystem,
            imageFilterService: imageFilter
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        (bool RegularGateTracked, bool UpscaledGateTracked) filterWrite = Assert.Single(
            sourceFilterWrites
        );
        Assert.False(filterWrite.RegularGateTracked);
        Assert.False(filterWrite.UpscaledGateTracked);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(upscaledSourcePath));
        Assert.Equal(["keep.jpg"], ReadArchiveEntryNames(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_NormalFolderConversionAndMetadata_AreGatedAndVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "nested-normal-folder";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(regularRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);

        string relativeFolder = Path.Combine("Series", "Chapter 1");
        string folderPath = Path.Combine(ingestRoot, relativeFolder);
        Directory.CreateDirectory(folderPath);
        await File.WriteAllBytesAsync(
            Path.Combine(folderPath, "001.jpg"),
            CreateValidImageBytes(1),
            ct
        );
        string convertedPath = folderPath + ".cbz";
        string targetPath = Path.Combine(
            regularRoot,
            ChapterArchivePath.Relative("Series", "Chapter 1.cbz")
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        var writes = new List<(long Version, bool GateTracked)>();
        var fileSystem = new HookedFileSystem();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, convertedPath))
            {
                return;
            }

            lock (writes)
            {
                writes.Add(
                    (
                        MutationGateTestSupport.Version(regularRoot),
                        LibraryArchiveMutationGate.IsTracked(regularRoot)
                    )
                );
            }
        };
        FoundChapter folderChapter = new(
            "Chapter 1.cbz",
            relativeFolder,
            ChapterStorageType.Folder,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            fileSystem,
            foundChapter: folderChapter,
            cbzConverter: CreateRealCbzConverter(fileSystem)
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // The conversion commit and the metadata rewrite both write the converted archive; the
        // no-op extension fix runs under the gate but must not publish another version.
        Assert.Equal(2, writes.Count);
        Assert.All(writes, write => Assert.True(write.GateTracked));
        Assert.Equal(versionBefore, writes[0].Version);
        Assert.Equal(versionBefore + 1, writes[1].Version);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(convertedPath));
        Assert.Equal(versionBefore + 4, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(1, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_NormalExtensionFix_IsGatedAndVersionsWhenItRewrites()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "nested-normal-extfix";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(regularRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.png", CreateValidImageBytes(1))],
            ct
        );
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        await metadata.WriteComicInfoAsync(
            sourcePath,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        var sourceWrites = new List<(long Version, bool GateTracked)>();
        var placementWrites = new List<(long Version, bool GateTracked)>();
        var fileSystem = new HookedFileSystem();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (PathEquals(destination, sourcePath))
            {
                lock (sourceWrites)
                {
                    sourceWrites.Add(
                        (
                            MutationGateTestSupport.Version(regularRoot),
                            LibraryArchiveMutationGate.IsTracked(regularRoot)
                        )
                    );
                }
            }
            else if (PathEquals(destination, targetPath))
            {
                lock (placementWrites)
                {
                    placementWrites.Add(
                        (
                            MutationGateTestSupport.Version(regularRoot),
                            LibraryArchiveMutationGate.IsTracked(regularRoot)
                        )
                    );
                }
            }
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            fileSystem,
            cbzConverter: CreateRealCbzConverter(fileSystem)
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        (long Version, bool GateTracked) fixWrite = Assert.Single(sourceWrites);
        Assert.True(fixWrite.GateTracked);
        Assert.Equal(versionBefore, fixWrite.Version);
        (long Version, bool GateTracked) placementWrite = Assert.Single(placementWrites);
        Assert.True(placementWrite.GateTracked);
        Assert.Equal(versionBefore + 1, placementWrite.Version);
        Assert.True(MutationGateTestSupport.Version(regularRoot) > versionBefore + 1);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(["001.jpg", "ComicInfo.xml"], ReadArchiveEntryNames(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_NormalMetadata_WhenProtectedOriginalRefused_PreservesArchiveAndDoesNotBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "nested-normal-refusal";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(regularRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var protectedChapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("ingest", "Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(protectedChapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(protectedChapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveAsync(sourcePath, 1, ct);
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem()
        );
        string? observedTemp = null;
        var stagingContexts = new List<IngestProcessor.IngestSourceStagingContext>();
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                stagingContexts.Add(context);
                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                Assert.True(ChapterArchiveWriteGate.ReferencesFor(context.CandidatePath) >= 1);
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
            })
        )
        {
            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.NotEmpty(stagingContexts);
        Assert.All(stagingContexts, context =>
            Assert.Equal(IngestProcessor.IngestSourceStagingOutcome.Staged, context.Outcome)
        );
        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(["001.jpg"], ReadArchiveEntryNames(sourcePath));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains("Refusing ingest source preparation", StringComparison.Ordinal)
        );
        AssertNoStagingTempFiles(Path.GetDirectoryName(sourcePath)!);
        Assert.Equal(1, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestSourcePrep_WhenNestedUnderLibraryRoot_IsGatedAndVersions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "nested-upscaled-prep";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(regularRoot, "upscaled-ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string regularPath = Path.Combine(regularRoot, relative);
        string sourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveAsync(regularPath, 1, ct);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.png", CreateValidImageBytes(2))],
            ct
        );
        long regularBefore = MutationGateTestSupport.Version(regularRoot);
        long upscaledBefore = MutationGateTestSupport.Version(upscaledRoot);
        var sourceWrites = new List<(long RegularVersion, bool GateTracked)>();
        var fileSystem = new HookedFileSystem();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, sourcePath))
            {
                return;
            }

            lock (sourceWrites)
            {
                sourceWrites.Add(
                    (
                        MutationGateTestSupport.Version(regularRoot),
                        LibraryArchiveMutationGate.IsTracked(regularRoot)
                    )
                );
            }
        };
        FoundChapter foundChapter = new(
            "Chapter 1.cbz",
            relative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("WrongSeries", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            fileSystem,
            foundChapter: foundChapter,
            cbzConverter: CreateRealCbzConverter(fileSystem)
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(2, sourceWrites.Count);
        Assert.All(sourceWrites, write => Assert.True(write.GateTracked));
        Assert.Equal(regularBefore, sourceWrites[0].RegularVersion);
        Assert.Equal(regularBefore + 1, sourceWrites[1].RegularVersion);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.Equal(["001.jpg", "ComicInfo.xml"], ReadArchiveEntryNames(targetPath));
        Assert.True(MutationGateTestSupport.Version(regularRoot) > regularBefore + 1);
        Assert.True(MutationGateTestSupport.Version(upscaledRoot) > upscaledBefore);
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id, ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaledIngestSourcePrep_WhenProtectedOriginalRefused_PreservesArchiveAndDoesNotBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "nested-upscaled-refusal";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(regularRoot, "upscaled-ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        var protectedChapter = new Chapter
        {
            FileName = "Protected Source.cbz",
            RelativePath = Path.Combine("upscaled-ingest", "Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        manga.Chapters.Add(protectedChapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        _dbContext.Chapters.Add(protectedChapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        await CreateArchiveAsync(Path.Combine(regularRoot, relative), 1, ct);
        string sourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.png", CreateValidImageBytes(2))],
            ct
        );
        long regularBefore = MutationGateTestSupport.Version(regularRoot);
        long upscaledBefore = MutationGateTestSupport.Version(upscaledRoot);
        FoundChapter foundChapter = new(
            "Chapter 1.cbz",
            relative,
            ChapterStorageType.Cbz,
            new ExtractedMetadata("WrongSeries", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            new HookedFileSystem(),
            foundChapter: foundChapter,
            cbzConverter: CreateRealCbzConverter(new GenericFileSystem())
        );
        string? observedTemp = null;
        var stagingContexts = new List<IngestProcessor.IngestSourceStagingContext>();
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                stagingContexts.Add(context);
                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
            })
        )
        {
            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.NotEmpty(stagingContexts);
        Assert.All(stagingContexts, context =>
            Assert.Equal(IngestProcessor.IngestSourceStagingOutcome.Staged, context.Outcome)
        );
        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(["001.png"], ReadArchiveEntryNames(sourcePath));
        Assert.Equal(regularBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.Equal(upscaledBefore, MutationGateTestSupport.Version(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains("Refusing ingest source preparation", StringComparison.Ordinal)
        );
        AssertNoStagingTempFiles(Path.GetDirectoryName(sourcePath)!);
        Chapter stored = await _dbContext
            .Chapters.AsNoTracking()
            .SingleAsync(c => c.MangaId == manga.Id && c.FileName == "Chapter 1.cbz", ct);
        Assert.False(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OutsideLibraryRoot_NormalSourcePrep_RemainsUngated()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("outside-normal-prep");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.png", CreateValidImageBytes(1))],
            ct
        );
        var sourceWrites = new List<bool>();
        var fileSystem = new HookedFileSystem();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, sourcePath))
            {
                return;
            }

            lock (sourceWrites)
            {
                sourceWrites.Add(LibraryArchiveMutationGate.IsTracked(regularRoot));
            }
        };
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            fileSystem,
            cbzConverter: CreateRealCbzConverter(fileSystem)
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // Metadata creation and the extension fix rewrite the ingest-scratch archive outside every
        // library root, so neither takes the library gate.
        Assert.Equal(2, sourceWrites.Count);
        Assert.All(sourceWrites, tracked => Assert.False(tracked));
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(["001.jpg", "ComicInfo.xml"], ReadArchiveEntryNames(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OutsideLibraryRoot_UpscaledSourcePrep_RemainsUngated()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            Library library,
            Manga manga,
            string regularRoot,
            string upscaledIngestRoot,
            string upscaledRoot,
            string upscaledSourcePath,
            string targetPath
        ) = await SeedUpscaledOnlyLibraryAsync("outside-upscaled-prep");
        File.Delete(upscaledSourcePath);
        await CreateArchiveWithEntriesAsync(
            upscaledSourcePath,
            [("001.png", CreateValidImageBytes(2))],
            ct
        );
        var sourceWrites = new List<(bool RegularGateTracked, bool UpscaledGateTracked)>();
        var fileSystem = new HookedFileSystem();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (!PathEquals(destination, upscaledSourcePath))
            {
                return;
            }

            lock (sourceWrites)
            {
                sourceWrites.Add(
                    (
                        LibraryArchiveMutationGate.IsTracked(regularRoot),
                        LibraryArchiveMutationGate.IsTracked(upscaledRoot)
                    )
                );
            }
        };
        FoundChapter foundChapter = new(
            "Chapter 1.cbz",
            Path.Combine("Series", "Chapter 1.cbz"),
            ChapterStorageType.Cbz,
            new ExtractedMetadata("WrongSeries", "Chapter 1", "1")
        );
        IngestSetup setup = BuildIngestProcessor(
            _dbContext,
            library,
            manga,
            ingestRoot: upscaledIngestRoot,
            upscaledRoot: upscaledIngestRoot,
            isUpscaled: true,
            fileSystem,
            foundChapter: foundChapter,
            cbzConverter: CreateRealCbzConverter(fileSystem)
        );

        await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(2, sourceWrites.Count);
        Assert.All(sourceWrites, write =>
        {
            Assert.False(write.RegularGateTracked);
            Assert.False(write.UpscaledGateTracked);
        });
        Assert.False(File.Exists(upscaledSourcePath));
        Assert.True(File.Exists(targetPath));
        Assert.Equal(["001.jpg", "ComicInfo.xml"], ReadArchiveEntryNames(targetPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_MultipleChapters_LoadsLibraryIndexOncePerOperation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "nested-load-count";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(regularRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(ingestRoot);
        await using TestDatabase database = TestDatabaseFactory.Create();
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        const int chapterCount = 3;
        var foundChapters = new List<FoundChapter>();
        for (int i = 1; i <= chapterCount; i++)
        {
            string relative = Path.Combine("Series", $"Chapter {i}.cbz");
            await CreateArchiveWithEntriesAsync(
                Path.Combine(ingestRoot, relative),
                [("001.jpg", CreateValidImageBytes(i))],
                ct
            );
            foundChapters.Add(
                new(
                    $"Chapter {i}.cbz",
                    relative,
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", $"Chapter {i}", $"{i}")
                )
            );
        }

        var indexLoads = new IndexQueryCountingInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            indexLoads
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            foundChapters: foundChapters
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);

        await setup
            .Processor.ProcessAsync(trackedLibrary, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        for (int i = 1; i <= chapterCount; i++)
        {
            string relative = Path.Combine("Series", $"Chapter {i}.cbz");
            Assert.True(File.Exists(Path.Combine(regularRoot, relative)));
            Assert.False(File.Exists(Path.Combine(ingestRoot, relative)));
        }

        Assert.Equal(
            chapterCount,
            await db.Chapters.CountAsync(c => c.MangaId == trackedManga.Id, ct)
        );
        // One metadata rewrite, one placement and one empty-directory cleanup publication per
        // chapter/step plus the committed chapter-graph save: step/batch version semantics unchanged.
        Assert.Equal(
            versionBefore + chapterCount * 2 + 2,
            MutationGateTestSupport.Version(regularRoot)
        );
        // The workspace serves every chapter's source preparation and placement sessions from one
        // validated snapshot: 1 load for the sweep, plus the deliberate fail-closed reload after
        // the committed chapter-graph save drops the pre-save snapshot for empty-directory cleanup.
        // Without the workspace each chapter paid one full load per source-prep/placement step.
        Assert.Equal(2, indexLoads.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_UnexpectedVersionAdvance_DropsSnapshotAndReloadsFailClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "nested-unexpected-advance";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(regularRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(ingestRoot);
        await using TestDatabase database = TestDatabaseFactory.Create();
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        const int chapterCount = 2;
        var foundChapters = new List<FoundChapter>();
        for (int i = 1; i <= chapterCount; i++)
        {
            string relative = Path.Combine("Series", $"Chapter {i}.cbz");
            await CreateArchiveWithEntriesAsync(
                Path.Combine(ingestRoot, relative),
                [("001.jpg", CreateValidImageBytes(i))],
                ct
            );
            foundChapters.Add(
                new(
                    $"Chapter {i}.cbz",
                    relative,
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", $"Chapter {i}", $"{i}")
                )
            );
        }

        var indexLoads = new IndexQueryCountingInterceptor();
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            indexLoads
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .FirstAsync(m => m.Id == manga.Id, ct);

        string firstTargetPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        int externalBumps = 0;
        var fileSystem = new HookedFileSystem();
        fileSystem.BeforeMove = (_, destination, _) =>
        {
            if (PathEquals(destination, firstTargetPath))
            {
                // Simulate another writer publishing between the snapshot capture and this
                // placement's own publication: settlement must drop the snapshot.
                LibraryArchiveMutationGate.MarkLibraryMutated([regularRoot]);
                externalBumps++;
            }
        };
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            fileSystem,
            foundChapters: foundChapters
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);

        await setup
            .Processor.ProcessAsync(trackedLibrary, ct)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(1, externalBumps);
        for (int i = 1; i <= chapterCount; i++)
        {
            Assert.True(File.Exists(Path.Combine(regularRoot, "Series", $"Chapter {i}.cbz")));
            Assert.False(File.Exists(Path.Combine(ingestRoot, "Series", $"Chapter {i}.cbz")));
        }

        // 1 initial load, 1 fail-closed reload after the unexpected advance dropped the slot,
        // and the deliberate reload for post-save empty-directory cleanup.
        Assert.Equal(3, indexLoads.Count);
        Assert.Contains(setup.Logger.Entries, entry =>
            entry.Message.Contains("could not be settled", StringComparison.Ordinal)
        );
        Assert.Equal(
            versionBefore + chapterCount * 2 + 3,
            MutationGateTestSupport.Version(regularRoot)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_SourcePrepStaging_UsesChapterGateOnlyAndPublishesExactVersions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedNestedStagingLibraryAsync("staging-gate-order");
        string relativeFolder = Path.Combine("Series", "Chapter 1");
        string folderPath = Path.Combine(ingestRoot, relativeFolder);
        Directory.CreateDirectory(folderPath);
        await File.WriteAllBytesAsync(
            Path.Combine(folderPath, "001.jpg"),
            CreateValidImageBytes(1),
            ct
        );
        string convertedPath = folderPath + ".cbz";
        string targetPath = Path.Combine(
            regularRoot,
            ChapterArchivePath.Relative("Series", "Chapter 1.cbz")
        );

        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        var stagingContexts = new List<IngestProcessor.IngestSourceStagingContext>();
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                stagingContexts.Add(context);
                Assert.True(ChapterArchiveWriteGate.ReferencesFor(context.CandidatePath) >= 1);
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
                Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
                Assert.NotNull(context.StagedTempPath);
                Assert.True(File.Exists(context.StagedTempPath));
            })
        )
        {
            var fileSystem = new HookedFileSystem();
            FoundChapter folderChapter = new(
                "Chapter 1.cbz",
                relativeFolder,
                ChapterStorageType.Folder,
                new ExtractedMetadata("Series", "Chapter 1", "1")
            );
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot,
                upscaledRoot: null,
                isUpscaled: false,
                fileSystem,
                foundChapter: folderChapter,
                cbzConverter: CreateRealCbzConverter(fileSystem)
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.Equal(2, stagingContexts.Count);
        IngestProcessor.IngestSourceStagingContext conversion = Assert.Single(
            stagingContexts,
            context => context.Operation.Contains("convert folder", StringComparison.Ordinal)
        );
        IngestProcessor.IngestSourceStagingContext metadata = Assert.Single(
            stagingContexts,
            context => context.Operation.Contains("write metadata", StringComparison.Ordinal)
        );
        Assert.Equal(convertedPath, conversion.CandidatePath);
        Assert.Equal(IngestProcessor.IngestSourceStagingOutcome.Staged, conversion.Outcome);
        Assert.Equal(0, conversion.OwnerChapterId);
        Assert.Equal(convertedPath, metadata.CandidatePath);
        Assert.Equal(IngestProcessor.IngestSourceStagingOutcome.Staged, metadata.Outcome);
        Assert.Equal(0, metadata.OwnerChapterId);
        Assert.NotNull(conversion.StagedTempPath);
        Assert.NotNull(metadata.StagedTempPath);
        Assert.False(File.Exists(conversion.StagedTempPath));
        Assert.False(File.Exists(metadata.StagedTempPath));
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(convertedPath));
        Assert.Equal(versionBefore + 4, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        AssertNoStagingTempFiles(Path.GetDirectoryName(convertedPath)!);
        Assert.Equal(1, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_FolderConversion_TargetSwappedAfterStaging_RefusesWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedNestedStagingLibraryAsync("staging-swap-folder");
        string relativeFolder = Path.Combine("Series", "Chapter 1");
        string folderPath = Path.Combine(ingestRoot, relativeFolder);
        Directory.CreateDirectory(folderPath);
        await File.WriteAllBytesAsync(
            Path.Combine(folderPath, "001.jpg"),
            CreateValidImageBytes(1),
            ct
        );
        string convertedPath = folderPath + ".cbz";
        string targetPath = Path.Combine(
            regularRoot,
            ChapterArchivePath.Relative("Series", "Chapter 1.cbz")
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        byte[] externalBytes = [9, 8, 7, 6, 5];
        string? observedTemp = null;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                if (!context.Operation.Contains("convert folder", StringComparison.Ordinal))
                {
                    return;
                }

                Assert.True(ChapterArchiveWriteGate.ReferencesFor(context.CandidatePath) >= 1);
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                Assert.False(File.Exists(convertedPath));
                File.WriteAllBytes(convertedPath, externalBytes);
            })
        )
        {
            var fileSystem = new HookedFileSystem();
            FoundChapter folderChapter = new(
                "Chapter 1.cbz",
                relativeFolder,
                ChapterStorageType.Folder,
                new ExtractedMetadata("Series", "Chapter 1", "1")
            );
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot,
                upscaledRoot: null,
                isUpscaled: false,
                fileSystem,
                foundChapter: folderChapter,
                cbzConverter: CreateRealCbzConverter(fileSystem)
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.True(Directory.Exists(folderPath));
        Assert.True(File.Exists(Path.Combine(folderPath, "001.jpg")));
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(convertedPath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(0, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        AssertNoStagingTempFiles(Path.GetDirectoryName(convertedPath)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_MetadataStaging_TargetSwappedAfterStaging_RefusesWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedNestedStagingLibraryAsync("staging-swap-metadata");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.jpg", CreateValidImageBytes(1))],
            ct
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        byte[] externalBytes = [4, 3, 2, 1];
        string? observedTemp = null;
        int hookCalls = 0;
        var fileSystem = new HookedFileSystem();
        string? logHasRefusal = null;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                if (
                    !context.Operation.Contains(
                        "write metadata for ingest",
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                hookCalls++;
                Assert.True(ChapterArchiveWriteGate.ReferencesFor(context.CandidatePath) >= 1);
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                Assert.True(File.Exists(sourcePath));
                File.WriteAllBytes(sourcePath, externalBytes);
            })
        )
        {
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot,
                upscaledRoot: null,
                isUpscaled: false,
                fileSystem
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            logHasRefusal = setup.Logger.Entries.Any(entry =>
                entry.Message.Contains(
                    "changed between staging and publishing",
                    StringComparison.Ordinal
                )
            )
                ? "yes"
                : "no";
        }

        Assert.Equal(1, hookCalls);
        Assert.Equal("yes", logHasRefusal);
        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(0, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        AssertNoStagingTempFiles(Path.GetDirectoryName(sourcePath)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_ExtensionFixStaging_TargetSwappedAfterStaging_RefusesWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedNestedStagingLibraryAsync("staging-swap-extfix");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.png", CreateValidImageBytes(1))],
            ct
        );
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        await metadata.WriteComicInfoAsync(
            sourcePath,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );

        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        byte[] externalBytes = [7, 7, 7];
        string? observedTemp = null;
        int hookCalls = 0;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                if (
                    !context.Operation.Contains(
                        "fix image extensions for ingest",
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                hookCalls++;
                Assert.True(ChapterArchiveWriteGate.ReferencesFor(context.CandidatePath) >= 1);
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                File.WriteAllBytes(sourcePath, externalBytes);
            })
        )
        {
            var fileSystem = new HookedFileSystem();
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot,
                upscaledRoot: null,
                isUpscaled: false,
                fileSystem,
                cbzConverter: CreateRealCbzConverter(fileSystem)
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.Equal(1, hookCalls);
        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(0, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        AssertNoStagingTempFiles(Path.GetDirectoryName(sourcePath)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_UpscaledMetadataStaging_TargetSwappedAfterStaging_RefusesWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "staging-swap-upscaled-metadata";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(regularRoot, "upscaled-ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        await CreateArchiveAsync(Path.Combine(regularRoot, relative), 1, ct);
        string sourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.png", CreateValidImageBytes(2))],
            ct
        );
        long regularBefore = MutationGateTestSupport.Version(regularRoot);
        long upscaledBefore = MutationGateTestSupport.Version(upscaledRoot);
        byte[] externalBytes = [6, 6, 6];
        string? observedTemp = null;
        int hookCalls = 0;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                if (
                    !context.Operation.Contains(
                        "write metadata for upscaled",
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                hookCalls++;
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                File.WriteAllBytes(sourcePath, externalBytes);
            })
        )
        {
            var fileSystem = new HookedFileSystem();
            FoundChapter foundChapter = new(
                "Chapter 1.cbz",
                relative,
                ChapterStorageType.Cbz,
                new ExtractedMetadata("WrongSeries", "Chapter 1", "1")
            );
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot: upscaledIngestRoot,
                upscaledRoot: upscaledIngestRoot,
                isUpscaled: true,
                fileSystem,
                foundChapter: foundChapter,
                cbzConverter: CreateRealCbzConverter(fileSystem)
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.Equal(1, hookCalls);
        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(regularBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.Equal(upscaledBefore, MutationGateTestSupport.Version(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        AssertNoStagingTempFiles(Path.GetDirectoryName(sourcePath)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_UpscaledExtensionFixStaging_TargetSwappedAfterStaging_RefusesWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "staging-swap-upscaled-extfix";
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(regularRoot, "upscaled-ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        await CreateArchiveAsync(Path.Combine(regularRoot, relative), 1, ct);
        string sourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.png", CreateValidImageBytes(2))],
            ct
        );
        long regularBefore = MutationGateTestSupport.Version(regularRoot);
        long upscaledBefore = MutationGateTestSupport.Version(upscaledRoot);
        byte[] externalBytes = [5, 5, 5];
        string? observedTemp = null;
        int hookCalls = 0;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                if (
                    !context.Operation.Contains(
                        "fix image extensions for upscaled",
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                hookCalls++;
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(regularRoot));
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                File.WriteAllBytes(sourcePath, externalBytes);
            })
        )
        {
            var fileSystem = new HookedFileSystem();
            FoundChapter foundChapter = new(
                "Chapter 1.cbz",
                relative,
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Series", "Chapter 1", "1")
            );
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot: upscaledIngestRoot,
                upscaledRoot: upscaledIngestRoot,
                isUpscaled: true,
                fileSystem,
                foundChapter: foundChapter,
                cbzConverter: CreateRealCbzConverter(fileSystem)
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.Equal(1, hookCalls);
        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(regularBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.Equal(upscaledBefore, MutationGateTestSupport.Version(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        AssertNoStagingTempFiles(Path.GetDirectoryName(sourcePath)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_CancellationDuringStaging_CleansTempAndBumpsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedNestedStagingLibraryAsync("staging-cancel");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.jpg", CreateValidImageBytes(1))],
            ct
        );
        byte[] sourceBefore = await File.ReadAllBytesAsync(sourcePath, ct);
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string? observedTemp = null;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                if (
                    !context.Operation.Contains(
                        "write metadata for ingest",
                        StringComparison.Ordinal
                    )
                )
                {
                    return;
                }

                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                cts.Cancel();
            })
        )
        {
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot,
                upscaledRoot: null,
                isUpscaled: false,
                new HookedFileSystem()
            );

            try
            {
                await setup
                    .Processor.ProcessAsync(library, cts.Token)
                    .WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException)
            {
                // Expected once the canceled sweep unwinds.
            }
        }

        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(sourcePath, ct));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(0, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        AssertNoStagingTempFiles(Path.GetDirectoryName(sourcePath)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_StagingFailure_CleansTempAndBumpsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedNestedStagingLibraryAsync("staging-failure");
        string relativeFolder = Path.Combine("Series", "Chapter 1");
        string folderPath = Path.Combine(ingestRoot, relativeFolder);
        Directory.CreateDirectory(folderPath);
        await File.WriteAllBytesAsync(
            Path.Combine(folderPath, "001.jpg"),
            CreateValidImageBytes(1),
            ct
        );
        string convertedPath = folderPath + ".cbz";
        string targetPath = Path.Combine(
            regularRoot,
            ChapterArchivePath.Relative("Series", "Chapter 1.cbz")
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        string? observedTemp = null;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(context =>
            {
                if (!context.Operation.Contains("convert folder", StringComparison.Ordinal))
                {
                    return;
                }

                observedTemp = context.StagedTempPath;
                Assert.NotNull(observedTemp);
                Assert.True(File.Exists(observedTemp));
                throw new InvalidOperationException("injected staging failure");
            })
        )
        {
            var fileSystem = new HookedFileSystem();
            FoundChapter folderChapter = new(
                "Chapter 1.cbz",
                relativeFolder,
                ChapterStorageType.Folder,
                new ExtractedMetadata("Series", "Chapter 1", "1")
            );
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot,
                upscaledRoot: null,
                isUpscaled: false,
                fileSystem,
                foundChapter: folderChapter,
                cbzConverter: CreateRealCbzConverter(fileSystem)
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.NotNull(observedTemp);
        Assert.False(File.Exists(observedTemp));
        Assert.True(Directory.Exists(folderPath));
        Assert.True(File.Exists(Path.Combine(folderPath, "001.jpg")));
        Assert.False(File.Exists(convertedPath));
        Assert.False(File.Exists(targetPath));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(0, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        AssertNoStagingTempFiles(Path.GetDirectoryName(convertedPath)!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task NestedIngestRoot_NoOpMetadataAndExtensionFix_SkipSourcePrepSessions()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedNestedStagingLibraryAsync("staging-noop");
        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string sourcePath = Path.Combine(ingestRoot, relative);
        string targetPath = Path.Combine(regularRoot, relative);
        await CreateArchiveWithEntriesAsync(
            sourcePath,
            [("001.jpg", CreateValidImageBytes(1))],
            ct
        );
        var metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        await metadata.WriteComicInfoAsync(
            sourcePath,
            new ExtractedMetadata("Series", "Chapter 1", "1")
        );
        long versionBefore = MutationGateTestSupport.Version(regularRoot);
        int hookCalls = 0;
        using (
            IngestProcessor.BeginAfterStagingHookForTest(_ => Interlocked.Increment(ref hookCalls))
        )
        {
            var fileSystem = new HookedFileSystem();
            IngestSetup setup = BuildIngestProcessor(
                _dbContext,
                library,
                manga,
                ingestRoot,
                upscaledRoot: null,
                isUpscaled: false,
                fileSystem,
                cbzConverter: CreateRealCbzConverter(fileSystem)
            );

            await setup.Processor.ProcessAsync(library, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        Assert.Equal(0, hookCalls);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(sourcePath));
        Assert.Equal(["001.jpg", "ComicInfo.xml"], ReadArchiveEntryNames(targetPath));
        // Placement, committed chapter-graph save and the empty ingest subfolder cleanup.
        Assert.Equal(versionBefore + 3, MutationGateTestSupport.Version(regularRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
        Assert.Equal(1, await _dbContext.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletePendingIngestPartFiles_BatchLoadsIndexOnce_ReusesSlot_AndPublishesPerDeletion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            TestDatabase database,
            ApplicationDbContext db,
            Library trackedLibrary,
            Manga trackedManga,
            string regularRoot,
            string ingestRoot,
            IndexQueryCountingInterceptor indexLoads,
            IngestSetup setup
        ) = await CreateDeletePendingHarnessAsync("delete-pending-reuse", ct);
        await using (database)
        {
            var workspace = new LibraryIndexWorkspace();
            string part1 = Path.Combine(ingestRoot, "Series", "Chapter 1.1.cbz");
            string part2 = Path.Combine(ingestRoot, "Series", "Chapter 1.2.cbz");
            await CreateArchiveAsync(part1, 1, ct);
            await CreateArchiveAsync(part2, 2, ct);
            long regularBefore = MutationGateTestSupport.Version(regularRoot);
            long ingestBefore = MutationGateTestSupport.Version(ingestRoot);
            var firstBatch = new List<IngestProcessor.PendingIngestPartDeletion>
            {
                new(ingestRoot, Path.Combine("Series", "Chapter 1.1.cbz"), "Chapter 1.1.cbz"),
                new(ingestRoot, Path.Combine("Series", "Chapter 1.2.cbz"), "Chapter 1.2.cbz"),
            };

            await setup.Processor.DeletePendingIngestPartFilesAsync(
                firstBatch,
                trackedLibrary,
                workspace,
                ct
            );

            Assert.False(File.Exists(part1));
            Assert.False(File.Exists(part2));
            Assert.Equal(1, indexLoads.Count);
            Assert.Equal(regularBefore + 1, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBefore + 1, MutationGateTestSupport.Version(ingestRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(ingestRoot));

            string part3 = Path.Combine(ingestRoot, "Series", "Chapter 1.3.cbz");
            await CreateArchiveAsync(part3, 3, ct);
            long regularBeforeSecond = MutationGateTestSupport.Version(regularRoot);
            long ingestBeforeSecond = MutationGateTestSupport.Version(ingestRoot);
            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [new(ingestRoot, Path.Combine("Series", "Chapter 1.3.cbz"), "Chapter 1.3.cbz")],
                trackedLibrary,
                workspace,
                ct
            );

            Assert.False(File.Exists(part3));
            Assert.Equal(1, indexLoads.Count);
            Assert.Equal(regularBeforeSecond + 1, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBeforeSecond + 1, MutationGateTestSupport.Version(ingestRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(ingestRoot));
            await db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletePendingIngestPartFiles_StaleSnapshotReloadsFailClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            TestDatabase database,
            ApplicationDbContext db,
            Library trackedLibrary,
            Manga trackedManga,
            string regularRoot,
            string ingestRoot,
            IndexQueryCountingInterceptor indexLoads,
            IngestSetup setup
        ) = await CreateDeletePendingHarnessAsync("delete-pending-stale", ct);
        await using (database)
        {
            var workspace = new LibraryIndexWorkspace();
            string part1 = Path.Combine(ingestRoot, "Series", "Chapter 1.1.cbz");
            await CreateArchiveAsync(part1, 1, ct);
            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [new(ingestRoot, Path.Combine("Series", "Chapter 1.1.cbz"), "Chapter 1.1.cbz")],
                trackedLibrary,
                workspace,
                ct
            );
            Assert.False(File.Exists(part1));
            Assert.Equal(1, indexLoads.Count);

            LibraryArchiveMutationGate.MarkLibraryMutated([regularRoot]);
            string part2 = Path.Combine(ingestRoot, "Series", "Chapter 1.2.cbz");
            await CreateArchiveAsync(part2, 2, ct);
            long regularBefore = MutationGateTestSupport.Version(regularRoot);
            long ingestBefore = MutationGateTestSupport.Version(ingestRoot);
            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [new(ingestRoot, Path.Combine("Series", "Chapter 1.2.cbz"), "Chapter 1.2.cbz")],
                trackedLibrary,
                workspace,
                ct
            );

            Assert.False(File.Exists(part2));
            Assert.Equal(2, indexLoads.Count);
            Assert.Equal(regularBefore + 1, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBefore + 1, MutationGateTestSupport.Version(ingestRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(ingestRoot));
            await db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletePendingIngestPartFiles_NoDeletionPublishesNoVersion_AndReusesLoadedSlot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            TestDatabase database,
            ApplicationDbContext db,
            Library trackedLibrary,
            Manga trackedManga,
            string regularRoot,
            string ingestRoot,
            IndexQueryCountingInterceptor indexLoads,
            IngestSetup setup
        ) = await CreateDeletePendingHarnessAsync("delete-pending-noop", ct);
        await using (database)
        {
            var workspace = new LibraryIndexWorkspace();
            long regularBefore = MutationGateTestSupport.Version(regularRoot);
            long ingestBefore = MutationGateTestSupport.Version(ingestRoot);

            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [],
                trackedLibrary,
                workspace,
                ct
            );

            Assert.Equal(0, indexLoads.Count);
            Assert.Equal(regularBefore, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBefore, MutationGateTestSupport.Version(ingestRoot));

            string missingPart = Path.Combine(ingestRoot, "Series", "Chapter 1.1.cbz");
            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [new(ingestRoot, Path.Combine("Series", "Chapter 1.1.cbz"), "Chapter 1.1.cbz")],
                trackedLibrary,
                workspace,
                ct
            );

            Assert.False(File.Exists(missingPart));
            Assert.Equal(1, indexLoads.Count);
            Assert.Equal(regularBefore, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBefore, MutationGateTestSupport.Version(ingestRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(ingestRoot));

            await CreateArchiveAsync(missingPart, 1, ct);
            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [new(ingestRoot, Path.Combine("Series", "Chapter 1.1.cbz"), "Chapter 1.1.cbz")],
                trackedLibrary,
                workspace,
                ct
            );

            Assert.False(File.Exists(missingPart));
            Assert.Equal(1, indexLoads.Count);
            Assert.Equal(regularBefore + 1, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBefore + 1, MutationGateTestSupport.Version(ingestRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(regularRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(ingestRoot));
            await db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletePendingIngestPartFiles_NormalSessionAfterPendingDeletion_SettlesCleanlyAndKeepsSlotsSeparate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (
            TestDatabase database,
            ApplicationDbContext db,
            Library trackedLibrary,
            Manga trackedManga,
            string regularRoot,
            string ingestRoot,
            IndexQueryCountingInterceptor indexLoads,
            IngestSetup setup
        ) = await CreateDeletePendingHarnessAsync("delete-pending-normal-session", ct);
        await using (database)
        {
            var workspace = new LibraryIndexWorkspace();
            string part1 = Path.Combine(ingestRoot, "Series", "Chapter 1.1.cbz");
            await CreateArchiveAsync(part1, 1, ct);
            long regularBefore = MutationGateTestSupport.Version(regularRoot);
            long ingestBefore = MutationGateTestSupport.Version(ingestRoot);

            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [new(ingestRoot, Path.Combine("Series", "Chapter 1.1.cbz"), "Chapter 1.1.cbz")],
                trackedLibrary,
                workspace,
                ct
            );

            Assert.False(File.Exists(part1));
            Assert.Equal(1, indexLoads.Count);
            Assert.Equal(regularBefore + 1, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBefore + 1, MutationGateTestSupport.Version(ingestRoot));
            Assert.True(workspace.HasSlot("ingest-pending-deletion-originals"));
            Assert.False(workspace.HasSlot("ingest-library-originals"));
            LibraryRootSet pendingRoots = GetSlotCapturedRoots(
                workspace,
                "ingest-pending-deletion-originals"
            );
            Assert.True(pendingRoots.ContainsRoot(regularRoot));
            Assert.True(pendingRoots.ContainsRoot(ingestRoot));

            long regularAfterPending = MutationGateTestSupport.Version(regularRoot);
            long ingestAfterPending = MutationGateTestSupport.Version(ingestRoot);

            object? normalSession = await InvokeAcquireLibraryMutationSessionAsync(
                setup.Processor,
                trackedLibrary,
                workspace,
                ct
            );
            Assert.NotNull(normalSession);
            InvokeMarkMutationStarting(normalSession!);
            await ((IAsyncDisposable)normalSession!).DisposeAsync();

            // The normal configured-root session must settle without the "could not be settled"
            // warning, publish only its configured root, and leave the pending-deletion slot intact.
            Assert.DoesNotContain(setup.Logger.Entries, entry =>
                entry.Message.Contains("could not be settled", StringComparison.Ordinal)
            );
            Assert.Equal(regularAfterPending + 1, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestAfterPending, MutationGateTestSupport.Version(ingestRoot));
            Assert.Equal(2, indexLoads.Count);
            Assert.True(workspace.HasSlot("ingest-pending-deletion-originals"));
            Assert.True(workspace.HasSlot("ingest-library-originals"));
            LibraryRootSet normalRoots = GetSlotCapturedRoots(
                workspace,
                "ingest-library-originals"
            );
            Assert.True(normalRoots.ContainsRoot(regularRoot));
            Assert.False(normalRoots.ContainsRoot(ingestRoot));
            LibraryRootSet pendingRootsAfterNormal = GetSlotCapturedRoots(
                workspace,
                "ingest-pending-deletion-originals"
            );
            Assert.True(pendingRootsAfterNormal.ContainsRoot(regularRoot));
            Assert.True(pendingRootsAfterNormal.ContainsRoot(ingestRoot));

            // A later pending-deletion batch reloads fail-closed after the normal publication and
            // still deletes the part and publishes both roots.
            string part2 = Path.Combine(ingestRoot, "Series", "Chapter 1.2.cbz");
            await CreateArchiveAsync(part2, 2, ct);
            long regularBeforeSecond = MutationGateTestSupport.Version(regularRoot);
            long ingestBeforeSecond = MutationGateTestSupport.Version(ingestRoot);
            await setup.Processor.DeletePendingIngestPartFilesAsync(
                [new(ingestRoot, Path.Combine("Series", "Chapter 1.2.cbz"), "Chapter 1.2.cbz")],
                trackedLibrary,
                workspace,
                ct
            );

            Assert.False(File.Exists(part2));
            Assert.Equal(3, indexLoads.Count);
            Assert.Equal(regularBeforeSecond + 1, MutationGateTestSupport.Version(regularRoot));
            Assert.Equal(ingestBeforeSecond + 1, MutationGateTestSupport.Version(ingestRoot));
            Assert.DoesNotContain(setup.Logger.Entries, entry =>
                entry.Message.Contains("could not be settled", StringComparison.Ordinal)
            );
            await db.DisposeAsync();
        }
    }

    private static async Task<object?> InvokeAcquireLibraryMutationSessionAsync(
        IngestProcessor processor,
        Library library,
        LibraryIndexWorkspace workspace,
        CancellationToken cancellationToken
    )
    {
        MethodInfo method = typeof(IngestProcessor).GetMethod(
            "AcquireLibraryMutationSessionAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )
            ?? throw new InvalidOperationException(
                "AcquireLibraryMutationSessionAsync was not found on IngestProcessor"
            );
        object result = method.Invoke(
            processor,
            [library, "test-normal-session", workspace, cancellationToken, null, null]
        ) ?? throw new InvalidOperationException("the acquisition call returned null");
        var task = (Task)result;
        await task;
        return result.GetType().GetProperty("Result")!.GetValue(result);
    }

    private static void InvokeMarkMutationStarting(object session)
    {
        MethodInfo mark = session
            .GetType()
            .GetMethod("MarkMutationStarting", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException(
                "MarkMutationStarting was not found on the operation session"
            );
        mark.Invoke(session, null);
    }

    private static LibraryRootSet GetSlotCapturedRoots(
        LibraryIndexWorkspace workspace,
        string slotKey
    )
    {
        FieldInfo slotsField = typeof(LibraryIndexWorkspace).GetField(
            "_slots",
            BindingFlags.Instance | BindingFlags.NonPublic
        ) ?? throw new InvalidOperationException("LibraryIndexWorkspace._slots was not found");
        var slots = (System.Collections.IDictionary)slotsField.GetValue(workspace)!;
        object slot = slots[slotKey]
            ?? throw new InvalidOperationException($"workspace slot '{slotKey}' is empty");
        OriginalArchiveIndex index = Assert.IsType<OriginalArchiveIndex>(
            slot.GetType().GetProperty("Snapshot")!.GetValue(slot)
        );
        return index.MutationStamp.RootSet;
    }

    private async Task<(
        Library Library,
        Manga Manga,
        string IngestRoot,
        string RegularRoot
    )> SeedNestedStagingLibraryAsync(string name)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(regularRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);
        return (library, manga, ingestRoot, regularRoot);
    }

    private async Task<(
        TestDatabase Database,
        ApplicationDbContext Db,
        Library TrackedLibrary,
        Manga TrackedManga,
        string RegularRoot,
        string IngestRoot,
        IndexQueryCountingInterceptor IndexLoads,
        IngestSetup Setup
    )> CreateDeletePendingHarnessAsync(string name, CancellationToken ct)
    {
        TestDatabase database = TestDatabaseFactory.Create();
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string ingestRoot = Path.Combine(regularRoot, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        await using (ApplicationDbContext seed = await database.CreateContextAsync(ct))
        {
            seed.Libraries.Add(library);
            seed.MangaSeries.Add(manga);
            await seed.SaveChangesAsync(ct);
        }

        var indexLoads = new IndexQueryCountingInterceptor();
        ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            database,
            indexLoads
        );
        Library trackedLibrary = await db
            .Libraries.Include(l => l.IngestPaths)
            .FirstAsync(l => l.Id == library.Id, ct);
        Manga trackedManga = await db
            .MangaSeries.Include(m => m.Library)
            .FirstAsync(m => m.Id == manga.Id, ct);
        IngestSetup setup = BuildIngestProcessor(
            db,
            trackedLibrary,
            trackedManga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem()
        );
        return (
            database,
            db,
            trackedLibrary,
            trackedManga,
            regularRoot,
            ingestRoot,
            indexLoads,
            setup
        );
    }

    private static void AssertNoStagingTempFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        Assert.DoesNotContain(Directory.EnumerateFiles(directory), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }

    private static CbzConverter CreateRealCbzConverter(IFileSystem fileSystem) =>
        new(
            Substitute.For<IStringLocalizer<CbzConverter>>(),
            fileSystem,
            NullLogger<CbzConverter>.Instance
        );

    private async Task<(
        Library Library,
        Manga Manga,
        string IngestRoot,
        string RegularRoot
    )> SeedSingleOriginalLibraryAsync(string name, int? libraryId = null)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        Directory.CreateDirectory(ingestRoot);
        Directory.CreateDirectory(regularRoot);
        var library = new Library
        {
            Id = libraryId ?? 0,
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        await _dbContext.SaveChangesAsync(ct);
        return (library, manga, ingestRoot, regularRoot);
    }

    private async Task<(
        Library Library,
        Manga SeriesA,
        Manga SeriesB,
        string RegularRoot,
        string IngestRoot,
        string EarlierSourcePath,
        string EarlierTargetPath,
        string UpscaledSourcePath,
        string UpscaledTargetPath,
        string ExistingOriginalPath,
        int ExistingChapterId
    )> SeedUpscaledSweepWithEarlierChapterAsync(string name, bool includeSecondSeries)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string ingestRoot = Path.Combine(_tempRoot, name, "ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(ingestRoot);
        var library = new Library
        {
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = ingestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var seriesA = new Manga { PrimaryTitle = "SeriesA", Library = library };
        string existingRelative = Path.Combine("SeriesA", "Chapter 2.cbz");
        var existingChapter = new Chapter
        {
            FileName = "Chapter 2.cbz",
            RelativePath = existingRelative,
            Manga = seriesA,
            IsUpscaled = false,
        };
        seriesA.Chapters.Add(existingChapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(seriesA);
        _dbContext.Chapters.Add(existingChapter);
        Manga? seriesB = null;
        if (includeSecondSeries)
        {
            seriesB = new Manga { PrimaryTitle = "SeriesB", Library = library };
            _dbContext.MangaSeries.Add(seriesB);
        }

        await _dbContext.SaveChangesAsync(ct);

        string existingOriginalPath = Path.Combine(regularRoot, existingRelative);
        string earlierRelative = Path.Combine("SeriesA", "Chapter 1.cbz");
        string earlierSourcePath = Path.Combine(ingestRoot, earlierRelative);
        string earlierTargetPath = Path.Combine(regularRoot, earlierRelative);
        string upscaledRelative = Path.Combine("SeriesA", "upscaled", "Chapter 2.cbz");
        string upscaledSourcePath = Path.Combine(ingestRoot, upscaledRelative);
        string upscaledTargetPath = Path.Combine(upscaledRoot, existingRelative);
        await CreateArchiveAsync(existingOriginalPath, 3, ct);
        await CreateArchiveAsync(earlierSourcePath, 1, ct);
        await CreateArchiveAsync(upscaledSourcePath, 2, ct);
        if (includeSecondSeries)
        {
            await CreateArchiveAsync(
                Path.Combine(ingestRoot, Path.Combine("SeriesB", "Chapter 1.cbz")),
                4,
                ct
            );
        }

        return (
            library,
            seriesA,
            seriesB!,
            regularRoot,
            ingestRoot,
            earlierSourcePath,
            earlierTargetPath,
            upscaledSourcePath,
            upscaledTargetPath,
            existingOriginalPath,
            existingChapter.Id
        );
    }

    private async Task<(
        Library Library,
        Manga Manga,
        string RegularRoot,
        string UpscaledIngestRoot,
        string UpscaledLibraryRoot,
        string UpscaledSourcePath,
        string TargetPath
    )> SeedUpscaledOnlyLibraryAsync(string name, int? libraryId = null)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string regularRoot = Path.Combine(_tempRoot, name, "regular");
        string upscaledRoot = Path.Combine(_tempRoot, name, "upscaled");
        string upscaledIngestRoot = Path.Combine(_tempRoot, name, "upscaled-ingest");
        Directory.CreateDirectory(regularRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(upscaledIngestRoot);
        var library = new Library
        {
            Id = libraryId ?? 0,
            Name = name,
            IngestPaths = [new LibraryIngestPath { Path = upscaledIngestRoot, SortOrder = 0 }],
            NotUpscaledLibraryPath = regularRoot,
            UpscaledLibraryPath = upscaledRoot,
            UpscaleOnIngest = false,
            StripDetectionMode = StripDetectionMode.None,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        _dbContext.Libraries.Add(library);
        _dbContext.MangaSeries.Add(manga);
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);

        string relative = Path.Combine("Series", "Chapter 1.cbz");
        string upscaledSourcePath = Path.Combine(upscaledIngestRoot, relative);
        string targetPath = Path.Combine(upscaledRoot, relative);
        await CreateArchiveAsync(Path.Combine(regularRoot, relative), 1, ct);
        await CreateArchiveAsync(upscaledSourcePath, 2, ct);
        return (
            library,
            manga,
            regularRoot,
            upscaledIngestRoot,
            upscaledRoot,
            upscaledSourcePath,
            targetPath
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_ConcurrentSweepsForSameLibrary_SerializeAndBothRun()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, string regularRoot) =
            await SeedSingleOriginalLibraryAsync("ingest-gate-serialize");
        // Keep one persisted chapter and archive to prove a serialized sweep does not lose rows or
        // files while another sweep is waiting to run.
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = false,
        };
        _dbContext.Chapters.Add(chapter);
        await _dbContext.SaveChangesAsync(ct);
        string existingPath = Path.Combine(regularRoot, "Series", "Chapter 1.cbz");
        await CreateArchiveAsync(existingPath, 1, ct);

        var recognition = new GatedChapterRecognition();
        await using ApplicationDbContext db1 = await _database.CreateContextAsync(ct);
        await using ApplicationDbContext db2 = await _database.CreateContextAsync(ct);
        Library lib1 = await db1
            .Libraries.AsNoTracking()
            .Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        Library lib2 = await db2
            .Libraries.AsNoTracking()
            .Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        var schedulerServices = new ServiceCollection();
        schedulerServices.AddDbContext<ApplicationDbContext>(options =>
            _database.Configure(options)
        );
        await using ServiceProvider schedulerProvider = schedulerServices.BuildServiceProvider();
        var sharedScheduler = TestSchedulerFactory.Create(
            schedulerProvider.GetRequiredService<IServiceScopeFactory>()
        );
        IngestSetup setup1 = BuildIngestProcessor(
            db1,
            lib1,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            chapterRecognitionService: recognition,
            schedulerOverride: sharedScheduler
        );
        IngestSetup setup2 = BuildIngestProcessor(
            db2,
            lib2,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            chapterRecognitionService: recognition,
            schedulerOverride: sharedScheduler
        );

        Task first = setup1.Processor.ProcessAsync(lib1, ct);
        Task? second = null;
        try
        {
            await recognition.Entered.WaitAsync(TimeSpan.FromSeconds(10), ct);
            second = setup2.Processor.ProcessAsync(lib2, ct);

            // The second call queues synchronously behind the gate: it must not reach chapter
            // recognition while the first sweep holds the library.
            Assert.Equal(1, recognition.Calls);
            Assert.False(second.IsCompleted);

            recognition.Release();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            recognition.Release();
            if (second is not null)
            {
                try
                {
                    await Task.WhenAll(first, second)
                        .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                }
                catch (Exception)
                {
                    // Best-effort cleanup when an assertion above failed.
                }
            }
        }

        // Waiting sweeps are not coalesced: both run in order, neither is dropped.
        Assert.Equal(2, recognition.Calls);
        Assert.Equal(1, await db1.Chapters.CountAsync(c => c.MangaId == manga.Id, ct));
        Assert.True(File.Exists(existingPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAsync_CancelledWaiterWhileAnotherSweepHoldsGate_ThrowsWithoutRunningSweep()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (Library library, Manga manga, string ingestRoot, _) = await SeedSingleOriginalLibraryAsync(
            "ingest-gate-cancel"
        );
        var recognition = new GatedChapterRecognition();
        await using ApplicationDbContext db1 = await _database.CreateContextAsync(ct);
        await using ApplicationDbContext db2 = await _database.CreateContextAsync(ct);
        Library lib1 = await db1
            .Libraries.AsNoTracking()
            .Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        Library lib2 = await db2
            .Libraries.AsNoTracking()
            .Include(l => l.IngestPaths)
            .SingleAsync(l => l.Id == library.Id, ct);
        var schedulerServices = new ServiceCollection();
        schedulerServices.AddDbContext<ApplicationDbContext>(options =>
            _database.Configure(options)
        );
        await using ServiceProvider schedulerProvider = schedulerServices.BuildServiceProvider();
        var sharedScheduler = TestSchedulerFactory.Create(
            schedulerProvider.GetRequiredService<IServiceScopeFactory>()
        );
        IngestSetup setup1 = BuildIngestProcessor(
            db1,
            lib1,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            chapterRecognitionService: recognition,
            schedulerOverride: sharedScheduler
        );
        IngestSetup setup2 = BuildIngestProcessor(
            db2,
            lib2,
            manga,
            ingestRoot,
            upscaledRoot: null,
            isUpscaled: false,
            new HookedFileSystem(),
            chapterRecognitionService: recognition,
            schedulerOverride: sharedScheduler
        );

        Task first = setup1.Processor.ProcessAsync(lib1, ct);
        try
        {
            await recognition.Entered.WaitAsync(TimeSpan.FromSeconds(10), ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task second = setup2.Processor.ProcessAsync(lib2, cts.Token);
            Assert.Equal(1, recognition.Calls);
            Assert.False(second.IsCompleted);

            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                second.WaitAsync(TimeSpan.FromSeconds(5), ct)
            );
            Assert.Equal(1, recognition.Calls);

            recognition.Release();
            await first.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally
        {
            recognition.Release();
            try
            {
                await first.WaitAsync(
                    TimeSpan.FromSeconds(5),
                    TestContext.Current.CancellationToken
                );
            }
            catch (Exception)
            {
                // Best-effort cleanup when an assertion above failed.
            }
        }

        // The cancelled waiter left no held gate: a later sweep runs normally.
        await setup2.Processor.ProcessAsync(lib2, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Equal(2, recognition.Calls);
    }

    private sealed class GatedChapterRecognition : IChapterInIngestRecognitionService
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public IAsyncEnumerable<FoundChapter> FindAllChaptersAt(
            string ingestPath,
            IReadOnlyList<LibraryFilterRule>? libraryFilterRules = null,
            CancellationToken cancellationToken = default
        ) => FindCore(cancellationToken);

        private async IAsyncEnumerable<FoundChapter> FindCore(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            yield break;
        }
    }

    private static ApplicationDbContext CreateTaskQueueContext(ApplicationDbContext source)
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
        string? connectionString = source.Database.GetConnectionString();
        if (source.Database.IsSqlite())
        {
            builder.UseSqlite(connectionString);
        }
        else if (source.Database.IsNpgsql())
        {
            builder.UseNpgsql(connectionString);
        }
        else
        {
            throw new InvalidOperationException(
                $"Unsupported test database provider '{source.Database.ProviderName}'."
            );
        }

        return new ApplicationDbContext(builder.Options);
    }

    private static IngestSetup BuildIngestProcessor(
        ApplicationDbContext db,
        Library library,
        Manga manga,
        string ingestRoot,
        string? upscaledRoot,
        bool isUpscaled,
        IFileSystem fileSystem,
        IMetadataHandlingService? metadataHandling = null,
        FoundChapter? foundChapter = null,
        IImageFilterService? imageFilterService = null,
        ICbzConverter? cbzConverter = null,
        IReadOnlyList<FoundChapter>? foundChapters = null,
        IChapterInIngestRecognitionService? chapterRecognitionService = null,
        IChapterProcessingService? chapterProcessingService = null,
        ITaskQueue? taskQueue = null,
        IChapterPartMerger? chapterPartMergerOverride = null,
        UnifiedTaskScheduler? schedulerOverride = null
    )
    {
        var chapterRecognition = chapterRecognitionService
            ?? Substitute.For<IChapterInIngestRecognitionService>();
        var renaming = Substitute.For<ILibraryRenamingService>();
        ICbzConverter cbz = cbzConverter ?? Substitute.For<ICbzConverter>();
        var logger = new CapturingLogger<IngestProcessor>();
        var metadata = metadataHandling
            ?? new MetadataHandlingService(
                NullLogger<MetadataHandlingService>.Instance,
                fileSystem
            );
        var changedNotifier = Substitute.For<IChapterChangedNotifier>();
        changedNotifier.Notify(Arg.Any<Chapter>(), Arg.Any<bool>()).Returns(Task.CompletedTask);
        var chapterPartMerger = chapterPartMergerOverride ?? Substitute.For<IChapterPartMerger>();
        var mergeCoordinator = Substitute.For<IChapterMergeCoordinator>();
        mergeCoordinator
            .IsChapterPartAlreadyMergedAsync(
                Arg.Any<string>(),
                Arg.Any<Manga>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(false));
        mergeCoordinator
            .ProcessExistingChapterPartsForMergingAsync(
                Arg.Any<Manga>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        var imageFilter = imageFilterService ?? Substitute.For<IImageFilterService>();
        var chapterProcessing = chapterProcessingService
            ?? Substitute.For<IChapterProcessingService>();
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();

        var services = new ServiceCollection();
        services.AddLogging();
        // The task queue resolves its own context on a separate connection so enqueueing a task
        // (e.g. integrity recovery from a post-publish error handler) cannot persist the ingest
        // processor's pending chapter/profile rows behind the work-unit save's back.
        services.AddScoped<ApplicationDbContext>(_ => CreateTaskQueueContext(db));
        ServiceProvider provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var scheduler = schedulerOverride ?? TestSchedulerFactory.Create(scopeFactory);
        var realTaskQueue = new TaskQueue(
            scopeFactory,
            Substitute.For<ILogger<TaskQueue>>(),
            scheduler
        );
        ITaskQueue ingestTaskQueue = taskQueue ?? realTaskQueue;

        var ingest = new IngestProcessor(
            db,
            chapterRecognition,
            renaming,
            cbz,
            logger,
            ingestTaskQueue,
            metadata,
            fileSystem,
            changedNotifier,
            chapterPartMerger,
            mergeCoordinator,
            imageFilter,
            chapterProcessing,
            splitCoordinator,
            Substitute.For<IStringLocalizer<IngestProcessor>>(),
            scheduler
        );

        if (chapterRecognitionService is null)
        {
            FoundChapter found = foundChapter
                ?? new(
                    "Chapter 1.cbz",
                    Path.Combine("Series", "Chapter 1.cbz"),
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Series", "Chapter 1", "1")
                );
            IReadOnlyList<FoundChapter> recognizedChapters = foundChapters
                ?? (IReadOnlyList<FoundChapter>)new List<FoundChapter> { found };
            chapterRecognition
                .FindAllChaptersAt(ingestRoot, library.FilterRules, Arg.Any<CancellationToken>())
                .Returns(recognizedChapters.ToAsyncEnumerable());
            if (upscaledRoot is not null && !PathEquals(upscaledRoot, ingestRoot))
            {
                chapterRecognition
                    .FindAllChaptersAt(
                        upscaledRoot,
                        library.FilterRules,
                        Arg.Any<CancellationToken>()
                    )
                    .Returns(Array.Empty<FoundChapter>().ToAsyncEnumerable());
            }
        }

        renaming
            .ApplyRenameRules(Arg.Any<FoundChapter>(), library.RenameRules)
            .Returns(ci => (FoundChapter)ci[0]!);
        if (cbzConverter is null)
        {
            cbz.ConvertToCbz(Arg.Any<FoundChapter>(), Arg.Any<string>())
                .Returns(ci => (FoundChapter)ci[0]!);
            cbz.FixImageExtensionsInCbz(Arg.Any<string>()).Returns(false);
        }
        if (chapterProcessingService is null)
        {
            chapterProcessing
                .DetectUpscaledFileAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(Task.FromResult((isUpscaled, (UpscalerProfileJsonDto?)null)));
            chapterProcessing
                .GetOrCreateMangaSeriesAsync(
                    Arg.Any<Library>(),
                    Arg.Any<string>(),
                    Arg.Any<string?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(Task.FromResult(manga));
        }

        return new IngestSetup(ingest, logger);
    }

    private static async Task CreateArchiveAsync(
        string path,
        byte marker,
        CancellationToken cancellationToken
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        await using Stream page = archive.CreateEntry("001.jpg").Open();
        page.Write([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, marker]);
        await page.FlushAsync(cancellationToken);
    }

    private static async Task CreateArchiveWithEntriesAsync(
        string path,
        (string Name, byte[] Data)[] entries,
        CancellationToken cancellationToken
    )
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            await using Stream page = archive.CreateEntry(name).Open();
            await page.WriteAsync(data, cancellationToken);
            await page.FlushAsync(cancellationToken);
        }
    }

    private static byte[] CreateValidImageBytes(int variant)
    {
        using Image image = Image.Black(8, 8) + (variant == 0 ? 100 : 180 - variant * 10);
        return image.JpegsaveBuffer();
    }

    private static string[] ReadArchiveEntryNames(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        return archive
            .Entries.Select(e => e.FullName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool PathEquals(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            );
        }
        catch
        {
            return string.Equals(first, second, StringComparison.Ordinal);
        }
    }

    private sealed record IngestSetup(
        IngestProcessor Processor,
        CapturingLogger<IngestProcessor> Logger
    );

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _sync = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToList();
                }
            }
        }

        public Action<LogLevel, string>? OnLog { get; set; }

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
            string message = formatter(state, exception);
            lock (_sync)
            {
                _entries.Add((logLevel, message));
            }

            OnLog?.Invoke(logLevel, message);
        }
    }

    private sealed class HookedFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Action<string, string, bool>? BeforeMove { get; set; }

        public Action<string, string, bool>? AfterMove { get; set; }

        public Func<string, string, bool, bool>? CopyInsteadOfMove { get; set; }

        public void Move(string sourceFileName, string destFileName) =>
            MoveCore(sourceFileName, destFileName, overwrite: false, twoArgument: true);

        public void Move(string sourceFileName, string destFileName, bool overwrite) =>
            MoveCore(sourceFileName, destFileName, overwrite, twoArgument: false);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);

        private void MoveCore(
            string sourceFileName,
            string destFileName,
            bool overwrite,
            bool twoArgument
        )
        {
            BeforeMove?.Invoke(sourceFileName, destFileName, overwrite);
            if (CopyInsteadOfMove?.Invoke(sourceFileName, destFileName, overwrite) == true)
            {
                File.Copy(sourceFileName, destFileName, overwrite);
            }
            else if (twoArgument)
            {
                _inner.Move(sourceFileName, destFileName);
            }
            else
            {
                _inner.Move(sourceFileName, destFileName, overwrite);
            }

            AfterMove?.Invoke(sourceFileName, destFileName, overwrite);
        }
    }

    private sealed class ObservingMetadataHandlingService : IMetadataHandlingService
    {
        private readonly IMetadataHandlingService _inner;
        private readonly string _targetPath;
        private readonly string _libraryRoot;

        public ObservingMetadataHandlingService(
            IMetadataHandlingService inner,
            string targetPath,
            string libraryRoot
        )
        {
            _inner = inner;
            _targetPath = targetPath;
            _libraryRoot = libraryRoot;
        }

        public int TargetWriteCount { get; private set; }
        public int TargetGateReferences { get; private set; }
        public bool TargetGateTracked { get; private set; }
        public long TargetVersionDuringWrite { get; private set; }

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            _inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            _inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata)
        {
            if (PathEquals(file, _targetPath))
            {
                TargetWriteCount++;
                TargetGateReferences = LibraryArchiveMutationGate.ReferencesFor(_libraryRoot);
                TargetGateTracked = LibraryArchiveMutationGate.IsTracked(_libraryRoot);
                TargetVersionDuringWrite = MutationGateTestSupport.Version(_libraryRoot);
            }

            return _inner.WriteComicInfoAsync(file, metadata);
        }

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            _inner.WriteComicInfoAsync(archive, metadata);

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            _inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => _inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }

    private sealed class ProfileAndChapterWriteObserverInterceptor(string?[] roots)
        : DbCommandInterceptor
    {
        private int _sequence;
        private int _profileInsertOrder;
        private int _chapterUpdateOrder;

        public bool Enabled { get; set; }

        public int ProfileInsertCount { get; private set; }

        public int ChapterUpdateCount { get; private set; }

        public bool ProfileInsertGateHeld { get; private set; }

        public bool ChapterUpdateGateHeld { get; private set; }

        public bool ProfileInsertedBeforeChapterUpdate =>
            ProfileInsertCount > 0
            && ChapterUpdateCount > 0
            && _profileInsertOrder < _chapterUpdateOrder;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Observe(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            Observe(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        private void Observe(DbCommand command)
        {
            if (!Enabled)
            {
                return;
            }

            string text = command.CommandText;
            string trimmed = text.TrimStart();
            bool gateHeld = roots.All(root =>
                root is null || LibraryArchiveMutationGate.IsTracked(root)
            );
            if (
                trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && text.Contains("UpscalerProfiles", StringComparison.OrdinalIgnoreCase)
            )
            {
                ProfileInsertCount++;
                ProfileInsertGateHeld = gateHeld;
                _profileInsertOrder = ++_sequence;
            }
            else if (
                trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && text.Contains("\"Chapters\"", StringComparison.OrdinalIgnoreCase)
                && text.Contains("IsUpscaled", StringComparison.OrdinalIgnoreCase)
            )
            {
                ChapterUpdateCount++;
                ChapterUpdateGateHeld = gateHeld;
                _chapterUpdateOrder = ++_sequence;
            }
        }
    }

    private sealed class OneShotCommandFailureInterceptor(
        Func<DbCommand, bool> predicate,
        Func<Exception> errorFactory,
        bool persistent = false
    ) : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public int TriggerCount { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            FailIfMatched(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            FailIfMatched(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            FailIfMatched(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            FailIfMatched(command);
            return ValueTask.FromResult(result);
        }

        private void FailIfMatched(DbCommand command)
        {
            if (!Enabled || (!persistent && TriggerCount != 0) || !predicate(command))
            {
                return;
            }

            TriggerCount++;
            if (!persistent)
            {
                Enabled = false;
            }

            throw errorFactory();
        }
    }

    private sealed class BatchedChapterInsertFailureInterceptor : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }
        public required string FailingFileName { get; init; }
        public int TriggerCount { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Enabled && eventData.Context is ApplicationDbContext db)
            {
                db.ChangeTracker.DetectChanges();
                List<EntityEntry<Chapter>> pending = db
                    .ChangeTracker.Entries<Chapter>()
                    .Where(entry => entry.State == EntityState.Added)
                    .ToList();
                EntityEntry<Chapter>? failing = pending.FirstOrDefault(entry =>
                    entry.Entity.FileName == FailingFileName
                );
                if (failing is not null)
                {
                    TriggerCount++;
                    // Emulate a provider batch whose DbUpdateException names both the valid chapter
                    // and the failing one, with the valid chapter first so naive first-entry
                    // selection discards the salvageable row.
                    IReadOnlyList<EntityEntry> entries = pending
                        .OrderBy(entry => ReferenceEquals(entry.Entity, failing.Entity) ? 1 : 0)
                        .Cast<EntityEntry>()
                        .ToList();
                    throw new DbUpdateException("injected batched chapter insert failure", entries);
                }
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class TransientSaveChangesFailureInterceptor : SaveChangesInterceptor
    {
        public int FailuresRemaining { get; set; }
        public int TriggerCount { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                TriggerCount++;
                throw new TimeoutException("injected transient non-db failure");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class ProfileFailureThenCancelInterceptor(CancellationTokenSource cancellation)
        : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }
        public int ProfileFailureCount { get; private set; }
        public bool CancelledAfterProfileFailure { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Enabled && eventData.Context is ApplicationDbContext db)
            {
                db.ChangeTracker.DetectChanges();
                List<EntityEntry> pending = db
                    .ChangeTracker.Entries()
                    .Where(entry => entry.State is EntityState.Added or EntityState.Modified)
                    .ToList();
                List<EntityEntry> profiles = pending
                    .Where(entry => entry.Entity is UpscalerProfile)
                    .ToList();
                if (profiles.Count > 0)
                {
                    ProfileFailureCount++;
                    throw new DbUpdateException(
                        "injected salvage profile failure",
                        profiles.Where(entry => entry.State == EntityState.Added).ToList()
                            is { Count: > 0 } addedProfiles
                            ? addedProfiles
                            : profiles
                    );
                }

                if (
                    !cancellation.IsCancellationRequested
                    && pending.Any(entry =>
                        entry.Entity is Chapter
                        && entry.State is EntityState.Added or EntityState.Modified
                    )
                )
                {
                    CancelledAfterProfileFailure = true;
                    cancellation.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    ///     Counts full library original-archive index loads by counting the loader's dedicated
    ///     manga-alternative-title SELECT (the title-graph query only the full loader runs).
    /// </summary>
    private sealed class IndexQueryCountingInterceptor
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
}
