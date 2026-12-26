using System.IO.Compression;
using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

/// <summary>
///     Persistence regression tests for the distributed processor. SQLite is used instead of the
///     in-memory provider because the chapter/skip branches include <c>Library</c>, whose complex
///     type the in-memory provider cannot shape.
/// </summary>
public class DistributedUpscaleTaskProcessorPersistenceTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly TaskQueue _taskQueue;
    private readonly DistributedUpscaleTaskProcessor _processor;
    private readonly IMetadataHandlingService _metadata;
    private readonly IRepairService _repairService;
    private readonly IMangaMetadataChanger _metadataChanger;
    private readonly IChapterChangedNotifier _chapterChangedNotifier;
    private readonly ITaskQueue _integrityTaskQueue;

    public DistributedUpscaleTaskProcessorPersistenceTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));

        var cleanup = Substitute.For<IQueueCleanup>();
        cleanup.CleanupAsync().Returns(Task.FromResult<IReadOnlyList<int>>(Array.Empty<int>()));
        services.AddScoped<IQueueCleanup>(_ => cleanup);
        services.AddSingleton<IOptions<UpscalerConfig>>(
            Options.Create(new UpscalerConfig { RemoteOnly = true })
        );
        // HandleRepairTaskCompletion resolves these before it can fail on a missing chapter.
        _repairService = Substitute.For<IRepairService>();
        services.AddScoped(_ => _repairService);
        _metadata = Substitute.For<IMetadataHandlingService>();
        services.AddScoped(_ => _metadata);
        _metadataChanger = Substitute.For<IMangaMetadataChanger>();
        services.AddScoped(_ => _metadataChanger);
        _chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        services.AddScoped(_ => _chapterChangedNotifier);
        _integrityTaskQueue = Substitute.For<ITaskQueue>();
        services.AddScoped(_ => _integrityTaskQueue);

        _provider = services.BuildServiceProvider();
        using (var scope = _provider.CreateScope())
        {
            scope
                .ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Database.EnsureCreated();
        }

        var scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        var persistence = new TaskPersistenceService(scopeFactory);
        _taskQueue = new TaskQueue(
            scopeFactory,
            _provider.GetRequiredService<ILogger<TaskQueue>>()
        );
        _processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            scopeFactory,
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            persistence
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_RepairTaskForMissingChapter_PersistsFailedStatus()
    {
        var cts = new CancellationTokenSource();
        await _taskQueue.EnqueueAsync(
            new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 }
        );
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(1, 1));

        int repairTaskId = _taskQueue
            .GetUpscaleSnapshot()
            .Single(t => t.Data is RepairUpscaleTask)
            .Id;

        Task runTask = _processor.StartAsync(cts.Token);
        PersistedTask? handedToRemote = await _processor.GetTask(cts.Token);

        Assert.NotNull(handedToRemote);
        Assert.IsType<DetectSplitCandidatesTask>(handedToRemote!.Data);
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(repairTaskId));

        await cts.CancelAsync();
        try
        {
            await runTask;
        }
        catch (OperationCanceledException) { }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenRepairCompletionFails_PersistsTerminalFailedStatus()
    {
        // Regression guard: a failed repair completion only left the in-memory status alone and
        // the row stayed Processing until the next startup reset.
        int taskId;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var task = new PersistedTask
            {
                Data = new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 },
                Status = PersistedTaskStatus.Processing,
                Order = 1,
            };
            db.PersistedTasks.Add(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            taskId = task.Id;
        }

        await _processor.TaskCompleted(taskId);

        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
        Assert.False(_processor.IsRunningRemotely(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenRepairArchiveReadFailsTransiently_RequeuesInsteadOfFailing()
    {
        // Regression guard: AnalyzePageDifferencesAsync reports a transient read failure as an empty
        // result, whose AreEqual is true, so the completion path used to mark the repair Completed
        // (discarding the already-upscaled pages) or Failed. It must requeue instead.
        await using ApplicationDbContext ctx = _database.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = "Series/Ch1.cbz",
            Manga = manga,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        var task = new PersistedTask
        {
            Data = new RepairUpscaleTask { ChapterId = chapter.Id, UpscalerProfileId = 1 },
            Status = PersistedTaskStatus.Processing,
            Order = 1,
        };
        ctx.PersistedTasks.Add(task);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult([], []) { ReadFailed = true });

        Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState> states = GetPrivateField<
            Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState>
        >(_processor, "remoteRepairStates");
        states[task.Id] = new DistributedUpscaleTaskProcessor.RemoteRepairState
        {
            RepairContext = new RepairContext(),
        };

        await _processor.TaskCompleted(task.Id);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(task.Id));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ClaimTaskAsync_SecondClaimOfPendingRow_ReturnsFalseAndLeavesProcessing()
    {
        // Regression guard: the claim was a non-atomic read-check-write. A second claim of an
        // already-claimed row must fail and must not change the row.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Pending);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        bool first = await persistence.ClaimTaskAsync(
            taskId,
            TestContext.Current.CancellationToken
        );
        bool second = await persistence.ClaimTaskAsync(
            taskId,
            TestContext.Current.CancellationToken
        );

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(PersistedTaskStatus.Processing, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ClaimTaskAsync_ConcurrentClaimsOfSamePendingRow_OnlyOneSucceeds()
    {
        // The claim is a single guarded UPDATE, so two claimers racing on the same Pending row must
        // not both succeed and run the task twice.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Pending);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        using var barrier = new Barrier(2);
        Task<bool> first = Task.Run(
            async () =>
            {
                barrier.SignalAndWait();
                return await persistence.ClaimTaskAsync(
                    taskId,
                    TestContext.Current.CancellationToken
                );
            },
            TestContext.Current.CancellationToken
        );
        Task<bool> second = Task.Run(
            async () =>
            {
                barrier.SignalAndWait();
                return await persistence.ClaimTaskAsync(
                    taskId,
                    TestContext.Current.CancellationToken
                );
            },
            TestContext.Current.CancellationToken
        );

        bool[] results = await Task.WhenAll(first, second);

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(PersistedTaskStatus.Processing, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_WhenRowBecameTerminal_DoesNotResurrectIt()
    {
        // Regression guard: the reaper used the unguarded RetryAsync, so a row that completed or was
        // canceled while the task was dead could be flipped back to Pending and re-run.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Completed);
        var deadTask = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[taskId] = deadTask;

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(taskId));
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
        Assert.False(runningTasks.ContainsKey(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_WhenRowAlreadyTerminal_DoesNotEmitContradictoryCanceledStatus()
    {
        // Regression guard: CancelCurrent marked the in-memory task Canceled and raised
        // StatusChanged even when the guarded cancel affected no row because the row was already
        // terminal, telling the UI a status the database never had.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Completed);
        var workTask = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[taskId] = workTask;

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += task =>
        {
            lock (emitted)
            {
                emitted.Add(task.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.CancelCurrent(workTask);

        Assert.Equal(PersistedTaskStatus.Processing, workTask.Status);
        lock (emitted)
        {
            Assert.DoesNotContain(PersistedTaskStatus.Canceled, emitted);
        }
        Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(taskId));
        Assert.False(_processor.IsRunningRemotely(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueIntegrityRecoveryAsync_WhenNoPendingCheck_EnqueuesOnePendingCheck()
    {
        Library library = await SeedLibraryAsync();

        await _processor.EnqueueIntegrityRecoveryAsync(library);

        await using ApplicationDbContext verify = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        List<PersistedTask> checks = (
            await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(TestContext.Current.CancellationToken)
        )
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id)
            .ToList();
        PersistedTask enqueued = Assert.Single(checks);
        Assert.Equal(PersistedTaskStatus.Pending, enqueued.Status);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(PersistedTaskStatus.Pending, false)]
    [InlineData(PersistedTaskStatus.Processing, true)]
    public async Task EnqueueIntegrityRecoveryAsync_SkipsPendingDuplicateButSchedulesFollowUpBehindProcessing(
        PersistedTaskStatus existingStatus,
        bool shouldEnqueueFollowUp
    )
    {
        Library library = await SeedLibraryAsync();
        int existingTaskId;
        await using (
            ApplicationDbContext seed = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            )
        )
        {
            var existing = new PersistedTask
            {
                Data = new LibraryIntegrityCheckTask(library),
                Status = existingStatus,
                Order = 1,
            };
            seed.PersistedTasks.Add(existing);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
            existingTaskId = existing.Id;
        }

        Exception? exception = await Record.ExceptionAsync(() =>
            _processor.EnqueueIntegrityRecoveryAsync(library)
        );

        Assert.Null(exception);
        await using ApplicationDbContext verify = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        List<PersistedTask> checks = (
            await verify
                .PersistedTasks.AsNoTracking()
                .ToListAsync(TestContext.Current.CancellationToken)
        )
            .Where(t => t.Data is LibraryIntegrityCheckTask check && check.LibraryId == library.Id)
            .ToList();
        PersistedTask existingPreserved = Assert.Single(checks, t => t.Id == existingTaskId);
        Assert.Equal(existingStatus, existingPreserved.Status);
        if (shouldEnqueueFollowUp)
        {
            PersistedTask followUp = Assert.Single(checks, t => t.Id != existingTaskId);
            Assert.Equal(PersistedTaskStatus.Pending, followUp.Status);
        }
        else
        {
            Assert.Single(checks);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnqueueIntegrityRecoveryAsync_WhenScopeProviderFails_DoesNotThrow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = await SeedLibraryAsync();
        var throwingScopeFactory = Substitute.For<IServiceScopeFactory>();
        var badScope = Substitute.For<IServiceScope>();
        badScope.ServiceProvider.Returns<IServiceProvider>(_ =>
            throw new InvalidOperationException("scope unavailable")
        );
        throwingScopeFactory.CreateScope().Returns(badScope);
        var processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            throwingScopeFactory,
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            new TaskPersistenceService(throwingScopeFactory)
        );

        Exception? exception = await Record.ExceptionAsync(() =>
            processor.EnqueueIntegrityRecoveryAsync(library)
        );

        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenLibraryRootsAreEqual_FailsUpscaleTaskWithoutHandoffAndPreservesOriginal()
    {
        string sharedRoot = Directory.CreateTempSubdirectory("dist-equal-root-").FullName;
        try
        {
            string relativePath = "Series/Ch1.cbz";
            string sourcePath = Path.Combine(sharedRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            byte[] originalBytes = [1, 2, 3, 4];
            await File.WriteAllBytesAsync(
                sourcePath,
                originalBytes,
                TestContext.Current.CancellationToken
            );

            (int chapterId, int profileId) = await SeedUpscaleChapterAsync(
                sharedRoot,
                sharedRoot,
                relativePath,
                TestContext.Current.CancellationToken
            );

            await _taskQueue.EnqueueAsync(
                new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId }
            );
            int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
            await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_999, 1));

            var serviceCts = new CancellationTokenSource();
            await _processor.StartAsync(serviceCts.Token);
            try
            {
                PersistedTask? handedOff = await _processor.GetTask(
                    TestContext.Current.CancellationToken
                );
                Assert.NotNull(handedOff);
                Assert.IsType<DetectSplitCandidatesTask>(handedOff!.Data);
            }
            finally
            {
                await serviceCts.CancelAsync();
                await _processor.StopAsync(CancellationToken.None);
            }

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(
                originalBytes,
                await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
            );
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
            await using ApplicationDbContext verify = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            );
            Chapter verified = await verify
                .Chapters.Include(c => c.Manga)
                .FirstAsync(c => c.Id == chapterId, TestContext.Current.CancellationToken);
            Assert.False(verified.IsUpscaled);
            Assert.Empty(
                Directory.GetFiles(sharedRoot, ".miwu-*.tmp", SearchOption.AllDirectories)
            );
        }
        finally
        {
            Directory.Delete(sharedRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenUpscaledRootIsSymlinkToNotUpscaledRoot_FailsUpscaleTaskWithoutHandoff()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        string originalRoot = Directory.CreateTempSubdirectory("dist-symlink-original-").FullName;
        string linkedRoot = Path.Combine(Path.GetTempPath(), "dist-symlink-root-" + Guid.NewGuid());
        try
        {
            bool linked = true;
            try
            {
                Directory.CreateSymbolicLink(linkedRoot, originalRoot);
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

            string relativePath = "Series/Ch1.cbz";
            string sourcePath = Path.Combine(originalRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            byte[] originalBytes = [5, 6, 7, 8];
            await File.WriteAllBytesAsync(
                sourcePath,
                originalBytes,
                TestContext.Current.CancellationToken
            );

            (int chapterId, int profileId) = await SeedUpscaleChapterAsync(
                originalRoot,
                linkedRoot,
                relativePath,
                TestContext.Current.CancellationToken
            );

            await _taskQueue.EnqueueAsync(
                new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId }
            );
            int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
            await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_998, 1));

            var serviceCts = new CancellationTokenSource();
            await _processor.StartAsync(serviceCts.Token);
            try
            {
                PersistedTask? handedOff = await _processor.GetTask(
                    TestContext.Current.CancellationToken
                );
                Assert.NotNull(handedOff);
                Assert.IsType<DetectSplitCandidatesTask>(handedOff!.Data);
            }
            finally
            {
                await serviceCts.CancelAsync();
                await _processor.StopAsync(CancellationToken.None);
            }

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(
                originalBytes,
                await File.ReadAllBytesAsync(sourcePath, TestContext.Current.CancellationToken)
            );
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
            await using ApplicationDbContext verify = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            );
            Chapter verified = await verify
                .Chapters.Include(c => c.Manga)
                .FirstAsync(c => c.Id == chapterId, TestContext.Current.CancellationToken);
            Assert.False(verified.IsUpscaled);
        }
        finally
        {
            if (Directory.Exists(linkedRoot))
            {
                Directory.Delete(linkedRoot);
            }

            Directory.Delete(originalRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenUpscaledTargetSymlinkAliasesOriginal_FailsUpscaleTaskWithoutHandoff()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        string originalRoot = Directory.CreateTempSubdirectory("dist-target-original-").FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("dist-target-upscaled-").FullName;
        string? targetPath = null;
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            string originalPath = Path.Combine(originalRoot, relativePath);
            targetPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            byte[] originalBytes = [9, 8, 7, 6];
            await File.WriteAllBytesAsync(
                originalPath,
                originalBytes,
                TestContext.Current.CancellationToken
            );
            bool linked = true;
            try
            {
                File.CreateSymbolicLink(targetPath, originalPath);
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
            Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, targetPath));

            (int chapterId, int profileId) = await SeedUpscaleChapterAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                TestContext.Current.CancellationToken
            );

            await _taskQueue.EnqueueAsync(
                new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId }
            );
            int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
            await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_997, 1));

            var serviceCts = new CancellationTokenSource();
            await _processor.StartAsync(serviceCts.Token);
            try
            {
                PersistedTask? handedOff = await _processor.GetTask(
                    TestContext.Current.CancellationToken
                );
                Assert.NotNull(handedOff);
                Assert.IsType<DetectSplitCandidatesTask>(handedOff!.Data);
            }
            finally
            {
                await serviceCts.CancelAsync();
                await _processor.StopAsync(CancellationToken.None);
            }

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(
                originalBytes,
                await File.ReadAllBytesAsync(originalPath, TestContext.Current.CancellationToken)
            );
            Assert.True(File.Exists(targetPath));
            Assert.NotNull(new FileInfo(targetPath).LinkTarget);
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
            await using ApplicationDbContext verify = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            );
            Chapter verified = await verify
                .Chapters.Include(c => c.Manga)
                .FirstAsync(c => c.Id == chapterId, TestContext.Current.CancellationToken);
            Assert.False(verified.IsUpscaled);
        }
        finally
        {
            if (targetPath is not null && File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenUpscaledRootIsUnavailable_FailsUpscaleTaskWithoutHandoff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory
            .CreateTempSubdirectory("dist-unavailable-original-")
            .FullName;
        string missingUpscaledRoot = Path.Combine(
            Path.GetTempPath(),
            "dist-missing-upscaled-" + Guid.NewGuid().ToString("N")
        );
        try
        {
            string relativePath = "Series/Ch1.cbz";
            string sourcePath = Path.Combine(originalRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            byte[] originalBytes = [1, 2, 3];
            await File.WriteAllBytesAsync(sourcePath, originalBytes, ct);
            (int chapterId, int profileId) = await SeedUpscaleChapterAsync(
                originalRoot,
                missingUpscaledRoot,
                relativePath,
                ct
            );

            await _taskQueue.EnqueueAsync(
                new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId }
            );
            int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
            await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_996, 1));

            var serviceCts = new CancellationTokenSource();
            await _processor.StartAsync(serviceCts.Token);
            try
            {
                PersistedTask? handedOff = await _processor.GetTask(ct);
                Assert.NotNull(handedOff);
                Assert.IsType<DetectSplitCandidatesTask>(handedOff!.Data);
            }
            finally
            {
                await serviceCts.CancelAsync();
                await _processor.StopAsync(CancellationToken.None);
            }

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
        }
        finally
        {
            Directory.Delete(originalRoot, recursive: true);
            if (Directory.Exists(missingUpscaledRoot))
            {
                Directory.Delete(missingUpscaledRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenTargetIsCrossChapterOriginalSymlink_FailsUpscaleTaskWithoutHandoff()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory.CreateTempSubdirectory("dist-cross-original-").FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("dist-cross-upscaled-").FullName;
        string? targetPath = null;
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            const string otherRelative = "Series/Other.cbz";
            string originalPath = Path.Combine(originalRoot, relativePath);
            string otherOriginalPath = Path.Combine(originalRoot, otherRelative);
            targetPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            byte[] originalBytes = [1, 2, 3];
            byte[] otherBytes = [9, 9, 9];
            await File.WriteAllBytesAsync(originalPath, originalBytes, ct);
            await File.WriteAllBytesAsync(otherOriginalPath, otherBytes, ct);
            Assert.SkipWhen(
                !TryCreateFileLink(targetPath, otherOriginalPath),
                "Symbolic links are not supported in this environment."
            );

            (int chapterId, int profileId) = await SeedUpscaleChapterAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
            {
                var chapter = await seed
                    .Chapters.Include(c => c.Manga)
                    .FirstAsync(c => c.Id == chapterId, ct);
                seed.Chapters.Add(
                    new Chapter
                    {
                        Manga = chapter.Manga,
                        FileName = "Other.cbz",
                        RelativePath = otherRelative,
                    }
                );
                await seed.SaveChangesAsync(ct);
            }

            await _taskQueue.EnqueueAsync(
                new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId }
            );
            int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
            await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_995, 1));

            var serviceCts = new CancellationTokenSource();
            await _processor.StartAsync(serviceCts.Token);
            try
            {
                PersistedTask? handedOff = await _processor.GetTask(ct);
                Assert.NotNull(handedOff);
                Assert.IsType<DetectSplitCandidatesTask>(handedOff!.Data);
            }
            finally
            {
                await serviceCts.CancelAsync();
                await _processor.StopAsync(CancellationToken.None);
            }

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginalPath, ct));
            Assert.NotNull(new FileInfo(targetPath).LinkTarget);
            await _metadata.DidNotReceive().PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>());
            await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
            Chapter verified = await verify
                .Chapters.Include(c => c.Manga)
                .FirstAsync(c => c.Id == chapterId, ct);
            Assert.False(verified.IsUpscaled);
        }
        finally
        {
            if (targetPath is not null && File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenExistingTargetIsUnverified_FailsWithoutMarkingUpscaled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory
            .CreateTempSubdirectory("dist-unverified-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("dist-unverified-upscaled-")
            .FullName;
        try
        {
            string relativePath = "Series/Ch1.cbz";
            string originalPath = Path.Combine(originalRoot, relativePath);
            string targetPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await File.WriteAllBytesAsync(originalPath, [1, 2, 3], ct);
            await File.WriteAllBytesAsync(targetPath, "unrelated archive"u8.ToArray(), ct);
            byte[] targetBytes = await File.ReadAllBytesAsync(targetPath, ct);

            (int chapterId, int profileId) = await SeedUpscaleChapterAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            _metadata
                .PagesEqualAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(Task.FromResult(true));

            await _taskQueue.EnqueueAsync(
                new UpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId }
            );
            int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;
            await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_994, 1));

            var serviceCts = new CancellationTokenSource();
            await _processor.StartAsync(serviceCts.Token);
            try
            {
                PersistedTask? handedOff = await _processor.GetTask(ct);
                Assert.NotNull(handedOff);
                Assert.IsType<DetectSplitCandidatesTask>(handedOff!.Data);
            }
            finally
            {
                await serviceCts.CancelAsync();
                await _processor.StopAsync(CancellationToken.None);
            }

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(targetBytes, await File.ReadAllBytesAsync(targetPath, ct));
            await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
            Chapter verified = await verify
                .Chapters.Include(c => c.Manga)
                .FirstAsync(c => c.Id == chapterId, ct);
            Assert.False(verified.IsUpscaled);
        }
        finally
        {
            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WhenUpscaledTargetSymlinkAliasesOriginal_FailsWithoutAnalysis()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory.CreateTempSubdirectory("dist-prep-original-").FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("dist-prep-upscaled-").FullName;
        string? targetPath = null;
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            string originalPath = Path.Combine(originalRoot, relativePath);
            targetPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            byte[] originalBytes = [1, 1, 2, 3];
            await File.WriteAllBytesAsync(originalPath, originalBytes, ct);
            Assert.SkipWhen(
                !TryCreateFileLink(targetPath, originalPath),
                "Symbolic links are not supported in this environment."
            );
            Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, targetPath));

            (_, int chapterId, int profileId) = await SeedChapterForRepairAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            int taskId = await SeedRepairTaskForChapterAsync(chapterId, profileId, ct);

            DistributedUpscaleTaskProcessor.RepairPreparationOutcome outcome =
                await InvokePrepareRepairTaskForRemoteReadFailedAsync(taskId);

            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Terminal,
                outcome
            );
            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.True(File.Exists(targetPath));
            Assert.NotNull(new FileInfo(targetPath).LinkTarget);
            await _metadata
                .DidNotReceive()
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>());
            _repairService
                .DidNotReceive()
                .PrepareRepairContext(
                    Arg.Any<PageDifferenceResult>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<bool>()
                );
        }
        finally
        {
            if (targetPath is not null && File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WhenTargetIsCrossChapterOriginalSymlink_FailsWithoutAnalysis()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory
            .CreateTempSubdirectory("dist-prep-cross-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("dist-prep-cross-upscaled-")
            .FullName;
        string? targetPath = null;
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            const string otherRelative = "Series/Other.cbz";
            string otherOriginalPath = Path.Combine(originalRoot, otherRelative);
            targetPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            byte[] otherBytes = [4, 5, 6];
            await File.WriteAllBytesAsync(otherOriginalPath, otherBytes, ct);
            Assert.SkipWhen(
                !TryCreateFileLink(targetPath, otherOriginalPath),
                "Symbolic links are not supported in this environment."
            );

            (_, int chapterId, int profileId) = await SeedChapterForRepairAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
            {
                var chapter = await seed
                    .Chapters.Include(c => c.Manga)
                    .FirstAsync(c => c.Id == chapterId, ct);
                seed.Chapters.Add(
                    new Chapter
                    {
                        Manga = chapter.Manga,
                        FileName = "Other.cbz",
                        RelativePath = otherRelative,
                    }
                );
                await seed.SaveChangesAsync(ct);
            }
            int taskId = await SeedRepairTaskForChapterAsync(chapterId, profileId, ct);

            DistributedUpscaleTaskProcessor.RepairPreparationOutcome outcome =
                await InvokePrepareRepairTaskForRemoteReadFailedAsync(taskId);

            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Terminal,
                outcome
            );
            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginalPath, ct));
            Assert.NotNull(new FileInfo(targetPath).LinkTarget);
            await _metadata
                .DidNotReceive()
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>());
            _repairService
                .DidNotReceive()
                .PrepareRepairContext(
                    Arg.Any<PageDifferenceResult>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<bool>()
                );
        }
        finally
        {
            if (targetPath is not null && File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WithForcedPageStems_PreparedWithForcedStemsAndEffectiveProgress()
    {
        // The raw difference is empty (the forced page exists in both archives), but the forced
        // stem must still drive preparation: it joins the effective missing set, reaches
        // PrepareRepairContext as the forced-stem list, creates the remote repair state and counts
        // toward the progress total. The stale old-extension output removal itself happens inside
        // the real RepairService and is covered by its own tests plus the end-to-end page-stream
        // test; this harness substitutes IRepairService.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory
            .CreateTempSubdirectory("dist-prep-forced-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("dist-prep-forced-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            string originalPath = Path.Combine(originalRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            // RepairPageSelection reads the real source archive to validate the forced stems, so
            // it must be a valid CBZ holding the forced stem.
            CreateZipCbz(originalPath, ("001.jpg", "original 001"), ("002.jpg", "original 002"));
            CreateZipCbz(upscaledPath, ("001.webp", "upscaled 001"), ("002.webp", "upscaled 002"));

            (_, int chapterId, int profileId) = await SeedChapterForRepairAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            int taskId = await SeedRepairTaskForChapterAsync(chapterId, profileId, ct, ["001"]);

            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(new PageDifferenceResult([], []));

            string workDirectory = Directory
                .CreateTempSubdirectory("dist-prep-forced-work-")
                .FullName;
            try
            {
                string preparedCbz = Path.Combine(workDirectory, "upscaled_missing_pages.cbz");
                await File.WriteAllTextAsync(preparedCbz, "prepared", ct);
                _repairService
                    .PrepareRepairContext(
                        Arg.Any<PageDifferenceResult>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<ILogger>(),
                        Arg.Any<bool>(),
                        Arg.Any<IReadOnlyCollection<string>?>()
                    )
                    .Returns(_ => new RepairContext
                    {
                        WorkDirectory = workDirectory,
                        UpscaledMissingCbz = preparedCbz,
                    });

                PersistedTask persistedTask = await GetDetachedTaskAsync(taskId);
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome outcome =
                    await InvokePrepareRepairTaskForRemoteAsync(persistedTask);

                Assert.Equal(
                    DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Prepared,
                    outcome
                );

                // The forced stem reached PrepareRepairContext, and the effective difference (the
                // forced stem joined the empty raw missing set) drove the progress total.
                _repairService
                    .Received(1)
                    .PrepareRepairContext(
                        // Collection expressions are not allowed inside NSubstitute's expression
                        // trees, so the expected stems use an explicit array.
                        Arg.Is<PageDifferenceResult>(d =>
                            d.MissingPages.SequenceEqual(new[] { "001" })
                        ),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<ILogger>(),
                        Arg.Any<bool>(),
                        Arg.Is<IReadOnlyCollection<string>>(s => s.SequenceEqual(new[] { "001" }))
                    );
                Assert.NotNull(_processor.GetRemoteRepairState(taskId));
                Assert.Equal(1, persistedTask.Data.Progress.Total);
            }
            finally
            {
                Directory.Delete(workDirectory, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenRepairMetadataApplicationThrows_PreservesRepairedArchiveAndEnqueuesIntegrityRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory
            .CreateTempSubdirectory("dist-remote-meta-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("dist-remote-meta-upscaled-")
            .FullName;
        string missingCbz = Path.Combine(
            Path.GetTempPath(),
            $"dist-remote-missing-{Guid.NewGuid():N}.cbz"
        );
        string workDirectory = Path.Combine(
            Path.GetTempPath(),
            $"dist-remote-work-{Guid.NewGuid():N}"
        );
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            string originalPath = Path.Combine(originalRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            byte[] originalBytes = [1, 2, 3];
            byte[] repairedBytes = "repaired-archive-bytes"u8.ToArray();
            await File.WriteAllBytesAsync(originalPath, originalBytes, ct);
            await File.WriteAllBytesAsync(upscaledPath, repairedBytes, ct);
            await File.WriteAllBytesAsync(missingCbz, "upscaled-missing"u8.ToArray(), ct);
            Directory.CreateDirectory(workDirectory);

            (int libraryId, int chapterId, int profileId) = await SeedChapterForRepairAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            int taskId = await SeedRepairTaskForChapterAsync(chapterId, profileId, ct);

            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(new PageDifferenceResult(["missing.png"], []));
            _metadataChanger
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                )
                .Returns(Task.FromException(new InvalidOperationException("metadata failure")));

            Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState> states =
                GetPrivateField<Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState>>(
                    _processor,
                    "remoteRepairStates"
                );
            states[taskId] = new DistributedUpscaleTaskProcessor.RemoteRepairState
            {
                UpscaledMissingPagesCbzPath = missingCbz,
                RepairContext = new RepairContext { WorkDirectory = workDirectory },
            };

            await _processor.TaskCompleted(taskId);

            Assert.Equal(PersistedTaskStatus.Completed, await GetStatusAsync(taskId));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(repairedBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            _repairService
                .Received(1)
                .MergeRepairResults(
                    Arg.Any<RepairContext>(),
                    upscaledPath,
                    Arg.Any<ILogger>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    chapterId,
                    Arg.Is<IReadOnlyCollection<string?>>(roots =>
                        roots.Contains(originalRoot) && roots.Contains(upscaledRoot)
                    ),
                    Arg.Any<Func<OriginalArchiveIndex?>>()
                );
            await _metadataChanger
                .Received(1)
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Is<Chapter>(c => c.Id == chapterId),
                    "Series",
                    upscaledPath
                );
            await _chapterChangedNotifier
                .Received(1)
                .Notify(Arg.Is<Chapter>(c => c.Id == chapterId), true);
            await _integrityTaskQueue
                .Received(1)
                .EnqueueAsync(Arg.Is<LibraryIntegrityCheckTask>(t => t.LibraryId == libraryId));
            Assert.False(states.ContainsKey(taskId));
            Assert.False(File.Exists(missingCbz));
        }
        finally
        {
            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            if (File.Exists(missingCbz))
            {
                File.Delete(missingCbz);
            }

            if (Directory.Exists(workDirectory))
            {
                Directory.Delete(workDirectory, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenUpscaledTargetSymlinkAliasesOriginal_FailsWithoutMergeOrAnalysis()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory.CreateTempSubdirectory("dist-alias-original-").FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("dist-alias-upscaled-").FullName;
        string missingCbz = Path.Combine(
            Path.GetTempPath(),
            $"dist-alias-missing-{Guid.NewGuid():N}.cbz"
        );
        string? targetPath = null;
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            string originalPath = Path.Combine(originalRoot, relativePath);
            targetPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            byte[] originalBytes = [4, 5, 6];
            await File.WriteAllBytesAsync(originalPath, originalBytes, ct);
            Assert.SkipWhen(
                !TryCreateFileLink(targetPath, originalPath),
                "Symbolic links are not supported in this environment."
            );
            Assert.True(ArchiveFileSafety.IsProvenSameEntry(originalPath, targetPath));
            await File.WriteAllBytesAsync(missingCbz, "upscaled-missing"u8.ToArray(), ct);

            (_, int chapterId, int profileId) = await SeedChapterForRepairAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            int taskId = await SeedRepairTaskForChapterAsync(chapterId, profileId, ct);

            Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState> states =
                GetPrivateField<Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState>>(
                    _processor,
                    "remoteRepairStates"
                );
            states[taskId] = new DistributedUpscaleTaskProcessor.RemoteRepairState
            {
                UpscaledMissingPagesCbzPath = missingCbz,
                RepairContext = new RepairContext(),
            };

            await _processor.TaskCompleted(taskId);

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.True(File.Exists(targetPath));
            Assert.NotNull(new FileInfo(targetPath).LinkTarget);
            await _metadata
                .DidNotReceive()
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>());
            _repairService
                .DidNotReceive()
                .MergeRepairResults(
                    Arg.Any<RepairContext>(),
                    Arg.Any<string>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    Arg.Any<int>(),
                    Arg.Any<IReadOnlyCollection<string?>>(),
                    Arg.Any<Func<OriginalArchiveIndex?>>()
                );
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
            await _integrityTaskQueue
                .DidNotReceive()
                .EnqueueAsync(Arg.Any<LibraryIntegrityCheckTask>());
            Assert.False(states.ContainsKey(taskId));
            Assert.False(File.Exists(missingCbz));
        }
        finally
        {
            if (targetPath is not null && File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            if (File.Exists(missingCbz))
            {
                File.Delete(missingCbz);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenTargetIsCrossChapterOriginalSymlink_FailsWithoutMergeOrAnalysis()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Directory
            .CreateTempSubdirectory("dist-done-cross-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("dist-done-cross-upscaled-")
            .FullName;
        string missingCbz = Path.Combine(
            Path.GetTempPath(),
            $"dist-done-cross-missing-{Guid.NewGuid():N}.cbz"
        );
        string? targetPath = null;
        try
        {
            const string relativePath = "Series/Ch1.cbz";
            const string otherRelative = "Series/Other.cbz";
            string otherOriginalPath = Path.Combine(originalRoot, otherRelative);
            targetPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(otherOriginalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            byte[] otherBytes = [4, 5, 6];
            await File.WriteAllBytesAsync(otherOriginalPath, otherBytes, ct);
            Assert.SkipWhen(
                !TryCreateFileLink(targetPath, otherOriginalPath),
                "Symbolic links are not supported in this environment."
            );
            await File.WriteAllBytesAsync(missingCbz, "upscaled-missing"u8.ToArray(), ct);

            (_, int chapterId, int profileId) = await SeedChapterForRepairAsync(
                originalRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await using (ApplicationDbContext seed = await _database.CreateContextAsync(ct))
            {
                var chapter = await seed
                    .Chapters.Include(c => c.Manga)
                    .FirstAsync(c => c.Id == chapterId, ct);
                seed.Chapters.Add(
                    new Chapter
                    {
                        Manga = chapter.Manga,
                        FileName = "Other.cbz",
                        RelativePath = otherRelative,
                    }
                );
                await seed.SaveChangesAsync(ct);
            }
            int taskId = await SeedRepairTaskForChapterAsync(chapterId, profileId, ct);

            Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState> states =
                GetPrivateField<Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState>>(
                    _processor,
                    "remoteRepairStates"
                );
            states[taskId] = new DistributedUpscaleTaskProcessor.RemoteRepairState
            {
                UpscaledMissingPagesCbzPath = missingCbz,
                RepairContext = new RepairContext(),
            };

            await _processor.TaskCompleted(taskId);

            Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
            Assert.Equal(otherBytes, await File.ReadAllBytesAsync(otherOriginalPath, ct));
            Assert.NotNull(new FileInfo(targetPath).LinkTarget);
            await _metadata
                .DidNotReceive()
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>());
            _repairService
                .DidNotReceive()
                .MergeRepairResults(
                    Arg.Any<RepairContext>(),
                    Arg.Any<string>(),
                    Arg.Any<ILogger>(),
                    Arg.Any<OriginalArchiveIndex>(),
                    Arg.Any<int>(),
                    Arg.Any<IReadOnlyCollection<string?>>(),
                    Arg.Any<Func<OriginalArchiveIndex?>>()
                );
            await _metadataChanger
                .DidNotReceive()
                .ApplyMangaTitleToUpscaledAsync(
                    Arg.Any<Chapter>(),
                    Arg.Any<string>(),
                    Arg.Any<string>()
                );
            Assert.False(states.ContainsKey(taskId));
            Assert.False(File.Exists(missingCbz));
        }
        finally
        {
            if (targetPath is not null && File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }

            Directory.Delete(originalRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            if (File.Exists(missingCbz))
            {
                File.Delete(missingCbz);
            }
        }
    }

    private static bool TryCreateFileLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            return false;
        }
    }

    private async Task<(int LibraryId, int ChapterId, int ProfileId)> SeedChapterForRepairAsync(
        string notUpscaledRoot,
        string upscaledRoot,
        string relativePath,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var profile = new UpscalerProfile
        {
            Name = "Distribution Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var library = new Library
        {
            Name = "Distribution Library",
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
        seed.Libraries.Add(library);
        seed.UpscalerProfiles.Add(profile);
        await seed.SaveChangesAsync(cancellationToken);
        return (library.Id, chapter.Id, profile.Id);
    }

    private async Task<int> SeedRepairTaskForChapterAsync(
        int chapterId,
        int profileId,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? reupscalePageStems = null
    )
    {
        using IServiceScope scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var data = new RepairUpscaleTask { ChapterId = chapterId, UpscalerProfileId = profileId };
        if (reupscalePageStems is not null)
        {
            data.ReupscalePageStems.AddRange(reupscalePageStems);
        }

        var task = new PersistedTask
        {
            Data = data,
            Status = PersistedTaskStatus.Processing,
            Order = 1,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(cancellationToken);
        return task.Id;
    }

    private static void CreateZipCbz(string path, params (string Name, string Content)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, string content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(System.Text.Encoding.UTF8.GetBytes(content));
        }
    }

    private async Task<(int ChapterId, int ProfileId)> SeedUpscaleChapterAsync(
        string notUpscaledRoot,
        string upscaledRoot,
        string relativePath,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            cancellationToken
        );
        var profile = new UpscalerProfile
        {
            Name = "Distribution Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        var library = new Library
        {
            Name = "Distribution Library",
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
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        library.MangaSeries.Add(manga);
        seed.Libraries.Add(library);
        seed.UpscalerProfiles.Add(profile);
        await seed.SaveChangesAsync(cancellationToken);
        return (chapter.Id, profile.Id);
    }

    private async Task<Library> SeedLibraryAsync()
    {
        var library = new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = Path.Combine(
                Path.GetTempPath(),
                "processor-test-not-upscaled"
            ),
            UpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "processor-test-upscaled"),
        };
        await using ApplicationDbContext seed = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        seed.Libraries.Add(library);
        await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        return library;
    }

    private async Task<PersistedTaskStatus?> GetStatusAsync(int id)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? task = await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, TestContext.Current.CancellationToken);
        return task?.Status;
    }

    private async Task<int> GetRetryCountAsync(int id)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        PersistedTask? task = await db
            .PersistedTasks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, TestContext.Current.CancellationToken);
        return task?.RetryCount ?? -1;
    }

    private async Task<PersistedTaskStatus?> WaitForStatusAsync(
        int id,
        PersistedTaskStatus expected
    )
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        PersistedTaskStatus? status = null;
        while (DateTime.UtcNow < deadline)
        {
            status = await GetStatusAsync(id);
            if (status == expected)
            {
                return status;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        return status;
    }

    private async Task<int> SeedTaskAsync(PersistedTaskStatus status, int retryCount = 0)
    {
        using IServiceScope scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var task = new PersistedTask
        {
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = status,
            RetryCount = retryCount,
            Order = 1,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return task.Id;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WhenWorkerCancelsPreparation_RequeuesWithoutIncrementingRetry()
    {
        // A worker disconnect is an infrastructure event, not a task failure: the task must be
        // requeued promptly without consuming its RetryFor budget.
        int taskId = await SeedRepairTaskAsync(retryFor: 3, retryCount: 0);

        DistributedUpscaleTaskProcessor.RepairPreparationOutcome prepared =
            await InvokePrepareRepairTaskForRemoteAsync(taskId);

        Assert.Equal(DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Requeued, prepared);
        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WhenWorkerCancelsRepeatedly_NeverFails()
    {
        // Repeated worker disconnects must never terminal-fail the task nor consume its retry budget.
        int taskId = await SeedRepairTaskAsync(retryCount: 0);

        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Requeued,
                await InvokePrepareRepairTaskForRemoteAsync(taskId)
            );
            Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
            Assert.Equal(0, await GetRetryCountAsync(taskId));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WhenWorkerCancelsWithNoRetryBudget_StaysPending()
    {
        // A RetryFor of 1 must not turn an infrastructure event into a terminal failure.
        int taskId = await SeedRepairTaskAsync(retryFor: 1, retryCount: 0);

        DistributedUpscaleTaskProcessor.RepairPreparationOutcome prepared =
            await InvokePrepareRepairTaskForRemoteAsync(taskId);

        Assert.Equal(DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Requeued, prepared);
        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WhenSourceStaysUnreadable_FailsAfterTheBudget()
    {
        // Regression guard: a permanently unreadable source was deferred for ever without consuming
        // a retry budget, so the task could neither complete nor fail. It must fail once the
        // consecutive transient-preparation budget is exhausted.
        await using ApplicationDbContext ctx = _database.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);
        var profile = new UpscalerProfile
        {
            Name = "Default",
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = "Series/Ch1.cbz";
        string sourcePath = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, "source");
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        var task = new PersistedTask
        {
            Data = new RepairUpscaleTask
            {
                ChapterId = chapter.Id,
                UpscalerProfileId = profile.Id,
                RetryFor = 3,
            },
            Status = PersistedTaskStatus.Processing,
            Order = 1,
        };
        ctx.PersistedTasks.Add(task);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
        int taskId = task.Id;

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult([], []) { ReadFailed = true });

        // The attempts within the budget defer without failing or consuming the retry count.
        for (int attempt = 1; attempt < 3; attempt++)
        {
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Requeued,
                await InvokePrepareRepairTaskForRemoteReadFailedAsync(taskId)
            );
            Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
            Assert.Equal(0, await GetRetryCountAsync(taskId));
        }

        // The budget-th consecutive failure terminalises the task instead of cycling for ever.
        Assert.Equal(
            DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Terminal,
            await InvokePrepareRepairTaskForRemoteReadFailedAsync(taskId)
        );
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_AfterATerminalExit_DoesNotCarryTheTransientStreak()
    {
        // A ReadFailed streak must not survive a terminal exit for the task. If it does, the next
        // ReadFailed reaches the budget one attempt early and the entry outlives the task for the
        // process lifetime.
        await using ApplicationDbContext ctx = _database.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var lib = new Library
            {
                Name = "Lib",
                NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
                UpscaledLibraryPath = Path.Combine(temp, "up"),
            };
            Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
            Directory.CreateDirectory(lib.UpscaledLibraryPath!);
            var profile = new UpscalerProfile
            {
                Name = "Default",
                CompressionFormat = CompressionFormat.Webp,
                Quality = 80,
                ScalingFactor = ScaleFactor.TwoX,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = lib };
            string rel = "Series/Ch1.cbz";
            string sourcePath = Path.Combine(lib.NotUpscaledLibraryPath, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            File.WriteAllText(sourcePath, "source");
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = rel,
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = profile,
            };
            manga.Chapters.Add(chapter);
            lib.MangaSeries.Add(manga);
            ctx.Libraries.Add(lib);
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

            var task = new PersistedTask
            {
                Data = new RepairUpscaleTask
                {
                    ChapterId = chapter.Id,
                    UpscalerProfileId = profile.Id,
                    RetryFor = 2,
                },
                Status = PersistedTaskStatus.Processing,
                Order = 1,
            };
            ctx.PersistedTasks.Add(task);
            await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
            int taskId = task.Id;

            // One transient failure accumulates a streak of 1 (below the budget of 2).
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(new PageDifferenceResult([], []) { ReadFailed = true });
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Requeued,
                await InvokePrepareRepairTaskForRemoteReadFailedAsync(taskId)
            );

            // A corrupt archive is terminal; the task leaves the preparation path here.
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(new PageDifferenceResult([], []) { Corrupt = true });
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Terminal,
                await InvokePrepareRepairTaskForRemoteReadFailedAsync(taskId)
            );

            // The next transient failure must start a fresh streak (1), not continue at 2 and fail.
            _metadata
                .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(new PageDifferenceResult([], []) { ReadFailed = true });
            Assert.Equal(
                DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Requeued,
                await InvokePrepareRepairTaskForRemoteReadFailedAsync(taskId)
            );
        }
        finally
        {
            Directory.Delete(temp, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueClaimedTask_WhenServiceIsStopping_DoesNotConsumeRetryBudgetOrFail()
    {
        // Service shutdown is not a task failure: it must not consume the retry budget and must not
        // turn the task into a terminal failure.
        int taskId = await SeedRepairTaskAsync(retryFor: 1, retryCount: 0);
        var stoppingToken = new CancellationToken(canceled: true);
        typeof(DistributedUpscaleTaskProcessor)
            .GetField("serviceStoppingToken", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_processor, stoppingToken);

        PersistedTask persistedTask;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            persistedTask = await db
                .PersistedTasks.AsNoTracking()
                .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
        }

        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "RequeueClaimedTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        await (Task)method.Invoke(_processor, new object[] { persistedTask, stoppingToken })!;

        Assert.NotEqual(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueClaimedTask_WhenRowIsTerminal_ReturnsSuccessWithoutResurrectingIt()
    {
        // A row that reached a terminal state while its claim was being handed off must be dropped,
        // not flipped back to Pending: the recovery reports success because there is nothing left
        // to recover.
        int taskId = await SeedRepairTaskAsync(retryFor: 1, retryCount: 0);
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask row = await db.PersistedTasks.FirstAsync(
                t => t.Id == taskId,
                TestContext.Current.CancellationToken
            );
            row.Status = PersistedTaskStatus.Canceled;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        PersistedTask persistedTask = await GetDetachedTaskAsync(taskId);

        bool recovered = await InvokeRequeueClaimedTaskAsync(persistedTask);

        Assert.True(recovered);
        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueClaimedTask_WhenRowWasRemoved_ReturnsSuccessWithoutResurrectingIt()
    {
        // A concurrently removed row must be dropped, not recreated by the requeue path.
        int taskId = await SeedRepairTaskAsync(retryFor: 1, retryCount: 0);
        PersistedTask persistedTask = await GetDetachedTaskAsync(taskId);
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            PersistedTask row = await db.PersistedTasks.FirstAsync(
                t => t.Id == taskId,
                TestContext.Current.CancellationToken
            );
            db.PersistedTasks.Remove(row);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        bool recovered = await InvokeRequeueClaimedTaskAsync(persistedTask);

        Assert.True(recovered);
        Assert.Null(await GetStatusAsync(taskId));
        Assert.Equal(-1, await GetRetryCountAsync(taskId));
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueStrandedTaskAsync_OnTerminalRow_ReturnsZeroAndLeavesRetryCountUntouched()
    {
        // Terminal rows are the source of truth: the recovery must refuse them and must never touch
        // the RetryFor budget.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Canceled, retryCount: 2);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        int affected = await persistence.RequeueStrandedTaskAsync(
            taskId,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, affected);
        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
        Assert.Equal(2, await GetRetryCountAsync(taskId));
    }

    private async Task<bool> InvokeRequeueClaimedTaskAsync(PersistedTask persistedTask)
    {
        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "RequeueClaimedTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var invocation = method.Invoke(
            _processor,
            new object[] { persistedTask, TestContext.Current.CancellationToken }
        )!;
        return await (Task<bool>)invocation;
    }

    private async Task<PersistedTask> GetDetachedTaskAsync(int taskId)
    {
        using IServiceScope scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db
            .PersistedTasks.AsNoTracking()
            .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
    }

    private async Task<int> SeedRepairTaskAsync(int? retryFor = null, int retryCount = 0)
    {
        using IServiceScope scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var data = new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 };
        if (retryFor.HasValue)
        {
            data.RetryFor = retryFor.Value;
        }

        var task = new PersistedTask
        {
            Data = data,
            Status = PersistedTaskStatus.Processing,
            RetryCount = retryCount,
            Order = 1,
        };
        db.PersistedTasks.Add(task);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return task.Id;
    }

    private async Task<DistributedUpscaleTaskProcessor.RepairPreparationOutcome> InvokePrepareRepairTaskForRemoteAsync(
        int taskId
    )
    {
        PersistedTask persistedTask;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            persistedTask = await db
                .PersistedTasks.AsNoTracking()
                .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        using IServiceScope methodScope = _provider.CreateScope();
        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "PrepareRepairTaskForRemote",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var invocation = method.Invoke(
            _processor,
            new object[]
            {
                (RepairUpscaleTask)persistedTask.Data,
                persistedTask,
                methodScope.ServiceProvider,
                cancelled.Token,
            }
        );

        return await (Task<DistributedUpscaleTaskProcessor.RepairPreparationOutcome>)invocation!;
    }

    /// <summary>
    /// Invokes repair preparation with a live token and the caller's
    /// <paramref name="persistedTask" /> instance, so a test can assert on the in-memory progress
    /// the method writes instead of a freshly loaded copy.
    /// </summary>
    private async Task<DistributedUpscaleTaskProcessor.RepairPreparationOutcome> InvokePrepareRepairTaskForRemoteAsync(
        PersistedTask persistedTask
    )
    {
        using IServiceScope methodScope = _provider.CreateScope();
        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "PrepareRepairTaskForRemote",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var invocation = method.Invoke(
            _processor,
            new object[]
            {
                (RepairUpscaleTask)persistedTask.Data,
                persistedTask,
                methodScope.ServiceProvider,
                TestContext.Current.CancellationToken,
            }
        );

        return await (Task<DistributedUpscaleTaskProcessor.RepairPreparationOutcome>)invocation!;
    }

    /// <summary>
    /// Invokes repair preparation with a live token (unlike
    /// <see cref="InvokePrepareRepairTaskForRemoteAsync" />, which cancels to drive the disconnect
    /// path) so the method reaches its <c>ReadFailed</c> branch.
    /// </summary>
    private async Task<DistributedUpscaleTaskProcessor.RepairPreparationOutcome> InvokePrepareRepairTaskForRemoteReadFailedAsync(
        int taskId
    )
    {
        PersistedTask persistedTask = await GetDetachedTaskAsync(taskId);

        using IServiceScope methodScope = _provider.CreateScope();
        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "PrepareRepairTaskForRemote",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var invocation = method.Invoke(
            _processor,
            new object[]
            {
                (RepairUpscaleTask)persistedTask.Data,
                persistedTask,
                methodScope.ServiceProvider,
                TestContext.Current.CancellationToken,
            }
        );

        return await (Task<DistributedUpscaleTaskProcessor.RepairPreparationOutcome>)invocation!;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FailTaskAsync_AfterCancel_DoesNotOverwriteTerminalStateOrInflateRetries()
    {
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Canceled);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        await persistence.FailTaskAsync(taskId, TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FailTaskAsync_CalledTwice_IncrementsRetryCountOnce()
    {
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Processing);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        await persistence.FailTaskAsync(taskId, TestContext.Current.CancellationToken);
        await persistence.FailTaskAsync(taskId, TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
        Assert.Equal(1, await GetRetryCountAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CompleteTaskAsync_AfterFailure_DoesNotOverwriteTerminalState()
    {
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Failed, retryCount: 1);
        var persistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );

        await persistence.CompleteTaskAsync(taskId, TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenWorkerCancelsAfterClaim_RequeuesTaskInsteadOfStrandingIt()
    {
        // Regression guard: a task claimed by the distributed processor was removed from the
        // in-memory set and never added to runningTasks, so a worker disconnect before handoff left
        // its row stranded in Processing (the reaper only scans runningTasks and the replay ignores
        // Processing).
        var serviceCts = new CancellationTokenSource();
        using var requestCts = new CancellationTokenSource();

        var realPersistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );
        var persistence = Substitute.For<ITaskPersistenceService>();
        bool cancelOnFirstClaim = true;
        persistence
            .ClaimTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                bool claimed = await realPersistence.ClaimTaskAsync(
                    (int)ci[0],
                    (CancellationToken)ci[1]
                );
                if (cancelOnFirstClaim)
                {
                    cancelOnFirstClaim = false;
                    // Simulate the worker disconnecting after the claim succeeded but before the
                    // task could be handed off.
                    await requestCts.CancelAsync();
                }

                return claimed;
            });
        persistence
            .CompleteTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => realPersistence.CompleteTaskAsync((int)ci[0], (CancellationToken)ci[1]));
        persistence
            .FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => realPersistence.FailTaskAsync((int)ci[0], (CancellationToken)ci[1]));
        persistence
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                realPersistence.CancelTaskAsync((int)ci[0], (bool)ci[1], (CancellationToken)ci[2])
            );
        persistence
            .RequeueStrandedTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                realPersistence.RequeueStrandedTaskAsync((int)ci[0], (CancellationToken)ci[1])
            );

        var processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            persistence
        );

        // The upscale branch performs a chapter query after the claim, which observes the cancelled
        // token. A disconnect is an infrastructure event, so it is requeued regardless of RetryFor.
        await _taskQueue.EnqueueAsync(
            new UpscaleTask
            {
                ChapterId = 999_999,
                UpscalerProfileId = 999_999,
                RetryFor = 1,
            }
        );
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;

        await processor.StartAsync(serviceCts.Token);

        PersistedTask? first = await processor.GetTask(requestCts.Token);
        Assert.Null(first);

        // GetTask returns as soon as the request token is cancelled, which can happen while the
        // claim is still completing; wait for the processor's recovery to settle.
        PersistedTaskStatus? status = await WaitForStatusAsync(taskId, PersistedTaskStatus.Pending);

        // The claim was persisted as Processing, then the cancellation must put it back to Pending
        // so it is recoverable rather than stranded, without consuming the retry budget.
        Assert.Equal(PersistedTaskStatus.Pending, status);
        Assert.Equal(0, await GetRetryCountAsync(taskId));
        // The missing-chapter skip branch would have failed it; the requeue path must not have run.
        await persistence
            .DidNotReceive()
            .FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());

        // The processor must keep serving later requests.
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(1, 1));
        PersistedTask? second = await processor.GetTask(serviceCts.Token);
        Assert.NotNull(second);
        Assert.IsType<DetectSplitCandidatesTask>(second!.Data);

        await serviceCts.CancelAsync();
        await processor.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenASameChapterApplyBlocksTheHead_ServesTheTaskBehindIt()
    {
        // A Processing apply for chapter 7 blocks a chapter-7 task. DequeueUpscale always returns the
        // queue minimum, so re-enqueuing the blocked task immediately would make every request re-pick
        // it and starve the task behind it; it is re-offered after a delay instead.
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.PersistedTasks.Add(
                new PersistedTask
                {
                    Data = new ApplySplitsTask(7, 1),
                    Status = PersistedTaskStatus.Processing,
                    Order = 0,
                }
            );
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(7, 1));
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(8, 1));

        var serviceCts = new CancellationTokenSource();
        await _processor.StartAsync(serviceCts.Token);
        try
        {
            // The blocked head is deferred, so this request is answered with no task...
            PersistedTask? first = await _processor.GetTask(TestContext.Current.CancellationToken);
            Assert.Null(first);
            Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t =>
                ((DetectSplitCandidatesTask)t.Data).ChapterId == 7
            );

            // ...and the task behind it is served instead of the head being re-picked forever.
            PersistedTask? second = await _processor.GetTask(TestContext.Current.CancellationToken);
            Assert.NotNull(second);
            Assert.Equal(8, ((DetectSplitCandidatesTask)second!.Data).ChapterId);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenRepairPreparationReadFails_AnswersTheRequestAndServesTheTaskBehindIt()
    {
        // Regression guard: the ReadFailed requeue re-added the task to the in-memory queue, so the
        // selection loop read the signal straight back, re-dequeued the same still-unreadable task and
        // starved every other request until the host restarted. It must be deferred and the request
        // answered so the tasks behind it are served.
        await using ApplicationDbContext ctx = _database.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);
        var profile = new UpscalerProfile
        {
            Name = "Default",
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = "Series/Ch1.cbz";
        string sourcePath = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, "source");
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new PageDifferenceResult([], []) { ReadFailed = true });

        await _taskQueue.EnqueueAsync(
            new RepairUpscaleTask { ChapterId = chapter.Id, UpscalerProfileId = profile.Id }
        );
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(999_999, 1));
        int repairTaskId = _taskQueue
            .GetUpscaleSnapshot()
            .Single(t => t.Data is RepairUpscaleTask)
            .Id;

        var serviceCts = new CancellationTokenSource();
        await _processor.StartAsync(serviceCts.Token);
        try
        {
            // The unreadable repair is deferred, so this request is answered with no task...
            PersistedTask? first = await _processor.GetTask(TestContext.Current.CancellationToken);
            Assert.Null(first);
            Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(repairTaskId));
            Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t =>
                t.Data is RepairUpscaleTask
            );

            // ...and the task behind it is served instead of the loop spinning on the unreadable one.
            PersistedTask? second = await _processor.GetTask(TestContext.Current.CancellationToken);
            Assert.NotNull(second);
            Assert.IsType<DetectSplitCandidatesTask>(second!.Data);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_DuringRepairPreparation_CancelsTheClaimedTask()
    {
        // Regression guard: runningTasks was populated only on handoff, so a merge/ingest
        // CancelCurrent during the (long) repair-preparation window no-oped and a remote worker could
        // keep writing a chapter the merge deleted.
        await using ApplicationDbContext ctx = _database.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);
        var profile = new UpscalerProfile
        {
            Name = "Default",
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = "Series/Ch1.cbz";
        string sourcePath = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, "source");
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        var prepareStarted = new ManualResetEventSlim(false);
        var releasePrepare = new ManualResetEventSlim(false);
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(_ =>
            {
                prepareStarted.Set();
                releasePrepare.Wait(TestContext.Current.CancellationToken);
                return Task.FromResult(new PageDifferenceResult([], []) { ReadFailed = true });
            });

        await _taskQueue.EnqueueAsync(
            new RepairUpscaleTask { ChapterId = chapter.Id, UpscalerProfileId = profile.Id }
        );
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;

        var serviceCts = new CancellationTokenSource();
        await _processor.StartAsync(serviceCts.Token);
        try
        {
            Task<PersistedTask?> getTask = _processor.GetTask(
                TestContext.Current.CancellationToken
            );
            Assert.True(
                prepareStarted.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "Repair preparation should have started."
            );

            await _processor.CancelCurrent(new PersistedTask { Id = taskId });

            Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));

            releasePrepare.Set();
            Assert.Null(
                await getTask.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                )
            );
        }
        finally
        {
            releasePrepare.Set();
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancelCurrent_DuringRepairPreparation_WhenPrepared_DoesNotHandOffAndCleansUp()
    {
        // A cancel that lands while preparation is in flight but preparation still returns Prepared
        // must not hand the task to a worker: the worker's page RPCs would be rejected, and the
        // RemoteRepairState/context created after CancelCurrent's own cleanup would leak.
        await using ApplicationDbContext ctx = _database.CreateContext();

        string temp = Directory.CreateTempSubdirectory().FullName;
        var lib = new Library
        {
            Name = "Lib",
            NotUpscaledLibraryPath = Path.Combine(temp, "orig"),
            UpscaledLibraryPath = Path.Combine(temp, "up"),
        };
        Directory.CreateDirectory(lib.NotUpscaledLibraryPath);
        Directory.CreateDirectory(lib.UpscaledLibraryPath!);
        var profile = new UpscalerProfile
        {
            Name = "Default",
            CompressionFormat = CompressionFormat.Webp,
            Quality = 80,
            ScalingFactor = ScaleFactor.TwoX,
        };
        var manga = new Manga { PrimaryTitle = "Series", Library = lib };
        string rel = "Series/Ch1.cbz";
        string sourcePath = Path.Combine(lib.NotUpscaledLibraryPath, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, "source");
        var chapter = new Chapter
        {
            FileName = "Ch1.cbz",
            RelativePath = rel,
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        manga.Chapters.Add(chapter);
        lib.MangaSeries.Add(manga);
        ctx.Libraries.Add(lib);
        await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);

        string workDirectory = Directory.CreateTempSubdirectory().FullName;
        string preparedCbz = Path.Combine(workDirectory, "upscaled_missing_pages.cbz");
        await File.WriteAllTextAsync(
            preparedCbz,
            "prepared",
            TestContext.Current.CancellationToken
        );
        _repairService
            .PrepareRepairContext(
                Arg.Any<PageDifferenceResult>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ILogger>(),
                Arg.Any<bool>(),
                // Production always passes the forced-stem list (empty when none were requested),
                // so the matcher must cover the sixth parameter or the setup never matches.
                Arg.Any<IReadOnlyCollection<string>?>()
            )
            .Returns(_ => new RepairContext
            {
                WorkDirectory = workDirectory,
                UpscaledMissingCbz = preparedCbz,
            });

        var prepareStarted = new ManualResetEventSlim(false);
        var releasePrepare = new ManualResetEventSlim(false);
        _metadata
            .AnalyzePageDifferencesAsync(Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(_ =>
            {
                prepareStarted.Set();
                releasePrepare.Wait(TestContext.Current.CancellationToken);
                return Task.FromResult(new PageDifferenceResult(["page2"], []));
            });

        await _taskQueue.EnqueueAsync(
            new RepairUpscaleTask { ChapterId = chapter.Id, UpscalerProfileId = profile.Id }
        );
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;

        var serviceCts = new CancellationTokenSource();
        await _processor.StartAsync(serviceCts.Token);
        try
        {
            Task<PersistedTask?> getTask = _processor.GetTask(
                TestContext.Current.CancellationToken
            );
            Assert.True(
                prepareStarted.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "Repair preparation should have started."
            );

            await _processor.CancelCurrent(new PersistedTask { Id = taskId });
            Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));

            releasePrepare.Set();
            Assert.Null(
                await getTask.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                )
            );

            Assert.False(_processor.IsRunningRemotely(taskId));
            Assert.Null(_processor.GetRemoteRepairState(taskId));
            Assert.False(File.Exists(preparedCbz));
        }
        finally
        {
            releasePrepare.Set();
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);

            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, true);
            }

            if (Directory.Exists(workDirectory))
            {
                Directory.Delete(workDirectory, true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenHandoffFails_RequeuesWithoutIncrementingRetry()
    {
        // A requester that cancels while the processor hands off the task is an infrastructure event:
        // it must be requeued promptly without consuming the retry budget.
        int taskId = await RunHandoffFailureAsync(retryFor: 3);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenHandoffFailsWithLowRetryBudget_DoesNotFail()
    {
        // A low RetryFor must not turn a failed handoff into a terminal failure; the infrastructure
        // recovery keeps returning the task to Pending.
        int taskId = await RunHandoffFailureAsync(retryFor: 1);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        Assert.Equal(0, await GetRetryCountAsync(taskId));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    /// <summary>
    ///     Drives the distributed processor through the handoff-failure branch: the requester's
    ///     token is cancelled after the claim succeeds but before it can accept the task, so
    ///     <c>tcs.TrySetResult</c> fails. Returns the task id.
    /// </summary>
    private async Task<int> RunHandoffFailureAsync(int retryFor)
    {
        var serviceCts = new CancellationTokenSource();
        using var requestCts = new CancellationTokenSource();

        var realPersistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );
        var persistence = Substitute.For<ITaskPersistenceService>();
        persistence
            .ClaimTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                bool claimed = await realPersistence.ClaimTaskAsync(
                    (int)ci[0],
                    (CancellationToken)ci[1]
                );
                // The requester disconnects after the claim succeeded but before it can accept
                // the task at handoff.
                await requestCts.CancelAsync();
                return claimed;
            });
        persistence
            .CompleteTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => realPersistence.CompleteTaskAsync((int)ci[0], (CancellationToken)ci[1]));
        persistence
            .FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => realPersistence.FailTaskAsync((int)ci[0], (CancellationToken)ci[1]));
        persistence
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                realPersistence.CancelTaskAsync((int)ci[0], (bool)ci[1], (CancellationToken)ci[2])
            );
        persistence
            .RequeueStrandedTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                realPersistence.RequeueStrandedTaskAsync((int)ci[0], (CancellationToken)ci[1])
            );

        var processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            persistence
        );

        // DetectSplitCandidatesTask has no post-claim database query, so the cancelled request
        // reaches the handoff branch instead of throwing earlier.
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(1, 1) { RetryFor = retryFor });
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;

        await processor.StartAsync(serviceCts.Token);

        PersistedTask? first = await processor.GetTask(requestCts.Token);
        Assert.Null(first);

        // Wait for the recovery write to settle. The failed handoff must always return the task to
        // Pending, regardless of its RetryFor budget.
        await WaitForStatusAsync(taskId, PersistedTaskStatus.Pending);

        await serviceCts.CancelAsync();
        await processor.StopAsync(CancellationToken.None);

        return taskId;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenClaimThrowsAfterCommit_RestoresRowAndKeepsServing()
    {
        // Regression guard: ClaimTaskAsync can throw after the row was already committed to
        // Processing. claimedTask used to be assigned only after a successful claim, so that error
        // was recovered by nothing: the task was no longer in the in-memory set, never entered
        // runningTasks, and its row stayed Processing until restart.
        var serviceCts = new CancellationTokenSource();
        var realPersistence = new TaskPersistenceService(
            _provider.GetRequiredService<IServiceScopeFactory>()
        );
        var persistence = Substitute.For<ITaskPersistenceService>();
        bool firstClaim = true;
        persistence
            .ClaimTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                if (firstClaim)
                {
                    firstClaim = false;
                    // Commit the claim, then fail before the processor can track it.
                    await realPersistence.ClaimTaskAsync((int)ci[0], (CancellationToken)ci[1]);
                    throw new InvalidOperationException("claim failed after commit");
                }

                return await realPersistence.ClaimTaskAsync((int)ci[0], (CancellationToken)ci[1]);
            });
        persistence
            .CompleteTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => realPersistence.CompleteTaskAsync((int)ci[0], (CancellationToken)ci[1]));
        persistence
            .FailTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => realPersistence.FailTaskAsync((int)ci[0], (CancellationToken)ci[1]));
        persistence
            .CancelTaskAsync(Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                realPersistence.CancelTaskAsync((int)ci[0], (bool)ci[1], (CancellationToken)ci[2])
            );
        persistence
            .RequeueStrandedTaskAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
                realPersistence.RequeueStrandedTaskAsync((int)ci[0], (CancellationToken)ci[1])
            );

        var processor = new DistributedUpscaleTaskProcessor(
            _taskQueue,
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<IOptions<UpscalerConfig>>(),
            _provider.GetRequiredService<ILogger<DistributedUpscaleTaskProcessor>>(),
            persistence
        );

        // The upscale branch performs a chapter query after the claim; when the recovered task is
        // re-claimed it fails on its missing chapter before the next task is handed to the worker.
        // A post-commit claim failure is an infrastructure event and is requeued regardless of the
        // task's RetryFor budget.
        await _taskQueue.EnqueueAsync(
            new UpscaleTask
            {
                ChapterId = 999_999,
                UpscalerProfileId = 999_999,
                RetryFor = 1,
            }
        );
        int taskId = _taskQueue.GetUpscaleSnapshot().Single().Id;

        await processor.StartAsync(serviceCts.Token);

        // The claim exception is surfaced to the requesting worker.
        await Assert.ThrowsAnyAsync<Exception>(() => processor.GetTask(serviceCts.Token));

        // The row must be recoverable (Pending), never stranded Processing, and without consuming
        // the retry budget.
        Assert.Equal(
            PersistedTaskStatus.Pending,
            await WaitForStatusAsync(taskId, PersistedTaskStatus.Pending)
        );
        Assert.Equal(0, await GetRetryCountAsync(taskId));

        // The processor keeps serving later requests.
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(2, 1));
        PersistedTask? second = await processor.GetTask(serviceCts.Token);
        Assert.NotNull(second);
        Assert.IsType<DetectSplitCandidatesTask>(second!.Data);

        await serviceCts.CancelAsync();
        await processor.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenRowAlreadyCanceled_DoesNotEmitContradictoryTerminalStatus()
    {
        // Regression guard: TaskCompleted mutated the in-memory task and raised a terminal
        // StatusChanged even when the guarded CompleteTaskAsync changed no row.
        int taskId;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var task = new PersistedTask
            {
                Data = new DetectSplitCandidatesTask(1, 1),
                Status = PersistedTaskStatus.Canceled,
                Order = 1,
            };
            db.PersistedTasks.Add(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            taskId = task.Id;
        }

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += task =>
        {
            lock (emitted)
            {
                emitted.Add(task.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.TaskCompleted(taskId);

        lock (emitted)
        {
            Assert.DoesNotContain(emitted, status =>
                status == PersistedTaskStatus.Completed || status == PersistedTaskStatus.Failed
            );
        }

        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskCompleted_WhenRepairCompletionFailsButRowAlreadyCanceled_DoesNotEmitContradictoryStatus()
    {
        // Covers the PersistFailedAsync guard: a failed repair completion on an already-terminal
        // row must not overwrite the in-memory/UI state.
        int taskId;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var task = new PersistedTask
            {
                Data = new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 },
                Status = PersistedTaskStatus.Canceled,
                Order = 1,
            };
            db.PersistedTasks.Add(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            taskId = task.Id;
        }

        var emitted = new List<PersistedTaskStatus>();
        _processor.StatusChanged += task =>
        {
            lock (emitted)
            {
                emitted.Add(task.Status);
            }

            return Task.CompletedTask;
        };

        await _processor.TaskCompleted(taskId);

        lock (emitted)
        {
            Assert.DoesNotContain(emitted, status =>
                status == PersistedTaskStatus.Completed || status == PersistedTaskStatus.Failed
            );
        }

        Assert.Equal(PersistedTaskStatus.Canceled, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PrepareRepairTaskForRemote_WithStaleState_DisposesItBeforePreparing()
    {
        // Regression guard: a requeued dead repair task could still hold a RemoteRepairState from
        // its previous attempt, and preparation overwrote it without disposing the old context.
        int taskId;
        using (IServiceScope seedScope = _provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var task = new PersistedTask
            {
                Data = new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 },
                Status = PersistedTaskStatus.Processing,
                Order = 1,
            };
            db.PersistedTasks.Add(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            taskId = task.Id;
        }

        string workDirectory = Path.Combine(Path.GetTempPath(), $"repair-f4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDirectory);
        var disposed = new ManualResetEventSlim(false);
        var staleContext = new SignalingRepairContext(disposed) { WorkDirectory = workDirectory };

        Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState> states = GetPrivateField<
            Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState>
        >(_processor, "remoteRepairStates");
        states[taskId] = new DistributedUpscaleTaskProcessor.RemoteRepairState
        {
            RepairContext = staleContext,
        };

        PersistedTask persistedTask;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            persistedTask = await db
                .PersistedTasks.AsNoTracking()
                .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
        }

        using IServiceScope methodScope = _provider.CreateScope();
        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "PrepareRepairTaskForRemote",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var invocation = method.Invoke(
            _processor,
            new object[]
            {
                (RepairUpscaleTask)persistedTask.Data,
                persistedTask,
                methodScope.ServiceProvider,
                TestContext.Current.CancellationToken,
            }
        );
        DistributedUpscaleTaskProcessor.RepairPreparationOutcome prepared =
            await (Task<DistributedUpscaleTaskProcessor.RepairPreparationOutcome>)invocation!;

        Assert.Equal(DistributedUpscaleTaskProcessor.RepairPreparationOutcome.Terminal, prepared);
        Assert.True(
            disposed.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken),
            "The stale repair context should have been disposed."
        );
        Assert.False(states.ContainsKey(taskId));

        if (Directory.Exists(workDirectory))
        {
            Directory.Delete(workDirectory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RequeueClaimedTask_WhenRepairWasPrepared_CleansUpStateAndTempFiles()
    {
        // Change 2 regression guard: a prepared repair task whose handoff fails and is requeued must
        // not leave remoteRepairStates populated or its temp CBZs behind for the next preparation.
        int taskId;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var task = new PersistedTask
            {
                Data = new RepairUpscaleTask { ChapterId = 999_999, UpscalerProfileId = 999_999 },
                Status = PersistedTaskStatus.Processing,
                Order = 1,
            };
            db.PersistedTasks.Add(task);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            taskId = task.Id;
        }

        string upscaledCbz = Path.Combine(
            Path.GetTempPath(),
            $"repair-upscaled-{Guid.NewGuid():N}.cbz"
        );
        await File.WriteAllTextAsync(
            upscaledCbz,
            "upscaled",
            TestContext.Current.CancellationToken
        );

        Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState> states = GetPrivateField<
            Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState>
        >(_processor, "remoteRepairStates");
        states[taskId] = new DistributedUpscaleTaskProcessor.RemoteRepairState
        {
            UpscaledMissingPagesCbzPath = upscaledCbz,
        };

        PersistedTask persistedTask;
        using (IServiceScope scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            persistedTask = await db
                .PersistedTasks.AsNoTracking()
                .FirstAsync(t => t.Id == taskId, TestContext.Current.CancellationToken);
        }

        MethodInfo method = typeof(DistributedUpscaleTaskProcessor).GetMethod(
            "RequeueClaimedTaskAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        await (Task)
            method.Invoke(
                _processor,
                new object[] { persistedTask, TestContext.Current.CancellationToken }
            )!;

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        Assert.False(states.ContainsKey(taskId));
        Assert.False(File.Exists(upscaledCbz));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TaskFailed_WhenRepairWasPrepared_CleansUpStateAndTempFiles()
    {
        // A failed remote repair must drop its RemoteRepairState and prepared CBZ/temp files;
        // otherwise they linger on disk until the next process restart.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Processing);

        string upscaledCbz = Path.Combine(
            Path.GetTempPath(),
            $"repair-failed-{Guid.NewGuid():N}.cbz"
        );
        await File.WriteAllTextAsync(
            upscaledCbz,
            "upscaled",
            TestContext.Current.CancellationToken
        );

        Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState> states = GetPrivateField<
            Dictionary<int, DistributedUpscaleTaskProcessor.RemoteRepairState>
        >(_processor, "remoteRepairStates");
        states[taskId] = new DistributedUpscaleTaskProcessor.RemoteRepairState
        {
            UpscaledMissingPagesCbzPath = upscaledCbz,
        };

        await _processor.TaskFailed(taskId, "worker failed");

        Assert.False(states.ContainsKey(taskId));
        Assert.False(File.Exists(upscaledCbz));
        Assert.Equal(PersistedTaskStatus.Failed, await GetStatusAsync(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_WhenTaskAwaitsHandoff_DoesNotRequeueIt()
    {
        // Regression guard: a claimed task is tracked in runningTasks before handoff, but its
        // LastKeepAlive is not refreshed while remote repair preparation runs (there is no worker and
        // no heartbeat yet). A stale timestamp must not let the reaper requeue (and duplicate
        // dispatch) a task that is still being prepared.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Processing);
        var awaiting = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        HashSet<int> awaitingHandoff = GetPrivateField<HashSet<int>>(_processor, "awaitingHandoff");
        runningTasks[taskId] = awaiting;
        awaitingHandoff.Add(taskId);

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Processing, await GetStatusAsync(taskId));
        Assert.True(runningTasks.ContainsKey(taskId));
        Assert.Contains(taskId, awaitingHandoff);
        Assert.DoesNotContain(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReapDeadTasks_WhenTaskWasHandedOff_RequeuesIt()
    {
        // A task the worker actually owns (no longer awaiting handoff) whose keep-alive went stale is
        // still recovered by the reaper.
        int taskId = await SeedTaskAsync(PersistedTaskStatus.Processing);
        var deadTask = new PersistedTask
        {
            Id = taskId,
            Data = new DetectSplitCandidatesTask(1, 1),
            Status = PersistedTaskStatus.Processing,
            LastKeepAlive = DateTime.UtcNow.AddMinutes(-5),
        };
        Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
            Dictionary<int, PersistedTask>
        >(_processor, "runningTasks");
        runningTasks[taskId] = deadTask;

        await _processor.ReapDeadTasksAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PersistedTaskStatus.Pending, await GetStatusAsync(taskId));
        Assert.Contains(_taskQueue.GetUpscaleSnapshot(), t => t.Id == taskId);
        Assert.False(runningTasks.ContainsKey(taskId));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetTask_WhenTaskIsReroutedLocally_DropsItFromTracking()
    {
        // Regression guard: a rerouted task stayed in runningTasks with a stale LastKeepAlive while
        // the request went on to hand off a second task, so the reaper could requeue it while the
        // local processor was still running it (duplicate dispatch).
        await _taskQueue.EnqueueAsync(
            new RenameUpscaledChaptersSeriesTask(999_999, "/tmp/ch1.cbz", "New Title")
        );
        await _taskQueue.EnqueueAsync(new DetectSplitCandidatesTask(1, 1));
        int reroutedId = _taskQueue
            .GetUpscaleSnapshot()
            .Single(t => t.Data is RenameUpscaledChaptersSeriesTask)
            .Id;

        var serviceCts = new CancellationTokenSource();
        await _processor.StartAsync(serviceCts.Token);
        try
        {
            PersistedTask? handedToRemote = await _processor.GetTask(
                TestContext.Current.CancellationToken
            );
            Assert.NotNull(handedToRemote);
            Assert.IsType<DetectSplitCandidatesTask>(handedToRemote!.Data);

            Assert.False(_processor.IsRunningRemotely(reroutedId));
            Dictionary<int, PersistedTask> runningTasks = GetPrivateField<
                Dictionary<int, PersistedTask>
            >(_processor, "runningTasks");
            Assert.False(runningTasks.ContainsKey(reroutedId));
            HashSet<int> awaitingHandoff = GetPrivateField<HashSet<int>>(
                _processor,
                "awaitingHandoff"
            );
            Assert.DoesNotContain(reroutedId, awaitingHandoff);
        }
        finally
        {
            await serviceCts.CancelAsync();
            await _processor.StopAsync(CancellationToken.None);
        }
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        return (T)
            target
                .GetType()
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(target)!;
    }

    private sealed class SignalingRepairContext(ManualResetEventSlim disposed) : RepairContext
    {
        protected override void DeleteWorkDirectory() => disposed.Set();
    }
}
