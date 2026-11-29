using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.ChapterRecognition;

public class IngestPathMetadataDeriverTests
{
    [Fact]
    public void TryDeriveFromCbzPath_UsesParentFolderAsSeriesAndFileNameAsTitle()
    {
        ExtractedMetadata? metadata = IngestPathMetadataDeriver.TryDeriveFromCbzPath(
            Path.Combine("Series", "Chapter 5.cbz")
        );

        Assert.NotNull(metadata);
        Assert.Equal("Series", metadata.Series);
        Assert.Equal("Chapter 5", metadata.ChapterTitle);
    }

    [Fact]
    public void TryDeriveFromCbzPath_UsesOnlyTheImmediateParentFolder()
    {
        ExtractedMetadata? metadata = IngestPathMetadataDeriver.TryDeriveFromCbzPath(
            Path.Combine("Nested", "Series", "Chapter 5.cbz")
        );

        Assert.NotNull(metadata);
        Assert.Equal("Series", metadata.Series);
        Assert.Equal("Chapter 5", metadata.ChapterTitle);
    }

    [Fact]
    public void TryDeriveFromCbzPath_ReturnsNull_WhenArchiveIsInIngestRoot()
    {
        Assert.Null(IngestPathMetadataDeriver.TryDeriveFromCbzPath("Chapter 5.cbz"));
    }

    [Fact]
    public void TryDeriveFromChapterFolderPath_UsesParentOfChapterFolderAsSeries()
    {
        ExtractedMetadata? metadata = IngestPathMetadataDeriver.TryDeriveFromChapterFolderPath(
            Path.Combine("Series", "Chapter 5")
        );

        Assert.NotNull(metadata);
        Assert.Equal("Series", metadata.Series);
        Assert.Equal("Chapter 5", metadata.ChapterTitle);
    }

    [Fact]
    public void TryDeriveFromChapterFolderPath_IgnoresTrailingSeparator()
    {
        ExtractedMetadata? metadata = IngestPathMetadataDeriver.TryDeriveFromChapterFolderPath(
            Path.Combine("Series", "Chapter 5") + Path.DirectorySeparatorChar
        );

        Assert.NotNull(metadata);
        Assert.Equal("Series", metadata.Series);
        Assert.Equal("Chapter 5", metadata.ChapterTitle);
    }

    [Fact]
    public void TryDeriveFromChapterFolderPath_ReturnsNull_WhenFolderIsInIngestRoot()
    {
        Assert.Null(IngestPathMetadataDeriver.TryDeriveFromChapterFolderPath("Chapter 5"));
    }
}
