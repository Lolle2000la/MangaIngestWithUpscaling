using System.IO.Compression;
using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.Analysis;

/// <summary>
/// Mutation-gate regression tests for split apply's original archive rewrite: the rewrite must
/// run under the library mutation gate with a validated versioned original archive index, publish
/// its version on success and partial failure, and refuse protected/conflicting originals without
/// changing anything.
/// </summary>
public class SplitApplicationMutationGateTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ApplicationDbContext _dbContext;
    private readonly string _tempRoot;

    public SplitApplicationMutationGateTests()
    {
        _database = TestDatabaseFactory.Create();
        _dbContext = _database.CreateContext();
        _tempRoot = Directory.CreateTempSubdirectory("split-mutation-gate-").FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _dbContext.DisposeAsync();
        await _database.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_WhileLibraryGateHeld_WaitsForHolderAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(_dbContext, "serialize", upscaled: false);
        ISplitProcessingCoordinator coordinator = Substitute.For<ISplitProcessingCoordinator>();
        ISplitApplier splitApplier = CreateSplitApplier();
        SplitApplicationService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            coordinator,
            splitApplier,
            TestSchedulerFactory.CreateSubstitute()
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string?[] roots = [root];
        long before = MutationGateTestSupport.Version(root);

        LibraryMutationBatch holder = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        Task apply;
        try
        {
            apply = Task.Run(() => service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct), ct);
            await MutationGateTestSupport
                .WaitForGateWaiterAsync(root, expectedReferences: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(apply.IsCompleted);
            Assert.Equal(["page1.png", "page2.png"], ReadEntryNames(fixture.OriginalPath));
            Assert.Equal(before, MutationGateTestSupport.Version(root));
        }
        finally
        {
            holder.Dispose();
        }

        await apply.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(
            ["page1_part1.png", "page1_part2.png", "page2.png"],
            ReadEntryNames(fixture.OriginalPath)
        );
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
        await coordinator
            .Received(1)
            .OnSplitsAppliedAsync(fixture.Chapter.Id, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_OnSuccess_PublishesVersionWhileGateStillHeld()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "success-epoch",
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string?[] roots = [root];
        long before = MutationGateTestSupport.Version(root);

        Task<long>? waiter = null;
        long versionDuringCommit = -1;
        var fileSystem = new HookedFileSystem
        {
            BeforeMove = (_, destination, _) =>
            {
                if (!PathsAreEqual(destination, fixture.OriginalPath))
                {
                    return;
                }

                versionDuringCommit = MutationGateTestSupport.Version(root);
                waiter = Task.Run(async () =>
                {
                    using LibraryMutationBatch observed =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            roots,
                            CancellationToken.None
                        );
                    return MutationGateTestSupport.Version(root);
                });
                MutationGateTestSupport
                    .WaitForGateWaiterAsync(root, expectedReferences: 2, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            },
        };
        SplitApplicationService service = CreateService(
            _dbContext,
            fileSystem,
            Substitute.For<ISplitProcessingCoordinator>(),
            CreateSplitApplier(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct);

        Assert.NotNull(waiter);
        long observedByWaiter = await waiter!.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(before, versionDuringCommit);
        Assert.True(
            observedByWaiter > before,
            "the waiting library gate holder must observe the published mutation version"
        );
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_WhenRepairEnqueueFailsAfterCommit_StillPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "partial-failure",
            upscaled: true
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);
        byte[] upscaledBefore = File.ReadAllBytes(fixture.UpscaledPath!);

        long versionDuringEnqueue = -1;
        int referencesDuringEnqueue = -1;
        var failingScopeFactory = Substitute.For<IServiceScopeFactory>();
        failingScopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                versionDuringEnqueue = MutationGateTestSupport.Version(root);
                referencesDuringEnqueue = LibraryArchiveMutationGate.ReferencesFor(root);
                throw new InvalidOperationException("queue unavailable");
            });
        ISplitProcessingCoordinator coordinator = Substitute.For<ISplitProcessingCoordinator>();
        SplitApplicationService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            coordinator,
            CreateSplitApplier(),
            TestSchedulerFactory.Create(failingScopeFactory)
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct)
        );

        // The version was published and the library gate released before the enqueue ran, so the
        // failure still leaves the committed rewrite and exactly one version bump.
        Assert.Equal(before + 1, versionDuringEnqueue);
        Assert.Equal(0, referencesDuringEnqueue);
        Assert.Equal(
            ["page1_part1.png", "page1_part2.png", "page2.png"],
            ReadEntryNames(fixture.OriginalPath)
        );
        Assert.Equal(upscaledBefore, File.ReadAllBytes(fixture.UpscaledPath!));
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
        await coordinator.DidNotReceiveWithAnyArgs().OnSplitsAppliedAsync(default, default, ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_AfterCommit_PublishesVersionAndReleasesGatesBeforeCallbacks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "release-order",
            upscaled: true
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);

        int referencesDuringCommit = -1;
        long versionDuringCommit = -1;
        int referencesDuringEnqueue = -1;
        long versionDuringEnqueue = -1;
        int referencesDuringApplied = -1;
        long versionDuringApplied = -1;
        var fileSystem = new HookedFileSystem
        {
            BeforeMove = (_, destination, _) =>
            {
                if (!PathsAreEqual(destination, fixture.OriginalPath))
                {
                    return;
                }

                // The commit move runs under the held library gate, before any publication or
                // release; staging ran earlier under the chapter gate only.
                referencesDuringCommit = LibraryArchiveMutationGate.ReferencesFor(root);
                versionDuringCommit = MutationGateTestSupport.Version(root);
            },
        };
        var services = new ServiceCollection();
        services.AddScoped(_ => _database.CreateContext());
        using ServiceProvider realProvider = services.BuildServiceProvider();
        var realScopeFactory = realProvider.GetRequiredService<IServiceScopeFactory>();
        var observingScopeFactory = Substitute.For<IServiceScopeFactory>();
        observingScopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                referencesDuringEnqueue = LibraryArchiveMutationGate.ReferencesFor(root);
                versionDuringEnqueue = MutationGateTestSupport.Version(root);
                return realScopeFactory.CreateScope();
            });
        UnifiedTaskScheduler scheduler = TestSchedulerFactory.Create(observingScopeFactory);
        ISplitProcessingCoordinator coordinator = Substitute.For<ISplitProcessingCoordinator>();
        coordinator
            .OnSplitsAppliedAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // The real coordinator notifies chapterChangedNotifier inside this callback, so
                // the gate state recorded here covers the notifier as well.
                referencesDuringApplied = LibraryArchiveMutationGate.ReferencesFor(root);
                versionDuringApplied = MutationGateTestSupport.Version(root);
                return Task.CompletedTask;
            });
        SplitApplicationService service = CreateService(
            _dbContext,
            fileSystem,
            coordinator,
            CreateSplitApplier(),
            scheduler
        );

        await service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct);

        // The commit ran under the held gate before the version was published...
        Assert.True(referencesDuringCommit >= 1);
        Assert.Equal(before, versionDuringCommit);
        // ...and the version was published while the gate was held, before every gate was released
        // and the post-commit callbacks ran.
        Assert.Equal(before + 1, versionDuringEnqueue);
        Assert.Equal(0, referencesDuringEnqueue);
        Assert.Equal(before + 1, versionDuringApplied);
        Assert.Equal(0, referencesDuringApplied);
        Assert.Equal(
            ["page1_part1.png", "page1_part2.png", "page2.png"],
            ReadEntryNames(fixture.OriginalPath)
        );
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
        var jobs = await _dbContext.TaskJobs.ToListAsync(ct);
        Assert.Single(jobs, j => j.Kind == "RepairUpscale");
        await coordinator
            .Received(1)
            .OnSplitsAppliedAsync(fixture.Chapter.Id, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_WhenFreshSnapshotIsStale_RefusesAndPreservesOriginal()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "stale-snapshot",
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string?[] roots = [root];
        long before = MutationGateTestSupport.Version(root);
        byte[] originalBefore = File.ReadAllBytes(fixture.OriginalPath);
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
        await using ApplicationDbContext intercepted =
            MutationGateTestSupport.CreateContextWithInterceptor(_database, interceptor);
        ISplitApplier splitApplier = CreateSplitApplier();
        SplitApplicationService service = CreateService(
            intercepted,
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            splitApplier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct)
        );

        Assert.True(interceptor.TriggerCount >= 1);
        // Only the interceptor's epoch bump; the refused apply must not publish another version.
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.Equal(originalBefore, File.ReadAllBytes(fixture.OriginalPath));
        // Staging runs before the index load can refuse, so the split work is wasted but the
        // archive, the version and the gate state are untouched.
        splitApplier
            .Received(1)
            .ApplySplitsToImage(
                Arg.Any<string>(),
                Arg.Any<List<DetectedSplit>>(),
                Arg.Any<string>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_LoadsFreshIndexUnderHeldLibraryGateAndSucceeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "loader-under-gate",
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        string?[] roots = [root];
        long before = MutationGateTestSupport.Version(root);
        int referencesDuringLoad = -1;
        long versionDuringLoad = -1;
        var interceptor = new HookedDbCommandInterceptor(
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
        await using ApplicationDbContext observed = CreateObservedContext(interceptor);
        SplitApplicationService service = CreateService(
            observed,
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            CreateSplitApplier(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct);

        Assert.True(referencesDuringLoad >= 1);
        Assert.Equal(before, versionDuringLoad);
        Assert.Equal(
            ["page1_part1.png", "page1_part2.png", "page2.png"],
            ReadEntryNames(fixture.OriginalPath)
        );
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_WhenOriginalPathConflictsWithAnotherChapter_RefusesWithoutBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "protected-conflict",
            upscaled: false
        );
        var otherManga = new Manga
        {
            PrimaryTitle = "Other Series",
            Library = fixture.Library,
            LibraryId = fixture.Library.Id,
        };
        _dbContext.MangaSeries.Add(otherManga);
        await _dbContext.SaveChangesAsync(ct);
        _dbContext.Chapters.Add(
            new Chapter
            {
                FileName = fixture.Chapter.FileName,
                RelativePath = fixture.Chapter.RelativePath,
                Manga = otherManga,
                MangaId = otherManga.Id,
            }
        );
        await _dbContext.SaveChangesAsync(ct);

        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);
        byte[] originalBefore = File.ReadAllBytes(fixture.OriginalPath);
        ISplitApplier splitApplier = CreateSplitApplier();
        SplitApplicationService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            splitApplier,
            TestSchedulerFactory.CreateSubstitute()
        );

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct)
        );

        Assert.Contains("original archive", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.Equal(originalBefore, File.ReadAllBytes(fixture.OriginalPath));
        // Staging runs before the protected-original evaluation can refuse, so the split work is
        // wasted but the archive, the version and the gate state are untouched.
        splitApplier
            .Received(1)
            .ApplySplitsToImage(
                Arg.Any<string>(),
                Arg.Any<List<DetectedSplit>>(),
                Arg.Any<string>()
            );
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_WithNoFindings_DoesNotTakeGateOrBumpVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "no-findings",
            upscaled: false,
            withFinding: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);
        byte[] originalBefore = File.ReadAllBytes(fixture.OriginalPath);
        ISplitApplier splitApplier = CreateSplitApplier();
        ISplitProcessingCoordinator coordinator = Substitute.For<ISplitProcessingCoordinator>();
        SplitApplicationService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            coordinator,
            splitApplier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct);

        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.Equal(originalBefore, File.ReadAllBytes(fixture.OriginalPath));
        splitApplier.DidNotReceiveWithAnyArgs().ApplySplitsToImage(default!, default!, default!);
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
        await coordinator
            .Received(1)
            .OnSplitsAppliedAsync(fixture.Chapter.Id, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_StagesPackingWithoutHoldingLibraryGate_AndPublishesUnderIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "staging-gate-order",
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);

        int referencesDuringPack = -1;
        int referencesDuringCommit = -1;
        long versionDuringCommit = -1;
        ISplitApplier splitApplier = CreateSplitApplier(() =>
            referencesDuringPack = LibraryArchiveMutationGate.ReferencesFor(root)
        );
        var fileSystem = new HookedFileSystem
        {
            BeforeMove = (_, destination, _) =>
            {
                if (!PathsAreEqual(destination, fixture.OriginalPath))
                {
                    return;
                }

                // The commit runs under the held library gate, before any publication.
                referencesDuringCommit = LibraryArchiveMutationGate.ReferencesFor(root);
                versionDuringCommit = MutationGateTestSupport.Version(root);
            },
        };
        SplitApplicationService service = CreateService(
            _dbContext,
            fileSystem,
            Substitute.For<ISplitProcessingCoordinator>(),
            splitApplier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct);

        // The extract/split/repack staging ran with the library gate unheld...
        Assert.Equal(0, referencesDuringPack);
        // ...while the commit still ran under the held gate before the version was published.
        Assert.True(referencesDuringCommit >= 1);
        Assert.Equal(before, versionDuringCommit);
        Assert.Equal(
            ["page1_part1.png", "page1_part2.png", "page2.png"],
            ReadEntryNames(fixture.OriginalPath)
        );
        Assert.Equal(before + 1, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_WhenSourceChangesDuringStaging_RefusesWithoutPublishOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "staging-swap",
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);

        // Rewrite the source mid-staging with same-length, different-content bytes so the sampled
        // fingerprint (not just the length) has to catch the change.
        long originalLength = new FileInfo(fixture.OriginalPath).Length;
        byte[] rewrittenSource = Enumerable.Repeat((byte)0xEE, (int)originalLength).ToArray();
        ISplitApplier splitApplier = CreateSplitApplier(() =>
            File.WriteAllBytes(fixture.OriginalPath, rewrittenSource)
        );
        SplitApplicationService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            splitApplier,
            TestSchedulerFactory.CreateSubstitute()
        );

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplySplitsAsync(fixture.Chapter.Id, 1, ct)
        );

        Assert.Contains("changed between staging and publishing", error.Message);
        // Refused: no version bump, the externally rewritten source is not overwritten and no
        // staged temp is left behind.
        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.Equal(rewrittenSource, File.ReadAllBytes(fixture.OriginalPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
        // The staging itself ran (wasted work on refusal) before the publish recheck refused.
        splitApplier
            .Received(1)
            .ApplySplitsToImage(
                Arg.Any<string>(),
                Arg.Any<List<DetectedSplit>>(),
                Arg.Any<string>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplySplitsAsync_WhenCancelledDuringStaging_ReclaimsTempWithoutPublishOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterFixture fixture = await SeedScenarioAsync(
            _dbContext,
            "staging-cancel",
            upscaled: false
        );
        string root = fixture.Library.NotUpscaledLibraryPath;
        long before = MutationGateTestSupport.Version(root);
        byte[] originalBefore = File.ReadAllBytes(fixture.OriginalPath);

        using CancellationTokenSource cancellation =
            CancellationTokenSource.CreateLinkedTokenSource(ct);
        ISplitApplier splitApplier = CreateSplitApplier(cancellation.Cancel);
        SplitApplicationService service = CreateService(
            _dbContext,
            new GenericFileSystem(),
            Substitute.For<ISplitProcessingCoordinator>(),
            splitApplier,
            TestSchedulerFactory.CreateSubstitute()
        );

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.ApplySplitsAsync(fixture.Chapter.Id, 1, cancellation.Token)
        );

        // Cancelled mid-packing: nothing was marked or published, the archive is untouched and no
        // temp (private root or sibling) is left behind.
        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.Equal(originalBefore, File.ReadAllBytes(fixture.OriginalPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings(fixture.Library.NotUpscaledLibraryPath);
    }

    private ApplicationDbContext CreateObservedContext(HookedDbCommandInterceptor interceptor)
    {
        var builder =
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<ApplicationDbContext>();
        _database.Configure(builder);
        builder.AddInterceptors(interceptor);
        return new ApplicationDbContext(builder.Options);
    }

    private static SplitApplicationService CreateService(
        ApplicationDbContext db,
        IFileSystem fileSystem,
        ISplitProcessingCoordinator coordinator,
        ISplitApplier splitApplier,
        UnifiedTaskScheduler taskScheduler
    ) =>
        new(
            db,
            coordinator,
            splitApplier,
            fileSystem,
            NullLogger<SplitApplicationService>.Instance,
            Substitute.For<IStringLocalizer<SplitApplicationService>>(),
            taskScheduler
        );

    private static ISplitApplier CreateSplitApplier(Action? onSplit = null)
    {
        var splitApplier = Substitute.For<ISplitApplier>();
        splitApplier
            .ApplySplitsToImage(
                Arg.Any<string>(),
                Arg.Any<List<DetectedSplit>>(),
                Arg.Any<string>()
            )
            .Returns(callInfo =>
            {
                onSplit?.Invoke();
                string outputDir = callInfo.ArgAt<string>(2);
                string part1 = Path.Combine(outputDir, "page1_part1.png");
                string part2 = Path.Combine(outputDir, "page1_part2.png");
                File.WriteAllText(part1, "dummy part1");
                File.WriteAllText(part2, "dummy part2");
                return new List<string> { part1, part2 };
            });
        return splitApplier;
    }

    private async Task<ChapterFixture> SeedScenarioAsync(
        ApplicationDbContext db,
        string name,
        bool upscaled,
        bool withFinding = true
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempRoot, name);
        string originalRoot = Path.Combine(root, "original");
        string? upscaledRoot = upscaled ? Path.Combine(root, "upscaled") : null;
        Directory.CreateDirectory(originalRoot);
        if (upscaledRoot is not null)
        {
            Directory.CreateDirectory(upscaledRoot);
        }

        var library = new Library
        {
            Name = name,
            NotUpscaledLibraryPath = originalRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);

        UpscalerProfile? profile = null;
        if (upscaled)
        {
            profile = new UpscalerProfile
            {
                Name = $"{name}-profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            };
            db.UpscalerProfiles.Add(profile);
            await db.SaveChangesAsync(ct);
        }

        var manga = new Manga
        {
            PrimaryTitle = $"{name} Series",
            Library = library,
            LibraryId = library.Id,
        };
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(ct);

        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = Path.Combine("Series", "chapter1.cbz"),
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = upscaled,
            UpscalerProfile = profile,
            UpscalerProfileId = profile?.Id,
        };
        db.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        string originalPath = Path.Combine(originalRoot, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        CreateCbz(originalPath, "page1.png", "page2.png");

        string? upscaledPath = null;
        if (upscaled)
        {
            upscaledPath = chapter.UpscaledFullPath!;
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(upscaledPath, "page1.png", "page2.png");
        }

        if (withFinding)
        {
            db.StripSplitFindings.Add(
                new StripSplitFinding
                {
                    ChapterId = chapter.Id,
                    DetectorVersion = 1,
                    PageFileName = "page1",
                    SplitJson = JsonSerializer.Serialize(
                        new SplitDetectionResult
                        {
                            OriginalHeight = 1000,
                            Splits = [new DetectedSplit { YOriginal = 500, Confidence = 0.9 }],
                        }
                    ),
                }
            );
            await db.SaveChangesAsync(ct);
        }

        return new ChapterFixture(library, chapter, originalPath, upscaledPath);
    }

    private static void CreateCbz(string path, params string[] entryNames)
    {
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string entryName in entryNames)
        {
            using Stream stream = archive.CreateEntry(entryName).Open();
            stream.Write("dummy"u8);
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

    private static bool PathsAreEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.Ordinal);

    private static void AssertNoTempSiblings(string directory)
    {
        string[] strays = Directory
            .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".tmp", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(strays);
    }

    private sealed record ChapterFixture(
        Library Library,
        Chapter Chapter,
        string OriginalPath,
        string? UpscaledPath
    );

    private sealed class HookedFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public Action<string, string, bool>? BeforeMove { get; set; }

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
            if (twoArgument)
            {
                _inner.Move(sourceFileName, destFileName);
            }
            else
            {
                _inner.Move(sourceFileName, destFileName, overwrite);
            }
        }
    }

    private sealed class HookedDbCommandInterceptor
        : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private readonly Func<System.Data.Common.DbCommand, bool> _predicate;
        private readonly Action _onMatch;

        public HookedDbCommandInterceptor(
            Func<System.Data.Common.DbCommand, bool> predicate,
            Action onMatch
        )
        {
            _predicate = predicate;
            _onMatch = onMatch;
        }

        public override System.Threading.Tasks.ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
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
