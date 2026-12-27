using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.BackgroundTaskQueue.Tasks;

/// <summary>
/// Regression guard for the forced legacy colour-route repair path of <see cref="RepairUpscaleTask" />:
/// the forced pages must re-run exactly the pages the payload names (never more), with the settings
/// the analysis inferred (never the chapter's stored profile, which must stay untouched in the
/// database), a stale old-extension output must be replaced exactly once, and every refusal — a
/// stale archive fingerprint, an unresolvable or invalid forced entry, an upscaler without the
/// override capability — must fail without modifying an archive and record the failure.
/// </summary>
public class RepairUpscaleTaskForcedTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly ServiceProvider _provider;
    private readonly IMangaMetadataChanger _metadataChanger;
    private readonly ITaskQueue _taskQueue;
    private readonly FakePreprocessingOverrideUpscaler _upscaler;

    public RepairUpscaleTaskForcedTests()
    {
        _database = TestDatabaseFactory.Create();
        using (ApplicationDbContext schema = _database.CreateContext()) { }

        _metadataChanger = Substitute.For<IMangaMetadataChanger>();
        _taskQueue = Substitute.For<ITaskQueue>();
        _upscaler = new FakePreprocessingOverrideUpscaler();
        _provider = BuildProvider(_upscaler);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _database.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithForcedPages_ReupscalesOnlyTheForcedPageWithTheInferredSettings()
    {
        // The shape the forced repair exists for: every page is present in both archives (the raw
        // difference is equal), but page 001 was produced with the wrong colour routing and its
        // output carries the old extension (001.jpg while the inferred settings write .webp).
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

            string fingerprint = LegacyColorRepairFingerprint.Compute(originalPath, upscaledPath)!;
            (int chapterId, int profileId) = await SeedChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await SeedForcedRepairPagesAsync(chapterId, ct);

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                ForcedSettings = BuildForcedSettings(fingerprint),
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = "001.jpg", OutputEntryName = "001.webp" }
            );

            await task.ProcessAsync(_provider, ct);

            // Exactly one engine run, with the inferred settings, for the forced page only.
            Assert.Equal(1, _upscaler.ForcedRuns);
            Assert.Equal(0, _upscaler.MetadataRuns);
            Assert.Equal(["001.jpg"], _upscaler.CapturedInputEntries!);
            UpscalerProfile capturedProfile = _upscaler.CapturedProfile!;
            Assert.Equal(0, capturedProfile.Id);
            Assert.Equal("Legacy color-route repair", capturedProfile.Name);
            Assert.Equal(UpscalerMethod.MangaJaNai, capturedProfile.UpscalerMethod);
            Assert.Equal(ScaleFactor.ThreeX, capturedProfile.ScalingFactor);
            Assert.Equal(CompressionFormat.Webp, capturedProfile.CompressionFormat);
            Assert.Equal(85, capturedProfile.Quality);
            ImagePreprocessingOptions capturedPreprocessing = _upscaler.CapturedPreprocessing!;
            Assert.Equal(3840, capturedPreprocessing.MaxDimension);
            Assert.True(capturedPreprocessing.EnableSmartDownscale);
            Assert.Equal(12.5, capturedPreprocessing.SmartDownscaleThreshold);
            Assert.Equal(0.6, capturedPreprocessing.SmartDownscaleFactor);
            Assert.Equal(8.0, capturedPreprocessing.GrayscaleDetectionThreshold);
            Assert.Empty(capturedPreprocessing.FormatConversionRules);
            Assert.NotNull(_upscaler.CapturedSpoolContext);
            Assert.StartsWith(
                "repair-",
                _upscaler.CapturedSpoolContext!.TaskKey,
                StringComparison.Ordinal
            );
            // The forced page joins the (empty) raw missing set as the only page to upscale.
            Assert.Equal(1, task.Progress.Total);

            // The merged archive replaces the stale old-extension entry exactly once; untouched
            // pages keep their bytes and the merged v2 marker rides along.
            using (ZipArchive repaired = ZipFile.OpenRead(upscaledPath))
            {
                Assert.Equal(
                    ["001.webp", "002.webp", "003.webp", "upscaler.json"],
                    repaired.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
                );
                Assert.Null(repaired.GetEntry("001.jpg"));
                Assert.Equal(
                    "upscaled 001.jpg",
                    Encoding.UTF8.GetString(ReadEntry(repaired, "001.webp"))
                );
                Assert.Equal(
                    "upscaled 002",
                    Encoding.UTF8.GetString(ReadEntry(repaired, "002.webp"))
                );
                Assert.Equal(
                    "upscaled 003",
                    Encoding.UTF8.GetString(ReadEntry(repaired, "003.webp"))
                );
            }
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));

            // The marker's root reflects the inferred profile and the repaired page its record.
            UpscalerJsonHandlingService markerReader = new(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            UpscalerMarkerReadResult marker = await markerReader.ReadUpscalerMarkerAsync(
                upscaledPath,
                ct
            );
            Assert.Equal(UpscalerMarkerReadStatus.Found, marker.Status);
            UpscalerJsonDocumentDto document = marker.Document!;
            Assert.Equal(2, document.SchemaVersion);
            Assert.Equal("Legacy color-route repair", document.Name);
            Assert.Equal(3, document.ScalingFactor);
            Assert.Equal(CompressionFormat.Webp, document.CompressionFormat);
            Assert.Equal(85, document.Quality);
            Assert.NotNull(document.Pages);
            Assert.Equal([0, 1, 2], document.Pages.Select(p => p.PageIndex));
            PageUpscaleJsonDto repairedPage = document.Pages.Single(p => p.PageIndex == 0);
            Assert.Equal("001.jpg", repairedPage.SourceEntryName);
            Assert.Equal("001.webp", repairedPage.OutputEntryName);
            Assert.Equal(CompressionFormat.Webp, repairedPage.CompressionFormat);
            Assert.Equal(85, repairedPage.Quality);

            await using (var scope = _provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                // The chapter keeps its stored profile; the transient forced profile never persisted.
                Chapter chapter = await db
                    .Chapters.Include(c => c.UpscalerProfile)
                    .SingleAsync(c => c.Id == chapterId, ct);
                Assert.Equal(profileId, chapter.UpscalerProfileId);
                Assert.Equal("Profile", chapter.UpscalerProfile!.Name);
                Assert.Equal(ScaleFactor.TwoX, chapter.UpscalerProfile.ScalingFactor);
                Assert.Equal(CompressionFormat.Png, chapter.UpscalerProfile.CompressionFormat);
                Assert.Equal(90, chapter.UpscalerProfile.Quality);
                Assert.Equal(1, await db.UpscalerProfiles.CountAsync(ct));

                // The page rows were replaced wholesale: the stale old-extension row is gone, one
                // row per final page, no duplicates, and the repaired row carries the run's record.
                List<ChapterPageUpscale> rows = await db
                    .ChapterPageUpscales.AsNoTracking()
                    .Where(p => p.ChapterId == chapterId)
                    .OrderBy(p => p.PageIndex)
                    .ToListAsync(ct);
                Assert.Equal([0, 1, 2], rows.Select(r => r.PageIndex));
                Assert.Equal(
                    ["001.webp", "002.webp", "003.webp"],
                    rows.Select(r => r.OutputEntryName)
                );
                Assert.Equal("001.jpg", rows[0].SourceEntryName);
                Assert.Equal(CompressionFormat.Webp, rows[0].CompressionFormat);
                Assert.Equal(85, rows[0].Quality);

                // The legacy repair state completed against the pair the repair produced.
                ChapterLegacyColorRepairState? state = await db
                    .ChapterLegacyColorRepairStates.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.ChapterId == chapterId, ct);
                Assert.NotNull(state);
                Assert.Equal(ChapterLegacyColorRepairStatus.Completed, state.Status);
                Assert.Equal(LegacyColorRepairConstants.AlgorithmVersion, state.AlgorithmVersion);
                string repairedFingerprint = LegacyColorRepairFingerprint.Compute(
                    originalPath,
                    upscaledPath
                )!;
                Assert.NotEqual(fingerprint, repairedFingerprint);
                Assert.Equal(repairedFingerprint, state.ArchiveFingerprint);
                Assert.NotNull(state.CompletedAtUtc);

                List<ChapterLegacyColorRepairPage> repairPages = await db
                    .ChapterLegacyColorRepairPages.AsNoTracking()
                    .Where(p => p.ChapterId == chapterId)
                    .ToListAsync(ct);
                ChapterLegacyColorRepairPage forcedRow = Assert.Single(repairPages);
                Assert.Equal(LegacyColorRepairPageOutcome.Repaired, forcedRow.Outcome);
                Assert.Equal("001.webp", forcedRow.OutputEntryName);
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
    public async Task ProcessAsync_WithStaleArchiveFingerprint_RefusesWithoutModifyingAnything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-stale-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-stale-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("001.jpg", Encoding.UTF8.GetBytes("original 001")));
            CreateCbz(upscaledPath, ("001.webp", Encoding.UTF8.GetBytes("upscaled 001")));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            (int chapterId, int profileId) = await SeedChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await SeedForcedRepairPagesAsync(chapterId, ct);

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                // A fingerprint the current pair does not have: the decision is stale.
                ForcedSettings = BuildForcedSettings("stale-fingerprint-0000000000"),
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = "001.jpg", OutputEntryName = "001.webp" }
            );

            InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                task.ProcessAsync(_provider, ct)
            );

            Assert.Contains("fingerprint mismatch", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            Assert.Equal(0, _upscaler.ForcedRuns);
            Assert.Equal(0, _upscaler.MetadataRuns);
            await AssertQueuedPageFailedAsync(chapterId, "fingerprint mismatch", ct);
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithForcedSourceEntryAbsentFromArchive_RefusesWithoutModifyingAnything()
    {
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
            CreateCbz(originalPath, ("001.jpg", Encoding.UTF8.GetBytes("original 001")));
            CreateCbz(upscaledPath, ("001.webp", Encoding.UTF8.GetBytes("upscaled 001")));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            string fingerprint = LegacyColorRepairFingerprint.Compute(originalPath, upscaledPath)!;
            (int chapterId, int profileId) = await SeedChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await SeedForcedRepairPagesAsync(chapterId, ct);

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                ForcedSettings = BuildForcedSettings(fingerprint),
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = "999.jpg", OutputEntryName = "001.webp" }
            );

            InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                task.ProcessAsync(_provider, ct)
            );

            Assert.Contains("999.jpg", exception.Message);
            Assert.Contains("absent", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            Assert.Equal(0, _upscaler.ForcedRuns);
            Assert.Equal(0, _upscaler.MetadataRuns);
            await AssertQueuedPageFailedAsync(chapterId, "absent", ct);
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithEmptyForcedEntryName_RefusesWithoutModifyingAnything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-empty-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-empty-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("001.jpg", Encoding.UTF8.GetBytes("original 001")));
            CreateCbz(upscaledPath, ("001.webp", Encoding.UTF8.GetBytes("upscaled 001")));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            string fingerprint = LegacyColorRepairFingerprint.Compute(originalPath, upscaledPath)!;
            (int chapterId, int profileId) = await SeedChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await SeedForcedRepairPagesAsync(chapterId, ct);

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                ForcedSettings = BuildForcedSettings(fingerprint),
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = " ", OutputEntryName = "001.webp" }
            );

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("missing an archive entry name", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            Assert.Equal(0, _upscaler.ForcedRuns);
            Assert.Equal(0, _upscaler.MetadataRuns);
            await AssertQueuedPageFailedAsync(chapterId, "missing an archive entry name", ct);
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithInvalidForcedSettings_RefusesWithoutModifyingAnything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-invalid-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-invalid-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("001.jpg", Encoding.UTF8.GetBytes("original 001")));
            CreateCbz(upscaledPath, ("001.webp", Encoding.UTF8.GetBytes("upscaled 001")));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            string fingerprint = LegacyColorRepairFingerprint.Compute(originalPath, upscaledPath)!;
            (int chapterId, int profileId) = await SeedChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await SeedForcedRepairPagesAsync(chapterId, ct);

            ForcedRepairSettings settings = BuildForcedSettings(fingerprint);
            settings.Quality = 0; // Outside the valid 1..100 range.
            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                ForcedSettings = settings,
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = "001.jpg", OutputEntryName = "001.webp" }
            );

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("quality 0 is outside", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            Assert.Equal(0, _upscaler.ForcedRuns);
            Assert.Equal(0, _upscaler.MetadataRuns);
            await AssertQueuedPageFailedAsync(chapterId, "quality 0 is outside", ct);
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithPlainUpscaler_RefusesWithoutModifyingAnything()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-plain-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-plain-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            CreateCbz(originalPath, ("001.jpg", Encoding.UTF8.GetBytes("original 001")));
            CreateCbz(upscaledPath, ("001.webp", Encoding.UTF8.GetBytes("upscaled 001")));
            byte[] originalBytes = await File.ReadAllBytesAsync(originalPath, ct);
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            string fingerprint = LegacyColorRepairFingerprint.Compute(originalPath, upscaledPath)!;
            (int chapterId, int profileId) = await SeedChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await SeedForcedRepairPagesAsync(chapterId, ct);

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                ForcedSettings = BuildForcedSettings(fingerprint),
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = "001.jpg", OutputEntryName = "001.webp" }
            );

            // A provider whose IUpscaler lacks the preprocessing-override capability.
            await using ServiceProvider plainProvider = BuildProvider(Substitute.For<IUpscaler>());

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(plainProvider, ct)
                );

            Assert.Contains("preprocessing overrides", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(originalPath, ct));
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            await AssertQueuedPageFailedAsync(chapterId, "preprocessing overrides", ct);
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithForcedPayload_AliasProtectedRootsStillRefuse()
    {
        // The preflight protection is independent of the payload: an aliased (shared) library root
        // refuses the forced repair exactly like an ordinary one, before any fingerprint or archive
        // decision.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sharedRoot = Directory.CreateTempSubdirectory("repair-forced-equal-root-").FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string sourcePath = Path.Combine(sharedRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
            CreateCbz(sourcePath, ("001.jpg", Encoding.UTF8.GetBytes("original 001")));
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
                    FileName = Path.GetFileName(relativePath),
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

            string fingerprint = LegacyColorRepairFingerprint.Compute(sourcePath, sourcePath)!;
            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                ForcedSettings = BuildForcedSettings(fingerprint),
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = "001.jpg", OutputEntryName = "001.webp" }
            );

            InvalidOperationException exception =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    task.ProcessAsync(_provider, ct)
                );

            Assert.Contains("same path or aliased", exception.Message);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourcePath, ct));
            Assert.Equal(0, _upscaler.ForcedRuns);
            Assert.Equal(0, _upscaler.MetadataRuns);
        }
        finally
        {
            Directory.Delete(sharedRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessAsync_WithCorruptSourceAndForcedPages_RecordsTheFailureBeforeFailing()
    {
        // A corrupt source must not strand the queued forced pages Queued behind a terminal
        // failure: the task records the failure on the pages and the state row first, then
        // throws — the durable decision carries the reason instead of an endless Queued tail.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-corrupt-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-corrupt-upscaled-")
            .FullName;
        try
        {
            const string relativePath = "Series/Chapter 1.cbz";
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            string upscaledPath = Path.Combine(upscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
            // The source is not a zip at all: the analyzer's zip layer throws and reports the
            // pair corrupt. The fingerprint is a stat identity, so it still matches the corrupt
            // pair as it stands and the task reaches the analysis.
            File.WriteAllBytes(originalPath, "definitely not a zip"u8);
            CreateCbz(upscaledPath, ("001.webp", Encoding.UTF8.GetBytes("upscaled 001")));
            byte[] upscaledBytes = await File.ReadAllBytesAsync(upscaledPath, ct);

            string fingerprint = LegacyColorRepairFingerprint.Compute(originalPath, upscaledPath)!;
            (int chapterId, int profileId) = await SeedChapterAsync(
                notUpscaledRoot,
                upscaledRoot,
                relativePath,
                ct
            );
            await SeedForcedRepairPagesAsync(chapterId, ct);
            // The state row the analysis left behind: the failure must land on it, too.
            await using (var scope = _provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.ChapterLegacyColorRepairStates.Add(
                    new ChapterLegacyColorRepairState
                    {
                        ChapterId = chapterId,
                        Status = ChapterLegacyColorRepairStatus.Completed,
                        AlgorithmVersion = LegacyColorRepairConstants.AlgorithmVersion,
                        ArchiveFingerprint = fingerprint,
                    }
                );
                await db.SaveChangesAsync(ct);
            }

            var task = new RepairUpscaleTask
            {
                ChapterId = chapterId,
                UpscalerProfileId = profileId,
                ForcedSettings = BuildForcedSettings(fingerprint),
            };
            task.ForcedPages.Add(
                new ForcedRepairPage { SourceEntryName = "001.jpg", OutputEntryName = "001.webp" }
            );

            InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                task.ProcessAsync(_provider, ct)
            );

            Assert.Contains("is corrupt", exception.Message);
            Assert.Equal(0, _upscaler.ForcedRuns);
            Assert.Equal(0, _upscaler.MetadataRuns);
            Assert.Equal(upscaledBytes, await File.ReadAllBytesAsync(upscaledPath, ct));
            await AssertQueuedPageFailedAsync(chapterId, "is corrupt", ct);

            // The state row records why the repair failed.
            await using var assertScope = _provider.CreateAsyncScope();
            var assertDb = assertScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            ChapterLegacyColorRepairState state = await assertDb
                .ChapterLegacyColorRepairStates.AsNoTracking()
                .SingleAsync(s => s.ChapterId == chapterId, ct);
            Assert.Equal(
                "Repair failed: The source archive for chapter \"Chapter 1.cbz\" is corrupt.",
                state.ResultSummary
            );
        }
        finally
        {
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    /// <summary>
    ///     The failure paths record the queued forced pages as failed: their outcome moves to
    ///     <see cref="LegacyColorRepairPageOutcome.Failed" /> with the refusal's message.
    /// </summary>
    private async Task AssertQueuedPageFailedAsync(
        int chapterId,
        string expectedMessageFragment,
        CancellationToken ct
    )
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        ChapterLegacyColorRepairPage page = await db
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapterId && p.PageIndex == 0, ct);
        Assert.Equal(LegacyColorRepairPageOutcome.Failed, page.Outcome);
        Assert.Contains(expectedMessageFragment, page.FailureMessage!, StringComparison.Ordinal);
    }

    private ServiceProvider BuildProvider(IUpscaler upscaler)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ApplicationDbContext>(options => _database.Configure(options));
        services.AddSingleton(_metadataChanger);
        services.AddSingleton(_taskQueue);
        services.AddSingleton(Substitute.For<IChapterChangedNotifier>());
        services.AddSingleton(upscaler);
        // The real analysis, merge and state services: these tests are about what the task does to
        // the archives, the marker and the rows, which substituted services would only pretend to do.
        services.AddSingleton<IMetadataHandlingService>(sp => new MetadataHandlingService(
            sp.GetRequiredService<ILogger<MetadataHandlingService>>(),
            new GenericFileSystem()
        ));
        services.AddSingleton<IRepairService>(sp => new RepairService(
            new GenericFileSystem(),
            new UpscalerJsonHandlingService(
                sp.GetRequiredService<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            ),
            new ChapterUpscaleMetadataService(sp.GetRequiredService<ApplicationDbContext>())
        ));
        services.AddSingleton<ILegacyColorRepairStateService>(
            sp => new LegacyColorRepairStateService(sp.GetRequiredService<ApplicationDbContext>())
        );
        services.AddSingleton(Substitute.For<IStringLocalizer<RepairUpscaleTask>>());
        return services.BuildServiceProvider();
    }

    private async Task<(int ChapterId, int ProfileId)> SeedChapterAsync(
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
    ///     Seeds the legacy repair state the analyzer would have left behind: the forced page
    ///     queued for repair, plus a stale per-page row under the old output entry name that the
    ///     repaired publish must replace.
    /// </summary>
    private async Task SeedForcedRepairPagesAsync(
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        await using var setup = _provider.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = chapterId,
                PageIndex = 0,
                SourceEntryName = "001.jpg",
                OutputEntryName = "001.webp",
                Outcome = LegacyColorRepairPageOutcome.Queued,
            }
        );
        db.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterId = chapterId,
                PageIndex = 0,
                SourceEntryName = "001.jpg",
                OutputEntryName = "001.jpg",
            }
        );
        await db.SaveChangesAsync(cancellationToken);
    }

    private static ForcedRepairSettings BuildForcedSettings(string archiveFingerprint) =>
        new()
        {
            ScaleFactor = ScaleFactor.ThreeX,
            CompressionFormat = CompressionFormat.Webp,
            Quality = 85,
            MaxDimension = 3840,
            EnableSmartDownscale = true,
            SmartDownscaleThreshold = 12.5,
            SmartDownscaleFactor = 0.6,
            GrayscaleDetectionThreshold = 8.0,
            QualityProvenance = LegacyColorRepairQualityProvenance.ChapterProfile,
            ArchiveFingerprint = archiveFingerprint,
        };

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

    private static byte[] ReadEntry(ZipArchive archive, string name)
    {
        ZipArchiveEntry? entry = archive.GetEntry(name);
        Assert.NotNull(entry);
        using Stream stream = entry!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>
    ///     Stand-in for the whole-CBZ engine in the forced tests: records the profile, the
    ///     preprocessing options, the spool context and the input pages of the override run, and
    ///     writes .webp pages plus a full v2 marker for them, like an engine run with the inferred
    ///     settings would. Every other member throws: the forced path must reach exactly one of
    ///     the metadata overloads.
    /// </summary>
    private sealed class FakePreprocessingOverrideUpscaler : IPreprocessingOverrideUpscaler
    {
        private readonly UpscalerJsonHandlingService _markerService = new(
            Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
            new GenericFileSystem()
        );

        public int ForcedRuns { get; private set; }

        public int MetadataRuns { get; private set; }

        public UpscalerProfile? CapturedProfile { get; private set; }

        public ImagePreprocessingOptions? CapturedPreprocessing { get; private set; }

        public string[]? CapturedInputEntries { get; private set; }

        public PageUpscaleSpoolContext? CapturedSpoolContext { get; private set; }

        public Task<UpscaledChapterResult> UpscaleWithMetadataAsync(
            string inputPath,
            string outputPath,
            UpscalerProfile profile,
            ImagePreprocessingOptions preprocessingOptions,
            IProgress<UpscaleProgress>? progress,
            PageUpscaleSpoolContext? spoolContext,
            CancellationToken cancellationToken
        )
        {
            ForcedRuns++;
            CapturedProfile = profile;
            CapturedPreprocessing = preprocessingOptions;
            CapturedSpoolContext = spoolContext;
            return WriteUpscaledPagesAsync(inputPath, outputPath, profile);
        }

        public Task<UpscaledChapterResult> UpscaleWithMetadataAsync(
            string inputPath,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress>? progress,
            PageUpscaleSpoolContext? spoolContext,
            CancellationToken cancellationToken
        )
        {
            MetadataRuns++;
            return WriteUpscaledPagesAsync(inputPath, outputPath, profile);
        }

        public Task Upscale(
            string inputPath,
            string outputPath,
            UpscalerProfile profile,
            CancellationToken cancellationToken
        ) =>
            throw new NotSupportedException(
                "The forced repair must use the preprocessing-override overload."
            );

        public Task Upscale(
            string inputPath,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress> progress,
            CancellationToken cancellationToken
        ) =>
            throw new NotSupportedException(
                "The forced repair must use the preprocessing-override overload."
            );

        public Task<IPreprocessedInput> PreprocessAsync(
            string inputPath,
            UpscalerProfile profile,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task UpscalePreprocessedAsync(
            IPreprocessedInput preprocessed,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress>? progress,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<UpscaledChapterResult> UpscalePreprocessedWithMetadataAsync(
            IPreprocessedInput preprocessed,
            string outputPath,
            UpscalerProfile profile,
            IProgress<UpscaleProgress>? progress,
            PageUpscaleSpoolContext? spoolContext,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task DownloadModelsIfNecessary(CancellationToken cancellationToken) =>
            Task.CompletedTask;

        private async Task<UpscaledChapterResult> WriteUpscaledPagesAsync(
            string inputPath,
            string outputPath,
            UpscalerProfile profile
        )
        {
            string[] inputEntries;
            using (ZipArchive input = ZipFile.OpenRead(inputPath))
            {
                inputEntries = input
                    .Entries.Select(e => e.FullName)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToArray();
            }
            CapturedInputEntries = inputEntries;

            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            var pages = new List<PageUpscaleMetadata>(inputEntries.Length);
            using (FileStream stream = File.Create(outputPath))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                for (int index = 0; index < inputEntries.Length; index++)
                {
                    string entryName = inputEntries[index];
                    string outputEntryName = Path.ChangeExtension(entryName, ".webp");
                    ZipArchiveEntry entry = archive.CreateEntry(outputEntryName);
                    using (Stream entryStream = entry.Open())
                    {
                        entryStream.Write(Encoding.UTF8.GetBytes($"upscaled {entryName}"));
                    }

                    pages.Add(
                        new PageUpscaleMetadata
                        {
                            PageIndex = index,
                            SourceEntryName = entryName,
                            OutputEntryName = outputEntryName,
                            ScaleFactor = profile.ScalingFactor,
                            CompressionFormat = profile.CompressionFormat,
                            Quality = profile.Quality,
                        }
                    );
                }

                _markerService
                    .WriteUpscalerJsonAsync(archive, profile, pages, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }

            return new UpscaledChapterResult(pages);
        }
    }
}
