using System.Data.Common;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     Pins the version-publication contract of the database-only graph save helper: publish once
///     per committed graph change, never for a no-op save, and never when the save fails.
/// </summary>
public class LibraryGraphMutationVersioningTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempRoot;
    private readonly string _root;

    public LibraryGraphMutationVersioningTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("graph-versioning-").FullName;
        _root = Path.Combine(_tempRoot, "library");
        Directory.CreateDirectory(_root);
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
    public async Task SaveGraphChanges_WithNoGraphChanges_DoesNotBumpVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        long versionBefore = MutationGateTestSupport.Version(_root);

        await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
            db,
            [library.NotUpscaledLibraryPath],
            token => db.SaveChangesAsync(token),
            ct
        );

        Assert.Equal(versionBefore, MutationGateTestSupport.Version(_root));
        Assert.NotNull(manga);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SaveGraphChanges_AfterCommittedChapterRowChange_BumpsVersionOncePerGateKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        string relative = Path.Combine("Series", "New Chapter.cbz");
        manga.Chapters.Add(
            new Chapter
            {
                FileName = "New Chapter.cbz",
                RelativePath = relative,
                Manga = manga,
                MangaId = manga.Id,
            }
        );
        long versionBefore = MutationGateTestSupport.Version(_root);
        int expectedIncrement = LibraryArchiveMutationGate
            .GetGateKeysForRoots([library.NotUpscaledLibraryPath])
            .Count;

        await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
            db,
            [library.NotUpscaledLibraryPath],
            token => db.SaveChangesAsync(token),
            ct
        );

        Assert.Equal(versionBefore + expectedIncrement, MutationGateTestSupport.Version(_root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify.Chapters.AsNoTracking().SingleAsync(ct);
        Assert.Equal(relative, stored.RelativePath);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SaveGraphChanges_WithUpscaledFlagChange_BumpsVersionAndPersistsFlag()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = false,
        };
        manga.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);
        long versionBefore = MutationGateTestSupport.Version(_root);
        int expectedIncrement = LibraryArchiveMutationGate
            .GetGateKeysForRoots([library.NotUpscaledLibraryPath])
            .Count;

        chapter.IsUpscaled = true;
        await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
            db,
            LibraryGraphMutationVersioning.ConfiguredRoots(library),
            token => db.SaveChangesAsync(token),
            ct
        );

        Assert.Equal(versionBefore + expectedIncrement, MutationGateTestSupport.Version(_root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify.Chapters.AsNoTracking().SingleAsync(ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SaveGraphChanges_GuardedSaveCallbackWithProfileOnlyChange_HoldsGateAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var gateObservation = new GateObservationInterceptor(_root);
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            gateObservation
        );
        await db.Database.EnsureCreatedAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        var oldProfile = new UpscalerProfile
        {
            Name = "Old Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 80,
        };
        var newProfile = new UpscalerProfile
        {
            Name = "New Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 90,
        };
        db.UpscalerProfiles.AddRange(oldProfile, newProfile);
        await db.SaveChangesAsync(ct);
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            MangaId = manga.Id,
            UpscalerProfileId = oldProfile.Id,
        };
        manga.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);

        long versionBefore = MutationGateTestSupport.Version(_root);
        int expectedIncrement = LibraryArchiveMutationGate
            .GetGateKeysForRoots([library.NotUpscaledLibraryPath])
            .Count;
        gateObservation.Enabled = true;

        // Profile-only modification: HasGraphChanges must still make the legacy guarded callback
        // path acquire the library gate before validation and save.
        chapter.UpscalerProfileId = newProfile.Id;
        await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
            db,
            LibraryGraphMutationVersioning.ConfiguredRoots(library),
            token => ChapterRowWriteGuard.GuardedSaveChangesAsync(db, token),
            ct
        );

        Assert.True(
            gateObservation.GateReferencesDuringValidationSelect >= 1,
            $"validation SELECT observed {gateObservation.GateReferencesDuringValidationSelect} gate references"
        );
        Assert.True(
            gateObservation.GateReferencesDuringUpdate >= 1,
            $"profile UPDATE observed {gateObservation.GateReferencesDuringUpdate} gate references"
        );
        Assert.Equal(versionBefore + expectedIncrement, MutationGateTestSupport.Version(_root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify.Chapters.AsNoTracking().SingleAsync(ct);
        Assert.Equal(newProfile.Id, stored.UpscalerProfileId);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SaveGraphChanges_WithUpscaledFlagAlreadySet_DoesNotBumpVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        var chapter = new Chapter
        {
            FileName = "Chapter 1.cbz",
            RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
            Manga = manga,
            MangaId = manga.Id,
            IsUpscaled = true,
        };
        manga.Chapters.Add(chapter);
        await db.SaveChangesAsync(ct);
        long versionBefore = MutationGateTestSupport.Version(_root);

        chapter.IsUpscaled = true;
        await LibraryGraphMutationVersioning.SaveGraphChangesAsync(
            db,
            LibraryGraphMutationVersioning.ConfiguredRoots(library),
            token => db.SaveChangesAsync(token),
            ct
        );

        Assert.Equal(versionBefore, MutationGateTestSupport.Version(_root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Chapter stored = await verify.Chapters.AsNoTracking().SingleAsync(ct);
        Assert.True(stored.IsUpscaled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SaveGraphChanges_WhenSaveFails_DoesNotBumpVersionOrCommitRows()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var interceptor = new ThrowingInsertInterceptor { Enabled = false };
        await using ApplicationDbContext db = MutationGateTestSupport.CreateContextWithInterceptor(
            _database,
            interceptor
        );
        await db.Database.EnsureCreatedAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        manga.Chapters.Add(
            new Chapter
            {
                FileName = "Failing Chapter.cbz",
                RelativePath = Path.Combine("Series", "Failing Chapter.cbz"),
                Manga = manga,
                MangaId = manga.Id,
            }
        );
        long versionBefore = MutationGateTestSupport.Version(_root);
        interceptor.Enabled = true;

        await Assert.ThrowsAnyAsync<Exception>(() =>
            LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                db,
                [library.NotUpscaledLibraryPath],
                token => db.SaveChangesAsync(token),
                ct
            )
        );

        Assert.Equal(versionBefore, MutationGateTestSupport.Version(_root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(library.NotUpscaledLibraryPath));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(0, await verify.Chapters.AsNoTracking().CountAsync(ct));
    }

    private async Task<(Library Library, Manga Manga)> SeedAsync(
        ApplicationDbContext db,
        CancellationToken cancellationToken
    )
    {
        var library = new Library { Name = "Library", NotUpscaledLibraryPath = _root };
        var manga = new Manga { PrimaryTitle = "Series", Library = library };
        db.Libraries.Add(library);
        db.MangaSeries.Add(manga);
        await db.SaveChangesAsync(cancellationToken);
        return (library, manga);
    }

    private sealed class GateObservationInterceptor(string root) : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public int GateReferencesDuringValidationSelect { get; private set; }

        public int GateReferencesDuringUpdate { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Record(command, isUpdate: false);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Record(command, isUpdate: false);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            Record(command, isUpdate: true);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Record(command, isUpdate: true);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command, bool isUpdate)
        {
            if (!Enabled)
            {
                return;
            }

            string text = command.CommandText;
            if (!text.Contains("Chapters", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            int references = LibraryArchiveMutationGate.ReferencesFor(root);
            string trimmed = text.TrimStart();
            if (isUpdate || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                GateReferencesDuringUpdate = Math.Max(GateReferencesDuringUpdate, references);
            }
            else if (trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                GateReferencesDuringValidationSelect = Math.Max(
                    GateReferencesDuringValidationSelect,
                    references
                );
            }
        }
    }

    private sealed class ThrowingInsertInterceptor : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfEnabled(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result
        )
        {
            ThrowIfEnabled(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            ThrowIfEnabled(command);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            ThrowIfEnabled(command);
            return result;
        }

        private void ThrowIfEnabled(DbCommand command)
        {
            if (
                Enabled
                && command.CommandText.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
            )
            {
                throw new InvalidOperationException("injected chapter insert failure");
            }
        }
    }
}
