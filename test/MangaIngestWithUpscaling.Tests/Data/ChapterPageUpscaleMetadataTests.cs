using System.Data;
using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace MangaIngestWithUpscaling.Tests.Data;

/// <summary>
/// Storage-level contract for the durable per-page upscale metadata: the composite
/// <c>(ChapterId, PageIndex)</c> key, the shared <see cref="UpscaleModelFile" /> lookup (unique file
/// name, reused across pages, restrict-on-delete), the chapter cascade, and the tolerant enum
/// converters (null/Unknown/undefined collapse to DB <c>NULL</c> on the nullable per-page columns,
/// while <see cref="ChapterUpscaleSyncStatus" /> is pinned to a non-null int).
/// <see cref="ChapterPageUpscale.CompressionFormat" /> is the documented exception: it has no
/// Unknown member, so its defined 0 (Avif) is stored as 0 and only null/undefined read as
/// <c>NULL</c>. These run against whichever backend <c>TEST_DB_PROVIDER</c> selects, so the same
/// assertions hold on SQLite and PostgreSQL.
/// </summary>
public class ChapterPageUpscaleMetadataTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly ApplicationDbContext _context;

    public ChapterPageUpscaleMetadataTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _context = _testDb.Context;
    }

    public async ValueTask DisposeAsync() => await _testDb.DisposeAsync();

    [Fact]
    public async Task CompositeKey_IsChapterIdPlusPageIndex()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Two pages of the same chapter coexist only because PageIndex is part of the key.
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                },
            }
        );
        await _context.SaveChangesAsync(ct);
        Assert.Equal(
            2,
            await _context.ChapterPageUpscales.CountAsync(
                p => p.ChapterPage.ChapterId == chapter.Id,
                ct
            )
        );

        // A second row repeating the full key is rejected by the database. A fresh context avoids
        // the change tracker's client-side duplicate detection, so this proves the DB constraint.
        await using ApplicationDbContext other = _testDb.CreateContext();
        other.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
            }
        );
        await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync(ct));
    }

    [Fact]
    public async Task ModelFile_FileNameIsUnique()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        _context.UpscaleModelFiles.Add(new UpscaleModelFile { FileName = "model.onnx" });
        await _context.SaveChangesAsync(ct);

        // FileName is not the primary key, so EF does not detect this client-side; the unique index
        // must reject the duplicate.
        _context.UpscaleModelFiles.Add(new UpscaleModelFile { FileName = "model.onnx" });
        await Assert.ThrowsAsync<DbUpdateException>(() => _context.SaveChangesAsync(ct));
    }

    [Fact]
    public async Task ModelFile_IsSharedAcrossPagesAndResolvesThroughTheForeignKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        UpscaleModelFile modelFile = new() { FileName = "shared.onnx" };
        _context.UpscaleModelFiles.Add(modelFile);
        await _context.SaveChangesAsync(ct);

        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                ModelFileId = modelFile.Id,
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                },
                ModelFileId = modelFile.Id,
            }
        );
        await _context.SaveChangesAsync(ct);

        // One lookup row serves both pages, and each page resolves back to it.
        Assert.Equal(1, await _context.UpscaleModelFiles.CountAsync(ct));
        ChapterPageUpscale[] pages = await _context
            .ChapterPageUpscales.Include(p => p.ChapterPage)
            .Include(p => p.ModelFile)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToArrayAsync(ct);
        Assert.Equal(2, pages.Length);
        Assert.All(pages, p => Assert.Equal("shared.onnx", p.ModelFile!.FileName));
    }

    [Fact]
    public async Task DeleteChapter_CascadesPageUpscalesAndSyncState()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
            }
        );
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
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
            await verifier.ChapterPageUpscales.CountAsync(
                p => p.ChapterPage.ChapterId == chapter.Id,
                ct
            )
        );
        Assert.Equal(
            0,
            await verifier.ChapterUpscaleSyncStates.CountAsync(s => s.ChapterId == chapter.Id, ct)
        );
    }

    [Fact]
    public async Task DeleteReferencedModelFile_IsRestricted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        UpscaleModelFile modelFile = new() { FileName = "referenced.onnx" };
        _context.UpscaleModelFiles.Add(modelFile);
        await _context.SaveChangesAsync(ct);
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                ModelFileId = modelFile.Id,
            }
        );
        await _context.SaveChangesAsync(ct);

        // The lookup outlives chapters: deleting a still-referenced file must fail (Restrict), not
        // cascade or set null. A fresh context keeps EF from tracking the referencing page.
        await using ApplicationDbContext deleter = _testDb.CreateContext();
        UpscaleModelFile tracked = await deleter.UpscaleModelFiles.SingleAsync(
            m => m.Id == modelFile.Id,
            ct
        );
        deleter.UpscaleModelFiles.Remove(tracked);
        await Assert.ThrowsAsync<DbUpdateException>(() => deleter.SaveChangesAsync(ct));

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        Assert.Equal(1, await verifier.UpscaleModelFiles.CountAsync(m => m.Id == modelFile.Id, ct));
    }

    [Fact]
    public async Task DeleteChapter_WithPagesReferencingModelFiles_RemovesTheRowsButKeepsTheLookupRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // One page references a known model's lookup file, the other a custom one; both pages and
        // the sync state belong to the chapter, the lookup rows outlive it.
        UpscaleModelFile knownModelFile = new()
        {
            Id = (int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            FileName = UpscaleModelMapping.GetFileName(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k)!,
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
        };
        UpscaleModelFile customModelFile = new()
        {
            Id = UpscalerMarkerSchemaLimits.CustomModelIdMinimum,
            FileName = "custom-model.onnx",
            Model = null,
        };
        _context.UpscaleModelFiles.AddRange(knownModelFile, customModelFile);
        await _context.SaveChangesAsync(ct);
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
                ModelFileId = knownModelFile.Id,
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                },
                ModelFileId = customModelFile.Id,
            }
        );
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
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
            await verifier.ChapterPageUpscales.CountAsync(
                p => p.ChapterPage.ChapterId == chapter.Id,
                ct
            )
        );
        Assert.Equal(
            0,
            await verifier.ChapterUpscaleSyncStates.CountAsync(s => s.ChapterId == chapter.Id, ct)
        );

        // The lookup outlives the chapter: both model-file rows survive the cascade untouched.
        Assert.Equal(2, await verifier.UpscaleModelFiles.CountAsync(ct));
        Assert.True(await verifier.UpscaleModelFiles.AnyAsync(m => m.Id == knownModelFile.Id, ct));
        Assert.True(await verifier.UpscaleModelFiles.AnyAsync(m => m.Id == customModelFile.Id, ct));
    }

    [Fact]
    public async Task NullableEnumColumns_StoreNullForNullAndUnknown()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Page 0 leaves all three nullable enums unset (null); page 1 sets each to Unknown (0).
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                },
                Model = UpscaleModel.Unknown,
                ExecutionSide = UpscaleExecutionSide.Unknown,
                ScaleFactor = ScaleFactor.Unknown,
            }
        );
        await _context.SaveChangesAsync(ct);

        // Both rows must store DB NULL — never the number 0 — for all three columns.
        (int? Model, int? ExecutionSide, int? ScaleFactor) nullRow = await ReadEnumRawAsync(
            chapter.Id,
            0,
            ct
        );
        (int? Model, int? ExecutionSide, int? ScaleFactor) unknownRow = await ReadEnumRawAsync(
            chapter.Id,
            1,
            ct
        );

        Assert.Null(nullRow.Model);
        Assert.Null(nullRow.ExecutionSide);
        Assert.Null(nullRow.ScaleFactor);
        Assert.Null(unknownRow.Model);
        Assert.Null(unknownRow.ExecutionSide);
        Assert.Null(unknownRow.ScaleFactor);
    }

    [Fact]
    public async Task NullableEnumColumns_TolerantReadOfUndefinedZeroAndNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Two identical pages with defined enum values; page 0 is then corrupted with raw SQL.
        _context.ChapterPageUpscales.Add(NewDefinedPage(chapter.Id, 0));
        _context.ChapterPageUpscales.Add(NewDefinedPage(chapter.Id, 1));
        await _context.SaveChangesAsync(ct);

        await ExecuteRawAsync(
            "UPDATE \"ChapterPageUpscales\" "
                + "SET \"Model\" = 999, \"ExecutionSide\" = 0, \"ScaleFactor\" = NULL "
                + "WHERE \"ChapterPageId\" IN ("
                + "SELECT \"Id\" FROM \"ChapterPages\" WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex)",
            ct,
            ("@chapterId", chapter.Id),
            ("@pageIndex", 0)
        );

        _context.ChangeTracker.Clear();
        ChapterPageUpscale[] pages = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToArrayAsync(ct);

        // The corrupted row reads every undefined/zero/null value back as null without throwing.
        Assert.Null(pages[0].Model);
        Assert.Null(pages[0].ExecutionSide);
        Assert.Null(pages[0].ScaleFactor);

        // The untouched row still round-trips its defined values, so the converter is not simply
        // returning null for everything.
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, pages[1].Model);
        Assert.Equal(UpscaleExecutionSide.Server, pages[1].ExecutionSide);
        Assert.Equal(ScaleFactor.TwoX, pages[1].ScaleFactor);
    }

    [Fact]
    public async Task IdentityAndEncodingColumns_RoundTripNamesFormatAndQuality()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Page 0 carries the full identity + encoding snapshot; page 1 leaves every new column
        // unset, so the round trip must preserve both the values and the NULLs.
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                    EntryName = "volume1/001.jpg",
                },
                OutputEntryName = "volume1/001.webp",
                CompressionFormat = CompressionFormat.Webp,
                Quality = 90,
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                },
            }
        );
        await _context.SaveChangesAsync(ct);

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        ChapterPageUpscale[] pages = await verifier
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToArrayAsync(ct);

        Assert.Equal("volume1/001.jpg", pages[0].ChapterPage.EntryName);
        Assert.Equal("volume1/001.webp", pages[0].OutputEntryName);
        Assert.Equal(CompressionFormat.Webp, pages[0].CompressionFormat);
        Assert.Equal(90, pages[0].Quality);

        Assert.Null(pages[1].ChapterPage.EntryName);
        Assert.Null(pages[1].OutputEntryName);
        Assert.Null(pages[1].CompressionFormat);
        Assert.Null(pages[1].Quality);
    }

    [Fact]
    public async Task CompressionFormatColumn_StoresAvifAsZeroNotNullAndWebpAsTwo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Page 0 leaves the format unset; page 1 stores Avif and page 2 Webp. Avif is the defined
        // value 0: it must be stored as 0, never as the NULL the other nullable per-page enums use
        // for "unknown".
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                },
                CompressionFormat = CompressionFormat.Avif,
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 2,
                },
                CompressionFormat = CompressionFormat.Webp,
            }
        );
        await _context.SaveChangesAsync(ct);

        (int? Format, int? Quality) nullRow = await ReadEncodingRawAsync(chapter.Id, 0, ct);
        (int? Format, int? Quality) avifRow = await ReadEncodingRawAsync(chapter.Id, 1, ct);
        (int? Format, int? Quality) webpRow = await ReadEncodingRawAsync(chapter.Id, 2, ct);

        Assert.Null(nullRow.Format);
        Assert.Equal(0, avifRow.Format!.Value);
        Assert.Equal(2, webpRow.Format!.Value);
        Assert.Null(nullRow.Quality);
        Assert.Null(avifRow.Quality);
        Assert.Null(webpRow.Quality);
    }

    [Fact]
    public async Task CompressionFormatColumn_TolerantReadOfUndefinedNumberAndStoredZero()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);

        // Two pages with defined formats; page 0 is then corrupted with raw SQL to an undefined
        // number (99) and page 1 to a stored 0, which must read back as the defined Avif member.
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 0,
                },
                CompressionFormat = CompressionFormat.Png,
            }
        );
        _context.ChapterPageUpscales.Add(
            new ChapterPageUpscale
            {
                ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
                {
                    ChapterId = chapter.Id,
                    PageIndex = 1,
                },
                CompressionFormat = CompressionFormat.Jpg,
            }
        );
        await _context.SaveChangesAsync(ct);

        await ExecuteRawAsync(
            "UPDATE \"ChapterPageUpscales\" SET \"CompressionFormat\" = 99 "
                + "WHERE \"ChapterPageId\" IN ("
                + "SELECT \"Id\" FROM \"ChapterPages\" WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex)",
            ct,
            ("@chapterId", chapter.Id),
            ("@pageIndex", 0)
        );
        await ExecuteRawAsync(
            "UPDATE \"ChapterPageUpscales\" SET \"CompressionFormat\" = 0 "
                + "WHERE \"ChapterPageId\" IN ("
                + "SELECT \"Id\" FROM \"ChapterPages\" WHERE \"ChapterId\" = @chapterId AND \"PageIndex\" = @pageIndex)",
            ct,
            ("@chapterId", chapter.Id),
            ("@pageIndex", 1)
        );

        _context.ChangeTracker.Clear();
        ChapterPageUpscale[] pages = await _context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToArrayAsync(ct);

        // The undefined number reads as null without throwing; the stored 0 reads as Avif, not
        // null — the converter must not apply the other enums' "0 is Unknown" rule here.
        Assert.Null(pages[0].CompressionFormat);
        Assert.Equal(CompressionFormat.Avif, pages[1].CompressionFormat);
    }

    [Fact]
    public async Task SyncStatus_IsStoredAsANonNegativeIntegerForEveryMember()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ChapterUpscaleSyncStatus[] statuses =
        [
            ChapterUpscaleSyncStatus.Unknown,
            ChapterUpscaleSyncStatus.Synced,
            ChapterUpscaleSyncStatus.LegacyMarker,
            ChapterUpscaleSyncStatus.NoMarker,
            ChapterUpscaleSyncStatus.Unreadable,
        ];
        int[] expectedRaw = [0, 1, 2, 3, 4];

        var chapterIds = new List<int>();
        for (int i = 0; i < statuses.Length; i++)
        {
            Chapter chapter = await SeedChapterAsync(_context, ct);
            _context.ChapterUpscaleSyncStates.Add(
                new ChapterUpscaleSyncState { ChapterId = chapter.Id, Status = statuses[i] }
            );
            chapterIds.Add(chapter.Id);
        }
        await _context.SaveChangesAsync(ct);

        // Unknown (0) is a meaningful stored status here: every member is pinned to its exact
        // non-null integer, so none of them is ever stored as NULL.
        for (int i = 0; i < statuses.Length; i++)
        {
            int? stored = await ReadSyncStatusRawAsync(chapterIds[i], ct);
            Assert.NotNull(stored);
            Assert.Equal(expectedRaw[i], stored!.Value);
        }
    }

    [Fact]
    public async Task SyncStatus_TolerantReadOfUndefinedNumber()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Chapter chapter = await SeedChapterAsync(_context, ct);
        _context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = chapter.Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
        );
        await _context.SaveChangesAsync(ct);

        await ExecuteRawAsync(
            "UPDATE \"ChapterUpscaleSyncStates\" SET \"Status\" = 999 WHERE \"ChapterId\" = @chapterId",
            ct,
            ("@chapterId", chapter.Id)
        );

        _context.ChangeTracker.Clear();
        ChapterUpscaleSyncState state = await _context
            .ChapterUpscaleSyncStates.AsNoTracking()
            .SingleAsync(s => s.ChapterId == chapter.Id, ct);
        Assert.Equal(ChapterUpscaleSyncStatus.Unknown, state.Status);
    }

    [Fact]
    public async Task ChapterPageUpscaleSchema_HasNoPerRowModelFileNameColumn()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<string> columns = await GetColumnNamesAsync("ChapterPageUpscales", ct);

        // The file name is normalized through UpscaleModelFile, so there is deliberately no
        // denormalized per-row string column.
        Assert.DoesNotContain("ModelFileName", columns, StringComparer.Ordinal);

        // Sanity: the columns the design does require are present.
        Assert.Contains("ModelFileId", columns, StringComparer.Ordinal);
        Assert.Contains("UpscalerVersion", columns, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ModelFile_ModelColumnStoresEnumNullForCustomAndUnknown_AndIsUniqueWhenNonNull()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const UpscaleModel known = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k;

        _context.UpscaleModelFiles.Add(
            new UpscaleModelFile
            {
                Id = (int)known,
                FileName = UpscaleModelMapping.GetFileName(known)!,
                Model = known,
            }
        );
        _context.UpscaleModelFiles.Add(
            new UpscaleModelFile
            {
                Id = UpscalerMarkerSchemaLimits.CustomModelIdMinimum,
                FileName = "custom-one.onnx",
                Model = null,
            }
        );
        _context.UpscaleModelFiles.Add(
            new UpscaleModelFile
            {
                Id = UpscalerMarkerSchemaLimits.CustomModelIdMinimum + 1,
                FileName = "custom-two.onnx",
                Model = UpscaleModel.Unknown,
            }
        );
        await _context.SaveChangesAsync(ct);

        // Defined known enum stores its numeric value; null and Unknown both store DB NULL.
        Assert.Equal((int?)known, await ReadModelRawAsync((int)known, ct));
        Assert.Null(await ReadModelRawAsync(UpscalerMarkerSchemaLimits.CustomModelIdMinimum, ct));
        Assert.Null(
            await ReadModelRawAsync(UpscalerMarkerSchemaLimits.CustomModelIdMinimum + 1, ct)
        );

        await using ApplicationDbContext verifier = _testDb.CreateContext();
        UpscaleModelFile knownRow = await verifier.UpscaleModelFiles.SingleAsync(
            f => f.Id == (int)known,
            ct
        );
        UpscaleModelFile unknownRow = await verifier.UpscaleModelFiles.SingleAsync(
            f => f.Id == UpscalerMarkerSchemaLimits.CustomModelIdMinimum + 1,
            ct
        );
        Assert.Equal(known, knownRow.Model);
        Assert.Null(unknownRow.Model);

        // A second row claiming the same shipped Model is rejected by the filtered unique index.
        _context.UpscaleModelFiles.Add(
            new UpscaleModelFile
            {
                Id = UpscalerMarkerSchemaLimits.CustomModelIdMinimum + 2,
                FileName = "duplicate-model.onnx",
                Model = known,
            }
        );
        await Assert.ThrowsAsync<DbUpdateException>(() => _context.SaveChangesAsync(ct));
    }

    [Fact]
    public async Task Migrate_BackfillsKnownModelIdentityRenumbersCustomRowAndKeepsPageReferences()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext context = await database.CreateContextAsync(
            ensureSchema: false,
            ct
        );

        string previousMigration = IsPostgres()
            ? "20261226160809_AddPageUpscaleIdentityAndEncodingFields"
            : "20261226160804_AddPageUpscaleIdentityAndEncodingFields";
        await context.GetService<IMigrator>().MigrateAsync(previousMigration, ct);

        var library = new Library
        {
            Name = $"Migration Identity Library {Guid.NewGuid():N}",
            NotUpscaledLibraryPath = "/regular",
        };
        var manga = new Manga { PrimaryTitle = "Migration Identity Manga", Library = library };
        var chapter = new Chapter
        {
            FileName = "chapter1.cbz",
            RelativePath = "Migration Identity Manga/chapter1.cbz",
            Manga = manga,
        };
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(ct);

        const string canonical = "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx";
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "UpscaleModelFiles" ("Id", "FileName")
            VALUES ({3}, {"custom.onnx"}), ({9}, {canonical})
            """,
            ct
        );
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ChapterPageUpscales" ("ChapterId", "PageIndex", "ModelFileId")
            VALUES ({chapter.Id}, {0}, {3}), ({chapter.Id}, {1}, {9})
            """,
            ct
        );

        await context.Database.MigrateAsync(ct);
        context.ChangeTracker.Clear();

        List<UpscaleModelFile> files = await context
            .UpscaleModelFiles.AsNoTracking()
            .OrderBy(f => f.Id)
            .ToListAsync(ct);
        Assert.Equal(2, files.Count);

        UpscaleModelFile knownRow = files.Single(f => f.FileName == canonical);
        Assert.Equal((int)UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, knownRow.Id);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, knownRow.Model);

        UpscaleModelFile customRow = files.Single(f => f.FileName == "custom.onnx");
        Assert.True(customRow.Id >= UpscalerMarkerSchemaLimits.CustomModelIdMinimum);
        Assert.Null(customRow.Model);

        List<ChapterPageUpscale> pages = await context
            .ChapterPageUpscales.AsNoTracking()
            .Include(p => p.ChapterPage)
            .Where(p => p.ChapterPage.ChapterId == chapter.Id)
            .OrderBy(p => p.ChapterPage.PageIndex)
            .ToListAsync(ct);
        Assert.Equal(2, pages.Count);
        Assert.Equal((int?)customRow.Id, pages[0].ModelFileId);
        Assert.Equal((int?)knownRow.Id, pages[1].ModelFileId);

        // The identity sequence moved into the reserved custom range, so a later
        // store-generated row cannot collide with the deterministic known id.
        context.UpscaleModelFiles.Add(
            new UpscaleModelFile { FileName = "added-after-migration.onnx" }
        );
        await context.SaveChangesAsync(ct);
        UpscaleModelFile added = await context
            .UpscaleModelFiles.AsNoTracking()
            .SingleAsync(f => f.FileName == "added-after-migration.onnx", ct);
        Assert.True(added.Id >= UpscalerMarkerSchemaLimits.CustomModelIdMinimum);
    }

    private async Task<int?> ReadModelRawAsync(int id, CancellationToken ct)
    {
        object? value = await ExecuteScalarAsync(
            "SELECT \"Model\" FROM \"UpscaleModelFiles\" WHERE \"Id\" = @id",
            ct,
            ("@id", id)
        );
        return value is null or DBNull ? null : Convert.ToInt32(value);
    }

    private static ChapterPageUpscale NewDefinedPage(int chapterId, int pageIndex) =>
        new()
        {
            ChapterPage = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
            {
                ChapterId = chapterId,
                PageIndex = pageIndex,
            },
            Model = UpscaleModel.MangaJaNai2x1200pV1Esrgan70k,
            ExecutionSide = UpscaleExecutionSide.Server,
            ScaleFactor = ScaleFactor.TwoX,
        };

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

    private async Task<(int? Model, int? ExecutionSide, int? ScaleFactor)> ReadEnumRawAsync(
        int chapterId,
        int pageIndex,
        CancellationToken ct
    )
    {
        // The reader owns the command; disposing the reader disposes the command.
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT u.\"Model\", u.\"ExecutionSide\", u.\"ScaleFactor\" FROM \"ChapterPageUpscales\" u "
                + "INNER JOIN \"ChapterPages\" cp ON cp.\"Id\" = u.\"ChapterPageId\" "
                + "WHERE cp.\"ChapterId\" = @chapterId AND cp.\"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapterId),
            ("@pageIndex", pageIndex)
        );
        Assert.True(await reader.ReadAsync(ct), "The seeded page row was not found.");
        return (
            reader.IsDBNull(0) ? null : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2)
        );
    }

    private async Task<(int? Format, int? Quality)> ReadEncodingRawAsync(
        int chapterId,
        int pageIndex,
        CancellationToken ct
    )
    {
        // The reader owns the command; disposing the reader disposes the command.
        await using DbDataReader reader = await ExecuteReaderAsync(
            "SELECT u.\"CompressionFormat\", u.\"Quality\" FROM \"ChapterPageUpscales\" u "
                + "INNER JOIN \"ChapterPages\" cp ON cp.\"Id\" = u.\"ChapterPageId\" "
                + "WHERE cp.\"ChapterId\" = @chapterId AND cp.\"PageIndex\" = @pageIndex",
            ct,
            ("@chapterId", chapterId),
            ("@pageIndex", pageIndex)
        );
        Assert.True(await reader.ReadAsync(ct), "The seeded page row was not found.");
        return (
            reader.IsDBNull(0) ? null : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1)
        );
    }

    private async Task<int?> ReadSyncStatusRawAsync(int chapterId, CancellationToken ct)
    {
        object? result = await ExecuteScalarAsync(
            "SELECT \"Status\" FROM \"ChapterUpscaleSyncStates\" WHERE \"ChapterId\" = @chapterId",
            ct,
            ("@chapterId", chapterId)
        );
        return result is null or DBNull ? null : Convert.ToInt32(result);
    }

    private async Task<List<string>> GetColumnNamesAsync(string table, CancellationToken ct)
    {
        bool postgres = IsPostgres();
        string sql = postgres
            ? "SELECT column_name FROM information_schema.columns "
                + "WHERE table_schema = 'public' AND table_name = @table"
            : $"PRAGMA table_info(\"{table}\")";
        (string Name, object Value)[] parameters = postgres ? [("@table", table)] : [];
        await using DbCommand command = await CreateOpenCommandAsync(sql, ct, parameters);

        var names = new List<string>();
        // PRAGMA table_info reports cid, name, ...; information_schema reports column_name first.
        int nameIndex = postgres ? 0 : 1;
        await using DbDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(nameIndex));
        }
        return names;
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

    private async Task<object?> ExecuteScalarAsync(
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters
    )
    {
        await using DbCommand command = await CreateOpenCommandAsync(sql, ct, parameters);
        return await command.ExecuteScalarAsync(ct);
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

    private bool IsPostgres() =>
        _context.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
        == true;
}
