using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.ChapterMerging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.RepairServices;

/// <summary>
///     Covers the per-page metadata merge in <see cref="RepairService.MergeRepairResults" />:
///     untouched old pages keep their marker records, repaired pages take the repair work
///     archive's records, dropped extra pages disappear, the surviving page set is reindexed in
///     natural order, the merged full marker lands in the published archive before the commit and
///     the chapter's rows are persisted after the published archive verifies.
/// </summary>
public sealed class RepairServiceMetadataTests
{
    private static readonly DateTime OldUpscaledAtUtc = new(2025, 11, 2, 3, 4, 5, DateTimeKind.Utc);

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_MergesRecords_KeepsOldPages_UsesRepairedRecords_DropsExtras_ReindexesAndPersistsRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // Old archive: 001/002/003/005 plus a full marker recording every page (2x, 2x, 3x, 2x).
            harness.CreateOldArchive(
                [
                    ("001.jpg", [1, 1, 1]),
                    ("002.jpg", [2, 2, 2]),
                    ("003.jpg", [3, 3, 3]),
                    ("005.jpg", [5, 5, 5]),
                ],
                pages:
                [
                    OldRecord(0, ScaleFactor.TwoX),
                    OldRecord(1, ScaleFactor.TwoX),
                    OldRecord(2, ScaleFactor.ThreeX),
                    OldRecord(3, ScaleFactor.TwoX),
                ]
            );

