using MangaIngestWithUpscaling.Services.ChapterMerging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

public class ChapterMergeStagingDirectoriesTests : IDisposable
{
    private readonly string _root;

    public ChapterMergeStagingDirectoriesTests()
    {
        _root = Directory.CreateTempSubdirectory("merge-staging-dirs-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static string Full(string path) => Path.GetFullPath(path);

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateDirectoryTracked_RecordsOnlyMissingDirectoriesStrictlyUnderAllowedRoots()
    {
        string libraryRoot = Path.Combine(_root, "Library");
        string existingSeries = Path.Combine(libraryRoot, "Existing Series");
        Directory.CreateDirectory(existingSeries);
        string preExistingEmpty = Path.Combine(_root, "PreExistingEmpty");
        Directory.CreateDirectory(preExistingEmpty);

        var recorded = new List<string>();

        // Existing empty directories inside the root are never recorded.
        ChapterMergeStagingDirectories.CreateDirectoryTracked(
            existingSeries,
            recorded,
            [libraryRoot]
        );
        Assert.Empty(recorded);

        // When the allowed root itself is missing, neither it nor its ancestors are recorded; only
        // the missing directories strictly below it are, shallowest first.
        string missingRoot = Path.Combine(_root, "Missing Library");
        string missingSeries = Path.Combine(missingRoot, "Series");
        string missingNested = Path.Combine(missingSeries, "Nested");
        ChapterMergeStagingDirectories.CreateDirectoryTracked(
            missingNested,
            recorded,
            [missingRoot]
        );
        Assert.Equal(
            new[] { Full(missingSeries), Full(missingNested) },
            recorded.Select(Full).ToArray()
        );
        Assert.True(Directory.Exists(missingRoot));
        Assert.True(Directory.Exists(missingNested));
        Assert.DoesNotContain(Full(missingRoot), recorded.Select(Full));

        // Missing nested directories under an existing root are recorded shallowest first.
        string newParent = Path.Combine(libraryRoot, "New Series");
        string newNested = Path.Combine(newParent, "Nested");
        ChapterMergeStagingDirectories.CreateDirectoryTracked(newNested, recorded, [libraryRoot]);
        Assert.Equal(
            new[] { Full(missingSeries), Full(missingNested), Full(newParent), Full(newNested) },
            recorded.Select(Full).ToArray()
        );

        // Existing ancestors are skipped: only missing components below the existing directory
        // are recorded.
        string existingSub = Path.Combine(existingSeries, "Sub");
        string existingDeeper = Path.Combine(existingSub, "Deeper");
        ChapterMergeStagingDirectories.CreateDirectoryTracked(
            existingDeeper,
            recorded,
            [libraryRoot]
        );
        Assert.Equal(
            new[]
            {
                Full(missingSeries),
                Full(missingNested),
                Full(newParent),
                Full(newNested),
                Full(existingSub),
                Full(existingDeeper),
            },
            recorded.Select(Full).ToArray()
        );
        Assert.DoesNotContain(Full(existingSeries), recorded.Select(Full));
        Assert.DoesNotContain(Full(libraryRoot), recorded.Select(Full));

        // Directories outside every allowed root are created but never recorded.
        string outside = Path.Combine(_root, "Outside", "Missing");
        ChapterMergeStagingDirectories.CreateDirectoryTracked(outside, recorded, [libraryRoot]);
        Assert.True(Directory.Exists(outside));
        Assert.Equal(6, recorded.Count);
        Assert.DoesNotContain(Full(outside), recorded.Select(Full));
        Assert.DoesNotContain(Full(preExistingEmpty), recorded.Select(Full));
        Assert.DoesNotContain(Full(_root), recorded.Select(Full));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryRemoveCreatedEmptyDirectories_RemovesOnlyEmptyRecordedDirectoriesDeepestFirst()
    {
        string libraryRoot = Path.Combine(_root, "Library");
        Directory.CreateDirectory(libraryRoot);
        string createdParent = Path.Combine(libraryRoot, "Created");
        string createdChild = Path.Combine(createdParent, "Nested");
        string createdGrandchild = Path.Combine(createdChild, "Deep");
        Directory.CreateDirectory(createdGrandchild);
        string preExistingEmpty = Path.Combine(libraryRoot, "PreExistingEmpty");
        Directory.CreateDirectory(preExistingEmpty);
        string nonEmpty = Path.Combine(libraryRoot, "NonEmpty");
        Directory.CreateDirectory(nonEmpty);
        string keptFile = Path.Combine(nonEmpty, "keep.txt");
        File.WriteAllText(keptFile, "keep");
        string outsideEmpty = Path.Combine(_root, "OutsideEmpty");
        Directory.CreateDirectory(outsideEmpty);
        string outsidePreExisting = Path.Combine(_root, "OutsidePreExisting");
        Directory.CreateDirectory(outsidePreExisting);
        string? symlinkPath = null;
        string symlinkTarget = Path.Combine(libraryRoot, "SymlinkTarget");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(symlinkTarget);
            symlinkPath = Path.Combine(libraryRoot, "SymlinkCreated");
            Directory.CreateSymbolicLink(symlinkPath, symlinkTarget);
        }

        var recordedDirectories = new List<string>
        {
            createdParent,
            createdChild,
            createdGrandchild,
            nonEmpty,
            outsideEmpty,
            libraryRoot,
            string.Empty,
            "relative-created-dir",
        };
        if (symlinkPath is not null)
        {
            recordedDirectories.Add(symlinkPath);
        }

        ChapterMergeStagingDirectories.TryRemoveCreatedEmptyDirectories(
            recordedDirectories,
            NullLogger.Instance,
            [libraryRoot]
        );

        // Parent entries listed before their children are still removed deepest-first.
        Assert.False(Directory.Exists(createdParent));
        Assert.False(Directory.Exists(createdChild));
        Assert.False(Directory.Exists(createdGrandchild));
        Assert.True(Directory.Exists(nonEmpty));
        Assert.Equal("keep", File.ReadAllText(keptFile));
        Assert.True(Directory.Exists(preExistingEmpty));
        Assert.True(Directory.Exists(outsideEmpty));
        Assert.True(Directory.Exists(outsidePreExisting));
        Assert.True(Directory.Exists(libraryRoot));
        if (symlinkPath is not null)
        {
            Assert.NotNull(new DirectoryInfo(symlinkPath).LinkTarget);
            Assert.True(Directory.Exists(symlinkTarget));
        }

        // Without allowed roots the helper keeps its historical unfiltered behavior.
        string outsideUnfiltered = Path.Combine(_root, "OutsideUnfiltered");
        Directory.CreateDirectory(outsideUnfiltered);
        ChapterMergeStagingDirectories.TryRemoveCreatedEmptyDirectories(
            [outsideUnfiltered],
            NullLogger.Instance
        );
        Assert.False(Directory.Exists(outsideUnfiltered));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void StagedWriteDispose_RemovesOnlyCreatedDirectoriesUnderJournalRoots()
    {
        string libraryRoot = Path.Combine(_root, "Library");
        string upscaledRoot = Path.Combine(_root, "Upscaled");
        Directory.CreateDirectory(libraryRoot);
        Directory.CreateDirectory(upscaledRoot);
        string createdNormal = Path.Combine(libraryRoot, "Created Normal");
        string createdUpscaled = Path.Combine(upscaledRoot, "Created Upscaled");
        Directory.CreateDirectory(createdNormal);
        Directory.CreateDirectory(createdUpscaled);
        string outsidePreExistingEmpty = Path.Combine(_root, "OutsidePreExistingEmpty");
        Directory.CreateDirectory(outsidePreExistingEmpty);
        string preExistingEmpty = Path.Combine(libraryRoot, "PreExistingEmpty");
        Directory.CreateDirectory(preExistingEmpty);

        var staged = new ChapterMergeJournaledWriter.StagedWrite
        {
            Plan = new ChapterMergePlan(),
            Logger = NullLogger.Instance,
            CreatedDirectories =
            [
                createdNormal,
                createdUpscaled,
                outsidePreExistingEmpty,
                libraryRoot,
                upscaledRoot,
                _root,
                string.Empty,
            ],
            ExistingMergedTarget = false,
            TargetFullPath = Path.Combine(libraryRoot, "Chapter 1.cbz"),
            UpscaledTargetFullPath = Path.Combine(upscaledRoot, "Chapter 1.cbz"),
            TargetEntryExists = false,
            TargetPreHash = null,
            TargetPostHash = "post-hash",
            UpscaledPostHash = null,
            BuildUpscaled = false,
            ClearUpscaled = false,
            UpscaledTargetPreExisted = false,
            UpscaledTargetSnapshot = null,
            StagingTempPath = Path.Combine(libraryRoot, "Chapter 1.cbz.tmp"),
            UpscaledStagingTempPath = null,
            BackupPath = null,
            UpscaledBackupPath = null,
            JournalPath = Path.Combine(libraryRoot, ".journal.json"),
            ResultingParts = [],
            ConsumedFiles = [],
            ConsumedUpscaledFiles = [],
            Descriptors = [],
            JournalRecord = new ChapterMergeJournalRecord
            {
                LibraryRoot = libraryRoot,
                UpscaledLibraryRoot = upscaledRoot,
            },
        };

        staged.Dispose();

        Assert.False(Directory.Exists(createdNormal));
        Assert.False(Directory.Exists(createdUpscaled));
        // Out-of-root entries, roots/ancestors and unrecorded pre-existing directories survive.
        Assert.True(Directory.Exists(outsidePreExistingEmpty));
        Assert.True(Directory.Exists(libraryRoot));
        Assert.True(Directory.Exists(upscaledRoot));
        Assert.True(Directory.Exists(_root));
        Assert.True(Directory.Exists(preExistingEmpty));

        // Disposal is idempotent and still leaves the preserved directories untouched.
        staged.Dispose();
        Assert.True(Directory.Exists(outsidePreExistingEmpty));
        Assert.True(Directory.Exists(libraryRoot));
        Assert.True(Directory.Exists(preExistingEmpty));
    }
}
