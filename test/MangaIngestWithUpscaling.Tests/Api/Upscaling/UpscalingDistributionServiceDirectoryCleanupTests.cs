using MangaIngestWithUpscaling.Api.Upscaling;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Testing;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Api.Upscaling;

/// <summary>
///     Pins the gated cleanup contract for destination directories created by the page assembly path:
///     a directory under a configured library root is removed only while still empty and under a
///     marked library mutation batch, advancing the mutation version only when something is removed;
///     directories outside every configured root are plain scratch.
/// </summary>
public sealed class UpscalingDistributionServiceDirectoryCleanupTests : IAsyncDisposable
{
    private readonly string _root;

    public UpscalingDistributionServiceDirectoryCleanupTests()
    {
        _root = Directory.CreateTempSubdirectory("destination-cleanup-").FullName;
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EmptyDirectoryUnderConfiguredRoot_WaitsForHeldBatchThenRemovesDirectoryAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "waiting",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string destinationDirectory = Path.Combine(upscaledRoot, "Series", "Chapter 1");
        Directory.CreateDirectory(destinationDirectory);

        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);
        int expectedIncrement = LibraryArchiveMutationGate
            .GetGateKeysForRoots([notUpscaledRoot, upscaledRoot])
            .Count;
        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notUpscaledRoot, upscaledRoot],
            ct
        );
        Task cleanupTask;
        try
        {
            cleanupTask = Task.Run(
                () =>
                    UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
                        library,
                        destinationDirectory,
                        NullLogger.Instance
                    ),
                ct
            );
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(notUpscaledRoot, expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.False(cleanupTask.IsCompleted);
            Assert.True(Directory.Exists(destinationDirectory));
            Assert.Equal(
                versionBefore,
                MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot)
            );
        }
        finally
        {
            await held.DisposeAsync();
        }

        await cleanupTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.False(Directory.Exists(destinationDirectory));
        Assert.Equal(
            versionBefore + expectedIncrement,
            MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot)
        );
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OccupiedDirectoryUnderConfiguredRoot_IsPreservedWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "occupied",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string destinationDirectory = Path.Combine(upscaledRoot, "Series", "Chapter 1");
        Directory.CreateDirectory(destinationDirectory);
        string existingFile = Path.Combine(destinationDirectory, "chapter.cbz");
        await File.WriteAllTextAsync(existingFile, "content", ct);
        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);

        await UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
            library,
            destinationDirectory,
            NullLogger.Instance
        );

        Assert.True(Directory.Exists(destinationDirectory));
        Assert.True(File.Exists(existingFile));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EmptyDirectoryPopulatedWhileWaitingForHeldBatch_IsPreservedWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "populated-while-waiting",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string destinationDirectory = Path.Combine(upscaledRoot, "Series", "Chapter 1");
        Directory.CreateDirectory(destinationDirectory);
        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);

        LibraryMutationBatch held = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [notUpscaledRoot, upscaledRoot],
            ct
        );
        Task cleanupTask;
        try
        {
            cleanupTask = Task.Run(
                () =>
                    UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
                        library,
                        destinationDirectory,
                        NullLogger.Instance
                    ),
                ct
            );
            await LibraryArchiveMutationGate
                .WaitForReferencesAtLeastAsync(notUpscaledRoot, expected: 2, ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);

            string concurrentFile = Path.Combine(destinationDirectory, "concurrent.cbz");
            await File.WriteAllTextAsync(concurrentFile, "concurrent", ct);
        }
        finally
        {
            await held.DisposeAsync();
        }

        await cleanupTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(Directory.Exists(destinationDirectory));
        Assert.True(File.Exists(Path.Combine(destinationDirectory, "concurrent.cbz")));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DirectoryWithSafetyArtifactUnderConfiguredRoot_IsPreservedWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "safety-artifact",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string destinationDirectory = Path.Combine(upscaledRoot, "Series", "Chapter 1");
        Directory.CreateDirectory(destinationDirectory);
        string artifact = Path.Combine(
            destinationDirectory,
            $"{TempSiblingPath.StagedSafetyPrefix}0123456789abcdef0123456789abcdef.cbz"
        );
        await File.WriteAllTextAsync(artifact, "staged", ct);
        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);

        await UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
            library,
            destinationDirectory,
            NullLogger.Instance
        );

        Assert.True(Directory.Exists(destinationDirectory));
        Assert.True(File.Exists(artifact));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MissingDirectoryUnderConfiguredRoot_IsNoOpWithoutVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "missing",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string destinationDirectory = Path.Combine(upscaledRoot, "Series", "Missing");
        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);

        await UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
            library,
            destinationDirectory,
            NullLogger.Instance
        );

        Assert.False(Directory.Exists(destinationDirectory));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EmptyDirectoryOutsideConfiguredRoots_IsRemovedAsScratchWithoutLibraryVersionBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Library library = CreateLibrary(
            "scratch",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string destinationDirectory = Path.Combine(_root, "scratch-only", "created");
        Directory.CreateDirectory(destinationDirectory);
        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);

        await UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
            library,
            destinationDirectory,
            NullLogger.Instance
        );

        Assert.False(Directory.Exists(destinationDirectory));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DestinationEqualToConfiguredRoot_IsPreservedWithoutVersionBump()
    {
        Library library = CreateLibrary(
            "destination-equals-root",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);

        await UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
            library,
            upscaledRoot,
            NullLogger.Instance
        );

        Assert.True(Directory.Exists(upscaledRoot));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DestinationAliasingConfiguredRoot_IsPreservedWithoutVersionBump()
    {
        Library library = CreateLibrary(
            "destination-alias-root",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string alias = Path.Combine(_root, "destination-alias-root", "upscaled-alias");
        try
        {
            Directory.CreateSymbolicLink(alias, upscaledRoot);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);

        await UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
            library,
            alias,
            NullLogger.Instance
        );

        Assert.True(Directory.Exists(upscaledRoot));
        Assert.NotNull(new DirectoryInfo(alias).LinkTarget);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DeletionFailureAfterPrecheck_IsNoOpWithoutVersionBump()
    {
        Library library = CreateLibrary(
            "deletion-failure",
            out string notUpscaledRoot,
            out string upscaledRoot
        );
        string destinationDirectory = Path.Combine(upscaledRoot, "Series", "Chapter 1");
        Directory.CreateDirectory(destinationDirectory);
        long versionBefore = MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot);
        Action<string>? previous = InternalTestSeams.BeforeDirectoryDelete;
        InternalTestSeams.BeforeDirectoryDelete = path =>
        {
            if (string.Equals(path, destinationDirectory, StringComparison.Ordinal))
            {
                throw new IOException("injected destination directory deletion failure");
            }
        };
        try
        {
            await UpscalingDistributionService.CleanupCreatedDestinationDirectoryAsync(
                library,
                destinationDirectory,
                NullLogger.Instance
            );

            Assert.True(Directory.Exists(destinationDirectory));
            Assert.Equal(
                versionBefore,
                MutationGateTestSupport.Version(notUpscaledRoot, upscaledRoot)
            );
            Assert.False(LibraryArchiveMutationGate.IsTracked(notUpscaledRoot));
            Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
        }
        finally
        {
            InternalTestSeams.BeforeDirectoryDelete = previous;
        }
    }

    private Library CreateLibrary(
        string caseName,
        out string notUpscaledRoot,
        out string upscaledRoot
    )
    {
        string caseRoot = Path.Combine(_root, caseName);
        // The not-upscaled root name sorts before the upscaled root so the cleanup helper's sorted
        // gate acquisition waits on that root first, making the deterministic waiter check explicit.
        notUpscaledRoot = Path.Combine(caseRoot, "a-original");
        upscaledRoot = Path.Combine(caseRoot, "b-upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);
        return new Library
        {
            Name = "Library",
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
    }
}