            // Repair preparation kept 001/002/003 and dropped the extra 005; the repair work
            // archive carries the re-upscaled 003 and the newly found 004, each with its own
            // worker-side record.
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "002.jpg"), [2, 2, 2]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "003.jpg"), [3, 3, 3]);
            harness.CreateRepairWorkArchive(
                [("003.jpg", [9, 9, 9]), ("004.jpg", [4, 4, 4])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                    },
                    new PageUpscaleMetadata
                    {
                        PageIndex = 1,
                        Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.TwoX,
                    },
                ]
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            // Published archive: 005 is gone, 003 holds the repaired bytes, 004 is present.
            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.Equal([9, 9, 9], ReadEntry(archive, "003.jpg"));
            Assert.Equal([4, 4, 4], ReadEntry(archive, "004.jpg"));
            Assert.Null(archive.GetEntry("005.jpg"));
            Assert.NotNull(archive.GetEntry("001.jpg"));
            Assert.NotNull(archive.GetEntry("002.jpg"));

            // Merged marker: natural order over 001..004, reindexed 0..3; old records kept for
            // 001/002, repaired records win for 003, the extra 005 record is gone.
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            Assert.Equal(2, markerRoot.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("Repair Profile", markerRoot.GetProperty("name").GetString());
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(4, markerPages.GetArrayLength());
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Server, ScaleFactor.TwoX);
            AssertRecord(markerPages[2], 2, UpscaleExecutionSide.Worker, ScaleFactor.FourX);
            AssertRecord(markerPages[3], 3, UpscaleExecutionSide.Worker, ScaleFactor.TwoX);

            // Rows persisted after the publish: same merged set, Synced against the published bytes.
            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1, 2, 3], rows.Select(r => r.PageIndex).ToArray());
            Assert.Equal(
                new ScaleFactor?[]
                {
                    ScaleFactor.TwoX,
                    ScaleFactor.TwoX,
                    ScaleFactor.FourX,
                    ScaleFactor.TwoX,
                },
                rows.Select(r => r.ScaleFactor).ToArray()
            );
            Assert.Equal(
                new UpscaleExecutionSide?[]
                {
                    UpscaleExecutionSide.Server,
                    UpscaleExecutionSide.Server,
                    UpscaleExecutionSide.Worker,
                    UpscaleExecutionSide.Worker,
                },
                rows.Select(r => r.ExecutionSide).ToArray()
            );
            Assert.All(rows, r => Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, r.Model));

            ChapterUpscaleSyncState syncState = await verify
                .ChapterUpscaleSyncStates.AsNoTracking()
                .SingleAsync(s => s.ChapterId == harness.ChapterId, ct);
            Assert.Equal(ChapterUpscaleSyncStatus.Synced, syncState.Status);
            Assert.Equal(new FileInfo(harness.Destination).Length, syncState.ArchiveLength);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_LegacyOldMarker_DegradesOldPagesToRootScale_AndKeepsRepairedRecords()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // Legacy marker (root only, no pages) at 3x: the old page degrades to the root's
            // scale factor; no supplied profile, so the marker's root stamps the merged marker.
            harness.CreateOldArchive(
                [("001.jpg", [1, 1, 1]), ("002.jpg", [2, 2, 2])],
                pages: null,
                legacyRootScale: ScaleFactor.ThreeX
            );
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "002.jpg"), [2, 2, 2]);
            harness.CreateRepairWorkArchive(
                [("002.jpg", [9, 9, 9])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.TwoX,
                    },
                ]
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.Equal([9, 9, 9], ReadEntry(archive, "002.jpg"));
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerRoot = marker.RootElement;
            // The merged root comes from the legacy marker's root (no profile was supplied).
            Assert.Equal("Old Profile", markerRoot.GetProperty("name").GetString());
            JsonElement markerPages = markerRoot.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Unknown, ScaleFactor.ThreeX);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.TwoX);

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.PageIndex).ToArray());
            Assert.Equal(ScaleFactor.ThreeX, rows[0].ScaleFactor);
            Assert.Equal(ScaleFactor.TwoX, rows[1].ScaleFactor);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_NoOldMarker_DegradesOldPagesToUnknown_AndKeepsRepairedRecords()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // The old archive carries no marker at all: its pages degrade to Unknown while the
            // repaired page keeps its actual record.
            harness.CreateOldArchive([("001.jpg", [1, 1, 1]), ("002.jpg", [2, 2, 2])], pages: null);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "002.jpg"), [2, 2, 2]);
            harness.CreateRepairWorkArchive(
                [("002.jpg", [9, 9, 9])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.FourX,
                    },
                ]
            );

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots,
                upscalerProfile: harness.Profile
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            using JsonDocument marker = JsonDocument.Parse(ReadEntryText(archive, "upscaler.json"));
            JsonElement markerPages = marker.RootElement.GetProperty("pages");
            Assert.Equal(2, markerPages.GetArrayLength());
            AssertRecord(markerPages[0], 0, UpscaleExecutionSide.Unknown, ScaleFactor.Unknown);
            AssertRecord(markerPages[1], 1, UpscaleExecutionSide.Worker, ScaleFactor.FourX);

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            // The degraded old page carries the Unknown scale factor, which the row projection
            // stores as NULL (never 0); the repaired page keeps its actual record.
            Assert.Null(rows[0].ScaleFactor);
            Assert.Equal(ScaleFactor.FourX, rows[1].ScaleFactor);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_NoProfileResolvable_PublishesWithoutMarkerAndWithoutRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            // No supplied profile, no old marker and no repair marker: there is no root to stamp
            // the merged marker with, so the merge must skip the marker write and the row
            // persistence instead of guessing.
            harness.CreateOldArchive([("001.jpg", [1, 1, 1])], pages: null);
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            harness.CreateRepairWorkArchive([("002.jpg", [4, 4, 4])], pages: null);

            harness.Service.MergeRepairResults(
                harness.Context,
                harness.Destination,
                Substitute.For<ILogger>(),
                harness.Index,
                ownerChapterId: harness.ChapterId,
                libraryRoots: harness.Roots
            );

            using ZipArchive archive = ZipFile.OpenRead(harness.Destination);
            Assert.NotNull(archive.GetEntry("001.jpg"));
            Assert.NotNull(archive.GetEntry("002.jpg"));
            Assert.Null(archive.GetEntry("upscaler.json"));

            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            Assert.Equal(
                0,
                await verify.ChapterPageUpscales.CountAsync(
                    p => p.ChapterId == harness.ChapterId,
                    ct
                )
            );
            Assert.Equal(
                0,
                await verify.ChapterUpscaleSyncStates.CountAsync(
                    s => s.ChapterId == harness.ChapterId,
                    ct
                )
            );
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_WhenPublishFailsVerification_PreservesOldArchiveAndRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RepairMetadataHarness harness = await RepairMetadataHarness.CreateAsync(ct);
        try
        {
            harness.CreateOldArchive(
                [("001.jpg", [1, 1, 1])],
                pages: [OldRecord(0, ScaleFactor.TwoX)]
            );
            File.WriteAllBytes(Path.Combine(harness.UpscaledDirectory, "001.jpg"), [1, 1, 1]);
            harness.CreateRepairWorkArchive(
                [("002.jpg", [4, 4, 4])],
                pages:
                [
                    new PageUpscaleMetadata
                    {
                        PageIndex = 0,
                        ExecutionSide = UpscaleExecutionSide.Worker,
                        UpscaledAtUtc = OldUpscaledAtUtc,
                        ScaleFactor = ScaleFactor.TwoX,
                    },
                ]
            );
            byte[] oldArchiveBytes = await File.ReadAllBytesAsync(harness.Destination, ct);

            // Seed stale rows that a failed publish must leave untouched: the row persistence
            // only runs after the published archive verifies.
            await using (ApplicationDbContext seed = await harness.Database.CreateContextAsync(ct))
            {
                seed.ChapterPageUpscales.AddRange(
                    new ChapterPageUpscale
                    {
                        ChapterId = harness.ChapterId,
                        PageIndex = 0,
                        ScaleFactor = ScaleFactor.ThreeX,
                    },
                    new ChapterPageUpscale
                    {
                        ChapterId = harness.ChapterId,
                        PageIndex = 1,
                        ScaleFactor = ScaleFactor.ThreeX,
                    }
                );
                await seed.SaveChangesAsync(ct);
            }

            // The staged move lands corrupt bytes at the destination, so the post-publish
            // verification fails and the backup is restored.
            harness.FileSystem.OnMove = (source, dest, _) =>
            {
                if (
                    source.Contains(".repair.", StringComparison.Ordinal)
                    && string.Equals(dest, harness.Destination, StringComparison.Ordinal)
                )
                {
                    File.WriteAllBytes(dest, [9, 9, 9]);
                    File.Delete(source);
                    return true;
                }

                return false;
            };

            Assert.Throws<IOException>(() =>
                harness.Service.MergeRepairResults(
                    harness.Context,
                    harness.Destination,
                    Substitute.For<ILogger>(),
                    harness.Index,
                    ownerChapterId: harness.ChapterId,
                    libraryRoots: harness.Roots,
                    upscalerProfile: harness.Profile
                )
            );

            Assert.Equal(oldArchiveBytes, File.ReadAllBytes(harness.Destination));
            await using ApplicationDbContext verify = await harness.Database.CreateContextAsync(ct);
            List<ChapterPageUpscale> rows = await verify
                .ChapterPageUpscales.AsNoTracking()
                .Where(p => p.ChapterId == harness.ChapterId)
                .OrderBy(p => p.PageIndex)
                .ToListAsync(ct);
            Assert.Equal([0, 1], rows.Select(r => r.PageIndex).ToArray());
            Assert.All(rows, r => Assert.Equal(ScaleFactor.ThreeX, r.ScaleFactor));
            Assert.Equal(
                0,
                await verify.ChapterUpscaleSyncStates.CountAsync(
                    s => s.ChapterId == harness.ChapterId,
                    ct
                )
            );
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    private static PageUpscaleMetadata OldRecord(int pageIndex, ScaleFactor scale) =>
        new()
        {
            PageIndex = pageIndex,
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            ExecutionSide = UpscaleExecutionSide.Server,
            UpscaledAtUtc = OldUpscaledAtUtc,
            ScaleFactor = scale,
        };

    private static void AssertRecord(
        JsonElement page,
        int pageIndex,
        UpscaleExecutionSide side,
        ScaleFactor scale
    )
    {
        Assert.Equal(pageIndex, page.GetProperty("pageIndex").GetInt32());
        Assert.Equal((int)side, page.GetProperty("executionSide").GetInt32());
        Assert.Equal((int)scale, page.GetProperty("scaleFactor").GetInt32());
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

    private static string ReadEntryText(ZipArchive archive, string name) =>
        Encoding.UTF8.GetString(ReadEntry(archive, name));

    /// <summary>
    ///     Shared filesystem/database/gate harness: temp roots, a seeded chapter, a versioned
    ///     empty original index and the real metadata services the merge writes through.
    /// </summary>
    private sealed class RepairMetadataHarness : IAsyncDisposable
    {
        public required TestDatabase Database { get; init; }

        public required RepairService Service { get; init; }

        public required RepairContext Context { get; init; }

        public required string Destination { get; init; }

        public required string UpscaledDirectory { get; init; }

        public required string?[] Roots { get; init; }

        public required OriginalArchiveIndex Index { get; init; }

        public required UpscalerProfile Profile { get; init; }

        public required string Root { get; init; }

        /// <summary>The seeding context the metadata service writes through; kept alive for the harness lifetime.</summary>
        public required ApplicationDbContext DbContext { get; init; }

        public int ChapterId { get; private set; }

        public required HookedFileSystem FileSystem { get; init; }

        public static async Task<RepairMetadataHarness> CreateAsync(CancellationToken ct)
        {
            TestDatabase database = TestDatabaseFactory.Create();
            string root = Directory.CreateTempSubdirectory("repair-metadata-").FullName;
            string notUpscaledRoot = Path.Combine(root, "not_upscaled");
            string upscaledRoot = Path.Combine(root, "upscaled");
            string destDir = Path.Combine(root, "dest");
            string workDir = Path.Combine(root, "work");
            string upscaledDir = Path.Combine(upscaledRoot, "pages");
            Directory.CreateDirectory(notUpscaledRoot);
            Directory.CreateDirectory(upscaledRoot);
            Directory.CreateDirectory(destDir);
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(upscaledDir);

            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");

            ApplicationDbContext db = await database.CreateContextAsync(ct);
            var library = new Library
            {
                Name = "Repair Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);

            string originalPath = Path.Combine(notUpscaledRoot, chapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original", ct);

            var profile = new UpscalerProfile
            {
                Name = "Repair Profile",
                ScalingFactor = ScaleFactor.TwoX,
                CompressionFormat = CompressionFormat.Png,
                Quality = 90,
            };
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            string?[] roots = [notUpscaledRoot, upscaledRoot, destDir];
            // The service publishes through the hooked file system so the failure-injection test
            // can corrupt the staged move; the marker service reads real files.
            HookedFileSystem hookedFileSystem = new();
            return new RepairMetadataHarness
            {
                Database = database,
                Service = new RepairService(
                    hookedFileSystem,
                    markerService,
                    new ChapterUpscaleMetadataService(db)
                ),
                Context = new RepairContext
                {
                    WorkDirectory = workDir,
                    UpscaledDirectory = upscaledDir,
                    MissingPagesCbz = Path.Combine(workDir, "missing.cbz"),
                    UpscaledMissingCbz = Path.Combine(workDir, "upscaled_missing.cbz"),
                    HasMissingPages = true,
                },
                Destination = destination,
                UpscaledDirectory = upscaledDir,
                Roots = roots,
                Index = ChapterMergeMutationTestSupport.VersionedIndex([], roots),
                Profile = profile,
                Root = root,
                DbContext = db,
                FileSystem = hookedFileSystem,
                ChapterId = chapter.Id,
            };
        }

        /// <summary>
        ///     Writes the old upscaled archive at the destination. <paramref name="pages" /> null
        ///     with <paramref name="legacyRootScale" /> null writes no marker at all; a null
        ///     <paramref name="pages" /> with a root scale writes the legacy (page-less) marker.
        /// </summary>
        public void CreateOldArchive(
            (string Name, byte[] Content)[] pageEntries,
            PageUpscaleMetadata[]? pages,
            ScaleFactor? legacyRootScale = null
        )
        {
            // The harness seeds a stale placeholder at the destination; ZipFile.Open(Create)
            // refuses an existing file.
            if (File.Exists(Destination))
            {
                File.Delete(Destination);
            }

            using ZipArchive archive = ZipFile.Open(Destination, ZipArchiveMode.Create);
            foreach ((string name, byte[] content) in pageEntries)
            {
                WriteEntry(archive, name, content);
            }

            UpscalerProfile markerRoot = legacyRootScale is ScaleFactor legacyScale
                ? new UpscalerProfile
                {
                    Name = "Old Profile",
                    UpscalerMethod = Profile.UpscalerMethod,
                    ScalingFactor = legacyScale,
                    CompressionFormat = Profile.CompressionFormat,
                    Quality = Profile.Quality,
                }
                : Profile;
            if (pages is not null)
            {
                WriteMarker(archive, markerRoot, pages);
            }
            else if (legacyRootScale is not null)
            {
                WriteLegacyMarker(archive, markerRoot);
            }
        }

        public void CreateRepairWorkArchive(
            (string Name, byte[] Content)[] entries,
            PageUpscaleMetadata[]? pages
        )
        {
            if (File.Exists(Context.UpscaledMissingCbz))
            {
                File.Delete(Context.UpscaledMissingCbz);
            }

            using ZipArchive archive = ZipFile.Open(
                Context.UpscaledMissingCbz,
                ZipArchiveMode.Create
            );
            foreach ((string name, byte[] content) in entries)
            {
                WriteEntry(archive, name, content);
            }

            if (pages is not null)
            {
                WriteMarker(archive, Profile, pages);
            }
        }

        private static void WriteMarker(
            ZipArchive archive,
            UpscalerProfile profile,
            PageUpscaleMetadata[] pages
        )
        {
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            markerService
                .WriteUpscalerJsonAsync(archive, profile, pages, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        private static void WriteLegacyMarker(ZipArchive archive, UpscalerProfile profile)
        {
            var markerService = new UpscalerJsonHandlingService(
                Substitute.For<ILogger<UpscalerJsonHandlingService>>(),
                new GenericFileSystem()
            );
            markerService
                .WriteUpscalerJsonAsync(archive, profile, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        private static void WriteEntry(ZipArchive archive, string name, byte[] data)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream stream = entry.Open();
            stream.Write(data);
        }

        public async ValueTask DisposeAsync()
        {
            await DbContext.DisposeAsync();
            await Database.DisposeAsync();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private sealed class HookedFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        /// <summary>Return true when the hook fully handled the move.</summary>
        public Func<string, string, bool, bool>? OnMove { get; set; }

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void Move(string sourceFileName, string destFileName) =>
            Move(sourceFileName, destFileName, overwrite: false);

        public void Move(string sourceFileName, string destFileName, bool overwrite)
        {
            if (OnMove?.Invoke(sourceFileName, destFileName, overwrite) == true)
            {
                return;
            }

            _inner.Move(sourceFileName, destFileName, overwrite);
        }

        public bool FileExists(string path) => _inner.FileExists(path);
    }
}
