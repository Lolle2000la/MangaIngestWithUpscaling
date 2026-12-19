using System.IO.Compression;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.RepairServices;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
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
            var service = new RepairService(new GenericFileSystem());
            using IDisposable held = await ChapterArchiveWriteGate.AcquireAsync(
                destination,
                TestContext.Current.CancellationToken
            );

            Task merge = Task.Run(
                () => service.MergeRepairResults(context, destination, Substitute.For<ILogger>()),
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

            new RepairService(new GenericFileSystem()).MergeRepairResults(
                context,
                destination,
                Substitute.For<ILogger>()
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
            OriginalArchiveIndex protectedOriginals = OriginalArchiveIndex.FromEntries([
                new OriginalArchiveEntry(ChapterId: 42, Path: otherOriginal),
            ]);
            var service = new RepairService(new GenericFileSystem());

            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
                service.MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    protectedOriginals,
                    ownerChapterId: 7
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
            var service = new RepairService(fileSystem);

            IOException exception = Assert.Throws<IOException>(() =>
                service.MergeRepairResults(
                    context,
                    destination,
                    Substitute.For<ILogger>(),
                    OriginalArchiveIndex.FromEntries(Array.Empty<OriginalArchiveEntry>()),
                    ownerChapterId: 7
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
