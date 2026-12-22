using System.IO.Compression;
using System.Text;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MangaIngestWithUpscaling.Tests.Helpers;

/// <summary>
///     Codifies the sampled fingerprint threat boundary of the archive mutation probe: the probe
///     covers file length, last-write/creation timestamps and SHA-256 of a head+tail sample
///     (first 4 KiB + last 4 KiB, at most 8 KiB total). It is a cooperative in-process mutation
///     check, not full-file hashing: a same-length, same-timestamp change outside the sampled
///     head/tail is intentionally undetected.
/// </summary>
public class SampledFingerprintBoundaryTests : IDisposable
{
    private readonly MetadataHandlingService _metadata;
    private readonly string _tempDir;

    public SampledFingerprintBoundaryTests()
    {
        _metadata = new MetadataHandlingService(
            NullLogger<MetadataHandlingService>.Instance,
            new GenericFileSystem()
        );
        _tempDir = Directory.CreateTempSubdirectory("sampled-fingerprint-test-").FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatch_HeadByteChangeSameLengthAndTimestamp_FailsClosed()
    {
        string path = CreateLargeCbz(
            "HeadFlip/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        long lengthBefore = new FileInfo(path).Length;
        Assert.True(lengthBefore > 8192, "the archive must exceed the 8 KiB sample window");
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        var service = new MutatingTargetStagingService(_metadata, path, target =>
            FlipByteInPlace(target, offset: 0)
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            service,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        InPlaceMutation mutation = Assert.IsType<InPlaceMutation>(service.Mutation);
        Assert.Equal(lengthBefore, mutation.LengthAfter);
        Assert.Equal(mutation.LastWriteBefore, mutation.LastWriteAfterRestore);
        Assert.Equal(mutation.CreationBefore, mutation.CreationAfterRestore);
        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains(
            "changed between staging and publishing",
            result.Reason,
            StringComparison.Ordinal
        );
        // The head byte is inside the sampled head: the mutation survived (not clobbered).
        Assert.Equal(mutation.ReplacementByte, ReadByteAt(path, offset: 0));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_tempDir]));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatch_TailByteChangeSameLengthAndTimestamp_FailsClosed()
    {
        string path = CreateLargeCbz(
            "TailFlip/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        long lengthBefore = new FileInfo(path).Length;
        Assert.True(lengthBefore > 8192, "the archive must exceed the 8 KiB sample window");
        long tailOffset = lengthBefore - 1;
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        var service = new MutatingTargetStagingService(_metadata, path, target =>
            FlipByteInPlace(target, tailOffset)
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            service,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        InPlaceMutation mutation = Assert.IsType<InPlaceMutation>(service.Mutation);
        Assert.Equal(lengthBefore, mutation.LengthAfter);
        Assert.Equal(mutation.LastWriteBefore, mutation.LastWriteAfterRestore);
        Assert.Equal(mutation.CreationBefore, mutation.CreationAfterRestore);
        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains(
            "changed between staging and publishing",
            result.Reason,
            StringComparison.Ordinal
        );
        // The tail byte is inside the sampled tail: the mutation survived (not clobbered).
        Assert.Equal(mutation.ReplacementByte, ReadByteAt(path, tailOffset));
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_tempDir]));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatch_TruncatedTargetWithRestoredTimestamp_FailsClosed()
    {
        string path = CreateLargeCbz(
            "Truncated/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        long lengthBefore = new FileInfo(path).Length;
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        var service = new MutatingTargetStagingService(_metadata, path, target =>
            TruncateByOneByteAndRestoreTimestamp(target)
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            service,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        InPlaceMutation mutation = Assert.IsType<InPlaceMutation>(service.Mutation);
        Assert.Equal(lengthBefore, mutation.LengthBefore);
        Assert.Equal(lengthBefore - 1, mutation.LengthAfter);
        Assert.Equal(mutation.LastWriteBefore, mutation.LastWriteAfterRestore);
        Assert.Equal(mutation.CreationBefore, mutation.CreationAfterRestore);
        Assert.Equal(MetadataEnsureStatus.Failed, result.Status);
        Assert.False(result.IsSatisfied);
        Assert.Contains(
            "changed between staging and publishing",
            result.Reason,
            StringComparison.Ordinal
        );
        // The truncated target survived the refused publish unchanged in length.
        Assert.Equal(lengthBefore - 1, new FileInfo(path).Length);
        Assert.Equal(versionBefore, MutationGateTestSupport.Version([_tempDir]));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureSeriesMetadataAsync_WithOwnedBatch_MidFileByteChangeOutsideSampleWithSameLengthAndTimestamp_Publishes()
    {
        // INTENTIONAL COOPERATIVE-CONTRACT BOUNDARY, NOT A BUG: the probe hashes only the first
        // and last 4 KiB (<= 8 KiB total) plus length and timestamps. A same-length,
        // same-timestamp change in the middle of a larger archive is outside the sampled head and
        // tail, so the probe treats the target as unchanged and the staged publish proceeds. This
        // test pins that documented miss; it does not claim full-hash protection.
        string path = CreateLargeCbz(
            "MidFlip/Chapter 5.cbz",
            new ExtractedMetadata("Old Series", "Chapter 5", "5")
        );
        long lengthBefore = new FileInfo(path).Length;
        Assert.True(lengthBefore > 8192, "the archive must exceed the 8 KiB sample window");
        long midOffset = lengthBefore / 2;
        Assert.InRange(midOffset, 4096, lengthBefore - 4097);
        long versionBefore = MutationGateTestSupport.Version([_tempDir]);
        var service = new MutatingTargetStagingService(_metadata, path, target =>
            FlipByteInPlace(target, midOffset)
        );

        MetadataEnsureResult result = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            service,
            NullLogger.Instance,
            path,
            "New Series",
            TestContext.Current.CancellationToken,
            protectedOriginals: CreateVersionedIndex(),
            libraryRoots: [_tempDir]
        );

        InPlaceMutation mutation = Assert.IsType<InPlaceMutation>(service.Mutation);
        Assert.Equal(lengthBefore, mutation.LengthAfter);
        Assert.Equal(mutation.LastWriteBefore, mutation.LastWriteAfterRestore);
        Assert.Equal(mutation.CreationBefore, mutation.CreationAfterRestore);
        Assert.Equal(mutation.OriginalByte!.Value ^ 0xFF, mutation.ReplacementByte!.Value);
        Assert.Equal(mutation.ReplacementByte, mutation.ObservedByteAfterMutation);
        // The mid-file flip is invisible to the sampled probe, so the publish is not refused.
        Assert.Equal(MetadataEnsureStatus.Updated, result.Status);
        Assert.True(result.IsSatisfied);
        Assert.Equal(versionBefore + 1, MutationGateTestSupport.Version([_tempDir]));
        ComicInfoReadResult read = await _metadata.ReadComicInfoAsync(path);
        Assert.True(read.HasComicInfo);
        Assert.Equal("New Series", read.Metadata.Series);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    private OriginalArchiveIndex CreateVersionedIndex() =>
        OriginalArchiveIndex.FromEntries([], libraryRoots: [_tempDir]);

    private string CreateLargeCbz(string relativePath, ExtractedMetadata metadata)
    {
        string path = Path.Combine(_tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        // A large stored entry puts substantial payload between the sampled head and tail.
        byte[] payload = new byte[64 * 1024];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i * 31 + 7);
        }

        using (Stream page = archive.CreateEntry("001.jpg", CompressionLevel.NoCompression).Open())
        {
            page.Write(payload);
        }

        using (Stream comicInfo = archive.CreateEntry("ComicInfo.xml").Open())
        {
            byte[] xml = Encoding.UTF8.GetBytes(
                $"""
                <?xml version="1.0" encoding="utf-8"?>
                <ComicInfo>
                    <Series>{metadata.Series}</Series>
                    <Title>{metadata.ChapterTitle}</Title>
                    <Number>{metadata.Number}</Number>
                </ComicInfo>
                """
            );
            comicInfo.Write(xml);
        }

        return path;
    }

    private static InPlaceMutation FlipByteInPlace(string path, long offset)
    {
        FileInfo before = new(path);
        DateTime lastWriteBefore = before.LastWriteTimeUtc;
        DateTime creationBefore = before.CreationTimeUtc;
        long lengthBefore = before.Length;
        byte originalByte;
        byte replacementByte;
        byte observed;
        long lengthAfter;
        using (
            FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
        )
        {
            stream.Seek(offset, SeekOrigin.Begin);
            int value = stream.ReadByte();
            Assert.InRange(value, 0, 255);
            originalByte = (byte)value;
            replacementByte = (byte)(originalByte ^ 0xFF);
            stream.Seek(offset, SeekOrigin.Begin);
            stream.WriteByte(replacementByte);
            stream.Flush();
            lengthAfter = stream.Length;
        }

        observed = ReadByteAt(path, offset);
        File.SetLastWriteTimeUtc(path, lastWriteBefore);
        FileInfo after = new(path);
        return new InPlaceMutation(
            lengthBefore,
            lengthAfter,
            lastWriteBefore,
            after.LastWriteTimeUtc,
            creationBefore,
            after.CreationTimeUtc,
            offset,
            originalByte,
            replacementByte,
            observed
        );
    }

    private static InPlaceMutation TruncateByOneByteAndRestoreTimestamp(string path)
    {
        FileInfo before = new(path);
        DateTime lastWriteBefore = before.LastWriteTimeUtc;
        DateTime creationBefore = before.CreationTimeUtc;
        long lengthBefore = before.Length;
        long lengthAfter;
        using (
            FileStream stream = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
        )
        {
            stream.SetLength(lengthBefore - 1);
            stream.Flush();
            lengthAfter = stream.Length;
        }

        File.SetLastWriteTimeUtc(path, lastWriteBefore);
        FileInfo after = new(path);
        return new InPlaceMutation(
            lengthBefore,
            lengthAfter,
            lastWriteBefore,
            after.LastWriteTimeUtc,
            creationBefore,
            after.CreationTimeUtc,
            null,
            null,
            null,
            null
        );
    }

    private static byte ReadByteAt(string path, long offset)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(offset, SeekOrigin.Begin);
        int value = stream.ReadByte();
        Assert.InRange(value, 0, 255);
        return (byte)value;
    }

    private sealed record InPlaceMutation(
        long LengthBefore,
        long LengthAfter,
        DateTime LastWriteBefore,
        DateTime LastWriteAfterRestore,
        DateTime CreationBefore,
        DateTime CreationAfterRestore,
        long? FlippedOffset,
        byte? OriginalByte,
        byte? ReplacementByte,
        byte? ObservedByteAfterMutation
    );

    /// <summary>
    ///     Stages through the real service and then mutates the target in place, so the boundary's
    ///     staging-vs-publish sampled probe is exercised against the resulting file state.
    /// </summary>
    private sealed class MutatingTargetStagingService(
        MetadataHandlingService inner,
        string targetPath,
        Func<string, InPlaceMutation> mutateTarget
    ) : IMetadataHandlingService
    {
        public InPlaceMutation? Mutation { get; private set; }

        public Task<ExtractedMetadata> GetSeriesAndTitleFromComicInfoAsync(string file) =>
            inner.GetSeriesAndTitleFromComicInfoAsync(file);

        public Task<ComicInfoReadResult> ReadComicInfoAsync(string file) =>
            inner.ReadComicInfoAsync(file);

        public Task WriteComicInfoAsync(string file, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(file, metadata);

        public Task WriteComicInfoAsync(ZipArchive archive, ExtractedMetadata metadata) =>
            inner.WriteComicInfoAsync(archive, metadata);

        public async Task<StagedComicInfoWrite?> TryStageComicInfoWriteAsync(
            string file,
            ExtractedMetadata metadata,
            CancellationToken cancellationToken = default
        )
        {
            StagedComicInfoWrite? staged = await inner.TryStageComicInfoWriteAsync(
                file,
                metadata,
                cancellationToken
            );
            if (
                string.Equals(
                    Path.GetFullPath(file),
                    Path.GetFullPath(targetPath),
                    StringComparison.Ordinal
                )
            )
            {
                Mutation = mutateTarget(targetPath);
            }

            return staged;
        }

        public Task<bool> PagesEqualAsync(string? file1, string? file2) =>
            inner.PagesEqualAsync(file1, file2);

        public Task<PageDifferenceResult> AnalyzePageDifferencesAsync(
            string? originalFile,
            string? upscaledFile
        ) => inner.AnalyzePageDifferencesAsync(originalFile, upscaledFile);
    }
}
