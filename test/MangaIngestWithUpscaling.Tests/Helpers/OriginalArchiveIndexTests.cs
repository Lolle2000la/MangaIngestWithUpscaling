using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

public class OriginalArchiveIndexTests
{
    private static readonly string VersionedTestRoot = Path.Combine(
        Path.GetTempPath(),
        "miwu-original-index-tests"
    );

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
    [Trait("Category", "Integration")]
    public async Task LoadForLibraryWithOffCircuitBuildAsync_MatchesLoadForLibraryAsyncEntriesCountersAndVersionCoverage()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        string root = Directory.CreateTempSubdirectory("original-index-off-circuit-").FullName;
        try
        {
            var library = new Library { Name = "OffCircuitLib", NotUpscaledLibraryPath = root };
            var manga = new Manga
            {
                PrimaryTitle = "Series",
                Library = library,
                OtherTitles = [new MangaAlternativeTitle { Title = "Alternate Title" }],
            };
            var chapter1 = new Chapter
            {
                FileName = "Ch1.cbz",
                RelativePath = Path.Combine("Old Place", "Ch1.cbz"),
                Manga = manga,
            };
            var chapter2 = new Chapter
            {
                FileName = "Ch2.cbz",
                RelativePath = Path.Combine("Old Place", "Ch2.cbz"),
                Manga = manga,
            };
            manga.Chapters.Add(chapter1);
            manga.Chapters.Add(chapter2);
            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);

            OriginalArchiveIndex direct = await OriginalArchiveIndex.LoadForLibraryAsync(
                db,
                library,
                ct
            );
            OriginalArchiveIndex offCircuit =
                await OriginalArchiveIndex.LoadForLibraryWithOffCircuitBuildAsync(db, library, ct);

            Assert.True(offCircuit.IsComplete, offCircuit.FailureReason);
            Assert.False(offCircuit.IsStale);
            Assert.Equal(direct.IsComplete, offCircuit.IsComplete);
            Assert.Equal(direct.ResolvedEntryPathCallCount, offCircuit.ResolvedEntryPathCallCount);
            Assert.Equal(
                direct.IndexedEntryOperationsCount,
                offCircuit.IndexedEntryOperationsCount
            );
            Assert.Equal(
                direct
                    .Entries.Select(entry => (entry.ChapterId, entry.Path))
                    .OrderBy(item => item.ChapterId)
                    .ThenBy(item => item.Path),
                offCircuit
                    .Entries.Select(entry => (entry.ChapterId, entry.Path))
                    .OrderBy(item => item.ChapterId)
                    .ThenBy(item => item.Path)
            );
            Assert.Equal(
                direct.LibraryMutationVersions.Count,
                offCircuit.LibraryMutationVersions.Count
            );
            Assert.True(
                LibraryArchiveMutationGate.MutationVersionsCoverRoots(
                    offCircuit.LibraryMutationVersions,
                    [root]
                )
            );
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LoadForLibraryWithOffCircuitBuildAsync_WhenRootBlank_MarksIndexIncompleteAndRefusesEvaluation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        var library = new Library { Name = "NoRootOffCircuit", NotUpscaledLibraryPath = "  " };
        db.Libraries.Add(library);
        await db.SaveChangesAsync(ct);

