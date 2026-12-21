using System.Reflection;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
///     Pins the writer's fail-closed preflight: a stale, incomplete, uncovered or non-held snapshot
///     refuses before the journal or any target/temp/backup file is created.
/// </summary>
public class ChapterMergeJournaledWriterGuardTests : IDisposable
{
    private readonly string _root = Directory
        .CreateTempSubdirectory("merge-writer-guard-")
        .FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenSnapshotIsStale_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "stale");
        Directory.CreateDirectory(root);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([], libraryRoots: [root]);
        index.Invalidate();
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("no complete fresh original archive index", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenSnapshotIsIncomplete_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "incomplete");
        Directory.CreateDirectory(root);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: false,
            failureReason: "test incomplete index",
            libraryRoots: [root]
        );
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("no complete fresh original archive index", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenSnapshotDoesNotCoverRequestRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sessionRoot = Path.Combine(_root, "covered");
        string requestRoot = Path.Combine(_root, "uncovered");
        Directory.CreateDirectory(sessionRoot);
        Directory.CreateDirectory(requestRoot);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [sessionRoot]
        );
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [sessionRoot],
            sessionRoots: [sessionRoot]
        );
        string target = Path.Combine(requestRoot, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(requestRoot, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("no complete fresh original archive index", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(requestRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenHeldBatchDoesNotCoverSessionRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string coveredRoot = Path.Combine(_root, "held-covered");
        string unheldRoot = Path.Combine(_root, "held-uncovered");
        Directory.CreateDirectory(coveredRoot);
        Directory.CreateDirectory(unheldRoot);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [coveredRoot, unheldRoot]
        );
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [coveredRoot],
            sessionRoots: [coveredRoot, unheldRoot]
        );
        string target = Path.Combine(coveredRoot, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(coveredRoot, target, session),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("does not cover root", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(coveredRoot));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenAdditionalRootIsVolumeRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "volumeroot");
        Directory.CreateDirectory(root);
        string volumeRoot = Path.GetPathRoot(_root)!;
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([], libraryRoots: [root]);
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session, [volumeRoot]),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("filesystem root", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_WhenAdditionalRootAliasesLibraryRoot_RefusesBeforeAnyFileChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_root, "aliasroot");
        Directory.CreateDirectory(root);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries([], libraryRoots: [root]);
        await using LibraryMutationSession session = CreateSession(
            index,
            batchRoots: [root],
            sessionRoots: [root]
        );
        string target = Path.Combine(root, "Test Manga", "Chapter 1.cbz");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChapterMergeJournaledWriter.WriteAsync(
                CreateRequest(root, target, session, [root]),
                Substitute.For<IMetadataHandlingService>(),
                NullLogger.Instance,
                ct
            )
        );

        Assert.Contains("aliases", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(ChapterMergeJournal.EnumerateJournalFiles(root));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CollectExclusiveWritePaths_IncludesTargetRowSourceAndAdditionalConsumedSources()
    {
        CollectScenario scenario = CreateCollectScenario();
        using (scenario)
        {
            IReadOnlyList<string> paths = ChapterMergeJournaledWriter.CollectExclusiveWritePaths(
                scenario.Request
            );

            Assert.Contains(Normalize(scenario.TargetFullPath), paths);
            Assert.Contains(Normalize(scenario.UpscaledTargetFullPath), paths);
            Assert.Contains(Normalize(scenario.MemberSourcePath), paths);
            Assert.Contains(Normalize(scenario.UpscaledMemberSourcePath), paths);
            Assert.Contains(Normalize(scenario.TargetRowSourcePath), paths);
            Assert.Contains(Normalize(scenario.AdditionalNormalPath), paths);
            Assert.Contains(Normalize(scenario.AdditionalUpscaledPath), paths);
            Assert.DoesNotContain(Normalize(scenario.OutsidePath), paths);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CollectExclusiveWritePaths_WhenTargetRowOrAdditionalConsumedGateIsHeld_WaitsUntilReleased()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CollectScenario scenario = CreateCollectScenario();
        using (scenario)
        {
            IReadOnlyList<string> paths = ChapterMergeJournaledWriter.CollectExclusiveWritePaths(
                scenario.Request
            );

            foreach (
                (string Label, string Path) in new[]
                {
                    ("target-row source", scenario.TargetRowSourcePath),
                    ("additional consumed normal source", scenario.AdditionalNormalPath),
                    ("additional consumed upscaled source", scenario.AdditionalUpscaledPath),
                }
            )
            {
                Task<IDisposable> acquire;
                using (await ChapterArchiveWriteGate.AcquireExclusiveAsync([Path], ct))
                {
                    acquire = ChapterArchiveWriteGate.AcquireExclusiveAsync(paths, ct);
                    await ChapterArchiveWriteGate
                        .WaitForReferencesAtLeastAsync([Path], expected: 2, ct)
                        .WaitAsync(TimeSpan.FromSeconds(10), ct);
                    Assert.False(acquire.IsCompleted, $"gate acquisition did not wait on {Label}");
                }

                using IDisposable scope = await acquire.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CollectExclusiveWritePaths_EnumeratesSharedRolePathsInGateOrder()
    {
        CollectScenario scenario = CreateCollectScenario();
        using (scenario)
        {
            ChapterMergeWriteRequest request = scenario.Request;
            IReadOnlyList<ChapterMergeArchiveRolePath> rolePaths =
                ChapterMergeArchiveRoleResolver.ResolveRolePaths(
                    request.Plan,
                    request.LibraryRoot,
                    request.UpscaledLibraryRoot,
                    request.AdditionalConsumedFiles,
                    request.AdditionalConsumedUpscaledFiles,
                    null,
                    new ChapterMergeArchiveRoleResolverOptions
                    {
                        ExplicitTargetFullPath = request.TargetFullPath,
                        ExplicitUpscaledTargetFullPath = request.UpscaledTargetFullPath,
                    }
                );

            // The shared enumeration covers every role the gate must serialise, in gate order:
            // target, upscaled target, per-member normal then upscaled sources (the scenario's
            // member appears in both Members and NewMembers, exactly as the gate iterated it
            // before the resolver), target-row source, then additional consumed candidates.
            Assert.Equal(
                new[]
                {
                    ChapterMergeArchiveRole.Target,
                    ChapterMergeArchiveRole.UpscaledTarget,
                    ChapterMergeArchiveRole.MemberSource,
                    ChapterMergeArchiveRole.UpscaledMemberSource,
                    ChapterMergeArchiveRole.MemberSource,
                    ChapterMergeArchiveRole.UpscaledMemberSource,
                    ChapterMergeArchiveRole.TargetRowSource,
                    ChapterMergeArchiveRole.AdditionalConsumed,
                    ChapterMergeArchiveRole.AdditionalConsumed,
                    ChapterMergeArchiveRole.AdditionalConsumedUpscaled,
                },
                rolePaths.Select(rolePath => rolePath.Role).ToArray()
            );

            IReadOnlyList<string> paths = ChapterMergeJournaledWriter.CollectExclusiveWritePaths(
                request
            );

            // The gate covers every resolved role path and skips only the outside-root candidate
            // the role enumeration emits unfiltered, so gate and resolver cannot drift apart.
            HashSet<string> resolverPaths = rolePaths
                .Where(rolePath => rolePath.FullPath is not null)
                .Select(rolePath => Normalize(rolePath.FullPath!))
                .ToHashSet(StringComparer.Ordinal);
            HashSet<string> gatePaths = paths.Select(Normalize).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(
                resolverPaths,
                gatePaths
                    .Concat([Normalize(scenario.OutsidePath)])
                    .ToHashSet(StringComparer.Ordinal)
            );
            Assert.DoesNotContain(Normalize(scenario.OutsidePath), gatePaths);
        }
    }

    private sealed record CollectScenario(
        ChapterMergeWriteRequest Request,
        LibraryMutationSession Session,
        string TargetFullPath,
        string UpscaledTargetFullPath,
        string MemberSourcePath,
        string UpscaledMemberSourcePath,
        string TargetRowSourcePath,
        string AdditionalNormalPath,
        string AdditionalUpscaledPath,
        string OutsidePath
    ) : IDisposable
    {
        public void Dispose() => Session.Dispose();
    }

    private CollectScenario CreateCollectScenario()
    {
        string libraryRoot = Path.Combine(_root, "collect-library");
        string additionalRoot = Path.Combine(_root, "collect-additional");
        string upscaledRoot = Path.Combine(_root, "collect-upscaled");
        Directory.CreateDirectory(libraryRoot);
        Directory.CreateDirectory(additionalRoot);
        Directory.CreateDirectory(upscaledRoot);
        OriginalArchiveIndex index = OriginalArchiveIndex.FromEntries(
            [],
            libraryRoots: [libraryRoot, upscaledRoot, additionalRoot]
        );
        LibraryMutationSession session = CreateSession(
            index,
            [libraryRoot, upscaledRoot, additionalRoot],
            [libraryRoot, upscaledRoot, additionalRoot]
        );
        string targetRelative = Path.Combine("Series", "Chapter 5.cbz");
        string targetFullPath = Path.Combine(libraryRoot, targetRelative);
        string upscaledTargetFullPath = Path.Combine(upscaledRoot, targetRelative);
        string memberRelative = Path.Combine("Series", "Chapter 5.2.cbz");
        string memberSourcePath = Path.Combine(libraryRoot, memberRelative);
        string upscaledMemberSourcePath = Path.Combine(upscaledRoot, memberRelative);
        string targetRowRelative = Path.Combine("Series", "Chapter 5.1.cbz");
        string targetRowSourcePath = Path.Combine(libraryRoot, targetRowRelative);
        string additionalNormalPath = Path.Combine(
            additionalRoot,
            Path.Combine("Series", "Chapter 5.3.cbz")
        );
        string additionalUpscaledPath = Path.Combine(
            upscaledRoot,
            Path.Combine("Series", "Chapter 5.3.cbz")
        );
        string outsidePath = Path.Combine(_root, "collect-outside", "Chapter 5.4.cbz");
        var member = new ChapterMergePlannedMember
        {
            Identity = memberRelative,
            FileName = "Chapter 5.2.cbz",
            RelativePath = memberRelative,
            SourceFullPath = memberSourcePath,
            ChapterNumber = "5.2",
            ParsedChapterNumber = 5.2m,
            StartPageIndex = 0,
            EndPageIndex = 0,
            PageNames = ["0001.png"],
            ResultingPageNames = ["0000.png"],
        };
        var request = new ChapterMergeWriteRequest
        {
            Plan = new ChapterMergePlan
            {
                BaseChapterNumber = "5",
                BaseNumber = 5m,
                Action = ChapterMergePlanAction.CreateNewMerge,
                Members = [member],
                NewMembers = [member],
                ResultingOriginalParts = [],
                TargetFileName = "Chapter 5.cbz",
                TargetRelativePath = targetRelative,
                TargetFullPath = targetFullPath,
                TargetPreExistsOnDisk = false,
                TargetRowSourceRelativePath = targetRowRelative,
                TargetRowSourceFullPath = targetRowSourcePath,
                ExpectedPageCount = 1,
                ExpectedMergedPageNames = ["0000.png"],
            },
            OperationId = "collect1",
            LibraryRoot = libraryRoot,
            AdditionalSourceRoots = [additionalRoot],
            UpscaledLibraryRoot = upscaledRoot,
            LibraryId = 1,
            MangaId = 2,
            TargetChapterId = 3,
            TargetFullPath = targetFullPath,
            TargetRelativePath = targetRelative,
            TargetFileName = "Chapter 5.cbz",
            TargetMetadata = new ExtractedMetadata("Test Manga", "Chapter 5", "5"),
            Session = session,
            WriteMetadata = false,
            UpscaledTargetFullPath = upscaledTargetFullPath,
            UpscaledTargetRelativePath = targetRelative,
            AdditionalConsumedFiles =
            [
                new ChapterMergeConsumedFileCandidate(
                    additionalNormalPath,
                    Path.Combine("Series", "Chapter 5.3.cbz"),
                    4,
                    null,
                    "OriginalPart"
                ),
                new ChapterMergeConsumedFileCandidate(
                    outsidePath,
                    Path.Combine("outside", "Chapter 5.4.cbz"),
                    5,
                    null,
                    "OriginalPart"
                ),
            ],
            AdditionalConsumedUpscaledFiles =
            [
                new ChapterMergeConsumedFileCandidate(
                    additionalUpscaledPath,
                    Path.Combine("Series", "Chapter 5.3.cbz"),
                    4,
                    null,
                    "UpscaledPart"
                ),
            ],
        };
        return new CollectScenario(
            request,
            session,
            targetFullPath,
            upscaledTargetFullPath,
            memberSourcePath,
            upscaledMemberSourcePath,
            targetRowSourcePath,
            additionalNormalPath,
            additionalUpscaledPath,
            outsidePath
        );
    }

    private static string Normalize(string path) =>
        PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized)
            ? normalized
            : Path.GetFullPath(path);

    private static LibraryMutationSession CreateSession(
        OriginalArchiveIndex index,
        string[] batchRoots,
        string[] sessionRoots
    )
    {
        LibraryMutationBatch batch = LibraryArchiveMutationGate.AcquireBatch(batchRoots);
        ConstructorInfo constructor = typeof(LibraryMutationSession).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(LibraryMutationBatch), typeof(OriginalArchiveIndex), typeof(string[])],
            modifiers: null
        )
            ?? throw new InvalidOperationException(
                "LibraryMutationSession private constructor was not found."
            );
        try
        {
            return (LibraryMutationSession)constructor.Invoke([batch, index, sessionRoots]);
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    private static ChapterMergeWriteRequest CreateRequest(
        string libraryRoot,
        string targetPath,
        LibraryMutationSession session,
        IReadOnlyList<string>? additionalRoots = null
    ) =>
        new()
        {
            AdditionalSourceRoots = additionalRoots,
            Plan = new ChapterMergePlan
            {
                BaseChapterNumber = "1",
                BaseNumber = 1m,
                Action = ChapterMergePlanAction.CreateNewMerge,
                Members = [],
                NewMembers = [],
                ResultingOriginalParts = [],
                TargetFileName = Path.GetFileName(targetPath),
                TargetRelativePath = Path.GetRelativePath(libraryRoot, targetPath),
                TargetFullPath = targetPath,
                TargetPreExistsOnDisk = false,
                ExpectedPageCount = 1,
                ExpectedMergedPageNames = ["0000.png"],
            },
            OperationId = "writerguard1",
            LibraryRoot = libraryRoot,
            LibraryId = 1,
            MangaId = 2,
            TargetChapterId = 3,
            TargetFullPath = targetPath,
            TargetRelativePath = Path.GetRelativePath(libraryRoot, targetPath),
            TargetFileName = Path.GetFileName(targetPath),
            TargetMetadata = new ExtractedMetadata("Test Manga", "Chapter 1", "1"),
            Session = session,
            WriteMetadata = false,
        };
}
