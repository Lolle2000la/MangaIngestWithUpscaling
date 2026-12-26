using System.Data;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Storage contract of <see cref="ChapterUpscaleMetadataService" />: exact replacement (sorted,
/// deduplicated), model-file lookup reuse, DB-NULL enum columns, the sync-state upsert and the
/// chapter-missing no-op. Runs on whichever backend TEST_DB_PROVIDER selects.
/// </summary>
public class ChapterUpscaleMetadataServiceTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;
    private readonly ChapterUpscaleMetadataService _service;

    public ChapterUpscaleMetadataServiceTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
        _service = new ChapterUpscaleMetadataService(_context);
    }

    public async ValueTask DisposeAsync() => await _testDb.DisposeAsync();

    [Fact]
    public async Task Replace_SortsByPageIndexAndDropsLaterDuplicateIndexes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        // Input order is shuffled and each duplicated index carries a different version, so the
        // winner of the dedupe is observable: the first occurrence in input order must win.
        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [
                new PageUpscaleMetadata { PageIndex = 2, UpscalerVersion = "third-first" },
                new PageUpscaleMetadata { PageIndex = 0, UpscalerVersion = "zero-first" },
                new PageUpscaleMetadata { PageIndex = 1, UpscalerVersion = "one" },
                new PageUpscaleMetadata { PageIndex = 0, UpscalerVersion = "zero-second" },
                new PageUpscaleMetadata { PageIndex = 2, UpscalerVersion = "third-second" },
            ],
            cancellationToken: ct
        );

        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal([0, 1, 2], rows.Select(r => r.PageIndex));
        Assert.Equal("zero-first", rows[0].UpscalerVersion);
        Assert.Equal("third-first", rows[2].UpscalerVersion);
    }

    [Fact]
    public async Task Replace_ReusesOneLookupRowPerUniqueFileNameAcrossPagesAndChapters()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapterA = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);
        Chapter chapterB = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        await _service.ReplaceChapterPageMetadataAsync(
            chapterA.Id,
            [
                new PageUpscaleMetadata { PageIndex = 0, ModelFileName = "shared.onnx" },
                new PageUpscaleMetadata { PageIndex = 1, ModelFileName = "shared.onnx" },
            ],
            cancellationToken: ct
        );
        await _service.ReplaceChapterPageMetadataAsync(
            chapterB.Id,
            [
                new PageUpscaleMetadata { PageIndex = 0, ModelFileName = "shared.onnx" },
                new PageUpscaleMetadata { PageIndex = 1, ModelFileName = "other.onnx" },
            ],
            cancellationToken: ct
        );

        // Two distinct names, no matter how many rows reference them.
        Assert.Equal(2, await _context.UpscaleModelFiles.CountAsync(ct));
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterId == chapterA.Id || p.ChapterId == chapterB.Id)
            .ToListAsync(ct);
        Assert.All(rows, r => Assert.NotNull(r.ModelFileId));
        ChapterPageUpscale sharedA = rows.Single(r =>
            r.ChapterId == chapterA.Id && r.PageIndex == 0
        );
        ChapterPageUpscale sharedB = rows.Single(r =>
            r.ChapterId == chapterB.Id && r.PageIndex == 0
        );
        Assert.Equal(sharedA.ModelFileId, sharedB.ModelFileId);
        Assert.Equal("shared.onnx", sharedA.ModelFile!.FileName);
    }

    [Fact]
    public async Task Replace_KnownModelKeepsNumericColumnAndAlsoGetsTheLookupRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [
                new PageUpscaleMetadata
                {
                    PageIndex = 0,
                    Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                    ModelFileName = "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
                },
            ],
            cancellationToken: ct
        );

        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id, ct);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, row.Model);
        Assert.NotNull(row.ModelFileId);
        Assert.Equal(
            UpscaleModelMapping.GetFileName(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k),
            (
                await _context
                    .UpscaleModelFiles.AsNoTracking()
                    .SingleAsync(f => f.Id == row.ModelFileId, ct)
            ).FileName
        );
    }

    [Fact]
    public async Task Replace_CustomUnknownModelGetsNullColumnButStillGetsTheLookupRow()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [
                new PageUpscaleMetadata
                {
                    PageIndex = 0,
                    Model = UpscaleModel.Unknown,
                    ModelFileName = "my-custom-model.onnx",
                },
            ],
            cancellationToken: ct
        );

        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id, ct);
        Assert.Null(row.Model);
        Assert.NotNull(row.ModelFileId);
        UpscaleModelFile lookup = await _context
            .UpscaleModelFiles.AsNoTracking()
            .SingleAsync(f => f.Id == row.ModelFileId, ct);
        Assert.Equal("my-custom-model.onnx", lookup.FileName);
    }

    [Fact]
    public async Task Replace_PageWithoutModelFileNameLeavesModelFileIdNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 0, Model = UpscaleModel.Unknown }],
            cancellationToken: ct
        );

        ChapterPageUpscale row = await _context
            .ChapterPageUpscales.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id, ct);
        Assert.Null(row.ModelFileId);
        Assert.Equal(0, await _context.UpscaleModelFiles.CountAsync(ct));
    }

    [Fact]
    public async Task Replace_NormalizesModelFileNameToBoundedBaseName()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);
        string overLong =
            new string('x', ChapterUpscaleMetadataPersistence.MaxModelFileNameLength + 1) + ".onnx";

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [
                new PageUpscaleMetadata
                {
                    PageIndex = 0,
                    ModelFileName = @"  sub\dir\model.onnx  ",
                },
                new PageUpscaleMetadata { PageIndex = 1, ModelFileName = overLong },
                new PageUpscaleMetadata { PageIndex = 2, ModelFileName = "   " },
            ],
            cancellationToken: ct
        );

        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterId == chapter.Id)
            .OrderBy(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal("model.onnx", rows[0].ModelFile!.FileName);
        // An over-long or blank name is ignored, not truncated into a wrong lookup row.
        Assert.Null(rows[1].ModelFileId);
        Assert.Null(rows[2].ModelFileId);
        Assert.Equal(1, await _context.UpscaleModelFiles.CountAsync(ct));
    }

    [Fact]
    public async Task Replace_StoresUnknownAndUndefinedEnumsAsSqlNullNeverZero()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [
                // Explicit Unknown members.
                new PageUpscaleMetadata
                {
                    PageIndex = 0,
                    Model = UpscaleModel.Unknown,
                    ExecutionSide = UpscaleExecutionSide.Unknown,
                    ScaleFactor = ScaleFactor.Unknown,
                },
                // Undefined in-memory enum numbers: also DB NULL, never 0.
                new PageUpscaleMetadata
                {
                    PageIndex = 1,
                    Model = (UpscaleModel)9999,
                    ExecutionSide = (UpscaleExecutionSide)77,
                    ScaleFactor = (ScaleFactor)55,
                },
                // A defined value stores its number.
                new PageUpscaleMetadata
                {
                    PageIndex = 2,
                    Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                    ExecutionSide = UpscaleExecutionSide.Worker,
                    ScaleFactor = ScaleFactor.TwoX,
                },
            ],
            cancellationToken: ct
        );

        Assert.Equal((null, null, null), await ReadEnumRawAsync(chapter.Id, 0, ct));
        Assert.Equal((null, null, null), await ReadEnumRawAsync(chapter.Id, 1, ct));
        Assert.Equal(
            (
                (int?)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                (int?)UpscaleExecutionSide.Worker,
                (int?)ScaleFactor.TwoX
            ),
            await ReadEnumRawAsync(chapter.Id, 2, ct)
        );
    }

    [Fact]
    public async Task Replace_StoresIdentityAndEncodingWithAvifZeroPreserved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [
                // Entry names normalize to the archive entry form; Avif's defined 0 stores as 0.
                new PageUpscaleMetadata
                {
                    PageIndex = 0,
                    SourceEntryName = @".\pages\001.jpg",
                    OutputEntryName = "/pages/001.avif",
                    CompressionFormat = CompressionFormat.Avif,
                    Quality = 90,
                },
                // An undefined in-memory format number becomes DB NULL — never 0, which is Avif.
                new PageUpscaleMetadata
                {
                    PageIndex = 1,
                    CompressionFormat = (CompressionFormat)99,
                },
                // Another defined value stores its number.
                new PageUpscaleMetadata
                {
                    PageIndex = 2,
                    CompressionFormat = CompressionFormat.Webp,
                },
            ],
            cancellationToken: ct
        );

        Assert.Equal(
            (0, 90, "pages/001.jpg", "pages/001.avif"),
            await ReadIdentityEncodingRawAsync(chapter.Id, 0, ct)
        );
        Assert.Equal(
            (null, null, null, null),
            await ReadIdentityEncodingRawAsync(chapter.Id, 1, ct)
        );
        Assert.Equal((2, null, null, null), await ReadIdentityEncodingRawAsync(chapter.Id, 2, ct));
    }

    [Fact]
    public async Task Replace_RemovesStaleRowsAndLeavesOnlyTheExactSet()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);
        _context.ChapterPageUpscales.AddRange(
            Enumerable
                .Range(0, 4)
                .Select(i => new ChapterPageUpscale { ChapterId = chapter.Id, PageIndex = i })
        );
        await _context.SaveChangesAsync(ct);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 1 }, new PageUpscaleMetadata { PageIndex = 0 }],
            cancellationToken: ct
        );

        List<int> indexes = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Where(p => p.ChapterId == chapter.Id)
            .Select(p => p.PageIndex)
            .ToListAsync(ct);
        Assert.Equal([0, 1], indexes.OrderBy(i => i));
    }

    [Fact]
    public async Task Replace_MissingChapterIsANoOp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await _service.ReplaceChapterPageMetadataAsync(
            999_999,
            [new PageUpscaleMetadata { PageIndex = 0 }],
            cancellationToken: ct
        );

        Assert.Equal(0, await _context.ChapterPageUpscales.CountAsync(ct));
        Assert.Equal(0, await _context.ChapterUpscaleSyncStates.CountAsync(ct));
    }

    [Fact]
    public async Task Replace_AfterTheChapterWasDeletedDoesNotThrowOrLeavePartialRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);
        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 0 }],
            cancellationToken: ct
        );

        // Delete the chapter through a context that does not track the dependents, so the database
        // cascade (not the tracker) removes them — the state the service must tolerate.
        await using ApplicationDbContext deleter = _testDb.CreateContext();
        Chapter tracked = await deleter.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        deleter.Chapters.Remove(tracked);
        await deleter.SaveChangesAsync(ct);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 0 }],
            cancellationToken: ct
        );

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        Assert.Equal(0, await verifier.ChapterPageUpscales.CountAsync(ct));
        Assert.Equal(0, await verifier.ChapterUpscaleSyncStates.CountAsync(ct));
    }

    [Fact]
    public async Task Replace_ConcurrentChapterDeletionBetweenCheckAndInsert_RollsBackWithoutPartialRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);

        // The hook lands in the race window — the existence pre-check has passed, the write
        // transaction has taken no lock — and deletes the chapter through a context that does
        // not track the dependents, exactly like a concurrent deletion would.
        int written = await ChapterUpscaleMetadataPersistence.ReplaceWithSyncStateAsync(
            _context,
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 0, ModelFileName = "race.onnx" }],
            ChapterUpscaleSyncStateIntent.Synced,
            cancellationToken: ct,
            testHookBeforeWriteAttempts: async (_, token) =>
            {
                await using ApplicationDbContext deleter = _testDb.CreateContext();
                await deleter.Chapters.Where(c => c.Id == chapter.Id).ExecuteDeleteAsync(token);
            }
        );

        // The page insert violates the chapter foreign key; the rollback removed every partial
        // row — including the model-file lookup flushed inside the transaction — the re-check
        // after the rollback finds the chapter gone, and the write finishes quietly.
        Assert.Equal(0, written);
        await using ApplicationDbContext verifier = _testDb.CreateContext();
        Assert.Equal(
            0,
            await verifier.ChapterPageUpscales.CountAsync(p => p.ChapterId == chapter.Id, ct)
        );
        Assert.Equal(
            0,
            await verifier.ChapterUpscaleSyncStates.CountAsync(s => s.ChapterId == chapter.Id, ct)
        );
        Assert.Equal(0, await verifier.UpscaleModelFiles.CountAsync(ct));
        Assert.Equal(0, await verifier.Chapters.CountAsync(c => c.Id == chapter.Id, ct));
    }

    [Fact]
    public async Task Replace_ModelFileUniqueViolation_RetriesTheWriteAndCommitsExactlyOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);
        int saveAttempts = 0;

        // A real cross-connection unique race cannot be staged deterministically on SQLite:
        // shared-cache table locks answer a concurrent writer's lookup INSERT with SQLITE_BUSY
        // while this write's transaction holds its locks, instead of letting the race land. The
        // hook below fails the flush with the exact violation text SQLite produces for that race
        // ("UNIQUE constraint failed: UpscaleModelFiles.FileName"), which is what the retry
        // decision keys on; the retry logic itself is provider-neutral.
        int written = await ChapterUpscaleMetadataPersistence.ReplaceWithSyncStateAsync(
            _context,
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 0, ModelFileName = "race.onnx" }],
            ChapterUpscaleSyncStateIntent.Synced,
            cancellationToken: ct,
            testHookBeforeSaveChanges: (_, _) =>
            {
                saveAttempts++;
                if (saveAttempts == 1)
                {
                    throw new DbUpdateException(
                        "UNIQUE constraint failed: UpscaleModelFiles.FileName"
                    );
                }

                return Task.CompletedTask;
            }
        );

        // The first flush's violation matched the unique-race heuristic, so the attempt rolled
        // back and retried; the retry re-ran the whole write (the lookup re-query now sees the
        // winner's row in a real race) and committed exactly once.
        Assert.Equal(1, written);
        Assert.Equal(2, saveAttempts);
        Assert.Equal(1, await _context.UpscaleModelFiles.CountAsync(ct));
        List<ChapterPageUpscale> rows = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterId == chapter.Id)
            .ToListAsync(ct);
        ChapterPageUpscale row = Assert.Single(rows);
        Assert.Equal(0, row.PageIndex);
        Assert.Equal("race.onnx", row.ModelFile!.FileName);
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
    }

    [Fact]
    public async Task Replace_WithArchivePathRecordsSyncedStateWithTheCurrentFingerprint()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = CreateTempRoot();
        try
        {
            Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(
                _context,
                upscaledLibraryPath: root
            );
            string archivePath = ChapterUpscaleTestSupport.CreateArchiveFile(
                root,
                chapter,
                ("001.jpg", ChapterUpscaleTestSupport.ImageBytes("001"))
            );

            await _service.ReplaceChapterPageMetadataAsync(
                chapter.Id,
                [new PageUpscaleMetadata { PageIndex = 0 }],
                archivePath,
                ct
            );

            ChapterUpscaleSyncState state = await _context
                .ChapterUpscaleSyncStates.AsNoTracking()
                .SingleAsync(s => s.ChapterId == chapter.Id, ct);
            FileInfo info = new(archivePath);
            Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
            Assert.Equal(info.Length, state.ArchiveLength);
            Assert.Equal(TruncateToMicroseconds(info.LastWriteTimeUtc), state.ArchiveLastWriteUtc);
            Assert.Equal(0, state.FailureCount);
            Assert.Null(state.LastFailureMessage);
            Assert.NotNull(state.LastAttemptUtc);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Replace_OverAnExistingUnreadableStateResetsTheFailureBookkeeping()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Unreadable,
                FailureCount = 3,
                LastFailureMessage = "old failure",
                LastAttemptUtc = DateTime.UtcNow.AddHours(-1),
            }
        );
        await _context.SaveChangesAsync(ct);

        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 0 }],
            cancellationToken: ct
        );

        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Synced, state.Status);
        Assert.Equal(0, state.FailureCount);
        Assert.Null(state.LastFailureMessage);
    }

    [Fact]
    public async Task Clear_RemovesPageRowsAndSyncStateAndToleratesAMissingChapter()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await ChapterUpscaleTestSupport.SeedChapterAsync(_context);
        await _service.ReplaceChapterPageMetadataAsync(
            chapter.Id,
            [new PageUpscaleMetadata { PageIndex = 0 }],
            cancellationToken: ct
        );
        Assert.Equal(1, await _context.ChapterUpscaleSyncStates.CountAsync(ct));

        await _service.ClearChapterPageMetadataAsync(chapter.Id, ct);
        Assert.Equal(0, await _context.ChapterPageUpscales.CountAsync(ct));
        Assert.Equal(0, await _context.ChapterUpscaleSyncStates.CountAsync(ct));

        // A missing chapter is a no-op, not an error.
        await _service.ClearChapterPageMetadataAsync(999_999, ct);
    }

    private static DateTime TruncateToMicroseconds(DateTime value) =>
        new(value.Ticks - value.Ticks % 10, value.Kind);

    private static string CreateTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), $"miwu-meta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private async Task<(int? Model, int? ExecutionSide, int? ScaleFactor)> ReadEnumRawAsync(
        int chapterId,
        int pageIndex,
        CancellationToken ct
    )
    {
        // The reader owns the command; disposing the reader disposes the command.
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT \"Model\", \"ExecutionSide\", \"ScaleFactor\" FROM \"ChapterPageUpscales\" "
                + "WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapterId),
            ("@pageIndex", pageIndex)
        );
        Assert.True(await reader.ReadAsync(ct), "The page row was not found.");
        return (
            reader.IsDBNull(0) ? null : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2)
        );
    }

    private async Task<(
        int? Format,
        int? Quality,
        string? Source,
        string? Output
    )> ReadIdentityEncodingRawAsync(int chapterId, int pageIndex, CancellationToken ct)
    {
        // The reader owns the command; disposing the reader disposes the command.
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT \"CompressionFormat\", \"Quality\", \"SourceEntryName\", \"OutputEntryName\" "
                + "FROM \"ChapterPageUpscales\" "
                + "WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapterId),
            ("@pageIndex", pageIndex)
        );
        Assert.True(await reader.ReadAsync(ct), "The page row was not found.");
        return (
            reader.IsDBNull(0) ? null : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3)
        );
    }

    private async Task<DbDataReader> ExecuteReaderAsync(
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters
    )
    {
        DbConnection connection = _context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object value) in parameters)
        {
            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return await command.ExecuteReaderAsync(ct);
    }
}
