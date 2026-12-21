using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterManagement;

/// <summary>
///     Pins the held-batch overload of <see cref="LibraryGraphMutationVersioning" />: it must not
///     acquire the non-reentrant library gate again (which would deadlock) and must not publish a
///     mutation version on behalf of the caller, who owns the batch/session lifecycle.
/// </summary>
public class LibraryGraphMutationVersioningHeldBatchTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _tempRoot;
    private readonly string _root;
    private readonly string _otherRoot;

    public LibraryGraphMutationVersioningHeldBatchTests()
    {
        _database = TestDatabaseFactory.Create();
        _tempRoot = Directory.CreateTempSubdirectory("held-graph-versioning-").FullName;
        _root = Path.Combine(_tempRoot, "library");
        _otherRoot = Path.Combine(_tempRoot, "other-library");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_otherRoot);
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
    public async Task HeldBatch_SaveGraphChanges_DoesNotDeadlockOrPublishVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        manga.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                Manga = manga,
                MangaId = manga.Id,
            }
        );
        long versionBefore = MutationGateTestSupport.Version(_root);

        await using (
            LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [library.NotUpscaledLibraryPath],
                ct
            )
        )
        {
            await LibraryGraphMutationVersioning
                .SaveGraphChangesAsync(
                    db,
                    [library.NotUpscaledLibraryPath],
                    held,
                    token => db.SaveChangesAsync(token),
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.Equal(versionBefore, MutationGateTestSupport.Version(_root));
            Assert.False(held.MutationVersionPublished);
            Assert.False(held.MutationStarted);
        }

        Assert.Equal(versionBefore, MutationGateTestSupport.Version(_root));
        await using ApplicationDbContext verify = await _database.CreateContextAsync(ct);
        Assert.Equal(1, await verify.Chapters.AsNoTracking().CountAsync(ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HeldBatch_MarkedSession_PublishesOneVersionOnlyOnDispose()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        manga.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                Manga = manga,
                MangaId = manga.Id,
            }
        );
        long versionBefore = MutationGateTestSupport.Version(_root);
        int expectedIncrement = LibraryArchiveMutationGate
            .GetGateKeysForRoots([library.NotUpscaledLibraryPath])
            .Count;

        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [library.NotUpscaledLibraryPath],
            ct
        );
        held.MarkMutationStarting();
        await LibraryGraphMutationVersioning
            .SaveGraphChangesAsync(
                db,
                [library.NotUpscaledLibraryPath],
                held,
                token => db.SaveChangesAsync(token),
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(versionBefore, MutationGateTestSupport.Version(_root));
        Assert.False(held.MutationVersionPublished);

        held.Dispose();

        Assert.True(held.MutationVersionPublished);
        Assert.Equal(versionBefore + expectedIncrement, MutationGateTestSupport.Version(_root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HeldBatch_NotCoveringRequiredRoots_ThrowsBeforeSaving()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using ApplicationDbContext db = await _database.CreateContextAsync(ct);
        (Library library, Manga manga) = await SeedAsync(db, ct);
        manga.Chapters.Add(
            new Chapter
            {
                FileName = "Chapter 1.cbz",
                RelativePath = Path.Combine("Series", "Chapter 1.cbz"),
                Manga = manga,
                MangaId = manga.Id,
            }
        );
        bool saveCalled = false;
        using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [_otherRoot],
            ct
        );

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                LibraryGraphMutationVersioning.SaveGraphChangesAsync(
                    db,
                    [library.NotUpscaledLibraryPath],
                    held,
                    _ =>
                    {
                        saveCalled = true;
                        return Task.CompletedTask;
                    },
                    ct
                )
        );

        Assert.False(saveCalled);
        Assert.Contains("does not cover", exception.Message, StringComparison.Ordinal);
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
}
