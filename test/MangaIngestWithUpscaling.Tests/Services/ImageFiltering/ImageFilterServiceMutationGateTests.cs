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
                        OriginalLibraryRoots = roots,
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
                        OriginalLibraryRoots = roots,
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
                        OriginalLibraryRoots = roots,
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
                        OriginalLibraryRoots = roots,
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
                        OriginalLibraryRoots = roots,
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
                        OriginalLibraryRoots = roots,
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
                        OriginalLibraryRoots = roots,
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
                    OriginalLibraryRoots = roots,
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
                    OriginalLibraryRoots = roots,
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
                    OriginalLibraryRoots = roots,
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithScopeRootsNotCoveringOriginalPath_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string otherRoot = Path.Combine(_tempDir, "library-root");
        Directory.CreateDirectory(otherRoot);
        string?[] roots = [otherRoot];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, _cbzPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(otherRoot);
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
                        OriginalLibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("not strictly under", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(otherRoot));
            Assert.Equal(beforeBytes, File.ReadAllBytes(_cbzPath));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(before, MutationGateTestSupport.Version(otherRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(otherRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithUpscaledPathOutsideRoleRoot_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Path.Combine(_tempDir, "original-root");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled-root");
        string uncoveredRoot = Path.Combine(_tempDir, "other-root");
        Directory.CreateDirectory(originalRoot);
        Directory.CreateDirectory(upscaledRoot);
        Directory.CreateDirectory(uncoveredRoot);
        string originalPath = Path.Combine(originalRoot, "chapter1.cbz");
        string upscaledPath = Path.Combine(uncoveredRoot, "chapter1.cbz");
        CreateCbz(
            originalPath,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        CreateCbz(
            upscaledPath,
            ("blocked.png", BlockedBytes),
            ("keep.png", CreateValidImageBytes(variant: 2))
        );
        string?[] roots = [originalRoot, upscaledRoot];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, originalPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long beforeOriginal = MutationGateTestSupport.Version(originalRoot);
        long beforeUpscaled = MutationGateTestSupport.Version(upscaledRoot);
        byte[] beforeOriginalBytes = File.ReadAllBytes(originalPath);
        byte[] beforeUpscaledBytes = File.ReadAllBytes(upscaledPath);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    originalPath,
                    upscaledPath,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        OriginalLibraryRoots = [originalRoot],
                        UpscaledLibraryRoots = [upscaledRoot],
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("upscaled archive", StringComparison.OrdinalIgnoreCase)
                && message.Contains("not strictly under", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeOriginal, MutationGateTestSupport.Version(originalRoot));
            Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(upscaledRoot));
            Assert.Equal(beforeOriginalBytes, File.ReadAllBytes(originalPath));
            Assert.Equal(beforeUpscaledBytes, File.ReadAllBytes(upscaledPath));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.Equal(beforeOriginal, MutationGateTestSupport.Version(originalRoot));
        Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(originalRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithScopeMissingUpscaledRoleRoot_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string?[] roots = [_tempDir];
        string upscaledRoot = Path.Combine(_tempDir, "upscaled");
        Directory.CreateDirectory(upscaledRoot);
        string upscaledPath = Path.Combine(upscaledRoot, "chapter1.cbz");
        CreateCbz(
            upscaledPath,
            ("blocked.png", BlockedBytes),
            ("keep.png", CreateValidImageBytes(variant: 2))
        );
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, _cbzPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(_tempDir);
        byte[] beforeOriginalBytes = File.ReadAllBytes(_cbzPath);
        byte[] beforeUpscaledBytes = File.ReadAllBytes(upscaledPath);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    _cbzPath,
                    upscaledPath,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        OriginalLibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("no upscaled library root", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(_tempDir));
            Assert.Equal(beforeOriginalBytes, File.ReadAllBytes(_cbzPath));
            Assert.Equal(beforeUpscaledBytes, File.ReadAllBytes(upscaledPath));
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
    public async Task ApplyFiltersToChapterAsync_WithMatchingRoleRootsForBothArchives_Succeeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string originalRoot = Path.Combine(_tempDir, "original-root");
        string upscaledRoot = Path.Combine(_tempDir, "upscaled-root");
        Directory.CreateDirectory(originalRoot);
        Directory.CreateDirectory(upscaledRoot);
        string originalPath = Path.Combine(originalRoot, "chapter1.cbz");
        string upscaledPath = Path.Combine(upscaledRoot, "chapter1.cbz");
        CreateCbz(
            originalPath,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        CreateCbz(
            upscaledPath,
            ("blocked.png", BlockedBytes),
            ("keep.png", CreateValidImageBytes(variant: 2))
        );
        string?[] roots = [originalRoot, upscaledRoot];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, originalPath)],
            isComplete: true,
            libraryRoots: roots
        );
        long beforeOriginal = MutationGateTestSupport.Version(originalRoot);
        long beforeUpscaled = MutationGateTestSupport.Version(upscaledRoot);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    originalPath,
                    upscaledPath,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        OriginalLibraryRoots = [originalRoot],
                        UpscaledLibraryRoots = [upscaledRoot],
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(1, result.FilteredCount);
            Assert.Empty(result.ErrorMessages);
            Assert.Equal(["keep.jpg"], ReadEntryNames(originalPath));
            Assert.Equal(["keep.png"], ReadEntryNames(upscaledPath));
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeOriginal, MutationGateTestSupport.Version(originalRoot));
            Assert.Equal(beforeUpscaled, MutationGateTestSupport.Version(upscaledRoot));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        Assert.Equal(beforeOriginal + 1, MutationGateTestSupport.Version(originalRoot));
        Assert.Equal(beforeUpscaled + 1, MutationGateTestSupport.Version(upscaledRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(originalRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(upscaledRoot));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithHeldBatchMissingRoleRoot_RefusesWithoutBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string rootA = Path.Combine(_tempDir, "root-a");
        string rootB = Path.Combine(_tempDir, "root-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);
        string originalPath = Path.Combine(rootA, "chapter1.cbz");
        CreateCbz(
            originalPath,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        string?[] scopeRoots = [rootA, rootB];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, originalPath)],
            isComplete: true,
            libraryRoots: scopeRoots
        );
        long beforeA = MutationGateTestSupport.Version(rootA);
        long beforeB = MutationGateTestSupport.Version(rootB);
        byte[] beforeBytes = File.ReadAllBytes(originalPath);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
            [rootA],
            ct
        );
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    originalPath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = scopeRoots,
                        OriginalLibraryRoots = [rootA],
                        UpscaledLibraryRoots = [rootB],
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("does not cover", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(beforeA, MutationGateTestSupport.Version(rootA));
            Assert.Equal(beforeB, MutationGateTestSupport.Version(rootB));
            Assert.Equal(beforeBytes, File.ReadAllBytes(originalPath));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.Equal(beforeA, MutationGateTestSupport.Version(rootA));
        Assert.Equal(beforeB, MutationGateTestSupport.Version(rootB));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootA));
        Assert.False(LibraryArchiveMutationGate.IsTracked(rootB));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithScratchScopePathInsideLibraryRoot_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        Directory.CreateDirectory(root);
        string cbzPath = Path.Combine(root, "chapter1.cbz");
        CreateCbz(
            cbzPath,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        long before = MutationGateTestSupport.Version(root);
        byte[] beforeBytes = File.ReadAllBytes(cbzPath);
        ImageFilterService service = CreateService(new GenericFileSystem());

        ImageFilterResult result = await service
            .ApplyFiltersToChapterAsync(
                cbzPath,
                null,
                _filters,
                new ImageFilterLibraryMutationScope
                {
                    Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                    LibraryRoots = [root],
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, result.FilteredCount);
        Assert.Contains(result.ErrorMessages, message =>
            message.Contains("lies inside library root", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.Equal(beforeBytes, File.ReadAllBytes(cbzPath));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_WithScratchScopePathOutsideLibraryRoots_RewritesWithoutGateOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string scratchDir = Path.Combine(_tempDir, "ingest-scratch");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(scratchDir);
        string cbzPath = Path.Combine(scratchDir, "chapter1.cbz");
        CreateCbz(
            cbzPath,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        long before = MutationGateTestSupport.Version(root);
        ImageFilterService service = CreateService(new GenericFileSystem());

        ImageFilterResult result = await service
            .ApplyFiltersToChapterAsync(
                cbzPath,
                null,
                _filters,
                new ImageFilterLibraryMutationScope
                {
                    Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                    LibraryRoots = [root],
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(1, result.FilteredCount);
        Assert.Empty(result.ErrorMessages);
        Assert.Equal(["keep.jpg"], ReadEntryNames(cbzPath));
        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        AssertNoTempSiblings();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_LibraryMode_SymlinkLexicallyOutsideRootResolvingInside_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string outside = Path.Combine(_tempDir, "outside-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string realInside = Path.Combine(root, "chapter1.cbz");
        string linkOutside = Path.Combine(outside, "chapter1-link.cbz");
        CreateCbz(
            realInside,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        CreateSymlinkOrSkip(linkOutside, realInside, directory: false);
        byte[] beforeBytes = File.ReadAllBytes(realInside);
        string?[] roots = [root];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(roots);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    linkOutside,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        OriginalLibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 0,
                        OriginalIsNewlyPlaced = true,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("original archive", StringComparison.OrdinalIgnoreCase)
                && message.Contains("not strictly under", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(realInside));
            Assert.Equal(realInside, new FileInfo(linkOutside).LinkTarget);
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(before, MutationGateTestSupport.Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_LibraryMode_SymlinkLexicallyInsideRootResolvingOutside_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string outside = Path.Combine(_tempDir, "outside-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string realOutside = Path.Combine(outside, "chapter1.cbz");
        string linkInside = Path.Combine(root, "chapter1-link.cbz");
        CreateCbz(
            realOutside,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        CreateSymlinkOrSkip(linkInside, realOutside, directory: false);
        byte[] beforeBytes = File.ReadAllBytes(realOutside);
        string?[] roots = [root];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(roots);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    linkInside,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        OriginalLibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 0,
                        OriginalIsNewlyPlaced = true,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(0, result.FilteredCount);
            Assert.Contains(result.ErrorMessages, message =>
                message.Contains("original archive", StringComparison.OrdinalIgnoreCase)
                && message.Contains("not strictly under", StringComparison.OrdinalIgnoreCase)
            );
            Assert.False(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(roots));
            Assert.Equal(beforeBytes, File.ReadAllBytes(realOutside));
            Assert.Equal(realOutside, new FileInfo(linkInside).LinkTarget);
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.False(batch.MutationVersionPublished);
        Assert.Equal(before, MutationGateTestSupport.Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_ScratchMode_SymlinkLexicallyInsideRootResolvingOutside_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string outside = Path.Combine(_tempDir, "outside-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string realOutside = Path.Combine(outside, "chapter1.cbz");
        string linkInside = Path.Combine(root, "chapter1-link.cbz");
        CreateCbz(
            realOutside,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        CreateSymlinkOrSkip(linkInside, realOutside, directory: false);
        byte[] beforeBytes = File.ReadAllBytes(realOutside);
        long before = MutationGateTestSupport.Version(root);
        ImageFilterService service = CreateService(new GenericFileSystem());

        ImageFilterResult result = await service
            .ApplyFiltersToChapterAsync(
                linkInside,
                null,
                _filters,
                new ImageFilterLibraryMutationScope
                {
                    Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                    LibraryRoots = [root],
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, result.FilteredCount);
        Assert.Contains(result.ErrorMessages, message =>
            message.Contains("lies inside library root", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(beforeBytes, File.ReadAllBytes(realOutside));
        Assert.Equal(realOutside, new FileInfo(linkInside).LinkTarget);
        AssertNoTempSiblings();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_ScratchMode_SymlinkLexicallyOutsideRootResolvingInside_RefusesWithoutWriteOrBump()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string root = Path.Combine(_tempDir, "library-root");
        string outside = Path.Combine(_tempDir, "outside-root");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string realInside = Path.Combine(root, "chapter1.cbz");
        string linkOutside = Path.Combine(outside, "chapter1-link.cbz");
        CreateCbz(
            realInside,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        CreateSymlinkOrSkip(linkOutside, realInside, directory: false);
        byte[] beforeBytes = File.ReadAllBytes(realInside);
        long before = MutationGateTestSupport.Version(root);
        ImageFilterService service = CreateService(new GenericFileSystem());

        ImageFilterResult result = await service
            .ApplyFiltersToChapterAsync(
                linkOutside,
                null,
                _filters,
                new ImageFilterLibraryMutationScope
                {
                    Mode = ImageFilterMutationScopeMode.ScratchOutsideLibraryRoots,
                    LibraryRoots = [root],
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, result.FilteredCount);
        Assert.Contains(result.ErrorMessages, message =>
            message.Contains("lies inside library root", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(before, MutationGateTestSupport.Version(root));
        Assert.False(LibraryArchiveMutationGate.IsTracked(root));
        Assert.Equal(beforeBytes, File.ReadAllBytes(realInside));
        Assert.Equal(realInside, new FileInfo(linkOutside).LinkTarget);
        AssertNoTempSiblings();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyFiltersToChapterAsync_LibraryMode_WithSymlinkedRootAlias_RewritesAliasPathAndPublishesVersion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string realRoot = Path.Combine(_tempDir, "real-root");
        string aliasRoot = Path.Combine(_tempDir, "alias-root");
        Directory.CreateDirectory(realRoot);
        CreateSymlinkOrSkip(aliasRoot, realRoot, directory: true);
        string archivePath = Path.Combine(aliasRoot, "chapter1.cbz");
        CreateCbz(
            archivePath,
            ("blocked.jpg", BlockedBytes),
            ("keep.jpg", CreateValidImageBytes(variant: 1))
        );
        string?[] roots = [aliasRoot];
        OriginalArchiveIndex versioned = OriginalArchiveIndex.FromEntries(
            [new OriginalArchiveEntry(1, archivePath)],
            isComplete: true,
            libraryRoots: roots
        );
        long before = MutationGateTestSupport.Version(roots);
        ImageFilterService service = CreateService(new GenericFileSystem());
        LibraryMutationBatch batch = await LibraryArchiveMutationGate.AcquireBatchAsync(roots, ct);
        try
        {
            ImageFilterResult result = await service
                .ApplyFiltersToChapterAsync(
                    archivePath,
                    null,
                    _filters,
                    new ImageFilterLibraryMutationScope
                    {
                        LibraryRoots = roots,
                        OriginalLibraryRoots = roots,
                        Originals = versioned,
                        HeldLibraryMutationBatch = batch,
                        OwnerChapterId = 1,
                    },
                    ct
                )
                .WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(1, result.FilteredCount);
            Assert.Empty(result.ErrorMessages);
            Assert.Equal(["keep.jpg"], ReadEntryNames(archivePath));
            Assert.True(batch.MutationStarted);
            Assert.False(batch.MutationVersionPublished);
            Assert.Equal(before, MutationGateTestSupport.Version(roots));
            AssertNoTempSiblings();
        }
        finally
        {
            batch.Dispose();
        }

        Assert.True(batch.MutationVersionPublished);
        // The held alias root covers both its lexical alias key and resolved physical key.
        Assert.Equal(before + 2, MutationGateTestSupport.Version(roots));
        Assert.False(LibraryArchiveMutationGate.IsTracked(realRoot));
        Assert.False(LibraryArchiveMutationGate.IsTracked(aliasRoot));
    }

    private static ImageFilterService CreateService(IFileSystem fileSystem) =>
        new(
            NullLogger<ImageFilterService>.Instance,
            Substitute.For<IStringLocalizer<ImageFilterService>>(),
            fileSystem
        );

    private static void CreateSymlinkOrSkip(string linkPath, string targetPath, bool directory)
    {
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
            }
            else
            {
                File.CreateSymbolicLink(linkPath, targetPath);
            }
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or PlatformNotSupportedException
                        or System.Security.SecurityException
            )
        {
            Assert.Skip($"Symbolic links are not supported in this environment: {ex.Message}");
        }
    }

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