        OriginalArchiveIndex index =
            await OriginalArchiveIndex.LoadForLibraryWithOffCircuitBuildAsync(db, library, ct);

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
    [Trait("Category", "Integration")]
    public async Task LoadForLibraryWithOffCircuitBuildAsync_WhenCancelled_RethrowsOperationCanceled()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(ct);
        string root = Directory.CreateTempSubdirectory("original-index-cancel-").FullName;
        try
        {
            var library = new Library { Name = "CancelLib", NotUpscaledLibraryPath = root };
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OriginalArchiveIndex.LoadForLibraryWithOffCircuitBuildAsync(db, library, cts.Token)
            );
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
    public void EvaluateAndOwnedMoveTarget_ConcurrentInvalidationBeforeProceed_RefusesStaleWithExactWarning()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-stale-proceed-" + Guid.NewGuid().ToString("N")
        );
        string ownOriginal = Path.Combine(root, "Series", "Ch1.cbz");
        string otherOriginal = Path.Combine(root, "Series", "Ch2.cbz");
        string newCandidate = Path.Combine(root, "Series", "New.cbz");

        var cases = new List<(
            string Name,
            string CandidatePath,
            Func<OriginalArchiveIndex> CreateIndex,
            Func<OriginalArchiveIndex, ILogger, ArchiveDecision> Invoke
        )>
        {
            (
                "Evaluate own original",
                ownOriginal,
                () =>
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(1, ownOriginal)],
                        libraryRoots: [VersionedTestRoot]
                    ),
                (index, logger) =>
                    index.Evaluate(ownOriginal, 1, operationTargetsOwnOriginal: true, logger)
            ),
            (
                "Evaluate distinct candidate",
                newCandidate,
                () =>
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(2, otherOriginal)],
                        libraryRoots: [VersionedTestRoot]
                    ),
                (index, logger) =>
                    index.Evaluate(newCandidate, 1, operationTargetsOwnOriginal: false, logger)
            ),
            (
                "EvaluateOwnedMoveTarget own entry",
                ownOriginal,
                () =>
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(1, ownOriginal)],
                        libraryRoots: [VersionedTestRoot]
                    ),
                (index, logger) => index.EvaluateOwnedMoveTarget(ownOriginal, 1, logger)
            ),
            (
                "EvaluateOwnedMoveTarget new path",
                newCandidate,
                () =>
                    OriginalArchiveIndex.FromEntries(
                        [new OriginalArchiveEntry(2, otherOriginal)],
                        libraryRoots: [VersionedTestRoot]
                    ),
                (index, logger) => index.EvaluateOwnedMoveTarget(newCandidate, 1, logger)
            ),
        };

        foreach (var scenario in cases)
        {
            OriginalArchiveIndex index = scenario.CreateIndex();
            var logger = new RecordingLogger();
            int hookCalls = 0;
            index.BeforeProceedCheck = current =>
            {
                hookCalls++;
                current.Invalidate();
            };

            ArchiveDecision refused = scenario.Invoke(index, logger);

            Assert.Equal(1, hookCalls);
            Assert.Equal(ArchiveMutationDecision.Refuse, refused.Action);
            Assert.Equal(
                "the original archive index is stale because the library changed after it was loaded",
                refused.Reason
            );
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(scenario.CandidatePath, StringComparison.Ordinal)
                && entry.Message.Contains(
                    "the original archive index is stale because the library changed after it was loaded",
                    StringComparison.Ordinal
                )
                && entry.Message.Contains(
                    "Reload the index before mutating",
                    StringComparison.Ordinal
                )
            );

            OriginalArchiveIndex normalIndex = scenario.CreateIndex();
            int normalHookCalls = 0;
            normalIndex.BeforeProceedCheck = _ => normalHookCalls++;
            ArchiveDecision allowed = scenario.Invoke(normalIndex, NullLogger.Instance);
            Assert.Equal(1, normalHookCalls);
            Assert.Equal(ArchiveMutationDecision.Proceed, allowed.Action);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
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
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, ownOriginal), new OriginalArchiveEntry(2, otherOriginal)],
            libraryRoots: [VersionedTestRoot]
        );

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
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, shared), new OriginalArchiveEntry(2, shared)],
            libraryRoots: [VersionedTestRoot]
        );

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
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, path)],
            libraryRoots: [VersionedTestRoot]
        );
        stale.Invalidate();
        Assert.True(stale.IsStale);
        ArchiveDecision staleDecision = stale.Evaluate(path, 1, true, NullLogger.Instance);
        Assert.Equal(ArchiveMutationDecision.Refuse, staleDecision.Action);
        Assert.Contains("stale", staleDecision.Reason);

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, path)],
            isComplete: false,
            failureReason: "database unavailable",
            libraryRoots: [VersionedTestRoot]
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

            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(2, otherOriginal)],
                libraryRoots: [VersionedTestRoot]
            );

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
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [
                new OriginalArchiveEntry(1, oldOriginal),
                new OriginalArchiveEntry(1, ownCanonical),
                new OriginalArchiveEntry(2, otherChapter),
            ],
            libraryRoots: [VersionedTestRoot]
        );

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

        OriginalArchiveIndex sharedConflict = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, ownCanonical), new OriginalArchiveEntry(2, ownCanonical)],
            libraryRoots: [VersionedTestRoot]
        );
        ArchiveDecision sharedDecision = sharedConflict.EvaluateOwnedMoveTarget(
            ownCanonical,
            1,
            NullLogger.Instance,
            oldOriginal
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, sharedDecision.Action);
        Assert.Contains("chapter 2", sharedDecision.Reason);

        OriginalArchiveIndex stale = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, ownCanonical)],
            libraryRoots: [VersionedTestRoot]
        );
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
            failureReason: "database unavailable",
            libraryRoots: [VersionedTestRoot]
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
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(1, ownEntry)],
                libraryRoots: [VersionedTestRoot]
            );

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

            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(1, lower)],
                libraryRoots: [VersionedTestRoot]
            );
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

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_LargeIndex_DistinctCandidate_ProceedsWithoutFullEntryClassification()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-large-distinct-" + Guid.NewGuid().ToString("N")
        );
        var entries = new List<OriginalArchiveEntry>(5000);
        for (int i = 0; i < 5000; i++)
        {
            entries.Add(
                new OriginalArchiveEntry(
                    (i / 4) + 1,
                    Path.Combine(root, $"Series{i % 50}", $"Ch{i}.cbz")
                )
            );
        }

        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [VersionedTestRoot]
        );
        Assert.True(index.IsComplete, index.FailureReason);
        Assert.Equal(5000, index.Entries.Count);

        ArchiveDecision decision = index.Evaluate(
            Path.Combine(root, "NewSeries", "NewChapter.cbz"),
            1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );

        Assert.Equal(ArchiveMutationDecision.Proceed, decision.Action);
        Assert.Contains("5000", decision.Reason);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_LargeIndex_OwnOriginalProceedsAndOtherChapterConflictRefuses()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-large-own-" + Guid.NewGuid().ToString("N")
        );
        var entries = new List<OriginalArchiveEntry>(5000);
        for (int i = 0; i < 5000; i++)
        {
            entries.Add(
                new OriginalArchiveEntry(
                    (i / 4) + 1,
                    Path.Combine(root, $"Series{i % 50}", $"Ch{i}.cbz")
                )
            );
        }

        OriginalArchiveEntry ownEntry = entries.First(entry => entry.ChapterId == 1);
        OriginalArchiveEntry otherEntry = entries.First(entry => entry.ChapterId == 2);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [VersionedTestRoot]
        );
        Assert.True(index.IsComplete, index.FailureReason);

        ArchiveDecision own = index.Evaluate(
            ownEntry.Path,
            1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Proceed, own.Action);
        Assert.Contains("owned by chapter 1", own.Reason);

        ArchiveDecision conflict = index.Evaluate(
            otherEntry.Path,
            1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, conflict.Action);
        Assert.Contains("chapter 2", conflict.Reason);

        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_LargeIndex_SymlinkAliasOfIndexedOriginalRefuses()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-large-alias-").FullName;
        try
        {
            string original = Path.Combine(temp, "real", "Ch42.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            File.WriteAllBytes(original, "original-bytes"u8.ToArray());
            string alias = Path.Combine(temp, "alias-ch42.cbz");
            try
            {
                File.CreateSymbolicLink(alias, original);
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

            var entries = new List<OriginalArchiveEntry>(5001);
            for (int i = 0; i < 5000; i++)
            {
                entries.Add(
                    new OriginalArchiveEntry(
                        (i / 4) + 1,
                        Path.Combine(temp, $"Series{i % 50}", $"Ch{i}.cbz")
                    )
                );
            }

            entries.Insert(2500, new OriginalArchiveEntry(42, original));
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                entries,
                libraryRoots: [VersionedTestRoot]
            );
            Assert.True(index.IsComplete, index.FailureReason);

            ArchiveDecision decision = index.Evaluate(
                alias,
                1,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );

            Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
            Assert.Contains("same as", decision.Reason);
            Assert.Contains("chapter 42", decision.Reason);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_LargeIndex_CaseOnlyCollision_UsesFullClassificationAndRefuses()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-large-case-").FullName;
        try
        {
            string entryPath = Path.Combine(temp, "chapter.cbz");
            string candidatePath = Path.Combine(temp, "Chapter.cbz");
            PathIdentity expectedIdentity = ArchiveFileSafety.ClassifyPathIdentity(
                candidatePath,
                entryPath
            );
            Assert.Equal(PathIdentity.PossibleAlias, expectedIdentity);

            var entries = new List<OriginalArchiveEntry>(5001);
            for (int i = 0; i < 5000; i++)
            {
                entries.Add(
                    new OriginalArchiveEntry(
                        (i / 4) + 1,
                        Path.Combine(temp, $"Series{i % 50}", $"Ch{i}.cbz")
                    )
                );
            }

            entries.Insert(2500, new OriginalArchiveEntry(2, entryPath));
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                entries,
                libraryRoots: [VersionedTestRoot]
            );
            Assert.True(index.IsComplete, index.FailureReason);

            ArchiveDecision decision = index.Evaluate(
                candidatePath,
                1,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );

            Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
            Assert.Contains("may be an alias of", decision.Reason);
            Assert.Contains("chapter 2", decision.Reason);
            Assert.Equal(1, index.ClassifyPathIdentityCallCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Evaluate_LargeIndex_ConflictingDuplicateEntriesAcrossChapters_Refuse()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-large-duplicate-" + Guid.NewGuid().ToString("N")
        );
        var entries = new List<OriginalArchiveEntry>(5002);
        for (int i = 0; i < 5000; i++)
        {
            entries.Add(
                new OriginalArchiveEntry(
                    (i / 4) + 1,
                    Path.Combine(root, $"Series{i % 50}", $"Ch{i}.cbz")
                )
            );
        }

        string sharedPath = Path.Combine(root, "Duplicate", "Shared.cbz");
        entries.Insert(1200, new OriginalArchiveEntry(7, sharedPath));
        entries.Insert(4301, new OriginalArchiveEntry(8, sharedPath));
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [VersionedTestRoot]
        );
        Assert.True(index.IsComplete, index.FailureReason);

        ArchiveDecision own = index.Evaluate(
            sharedPath,
            7,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, own.Action);
        Assert.Contains("chapter 8", own.Reason);

        ArchiveDecision auxiliary = index.Evaluate(
            sharedPath,
            1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, auxiliary.Action);
        Assert.Contains("chapter 7", auxiliary.Reason);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindSameOrAliasPath_ExclusionKeepsOtherChapterDuplicateAndReturnsEarliestMatch()
    {
        string shared = Path.Combine(
            Path.GetTempPath(),
            "original-index-alias-exclude-" + Guid.NewGuid().ToString("N"),
            "Ch1.cbz"
        );
        var first = new OriginalArchiveEntry(1, shared);
        var second = new OriginalArchiveEntry(2, shared);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [first, second],
            libraryRoots: [VersionedTestRoot]
        );

        OriginalAliasResult excludedFirst = index.FindSameOrAliasPath(shared, excludedChapterId: 1);
        Assert.Equal(OriginalAliasStatus.Match, excludedFirst.Status);
        Assert.Equal(second, excludedFirst.MatchedEntry);

        OriginalAliasResult excludedSecond = index.FindSameOrAliasPath(
            shared,
            excludedChapterId: 2
        );
        Assert.Equal(OriginalAliasStatus.Match, excludedSecond.Status);
        Assert.Equal(first, excludedSecond.MatchedEntry);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindSameOrAliasPath_OnlyExcludedChapterEntry_ReturnsNoMatch()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "original-index-alias-only-excluded-" + Guid.NewGuid().ToString("N"),
            "Ch1.cbz"
        );
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(7, path)],
            libraryRoots: [VersionedTestRoot]
        );

        OriginalAliasResult result = index.FindSameOrAliasPath(path, excludedChapterId: 7);
        Assert.Equal(OriginalAliasStatus.NoMatch, result.Status);
        Assert.Null(result.MatchedEntry);
        Assert.Null(result.UnverifiableReason);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindSameOrAliasPath_EmptyWhitespaceAndWhitespaceEntrySemantics()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-alias-whitespace-" + Guid.NewGuid().ToString("N")
        );
        string normalPath = Path.Combine(root, "Series", "Ch1.cbz");
        var normalEntry = new OriginalArchiveEntry(1, normalPath);
        OriginalArchiveIndex normalIndex = OriginalArchiveIndex.FromEntries(
            [normalEntry],
            libraryRoots: [VersionedTestRoot]
        );

        Assert.Equal(
            OriginalAliasStatus.NoMatch,
            normalIndex.FindSameOrAliasPath(null, excludedChapterId: null).Status
        );
        Assert.Equal(
            OriginalAliasStatus.NoMatch,
            normalIndex.FindSameOrAliasPath(string.Empty, excludedChapterId: null).Status
        );

        OriginalAliasResult whitespaceCandidate = normalIndex.FindSameOrAliasPath(
            "   ",
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, whitespaceCandidate.Status);
        Assert.Equal(normalEntry, whitespaceCandidate.MatchedEntry);

        var whitespaceEntry = new OriginalArchiveEntry(2, "   ");
        OriginalArchiveIndex whitespaceEntryIndex = OriginalArchiveIndex.FromEntries(
            [whitespaceEntry],
            libraryRoots: [VersionedTestRoot]
        );
        OriginalAliasResult whitespaceEntryMatch = whitespaceEntryIndex.FindSameOrAliasPath(
            normalPath,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, whitespaceEntryMatch.Status);
        Assert.Equal(whitespaceEntry, whitespaceEntryMatch.MatchedEntry);

        var emptyEntry = new OriginalArchiveEntry(3, string.Empty);
        var laterEntry = new OriginalArchiveEntry(4, normalPath);
        OriginalArchiveIndex mixedIndex = OriginalArchiveIndex.FromEntries(
            [emptyEntry, laterEntry],
            libraryRoots: [VersionedTestRoot]
        );
        OriginalAliasResult mixedMatch = mixedIndex.FindSameOrAliasPath(
            normalPath,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, mixedMatch.Status);
        Assert.Equal(laterEntry, mixedMatch.MatchedEntry);
        Assert.Equal(0, mixedIndex.ClassifyPathIdentityCallCount);

        OriginalArchiveIndex onlyEmptyIndex = OriginalArchiveIndex.FromEntries(
            [emptyEntry],
            libraryRoots: [VersionedTestRoot]
        );
        OriginalAliasResult onlyEmpty = onlyEmptyIndex.FindSameOrAliasPath(
            normalPath,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.NoMatch, onlyEmpty.Status);
        Assert.Null(onlyEmpty.MatchedEntry);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindSameOrAliasPath_SymlinkAliasOfIndexedOriginal_Matches()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-alias-link-").FullName;
        try
        {
            string original = Path.Combine(temp, "real", "Ch12.cbz");
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            File.WriteAllBytes(original, "original-bytes"u8.ToArray());
            string alias = Path.Combine(temp, "alias-ch12.cbz");
            try
            {
                File.CreateSymbolicLink(alias, original);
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

            var entry = new OriginalArchiveEntry(12, original);
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [entry],
                libraryRoots: [VersionedTestRoot]
            );

            OriginalAliasResult result = index.FindSameOrAliasPath(alias, excludedChapterId: null);
            Assert.Equal(OriginalAliasStatus.Match, result.Status);
            Assert.Equal(entry, result.MatchedEntry);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);

            OriginalAliasResult excluded = index.FindSameOrAliasPath(alias, excludedChapterId: 12);
            Assert.Equal(OriginalAliasStatus.NoMatch, excluded.Status);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindSameOrAliasPath_CaseOnlyCollision_MatchesAndUsesFullClassification()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-alias-case-").FullName;
        try
        {
            string entryPath = Path.Combine(temp, "chapter.cbz");
            string candidatePath = Path.Combine(temp, "Chapter.cbz");
            Assert.Equal(
                PathIdentity.PossibleAlias,
                ArchiveFileSafety.ClassifyPathIdentity(entryPath, candidatePath)
            );
            var entry = new OriginalArchiveEntry(5, entryPath);
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [entry],
                libraryRoots: [VersionedTestRoot]
            );

            OriginalAliasResult result = index.FindSameOrAliasPath(
                candidatePath,
                excludedChapterId: null
            );

            Assert.Equal(OriginalAliasStatus.Match, result.Status);
            Assert.Equal(entry, result.MatchedEntry);
            Assert.Equal(1, index.ClassifyPathIdentityCallCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindSameOrAliasPath_StaleOrIncompleteIndex_ReturnsUnverifiable()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "original-index-alias-unverifiable-" + Guid.NewGuid().ToString("N"),
            "Ch1.cbz"
        );
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, path)],
            libraryRoots: [VersionedTestRoot]
        );
        stale.Invalidate();

        OriginalAliasResult staleResult = stale.FindSameOrAliasPath(path, excludedChapterId: null);
        Assert.Equal(OriginalAliasStatus.Unverifiable, staleResult.Status);
        Assert.Null(staleResult.MatchedEntry);
        Assert.Equal(
            "the original archive index is stale because the library changed after it was loaded",
            staleResult.UnverifiableReason
        );

        OriginalAliasResult staleEmpty = stale.FindSameOrAliasPath(
            string.Empty,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Unverifiable, staleEmpty.Status);

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, path)],
            isComplete: false,
            failureReason: "database unavailable",
            libraryRoots: [VersionedTestRoot]
        );
        OriginalAliasResult incompleteResult = incomplete.FindSameOrAliasPath(
            path,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Unverifiable, incompleteResult.Status);
        Assert.Null(incompleteResult.MatchedEntry);
        Assert.Equal(
            "the original archive index is incomplete (database unavailable)",
            incompleteResult.UnverifiableReason
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FindSameOrAliasPath_LargeIndex_DistinctUsesNoClassifierAndCaseBucketIsBounded()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-alias-large-" + Guid.NewGuid().ToString("N")
        );
        var entries = new List<OriginalArchiveEntry>(5000);
        for (int i = 0; i < 5000; i++)
        {
            entries.Add(
                new OriginalArchiveEntry(
                    (i / 4) + 1,
                    Path.Combine(root, $"Series{i % 50}", $"Ch{i}.cbz")
                )
            );
        }

        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [VersionedTestRoot]
        );
        Assert.True(index.IsComplete, index.FailureReason);

        OriginalAliasResult distinct = index.FindSameOrAliasPath(
            Path.Combine(root, "Unknown", "Distinct.cbz"),
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.NoMatch, distinct.Status);
        Assert.Null(distinct.MatchedEntry);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);

        string caseCandidate = Path.Combine(root, "Series0", "ch0.cbz");
        OriginalAliasResult caseMatch = index.FindSameOrAliasPath(
            caseCandidate,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, caseMatch.Status);
        Assert.Equal(entries[0], caseMatch.MatchedEntry);
        Assert.Equal(1, index.ClassifyPathIdentityCallCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryBuildChapterEntryPaths_OrdersRowThenTitlesAndRequiresMetadata()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-build-paths-" + Guid.NewGuid().ToString("N")
        );
        var library = new Library { Name = "BuildPaths", NotUpscaledLibraryPath = root };
        var manga = new Manga
        {
            Id = 4,
            PrimaryTitle = "Series",
            Library = library,
            OtherTitles =
            [
                new MangaAlternativeTitle { Title = "Alt/Title" },
                new MangaAlternativeTitle { Title = "Alias" },
            ],
        };
        var chapter = new Chapter
        {
            Id = 9,
            MangaId = 4,
            FileName = "Ch1.cbz",
            RelativePath = Path.Combine("Old", "Ch1.cbz"),
            Manga = manga,
        };

        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);
        string[] expected =
        [
            Path.Combine(root, "Old", "Ch1.cbz"),
            Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch1.cbz")),
            Path.Combine(root, ChapterArchivePath.Relative("Alt/Title", "Ch1.cbz")),
            Path.Combine(root, ChapterArchivePath.Relative("Alias", "Ch1.cbz")),
        ];
        Assert.Equal(expected, index.Entries.Select(entry => entry.Path).ToArray());

        Assert.True(
            index.TryBuildChapterEntryPaths(
                4,
                Path.Combine("Old", "Ch1.cbz"),
                "Ch1.cbz",
                out IReadOnlyList<string> built
            )
        );
        Assert.Equal(expected, built);

        Assert.True(
            index.TryBuildChapterEntryPaths(4, string.Empty, "Ch1.cbz", out var canonicalOnly)
        );
        Assert.Equal(expected.Skip(1), canonicalOnly);

        Assert.True(
            index.TryBuildChapterEntryPaths(
                4,
                Path.Combine("Old", "Ch1.cbz"),
                string.Empty,
                out var rowOnly
            )
        );
        Assert.Equal([expected[0]], rowOnly);

        Assert.False(
            index.TryBuildChapterEntryPaths(
                99,
                Path.Combine("Old", "Ch1.cbz"),
                "Ch1.cbz",
                out IReadOnlyList<string> unknownManga
            )
        );
        Assert.Empty(unknownManga);

        OriginalArchiveIndex fromEntries = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(9, expected[0])],
            libraryRoots: [VersionedTestRoot]
        );
        Assert.False(
            fromEntries.TryBuildChapterEntryPaths(
                4,
                Path.Combine("Old", "Ch1.cbz"),
                "Ch1.cbz",
                out IReadOnlyList<string> _builtFromEntries
            )
        );
        Assert.Empty(_builtFromEntries);

        OriginalArchiveIndex incompleteIndex = OriginalArchiveIndex.FromEntries(
            OriginalArchiveIndex.FromSingleChapter(chapter).Entries,
            isComplete: false,
            failureReason: "database unavailable",
            libraryRoots: [VersionedTestRoot]
        );
        Assert.False(
            incompleteIndex.TryBuildChapterEntryPaths(
                4,
                Path.Combine("Old", "Ch1.cbz"),
                "Ch1.cbz",
                out IReadOnlyList<string> _builtIncomplete
            )
        );
        Assert.Empty(_builtIncomplete);

        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter);
        stale.Invalidate();
        Assert.False(
            stale.TryBuildChapterEntryPaths(
                4,
                Path.Combine("Old", "Ch1.cbz"),
                "Ch1.cbz",
                out IReadOnlyList<string> _builtStale
            )
        );
        Assert.Empty(_builtStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryReplaceChapterEntries_InvalidStaleIncompleteOrMissingMetadata_ReturnsNull()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-delta-invalid-" + Guid.NewGuid().ToString("N")
        );
        var library = new Library { Name = "DeltaInvalid", NotUpscaledLibraryPath = root };
        var manga = new Manga
        {
            Id = 21,
            PrimaryTitle = "Series",
            Library = library,
        };
        var chapter = new Chapter
        {
            Id = 5,
            MangaId = 21,
            FileName = "Ch.cbz",
            RelativePath = Path.Combine("Old", "Ch.cbz"),
            Manga = manga,
        };
        OriginalArchiveIndex valid = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(valid.IsComplete, valid.FailureReason);
        int initialCount = valid.Entries.Count;

        Assert.Null(valid.TryReplaceChapterEntries(5, [string.Empty]));
        Assert.Null(valid.TryReplaceChapterEntries(5, ["   "]));
        Assert.Null(
            valid.TryReplaceChapterEntries(5, [Path.Combine(root, "Old", "Ch.cbz"), string.Empty])
        );
        Assert.Equal(initialCount, valid.Entries.Count);
        Assert.False(valid.IsStale);

        OriginalArchiveIndex missingMetadata = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(5, Path.Combine(root, "Old", "Ch.cbz"))],
            libraryRoots: [VersionedTestRoot]
        );
        Assert.Null(
            missingMetadata.TryReplaceChapterEntries(5, [Path.Combine(root, "New", "Ch.cbz")])
        );

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(5, Path.Combine(root, "Old", "Ch.cbz"))],
            isComplete: false,
            failureReason: "database unavailable",
            libraryRoots: [VersionedTestRoot]
        );
        Assert.Null(incomplete.TryReplaceChapterEntries(5, [Path.Combine(root, "New", "Ch.cbz")]));

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(
            OriginalArchiveIndex.FromSingleChapter(chapter),
            OriginalArchiveIndex.FromSingleChapter(chapter)
        );
        Assert.Null(combined.TryReplaceChapterEntries(5, [Path.Combine(root, "New", "Ch.cbz")]));

        valid.Invalidate();
        Assert.Null(valid.TryReplaceChapterEntries(5, [Path.Combine(root, "New", "Ch.cbz")]));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryReplaceChapterEntries_LargeLibraryIndex_ReusesUnchangedEntriesAndUpdatesOwnership()
    {
        await using TestDatabase database = TestDatabaseFactory.Create();
        await using ApplicationDbContext db = await database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        string root = Directory.CreateTempSubdirectory("original-index-delta-large-").FullName;
        try
        {
            var library = new Library { Name = "DeltaLib", NotUpscaledLibraryPath = root };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapters = new List<Chapter>(2500);
            for (int i = 0; i < 2500; i++)
            {
                string fileName = i is 0 or 1 ? "Conflict.cbz" : $"Ch{i}.cbz";
                var chapter = new Chapter
                {
                    FileName = fileName,
                    RelativePath = Path.Combine("Old", $"Ch{i}.cbz"),
                    Manga = manga,
                };
                chapters.Add(chapter);
                manga.Chapters.Add(chapter);
            }

            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            OriginalArchiveIndex original = await OriginalArchiveIndex.LoadForLibraryAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            Assert.True(original.IsComplete, original.FailureReason);
            Assert.Equal(5000, original.Entries.Count);
            Assert.Equal(5000, original.ResolvedEntryPathCallCount);
            Assert.Equal(5000, original.IndexedEntryOperationsCount);

            Chapter targetChapter = chapters[1234];
            int targetChapterId = targetChapter.Id;
            Assert.NotEqual(0, targetChapterId);
            string oldRowPath = Path.Combine(root, "Old", "Ch1234.cbz");
            string targetCanonicalPath = Path.Combine(
                root,
                ChapterArchivePath.Relative("Series", "Ch1234.cbz")
            );
            string conflictCanonicalPath = Path.Combine(
                root,
                ChapterArchivePath.Relative("Series", "Conflict.cbz")
            );
            string otherChapterRowPath = Path.Combine(root, "Old", "Ch100.cbz");

            Assert.Equal(2, original.Entries.Count(entry => entry.Path == conflictCanonicalPath));
            Assert.Contains(original.Entries, entry =>
                entry.ChapterId == targetChapterId && entry.Path == oldRowPath
            );
            Assert.Contains(original.Entries, entry =>
                entry.ChapterId == targetChapterId && entry.Path == targetCanonicalPath
            );
            Assert.True(
                original.TryBuildChapterEntryPaths(
                    manga.Id,
                    targetChapter.RelativePath,
                    targetChapter.FileName,
                    out IReadOnlyList<string> builtTargetPaths
                )
            );
            Assert.Equal([oldRowPath, targetCanonicalPath], builtTargetPaths);

            string newRowPath = Path.Combine(root, "Moved", "Ch1234.cbz");
            string[] newPaths = [newRowPath, targetCanonicalPath];
            OriginalArchiveIndex? updated = original.TryReplaceChapterEntries(
                targetChapterId,
                newPaths
            );

            Assert.NotNull(updated);
            Assert.True(updated!.IsComplete, updated.FailureReason);
            Assert.False(updated.IsStale);
            Assert.Equal(5000, updated.Entries.Count);
            // Only the changed row path is resolved; the unchanged canonical path reuses the
            // snapshot's already-resolved entry.
            Assert.Equal(1, updated.ResolvedEntryPathCallCount);
            Assert.True(updated.ResolvedEntryPathCallCount < original.Entries.Count);
            Assert.InRange(updated.IndexedEntryOperationsCount, 1, 16);
            Assert.Equal(4, updated.IndexedEntryOperationsCount);

            var expectedUpdated = original
                .Entries.Where(entry => entry.ChapterId != targetChapterId)
                .ToList();
            int firstRemovedIndex = original
                .Entries.ToList()
                .FindIndex(entry => entry.ChapterId == targetChapterId);
            expectedUpdated.InsertRange(
                firstRemovedIndex,
                [
                    new OriginalArchiveEntry(targetChapterId, newRowPath),
                    new OriginalArchiveEntry(targetChapterId, targetCanonicalPath),
                ]
            );
            Assert.Equal(expectedUpdated, updated.Entries);
            Assert.Equal(2, updated.Entries.Count(entry => entry.Path == conflictCanonicalPath));
            Assert.Contains(updated.Entries, entry =>
                entry.Path == otherChapterRowPath && entry.ChapterId != targetChapterId
            );

            Assert.Equal(
                OriginalAliasStatus.NoMatch,
                updated.FindSameOrAliasPath(oldRowPath, excludedChapterId: null).Status
            );
            OriginalAliasResult newRowMatch = updated.FindSameOrAliasPath(
                newRowPath,
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, newRowMatch.Status);
            Assert.Equal(targetChapterId, newRowMatch.MatchedEntry!.ChapterId);
            OriginalAliasResult canonicalMatch = updated.FindSameOrAliasPath(
                targetCanonicalPath,
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, canonicalMatch.Status);
            Assert.Equal(targetChapterId, canonicalMatch.MatchedEntry!.ChapterId);

            Assert.Equal(5000, original.ResolvedEntryPathCallCount);
            Assert.Equal(
                OriginalAliasStatus.Match,
                original.FindSameOrAliasPath(oldRowPath, excludedChapterId: null).Status
            );

            OriginalArchiveIndex? removed = updated.TryReplaceChapterEntries(
                targetChapterId,
                Array.Empty<string>()
            );
            Assert.NotNull(removed);
            var expectedRemoved = original
                .Entries.Where(entry => entry.ChapterId != targetChapterId)
                .ToList();
            Assert.Equal(expectedRemoved, removed!.Entries);
            Assert.Equal(0, removed.ResolvedEntryPathCallCount);
            Assert.InRange(removed.IndexedEntryOperationsCount, 1, 16);
            Assert.Equal(2, removed.IndexedEntryOperationsCount);
            Assert.DoesNotContain(removed.Entries, entry => entry.ChapterId == targetChapterId);
            Assert.Equal(
                OriginalAliasStatus.NoMatch,
                removed.FindSameOrAliasPath(targetCanonicalPath, excludedChapterId: null).Status
            );
            OriginalAliasResult conflictMatch = removed.FindSameOrAliasPath(
                conflictCanonicalPath,
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, conflictMatch.Status);
            Assert.Equal(conflictCanonicalPath, conflictMatch.MatchedEntry!.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FallbackEntry_LargeIndex_EvaluateRefusesFailClosedAndFindMatchesWithoutClassification()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-fallback-large-" + Guid.NewGuid().ToString("N")
        );
        var entries = new List<OriginalArchiveEntry>(5001);
        for (int i = 0; i < 5000; i++)
        {
            entries.Add(
                new OriginalArchiveEntry(
                    (i / 4) + 1,
                    Path.Combine(root, $"Series{i % 50}", $"Ch{i}.cbz")
                )
            );
        }

        var fallbackEntry = new OriginalArchiveEntry(777, "   ");
        entries.Insert(2500, fallbackEntry);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [VersionedTestRoot]
        );
        Assert.True(index.IsComplete, index.FailureReason);
        Assert.Equal(5001, index.Entries.Count);
        Assert.Equal(5001, index.ResolvedEntryPathCallCount);
        Assert.Equal(5001, index.IndexedEntryOperationsCount);

        string candidate = Path.Combine(root, "New", "Distinct.cbz");
        long examinedBeforeEvaluate = index.EvaluationEntriesExaminedCount;
        ArchiveDecision nonOwn = index.Evaluate(
            candidate,
            1,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, nonOwn.Action);
        Assert.Contains("could not be verified distinct from", nonOwn.Reason);
        Assert.Contains("chapter 777", nonOwn.Reason);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        Assert.InRange(index.EvaluationEntriesExaminedCount - examinedBeforeEvaluate, 1, 2);

        long examinedBeforeOwn = index.EvaluationEntriesExaminedCount;
        ArchiveDecision own = index.Evaluate(
            candidate,
            1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, own.Action);
        Assert.Contains("chapter 777", own.Reason);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        Assert.InRange(index.EvaluationEntriesExaminedCount - examinedBeforeOwn, 1, 2);

        long examinedBeforeFind = index.EvaluationEntriesExaminedCount;
        OriginalAliasResult alias = index.FindSameOrAliasPath(candidate, excludedChapterId: null);
        Assert.Equal(OriginalAliasStatus.Match, alias.Status);
        Assert.Equal(fallbackEntry, alias.MatchedEntry);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        Assert.InRange(index.EvaluationEntriesExaminedCount - examinedBeforeFind, 1, 2);

        long examinedBeforeExcluded = index.EvaluationEntriesExaminedCount;
        OriginalAliasResult excluded = index.FindSameOrAliasPath(candidate, excludedChapterId: 777);
        Assert.Equal(OriginalAliasStatus.NoMatch, excluded.Status);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        Assert.InRange(index.EvaluationEntriesExaminedCount - examinedBeforeExcluded, 1, 2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FallbackEntries_ManyWhitespaceEntries_EvaluateAndFindUseEarliestEntryWithoutClassification()
    {
        var entries = Enumerable
            .Range(1, 5000)
            .Select(chapterId => new OriginalArchiveEntry(chapterId, "   "))
            .ToList();
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            entries,
            libraryRoots: [VersionedTestRoot]
        );
        Assert.True(index.IsComplete, index.FailureReason);
        Assert.Equal(5000, index.IndexedEntryOperationsCount);

        string candidate = Path.Combine(
            Path.GetTempPath(),
            "original-index-fallback-many-" + Guid.NewGuid().ToString("N"),
            "Distinct.cbz"
        );
        long examinedBeforeEvaluate = index.EvaluationEntriesExaminedCount;
        ArchiveDecision decision = index.Evaluate(
            candidate,
            9999,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, decision.Action);
        Assert.Contains("chapter 1", decision.Reason);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        Assert.InRange(index.EvaluationEntriesExaminedCount - examinedBeforeEvaluate, 1, 2);

        long examinedBeforeFind = index.EvaluationEntriesExaminedCount;
        OriginalAliasResult alias = index.FindSameOrAliasPath(candidate, excludedChapterId: null);
        Assert.Equal(OriginalAliasStatus.Match, alias.Status);
        Assert.Equal(entries[0], alias.MatchedEntry);
        Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        Assert.InRange(index.EvaluationEntriesExaminedCount - examinedBeforeFind, 1, 2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FallbackEntry_BrokenSymlink_NormalizedOnlyIdentitySemantics()
    {
        string temp = Directory.CreateTempSubdirectory("original-index-fallback-link-").FullName;
        try
        {
            string brokenLink = Path.Combine(temp, "broken-link.cbz");
            string missingTarget = Path.Combine(temp, "missing-target.cbz");
            try
            {
                File.CreateSymbolicLink(brokenLink, missingTarget);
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

            var entry = new OriginalArchiveEntry(3, brokenLink);
            OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
                [entry],
                libraryRoots: [VersionedTestRoot]
            );
            Assert.True(index.IsComplete, index.FailureReason);
            Assert.Equal(1, index.ResolvedEntryPathCallCount);

            string distinctCandidate = Path.Combine(temp, "other.cbz");
            ArchiveDecision distinct = index.Evaluate(
                distinctCandidate,
                1,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, distinct.Action);
            Assert.Contains("could not be verified distinct from", distinct.Reason);
            Assert.Contains("chapter 3", distinct.Reason);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);

            OriginalAliasResult alias = index.FindSameOrAliasPath(
                distinctCandidate,
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, alias.Status);
            Assert.Equal(entry, alias.MatchedEntry);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);

            File.Delete(brokenLink);
            File.WriteAllBytes(brokenLink, "repaired"u8.ToArray());
            ArchiveDecision own = index.Evaluate(
                brokenLink,
                ownerChapterId: 3,
                operationTargetsOwnOriginal: true,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, own.Action);
            Assert.Contains("owned by chapter 3", own.Reason);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);

            ArchiveDecision sameOther = index.Evaluate(
                brokenLink,
                ownerChapterId: 1,
                operationTargetsOwnOriginal: true,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, sameOther.Action);
            Assert.Contains("is the same as", sameOther.Reason);
            Assert.Contains("chapter 3", sameOther.Reason);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryReplaceChapterEntries_PreservesUnrelatedFallbackEntryAndLookupsStayClassifiedZero()
    {
        string root = Directory.CreateTempSubdirectory("original-index-delta-fallback-").FullName;
        try
        {
            string brokenSeriesDirectory = Path.Combine(root, "BrokenSeries");
            try
            {
                File.CreateSymbolicLink(
                    brokenSeriesDirectory,
                    Path.Combine(root, "missing-series-target")
                );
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

            await using TestDatabase database = TestDatabaseFactory.Create();
            await using ApplicationDbContext db = await database.CreateContextAsync(
                TestContext.Current.CancellationToken
            );
            var library = new Library { Name = "DeltaFallbackLib", NotUpscaledLibraryPath = root };
            var brokenManga = new Manga { PrimaryTitle = "BrokenSeries", Library = library };
            var brokenChapter = new Chapter
            {
                FileName = "ChB.cbz",
                RelativePath = Path.Combine("Old", "ChB.cbz"),
                Manga = brokenManga,
            };
            brokenManga.Chapters.Add(brokenChapter);
            var healthyManga = new Manga { PrimaryTitle = "Series", Library = library };
            var targetChapter = new Chapter
            {
                FileName = "ChA.cbz",
                RelativePath = Path.Combine("Old", "ChA.cbz"),
                Manga = healthyManga,
            };
            healthyManga.Chapters.Add(targetChapter);
            library.MangaSeries.Add(brokenManga);
            library.MangaSeries.Add(healthyManga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            OriginalArchiveIndex index = await OriginalArchiveIndex.LoadForLibraryAsync(
                db,
                library,
                TestContext.Current.CancellationToken
            );
            Assert.True(index.IsComplete, index.FailureReason);
            Assert.Equal(4, index.Entries.Count);
            Assert.Equal(4, index.ResolvedEntryPathCallCount);

            string brokenCanonicalPath = Path.Combine(
                root,
                ChapterArchivePath.Relative("BrokenSeries", "ChB.cbz")
            );
            string brokenRowPath = Path.Combine(root, "Old", "ChB.cbz");
            OriginalArchiveEntry fallbackEntry = Assert.Single(index.Entries, item =>
                item.ChapterId == brokenChapter.Id && item.Path == brokenCanonicalPath
            );
            Assert.Contains(index.Entries, item =>
                item.ChapterId == brokenChapter.Id && item.Path == brokenRowPath
            );

            string distinctCandidate = Path.Combine(root, "Unrelated", "Distinct.cbz");
            ArchiveDecision before = index.Evaluate(
                distinctCandidate,
                targetChapter.Id,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, before.Action);
            Assert.Contains("could not be verified distinct from", before.Reason);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);

            OriginalAliasResult beforeAlias = index.FindSameOrAliasPath(
                distinctCandidate,
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, beforeAlias.Status);
            Assert.Equal(fallbackEntry, beforeAlias.MatchedEntry);
            Assert.Equal(0, index.ClassifyPathIdentityCallCount);

            string oldTargetRowPath = Path.Combine(root, "Old", "ChA.cbz");
            string newTargetRowPath = Path.Combine(root, "Moved", "ChA.cbz");
            string targetCanonicalPath = Path.Combine(
                root,
                ChapterArchivePath.Relative("Series", "ChA.cbz")
            );
            OriginalArchiveIndex? updated = index.TryReplaceChapterEntries(
                targetChapter.Id,
                [newTargetRowPath, targetCanonicalPath]
            );
            Assert.NotNull(updated);
            Assert.True(updated!.IsComplete, updated.FailureReason);
            Assert.False(updated.IsStale);
            Assert.Equal(4, updated.Entries.Count);
            // The unchanged canonical path is reused; only the changed row path is resolved.
            Assert.Equal(1, updated.ResolvedEntryPathCallCount);
            Assert.InRange(updated.IndexedEntryOperationsCount, 1, 16);
            Assert.Contains(updated.Entries, item =>
                item.ChapterId == brokenChapter.Id && item.Path == brokenCanonicalPath
            );
            Assert.DoesNotContain(updated.Entries, item =>
                item.ChapterId == targetChapter.Id && item.Path == oldTargetRowPath
            );
            Assert.Contains(updated.Entries, item =>
                item.ChapterId == targetChapter.Id && item.Path == newTargetRowPath
            );

            ArchiveDecision after = updated.Evaluate(
                distinctCandidate,
                targetChapter.Id,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Refuse, after.Action);
            Assert.Contains("could not be verified distinct from", after.Reason);
            Assert.Equal(0, updated.ClassifyPathIdentityCallCount);

            OriginalAliasResult afterAlias = updated.FindSameOrAliasPath(
                distinctCandidate,
                excludedChapterId: null
            );
            Assert.Equal(OriginalAliasStatus.Match, afterAlias.Status);
            Assert.Equal(fallbackEntry, afterAlias.MatchedEntry);
            Assert.Equal(0, updated.ClassifyPathIdentityCallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryReplaceChapterEntries_ReusesUnchangedPathsAndCountsOnlyResolvedPaths()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-reuse-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);

        string oldRow = Path.Combine(root, "Old", "Ch.cbz");
        string canonical = Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch.cbz"));
        Assert.Equal(
            [new OriginalArchiveEntry(5, oldRow), new OriginalArchiveEntry(5, canonical)],
            index.Entries
        );
        Assert.Equal(2, index.ResolvedEntryPathCallCount);

        OriginalArchiveIndex? identical = index.TryReplaceChapterEntries(5, [oldRow, canonical]);
        Assert.NotNull(identical);
        Assert.Equal(0, identical!.ResolvedEntryPathCallCount);
        Assert.Equal(index.Entries, identical.Entries);
        Assert.False(index.IsStale);

        string newRow = Path.Combine(root, "Moved", "Ch.cbz");
        OriginalArchiveIndex? changed = index.TryReplaceChapterEntries(5, [newRow, canonical]);
        Assert.NotNull(changed);
        // One path changed and one stayed identical: only the changed path is resolved.
        Assert.Equal(1, changed!.ResolvedEntryPathCallCount);
        Assert.Equal(
            [new OriginalArchiveEntry(5, newRow), new OriginalArchiveEntry(5, canonical)],
            changed.Entries
        );
        Assert.Equal(2, index.ResolvedEntryPathCallCount);
        Assert.Contains(index.Entries, entry => entry.Path == oldRow);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryMoveChapterPath_ReplacesMatchingEntryKeepsOthersAndDedupes()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-move-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        chapter.Manga!.OtherTitles.Add(new MangaAlternativeTitle { Title = "Alias" });
        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);

        string oldRow = Path.Combine(root, "Old", "Ch.cbz");
        string seriesPath = Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch.cbz"));
        string aliasPath = Path.Combine(root, ChapterArchivePath.Relative("Alias", "Ch.cbz"));
        Assert.Equal(
            [
                new OriginalArchiveEntry(5, oldRow),
                new OriginalArchiveEntry(5, seriesPath),
                new OriginalArchiveEntry(5, aliasPath),
            ],
            index.Entries
        );

        string movedRow = Path.Combine(root, "Moved", "Ch.cbz");
        // A non-normalized spelling of the source still matches by normalized full path.
        string sourceSpelling = Path.Combine(root, "Old", ".", "Ch.cbz");
        OriginalArchiveIndex? moved = index.TryMoveChapterPath(5, sourceSpelling, movedRow);
        Assert.NotNull(moved);
        Assert.False(moved!.IsStale);
        Assert.Equal(1, moved.ResolvedEntryPathCallCount);
        Assert.Equal(
            [
                new OriginalArchiveEntry(5, movedRow),
                new OriginalArchiveEntry(5, seriesPath),
                new OriginalArchiveEntry(5, aliasPath),
            ],
            moved.Entries
        );
        Assert.Equal(3, index.Entries.Count);
        Assert.Contains(index.Entries, entry => entry.Path == oldRow);

        // Moving a canonical entry onto another existing chapter path collapses the duplicate and
        // reuses both remaining entries without resolving any path.
        OriginalArchiveIndex? collapsed = index.TryMoveChapterPath(5, seriesPath, aliasPath);
        Assert.NotNull(collapsed);
        Assert.Equal(0, collapsed!.ResolvedEntryPathCallCount);
        Assert.Equal(
            [new OriginalArchiveEntry(5, oldRow), new OriginalArchiveEntry(5, aliasPath)],
            collapsed.Entries
        );

        Assert.Null(index.TryMoveChapterPath(5, Path.Combine(root, "Missing.cbz"), movedRow));
        Assert.Null(index.TryMoveChapterPath(99, oldRow, movedRow));

        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter);
        stale.Invalidate();
        Assert.Null(stale.TryMoveChapterPath(5, oldRow, movedRow));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryRemoveChapterPath_RemovesOnlyMatchingEntryReusesOthersAndKeepsSnapshotImmutable()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-remove-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);

        string oldRow = Path.Combine(root, "Old", "Ch.cbz");
        string canonical = Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch.cbz"));
        Assert.Equal(2, index.Entries.Count);

        OriginalArchiveIndex? removedRow = index.TryRemoveChapterPath(
            5,
            Path.Combine(root, "Old", ".", "Ch.cbz")
        );
        Assert.NotNull(removedRow);
        Assert.Equal(0, removedRow!.ResolvedEntryPathCallCount);
        Assert.Equal([new OriginalArchiveEntry(5, canonical)], removedRow.Entries);
        Assert.Equal(2, index.Entries.Count);
        Assert.Contains(index.Entries, entry => entry.Path == oldRow);

        OriginalArchiveIndex? removedLast = removedRow.TryRemoveChapterPath(5, canonical);
        Assert.NotNull(removedLast);
        Assert.Equal(0, removedLast!.ResolvedEntryPathCallCount);
        Assert.Empty(removedLast.Entries);
        Assert.Single(removedRow.Entries);

        Assert.Null(index.TryRemoveChapterPath(5, Path.Combine(root, "Missing.cbz")));
        Assert.Null(index.TryRemoveChapterPath(99, oldRow));

        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter);
        stale.Invalidate();
        Assert.Null(stale.TryRemoveChapterPath(5, oldRow));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HasChapterPath_MatchesOwnChapterBucketWithNormalizedPathAndRefusesUnusableSnapshots()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-has-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);
        Assert.True(index.IsChapterPathLookupUsable);

        string oldRow = Path.Combine(root, "Old", "Ch.cbz");
        string canonical = Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch.cbz"));
        long operationsBefore = index.IndexedEntryOperationsCount;
        long resolvedBefore = index.ResolvedEntryPathCallCount;

        Assert.True(index.HasChapterPath(5, oldRow));
        Assert.True(index.HasChapterPath(5, Path.Combine(root, "Old", ".", "Ch.cbz")));
        Assert.True(index.HasChapterPath(5, canonical));
        Assert.False(index.HasChapterPath(5, Path.Combine(root, "Missing.cbz")));
        Assert.False(index.HasChapterPath(99, oldRow));
        // Matching is lexical normalized-path equality, so a case-only difference does not match.
        Assert.False(index.HasChapterPath(5, Path.Combine(root, "OLD", "Ch.cbz")));
        Assert.Equal(operationsBefore, index.IndexedEntryOperationsCount);
        Assert.Equal(resolvedBefore, index.ResolvedEntryPathCallCount);

        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter);
        stale.Invalidate();
        Assert.False(stale.HasChapterPath(5, oldRow));
        Assert.True(stale.IsStale);
        Assert.False(stale.IsChapterPathLookupUsable);

        OriginalArchiveIndex incomplete = OriginalArchiveIndex.FromSingleChapter(chapter, " ");
        Assert.False(incomplete.IsComplete);
        Assert.False(incomplete.HasChapterPath(5, oldRow));
        Assert.False(incomplete.IsChapterPathLookupUsable);

        OriginalArchiveIndex versionStale = OriginalArchiveIndex.FromSingleChapter(chapter);
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.False(versionStale.HasChapterPath(5, oldRow));
        Assert.True(versionStale.IsStale);
        Assert.False(versionStale.IsChapterPathLookupUsable);

        // An index built without library root/title metadata cannot answer mutation lookups,
        // mirroring TryRemoveChapterPath's precondition.
        OriginalArchiveIndex unbacked = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(5, oldRow)],
            libraryRoots: [VersionedTestRoot]
        );
        Assert.False(unbacked.IsChapterPathLookupUsable);
        Assert.False(unbacked.HasChapterPath(5, oldRow));
        Assert.Null(unbacked.TryRemoveChapterPath(5, oldRow));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryAddChapterPaths_AddsDedupedDeltaToExistingAndAppendsNewChapter()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-add-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);

        string oldRow = Path.Combine(root, "Old", "Ch.cbz");
        string canonical = Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch.cbz"));
        string extra = Path.Combine(root, "Extra", "Ch.cbz");

        OriginalArchiveIndex? extended = index.TryAddChapterPaths(
            5,
            [extra, Path.Combine(root, "Old", ".", "Ch.cbz"), extra]
        );
        Assert.NotNull(extended);
        Assert.Equal(1, extended!.ResolvedEntryPathCallCount);
        Assert.Equal(
            [
                new OriginalArchiveEntry(5, oldRow),
                new OriginalArchiveEntry(5, canonical),
                new OriginalArchiveEntry(5, extra),
            ],
            extended.Entries
        );
        Assert.Equal(2, index.Entries.Count);

        string addedA = Path.Combine(root, "New", "A.cbz");
        string addedB = Path.Combine(root, "New", "B.cbz");
        OriginalArchiveIndex? appended = index.TryAddChapterPaths(6, [addedA, addedB]);
        Assert.NotNull(appended);
        Assert.Equal(2, appended!.ResolvedEntryPathCallCount);
        Assert.Equal(
            [
                new OriginalArchiveEntry(5, oldRow),
                new OriginalArchiveEntry(5, canonical),
                new OriginalArchiveEntry(6, addedA),
                new OriginalArchiveEntry(6, addedB),
            ],
            appended.Entries
        );
        Assert.Equal(2, index.Entries.Count);

        Assert.Null(index.TryAddChapterPaths(6, null!));
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromSingleChapter(chapter);
        stale.Invalidate();
        Assert.Null(stale.TryAddChapterPaths(6, [addedA]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RepeatedEmptyChapterDeltas_MatchWholeSetRemovalFilterAcrossChapters()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-multi-remove-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        OriginalArchiveIndex index = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(index.IsComplete, index.FailureReason);

        string oldRow = Path.Combine(root, "Old", "Ch.cbz");
        string canonical = Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch.cbz"));
        string chapter6Path = Path.Combine(root, "Six", "Ch.cbz");
        string chapter7Path = Path.Combine(root, "Seven", "Ch.cbz");
        OriginalArchiveIndex? withSix = index.TryAddChapterPaths(6, [chapter6Path]);
        Assert.NotNull(withSix);
        OriginalArchiveIndex? withSeven = withSix!.TryAddChapterPaths(7, [chapter7Path]);
        Assert.NotNull(withSeven);
        Assert.Equal(
            [
                new OriginalArchiveEntry(5, oldRow),
                new OriginalArchiveEntry(5, canonical),
                new OriginalArchiveEntry(6, chapter6Path),
                new OriginalArchiveEntry(7, chapter7Path),
            ],
            withSeven!.Entries
        );

        // The recovery guard and the revert service drop whole chapters with a repeated
        // per-chapter empty replacement. It must match the legacy whole-set removal filter
        // entry-for-entry, including for an id the index does not know (a no-op in both
        // transforms), while keeping the stamp and avoiding every filesystem probe.
        int[] removedChapterIds = [5, 6, 99];
        OriginalArchiveIndex removedByFilter = withSeven.WithEntries(
            withSeven.Entries.Where(entry => !removedChapterIds.Contains(entry.ChapterId))
        );
        OriginalArchiveIndex? removedByDelta = withSeven;
        foreach (int removedChapterId in removedChapterIds)
        {
            removedByDelta = removedByDelta?.TryReplaceChapterEntries(removedChapterId, []);
            Assert.NotNull(removedByDelta);
        }

        Assert.Equal(removedByFilter.Entries, removedByDelta!.Entries);
        Assert.Equal([new OriginalArchiveEntry(7, chapter7Path)], removedByDelta.Entries);
        Assert.Equal(0, removedByDelta.ResolvedEntryPathCallCount);
        Assert.True(removedByFilter.ResolvedEntryPathCallCount > 0);
        Assert.Equal(withSeven.LibraryMutationVersions, removedByDelta.LibraryMutationVersions);
        Assert.True(removedByDelta.IsComplete, removedByDelta.FailureReason);
        Assert.False(removedByDelta.IsStale);

        // Evaluation parity: a dropped chapter's paths no longer match, the kept chapter's
        // path still matches its own entry, on both transforms.
        Assert.Equal(
            OriginalAliasStatus.NoMatch,
            removedByDelta.FindSameOrAliasPath(oldRow, excludedChapterId: null).Status
        );
        Assert.Equal(
            removedByFilter.FindSameOrAliasPath(chapter6Path, excludedChapterId: null).Status,
            removedByDelta.FindSameOrAliasPath(chapter6Path, excludedChapterId: null).Status
        );
        OriginalAliasResult keptMatch = removedByDelta.FindSameOrAliasPath(
            chapter7Path,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, keptMatch.Status);
        Assert.Equal(7, keptMatch.MatchedEntry!.ChapterId);

        // An unusable snapshot refuses the delta loop instead of silently rebuilding: the
        // production call sites turn that refusal into a fail-closed refuse/abort.
        OriginalArchiveIndex unusable = withSeven.WithEntries(withSeven.Entries);
        unusable.Invalidate();
        OriginalArchiveIndex? refusedDelta = unusable.TryReplaceChapterEntries(5, []);
        Assert.Null(refusedDelta);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PerChapterAddDeltas_MatchWholeSetConcatFoldForMovedEntries()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-move-fold-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        OriginalArchiveIndex reloaded = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(reloaded.IsComplete, reloaded.FailureReason);

        // The mover's rollback loader folds the chapter targets moved so far into the reloaded
        // target index. The moved entries belong to chapters absent from the reloaded index;
        // the per-chapter delta fold must match the legacy whole-set concat rebuild.
        OriginalArchiveEntry[] movedSoFar =
        [
            new OriginalArchiveEntry(42, Path.Combine(root, "Moved", "A.cbz")),
            new OriginalArchiveEntry(43, Path.Combine(root, "Moved", "B.cbz")),
        ];
        OriginalArchiveIndex foldedByRebuild = reloaded.WithEntries(
            reloaded.Entries.Concat(movedSoFar)
        );
        OriginalArchiveIndex? foldedByDelta = reloaded;
        foreach (OriginalArchiveEntry moved in movedSoFar)
        {
            foldedByDelta = foldedByDelta?.TryAddChapterPaths(moved.ChapterId, [moved.Path]);
            Assert.NotNull(foldedByDelta);
        }

        Assert.Equal(foldedByRebuild.Entries, foldedByDelta!.Entries);
        Assert.Equal(
            [
                new OriginalArchiveEntry(5, Path.Combine(root, "Old", "Ch.cbz")),
                new OriginalArchiveEntry(
                    5,
                    Path.Combine(root, ChapterArchivePath.Relative("Series", "Ch.cbz"))
                ),
                new OriginalArchiveEntry(42, Path.Combine(root, "Moved", "A.cbz")),
                new OriginalArchiveEntry(43, Path.Combine(root, "Moved", "B.cbz")),
            ],
            foldedByDelta.Entries
        );
        // Each fold resolves only the newly added path and the kept entries reuse the
        // snapshot's resolved data (the reported count is per delta call), while the whole-set
        // rebuild re-resolves every entry.
        Assert.Equal(1, foldedByDelta.ResolvedEntryPathCallCount);
        Assert.Equal(
            reloaded.Entries.Count + movedSoFar.Length,
            foldedByRebuild.ResolvedEntryPathCallCount
        );
        Assert.Equal(reloaded.LibraryMutationVersions, foldedByDelta.LibraryMutationVersions);
        Assert.True(foldedByDelta.IsComplete, foldedByDelta.FailureReason);
        Assert.False(foldedByDelta.IsStale);

        // The fold makes the moved targets visible exactly like the rebuild did.
        OriginalAliasResult movedMatch = foldedByDelta.FindSameOrAliasPath(
            Path.Combine(root, "Moved", "A.cbz"),
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Match, movedMatch.Status);
        Assert.Equal(42, movedMatch.MatchedEntry!.ChapterId);
        Assert.Equal(
            OriginalAliasStatus.NoMatch,
            reloaded
                .FindSameOrAliasPath(Path.Combine(root, "Moved", "A.cbz"), excludedChapterId: null)
                .Status
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void VersionStaleSnapshot_AllEvaluatorsAndDeltaHelpersRefuseAndInvalidateFreshSucceeds()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-version-stale-" + Guid.NewGuid().ToString("N")
        );
        Chapter chapter = CreateChapter(root, chapterId: 5, mangaId: 4, title: "Series");
        string ownRow = Path.Combine(root, "Old", "Ch.cbz");
        string newPath = Path.Combine(root, "New", "Ch.cbz");

        OriginalArchiveIndex staleEvaluateOwn = OriginalArchiveIndex.FromSingleChapter(chapter);
        OriginalArchiveIndex staleEvaluateDistinct = OriginalArchiveIndex.FromSingleChapter(
            chapter
        );
        OriginalArchiveIndex staleOwnedTarget = OriginalArchiveIndex.FromSingleChapter(chapter);
        OriginalArchiveIndex staleAlias = OriginalArchiveIndex.FromSingleChapter(chapter);
        OriginalArchiveIndex staleReplace = OriginalArchiveIndex.FromSingleChapter(chapter);
        OriginalArchiveIndex staleMove = OriginalArchiveIndex.FromSingleChapter(chapter);
        OriginalArchiveIndex staleRemove = OriginalArchiveIndex.FromSingleChapter(chapter);
        OriginalArchiveIndex staleAdd = OriginalArchiveIndex.FromSingleChapter(chapter);

        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        ArchiveDecision ownDecision = staleEvaluateOwn.Evaluate(
            ownRow,
            5,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, ownDecision.Action);
        Assert.Contains("predates a completed library-wide mutation", ownDecision.Reason);
        Assert.True(staleEvaluateOwn.IsStale);

        ArchiveDecision distinctDecision = staleEvaluateDistinct.Evaluate(
            newPath,
            5,
            operationTargetsOwnOriginal: false,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, distinctDecision.Action);
        Assert.Contains("predates a completed library-wide mutation", distinctDecision.Reason);
        Assert.True(staleEvaluateDistinct.IsStale);

        ArchiveDecision ownedDecision = staleOwnedTarget.EvaluateOwnedMoveTarget(
            ownRow,
            5,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, ownedDecision.Action);
        Assert.Contains("predates a completed library-wide mutation", ownedDecision.Reason);
        Assert.True(staleOwnedTarget.IsStale);

        OriginalAliasResult aliasResult = staleAlias.FindSameOrAliasPath(
            ownRow,
            excludedChapterId: null
        );
        Assert.Equal(OriginalAliasStatus.Unverifiable, aliasResult.Status);
        Assert.Contains(
            "predates a completed library-wide mutation",
            aliasResult.UnverifiableReason
        );
        Assert.True(staleAlias.IsStale);

        Assert.Null(staleReplace.TryReplaceChapterEntries(5, [newPath]));
        Assert.True(staleReplace.IsStale);
        Assert.Null(staleMove.TryMoveChapterPath(5, ownRow, newPath));
        Assert.True(staleMove.IsStale);
        Assert.Null(staleRemove.TryRemoveChapterPath(5, ownRow));
        Assert.True(staleRemove.IsStale);
        Assert.Null(staleAdd.TryAddChapterPaths(6, [newPath]));
        Assert.True(staleAdd.IsStale);

        OriginalArchiveIndex fresh = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.Null(fresh.GetMutationStaleReason());
        Assert.Equal(
            ArchiveMutationDecision.Proceed,
            fresh.Evaluate(ownRow, 5, operationTargetsOwnOriginal: true, NullLogger.Instance).Action
        );
        Assert.Equal(
            ArchiveMutationDecision.Proceed,
            fresh
                .Evaluate(newPath, 5, operationTargetsOwnOriginal: false, NullLogger.Instance)
                .Action
        );
        Assert.Equal(
            ArchiveMutationDecision.Proceed,
            fresh.EvaluateOwnedMoveTarget(newPath, 5, NullLogger.Instance).Action
        );
        Assert.Equal(
            OriginalAliasStatus.NoMatch,
            fresh.FindSameOrAliasPath(Path.Combine(root, "Other", "None.cbz"), null).Status
        );
        Assert.NotNull(fresh.TryReplaceChapterEntries(5, [newPath]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FromSingleChapter_CapturesBothNotUpscaledAndKnownUpscaledRootVersions()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-root-versions-" + Guid.NewGuid().ToString("N")
        );
        string upscaledRoot = root + "-upscaled";
        var library = new Library
        {
            Name = "TwoRoots",
            NotUpscaledLibraryPath = root,
            UpscaledLibraryPath = upscaledRoot,
        };
        var manga = new Manga
        {
            Id = 4,
            PrimaryTitle = "Series",
            Library = library,
        };
        var chapter = new Chapter
        {
            Id = 5,
            MangaId = 4,
            FileName = "Ch.cbz",
            RelativePath = Path.Combine("Old", "Ch.cbz"),
            Manga = manga,
        };

        OriginalArchiveIndex snapshot = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.True(
            LibraryArchiveMutationGate.MutationVersionsCoverRoots(
                snapshot.LibraryMutationVersions,
                [root, upscaledRoot]
            )
        );

        LibraryArchiveMutationGate.MarkLibraryMutated([upscaledRoot]);
        Assert.True(
            LibraryArchiveMutationGate.HasMutationVersionChanged(snapshot.LibraryMutationVersions)
        );
        Assert.NotNull(snapshot.GetMutationStaleReason());
        Assert.True(snapshot.IsStale);

        OriginalArchiveIndex fresh = OriginalArchiveIndex.FromSingleChapter(chapter);
        Assert.Null(fresh.GetMutationStaleReason());
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        Assert.NotNull(fresh.GetMutationStaleReason());
        Assert.True(fresh.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UnversionedSnapshot_FailsClosedCentrallyForEvaluateAliasAndDeltas()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "original-index-unversioned-" + Guid.NewGuid().ToString("N"),
            "Ch1.cbz"
        );
        OriginalArchiveIndex index = InternalTestSeams.CreateUnversionedOriginalArchiveIndex([
            new OriginalArchiveEntry(1, path),
        ]);

        string? staleReason = index.GetMutationStaleReason();
        Assert.NotNull(staleReason);
        Assert.Equal(OriginalArchiveIndex.UnversionedSnapshotReason, staleReason);
        Assert.Contains("not versioned", staleReason, StringComparison.Ordinal);

        ArchiveDecision evaluate = index.Evaluate(
            path,
            1,
            operationTargetsOwnOriginal: true,
            NullLogger.Instance
        );
        Assert.Equal(ArchiveMutationDecision.Refuse, evaluate.Action);
        Assert.Equal(staleReason, evaluate.Reason);

        ArchiveDecision ownedMove = index.EvaluateOwnedMoveTarget(path, 1, NullLogger.Instance);
        Assert.Equal(ArchiveMutationDecision.Refuse, ownedMove.Action);
        Assert.Equal(staleReason, ownedMove.Reason);

        OriginalAliasResult alias = index.FindSameOrAliasPath(path, excludedChapterId: null);
        Assert.Equal(OriginalAliasStatus.Unverifiable, alias.Status);
        Assert.Equal(staleReason, alias.UnverifiableReason);

        Assert.Null(index.TryReplaceChapterEntries(1, [path]));
        Assert.Null(index.TryMoveChapterPath(1, path, path + ".moved"));
        Assert.Null(index.TryRemoveChapterPath(1, path));
        Assert.Null(index.TryAddChapterPaths(1, [path]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ValidateVersionedForMutation_RejectsMissingRootCoverageAndNullSnapshot()
    {
        string rootA = Path.Combine(
            Path.GetTempPath(),
            "original-index-roots-a-" + Guid.NewGuid().ToString("N")
        );
        string rootB = Path.Combine(
            Path.GetTempPath(),
            "original-index-roots-b-" + Guid.NewGuid().ToString("N")
        );
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(rootA, "Series", "Ch1.cbz"))],
            libraryRoots: [rootA]
        );

        Assert.True(index.ValidateVersionedForMutation([rootA], out string? coveredReason));
        Assert.Null(coveredReason);

        Assert.False(
            index.ValidateVersionedForMutation([rootA, rootB], out string? uncoveredReason)
        );
        Assert.Equal(OriginalArchiveIndex.UncoveredSnapshotRootReason, uncoveredReason);
        Assert.Contains(
            "does not carry mutation versions",
            uncoveredReason,
            StringComparison.Ordinal
        );

        Assert.False(
            OriginalArchiveIndex.TryValidateVersionedSnapshot(
                null,
                [rootA],
                out string? missingReason
            )
        );
        Assert.Equal(OriginalArchiveIndex.MissingVersionedSnapshotReason, missingReason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_WithUnversionedInput_ReturnsIncomplete()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-combine-unversioned-" + Guid.NewGuid().ToString("N")
        );
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        OriginalArchiveIndex unversioned = InternalTestSeams.CreateUnversionedOriginalArchiveIndex([
            new OriginalArchiveEntry(2, Path.Combine(root, "Series", "Ch2.cbz")),
        ]);

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(versioned, unversioned);

        Assert.False(combined.IsComplete);
        Assert.Contains("not versioned", combined.FailureReason, StringComparison.Ordinal);
        Assert.Equal(
            ArchiveMutationDecision.Refuse,
            combined
                .Evaluate(
                    Path.Combine(root, "Series", "Ch3.cbz"),
                    1,
                    operationTargetsOwnOriginal: false,
                    NullLogger.Instance
                )
                .Action
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_ConflictingVersionsForSharedGateKey_ReturnsIncomplete()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-combine-conflict-" + Guid.NewGuid().ToString("N")
        );
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(root, "Series", "Ch2.cbz"))],
            libraryRoots: [root]
        );
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        Assert.False(combined.IsComplete);
        Assert.Contains(
            "conflicting mutation versions",
            combined.FailureReason,
            StringComparison.Ordinal
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_StaleInputWithoutVersionConflict_ReturnsIncomplete()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-combine-stale-" + Guid.NewGuid().ToString("N")
        );
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(root, "Series", "Ch2.cbz"))],
            libraryRoots: [root]
        );
        LibraryArchiveMutationGate.MarkLibraryMutated([root]);

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second);

        Assert.False(combined.IsComplete);
        Assert.Contains(
            "predates a completed library-wide mutation",
            combined.FailureReason,
            StringComparison.Ordinal
        );
        Assert.True(first.IsStale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Combine_RequiredRootsNotCarriedByInputs_ReturnsIncomplete()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-combine-roots-" + Guid.NewGuid().ToString("N")
        );
        string requiredRoot = Path.Combine(
            Path.GetTempPath(),
            "original-index-combine-required-" + Guid.NewGuid().ToString("N")
        );
        OriginalArchiveIndex first = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        OriginalArchiveIndex second = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, Path.Combine(root, "Series", "Ch2.cbz"))],
            libraryRoots: [root]
        );

        OriginalArchiveIndex combined = OriginalArchiveIndex.Combine(first, second, [requiredRoot]);

        Assert.False(combined.IsComplete);
        Assert.Equal(OriginalArchiveIndex.UncoveredSnapshotRootReason, combined.FailureReason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RefreshMutationVersionBaseline_EmptyRecapturedMap_ReturnsNullAndKeepsVersions()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "original-index-refresh-" + Guid.NewGuid().ToString("N")
        );
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, Path.Combine(root, "Series", "Ch1.cbz"))],
            libraryRoots: [root]
        );
        IReadOnlyDictionary<string, long> before = index.LibraryMutationVersions;

        // Blank-only roots resolve to an empty root set, so no new snapshot is returned and the
        // existing one must keep its captured versions untouched.
        Assert.Null(index.RefreshMutationVersionBaseline([null, "   "]));

        Assert.Same(before, index.LibraryMutationVersions);
        Assert.Equal([root], index.CapturedLibraryRoots);
        Assert.Null(index.GetMutationStaleReason());
    }

    private static Chapter CreateChapter(string root, int chapterId, int mangaId, string title)
    {
        var library = new Library { Name = "DeltaLib", NotUpscaledLibraryPath = root };
        var manga = new Manga
        {
            Id = mangaId,
            PrimaryTitle = title,
            Library = library,
        };
        var chapter = new Chapter
        {
            Id = chapterId,
            MangaId = mangaId,
            FileName = "Ch.cbz",
            RelativePath = Path.Combine("Old", "Ch.cbz"),
            Manga = manga,
        };
        return chapter;
    }
}
