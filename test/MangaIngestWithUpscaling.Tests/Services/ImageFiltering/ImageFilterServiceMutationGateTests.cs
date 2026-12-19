using System.IO.Compression;
using System.Security.Cryptography;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ImageFiltering;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ImageFiltering;

/// <summary>
/// Mutation-gate regression tests for the library-scoped image filter rewrite path: held batch
/// sharing without double publication, stale/unversioned snapshot refusal before writing, target
/// evaluation under the held gate, service-owned session publication, and no-op non-mutation.
/// </summary>
public class ImageFilterServiceMutationGateTests : IDisposable
{
    private static readonly byte[] BlockedBytes = [0xAA, 0xBB, 0xCC, 0xDD];
    private readonly string _tempDir;
    private readonly string _cbzPath;
    private readonly List<FilteredImage> _filters;

    public ImageFilterServiceMutationGateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"image-filter-gate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _cbzPath = Path.Combine(_tempDir, "chapter1.cbz");
        CreateCbz(
            _cbzPath,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        var library = new Library { Id = 1, Name = "Filter Library" };
        string filterHash = Convert.ToHexString(MD5.HashData(BlockedBytes)).ToLowerInvariant();
        _filters =
        [
            new FilteredImage
            {
                Library = library,
                OriginalFileName = "blocked.jpg",
                ContentHash = filterHash,
            },
        ];
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithHeldBatchAndUnversionedSnapshot_RefusesWithoutBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        long before = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        OriginalArchiveIndex unversioned = OriginalArchiveIndex.FromEntries([]);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        Originals = unversioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("versioned", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithHeldBatchAndStaleSnapshot_RefusesWithoutBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        OriginalArchiveIndex stale = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, _cbzPath)],
            isComplete: true,
            libraryRoots: roots
        );
        LibraryArchiveMutationGate.MarkLibraryMutated(roots);
        long afterBump = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        Originals = stale,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("predates", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(afterBump, MutationGateTestSupport.Version(_tempDir));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(afterBump, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithHeldBatchAndValidSnapshot_SharesBatchWithoutDoublePublish()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, _cbzPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(_tempDir);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(1, result.FilteredCount);
            Assert.Empty(result.ErrorMessages);
            Assert.Equal(["keep.jpg"], ReadEntryNames(_cbzPath));
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
            Assert.True(versioned.IsStale);
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(before + 1, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithHeldBatchAndConflictingOriginalPath_RefusesWithoutBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        OriginalArchiveIndex conflicting = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, _cbzPath), new OriginalArchiveEntry(2, _cbzPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        Originals = conflicting,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("original archive", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithHeldBatchAndNewlyPlacedTarget_SharesBatchKeepsSnapshotAndHonoursOuterPermit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(_tempDir);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            using IDisposable outerGate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [_cbzPath],
                ct
            );
            using IDisposable outerPermit = ArchiveMutationPermit.CreateScope([_cbzPath]);
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 0,
                        OriginalIsNewlyPlaced = true,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(1, result.FilteredCount);
            Assert.Empty(result.ErrorMessages);
            Assert.Equal(["keep.jpg"], ReadEntryNames(_cbzPath));
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
            Assert.Null(versioned.GetMutationStaleReason());
            ArchiveDecision followUp = versioned.Evaluate(
                Path.Combine(_tempDir, "other-original.cbz"),
                ownerChapterId: 0,
                operationTargetsOwnOriginal: false,
                NullLogger.Instance
            );
            Assert.Equal(ArchiveMutationDecision.Proceed, followUp.Action);
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(before + 1, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithNewlyPlacedTargetConflictingWithRecordedOriginal_RefusesWithoutBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        OriginalArchiveIndex conflicting = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(2, _cbzPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        Originals = conflicting,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 0,
                        OriginalIsNewlyPlaced = true,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("chapter 2", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            Assert.False(conflicting.IsStale);
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithRecordedOriginalAndOwnerChapterIdZero_RefusesWithoutBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, _cbzPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 0,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("positive owner chapter id", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithoutHeldBatch_LoadsUnderLibraryGateAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        long before = MutationGateTestSupport.Version(_tempDir);
        int referencesDuringLoad = -1;
        int loaderCalls = 0;
        ImageFilterService service = CreateService(new GenericFileSystem());

        ImageFilterResult result = await service
            .ApplyFiltersToChapterAsync(
                _cbzPath,
                null,
                _filters,
                new ImageFilterLibraryMutationScope
                {
                    LibraryRoots = roots,
                    OwnerChapterId = 1,
                    FreshOriginalsLoader = loaderCt =>
                    {
                        loaderCalls++;
                        referencesDuringLoad = LibraryArchiveMutationGate.ReferencesFor(_tempDir);
                        return Task.FromResult(
                            OriginalArchiveIndex.FromEntries(
                                [new OriginalArchiveEntry(1, _cbzPath)],
                                isComplete: true,
                                libraryRoots: roots
                            )
                        );
                    },
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(1, loaderCalls);
        Assert.True(referencesDuringLoad >= 1);
        Assert.Equal(1, result.FilteredCount);
        Assert.Equal(["keep.jpg"], ReadEntryNames(_cbzPath));
        Assert.Equal(before + 1, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
        AssertNoTempSiblings();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WhenPublishFailsAfterMark_StillPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        long before = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        ImageFilterService service = CreateService(new FailingMoveFileSystem());

        ImageFilterResult result = await service
            .ApplyFiltersToChapterAsync(
                _cbzPath,
                null,
                _filters,
                new ImageFilterLibraryMutationScope
                {
                    LibraryRoots = roots,
                    OwnerChapterId = 1,
                    FreshOriginalsLoader = _ =>
                        Task.FromResult(
                            OriginalArchiveIndex.FromEntries(
                                [new OriginalArchiveEntry(1, _cbzPath)],
                                isComplete: true,
                                libraryRoots: roots
                            )
                        ),
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, result.FilteredCount);
        Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
        // The mutation was marked before the library replacement write; the failed publish still
        // publishes the mutation version while the session's gate is held on dispose.
        Assert.Equal(before + 1, MutationGateTestSupport.Version(_tempDir));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
        AssertNoTempSiblings();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WhenNoImageMatches_DoesNotTakeGateOrLoadIndexOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        CreateCbz(
            _cbzPath,
            ("other.jpg", CreateValidImageBytes(variant: 2)),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        long before = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeBytes = File.ReadAllBytes(_cbzPath);
        int loaderCalls = 0;
        ImageFilterService service = CreateService(new GenericFileSystem());

        ImageFilterResult result = await service
            .ApplyFiltersToChapterAsync(
                _cbzPath,
                null,
                _filters,
                new ImageFilterLibraryMutationScope
                {
                    LibraryRoots = roots,
                    OwnerChapterId = 1,
                    FreshOriginalsLoader = _ =>
                    {
                        loaderCalls++;
                        return Task.FromResult(OriginalArchiveIndex.FromEntries([]));
                    },
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, loaderCalls);
        Assert.Equal(0, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);
        Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
        Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(_tempDir));
        AssertNoTempSiblings();
    }

    private static ImageFilterService CreateService(IFileSystem fileSystem) =>
        new(
            NullLogger<ImageFilterService>.Instance,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            fileSystem
        );

    private static byte[] CreateValidImageBytes(int variant)
    {
        using Image image = Image.Black(8, 8) + (variant == 0 ? 100 : 180 - variant * 10);
        return image.JpegsaveBuffer();
    }

    private static void CreateCbz(string path, params (string Name, byte[] Data)[] entries)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }
    }

    private static string[] ReadEntryNames(string cbzPath)
    {
        using ZipArchive archive = ZipFile.OpenRead(cbzPath);
        return archive
            .Entries.Select(e => e.FullName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private void AssertNoTempSiblings()
    {
        string[] strays = Directory
            .EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".tmp", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(strays);
    }

    private sealed class FailingMoveFileSystem : IFileSystem
    {
        private readonly GenericFileSystem _inner = new();

        public void Move(string sourceFileName, string destFileName) =>
            throw new IOException($"simulated publish failure for {destFileName}");

        public void Move(string sourceFileName, string destFileName, bool overwrite) =>
            throw new IOException($"simulated publish failure for {destFileName}");

        public void CreateDirectory(string path) => _inner.CreateDirectory(path);

        public void ApplyPermissions(string path) => _inner.ApplyPermissions(path);

        public bool FileExists(string path) => _inner.FileExists(path);
    }
}
