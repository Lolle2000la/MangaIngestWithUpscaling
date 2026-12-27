using System.Data;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Data;

/// <summary>
/// Storage-level contract for the legacy color-routing repair fallback state: the per-chapter
/// 1:1 <see cref="ChapterLegacyColorRepairState" /> row, the composite
/// <c>(ChapterId, PageIndex)</c> key of <see cref="ChapterLegacyColorRepairPage" />, the chapter
/// cascade, and the tolerant enum converters. <c>ScaleFactor</c> follows the
/// <see cref="ChapterPageUpscale" /> rule (null/Unknown/undefined collapse to DB <c>NULL</c>),
/// while <see cref="ChapterLegacyColorRepairPage.CompressionFormat" /> is the documented exception
/// (its defined 0, Avif, is stored as 0 and only null/undefined read as <c>NULL</c>). The
/// non-null int enums (<c>Status</c>, <c>Outcome</c>, <c>QualityProvenance</c>) store their
/// numbers — including Unknown (0) — and read an undefined stored number back as Unknown.
/// These run against whichever backend <c>TEST_DB_PROVIDER</c> selects, so the same assertions
/// hold on SQLite and PostgreSQL.
/// </summary>
public class LegacyColorRepairStateStorageTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;

    public LegacyColorRepairStateStorageTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
    }

    public async ValueTask DisposeAsync() => await _testDb.DisposeAsync();

    [Fact]
    public async Task DeleteChapter_CascadesRepairStateAndPages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = chapter.Id,
                Status = ChapterLegacyColorRepairStatus.Claimed,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage { ChapterId = chapter.Id, PageIndex = 0 }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage { ChapterId = chapter.Id, PageIndex = 1 }
        );
        await _context.SaveChangesAsync(ct);

        // Delete through a context that does not track the dependents, so the database cascade —
        // not EF client-side cascade — is what removes them.
        await using ApplicationDbContext deleter = _testDb.CreateContext();
        Chapter tracked = await deleter.Chapters.SingleAsync(c => c.Id == chapter.Id, ct);
        deleter.Chapters.Remove(tracked);
        await deleter.SaveChangesAsync(ct);

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        Assert.Equal(
            0,
            await verifier.ChapterLegacyColorRepairStates.CountAsync(
                s => s.ChapterId == chapter.Id,
                ct
            )
        );
        Assert.Equal(
            0,
            await verifier.ChapterLegacyColorRepairPages.CountAsync(
                p => p.ChapterId == chapter.Id,
                ct
            )
        );
    }

    [Fact]
    public async Task CompositeKey_IsChapterIdPlusPageIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Two pages of the same chapter coexist only because PageIndex is part of the key.
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage { ChapterId = chapter.Id, PageIndex = 0 }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage { ChapterId = chapter.Id, PageIndex = 1 }
        );
        await _context.SaveChangesAsync(ct);
        Assert.Equal(
            2,
            await _context.ChapterLegacyColorRepairPages.CountAsync(
                p => p.ChapterId == chapter.Id,
                ct
            )
        );

        // A second row repeating the full key is rejected by the database. A fresh context avoids
        // the change tracker's client-side duplicate detection, so this proves the DB constraint.
        await using ApplicationDbContext other = _testDb.CreateContext();
        other.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage { ChapterId = chapter.Id, PageIndex = 0 }
        );
        await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync(ct));
    }

    [Fact]
    public async Task ScaleFactorColumn_StoresNullForNullAndUnknown()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Page 0 leaves ScaleFactor unset (null); page 1 sets it to Unknown (0).
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage { ChapterId = chapter.Id, PageIndex = 0 }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = chapter.Id,
                PageIndex = 1,
                ScaleFactor = ScaleFactor.Unknown,
            }
        );
        await _context.SaveChangesAsync(ct);

        // Both rows must store DB NULL — never the number 0.
        int? nullRow = await ReadScaleFactorRawAsync(chapter.Id, 0, ct);
        int? unknownRow = await ReadScaleFactorRawAsync(chapter.Id, 1, ct);

        Assert.Null(nullRow);
        Assert.Null(unknownRow);
    }

    [Fact]
    public async Task CompressionFormatColumn_StoresAvifAsZeroAndReadsItBackAsAvif()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Page 0 leaves the format unset; page 1 stores Avif. Avif is the defined value 0: it must
        // be stored as 0, never as the NULL the other nullable per-page enums use for "unknown".
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage { ChapterId = chapter.Id, PageIndex = 0 }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = chapter.Id,
                PageIndex = 1,
                CompressionFormat = CompressionFormat.Avif,
            }
        );
        await _context.SaveChangesAsync(ct);

        int? nullRow = await ReadCompressionFormatRawAsync(chapter.Id, 0, ct);
        int? avifRow = await ReadCompressionFormatRawAsync(chapter.Id, 1, ct);

        Assert.Null(nullRow);
        Assert.Equal(0, avifRow!.Value);

        // And the stored 0 reads back through the converter as Avif, not null.
        _context.ChangeTracker.Clear();
        ChapterLegacyColorRepairPage avifPage = await _context
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id && p.PageIndex == 1, ct);
        Assert.Equal(CompressionFormat.Avif, avifPage.CompressionFormat);
    }

    [Fact]
    public async Task NonNullEnumColumns_StoreTheirNumbersIncludingUnknown()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = chapter.Id,
                Status = ChapterLegacyColorRepairStatus.Unknown,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                Outcome = LegacyColorRepairPageOutcome.Unknown,
                QualityProvenance = LegacyColorRepairQualityProvenance.MarkerRoot,
            }
        );
        await _context.SaveChangesAsync(ct);

        // Unknown (0) is a meaningful stored value on these columns — never NULL — and MarkerRoot
        // stores its defined number (1).
        int? status = await ReadStateStatusRawAsync(chapter.Id, ct);
        (int? Outcome, int? QualityProvenance) enums = await ReadPageEnumsRawAsync(
            chapter.Id,
            0,
            ct
        );

        Assert.NotNull(status);
        Assert.Equal(0, status!.Value);
        Assert.NotNull(enums.Outcome);
        Assert.Equal(0, enums.Outcome!.Value);
        Assert.NotNull(enums.QualityProvenance);
        Assert.Equal(1, enums.QualityProvenance!.Value);
    }

    [Fact]
    public async Task NonNullEnumColumns_TolerantReadOfUndefinedNumbers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = chapter.Id,
                Status = ChapterLegacyColorRepairStatus.Completed,
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = chapter.Id,
                PageIndex = 0,
                Outcome = LegacyColorRepairPageOutcome.Unknown,
                QualityProvenance = LegacyColorRepairQualityProvenance.FormatDefault,
            }
        );
        await _context.SaveChangesAsync(ct);

        // Corrupt every non-null enum column with an undefined number via raw SQL.
        await ExecuteRawAsync(
            "UPDATE \"ChapterLegacyColorRepairStates\" SET \"Status\" = 999 "
                + "WHERE \"ChapterId\" = @chapterId",
            ct,
            ("@chapterId", chapter.Id)
        );
        await ExecuteRawAsync(
            "UPDATE \"ChapterLegacyColorRepairPages\" SET \"Outcome\" = 998, "
                + "\"QualityProvenance\" = 997 "
                + "WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapter.Id),
            ("@pageIndex", 0)
        );

        _context.ChangeTracker.Clear();
        ChapterLegacyColorRepairState state = await _context
            .ChapterLegacyColorRepairStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        ChapterLegacyColorRepairPage page = await _context
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id && p.PageIndex == 0, ct);

        // Every undefined number reads back as Unknown without throwing.
        Assert.Equal(ChapterLegacyColorRepairStatus.Unknown, state.Status);
        Assert.Equal(LegacyColorRepairPageOutcome.Unknown, page.Outcome);
        Assert.Equal(LegacyColorRepairQualityProvenance.Unknown, page.QualityProvenance);
    }

    [Fact]
    public async Task RepairStateAndPage_RoundTripEveryField()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        DateTime claimExpiresUtc = new(2024, 7, 8, 9, 10, 11, DateTimeKind.Utc);
        DateTime lastAttemptUtc = new(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        DateTime completedAtUtc = new(2024, 6, 8, 9, 10, 11, DateTimeKind.Utc);
        DateTime updatedAtUtc = new(2024, 6, 9, 10, 11, 12, DateTimeKind.Utc);

        _context.ChapterLegacyColorRepairStates.Add(
            new ChapterLegacyColorRepairState
            {
                ChapterId = chapter.Id,
                AlgorithmVersion = 7,
                ArchiveFingerprint = "fingerprint-abc",
                Status = ChapterLegacyColorRepairStatus.Failed,
                ClaimToken = "claim-token-xyz",
                ClaimExpiresUtc = claimExpiresUtc,
                LastAttemptUtc = lastAttemptUtc,
                CompletedAtUtc = completedAtUtc,
                FailureCount = 3,
                LastFailureMessage = "decoder failed",
                ResultSummary = "no pages needed repair",
            }
        );
        _context.ChapterLegacyColorRepairPages.Add(
            new ChapterLegacyColorRepairPage
            {
                ChapterId = chapter.Id,
                PageIndex = 2,
                SourceEntryName = "volume1/003.jpg",
                OutputEntryName = "volume1/003.avif",
                Outcome = LegacyColorRepairPageOutcome.Unknown,
                SourceIsGrayscale = true,
                SourceGrayscaleScore = 0.125,
                OutputIsGrayscale = false,
                OutputGrayscaleScore = 0.875,
                ScaleFactor = ScaleFactor.TwoX,
                MaxDimension = 1600,
                EnableSmartDownscale = true,
                SmartDownscaleThreshold = 0.35,
                SmartDownscaleFactor = 0.9,
                EffectiveSmartDownscaleFactor = 0.85,
                CompressionFormat = CompressionFormat.Avif,
                Quality = 75,
                QualityProvenance = LegacyColorRepairQualityProvenance.ChapterProfile,
                UpdatedAtUtc = updatedAtUtc,
                FailureMessage = "page failed",
            }
        );
        await _context.SaveChangesAsync(ct);

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        ChapterLegacyColorRepairState state = await verifier
            .ChapterLegacyColorRepairStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(chapter.Id, state.ChapterId);
        Assert.Equal(7, state.AlgorithmVersion);
        Assert.Equal("fingerprint-abc", state.ArchiveFingerprint);
        Assert.Equal(ChapterLegacyColorRepairStatus.Failed, state.Status);
        Assert.Equal("claim-token-xyz", state.ClaimToken);
        Assert.Equal(claimExpiresUtc, state.ClaimExpiresUtc);
        Assert.Equal(lastAttemptUtc, state.LastAttemptUtc);
        Assert.Equal(completedAtUtc, state.CompletedAtUtc);
        Assert.Equal(3, state.FailureCount);
        Assert.Equal("decoder failed", state.LastFailureMessage);
        Assert.Equal("no pages needed repair", state.ResultSummary);

        ChapterLegacyColorRepairPage page = await verifier
            .ChapterLegacyColorRepairPages.AsNoTracking()
            .SingleAsync(p => p.ChapterId == chapter.Id && p.PageIndex == 2, ct);
        Assert.Equal(chapter.Id, page.ChapterId);
        Assert.Equal(2, page.PageIndex);
        Assert.Equal("volume1/003.jpg", page.SourceEntryName);
        Assert.Equal("volume1/003.avif", page.OutputEntryName);
        Assert.Equal(LegacyColorRepairPageOutcome.Unknown, page.Outcome);
        Assert.Equal(true, page.SourceIsGrayscale);
        Assert.Equal(0.125, page.SourceGrayscaleScore);
        Assert.Equal(false, page.OutputIsGrayscale);
        Assert.Equal(0.875, page.OutputGrayscaleScore);
        Assert.Equal(ScaleFactor.TwoX, page.ScaleFactor);
        Assert.Equal(1600, page.MaxDimension);
        Assert.Equal(true, page.EnableSmartDownscale);
        Assert.Equal(0.35, page.SmartDownscaleThreshold);
        Assert.Equal(0.9, page.SmartDownscaleFactor);
        Assert.Equal(0.85, page.EffectiveSmartDownscaleFactor);
        Assert.Equal(CompressionFormat.Avif, page.CompressionFormat);
        Assert.Equal(75, page.Quality);
        Assert.Equal(LegacyColorRepairQualityProvenance.ChapterProfile, page.QualityProvenance);
        Assert.Equal(updatedAtUtc, page.UpdatedAtUtc);
        Assert.Equal("page failed", page.FailureMessage);
    }

    private static async Task<Chapter> SeedChapterAsync(
        ApplicationDbContext context,
        CancellationToken ct
    )
    {
        string unique = Guid.NewGuid().ToString("N");
        Library library = new() { Name = $"Library {unique}", NotUpscaledLibraryPath = "/regular" };
        Manga manga = new() { PrimaryTitle = $"Manga {unique}", Library = library };
        Chapter chapter = new()
        {
            FileName = "chapter1.cbz",
            RelativePath = $"Manga {unique}/chapter1.cbz",
            Manga = manga,
        };
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(ct);
        return chapter;
    }

    private async Task<int?> ReadScaleFactorRawAsync(
        int chapterId,
        int pageIndex,
        CancellationToken ct
    )
    {
        // The reader owns the command; disposing the reader disposes the command.
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT \"ScaleFactor\" FROM \"ChapterLegacyColorRepairPages\" "
                + "WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapterId),
            ("@pageIndex", pageIndex)
        );
        Assert.True(await reader.ReadAsync(ct), "The seeded repair page row was not found.");
        return reader.IsDBNull(0) ? null : reader.GetInt32(0);
    }

    private async Task<int?> ReadCompressionFormatRawAsync(
        int chapterId,
        int pageIndex,
        CancellationToken ct
    )
    {
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT \"CompressionFormat\" FROM \"ChapterLegacyColorRepairPages\" "
                + "WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapterId),
            ("@pageIndex", pageIndex)
        );
        Assert.True(await reader.ReadAsync(ct), "The seeded repair page row was not found.");
        return reader.IsDBNull(0) ? null : reader.GetInt32(0);
    }

    private async Task<int?> ReadStateStatusRawAsync(int chapterId, CancellationToken ct)
    {
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT \"Status\" FROM \"ChapterLegacyColorRepairStates\" "
                + "WHERE \"ChapterId\" = @chapterId",
            ct,
            ("@chapterId", chapterId)
        );
        Assert.True(await reader.ReadAsync(ct), "The seeded repair state row was not found.");
        return reader.IsDBNull(0) ? null : reader.GetInt32(0);
    }

    private async Task<(int? Outcome, int? QualityProvenance)> ReadPageEnumsRawAsync(
        int chapterId,
        int pageIndex,
        CancellationToken ct
    )
    {
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT \"Outcome\", \"QualityProvenance\" FROM \"ChapterLegacyColorRepairPages\" "
                + "WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapterId),
            ("@pageIndex", pageIndex)
        );
        Assert.True(await reader.ReadAsync(ct), "The seeded repair page row was not found.");
        return (
            reader.IsDBNull(0) ? null : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1)
        );
    }

    private async Task ExecuteRawAsync(
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters
    )
    {
        await using DbCommand command = await CreateOpenCommandAsync(sql, ct, parameters);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<DbDataReader> ExecuteReaderAsync(
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters
    )
    {
        DbCommand command = await CreateOpenCommandAsync(sql, ct, parameters);
        return await command.ExecuteReaderAsync(ct);
    }

    /// <summary>
    /// Opens the context's connection if EF has closed it and builds a parameterized command. The
    /// raw commands here deliberately bypass EF's value converters so the tests can read and write
    /// the stored representation directly. Double-quoted identifiers and <c>@name</c> parameters are
    /// understood by both the SQLite and Npgsql providers.
    /// </summary>
    private async Task<DbCommand> CreateOpenCommandAsync(
        string sql,
        CancellationToken ct,
        (string Name, object Value)[] parameters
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
        return command;
    }
}
