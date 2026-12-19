using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class OriginalArchiveIndexTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task LoadForLibraryAsync_IncludesRowPathAndCanonicalPathsForPrimaryAndAlternativeTitles()
    {
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        string root = Directory.CreateTempSubdirectory("original-index-load-").FullName;
        try
        {
            var library = new Library { Name = "IndexLib", NotUpscaledLibraryPath = root };
            var manga = new Manga
            {
                PrimaryTitle = "Series",
                Library = library,
                OtherTitles =
                [
                    new MangaAlternativeTitle { Title = "Alternate Title" },
                    new MangaAlternativeTitle { Title = "Alt/Path" },
                ],
            };
            var chapter = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Old Place", "Ch1.cbz"),
                Manga = manga,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            OriginalArchiveIndex index = await OriginalArchiveIndex.LoadForLibraryAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );

            Assert.True(index.IsComplete, index.FailureReason);
            Assert.False(index.IsStale);
            var expectedPaths = new[]
            {
                Path.Combine(root, "Old Place", "Ch1.cbz"),
                Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch1.cbz")),
                Path.Combine(root, ChapterArchivePath.Relative("Alternate Title", "Ch1.cbz")),
                Path.Combine(root, ChapterArchivePath.Relative("Alt/Path", "Ch1.cbz")),
            };
            foreach (string expected in expectedPaths)
            {
                Assert.Contains(index.Entries, entry =>
                    entry.ChapterId == chapter.Id
                    && string.Equals(entry.Path, expected, StringComparison.Ordinal)
                );
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LoadForLibraryAsync_WhenRootBlank_MarksIndexIncompleteAndRefusesEvaluation()
    {
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        var library = new Library { Name = "NoRoot", NotUpscaledLibraryPath = "  " };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        OriginalArchiveIndex index = await OriginalArchiveIndex.LoadForLibraryAsync(
            db,
            library,
            TestContext.Current.CancellationToken
        );

        Assert.False(index.IsComplete);
        Assert.NotNull(index.FailureReason);
        ArchiveDecision decision = index.Evaluate(
            Path.Combine(Path.GetTempPath(), "anything.cbz"),
            0,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("incomplete", decision.Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FromSingleChapter_IncludesRowAndCanonicalPathsAndIsCompleteWhenRowResolvable()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-single-" + Guid.NewGuid().ToString("N")
        );
        var library = new Library { Name = "Single", NotUpscaledLibraryPath = root };
        var manga = new Manga
        {
            PrimaryTitle = "Series",
            Library = library,
            OtherTitles = [new MangaAlternativeTitle { Title = "Alias" }],
        };
        var chapter = new Chapter
        {
            Id = 7,
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Old", "Ch1.cbz"),
            Manga = manga,
        };

        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);

        Assert.True(index.IsComplete, index.FailureReason);
        Assert.Contains(index.Entries, e =>
            e.ChapterId == 7
            && string.Equals(e.Path, Path.Combine(root, "Old", "Ch1.cbz"), StringComparison.Ordinal)
        );
        Assert.Contains(index.Entries, e =>
            e.ChapterId == 7
            && string.Equals(
                e.Path,
                Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch1.cbz")),
                StringComparison.Ordinal
            )
        );
        Assert.Contains(index.Entries, e =>
            e.ChapterId == 7
            && string.Equals(
                e.Path,
                Path.Combine(root, ChapterArchivePath.Relative("Alias", "Ch1.cbz")),
                StringComparison.Ordinal
            )
        );

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromSingleChapter(chapter, " ");
        Assert.False(incomplete.IsComplete);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_OwnOriginalAllowedOnlyForMatchingOwnEntryAndDistinctFromOtherChapters()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-own-" + Guid.NewGuid().ToString("N")
        );
        string ownOriginal = Path.Combine(root, "Series", "Ch1.cbz");
        string otherOriginal = Path.Combine(root, "Series", "Ch2.cbz");
        string upscaled = Path.Combine(root, "upscaled", "Series", "Ch1.cbz");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, ownOriginal),
            new OriginalArchiveEntry(2, otherOriginal),
        ]);

        ArchiveDecision ownAllowed = index.Evaluate(
            ownOriginal,
            1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, ownAllowed.Action);

        ArchiveDecision ownNotMatch = index.Evaluate(
            upscaled,
            1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, ownNotMatch.Action);

        ArchiveDecision otherChapterOwn = index.Evaluate(
            otherOriginal,
            1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, otherChapterOwn.Action);
        Assert.Contains("chapter 2", otherChapterOwn.Reason);

        ArchiveDecision nonOriginalUpscaled = index.Evaluate(
            upscaled,
            1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, nonOriginalUpscaled.Action);

        ArchiveDecision upscaledAliasesOwn = index.Evaluate(
            ownOriginal,
            1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, upscaledAliasesOwn.Action);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_ConflictMultimapTwoChaptersSamePath_RefusesOwnOriginalAndAuxiliaryOperations()
    {
        string shared = Path.Combine(
            Path.GetTempPath(),
            "original-index-conflict-" + Guid.NewGuid().ToString("N"),
            "Series",
            "Ch1.cbz"
        );
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, shared),
            new OriginalArchiveEntry(2, shared),
        ]);

        Assert.Equal(2, index.Entries.Count);
        ArchiveDecision own = index.Evaluate(shared, 1, true, NullLogger.Instance);
        ArchiveDecision other = index.Evaluate(shared, 1, false, NullLogger.Instance);

        Assert.Equal(ArchiveMutationDecision.Refuse, own.Action);
        Assert.Contains("chapter 2", own.Reason);
        Assert.Equal(ArchiveMutationDecision.Refuse, other.Action);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_StaleOrIncompleteIndex_Refuses()
    {
        string path = Path.Combine(Path.GetTempPath(), "original-index-stale", "chapter.cbz");
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, path),
        ]);
        stale.Invalidate();
        Assert.True(stale.IsStale);
        ArchiveDecision staleDecision = stale.Evaluate(path, 1, true, NullLogger.Instance);
        Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
        Assert.Contains("stale", staleDecision.Reason);

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, path)],
            isComplete: false,
            failureReason: "database unavailable"
        );
        Assert.False(incomplete.IsComplete);
        ArchiveDecision incompleteDecision = incomplete.Evaluate(
            path,
            1,
            true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, incompleteDecision.Action);
        Assert.Contains("incomplete", incompleteDecision.Reason);
        Assert.Contains("database unavailable", incompleteDecision.Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_SymlinkAliasOfOtherChapterOriginal_IsRefused()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-alias-").FullName;
        try
        {
            string otherOriginal = Path.Combine(temp, "real", "Ch2.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(otherOriginal)!);
            File.WriteAllBytes(otherOriginal, "original-bytes"u8.ToArray());
            string alias = Path.Combine(temp, "alias-ch2.cbz");
            try
            {
                File.CreateSymbolicLink(alias, otherOriginal);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                Assert.Skip("Symbolic links are not supported in this environment.");
            }

            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([
                new OriginalArchiveEntry(2, otherOriginal),
            ]);

            ArchiveDecision decision = index.Evaluate(
                alias,
                1,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
            Assert.Contains("same as", decision.Reason);

            ArchiveDecision ownDecision = index.Evaluate(
                alias,
                1,
                operationTargetsOwnOriginal: true,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, ownDecision.Action);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateOwnedMoveTarget_AllowsOwnEntryAndNewPathAndRefusesOtherChapterSourceStaleIncomplete()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-owned-target-" + Guid.NewGuid().ToString("N")
        );
        string oldOriginal = Path.Combine(root, "Old", "Ch1.cbz");
        string ownCanonical = Path.Combine(root, "Alt", "Ch1.cbz");
        string newCanonical = Path.Combine(root, "New", "Ch1.cbz");
        string otherChapter = Path.Combine(root, "Other", "Ch2.cbz");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, oldOriginal),
            new OriginalArchiveEntry(1, ownCanonical),
            new OriginalArchiveEntry(2, otherChapter),
        ]);

        ArchiveDecision ownTarget = index.EvaluateOwnedMoveTarget(
            ownCanonical,
            1,
            NullLogger.Instance,
            oldOriginal
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, ownTarget.Action);

        ArchiveDecision newTarget = index.EvaluateOwnedMoveTarget(
            newCanonical,
            1,
            NullLogger.Instance,
            oldOriginal
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, newTarget.Action);

        ArchiveDecision otherConflict = index.EvaluateOwnedMoveTarget(
            otherChapter,
            1,
            NullLogger.Instance,
            oldOriginal
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, otherConflict.Action);
        Assert.Contains("chapter 2", otherConflict.Reason);

        ArchiveDecision sameAsSource = index.EvaluateOwnedMoveTarget(
            oldOriginal,
            1,
            NullLogger.Instance,
            oldOriginal
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, sameAsSource.Action);
        Assert.Contains("move source", sameAsSource.Reason);

        OriginalArchiveIndex sharedConflict = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, ownCanonical),
            new OriginalArchiveEntry(2, ownCanonical),
        ]);
        ArchiveDecision sharedDecision = sharedConflict.EvaluateOwnedMoveTarget(
            ownCanonical,
            1,
            NullLogger.Instance,
            oldOriginal
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, sharedDecision.Action);
        Assert.Contains("chapter 2", sharedDecision.Reason);

        OriginalArchiveIndex stale = OriginalArchiveIndex.FromEntries([
            new OriginalArchiveEntry(1, ownCanonical),
        ]);
        stale.Invalidate();
        ArchiveDecision staleDecision = stale.EvaluateOwnedMoveTarget(
            ownCanonical,
            1,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
        Assert.Contains("stale", staleDecision.Reason);

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, ownCanonical)],
            isComplete: false,
            failureReason: "database unavailable"
        );
        ArchiveDecision incompleteDecision = incomplete.EvaluateOwnedMoveTarget(
            ownCanonical,
            1,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, incompleteDecision.Action);
        Assert.Contains("incomplete", incompleteDecision.Reason);
        Assert.Contains("database unavailable", incompleteDecision.Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateOwnedMoveTarget_AmbiguousOwnEntry_IsRefused()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-owned-ambiguous-").FullName;
        try
        {
            string ownEntry = Path.Combine(temp, "Chapter.cbz");
            string candidate = Path.Combine(temp, "chapter.cbz");
            Assert.Equal(
                PathIdentity.PossibleAlias,
                ArchiveFileSafety.ClassifyPathIdentity(candidate, ownEntry)
            );
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([
                new OriginalArchiveEntry(1, ownEntry),
            ]);

            ArchiveDecision decision = index.EvaluateOwnedMoveTarget(
                candidate,
                1,
                NullLogger.Instance
            );

            Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
            Assert.Contains("owner chapter 1", decision.Reason);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_CaseVariantEntriesOnCaseSensitiveFileSystem_AreDistinct()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-case-").FullName;
        try
        {
            string lower = Path.Combine(temp, "chapter.cbz");
            string upper = Path.Combine(temp, "Chapter.cbz");
            byte[] lowerBytes = "lower"u8.ToArray();
            File.WriteAllBytes(lower, lowerBytes);
            try
            {
                File.WriteAllBytes(upper, "upper"u8.ToArray());
            }
            catch (IOException)
            {
                Assert.Skip("This file system does not support case-variant sibling files.");
            }

            if (File.ReadAllBytes(upper).AsSpan().SequenceEqual(lowerBytes))
            {
                Assert.Skip("This file system is case-insensitive.");
            }

            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([
                new OriginalArchiveEntry(1, lower),
            ]);
            Assert.Equal(
                PathIdentity.Different,
                ArchiveFileSafety.ClassifyPathIdentity(lower, upper)
            );

            ArchiveDecision auxiliary = index.Evaluate(
                upper,
                1,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, auxiliary.Action);

            ArchiveDecision ownOriginal = index.Evaluate(
                upper,
                1,
                operationTargetsOwnOriginal: true,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, ownOriginal.Action);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }
}
