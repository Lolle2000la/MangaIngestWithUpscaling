using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue;

public sealed class JobStagingCleanupTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        $"miwu-job-staging-tests-{Guid.NewGuid():N}"
    );

    public JobStagingCleanupTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }

    private JobStagingStore CreateStore()
    {
        var config = Options.Create(
            new UpscalerConfig { SpoolDirectory = Path.Combine(_tempRoot, "spool") }
        );
        var spoolStore = new PageSpoolStore(config, NullLogger<PageSpoolStore>.Instance);
        return new JobStagingStore(spoolStore, NullLogger<JobStagingStore>.Instance);
    }

    [Fact]
    public async Task DeleteOrphanedStagingDirectories_DeletesOnlyUpscaleRunArtifacts()
    {
        var store = CreateStore();
        string stagingKey = "orphan-upscale-job";
        string stagingDir = store.GetStagingDirectory(stagingKey);
        string safeArtifact = Path.Combine(_tempRoot, $".miwu-upscale-{Guid.NewGuid():N}.cbz");
        string safePrivateArtifact = Path.Combine(
            _tempRoot,
            $".miwu-upscale-{Guid.NewGuid():N}.source.cbz"
        );
        string unsafeFile = Path.Combine(_tempRoot, "real-chapter.cbz");

        await File.WriteAllTextAsync(safeArtifact, "staged", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            safePrivateArtifact,
            "source",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(unsafeFile, "keep me", TestContext.Current.CancellationToken);

        await store.WriteUpscaleStageAsync(
            stagingKey,
            new DurableUpscaleStage(
                ChapterId: 42,
                UpscalerProfileId: 1,
                UpdateIfProfileNew: false,
                StagedArchivePath: safeArtifact,
                SourceFingerprint: null,
                EngineIdentity: null,
                CreatedAtUtc: DateTime.UtcNow.AddHours(-2),
                RunPrivateArtifacts: [safePrivateArtifact, unsafeFile]
            ),
            TestContext.Current.CancellationToken
        );

        Directory.SetLastWriteTimeUtc(stagingDir, DateTime.UtcNow.AddHours(-2));

        int deleted = store.DeleteOrphanedStagingDirectories(
            new HashSet<string>(StringComparer.Ordinal),
            TimeSpan.FromHours(1)
        );

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(stagingDir));
        Assert.False(File.Exists(safeArtifact));
        Assert.False(File.Exists(safePrivateArtifact));
        Assert.True(File.Exists(unsafeFile));
    }

    [Fact]
    public async Task DeleteOrphanedStagingDirectories_DeletesOnlySafeRepairWorkDirectory()
    {
        var store = CreateStore();
        string safeRepairDir = Path.Combine(Path.GetTempPath(), $"manga_repair_{Guid.NewGuid():N}");
        string unsafeDir = Path.Combine(_tempRoot, $"not_repair_{Guid.NewGuid():N}");
        Directory.CreateDirectory(safeRepairDir);
        Directory.CreateDirectory(unsafeDir);

        try
        {
            string safeKey = "orphan-repair-safe";
            await store.WriteRepairManifestAsync(
                safeKey,
                new DurableRepairManifest(
                    ChapterId: 1,
                    UpscalerProfileId: 1,
                    OriginalPath: "orig.cbz",
                    UpscaledPath: "up.cbz",
                    MissingPages: [],
                    ExtraPages: [],
                    WorkDirectory: safeRepairDir,
                    UpscaledDirectory: Path.Combine(safeRepairDir, "upscaled"),
                    UpscaledMissingCbz: Path.Combine(safeRepairDir, "missing.cbz"),
                    SourceFingerprint: null,
                    CreatedAtUtc: DateTime.UtcNow.AddHours(-2)
                ),
                TestContext.Current.CancellationToken
            );
            Directory.SetLastWriteTimeUtc(
                store.GetStagingDirectory(safeKey),
                DateTime.UtcNow.AddHours(-2)
            );

            string unsafeKey = "orphan-repair-unsafe";
            await store.WriteRepairManifestAsync(
                unsafeKey,
                new DurableRepairManifest(
                    ChapterId: 2,
                    UpscalerProfileId: 1,
                    OriginalPath: "orig.cbz",
                    UpscaledPath: "up.cbz",
                    MissingPages: [],
                    ExtraPages: [],
                    WorkDirectory: unsafeDir,
                    UpscaledDirectory: Path.Combine(unsafeDir, "upscaled"),
                    UpscaledMissingCbz: Path.Combine(unsafeDir, "missing.cbz"),
                    SourceFingerprint: null,
                    CreatedAtUtc: DateTime.UtcNow.AddHours(-2)
                ),
                TestContext.Current.CancellationToken
            );
            Directory.SetLastWriteTimeUtc(
                store.GetStagingDirectory(unsafeKey),
                DateTime.UtcNow.AddHours(-2)
            );

            int deleted = store.DeleteOrphanedStagingDirectories(
                new HashSet<string>(StringComparer.Ordinal),
                TimeSpan.FromHours(1)
            );

            Assert.Equal(2, deleted);
            Assert.False(Directory.Exists(safeRepairDir));
            Assert.True(Directory.Exists(unsafeDir));
        }
        finally
        {
            if (Directory.Exists(safeRepairDir))
            {
                Directory.Delete(safeRepairDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DeleteOrphanedStagingDirectories_LeavesActiveStagingAndArtifactsIntact()
    {
        var store = CreateStore();
        string activeKey = "active-job-key";
        string stagingDir = store.GetStagingDirectory(activeKey);
        string safeArtifact = Path.Combine(_tempRoot, $".miwu-upscale-{Guid.NewGuid():N}.cbz");
        await File.WriteAllTextAsync(safeArtifact, "staged", TestContext.Current.CancellationToken);

        await store.WriteUpscaleStageAsync(
            activeKey,
            new DurableUpscaleStage(
                ChapterId: 7,
                UpscalerProfileId: 1,
                UpdateIfProfileNew: false,
                StagedArchivePath: safeArtifact,
                SourceFingerprint: null,
                EngineIdentity: null,
                CreatedAtUtc: DateTime.UtcNow.AddHours(-2)
            ),
            TestContext.Current.CancellationToken
        );
        Directory.SetLastWriteTimeUtc(stagingDir, DateTime.UtcNow.AddHours(-2));

        int deleted = store.DeleteOrphanedStagingDirectories(
            new HashSet<string>(StringComparer.Ordinal) { activeKey },
            TimeSpan.FromHours(1)
        );

        Assert.Equal(0, deleted);
        Assert.True(Directory.Exists(stagingDir));
        Assert.True(File.Exists(safeArtifact));
    }

    [Fact]
    public async Task DeleteOrphanedStagingDirectories_CorruptUpscaleStageJsonStillDeletesDir()
    {
        var store = CreateStore();
        string stagingKey = "corrupt-stage-key";
        string stagingDir = store.GetStagingDirectory(stagingKey);
        Directory.CreateDirectory(stagingDir);
        await File.WriteAllTextAsync(
            Path.Combine(stagingDir, JobStagingStore.UpscaleStageFileName),
            "{ not valid json",
            TestContext.Current.CancellationToken
        );
        Directory.SetLastWriteTimeUtc(stagingDir, DateTime.UtcNow.AddHours(-2));

        int deleted = store.DeleteOrphanedStagingDirectories(
            new HashSet<string>(StringComparer.Ordinal),
            TimeSpan.FromHours(1)
        );

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(stagingDir));
    }

    [Fact]
    public async Task RefreshPinnedKeysAsync_PinsJobStagingKeyAndActiveChapterTaskKey()
    {
        string dbPath = Path.Combine(_tempRoot, "cleanup.db");
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseSqlite($"Data Source={dbPath}")
        );
        await using ServiceProvider provider = services.BuildServiceProvider();

        using (IServiceScope seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            db.TaskJobs.Add(
                new TaskJob
                {
                    Kind = "Upscale",
                    Status = TaskJobStatus.Processing,
                    StagingKey = "job-staging-123",
                }
            );
            db.PersistedTasks.Add(
                new PersistedTask
                {
                    TaskType = nameof(UpscalePagesTask),
                    Status = PersistedTaskStatus.Pending,
                    Data = new UpscalePagesTask { ChapterId = 99 },
                }
            );
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var spoolAdmission = new SpoolAdmissionController(() => 0, () => 1024);
        var service = new JobCleanupService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            spoolAdmission,
            NullLogger<JobCleanupService>.Instance
        );

        await service.RefreshPinnedKeysAsync(TestContext.Current.CancellationToken);

        Assert.True(spoolAdmission.IsTaskKeyPinned("job-staging-123"));
        Assert.True(spoolAdmission.IsTaskKeyPinned("chapter-99"));
    }
}
