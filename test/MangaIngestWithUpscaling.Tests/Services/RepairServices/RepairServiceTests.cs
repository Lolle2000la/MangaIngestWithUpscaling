using System.IO.Compression;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.ChapterMerging;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.RepairServices;

public class RepairServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void RepairContext_Constructor_ShouldInitializeWithDefaultValues()
    {
        // Act
        var context = new RepairContext();

        // Assert
        Assert.Equal(string.Empty, context.WorkDirectory);
        Assert.Equal(string.Empty, context.UpscaledDirectory);
        Assert.Equal(string.Empty, context.MissingPagesCbz);
        Assert.Equal(string.Empty, context.UpscaledMissingCbz);
        Assert.False(context.HasMissingPages);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RepairContext_Properties_ShouldBeSettable()
    {
        // Arrange
        var context = new RepairContext();
        const string workDir = "/tmp/work";
        const string upscaledDir = "/tmp/upscaled";
        const string missingPagesCbz = "/tmp/missing.cbz";
        const string upscaledMissingCbz = "/tmp/upscaled_missing.cbz";

        // Act
        context.WorkDirectory = workDir;
        context.UpscaledDirectory = upscaledDir;
        context.MissingPagesCbz = missingPagesCbz;
        context.UpscaledMissingCbz = upscaledMissingCbz;
        context.HasMissingPages = true;

        // Assert
        Assert.Equal(workDir, context.WorkDirectory);
        Assert.Equal(upscaledDir, context.UpscaledDirectory);
        Assert.Equal(missingPagesCbz, context.MissingPagesCbz);
        Assert.Equal(upscaledMissingCbz, context.UpscaledMissingCbz);
        Assert.True(context.HasMissingPages);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RepairContext_Dispose_ShouldNotThrow()
    {
        // Arrange
        var context = new RepairContext();

        // Act & Assert
        var exception = Record.Exception(() => context.Dispose());
        Assert.Null(exception);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PrepareRepairContext_RestrictsTheWorkDirectoryToTheCurrentUser()
    {
        // The repair work directory holds the chapter's private page bytes; it must not be left
        // world-readable by the process umask.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var service = new RepairService(new GenericFileSystem());
        using RepairContext context = service.PrepareRepairContext(
            new PageDifferenceResult([], []),
            originalPath: Path.Combine(
                Path.GetTempPath(),
                $"repair-missing-{Guid.NewGuid():N}.cbz"
            ),
            upscaledPath: Path.Combine(
                Path.GetTempPath(),
                $"repair-missing-{Guid.NewGuid():N}.cbz"
            ),
            Substitute.For<ILogger>()
        );

        Assert.True(Directory.Exists(context.WorkDirectory));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(context.WorkDirectory)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_WhileAnotherRewriteHoldsTheChapter_WaitsForTheGate()
    {
        // A copy-rename publish does not lock the chapter, so the merge has to take the chapter gate
        // itself; otherwise a concurrent metadata write of the same chapter is silently overwritten.
        string workDir = Directory.CreateTempSubdirectory("repair-gate-work-").FullName;
        string upscaledDir = Directory.CreateTempSubdirectory("repair-gate-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-gate-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");
            File.WriteAllBytes(Path.Combine(upscaledDir, "001.png"), [1, 2, 3]);

            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledDir,
                MissingPagesCbz = string.Empty,
                UpscaledMissingCbz = string.Empty,
                HasMissingPages = false,
            };
            string?[] roots = [destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
            var service = new RepairService(new GenericFileSystem());
            using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
                destination,
                TestContext.Current.CancellationToken
            );

            Task merge = Task.Run(
                () =>
                    service.MergeRepairResults(
                        context,
                        destination,
                        Substitute.For<ILogger>(),
                        index,
                        libraryRoots: roots
                    ),
                TestContext.Current.CancellationToken
            );

            await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
            Assert.False(merge.IsCompleted);
            Assert.Equal("stale", File.ReadAllText(destination));

            held.Dispose();
            await merge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(upscaledDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_ReplacesDestinationAtomically_AndLeavesNoTempSibling()
    {
        // Regression guard: the merge used to delete the destination before moving a temp from the
        // system temp directory, so a failed cross-volume copy lost the only upscaled archive.
        string workDir = Directory.CreateTempSubdirectory("repair-work-").FullName;
        string upscaledDir = Directory.CreateTempSubdirectory("repair-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");

            File.WriteAllBytes(Path.Combine(upscaledDir, "001.png"), [1, 2, 3]);

            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledDir,
                MissingPagesCbz = string.Empty,
                UpscaledMissingCbz = string.Empty,
                HasMissingPages = false,
            };

            string?[] roots = [destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
            new RepairService(new GenericFileSystem()).MergeRepairResults(
                context,
                destination,
                Substitute.For<ILogger>(),
                index,
                libraryRoots: roots
            );

            Assert.True(File.Exists(destination));
            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
            Assert.Empty(Directory.EnumerateFiles(destDir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(upscaledDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WhenDestinationAliasesAnotherChaptersOriginal_RefusesAndPreservesOriginal()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );
        string workDir = Directory.CreateTempSubdirectory("repair-protect-work-").FullName;
        string upscaledDir = Directory.CreateTempSubdirectory("repair-protect-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-protect-dest-").FullName;
        string? destination = null;
        try
        {
            string otherOriginal = Path.Combine(destDir, "Other Chapter.cbz");
            byte[] otherOriginalBytes = "another chapter's original bytes"u8.ToArray();
            File.WriteAllBytes(otherOriginal, otherOriginalBytes);
            destination = Path.Combine(destDir, "Chapter 1.cbz");
            bool linked = true;
            try
            {
                File.CreateSymbolicLink(destination, otherOriginal);
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or UnauthorizedAccessException
                            or PlatformNotSupportedException
                            or System.Security.SecurityException
                )
            {
                linked = false;
            }

            Assert.SkipWhen(!linked, "Symbolic links are not supported in this environment.");
            Assert.True(ArchiveFileSafety.IsProvenSameEntry(otherOriginal, destination));
            File.WriteAllBytes(Path.Combine(upscaledDir, "001.png"), [1, 2, 3]);

            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledDir,
                MissingPagesCbz = string.Empty,
                UpscaledMissingCbz = string.Empty,
                HasMissingPages = false,
            };
            string?[] roots = [destDir];
            OriginalArchiveIndex protectedOriginals =
                ChapterMergeMutationTestSupport.VersionedIndex(
                    [new OriginalArchiveEntry(ChapterId: 42, Path: otherOriginal)],
                    roots
                );
            var service = new RepairService(new GenericFileSystem());

            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
                service.MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    protectedOriginals,
                    ownerChapterId: 7,
                    libraryRoots: roots
                )
            );

            Assert.Contains("Refusing to publish repaired archive", exception.Message);
            Assert.Equal(otherOriginalBytes, File.ReadAllBytes(otherOriginal));
            Assert.NotNull(new FileInfo(destination).LinkTarget);
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
        }
        finally
        {
            if (destination is not null && File.Exists(destination))
            {
                File.Delete(destination);
            }

            Directory.Delete(workDir, recursive: true);
            Directory.Delete(upscaledDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WhenPublishedOutputFailsVerification_RestoresPreviousArchiveAndThrows()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-verify-work-").FullName;
        string upscaledDir = Directory.CreateTempSubdirectory("repair-verify-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-verify-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            byte[] previousBytes = "previous upscaled archive"u8.ToArray();
            File.WriteAllBytes(destination, previousBytes);
            File.WriteAllBytes(Path.Combine(upscaledDir, "001.png"), [1, 2, 3]);

            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledDir,
                MissingPagesCbz = string.Empty,
                UpscaledMissingCbz = string.Empty,
                HasMissingPages = false,
            };

            // Publish the built repair temp as corrupt/truncated bytes at the destination instead
            // of the real archive so post-publish verification fails after the commit.
            var fileSystem = new HookedFileSystem
            {
                OnMove = (source, dest, _) =>
                {
                    if (
                        source.Contains(".repair.", StringComparison.Ordinal)
                        && string.Equals(dest, destination, StringComparison.Ordinal)
                    )
                    {
                        File.WriteAllBytes(dest, [9, 9, 9]);
                        File.Delete(source);
                        return true;
                    }

                    return false;
                },
            };
            string?[] roots = [destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex(
                Array.Empty<OriginalArchiveEntry>(),
                roots
            );
            var service = new RepairService(fileSystem);

            IOException exception = Assert.Throws<IOException>(() =>
                service.MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    index,
                    ownerChapterId: 7,
                    libraryRoots: roots
                )
            );

            Assert.Contains("Post-publish verification failed", exception.Message);
            Assert.True(File.Exists(destination));
            Assert.Equal(previousBytes, File.ReadAllBytes(destination));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(upscaledDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_WhileAnotherLibraryMutationHoldsTheGate_WaitsAndAdvancesVersionOnCompletion()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-libgate-work-").FullName;
        string sourceDir = Directory.CreateTempSubdirectory("repair-libgate-source-").FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-libgate-a-upscaled-")
            .FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-libgate-b-original-")
            .FullName;
        try
        {
            string destination = Path.Combine(upscaledRoot, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");
            File.WriteAllBytes(Path.Combine(sourceDir, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = sourceDir,
                HasMissingPages = false,
            };
            string?[] roots = [notUpscaledRoot, upscaledRoot];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                roots
            );
            long versionBefore = MutationGateTestSupport.Version(roots);
            var service = new RepairService(new GenericFileSystem());

            using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
                roots,
                TestContext.Current.CancellationToken
            );
            Task merge = Task.Run(
                () =>
                    service.MergeRepairResults(
                        context,
                        destination,
                        Substitute.For<ILogger>(),
                        index,
                        ownerChapterId: 7,
                        libraryRoots: roots
                    ),
                TestContext.Current.CancellationToken
            );
            string firstSortingRoot = roots
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .First()!;
            await LibraryArchiveMutationGate.WaitForReferencesAtLeastAsync(
                firstSortingRoot,
                expected: 2,
                TestContext.Current.CancellationToken
            );

            Assert.False(merge.IsCompleted);
            Assert.Equal("stale", File.ReadAllText(destination));

            held.Dispose();
            await merge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
                MutationGateTestSupport.Version(roots)
            );
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(sourceDir, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WhenIndexPredatesCompletedEpoch_RefusesPreservesDestinationAndDoesNotBump()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-stale-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-stale-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-stale-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-stale-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            byte[] before = "stale bytes"u8.ToArray();
            File.WriteAllBytes(destination, before);
            File.WriteAllBytes(Path.Combine(upscaledRoot, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledRoot,
                HasMissingPages = false,
            };
            string?[] roots = [notUpscaledRoot, upscaledRoot, destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                roots
            );
            using (LibraryMutationBatch epoch = LibraryArchiveMutationGate.AcquireBatch(roots))
            {
                epoch.MarkMutationStarting();
            }

            long versionBefore = MutationGateTestSupport.Version(roots);
            var service = new RepairService(new GenericFileSystem());

            Assert.Throws<InvalidOperationException>(() =>
                service.MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    index,
                    ownerChapterId: 7,
                    libraryRoots: roots
                )
            );

            Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
            Assert.Equal(before, File.ReadAllBytes(destination));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetDirectories(destDir));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WhenNoValidLibraryRoots_RefusesWithoutTouchingDestinationOrVersions()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-noroots-work-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-noroots-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            byte[] before = "stale bytes"u8.ToArray();
            File.WriteAllBytes(destination, before);
            File.WriteAllBytes(Path.Combine(workDir, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = workDir,
                HasMissingPages = false,
            };
            string?[] roots = [destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
            long versionBefore = MutationGateTestSupport.Version(roots);
            var service = new RepairService(new GenericFileSystem());
            IReadOnlyCollection<string?>?[] suppliedRootsCases =
            [
                null,
                new string?[] { null, "", "   " },
            ];

            foreach (IReadOnlyCollection<string?>? suppliedRoots in suppliedRootsCases)
            {
                InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
                    service.MergeRepairResults(
                        context,
                        destination,
                        Substitute.For<ILogger>(),
                        index,
                        ownerChapterId: 7,
                        libraryRoots: suppliedRoots
                    )
                );

                Assert.StartsWith("Refusing to publish repaired archive:", exception.Message);
                Assert.Contains("library mutation gate", exception.Message);
            }

            Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(destDir));
            Assert.Equal(before, File.ReadAllBytes(destination));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetDirectories(destDir));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WhenSnapshotIsMissingOrUnversioned_RefusesWithoutTouchingDestinationOrVersions()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-badindex-work-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-badindex-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            byte[] before = "stale bytes"u8.ToArray();
            File.WriteAllBytes(destination, before);
            File.WriteAllBytes(Path.Combine(workDir, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = workDir,
                HasMissingPages = false,
            };
            string?[] roots = [destDir];
            OriginalArchiveIndex unversioned = OriginalArchiveIndex.FromEntries(
                Array.Empty<OriginalArchiveEntry>()
            );
            long versionBefore = MutationGateTestSupport.Version(roots);
            var service = new RepairService(new GenericFileSystem());
            OriginalArchiveIndex?[] suppliedSnapshots = [null, unversioned];

            foreach (OriginalArchiveIndex? snapshot in suppliedSnapshots)
            {
                InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
                    service.MergeRepairResults(
                        context,
                        destination,
                        Substitute.For<ILogger>(),
                        snapshot,
                        ownerChapterId: 7,
                        libraryRoots: roots
                    )
                );

                Assert.Contains("original archive index", exception.Message);
            }

            Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(destDir));
            Assert.Equal(before, File.ReadAllBytes(destination));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetDirectories(destDir));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WithStaleIndex_ReloadsFreshIndexUnderHeldLibraryGate()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-reload-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-reload-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-reload-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-reload-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");
            File.WriteAllBytes(Path.Combine(upscaledRoot, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledRoot,
                HasMissingPages = false,
            };
            string?[] roots = [notUpscaledRoot, upscaledRoot, destDir];
            OriginalArchiveIndex stale = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                roots
            );
            using (LibraryMutationBatch epoch = LibraryArchiveMutationGate.AcquireBatch(roots))
            {
                epoch.MarkMutationStarting();
            }

            bool loaderCalledUnderGate = false;
            Func<OriginalArchiveIndex?> freshLoader = () =>
            {
                loaderCalledUnderGate =
                    LibraryArchiveMutationGate.ReferencesFor(notUpscaledRoot) >= 1
                    && LibraryArchiveMutationGate.ReferencesFor(upscaledRoot) >= 1
                    && LibraryArchiveMutationGate.ReferencesFor(destDir) >= 1;
                return ChapterMergeMutationTestSupport.VersionedIndex(
                    [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                    roots
                );
            };
            long versionBefore = MutationGateTestSupport.Version(roots);

            new RepairService(new GenericFileSystem()).MergeRepairResults(
                context,
                destination,
                Substitute.For<ILogger>(),
                stale,
                ownerChapterId: 7,
                libraryRoots: roots,
                freshOriginalsLoader: freshLoader
            );

            Assert.True(loaderCalledUnderGate);
            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
                MutationGateTestSupport.Version(roots)
            );
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WhenPublishFailsAfterFirstWrite_AdvancesVersionWhileReleasingGate()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-partial-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-partial-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-partial-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-partial-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            byte[] previousBytes = "previous upscaled archive"u8.ToArray();
            File.WriteAllBytes(destination, previousBytes);
            File.WriteAllBytes(Path.Combine(upscaledRoot, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledRoot,
                HasMissingPages = false,
            };
            string?[] roots = [notUpscaledRoot, upscaledRoot, destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                roots
            );
            var fileSystem = new HookedFileSystem
            {
                OnMove = (source, dest, _) =>
                {
                    if (
                        source.Contains(".repair.", StringComparison.Ordinal)
                        && string.Equals(dest, destination, StringComparison.Ordinal)
                    )
                    {
                        File.WriteAllBytes(dest, [9, 9, 9]);
                        File.Delete(source);
                        return true;
                    }

                    return false;
                },
            };
            long versionBefore = MutationGateTestSupport.Version(roots);

            Assert.Throws<IOException>(() =>
                new RepairService(fileSystem).MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    index,
                    ownerChapterId: 7,
                    libraryRoots: roots
                )
            );

            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
                MutationGateTestSupport.Version(roots)
            );
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(upscaledRoot));
            Assert.Equal(previousBytes, File.ReadAllBytes(destination));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_StagesRepairArchiveWithoutHoldingLibraryGate_ThenPublishesUnderIt()
    {
        // The expensive ZIP build runs under the chapter gate only; the library gate is acquired
        // afterwards for the short revalidate/mark/commit/publish window. While an external writer
        // holds the library gate, the staged sibling temp must appear (build done) without the
        // merge completing, and the chapter gate must be free — waiting for the library gate
        // never holds the chapter gate.
        string workDir = Directory.CreateTempSubdirectory("repair-staging-work-").FullName;
        string upscaledDir = Directory.CreateTempSubdirectory("repair-staging-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-staging-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");
            File.WriteAllBytes(Path.Combine(upscaledDir, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledDir,
                MissingPagesCbz = string.Empty,
                UpscaledMissingCbz = string.Empty,
                HasMissingPages = false,
            };
            string?[] roots = [destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
            long versionBefore = MutationGateTestSupport.Version(roots);
            var service = new RepairService(new GenericFileSystem());

            using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
                roots,
                TestContext.Current.CancellationToken
            );
            Task merge = Task.Run(
                () =>
                    service.MergeRepairResults(
                        context,
                        destination,
                        Substitute.For<ILogger>(),
                        index,
                        ownerChapterId: 7,
                        libraryRoots: roots
                    ),
                TestContext.Current.CancellationToken
            );

            await WaitForStagedBuildAsync(
                destDir,
                destination,
                TestContext.Current.CancellationToken
            );

            // The build finished while the external writer still holds the library gate: the
            // merge is parked on the library-gate wait and the destination is untouched.
            Assert.False(merge.IsCompleted);
            Assert.Equal("stale", File.ReadAllText(destination));

            held.Dispose();
            await merge.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
                MutationGateTestSupport.Version(roots)
            );
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(destDir));
            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(upscaledDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_WhenDestinationChangesDuringStaging_RefusesWithoutOverwriting()
    {
        // The destination fingerprint captured under the staging gate is revalidated under the
        // publish gates; a same-length rewrite that lands between staging and publishing must
        // fail closed instead of overwriting the concurrent writer's bytes with the staged
        // repair.
        string workDir = Directory.CreateTempSubdirectory("repair-swap-work-").FullName;
        string upscaledDir = Directory.CreateTempSubdirectory("repair-swap-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-swap-dest-").FullName;
        try
        {
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");
            File.WriteAllBytes(Path.Combine(upscaledDir, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = upscaledDir,
                MissingPagesCbz = string.Empty,
                UpscaledMissingCbz = string.Empty,
                HasMissingPages = false,
            };
            string?[] roots = [destDir];
            OriginalArchiveIndex index = ChapterMergeMutationTestSupport.VersionedIndex([], roots);
            long versionBefore = MutationGateTestSupport.Version(roots);
            var service = new RepairService(new GenericFileSystem());

            using LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
                roots,
                TestContext.Current.CancellationToken
            );
            Task merge = Task.Run(
                () =>
                    service.MergeRepairResults(
                        context,
                        destination,
                        Substitute.For<ILogger>(),
                        index,
                        ownerChapterId: 7,
                        libraryRoots: roots
                    ),
                TestContext.Current.CancellationToken
            );

            await WaitForStagedBuildAsync(
                destDir,
                destination,
                TestContext.Current.CancellationToken
            );

            // Same length, different bytes: the sampled fingerprint (not just the length) has to
            // catch the concurrent rewrite between staging and publishing.
            byte[] concurrentBytes = "OTHER"u8.ToArray();
            File.WriteAllBytes(destination, concurrentBytes);

            held.Dispose();
            IOException error = await Assert.ThrowsAsync<IOException>(async () => await merge);

            Assert.Contains("changed between staging and publishing", error.Message);
            // Refused before the mark: the externally written destination is preserved, no
            // version is published and the staged temp is reclaimed.
            Assert.Equal(concurrentBytes, File.ReadAllBytes(destination));
            Assert.Equal(versionBefore, MutationGateTestSupport.Version(roots));
            Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(destDir));
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(upscaledDir, recursive: true);
            Directory.Delete(destDir, recursive: true);
        }
    }

    /// <summary>
    ///     Waits until the staged sibling temp exists and the staging chapter gate has been
    ///     released — i.e. the build finished and the merge is now parked on the library-gate
    ///     wait — without timing sleeps.
    /// </summary>
    private static async Task WaitForStagedBuildAsync(
        string destDir,
        string destination,
        CancellationToken cancellationToken
    )
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if (
                Directory.GetFiles(destDir, "*.tmp").Length > 0
                && ChapterArchiveWriteGate.ReferencesFor(destination) == 0
            )
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }

        Assert.Fail("The staged repair archive was not observed while the library gate was held.");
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
