using System.Data.Common;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Services.ChapterMerging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    public void PrepareRepairContext_WithForcedStems_RemovesOldUpscaledFileAndKeepsUnrelatedPages()
    {
        // A forced re-upscaled page may exist in the upscaled archive under an older output
        // extension; the stale file must be removed from the extracted temp output before merging
        // so the merged archive cannot carry two entries for the same page. The live archives are
        // never touched by preparation.
        string sourceRoot = Directory.CreateTempSubdirectory("repair-forced-source-").FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-forced-upscaled-").FullName;
        try
        {
            string originalPath = Path.Combine(sourceRoot, "Chapter 1.cbz");
            string upscaledPath = Path.Combine(upscaledRoot, "Chapter 1.cbz");
            CreateCbz(
                originalPath,
                ("001.jpg", Encoding.UTF8.GetBytes("original 001")),
                ("002.jpg", Encoding.UTF8.GetBytes("original 002")),
                ("003.jpg", Encoding.UTF8.GetBytes("original 003"))
            );
            CreateCbz(
                upscaledPath,
                ("001.jpg", Encoding.UTF8.GetBytes("stale 001, old extension")),
                ("002.png", Encoding.UTF8.GetBytes("upscaled 002")),
                ("003.webp", Encoding.UTF8.GetBytes("upscaled 003"))
            );
            byte[] originalBytes = File.ReadAllBytes(originalPath);
            byte[] upscaledBytes = File.ReadAllBytes(upscaledPath);

            // The effective difference a forced repair passes in: the forced stem joins the
            // genuinely missing pages.
            var differences = new PageDifferenceResult(["001", "003"], []);
            var service = new RepairService(new GenericFileSystem());
            using RepairContext context = service.PrepareRepairContext(
                differences,
                originalPath,
                upscaledPath,
                Substitute.For<ILogger>(),
                prepareMissingPagesCbz: true,
                forcedReupscaleStems: ["001"]
            );

            // The stale 001.jpg is gone from the temp upscaled output; unrelated pages remain.
            Assert.Equal(
                ["002.png", "003.webp"],
                Directory
                    .GetFiles(context.UpscaledDirectory)
                    .Select(Path.GetFileName)
                    .OrderBy(name => name, StringComparer.Ordinal)
            );

            // The forced and missing pages were extracted from the source for upscaling.
            Assert.Equal(
                ["001.jpg", "003.jpg"],
                Directory
                    .GetFiles(Path.Combine(context.WorkDirectory, "missing"))
                    .Select(Path.GetFileName)
                    .OrderBy(name => name, StringComparer.Ordinal)
            );

            // Neither live archive was touched; the upscaled archive still holds the stale entry.
            Assert.Equal(originalBytes, File.ReadAllBytes(originalPath));
            Assert.Equal(upscaledBytes, File.ReadAllBytes(upscaledPath));
            using (ZipArchive upscaled = ZipFile.OpenRead(upscaledPath))
            {
                Assert.Contains(upscaled.Entries, entry => entry.Name == "001.jpg");
            }
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PrepareRepairContext_WithForcedStemAbsentFromUpscaled_DoesNotThrowOrRemovePages()
    {
        string sourceRoot = Directory
            .CreateTempSubdirectory("repair-forced-absent-source-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-forced-absent-upscaled-")
            .FullName;
        try
        {
            string originalPath = Path.Combine(sourceRoot, "Chapter 1.cbz");
            string upscaledPath = Path.Combine(upscaledRoot, "Chapter 1.cbz");
            CreateCbz(originalPath, ("001.jpg", Encoding.UTF8.GetBytes("original 001")));
            CreateCbz(upscaledPath, ("002.png", Encoding.UTF8.GetBytes("upscaled 002")));

            var differences = new PageDifferenceResult([], []);
            var service = new RepairService(new GenericFileSystem());
            using RepairContext context = service.PrepareRepairContext(
                differences,
                originalPath,
                upscaledPath,
                Substitute.For<ILogger>(),
                prepareMissingPagesCbz: true,
                forcedReupscaleStems: ["007"]
            );

            // Nothing matched, so the unrelated upscaled page survives and no error is raised.
            Assert.Equal(
                ["002.png"],
                Directory
                    .GetFiles(context.UpscaledDirectory)
                    .Select(Path.GetFileName)
                    .OrderBy(name => name, StringComparer.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(sourceRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
        }
    }

    private static void CreateCbz(string path, params (string Name, byte[] Content)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream entryStream = entry.Open();
            entryStream.Write(content);
        }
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
            int loaderCalls = 0;
            Func<OriginalArchiveIndex?> freshLoader = () =>
            {
                loaderCalls++;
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

            Assert.Equal(1, loaderCalls);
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
    public void MergeRepairResults_WithValidExactRootSnapshot_ReusesItWithoutCallingFreshLoader()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-reuse-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-reuse-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-reuse-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-reuse-dest-").FullName;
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
            OriginalArchiveIndex exactRootSnapshot = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                roots
            );
            long versionBefore = MutationGateTestSupport.Version(roots);
            int loaderCalls = 0;
            Func<OriginalArchiveIndex?> freshLoader = () =>
            {
                loaderCalls++;
                return ChapterMergeMutationTestSupport.VersionedIndex(
                    [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                    roots
                );
            };

            new RepairService(new GenericFileSystem()).MergeRepairResults(
                context,
                destination,
                Substitute.For<ILogger>(),
                exactRootSnapshot,
                ownerChapterId: 7,
                libraryRoots: roots,
                freshOriginalsLoader: freshLoader
            );

            Assert.Equal(0, loaderCalls);
            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
                MutationGateTestSupport.Version(roots)
            );
            foreach (string? root in roots)
            {
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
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
    public void MergeRepairResults_WithReversedRootOrder_ReusesSnapshotWithoutCallingFreshLoader()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-reversed-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-reversed-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-reversed-upscaled-")
            .FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-reversed-dest-").FullName;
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
            string?[] snapshotRoots = [notUpscaledRoot, upscaledRoot, destDir];
            string?[] libraryRoots = [destDir, upscaledRoot, notUpscaledRoot];
            OriginalArchiveIndex exactRootSnapshot = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                snapshotRoots
            );
            long versionBefore = MutationGateTestSupport.Version(snapshotRoots);
            int loaderCalls = 0;
            Func<OriginalArchiveIndex?> freshLoader = () =>
            {
                Interlocked.Increment(ref loaderCalls);
                throw new InvalidOperationException(
                    "the reversed-order exact-root snapshot must be reused without calling the fresh loader"
                );
            };

            new RepairService(new GenericFileSystem()).MergeRepairResults(
                context,
                destination,
                Substitute.For<ILogger>(),
                exactRootSnapshot,
                ownerChapterId: 7,
                libraryRoots: libraryRoots,
                freshOriginalsLoader: freshLoader
            );

            Assert.Equal(0, loaderCalls);
            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(snapshotRoots),
                MutationGateTestSupport.Version(snapshotRoots)
            );
            foreach (string? root in snapshotRoots)
            {
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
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
    public void MergeRepairResults_WithWiderRootSnapshotAndNoLoader_RefusesAndPreservesDestination()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-wider-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-wider-original-")
            .FullName;
        string upscaledRoot = Directory.CreateTempSubdirectory("repair-wider-upscaled-").FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-wider-dest-").FullName;
        string extraRoot = Directory.CreateTempSubdirectory("repair-wider-extra-").FullName;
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
            string?[] requiredRoots = [notUpscaledRoot, upscaledRoot, destDir];
            string?[] widerRoots = [notUpscaledRoot, upscaledRoot, destDir, extraRoot];
            OriginalArchiveIndex widerSnapshot = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                widerRoots
            );
            long versionBefore = MutationGateTestSupport.Version(requiredRoots);

            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
                new RepairService(new GenericFileSystem()).MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    widerSnapshot,
                    ownerChapterId: 7,
                    libraryRoots: requiredRoots
                )
            );

            Assert.Contains("original archive index", exception.Message);
            Assert.Equal(versionBefore, MutationGateTestSupport.Version(requiredRoots));
            foreach (string? root in widerRoots)
            {
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            Assert.Equal(before, File.ReadAllBytes(destination));
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
            Assert.Empty(Directory.GetDirectories(destDir));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            Directory.Delete(destDir, recursive: true);
            Directory.Delete(extraRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WithWiderRootSnapshot_ReloadsExactRootSnapshotUnderHeldGate()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-widerload-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-widerload-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-widerload-upscaled-")
            .FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-widerload-dest-").FullName;
        string extraRoot = Directory.CreateTempSubdirectory("repair-widerload-extra-").FullName;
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
            string?[] requiredRoots = [notUpscaledRoot, upscaledRoot, destDir];
            string?[] widerRoots = [notUpscaledRoot, upscaledRoot, destDir, extraRoot];
            OriginalArchiveIndex widerSnapshot = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                widerRoots
            );
            long versionBefore = MutationGateTestSupport.Version(requiredRoots);
            int loaderCalls = 0;
            bool loaderCalledUnderGate = false;
            Func<OriginalArchiveIndex?> freshLoader = () =>
            {
                loaderCalls++;
                loaderCalledUnderGate = requiredRoots.All(root =>
                    LibraryArchiveMutationGate.ReferencesFor(root) >= 1
                );
                return ChapterMergeMutationTestSupport.VersionedIndex(
                    [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                    requiredRoots
                );
            };

            new RepairService(new GenericFileSystem()).MergeRepairResults(
                context,
                destination,
                Substitute.For<ILogger>(),
                widerSnapshot,
                ownerChapterId: 7,
                libraryRoots: requiredRoots,
                freshOriginalsLoader: freshLoader
            );

            Assert.Equal(1, loaderCalls);
            Assert.True(loaderCalledUnderGate);
            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(requiredRoots),
                MutationGateTestSupport.Version(requiredRoots)
            );
            foreach (string? root in requiredRoots)
            {
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            Directory.Delete(destDir, recursive: true);
            Directory.Delete(extraRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void MergeRepairResults_WithWiderRootSnapshotAndWiderLoadedSnapshot_RefusesFailClosed()
    {
        string workDir = Directory.CreateTempSubdirectory("repair-widerbad-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-widerbad-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-widerbad-upscaled-")
            .FullName;
        string destDir = Directory.CreateTempSubdirectory("repair-widerbad-dest-").FullName;
        string extraRoot = Directory.CreateTempSubdirectory("repair-widerbad-extra-").FullName;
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
            string?[] requiredRoots = [notUpscaledRoot, upscaledRoot, destDir];
            string?[] widerRoots = [notUpscaledRoot, upscaledRoot, destDir, extraRoot];
            OriginalArchiveIndex widerSnapshot = ChapterMergeMutationTestSupport.VersionedIndex(
                [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                widerRoots
            );
            long versionBefore = MutationGateTestSupport.Version(requiredRoots);
            int loaderCalls = 0;
            bool loaderCalledUnderGate = false;
            Func<OriginalArchiveIndex?> freshLoader = () =>
            {
                loaderCalls++;
                loaderCalledUnderGate = requiredRoots.All(root =>
                    LibraryArchiveMutationGate.ReferencesFor(root) >= 1
                );
                return ChapterMergeMutationTestSupport.VersionedIndex(
                    [new OriginalArchiveEntry(1, Path.Combine(notUpscaledRoot, "Other.cbz"))],
                    widerRoots
                );
            };

            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
                new RepairService(new GenericFileSystem()).MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    widerSnapshot,
                    ownerChapterId: 7,
                    libraryRoots: requiredRoots,
                    freshOriginalsLoader: freshLoader
                )
            );

            Assert.Contains("original archive index", exception.Message);
            Assert.Equal(1, loaderCalls);
            Assert.True(loaderCalledUnderGate);
            Assert.Equal(versionBefore, MutationGateTestSupport.Version(requiredRoots));
            foreach (string? root in widerRoots)
            {
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            Assert.Equal(before, File.ReadAllBytes(destination));
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-backup-*"));
            Assert.Empty(Directory.GetFiles(destDir, ".miwu-staged-*"));
            Assert.Empty(Directory.GetDirectories(destDir));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
            Directory.Delete(destDir, recursive: true);
            Directory.Delete(extraRoot, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task MergeRepairResults_WithRealPreflightIndex_ReusesSnapshotWithoutLoadingAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string workDir = Directory.CreateTempSubdirectory("repair-sqlreuse-work-").FullName;
        string notUpscaledRoot = Directory
            .CreateTempSubdirectory("repair-sqlreuse-original-")
            .FullName;
        string upscaledRoot = Directory
            .CreateTempSubdirectory("repair-sqlreuse-upscaled-")
            .FullName;
        try
        {
            string pagesDir = Path.Combine(upscaledRoot, "pages");
            string destDir = Path.Combine(upscaledRoot, "dest");
            Directory.CreateDirectory(pagesDir);
            Directory.CreateDirectory(destDir);
            string destination = Path.Combine(destDir, "Chapter 1.cbz");
            File.WriteAllText(destination, "stale");
            File.WriteAllBytes(Path.Combine(pagesDir, "001.png"), [1, 2, 3]);
            var context = new RepairContext
            {
                WorkDirectory = workDir,
                UpscaledDirectory = pagesDir,
                HasMissingPages = false,
            };

            await using TestDatabase database = TestDatabaseFactory.Create();
            var interceptor = new IndexLoadCountingInterceptor();
            await using ApplicationDbContext db =
                MutationGateTestSupport.CreateContextWithInterceptor(database, interceptor);
            await db.Database.EnsureCreatedAsync(ct);

            string relativePath = Path.Combine("Series", "Ch1.cbz");
            var library = new Library
            {
                Name = "Library",
                NotUpscaledLibraryPath = notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            var manga = new Manga { PrimaryTitle = "Series", Library = library };
            var chapter = new Chapter
            {
                Manga = manga,
                FileName = "Ch1.cbz",
                RelativePath = relativePath,
            };
            manga.Chapters.Add(chapter);
            library.MangaSeries.Add(manga);
            db.Libraries.Add(library);
            await db.SaveChangesAsync(ct);
            string originalPath = Path.Combine(notUpscaledRoot, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
            await File.WriteAllTextAsync(originalPath, "original", ct);

            OriginalArchiveIndex preflight = await OriginalArchiveIndex.LoadForLibraryAsync(
                db,
                library,
                ct
            );
            Assert.True(interceptor.Count > 0);
            interceptor.Reset();

            string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
            long versionBefore = MutationGateTestSupport.Version(roots);
            int loaderCalls = 0;
            Func<OriginalArchiveIndex?> freshLoader = () =>
            {
                Interlocked.Increment(ref loaderCalls);
                return OriginalArchiveIndex
                    .LoadForLibraryAsync(db, library, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            };

            new RepairService(new GenericFileSystem()).MergeRepairResults(
                context,
                destination,
                Substitute.For<ILogger>(),
                preflight,
                ownerChapterId: chapter.Id,
                libraryRoots: roots,
                freshOriginalsLoader: freshLoader
            );

            Assert.Equal(0, loaderCalls);
            Assert.Equal(0, interceptor.Count);
            Assert.Equal(
                versionBefore + ChapterMergeMutationTestSupport.VersionIncrement(roots),
                MutationGateTestSupport.Version(roots)
            );
            foreach (string? root in roots)
            {
                Assert.Equal(0, LibraryArchiveMutationGate.ReferencesFor(root));
            }

            using var archive = ZipFile.OpenRead(destination);
            Assert.Contains(archive.Entries, e => e.Name == "001.png");
            Assert.Empty(Directory.GetFiles(destDir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
            Directory.Delete(notUpscaledRoot, recursive: true);
            Directory.Delete(upscaledRoot, recursive: true);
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

    /// <summary>
    ///     Counts the SQL query <see cref="OriginalArchiveIndex.LoadForLibraryAsync" /> issues for the
    ///     chapter rows, so a test can prove a republish reused its snapshot instead of reloading the
    ///     whole original-archive index.
    /// </summary>
    private sealed class IndexLoadCountingInterceptor : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            CountIndexLoad(command);
            return ValueTask.FromResult(result);
        }

        public override DbDataReader ReaderExecuted(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result
        )
        {
            CountIndexLoad(command);
            return result;
        }

        private void CountIndexLoad(DbCommand command)
        {
            if (IsChapterIndexProjection(command.CommandText))
            {
                Interlocked.Increment(ref _count);
            }
        }

        /// <summary>
        ///     Matches the chapter-index projection query regardless of provider quoting or
        ///     whitespace: SQLite quotes every identifier, PostgreSQL only quotes those that need it.
        ///     The exact four-column projection distinguishes it from full chapter entity queries.
        /// </summary>
        private static bool IsChapterIndexProjection(string commandText)
        {
            var builder = new StringBuilder(commandText.Length);
            bool pendingSpace = false;
            foreach (char character in commandText)
            {
                if (char.IsWhiteSpace(character))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }

                if (character is '"' or '`' or '[' or ']')
                {
                    continue;
                }

                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }

                builder.Append(char.ToLowerInvariant(character));
            }

            string normalized = builder.ToString();
            return ChapterIndexProjectionPattern.IsMatch(normalized)
                && normalized.Contains("join mangaseries", StringComparison.Ordinal)
                && normalized.Contains("libraryid", StringComparison.Ordinal);
        }

        private static readonly Regex ChapterIndexProjectionPattern = new(
            @"^select (?:[a-z_][a-z0-9_]*\.)?id, (?:[a-z_][a-z0-9_]*\.)?mangaid, (?:[a-z_][a-z0-9_]*\.)?relativepath, (?:[a-z_][a-z0-9_]*\.)?filename from (?:[a-z_][a-z0-9_]*\.)?chapters ",
            RegexOptions.CultureInvariant
        );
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
