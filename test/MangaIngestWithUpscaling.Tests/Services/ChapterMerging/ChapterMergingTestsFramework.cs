using System.IO.Compression;
using System.Reflection;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.QuietHours;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Tests.Infrastructure;
using MangaIngestWithUpscaling.Tests.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetVips;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

/// <summary>
/// Tests for chapter number extraction and validation logic
/// These tests demonstrate the testing approach for the chapter merging functionality
/// </summary>
public class ChapterNumberHelperTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("Chapter 5.1.cbz", "5.1")]
    [InlineData("Ch. 10.2.cbz", "10.2")]
    [InlineData("Ch 15.3.cbz", "15.3")]
    [InlineData("Episode 3.5.cbz", "3.5")]
    [InlineData("第2.4話.cbz", "2.4")]
    [InlineData("Cap. 8.7.cbz", "8.7")]
    [InlineData("Capítulo 12.1.cbz", "12.1")]
    [InlineData("Chương 4.3.cbz", "4.3")]
    public void ExtractChapterNumber_WithVariousFormats_ShouldExtractCorrectly(
        string fileName,
        string expectedNumber
    )
    {
        // Act
        var result = ChapterNumberHelper.ExtractChapterNumber(fileName);

        // Assert
        Assert.Equal(expectedNumber, result);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("Chapter 5.cbz", "5")]
    [InlineData("Ch. 10.cbz", "10")]
    [InlineData("Episode 15.cbz", "15")]
    [InlineData("第23話.cbz", "23")]
    public void ExtractChapterNumber_WithWholeNumbers_ShouldExtractCorrectly(
        string fileName,
        string expectedNumber
    )
    {
        // Act
        var result = ChapterNumberHelper.ExtractChapterNumber(fileName);

        // Assert
        Assert.Equal(expectedNumber, result);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("NoNumberFile.cbz")]
    [InlineData("RandomText.cbz")]
    [InlineData("Chapter.cbz")]
    [InlineData("Ch..cbz")]
    [InlineData("SomeRandomFile.txt")]
    public void ExtractChapterNumber_WithInvalidFormats_ShouldReturnNull(string fileName)
    {
        // Act
        var result = ChapterNumberHelper.ExtractChapterNumber(fileName);

        // Assert
        Assert.Null(result);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("5.1", "5")]
    [InlineData("10.25", "10")]
    [InlineData("123.456", "123")]
    [InlineData("7", "7")]
    [InlineData("42.0", "42")]
    public void ExtractBaseChapterNumber_WithValidNumbers_ShouldExtractBase(
        string chapterNumber,
        string expectedBase
    )
    {
        // This tests the concept of extracting base numbers, which would be part of the chapter merging logic
        // Since ExtractBaseChapterNumber is private, we test the concept through the public API

        // Arrange - Create a filename with the chapter number
        var fileName = $"Chapter {chapterNumber}.cbz";

        // Act - Extract the chapter number first
        var extractedNumber = ChapterNumberHelper.ExtractChapterNumber(fileName);

        // Assert - Verify we get the expected number (the actual base extraction would be tested in integration tests)
        Assert.Equal(chapterNumber, extractedNumber);

        // For base number extraction, we can test the logic conceptually
        if (decimal.TryParse(chapterNumber, out decimal number))
        {
            var baseNumber = Math.Floor(number).ToString();
            Assert.Equal(expectedBase, baseNumber);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ExtractChapterNumber_WithComplexScenarios_ShouldHandleEdgeCases()
    {
        // Test edge cases that might occur in real manga files
        var testCases = new Dictionary<string, string?>
        {
            // Valid cases
            { "Manga Title - Chapter 123.45.cbz", "123.45" },
            { "[Group] Series Name Ch.67.8 [Quality].cbz", "67.8" },
            { "Title_Vol01_Ch015.5.cbz", "015.5" },
            // Invalid cases
            { "Volume 1.cbz", "1" }, // Will extract the "1" from Volume
            { "No numbers here.cbz", null },
            { "Just-dashes-and.dots.cbz", null },
        };

        foreach (var testCase in testCases)
        {
            // Act
            var result = ChapterNumberHelper.ExtractChapterNumber(testCase.Key);

            // Assert
            Assert.Equal(testCase.Value, result);
        }
    }
}

/// <summary>
/// Unit tests for ChapterPartMerger focusing on grouping logic and merge detection
/// </summary>
public class ChapterPartMergerTests : IDisposable
{
    private readonly ChapterPartMerger _chapterPartMerger;
    private readonly ILogger<ChapterPartMerger> _mockLogger;
    private readonly IMetadataHandlingService _mockMetadataService;
    private readonly string _tempDir;

    public ChapterPartMergerTests()
    {
        _mockMetadataService = Substitute.For<IMetadataHandlingService>();
        _mockLogger = Substitute.For<ILogger<ChapterPartMerger>>();
        _chapterPartMerger = new ChapterPartMerger(
            _mockMetadataService,
            Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
            _mockLogger
        );

        _tempDir = Path.Combine(Path.GetTempPath(), $"chapter_part_merger_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    #region GroupChapterPartsForMerging Tests

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("5.1", "5.2", "5.3", "5")] // Standard consecutive
    [InlineData("10.1", "10.2", "10", "10")] // With whole number
    [InlineData("2.1", "2.2", "2.3", "2.4", "2")] // Four parts
    public void GroupChapterPartsForMerging_WithConsecutiveChapterParts_ShouldGroupCorrectly(
        params string[] chapterNumbers
    )
    {
        // Arrange
        var baseNumber = chapterNumbers.Last();
        var chapters = chapterNumbers
            .Take(chapterNumbers.Length - 1)
            .Select(num => CreateFoundChapter($"Chapter {num}.cbz", num))
            .ToList();

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Single(result);
        Assert.Contains(baseNumber, result.Keys);
        Assert.Equal(chapters.Count, result[baseNumber].Count);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("5.1", "5.3")] // Missing 5.2
    [InlineData("10.1", "10.4")] // Missing 10.2, 10.3
    [InlineData("2.2", "2.4")] // Missing 2.1, 2.3
    public void GroupChapterPartsForMerging_WithNonConsecutiveChapterParts_ShouldNotGroup(
        params string[] chapterNumbers
    )
    {
        // Arrange
        var chapters = chapterNumbers
            .Select(num => CreateFoundChapter($"Chapter {num}.cbz", num))
            .ToList();

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithLatestChapter_ShouldExcludeFromMerging()
    {
        // Arrange
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 7.1.cbz", "7.1"),
            CreateFoundChapter("Chapter 7.2.cbz", "7.2"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, baseNumber =>
            baseNumber == "7"
        );

        // Assert
        Assert.Empty(result); // Should be excluded because 7 is the latest chapter
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithSingleChapter_ShouldNotGroup()
    {
        // Arrange
        var chapters = new List<FoundChapter> { CreateFoundChapter("Chapter 5.1.cbz", "5.1") };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Empty(result); // Single chapters should not be grouped
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithMixedChapterNumbers_ShouldGroupOnlyConsecutive()
    {
        // Arrange
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 3.1.cbz", "3.1"),
            CreateFoundChapter("Chapter 3.2.cbz", "3.2"), // These should group
            CreateFoundChapter("Chapter 5.1.cbz", "5.1"), // Single, should not group
            CreateFoundChapter("Chapter 7.1.cbz", "7.1"),
            CreateFoundChapter("Chapter 7.2.cbz", "7.2"),
            CreateFoundChapter("Chapter 7.3.cbz", "7.3"), // These should group
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Contains("3", result.Keys);
        Assert.Contains("7", result.Keys);
        Assert.Equal(2, result["3"].Count);
        Assert.Equal(3, result["7"].Count);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("1.1", "1.2", "1.5")] // Gap after 1.2
    [InlineData("2.1", "2.2", "2.3", "2.7")] // Gap after 2.3
    [InlineData("3.1", "3.2", "3.5", "3.6")] // Gap after 3.2, another sequence at 3.5-3.6
    public void GroupChapterPartsForMerging_WithGapInSequence_ShouldMergeConsecutivePartsOnly(
        params string[] chapterNumbers
    )
    {
        // Arrange
        var chapters = chapterNumbers
            .Select(num => CreateFoundChapter($"Chapter {num}.cbz", num))
            .ToList();

        string baseNumber = chapterNumbers[0].Split('.')[0];

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert - Should merge only the consecutive parts from the beginning
        Assert.Single(result);
        Assert.Contains(baseNumber, result.Keys);

        // For "1.1", "1.2", "1.5" -> should merge 1.1 and 1.2 (2 chapters)
        // For "2.1", "2.2", "2.3", "2.7" -> should merge 2.1, 2.2, 2.3 (3 chapters)
        // For "3.1", "3.2", "3.5", "3.6" -> should merge 3.1, 3.2 (2 chapters)
        if (chapterNumbers.Length == 3 && chapterNumbers[2] == $"{baseNumber}.5")
        {
            Assert.Equal(2, result[baseNumber].Count);
            Assert.Contains(result[baseNumber], c => c.Metadata.Number == $"{baseNumber}.1");
            Assert.Contains(result[baseNumber], c => c.Metadata.Number == $"{baseNumber}.2");
        }
        else if (chapterNumbers.Length == 4 && chapterNumbers[3] == $"{baseNumber}.7")
        {
            Assert.Equal(3, result[baseNumber].Count);
            Assert.Contains(result[baseNumber], c => c.Metadata.Number == $"{baseNumber}.1");
            Assert.Contains(result[baseNumber], c => c.Metadata.Number == $"{baseNumber}.2");
            Assert.Contains(result[baseNumber], c => c.Metadata.Number == $"{baseNumber}.3");
        }
        else if (chapterNumbers.Length == 4 && chapterNumbers[2] == $"{baseNumber}.5")
        {
            Assert.Equal(2, result[baseNumber].Count);
            Assert.Contains(result[baseNumber], c => c.Metadata.Number == $"{baseNumber}.1");
            Assert.Contains(result[baseNumber], c => c.Metadata.Number == $"{baseNumber}.2");
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithPattern_1_1_1_2_1_5_ShouldMerge_1_1_And_1_2()
    {
        // Arrange - This is the exact example from the issue
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
            CreateFoundChapter("Chapter 1.5.cbz", "1.5"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Single(result);
        Assert.Contains("1", result.Keys);
        Assert.Equal(2, result["1"].Count);

        // Verify it's specifically 1.1 and 1.2 that are grouped
        var mergedChapters = result["1"];
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.1.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.2.cbz");
        Assert.DoesNotContain(mergedChapters, c => c.FileName == "Chapter 1.5.cbz");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithPattern_1_1_1_2_1_3_1_5_ShouldMerge_1_1_1_2_1_3()
    {
        // Arrange - Second example from the issue
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
            CreateFoundChapter("Chapter 1.3.cbz", "1.3"),
            CreateFoundChapter("Chapter 1.5.cbz", "1.5"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Single(result);
        Assert.Contains("1", result.Keys);
        Assert.Equal(3, result["1"].Count);

        // Verify it's 1.1, 1.2, and 1.3
        var mergedChapters = result["1"];
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.1.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.2.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.3.cbz");
        Assert.DoesNotContain(mergedChapters, c => c.FileName == "Chapter 1.5.cbz");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithPattern_1_1_Through_1_5_ShouldMergeAll()
    {
        // Arrange - Third example from the issue
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
            CreateFoundChapter("Chapter 1.3.cbz", "1.3"),
            CreateFoundChapter("Chapter 1.4.cbz", "1.4"),
            CreateFoundChapter("Chapter 1.5.cbz", "1.5"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Single(result);
        Assert.Contains("1", result.Keys);
        Assert.Equal(5, result["1"].Count);

        // Verify all chapters are included
        var mergedChapters = result["1"];
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.1.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.2.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.3.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.4.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 1.5.cbz");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithGapAtStart_ShouldNotMerge()
    {
        // Arrange - Starting with a gap (e.g., 1.3, 1.4) should not merge
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.3.cbz", "1.3"),
            CreateFoundChapter("Chapter 1.4.cbz", "1.4"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert - Should not merge because it doesn't start with 1.1 or base 1
        Assert.Empty(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithBaseAndGap_ShouldMergeConsecutiveOnly()
    {
        // Arrange - Pattern: 5, 5.1, 5.2, 5.5 -> should merge 5, 5.1, 5.2
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 5.cbz", "5"),
            CreateFoundChapter("Chapter 5.1.cbz", "5.1"),
            CreateFoundChapter("Chapter 5.2.cbz", "5.2"),
            CreateFoundChapter("Chapter 5.5.cbz", "5.5"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Single(result);
        Assert.Contains("5", result.Keys);
        Assert.Equal(3, result["5"].Count);

        var mergedChapters = result["5"];
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 5.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 5.1.cbz");
        Assert.Contains(mergedChapters, c => c.FileName == "Chapter 5.2.cbz");
        Assert.DoesNotContain(mergedChapters, c => c.FileName == "Chapter 5.5.cbz");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithDuplicateChapterNumbers_ShouldNotMerge()
    {
        // Arrange - duplicate chapter numbers
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.1 v1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.1 v2.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert - Should not merge due to duplicate 1.1
        Assert.Empty(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithBaseFollowedByDotTwo_ShouldMerge()
    {
        // Arrange - Special case: base followed directly by .2
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 22.cbz", "22"),
            CreateFoundChapter("Chapter 22.2.cbz", "22.2"),
            CreateFoundChapter("Chapter 22.3.cbz", "22.3"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Single(result);
        Assert.Contains("22", result.Keys);
        Assert.Equal(3, result["22"].Count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChapterPartsForMerging_WithUnorderedInput_ShouldMergeCorrectly()
    {
        // Arrange - chapters in non-sequential order
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.3.cbz", "1.3"),
            CreateFoundChapter("Chapter 1.1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
        };

        // Act
        var result = _chapterPartMerger.GroupChapterPartsForMerging(chapters, _ => false);

        // Assert
        Assert.Single(result);
        Assert.Equal(3, result["1"].Count);
    }

    #endregion

    #region GroupChaptersForAdditionToExistingMerged Tests

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithValidChapter_ShouldIdentifyAddition()
    {
        // Arrange
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 2.3.cbz", "2.3"),
            CreateFoundChapter("Chapter 5.4.cbz", "5.4"),
        };
        var existingMergedBaseNumbers = new HashSet<string> { "2", "5" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "2",
                new List<string> { "2.1", "2.2" }
            },
            {
                "5",
                new List<string> { "5.1", "5.2", "5.3" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            _ => false
        );

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Contains("2", result.Keys);
        Assert.Contains("5", result.Keys);
        Assert.Single(result["2"]);
        Assert.Single(result["5"]);
        Assert.Equal("Chapter 2.3.cbz", result["2"].First().FileName);
        Assert.Equal("Chapter 5.4.cbz", result["5"].First().FileName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithNonMatchingBaseNumber_ShouldNotGroup()
    {
        // Arrange
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 3.1.cbz", "3.1"), // 3 is not in existing merged
            CreateFoundChapter("Chapter 4.2.cbz", "4.2"), // 4 is not in existing merged
        };
        var existingMergedBaseNumbers = new HashSet<string> { "2", "5" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "2",
                new List<string> { "2.1" }
            },
            {
                "5",
                new List<string> { "5.1" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            _ => false
        );

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithLatestChapter_ShouldIncludeMatchingPlanner()
    {
        // Arrange
        var chapters = new List<FoundChapter> { CreateFoundChapter("Chapter 2.3.cbz", "2.3") };
        var existingMergedBaseNumbers = new HashSet<string> { "2" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "2",
                new List<string> { "2.1", "2.2" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            baseNumber => baseNumber == "2"
        ); // 2 is latest

        // Assert: additions to an existing merged row follow the production planner, which allows
        // them even for the latest base chapter.
        Assert.True(result.TryGetValue("2", out List<FoundChapter>? group));
        FoundChapter added = Assert.Single(group!);
        Assert.Equal("Chapter 2.3.cbz", added.FileName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithWholeChapterNumber_ShouldNotAdd()
    {
        // Arrange
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 2.cbz", "2"), // Whole number, not a part
        };
        var existingMergedBaseNumbers = new HashSet<string> { "2" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "2",
                new List<string> { "2.1" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            _ => false
        );

        // Assert
        Assert.Empty(result); // Whole numbers should not be added to existing merged chapters
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithGapInSequence_ShouldNotAdd()
    {
        // Arrange - This is the bug scenario from the issue:
        // Merged chapter 1 contains 1.1 and 1.2, then 1.5 should NOT be added due to gap
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.5.cbz", "1.5"), // Gap after 1.2
        };
        var existingMergedBaseNumbers = new HashSet<string> { "1" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "1",
                new List<string> { "1.1", "1.2" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            _ => false
        );

        // Assert
        Assert.Empty(result); // Should not add 1.5 because there's a gap (missing 1.3 and 1.4)
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithConsecutiveChapter_ShouldAdd()
    {
        // Arrange - Adding 1.3 to existing merge of 1.1 and 1.2 should work
        var chapters = new List<FoundChapter> { CreateFoundChapter("Chapter 1.3.cbz", "1.3") };
        var existingMergedBaseNumbers = new HashSet<string> { "1" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "1",
                new List<string> { "1.1", "1.2" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            _ => false
        );

        // Assert
        Assert.Single(result);
        Assert.Contains("1", result.Keys);
        Assert.Single(result["1"]);
        Assert.Equal("Chapter 1.3.cbz", result["1"].First().FileName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithMultipleConsecutiveChapters_ShouldAddAll()
    {
        // Arrange - Adding both 1.3 and 1.4 to existing merge of 1.1 and 1.2
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.3.cbz", "1.3"),
            CreateFoundChapter("Chapter 1.4.cbz", "1.4"),
        };
        var existingMergedBaseNumbers = new HashSet<string> { "1" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "1",
                new List<string> { "1.1", "1.2" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            _ => false
        );

        // Assert
        Assert.Single(result);
        Assert.Contains("1", result.Keys);
        Assert.Equal(2, result["1"].Count);
        Assert.Contains(result["1"], c => c.FileName == "Chapter 1.3.cbz");
        Assert.Contains(result["1"], c => c.FileName == "Chapter 1.4.cbz");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupChaptersForAdditionToExistingMerged_WithOneConsecutiveOneGap_ShouldAddOnlyConsecutive()
    {
        // Arrange - 1.3 is consecutive, but 1.5 has a gap
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.3.cbz", "1.3"),
            CreateFoundChapter("Chapter 1.5.cbz", "1.5"),
        };
        var existingMergedBaseNumbers = new HashSet<string> { "1" };
        var existingMergedParts = new Dictionary<string, List<string>>
        {
            {
                "1",
                new List<string> { "1.1", "1.2" }
            },
        };

        // Act
        var result = _chapterPartMerger.GroupChaptersForAdditionToExistingMerged(
            chapters,
            existingMergedBaseNumbers,
            existingMergedParts,
            _ => false
        );

        // Assert
        Assert.Single(result);
        Assert.Contains("1", result.Keys);
        Assert.Single(result["1"]);
        Assert.Equal("Chapter 1.3.cbz", result["1"].First().FileName);
        // 1.5 should not be included due to gap
    }

    #endregion

    #region File Operation Tests

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChapterPartsAsync_WithValidFiles_ShouldCreateMergedFile()
    {
        // Arrange
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
        };

        CreateTestCbzFiles(chapters);

        var targetMetadata = new ExtractedMetadata("Test Series", "Chapter 1", "1");

        // Act
        (FoundChapter mergedChapter, List<OriginalChapterPart> originalParts) result =
            await _chapterPartMerger.MergeChapterPartsAsync(
                chapters,
                _tempDir,
                _tempDir,
                "1",
                targetMetadata,
                cancellationToken: TestContext.Current.CancellationToken
            );

        // Assert
        Assert.NotNull(result.mergedChapter);
        Assert.Equal(2, result.originalParts.Count);

        var mergedFilePath = Path.Combine(_tempDir, result.mergedChapter.FileName);
        Assert.True(File.Exists(mergedFilePath));

        // Verify merged file contains all pages
        await using var fileStream = new FileStream(mergedFilePath, FileMode.Open);
        await using var archive = new ZipArchive(fileStream, ZipArchiveMode.Read);

        var imageEntries = archive
            .Entries.Where(e => e.Name.EndsWith(".jpg") || e.Name.EndsWith(".png"))
            .ToList();
        Assert.Equal(6, imageEntries.Count); // 3 pages from each chapter
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessChapterMergingAsync_LeavesOriginalPartFilesForCallerToDeleteAfterSave()
    {
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
        };
        CreateTestCbzFiles(chapters);
        string outputDirectory = Path.Combine(_tempDir, "merge-output");
        Directory.CreateDirectory(outputDirectory);

        ChapterMergeResult result = await _chapterPartMerger.ProcessChapterMergingAsync(
            chapters,
            _tempDir,
            outputDirectory,
            "Test Series",
            new HashSet<string> { "2" },
            null,
            TestContext.Current.CancellationToken
        );

        Assert.Single(result.MergeInformation);
        Assert.True(
            File.Exists(
                Path.Combine(outputDirectory, result.MergeInformation[0].MergedChapter.FileName)
            )
        );
        // The merger must not delete consumed inputs; only the caller may delete them after the DB save.
        Assert.True(File.Exists(Path.Combine(_tempDir, "Chapter 1.1.cbz")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "Chapter 1.2.cbz")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChapterPartsAsync_WhenOutputPathIsProtectedOriginal_RefusesWithoutPublishing()
    {
        var chapters = new List<FoundChapter>
        {
            CreateFoundChapter("Chapter 1.1.cbz", "1.1"),
            CreateFoundChapter("Chapter 1.2.cbz", "1.2"),
        };
        CreateTestCbzFiles(chapters);
        string protectedOutput = Path.Combine(_tempDir, "Chapter 1.cbz");
        var guard = new MergePublishGuard(
            _tempDir,
            OriginalArchiveIndex.FromEntries(
                [new OriginalArchiveEntry(99, protectedOutput)],
                libraryRoots: [_tempDir]
            )
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _chapterPartMerger.MergeChapterPartsAsync(
                chapters,
                _tempDir,
                _tempDir,
                "1",
                new ExtractedMetadata("Test Series", "Chapter 1", "1"),
                null,
                TestContext.Current.CancellationToken,
                guard
            )
        );

        Assert.False(File.Exists(protectedOutput));
        Assert.True(File.Exists(Path.Combine(_tempDir, "Chapter 1.1.cbz")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "Chapter 1.2.cbz")));
        Assert.DoesNotContain(Directory.GetFiles(_tempDir), path =>
            path.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterPartsAsync_WithValidMergedFile_ShouldRestoreOriginalParts()
    {
        // Arrange
        var originalParts = new List<OriginalChapterPart>
        {
            new()
            {
                FileName = "Chapter 2.1.cbz",
                ChapterNumber = "2.1",
                PageNames = new List<string> { "001.jpg", "002.jpg", "003.jpg" },
                StartPageIndex = 0,
                EndPageIndex = 2,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 2.1", "2.1"),
            },
            new()
            {
                FileName = "Chapter 2.2.cbz",
                ChapterNumber = "2.2",
                PageNames = new List<string> { "004.jpg", "005.jpg", "006.jpg" },
                StartPageIndex = 3,
                EndPageIndex = 5,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 2.2", "2.2"),
            },
        };

        // Create merged file with test images
        var mergedFilePath = Path.Combine(_tempDir, "Chapter 2.cbz");
        CreateMergedTestCbzFile(
            mergedFilePath,
            new[] { "001.jpg", "002.jpg", "003.jpg", "004.jpg", "005.jpg", "006.jpg" }
        );

        // Act
        List<FoundChapter> restoredChapters = await _chapterPartMerger.RestoreChapterPartsAsync(
            mergedFilePath,
            originalParts,
            _tempDir,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, restoredChapters.Count);

        var chapter21 = restoredChapters.First(c => c.FileName == "Chapter 2.1.cbz");
        var chapter22 = restoredChapters.First(c => c.FileName == "Chapter 2.2.cbz");

        Assert.NotNull(chapter21);
        Assert.NotNull(chapter22);

        // Verify files were created
        Assert.True(File.Exists(Path.Combine(_tempDir, "Chapter 2.1.cbz")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "Chapter 2.2.cbz")));

        // Verify each restored file has correct number of pages
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 2.1.cbz"), 3);
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 2.2.cbz"), 3);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestoreChapterPartsAsync_WithDifferentNamingConventions_ShouldHandleAllFormats()
    {
        // Arrange - Test different page naming conventions in merged files
        var testCases = new[]
        {
            new
            {
                Description = "3-digit padding",
                PageNames = new[] { "001.jpg", "002.jpg", "003.jpg" },
            },
            new
            {
                Description = "2-digit padding",
                PageNames = new[] { "01.jpg", "02.jpg", "03.jpg" },
            },
            new
            {
                Description = "1-digit padding",
                PageNames = new[] { "1.jpg", "2.jpg", "3.jpg" },
            },
            new
            {
                Description = "mixed formats",
                PageNames = new[] { "page1.jpg", "img_02.png", "003.jpeg" },
            },
            new
            {
                Description = "4-digit standard",
                PageNames = new[] { "0000.jpg", "0001.jpg", "0002.jpg" },
            },
        };

        foreach (var testCase in testCases)
        {
            using var testScope = new TestScope($"Testing {testCase.Description}");

            var originalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 3.1.cbz",
                    ChapterNumber = "3.1",
                    PageNames = testCase.PageNames.ToList(),
                    StartPageIndex = 0,
                    EndPageIndex = testCase.PageNames.Length - 1,
                    Metadata = new ExtractedMetadata("Test Series", "Chapter 3.1", "3.1"),
                },
            };

            // Create merged file with the specific naming convention
            var mergedFilePath = Path.Combine(
                _tempDir,
                $"merged_{testCase.Description.Replace(" ", "_")}.cbz"
            );
            CreateMergedTestCbzFileWithCustomNames(mergedFilePath, testCase.PageNames);

            // Act
            List<FoundChapter> restoredChapters = await _chapterPartMerger.RestoreChapterPartsAsync(
                mergedFilePath,
                originalParts,
                _tempDir,
                TestContext.Current.CancellationToken
            );

            // Assert
            Assert.Single(restoredChapters);
            var restoredPath = Path.Combine(_tempDir, "Chapter 3.1.cbz");
            Assert.True(
                File.Exists(restoredPath),
                $"Restored file should exist for {testCase.Description}"
            );

            // Verify the restored file has all pages
            VerifyRestoredChapterPageCount(restoredPath, testCase.PageNames.Length);

            // Clean up for next iteration
            if (File.Exists(restoredPath))
                File.Delete(restoredPath);
            if (File.Exists(mergedFilePath))
                File.Delete(mergedFilePath);
        }
    }

    /// <summary>
    /// Tests that restore works even when merged files use inconsistent page numbering
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestoreChapterPartsAsync_WithInconsistentPageNumbering_ShouldFallbackToPositionalMatching()
    {
        // Arrange - Create a merged file with non-sequential or non-standard page names
        var originalParts = new List<OriginalChapterPart>
        {
            new()
            {
                FileName = "Chapter 4.1.cbz",
                ChapterNumber = "4.1",
                PageNames = new List<string> { "cover.jpg", "page1.jpg" },
                StartPageIndex = 0,
                EndPageIndex = 1,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 4.1", "4.1"),
            },
            new()
            {
                FileName = "Chapter 4.2.cbz",
                ChapterNumber = "4.2",
                PageNames = new List<string> { "start.png", "middle.png", "end.png" },
                StartPageIndex = 2,
                EndPageIndex = 4,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 4.2", "4.2"),
            },
        };

        // Create merged file with non-standard naming that doesn't follow numeric patterns
        var mergedFilePath = Path.Combine(_tempDir, "Chapter 4 Merged.cbz");
        string[] nonStandardPageNames = new[]
        {
            "titlepage.jpg",
            "story_01.png",
            "battle_scene.jpg",
            "conclusion.png",
            "credits.jpg",
        };
        CreateMergedTestCbzFileWithCustomNames(mergedFilePath, nonStandardPageNames);

        // Act
        List<FoundChapter> restoredChapters = await _chapterPartMerger.RestoreChapterPartsAsync(
            mergedFilePath,
            originalParts,
            _tempDir,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, restoredChapters.Count);
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 4.1.cbz"), 2);
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 4.2.cbz"), 3);
    }

    /// <summary>
    /// Tests that restoration handles completely non-numeric page naming conventions
    /// that rely entirely on natural sorting order
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestoreChapterPartsAsync_WithCompletelyNonNumericNames_ShouldUseNaturalSorting()
    {
        // Arrange - Create merged file with descriptive, non-numeric page names
        var originalParts = new List<OriginalChapterPart>
        {
            new()
            {
                FileName = "Chapter 5.1.cbz",
                ChapterNumber = "5.1",
                PageNames = new List<string> { "opening_scene.jpg", "character_intro.png" },
                StartPageIndex = 0,
                EndPageIndex = 1,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 5.1", "5.1"),
            },
            new()
            {
                FileName = "Chapter 5.2.cbz",
                ChapterNumber = "5.2",
                PageNames = new List<string>
                {
                    "action_begins.jpg",
                    "battle_page_01.png",
                    "climax_moment.jpg",
                },
                StartPageIndex = 2,
                EndPageIndex = 4,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 5.2", "5.2"),
            },
        };

        // Create merged file with completely descriptive names that should sort naturally
        var mergedFilePath = Path.Combine(_tempDir, "Chapter 5 Merged.cbz");
        var descriptivePageNames = new[]
        {
            "a_opening_scene.jpg", // Prefix ensures it sorts first
            "b_character_intro.png", // Natural alphabetical sorting
            "c_action_begins.jpg", // Descriptive but orderable
            "d_battle_page_main.png", // No numbers, just names
            "e_climax_final.jpg", // Natural conclusion
        };
        CreateMergedTestCbzFileWithCustomNames(mergedFilePath, descriptivePageNames);

        // Act
        List<FoundChapter> restoredChapters = await _chapterPartMerger.RestoreChapterPartsAsync(
            mergedFilePath,
            originalParts,
            _tempDir,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, restoredChapters.Count);
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 5.1.cbz"), 2);
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 5.2.cbz"), 3);
    }

    /// <summary>
    /// Tests various edge cases of page naming that might be found in real-world CBZ files
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestoreChapterPartsAsync_WithMixedNamingConventions_ShouldHandleAllFormats()
    {
        // Arrange - Test mixed naming conventions in a single file
        var originalParts = new List<OriginalChapterPart>
        {
            new()
            {
                FileName = "Chapter 6.1.cbz",
                ChapterNumber = "6.1",
                PageNames = new List<string> { "cover.jpg", "p2.png" },
                StartPageIndex = 0,
                EndPageIndex = 1,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 6.1", "6.1"),
            },
            new()
            {
                FileName = "Chapter 6.2.cbz",
                ChapterNumber = "6.2",
                PageNames = new List<string> { "Page003.jpg", "scan_4.png", "final_page.jpg" },
                StartPageIndex = 2,
                EndPageIndex = 4,
                Metadata = new ExtractedMetadata("Test Series", "Chapter 6.2", "6.2"),
            },
        };

        // Create merged file with mixed naming conventions
        var mergedFilePath = Path.Combine(_tempDir, "Chapter 6 Merged.cbz");
        var mixedPageNames = new[]
        {
            "cover.jpg", // Simple name
            "p2.png", // Short with number
            "Page003.jpg", // Mixed case with padding
            "scan_4.png", // Underscore separator
            "final_page.jpg", // Descriptive name
        };
        CreateMergedTestCbzFileWithCustomNames(mergedFilePath, mixedPageNames);

        // Act
        List<FoundChapter> restoredChapters = await _chapterPartMerger.RestoreChapterPartsAsync(
            mergedFilePath,
            originalParts,
            _tempDir,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, restoredChapters.Count);
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 6.1.cbz"), 2);
        VerifyRestoredChapterPageCount(Path.Combine(_tempDir, "Chapter 6.2.cbz"), 3);
    }

    #endregion

    #region Helper Methods

    private FoundChapter CreateFoundChapter(string fileName, string chapterNumber)
    {
        return new FoundChapter(
            fileName,
            fileName, // Relative path same as filename for test
            ChapterStorageType.Cbz,
            new ExtractedMetadata(
                "Test Series",
                Path.GetFileNameWithoutExtension(fileName),
                chapterNumber
            )
        );
    }

    private void CreateTestCbzFiles(List<FoundChapter> chapters)
    {
        foreach (var chapter in chapters)
        {
            CreateTestCbzFile(Path.Combine(_tempDir, chapter.FileName), 3); // 3 pages each
        }
    }

    private void CreateTestCbzFile(string filePath, int pageCount)
    {
        using var fileStream = new FileStream(filePath, FileMode.Create);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Create);

        // Add test images
        for (int i = 1; i <= pageCount; i++)
        {
            var entry = archive.CreateEntry($"{i:D3}.jpg");
            using var entryStream = entry.Open();
            var imageBytes = CreateTestImageBytes(i);
            entryStream.Write(imageBytes);
        }

        // Add ComicInfo.xml
        var comicInfoEntry = archive.CreateEntry("ComicInfo.xml");
        using var comicInfoStream = comicInfoEntry.Open();
        using var writer = new StreamWriter(comicInfoStream);
        writer.Write("<?xml version=\"1.0\"?><ComicInfo><Title>Test Chapter</Title></ComicInfo>");
    }

    private void CreateMergedTestCbzFile(string filePath, string[] originalPageNames)
    {
        using var fileStream = new FileStream(filePath, FileMode.Create);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Create);

        // Add test images with 4-digit padding as the actual merge implementation does
        for (int i = 0; i < originalPageNames.Length; i++)
        {
            // Use 4-digit padding to match actual MergeChapterPartsAsync implementation
            string mergedPageName = $"{i:D4}.jpg";
            var entry = archive.CreateEntry(mergedPageName);
            using var entryStream = entry.Open();
            var imageBytes = CreateTestImageBytes(i + 1);
            entryStream.Write(imageBytes);
        }
    }

    private void CreateMergedTestCbzFileWithCustomNames(string filePath, string[] pageNames)
    {
        using var fileStream = new FileStream(filePath, FileMode.Create);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Create);

        // Add test images with the exact page names provided
        for (int i = 0; i < pageNames.Length; i++)
        {
            var entry = archive.CreateEntry(pageNames[i]);
            using var entryStream = entry.Open();
            var imageBytes = CreateTestImageBytes(i + 1);
            entryStream.Write(imageBytes);
        }
    }

    private static byte[] CreateTestImageBytes(int variant = 1)
    {
        try
        {
            // Create different test images based on variant
            Image image = variant switch
            {
                1 => Image.Black(32, 32) + 128, // Gray
                2 => Image.Black(32, 32) + 200, // Light gray
                3 => Image.Black(32, 32) + 50, // Dark gray
                _ => Image.Black(32, 32) + (variant * 30 % 255),
            };

            // Convert to JPEG bytes
            return image.JpegsaveBuffer();
        }
        catch
        {
            // Fallback: create a minimal valid JPEG
            byte[] jpegHeader = new byte[]
            {
                0xFF,
                0xD8,
                0xFF,
                0xE0,
                0x00,
                0x10,
                0x4A,
                0x46,
                0x49,
                0x46,
                0x00,
                0x01,
                0x01,
                0x01,
                0x00,
                0x48,
                0x00,
                0x48,
                0x00,
                0x00,
                0xFF,
                0xD9,
            };
            return jpegHeader;
        }
    }

    private static void VerifyRestoredChapterPageCount(string filePath, int expectedPageCount)
    {
        using var fileStream = new FileStream(filePath, FileMode.Open);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Read);

        var imageEntries = archive
            .Entries.Where(e =>
                e.Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || e.Name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                || e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        Assert.Equal(expectedPageCount, imageEntries.Count);
    }

    /// <summary>
    /// Tests that chapter restoration handles missing PageNames gracefully (backward compatibility)
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task RestoreChapterPartsAsync_WithLegacyRecordMissingPageNames_ShouldGeneratePageNames()
    {
        // Arrange
        string mergedFile = Path.Combine(_tempDir, "legacy_merged_chapter.cbz");
        CreateMergedTestCbzFile(
            mergedFile,
            new[] { "0000.jpg", "0001.jpg", "0002.jpg", "0003.jpg" }
        );

        // Create legacy-style OriginalChapterParts without PageNames (simulating old records)
        var legacyOriginalParts = new List<OriginalChapterPart>
        {
            new()
            {
                FileName = "Chapter_20.1.cbz",
                ChapterNumber = "20.1",
                StartPageIndex = 0,
                EndPageIndex = 1,
                PageNames = new List<string>(), // Empty - simulating legacy record
                Metadata = new ExtractedMetadata("Test Chapter 20.1", null, null),
            },
            new()
            {
                FileName = "Chapter_20.2.cbz",
                ChapterNumber = "20.2",
                StartPageIndex = 2,
                EndPageIndex = 3,
                PageNames = new List<string>(), // Empty - simulating legacy record
                Metadata = new ExtractedMetadata("Test Chapter 20.2", null, null),
            },
        };

        // Act
        List<FoundChapter> restoredChapters = await _chapterPartMerger.RestoreChapterPartsAsync(
            mergedFile,
            legacyOriginalParts,
            _tempDir,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, restoredChapters.Count);

        // Verify that the restoration worked despite missing PageNames
        string part1Path = Path.Combine(_tempDir, "Chapter_20.1.cbz");
        Assert.True(File.Exists(part1Path));
        VerifyRestoredChapterPageCount(part1Path, 2);

        string part2Path = Path.Combine(_tempDir, "Chapter_20.2.cbz");
        Assert.True(File.Exists(part2Path));
        VerifyRestoredChapterPageCount(part2Path, 2);
    }

    #endregion
}

/// <summary>
/// Integration tests for database operations during chapter merging
/// </summary>
public class ChapterMergeRevertServiceTests : IAsyncDisposable
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IChapterPartMerger _mockChapterPartMerger;
    private readonly ChapterMergeRevertService _revertService;
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly Library _testLibrary;
    private readonly Manga _testManga;

    public ChapterMergeRevertServiceTests()
    {
        // Create test database
        _testDb = TestDatabaseHelper.CreateDatabase();
        _dbContext = _testDb.Context;

        // Create mocks
        _mockChapterPartMerger = Substitute.For<IChapterPartMerger>();
        var mockLogger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        // Create service under test
        _revertService = new ChapterMergeRevertService(
            _dbContext,
            _mockChapterPartMerger,
            null!,
            null!,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            mockLogger,
            TestSchedulerFactory.CreateSubstitute()
        );

        // Create test data
        _testLibrary = CreateTestLibrary();
        _testManga = CreateTestManga(_testLibrary, "Test Manga");

        _dbContext.Libraries.Add(_testLibrary);
        _dbContext.MangaSeries.Add(_testManga);
        _dbContext.SaveChanges();
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CanRevertChapterAsync_WithMergedChapter_ShouldReturnTrue()
    {
        // Arrange
        var mergedChapter = CreateTestChapter(_testManga, "Chapter 8.cbz", "8");
        var mergedChapterInfo = new MergedChapterInfo
        {
            ChapterId = mergedChapter.Id,
            Chapter = mergedChapter,
            MergedChapterNumber = "8",
            OriginalParts = new List<OriginalChapterPart>(),
        };

        _dbContext.Chapters.Add(mergedChapter);
        _dbContext.MergedChapterInfos.Add(mergedChapterInfo);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        bool canRevert = await _revertService.CanRevertChapterAsync(
            mergedChapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(canRevert);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CanRevertChapterAsync_WithNormalChapter_ShouldReturnFalse()
    {
        // Arrange
        var normalChapter = CreateTestChapter(_testManga, "Chapter 9.cbz", "9");
        _dbContext.Chapters.Add(normalChapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        bool canRevert = await _revertService.CanRevertChapterAsync(
            normalChapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.False(canRevert);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetMergeInfoAsync_WithMergedChapter_ShouldReturnMergeInfo()
    {
        // Arrange
        var mergedChapter = CreateTestChapter(_testManga, "Chapter 10.cbz", "10");
        var originalParts = new List<OriginalChapterPart>
        {
            new() { FileName = "Chapter 10.1.cbz", ChapterNumber = "10.1" },
            new() { FileName = "Chapter 10.2.cbz", ChapterNumber = "10.2" },
        };

        var mergedChapterInfo = new MergedChapterInfo
        {
            ChapterId = mergedChapter.Id,
            Chapter = mergedChapter,
            MergedChapterNumber = "10",
            OriginalParts = originalParts,
        };

        _dbContext.Chapters.Add(mergedChapter);
        _dbContext.MergedChapterInfos.Add(mergedChapterInfo);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        MergedChapterInfo? result = await _revertService.GetMergeInfoAsync(
            mergedChapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal("10", result.MergedChapterNumber);
        Assert.Equal(2, result.OriginalParts.Count);
        Assert.Contains(result.OriginalParts, p => p.FileName == "Chapter 10.1.cbz");
        Assert.Contains(result.OriginalParts, p => p.FileName == "Chapter 10.2.cbz");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetMergeInfoAsync_WithNormalChapter_ShouldReturnNull()
    {
        // Arrange
        var normalChapter = CreateTestChapter(_testManga, "Chapter 11.cbz", "11");
        _dbContext.Chapters.Add(normalChapter);
        await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        MergedChapterInfo? result = await _revertService.GetMergeInfoAsync(
            normalChapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Null(result);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapterAsync_WhenRowDirectoryDiffersFromTitle_ShouldRestoreIntoTheRowsDirectory()
    {
        const string title = "Fate/stay night";
        // Guard: for a title the escaper leaves alone the two directories coincide.
        Assert.NotEqual(title, PathEscaper.EscapeFileName(title));

        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            _testLibrary.NotUpscaledLibraryPath = root;
            _testLibrary.UpscaledLibraryPath = null;
            await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

            // Explicit id: the fixtures pin id 1 and the provider sequences are not advanced past it.
            var manga = new Manga
            {
                Id = 900,
                PrimaryTitle = title,
                Library = _testLibrary,
            };
            _dbContext.MangaSeries.Add(manga);
            await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

            // The row keeps the raw-title spelling the repair bug used to persist.
            var mergedChapter = new Chapter
            {
                FileName = "Chapter 8.cbz",
                RelativePath = Path.Combine(title, "Chapter 8.cbz"),
                Manga = manga,
            };
            _dbContext.Chapters.Add(mergedChapter);

            var mergedChapterInfo = new MergedChapterInfo
            {
                Chapter = mergedChapter,
                MergedChapterNumber = "8",
                OriginalParts =
                [
                    new OriginalChapterPart
                    {
                        FileName = "Chapter 8.1.cbz",
                        StartPageIndex = 0,
                        EndPageIndex = 0,
                        PageNames = ["0001.png"],
                    },
                ],
            };
            _dbContext.MergedChapterInfos.Add(mergedChapterInfo);
            await _dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

            string mergedPath = Path.Combine(root, mergedChapter.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(mergedPath)!);
            using (ZipArchive archive = ZipFile.Open(mergedPath, ZipArchiveMode.Create))
            {
                ZipArchiveEntry page = archive.CreateEntry("0001.png");
                using Stream pageStream = page.Open();
                byte[] pageBytes = MergeTestPageFixtures.FromPayload("0001.png", [1, 2, 3]);
                pageStream.Write(pageBytes, 0, pageBytes.Length);
            }

            _mockChapterPartMerger
                .RestoreChapterPartsAsync(
                    mergedPath,
                    Arg.Any<List<OriginalChapterPart>>(),
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(new List<FoundChapter>());

            await _revertService.RevertMergedChapterAsync(
                mergedChapter,
                TestContext.Current.CancellationToken
            );

            // The parts are staged into a private sibling directory beside the merged archive
            // the row points at; publishing stays deferred until the under-gate validation.
            await _mockChapterPartMerger
                .Received(1)
                .RestoreChapterPartsAsync(
                    mergedPath,
                    Arg.Any<List<OriginalChapterPart>>(),
                    Arg.Is<string>(directory =>
                        Path.GetDirectoryName(directory) == Path.Combine(root, title)
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    #region Helper Methods

    private Library CreateTestLibrary()
    {
        return new Library
        {
            Id = 1,
            Name = "Test Library",
            NotUpscaledLibraryPath = "/test/not_upscaled",
            UpscaledLibraryPath = "/test/upscaled",
            IngestPaths = [new LibraryIngestPath { Path = "/test/ingest" }],
        };
    }

    private Manga CreateTestManga(Library library, string title)
    {
        return new Manga
        {
            Id = 1,
            PrimaryTitle = title,
            Library = library,
            LibraryId = library.Id,
            Chapters = new List<Chapter>(),
        };
    }

    private Chapter CreateTestChapter(Manga manga, string fileName, string chapterNumber)
    {
        return new Chapter
        {
            Id = TestIds.Next(),
            FileName = fileName,
            RelativePath = Path.Combine(manga.PrimaryTitle, fileName),
            Manga = manga,
            MangaId = manga.Id,
        };
    }

    #endregion
}

/// <summary>
/// Integration tests demonstrating chapter number edge cases and real-world scenarios
/// </summary>
public class ChapterNumberExtractionIntegrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public void ChapterNumberExtraction_WithRealWorldExamples_ShouldHandleAllCases()
    {
        // This tests real-world manga filename patterns that users might encounter
        var realWorldExamples = new Dictionary<string, string?>
        {
            // Standard formats
            { "One Piece - Chapter 1050.cbz", "1050" },
            { "Attack on Titan Ch. 139.cbz", "139" },
            { "My Hero Academia Chapter 350.5.cbz", "350.5" },
            // Sub-chapters (most important for this PR)
            { "Naruto Chapter 700.1.cbz", "700.1" },
            { "Demon Slayer Ch 204.2.cbz", "204.2" },
            { "One Piece Chapter 1000.3.cbz", "1000.3" },
            // Group releases with complex naming
            { "[MangaStream] One Piece - Chapter 1050 [720p].cbz", "1050" },
            { "[VIZ] My Hero Academia Ch.350.5 [Digital].cbz", "350.5" },
            { "Tokyo Ghoul:re Chapter 179.5 [MS].cbz", "179.5" },
            // International formats
            { "ワンピース 第1050話.cbz", "1050" },
            { "진격의 거인 제139화.cbz", "139" },
            { "我的英雄学院 第350.5话.cbz", "350.5" },
            // Edge cases that should work
            { "Chapter_105.1_Final.cbz", "105.1" },
            { "Ch105-2.cbz", "105.2" }, // Regex interprets dash as decimal point
            { "Episode 24.5 Special.cbz", "24.5" },
            // Cases that should return null or numbers
            { "Volume 1.cbz", "1" }, // Will extract the "1" from Volume
            { "Extras.cbz", null },
            { "Credits and Thanks.cbz", null },
            { "Cover Art.cbz", null },
        };

        foreach (var example in realWorldExamples)
        {
            // Act
            var result = ChapterNumberHelper.ExtractChapterNumber(example.Key);

            // Assert with detailed message for debugging
            Assert.True(
                result == example.Value,
                $"Expected '{example.Value}' but got '{result}' for filename: '{example.Key}'"
            );
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("105.1", "105")]
    [InlineData("350.5", "350")]
    [InlineData("1000.2", "1000")]
    [InlineData("42", "42")]
    public void BaseChapterNumberExtraction_WithSubChapters_ShouldExtractCorrectBase(
        string chapterNumber,
        string expectedBase
    )
    {
        // This tests the critical functionality for determining which chapters can be merged

        // Act - Test the conceptual logic since the method is private
        if (decimal.TryParse(chapterNumber, out decimal number))
        {
            var baseNumber = Math.Floor(number).ToString();

            // Assert
            Assert.Equal(expectedBase, baseNumber);
        }
        else
        {
            Assert.Fail($"Could not parse chapter number: {chapterNumber}");
        }
    }
}

/// <summary>
/// Tests for ComicInfo.xml preservation during chapter merge and restoration operations
/// </summary>
public class ComicInfoPreservationTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;

    public ComicInfoPreservationTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
    }

    private ApplicationDbContext CreateDbContext() => _testDb.Context;

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeAndRestoreChapters_ShouldPreserveCompleteComicInfoXml()
    {
        // Arrange
        var tempDir = Path.Combine(Path.GetTempPath(), "ComicInfoTest_" + Guid.NewGuid());
        Directory.CreateDirectory(tempDir);

        try
        {
            var logger = Substitute.For<ILogger<ChapterPartMerger>>();
            var metadataHandler = Substitute.For<IMetadataHandlingService>();
            var merger = new ChapterPartMerger(
                metadataHandler,
                Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
                logger
            );

            // Create test CBZ files with complete ComicInfo.xml
            var originalComicInfo1 = """
                <?xml version="1.0" encoding="utf-8"?>
                <ComicInfo>
                    <Series>Test Series</Series>
                    <Number>5.1</Number>
                    <Title>Part One</Title>
                    <Summary>This is a detailed summary of the chapter with plot details.</Summary>
                    <Writer>Test Author</Writer>
                    <Penciller>Test Artist</Penciller>
                    <Genre>Action, Adventure</Genre>
                    <CommunityRating>5</CommunityRating>
                    <Tags>Manga, Shonen, Test</Tags>
                    <LanguageISO>en</LanguageISO>
                    <PageCount>3</PageCount>
                </ComicInfo>
                """;

            var originalComicInfo2 = """
                <?xml version="1.0" encoding="utf-8"?>
                <ComicInfo>
                    <Series>Test Series</Series>
                    <Number>5.2</Number>
                    <Title>Part Two</Title>
                    <Summary>This is another detailed summary with different content.</Summary>
                    <Writer>Test Author</Writer>
                    <Penciller>Test Artist</Penciller>
                    <Genre>Action, Adventure</Genre>
                    <CommunityRating>4</CommunityRating>
                    <Tags>Manga, Shonen, Test</Tags>
                    <LanguageISO>en</LanguageISO>
                    <PageCount>3</PageCount>
                </ComicInfo>
                """;

            var file1 = CreateTestCbzFileWithComicInfo(
                tempDir,
                "Chapter 5.1.cbz",
                3,
                originalComicInfo1
            );
            var file2 = CreateTestCbzFileWithComicInfo(
                tempDir,
                "Chapter 5.2.cbz",
                3,
                originalComicInfo2
            );

            var foundChapters = new List<FoundChapter>
            {
                new(
                    "Chapter 5.1.cbz",
                    file1,
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Test Series", "Chapter 5.1", "5.1")
                ),
                new(
                    "Chapter 5.2.cbz",
                    file2,
                    ChapterStorageType.Cbz,
                    new ExtractedMetadata("Test Series", "Chapter 5.2", "5.2")
                ),
            };

            // Configure metadata handler to return the original ComicInfo.xml content
            metadataHandler
                .GetSeriesAndTitleFromComicInfoAsync(file1)
                .Returns(
                    Task.FromResult(new ExtractedMetadata("Test Series", "Chapter 5.1", "5.1"))
                );
            metadataHandler
                .GetSeriesAndTitleFromComicInfoAsync(file2)
                .Returns(
                    Task.FromResult(new ExtractedMetadata("Test Series", "Chapter 5.2", "5.2"))
                );

            // Configure metadata handler to write merged ComicInfo.xml
            metadataHandler
                .When(x =>
                    x.WriteComicInfoAsync(Arg.Any<ZipArchive>(), Arg.Any<ExtractedMetadata>())
                )
                .Do(callInfo =>
                {
                    var archive = callInfo.Arg<ZipArchive>();
                    var metadata = callInfo.Arg<ExtractedMetadata>();
                    var entry = archive.CreateEntry("ComicInfo.xml");
                    using var stream = entry.Open();
                    using var writer = new StreamWriter(stream);
                    writer.Write(
                        $"""
                        <?xml version="1.0" encoding="utf-8"?>
                        <ComicInfo>
                            <Series>{metadata.Series}</Series>
                            <Number>{metadata.Number}</Number>
                            <Title>{metadata.ChapterTitle}</Title>
                        </ComicInfo>
                        """
                    );
                });

            // Act - Merge the chapters
            var targetMetadata = new ExtractedMetadata("Test Series", "Chapter 5", "5");
            (FoundChapter mergedChapter, List<OriginalChapterPart> originalParts) mergeInfo =
                await merger.MergeChapterPartsAsync(
                    foundChapters,
                    tempDir,
                    tempDir,
                    "5",
                    targetMetadata,
                    cancellationToken: TestContext.Current.CancellationToken
                );

            // Verify merge info contains original ComicInfo.xml
            Assert.NotNull(mergeInfo.originalParts);
            Assert.Equal(2, mergeInfo.originalParts.Count);

            var part1 = mergeInfo.originalParts.First(p => p.FileName == "Chapter 5.1.cbz");
            var part2 = mergeInfo.originalParts.First(p => p.FileName == "Chapter 5.2.cbz");

            Assert.Contains("This is a detailed summary", part1.OriginalComicInfoXml);
            Assert.Contains("CommunityRating>5", part1.OriginalComicInfoXml);
            Assert.Contains("This is another detailed summary", part2.OriginalComicInfoXml);
            Assert.Contains("CommunityRating>4", part2.OriginalComicInfoXml);

            // Wait a moment to ensure any file handles are released
            await Task.Delay(100, TestContext.Current.CancellationToken);

            // Verify merged file exists and is accessible
            string mergedFile = Path.Combine(tempDir, mergeInfo.mergedChapter.RelativePath);
            Assert.True(File.Exists(mergedFile));

            // Delete the original files to simulate real-world restoration scenario
            // (In production, merged chapters replace the original parts)
            File.Delete(file1);
            File.Delete(file2);

            // Act - Restore the chapters
            List<FoundChapter> restoredChapters = await merger.RestoreChapterPartsAsync(
                mergedFile,
                mergeInfo.originalParts,
                tempDir,
                TestContext.Current.CancellationToken
            );

            // Assert - Verify restored ComicInfo.xml content
            Assert.Equal(2, restoredChapters.Count);

            var restoredFile1 = Path.Combine(tempDir, "Chapter 5.1.cbz");
            var restoredFile2 = Path.Combine(tempDir, "Chapter 5.2.cbz");

            Assert.True(File.Exists(restoredFile1));
            Assert.True(File.Exists(restoredFile2));

            // Verify ComicInfo.xml content in restored files
            VerifyComicInfoContent(restoredFile1, originalComicInfo1);
            VerifyComicInfoContent(restoredFile2, originalComicInfo2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RestoreChapterParts_WithLegacyRecordsWithoutComicInfo_ShouldGenerateBasicMetadata()
    {
        // Arrange - Test backward compatibility with legacy records
        var tempDir = Path.Combine(Path.GetTempPath(), "LegacyComicInfoTest_" + Guid.NewGuid());
        Directory.CreateDirectory(tempDir);

        try
        {
            var logger = Substitute.For<ILogger<ChapterPartMerger>>();
            var metadataHandler = Substitute.For<IMetadataHandlingService>();
            var merger = new ChapterPartMerger(
                metadataHandler,
                Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
                logger
            );

            // Create a merged file
            var mergedFile = CreateTestCbzFile(tempDir, "Chapter 5.cbz", 6);

            // Create legacy OriginalParts without OriginalComicInfoXml (simulating old records)
            var legacyParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 5.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 2,
                    Metadata = new ExtractedMetadata("Test Series", "Chapter 5.1", "5.1"),
                    PageNames = new List<string> { "0000.jpg", "0001.jpg", "0002.jpg" },
                    // Note: OriginalComicInfoXml is null (legacy record)
                },
                new()
                {
                    FileName = "Chapter 5.2.cbz",
                    StartPageIndex = 3,
                    EndPageIndex = 5,
                    Metadata = new ExtractedMetadata("Test Series", "Chapter 5.2", "5.2"),
                    PageNames = new List<string> { "0003.jpg", "0004.jpg", "0005.jpg" },
                    // Note: OriginalComicInfoXml is null (legacy record)
                },
            };

            // Configure metadata handler for legacy fallback
            metadataHandler
                .When(x =>
                    x.WriteComicInfoAsync(Arg.Any<ZipArchive>(), Arg.Any<ExtractedMetadata>())
                )
                .Do(callInfo =>
                {
                    var archive = callInfo.Arg<ZipArchive>();
                    var metadata = callInfo.Arg<ExtractedMetadata>();
                    var entry = archive.CreateEntry("ComicInfo.xml");
                    using var stream = entry.Open();
                    using var writer = new StreamWriter(stream);
                    writer.Write(
                        $"<ComicInfo><Series>{metadata.Series}</Series><Number>{metadata.Number}</Number></ComicInfo>"
                    );
                });

            // Wait a moment to ensure file handles are released
            await Task.Delay(100, TestContext.Current.CancellationToken);

            // Act - Restore with legacy records
            List<FoundChapter> restoredChapters = await merger.RestoreChapterPartsAsync(
                mergedFile,
                legacyParts,
                tempDir,
                TestContext.Current.CancellationToken
            );

            // Assert - Verify fallback behavior
            Assert.Equal(2, restoredChapters.Count);

            // Verify metadata handler was called for legacy fallback
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
            metadataHandler
                .Received(2)
                .WriteComicInfoAsync(Arg.Any<ZipArchive>(), Arg.Any<ExtractedMetadata>());
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed

            var restoredFile1 = Path.Combine(tempDir, "Chapter 5.1.cbz");
            var restoredFile2 = Path.Combine(tempDir, "Chapter 5.2.cbz");

            Assert.True(File.Exists(restoredFile1));
            Assert.True(File.Exists(restoredFile2));

            // Verify basic ComicInfo.xml was generated
            VerifyComicInfoBasicContent(restoredFile1, "Test Series", "5.1");
            VerifyComicInfoBasicContent(restoredFile2, "Test Series", "5.2");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    private string CreateTestCbzFileWithComicInfo(
        string directory,
        string fileName,
        int pageCount,
        string comicInfoXml
    )
    {
        var filePath = Path.Combine(directory, fileName);
        using var archive = ZipFile.Open(filePath, ZipArchiveMode.Create);

        // Add ComicInfo.xml
        var comicInfoEntry = archive.CreateEntry("ComicInfo.xml");
        using (var stream = comicInfoEntry.Open())
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(comicInfoXml);
        }

        // Add test images
        for (int i = 0; i < pageCount; i++)
        {
            var entry = archive.CreateEntry($"{i:D4}.jpg");
            using var stream = entry.Open();
            GenerateTestImage().WriteToStream(stream, ".jpg");
        }

        return filePath;
    }

    private void VerifyComicInfoContent(string cbzFilePath, string expectedComicInfoXml)
    {
        using var archive = ZipFile.OpenRead(cbzFilePath);
        var comicInfoEntry = archive.GetEntry("ComicInfo.xml");

        Assert.NotNull(comicInfoEntry);

        using var stream = comicInfoEntry.Open();
        using var reader = new StreamReader(stream);
        var actualComicInfo = reader.ReadToEnd();

        // Verify key elements are preserved
        Assert.Contains("CommunityRating", actualComicInfo);
        Assert.Contains("Summary", actualComicInfo);
        Assert.Contains("Writer", actualComicInfo);
        Assert.Contains("Tags", actualComicInfo);
    }

    private void VerifyComicInfoBasicContent(
        string cbzFilePath,
        string expectedSeries,
        string expectedNumber
    )
    {
        using var archive = ZipFile.OpenRead(cbzFilePath);
        var comicInfoEntry = archive.GetEntry("ComicInfo.xml");

        Assert.NotNull(comicInfoEntry);

        using var stream = comicInfoEntry.Open();
        using var reader = new StreamReader(stream);
        var actualComicInfo = reader.ReadToEnd();

        Assert.Contains($"<Series>{expectedSeries}</Series>", actualComicInfo);
        Assert.Contains($"<Number>{expectedNumber}</Number>", actualComicInfo);
    }

    private string CreateTestCbzFile(string directory, string fileName, int pageCount)
    {
        var filePath = Path.Combine(directory, fileName);
        using var archive = ZipFile.Open(filePath, ZipArchiveMode.Create);

        // Add test images
        for (int i = 0; i < pageCount; i++)
        {
            var entry = archive.CreateEntry($"{i:D4}.jpg");
            using var stream = entry.Open();
            GenerateTestImage().WriteToStream(stream, ".jpg");
        }

        return filePath;
    }

    private Image GenerateTestImage()
    {
        try
        {
            return Image.Black(32, 32) + 128; // Gray test image
        }
        catch
        {
            // Fallback to minimal test image
            return Image.Black(1, 1);
        }
    }
}

/// <summary>
/// Tests for upscaled chapter handling during merge and restoration operations
/// </summary>
public class UpscaledChapterHandlingTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;

    public UpscaledChapterHandlingTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
    }

    private ApplicationDbContext CreateDbContext() => _testDb.Context;

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithUpscaledVersion_ShouldRestoreUpscaledParts()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();

        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = Path.GetTempPath(),
            UpscaledLibraryPath = Path.Combine(Path.GetTempPath(), "upscaled"),
        };

        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };

        var upscalerProfile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(upscalerProfile);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create temporary directories
        var notUpscaledDir = Path.Combine(
            Path.GetTempPath(),
            "test_not_upscaled_" + Guid.NewGuid()
        );
        var upscaledDir = Path.Combine(Path.GetTempPath(), "test_upscaled_" + Guid.NewGuid());
        Directory.CreateDirectory(notUpscaledDir);
        Directory.CreateDirectory(upscaledDir);
        Directory.CreateDirectory(Path.Combine(upscaledDir, "Test Manga"));

        try
        {
            library.NotUpscaledLibraryPath = notUpscaledDir;
            library.UpscaledLibraryPath = upscaledDir;

            // Create merged chapter with upscaled version
            var mergedChapterPath = Path.Combine(notUpscaledDir, "Test Manga", "Chapter 5.cbz");
            var upscaledMergedChapterPath = Path.Combine(
                upscaledDir,
                "Test Manga",
                "Chapter 5.cbz"
            );

            Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);

            // Create regular merged file
            CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 5.cbz", 6);

            // Create upscaled merged file (simulating upscaler output)
            CreateTestCbzFile(
                Path.GetDirectoryName(upscaledMergedChapterPath)!,
                "Chapter 5.cbz",
                6
            );

            // Add upscaler.json to upscaled file
            await using (
                ZipArchive archive = await ZipFile.OpenAsync(
                    upscaledMergedChapterPath,
                    ZipArchiveMode.Update,
                    TestContext.Current.CancellationToken
                )
            )
            {
                var upscalerEntry = archive.CreateEntry("upscaler.json");
                await using Stream stream = await upscalerEntry.OpenAsync(
                    TestContext.Current.CancellationToken
                );
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync("""{"profile": "Test Profile", "scale": 2}""");
            }

            var chapter = new Chapter
            {
                FileName = "Chapter 5.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.cbz"),
                Manga = manga,
                IsUpscaled = true,
                UpscalerProfile = upscalerProfile,
            };

            var mergeInfo = new MergedChapterInfo
            {
                Chapter = chapter,
                OriginalParts = new List<OriginalChapterPart>
                {
                    new()
                    {
                        FileName = "Chapter 5.1.cbz",
                        StartPageIndex = 0,
                        EndPageIndex = 2,
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 5.1", "5.1"),
                        PageNames = new List<string> { "0000.jpg", "0001.jpg", "0002.jpg" },
                    },
                    new()
                    {
                        FileName = "Chapter 5.2.cbz",
                        StartPageIndex = 3,
                        EndPageIndex = 5,
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 5.2", "5.2"),
                        PageNames = new List<string> { "0003.jpg", "0004.jpg", "0005.jpg" },
                    },
                },
            };

            context.Chapters.Add(chapter);
            context.MergedChapterInfos.Add(mergeInfo);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);

            // Create services
            var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
            var taskQueue = Substitute.For<ITaskQueue>();
            var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
            var upscalerJsonService = Substitute.For<IUpscalerJsonHandlingService>();
            var metadataHandler = Substitute.For<IMetadataHandlingService>();
            var partMergerLogger = Substitute.For<ILogger<ChapterPartMerger>>();

            var chapterPartMerger = new ChapterPartMerger(
                metadataHandler,
                Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
                partMergerLogger
            );
            var revertService = new ChapterMergeRevertService(
                context,
                chapterPartMerger,
                chapterChangedNotifier,
                upscalerJsonService,
                taskQueue,
                Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
                logger,
                TestSchedulerFactory.CreateSubstitute()
            );

            // Act - Revert the merged chapter
            List<Chapter> restoredChapters = await revertService.RevertMergedChapterAsync(
                chapter,
                TestContext.Current.CancellationToken
            );

            // Assert - Verify both regular and upscaled parts were restored
            Assert.Equal(2, restoredChapters.Count);

            // Verify regular restored files exist
            Assert.True(File.Exists(Path.Combine(notUpscaledDir, "Test Manga", "Chapter 5.1.cbz")));
            Assert.True(File.Exists(Path.Combine(notUpscaledDir, "Test Manga", "Chapter 5.2.cbz")));

            // Verify upscaled restored files exist
            Assert.True(File.Exists(Path.Combine(upscaledDir, "Test Manga", "Chapter 5.1.cbz")));
            Assert.True(File.Exists(Path.Combine(upscaledDir, "Test Manga", "Chapter 5.2.cbz")));

            // Verify merged files were deleted
            Assert.False(File.Exists(mergedChapterPath));
            Assert.False(File.Exists(upscaledMergedChapterPath));

            // Verify upscaler.json was added to restored upscaled parts. The merged marker in
            // this fixture is invalid, so the per-page slices degrade to unknown records; the
            // full-set overload still receives both parts' reindexed page lists.
            _ = upscalerJsonService
                .Received(2)
                .WriteUpscalerJsonToChapterAsync(
                    Arg.Any<string>(),
                    Arg.Is<UpscalerProfile>(p => p.Name == "Test Profile"),
                    Arg.Any<IReadOnlyList<PageUpscaleMetadata>>(),
                    Arg.Any<CancellationToken>()
                );

            // Verify database state
            var remainingChapters = context.Chapters.Where(c => c.MangaId == manga.Id).ToList();
            Assert.Equal(2, remainingChapters.Count);
            Assert.All(remainingChapters, c => Assert.True(c.IsUpscaled));
            Assert.All(remainingChapters, c =>
                Assert.Equal(upscalerProfile.Id, c.UpscalerProfileId)
            );
        }
        finally
        {
            if (Directory.Exists(notUpscaledDir))
            {
                Directory.Delete(notUpscaledDir, true);
            }

            if (Directory.Exists(upscaledDir))
            {
                Directory.Delete(upscaledDir, true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithoutUpscaledVersion_ShouldOnlyRestoreRegularParts()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();

        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = Path.GetTempPath(),
            UpscaledLibraryPath = null, // No upscaled path
        };

        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tempDir = Path.Combine(Path.GetTempPath(), "test_regular_only_" + Guid.NewGuid());
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(Path.Combine(tempDir, "Test Manga"));

        try
        {
            library.NotUpscaledLibraryPath = tempDir;

            // Create merged chapter (regular only)
            var mergedChapterPath = Path.Combine(tempDir, "Test Manga", "Chapter 5.cbz");
            CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 5.cbz", 6);

            var chapter = new Chapter
            {
                FileName = "Chapter 5.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.cbz"),
                Manga = manga,
                IsUpscaled = false,
            };

            var mergeInfo = new MergedChapterInfo
            {
                Chapter = chapter,
                OriginalParts = new List<OriginalChapterPart>
                {
                    new()
                    {
                        FileName = "Chapter 5.1.cbz",
                        StartPageIndex = 0,
                        EndPageIndex = 2,
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 5.1", "5.1"),
                        PageNames = new List<string> { "0000.jpg", "0001.jpg", "0002.jpg" },
                    },
                    new()
                    {
                        FileName = "Chapter 5.2.cbz",
                        StartPageIndex = 3,
                        EndPageIndex = 5,
                        Metadata = new ExtractedMetadata("Test Manga", "Chapter 5.2", "5.2"),
                        PageNames = new List<string> { "0003.jpg", "0004.jpg", "0005.jpg" },
                    },
                },
            };

            context.Chapters.Add(chapter);
            context.MergedChapterInfos.Add(mergeInfo);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);

            // Create services
            var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
            var taskQueue = Substitute.For<ITaskQueue>();
            var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
            var upscalerJsonService = Substitute.For<IUpscalerJsonHandlingService>();
            var metadataHandler = Substitute.For<IMetadataHandlingService>();
            var partMergerLogger = Substitute.For<ILogger<ChapterPartMerger>>();

            var chapterPartMerger = new ChapterPartMerger(
                metadataHandler,
                Substitute.For<IStringLocalizer<ChapterPartMerger>>(),
                partMergerLogger
            );
            var revertService = new ChapterMergeRevertService(
                context,
                chapterPartMerger,
                chapterChangedNotifier,
                upscalerJsonService,
                taskQueue,
                Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
                logger,
                TestSchedulerFactory.CreateSubstitute()
            );

            // Act - Revert the merged chapter
            List<Chapter> restoredChapters = await revertService.RevertMergedChapterAsync(
                chapter,
                TestContext.Current.CancellationToken
            );

            // Assert - Verify only regular parts were restored
            Assert.Equal(2, restoredChapters.Count);

            // Verify regular restored files exist
            Assert.True(File.Exists(Path.Combine(tempDir, "Test Manga", "Chapter 5.1.cbz")));
            Assert.True(File.Exists(Path.Combine(tempDir, "Test Manga", "Chapter 5.2.cbz")));

            // Verify merged file was deleted
            Assert.False(File.Exists(mergedChapterPath));

            // Verify no upscaler.json calls were made
            _ = upscalerJsonService
                .DidNotReceive()
                .WriteUpscalerJsonToChapterAsync(
                    Arg.Any<string>(),
                    Arg.Any<UpscalerProfile>(),
                    Arg.Any<CancellationToken>()
                );

            // Verify database state
            var remainingChapters = context.Chapters.Where(c => c.MangaId == manga.Id).ToList();
            Assert.Equal(2, remainingChapters.Count);
            Assert.All(remainingChapters, c => Assert.False(c.IsUpscaled));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    private string CreateTestCbzFile(string directory, string fileName, int pageCount)
    {
        var filePath = Path.Combine(directory, fileName);
        using var archive = ZipFile.Open(filePath, ZipArchiveMode.Create);

        // Add test images
        for (int i = 0; i < pageCount; i++)
        {
            var entry = archive.CreateEntry($"{i:D4}.jpg");
            using var stream = entry.Open();
            GenerateTestImage().WriteToStream(stream, ".jpg");
        }

        return filePath;
    }

    private Image GenerateTestImage()
    {
        try
        {
            return Image.Black(32, 32) + 128; // Gray test image
        }
        catch
        {
            // Fallback to minimal test image
            return Image.Black(1, 1);
        }
    }
}

/// <summary>
/// Simple disposable scope for organizing test outputs
/// </summary>
public class TestScope : IDisposable
{
    public TestScope(string description)
    {
        // This is just for test organization, no actual implementation needed
    }

    public void Dispose()
    {
        // No cleanup needed for test scope
    }
}

/// <summary>
/// Tests for partial upscaling functionality during chapter merging operations
/// </summary>
public class PartialUpscalingMergeTests : IAsyncDisposable
{
    private readonly string _tempDir;
    private readonly TestDatabaseHelper.TestDbContext _testDb;

    public PartialUpscalingMergeTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "partial_upscaling_tests_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_tempDir);
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    private ApplicationDbContext CreateDbContext() => _testDb.Context;

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HandleUpscaledChapterMerging_WithPartiallyUpscaledParts_ShouldCreatePartialMergeAndScheduleRepairTask()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var logger = Substitute.For<ILogger<ChapterMergeCoordinator>>();
        var metadataHandling = Substitute.For<IMetadataHandlingService>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        var taskQueueStub = Substitute.For<ITaskQueue>();

        var coordinator = new ChapterMergeCoordinator(
            context,
            chapterPartMerger,
            upscaleTaskManager,
            taskQueueStub,
            metadataHandling,
            PublishingFileSystem.Create(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            logger,
            TestSchedulerFactory.CreateSubstitute()
        );

        // Create test library and manga
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = Path.Combine(_tempDir, "regular"),
            UpscaledLibraryPath = Path.Combine(_tempDir, "upscaled"),
            UpscaleOnIngest = true,
        };

        // Provide an upscaler profile so task manager can schedule repair tasks
        var upscalerProfile = new UpscalerProfile
        {
            Name = "Test Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        library.UpscalerProfile = upscalerProfile;

        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };

        context.Libraries.Add(library);
        context.UpscalerProfiles.Add(upscalerProfile);
        context.MangaSeries.Add(manga);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create directories
        Directory.CreateDirectory(library.NotUpscaledLibraryPath);
        Directory.CreateDirectory(library.UpscaledLibraryPath!);
        var upscaledSeriesPath = Path.Combine(library.UpscaledLibraryPath, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesPath);

        // Create test merge info with 3 parts
        var testMetadata = new ExtractedMetadata("Test Manga", "Chapter 5", "5");
        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 5.cbz",
                "Test Manga/Chapter 5.cbz",
                ChapterStorageType.Cbz,
                testMetadata
            ),
            new List<OriginalChapterPart>
            {
                new() { FileName = "Chapter 5.1.cbz", PageNames = ["001.jpg", "002.jpg"] },
                new() { FileName = "Chapter 5.2.cbz", PageNames = ["003.jpg", "004.jpg"] },
                new() { FileName = "Chapter 5.3.cbz", PageNames = ["005.jpg", "006.jpg"] },
            },
            "5"
        );

        // Create upscaled files for only 2 out of 3 parts (partial scenario)
        CreateTestCbzFile(upscaledSeriesPath, "Chapter 5.1.cbz", 2);
        CreateTestCbzFile(upscaledSeriesPath, "Chapter 5.2.cbz", 2);
        // Chapter 5.3.cbz is missing - this creates the partial scenario

        // Mock the merge operation to return a successful partial merge
        var mockTestMetadata = new ExtractedMetadata("Test Manga", "Chapter 5", "5");
        var mockMergedChapter = new FoundChapter(
            "Chapter 5.cbz",
            "Test Manga/Chapter 5.cbz",
            ChapterStorageType.Cbz,
            mockTestMetadata
        );
        chapterPartMerger
            .MergeChapterPartsAsync(
                Arg.Any<List<FoundChapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ExtractedMetadata>(),
                Arg.Any<Func<FoundChapter, string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns((mockMergedChapter, new List<OriginalChapterPart>()));

        var chapters = new List<Chapter>
        {
            new()
            {
                FileName = "Chapter 5.1.cbz",
                Manga = manga,
                RelativePath = Path.Combine("Test Manga", "Chapter 5.1.cbz"),
            },
            new()
            {
                FileName = "Chapter 5.2.cbz",
                Manga = manga,
                RelativePath = Path.Combine("Test Manga", "Chapter 5.2.cbz"),
            },
            new()
            {
                FileName = "Chapter 5.3.cbz",
                Manga = manga,
                RelativePath = Path.Combine("Test Manga", "Chapter 5.3.cbz"),
            },
        };

        // Persist chapters so they have valid IDs for task manager logic
        context.Chapters.AddRange(chapters);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Act
        var result = await CallHandleUpscaledChapterMergingAsync(
            coordinator,
            chapters,
            mergeInfo,
            library
        );

        // Now route through the real task manager to verify a RepairUpscaleTask is enqueued
        var taskQueue = Substitute.For<ITaskQueue>();
        var taskManagerLogger = Substitute.For<ILogger<ChapterMergeUpscaleTaskManager>>();

        // Build minimal services to satisfy UnifiedTaskScheduler / TestSchedulerFactory
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(context);
        services.AddTestUnifiedTaskScheduler();
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var scheduler = TestSchedulerFactory.Create(scopeFactory);
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        var realTaskManager = new ChapterMergeUpscaleTaskManager(
            context,
            taskQueue,
            splitCoordinator,
            taskManagerLogger,
            scheduler
        );

        await realTaskManager.HandleUpscaleTaskManagementAsync(
            chapters,
            mergeInfo,
            library,
            result,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.True(result.IsPartialMerge);
        Assert.Equal(2, result.UpscaledPartsCount);
        Assert.Equal(1, result.MissingPartsCount);
        Assert.Equal(3, result.TotalPartsCount);

        // Verify a repair task was scheduled for the merged chapter due to partial upscaling
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<PrepareRepairTask>(context, chapters.First().Id)
                .AnyAsync(TestContext.Current.CancellationToken)
        );

        // Verify that chapterPartMerger.MergeChapterPartsAsync was called for the partial merge
        await chapterPartMerger
            .Received(1)
            .MergeChapterPartsAsync(
                Arg.Is<List<FoundChapter>>(list => list.Count == 2), // Only 2 upscaled parts
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ExtractedMetadata>(),
                Arg.Any<Func<FoundChapter, string>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HandleUpscaleTaskManagement_ShouldCleanupSplitTasks_WhenMerging()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);

        var chapter = new Chapter
        {
            FileName = "Chapter 11.cbz",
            Manga = manga,
            RelativePath = Path.Combine("Test Manga", "Chapter 11.cbz"),
        };
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Add a pending split detection task to the database
        var splitTask = new DetectSplitCandidatesTask(chapter.Id, 1);
        var persistedTask = new PersistedTask
        {
            Data = splitTask,
            Status = PersistedTaskStatus.Pending,
        };
        context.PersistedTasks.Add(persistedTask);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 11.cbz",
                "Test Manga/Chapter 11.cbz",
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Test Manga", "Chapter 11", "11")
            ),
            new List<OriginalChapterPart>(),
            "11"
        );

        var taskQueue = Substitute.For<ITaskQueue>();

        // Build minimal services to satisfy UnifiedTaskScheduler / TestSchedulerFactory
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(context);
        services.AddTestUnifiedTaskScheduler();
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var scheduler = TestSchedulerFactory.Create(scopeFactory);
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        var taskManagerLogger = Substitute.For<ILogger<ChapterMergeUpscaleTaskManager>>();
        var taskManager = new ChapterMergeUpscaleTaskManager(
            context,
            taskQueue,
            splitCoordinator,
            taskManagerLogger,
            scheduler
        );

        // Act
        await taskManager.HandleUpscaleTaskManagementAsync(
            new List<Chapter> { chapter },
            mergeInfo,
            library,
            null,
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify split detection task was removed from task queue
        await taskQueue
            .Received(1)
            .RemoveTaskAsync(Arg.Is<PersistedTask>(t => t.Id == persistedTask.Id));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HandleUpscaleTaskManagement_ShouldScheduleSplitDetection_WhenMergedChapterNeedsIt()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var library = CreateTestLibrary();
        library.StripDetectionMode = StripDetectionMode.DetectAndApply;

        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);

        var chapter = new Chapter
        {
            FileName = "Chapter 10.cbz",
            Manga = manga,
            RelativePath = Path.Combine("Test Manga", "Chapter 10.cbz"),
        };
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 10.cbz",
                "Test Manga/Chapter 10.cbz",
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Test Manga", "Chapter 10", "10")
            ),
            new List<OriginalChapterPart>(),
            "10"
        );

        var taskQueue = Substitute.For<ITaskQueue>();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(context);
        services.AddTestUnifiedTaskScheduler();
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var scheduler = TestSchedulerFactory.Create(scopeFactory);
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();
        var taskManagerLogger = Substitute.For<ILogger<ChapterMergeUpscaleTaskManager>>();

        // Configure split coordinator to say split detection IS needed
        splitCoordinator
            .EnqueueDetectionIfPlausibleAsync(chapter.Id, context, Arg.Any<CancellationToken>())
            .Returns(true);

        var taskManager = new ChapterMergeUpscaleTaskManager(
            context,
            taskQueue,
            splitCoordinator,
            taskManagerLogger,
            scheduler
        );

        // Act
        await taskManager.HandleUpscaleTaskManagementAsync(
            new List<Chapter> { chapter },
            mergeInfo,
            library,
            null,
            TestContext.Current.CancellationToken
        );

        // Assert
        // Verify split detection was enqueued
        await splitCoordinator
            .Received(1)
            .EnqueueDetectionIfPlausibleAsync(chapter.Id, context, Arg.Any<CancellationToken>());

        // Verify upscaling-related tasks were NOT enqueued directly
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<RepairUpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HandleUpscaledChapterMerging_WithAllPartsUpscaled_ShouldCreateCompleteMerge()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var logger = Substitute.For<ILogger<ChapterMergeCoordinator>>();
        var metadataHandling = Substitute.For<IMetadataHandlingService>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        var taskQueueStub2 = Substitute.For<ITaskQueue>();

        var coordinator = new ChapterMergeCoordinator(
            context,
            chapterPartMerger,
            upscaleTaskManager,
            taskQueueStub2,
            metadataHandling,
            PublishingFileSystem.Create(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            logger,
            TestSchedulerFactory.CreateSubstitute()
        );

        // Create test setup
        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };

        var upscaledSeriesPath = Path.Combine(library.UpscaledLibraryPath!, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesPath);

        var testMetadata2 = new ExtractedMetadata("Test Manga", "Chapter 7", "7");
        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 7.cbz",
                "Test Manga/Chapter 7.cbz",
                ChapterStorageType.Cbz,
                testMetadata2
            ),
            new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 7.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 7.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
            },
            "7"
        );

        // Create upscaled files for ALL parts (complete scenario)
        CreateTestCbzFile(upscaledSeriesPath, "Chapter 7.1.cbz", 1);
        CreateTestCbzFile(upscaledSeriesPath, "Chapter 7.2.cbz", 1);

        // Mock successful merge
        var mockTestMetadata2 = new ExtractedMetadata("Test Manga", "Chapter 7", "7");
        var mockMergedChapter = new FoundChapter(
            "Chapter 7.cbz",
            "Test Manga/Chapter 7.cbz",
            ChapterStorageType.Cbz,
            mockTestMetadata2
        );
        chapterPartMerger
            .MergeChapterPartsAsync(
                Arg.Any<List<FoundChapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ExtractedMetadata>(),
                Arg.Any<Func<FoundChapter, string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns((mockMergedChapter, new List<OriginalChapterPart>()));

        var chapters = new List<Chapter>
        {
            new()
            {
                FileName = "Chapter 7.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 7.1.cbz"),
                Manga = manga,
            },
            new()
            {
                FileName = "Chapter 7.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 7.2.cbz"),
                Manga = manga,
            },
        };

        // Act
        var result = await CallHandleUpscaledChapterMergingAsync(
            coordinator,
            chapters,
            mergeInfo,
            library
        );

        // Assert
        Assert.False(result.IsPartialMerge);
        Assert.True(result.HasUpscaledContent);
        Assert.Equal(2, result.UpscaledPartsCount);
        Assert.Equal(0, result.MissingPartsCount);
        Assert.Equal(2, result.TotalPartsCount);

        // Verify that all parts were merged
        await chapterPartMerger
            .Received(1)
            .MergeChapterPartsAsync(
                Arg.Is<List<FoundChapter>>(list => list.Count == 2),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ExtractedMetadata>(),
                Arg.Any<Func<FoundChapter, string>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HandleUpscaledChapterMerging_WithNoUpscaledParts_ShouldReturnNoUpscaledContent()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var logger = Substitute.For<ILogger<ChapterMergeCoordinator>>();
        var metadataHandling = Substitute.For<IMetadataHandlingService>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        var taskQueueStub3 = Substitute.For<ITaskQueue>();

        var coordinator = new ChapterMergeCoordinator(
            context,
            chapterPartMerger,
            upscaleTaskManager,
            taskQueueStub3,
            metadataHandling,
            PublishingFileSystem.Create(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            logger,
            TestSchedulerFactory.CreateSubstitute()
        );

        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };

        var testMetadata3 = new ExtractedMetadata("Test Manga", "Chapter 8", "8");
        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 8.cbz",
                "Test Manga/Chapter 8.cbz",
                ChapterStorageType.Cbz,
                testMetadata3
            ),
            new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 8.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 8.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
            },
            "8"
        );

        // Don't create any upscaled files - no upscaled content scenario

        var chapters = new List<Chapter>
        {
            new() { FileName = "Chapter 8.1.cbz", Manga = manga },
            new() { FileName = "Chapter 8.2.cbz", Manga = manga },
        };

        // Act
        var result = await CallHandleUpscaledChapterMergingAsync(
            coordinator,
            chapters,
            mergeInfo,
            library
        );

        // Assert
        Assert.False(result.HasUpscaledContent);
        Assert.False(result.IsPartialMerge);
        Assert.Equal(0, result.UpscaledPartsCount);
        Assert.Equal(0, result.MissingPartsCount);
        Assert.Equal(0, result.TotalPartsCount);

        // Verify that no merge operations were attempted
        await chapterPartMerger
            .DidNotReceive()
            .MergeChapterPartsAsync(
                Arg.Any<List<FoundChapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ExtractedMetadata>(),
                Arg.Any<Func<FoundChapter, string>?>(),
                Arg.Any<CancellationToken>()
            );

        // And no repair scheduling should occur
        await upscaleTaskManager
            .DidNotReceive()
            .HandleUpscaleTaskManagementAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<MergeInfo>(),
                Arg.Any<Library>(),
                Arg.Any<UpscaledMergeResult>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessAdditionToExistingMergedChapter_WithStripDetection_ShouldQueueSplitDetectionAndDeferUpscale()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var logger = Substitute.For<ILogger<ChapterMergeCoordinator>>();
        var metadataHandling = Substitute.For<IMetadataHandlingService>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        var taskQueue = Substitute.For<ITaskQueue>();
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();

        var coordinator = new ChapterMergeCoordinator(
            context,
            chapterPartMerger,
            upscaleTaskManager,
            taskQueue,
            metadataHandling,
            PublishingFileSystem.Create(),
            splitCoordinator,
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            logger,
            CreateScheduler(context)
        );

        var library = CreateTestLibrary();
        library.UpscaleOnIngest = true;
        library.StripDetectionMode = StripDetectionMode.DetectAndApply;

        var upscalerProfile = new UpscalerProfile
        {
            Name = "Test Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        library.UpscalerProfile = upscalerProfile;
        context.UpscalerProfiles.Add(upscalerProfile);
        context.Libraries.Add(library);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            ShouldUpscale = true,
        };
        context.MangaSeries.Add(manga);

        var existingMergedChapter = new Chapter
        {
            FileName = "Chapter 12.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 12.cbz"),
            Manga = manga,
            IsUpscaled = false,
        };
        context.Chapters.Add(existingMergedChapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        splitCoordinator
            .EnqueueDetectionIfPlausibleAsync(
                existingMergedChapter.Id,
                context,
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        // Act
        // Invoke HandleExistingMergedChapterUpscalingAsync via reflection
        var method = typeof(ChapterMergeCoordinator).GetMethod(
            "HandleExistingMergedChapterUpscalingAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        );
        Assert.NotNull(method);

        var task = (Task)
            method.Invoke(
                coordinator,
                new object[]
                {
                    existingMergedChapter,
                    library,
                    new List<string>(),
                    TestContext.Current.CancellationToken,
                }
            )!;
        await task;

        // Assert
        // Verify split detection was enqueued
        await splitCoordinator
            .Received(1)
            .EnqueueDetectionIfPlausibleAsync(
                existingMergedChapter.Id,
                context,
                Arg.Any<CancellationToken>()
            );

        // Verify UpscaleTask was deferred and NOT enqueued
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HandleExistingMergedChapterUpscaling_TransitionToNotUpscaled_ClearsStalePageRowsAndSyncState()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var logger = Substitute.For<ILogger<ChapterMergeCoordinator>>();
        var metadataHandling = Substitute.For<IMetadataHandlingService>();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        var taskQueue = Substitute.For<ITaskQueue>();
        var splitCoordinator = Substitute.For<ISplitProcessingCoordinator>();

        var coordinator = new ChapterMergeCoordinator(
            context,
            chapterPartMerger,
            upscaleTaskManager,
            taskQueue,
            metadataHandling,
            PublishingFileSystem.Create(),
            splitCoordinator,
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            logger,
            CreateScheduler(context)
        );

        var library = CreateTestLibrary();
        library.UpscaleOnIngest = true;

        var upscalerProfile = new UpscalerProfile
        {
            Name = "Test Profile",
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Avif,
            Quality = 80,
        };
        library.UpscalerProfile = upscalerProfile;
        context.UpscalerProfiles.Add(upscalerProfile);
        context.Libraries.Add(library);

        var manga = new Manga
        {
            PrimaryTitle = "Test Manga",
            Library = library,
            ShouldUpscale = true,
        };
        context.MangaSeries.Add(manga);

        // An existing UPSAALED merged chapter: the transition flips it to not-upscaled.
        var existingMergedChapter = new Chapter
        {
            FileName = "Chapter 12.cbz",
            RelativePath = Path.Combine("Test Manga", "Chapter 12.cbz"),
            Manga = manga,
            IsUpscaled = true,
        };
        context.Chapters.Add(existingMergedChapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Stale metadata describing the upscaled archive the transition invalidates.
        var page0 = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
        {
            ChapterId = existingMergedChapter.Id,
            PageIndex = 0,
        };
        var page1 = new MangaIngestWithUpscaling.Data.LibraryManagement.ChapterPage
        {
            ChapterId = existingMergedChapter.Id,
            PageIndex = 1,
        };
        context.ChapterPages.AddRange(page0, page1);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        context.ChapterPageUpscales.AddRange(
            new ChapterPageUpscale { ChapterPageId = page0.Id, Quality = 90 },
            new ChapterPageUpscale { ChapterPageId = page1.Id, Quality = 80 }
        );
        context.ChapterUpscaleSyncStates.Add(
            new ChapterUpscaleSyncState
            {
                ChapterId = existingMergedChapter.Id,
                Status = ChapterUpscaleSyncStatus.Synced,
            }
        );
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The outdated upscaled archive exists: the transition queues its removal.
        string upscaledPath = ChapterArchivePath.In(
            existingMergedChapter,
            library.UpscaledLibraryPath!
        );
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);
        await File.WriteAllTextAsync(
            upscaledPath,
            "outdated-upscaled",
            TestContext.Current.CancellationToken
        );

        var deferredDeletions = new List<string>();

        // Act
        // Invoke HandleExistingMergedChapterUpscalingAsync via reflection
        var method = typeof(ChapterMergeCoordinator).GetMethod(
            "HandleExistingMergedChapterUpscalingAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        );
        Assert.NotNull(method);

        var task = (Task)
            method.Invoke(
                coordinator,
                new object[]
                {
                    existingMergedChapter,
                    library,
                    deferredDeletions,
                    TestContext.Current.CancellationToken,
                }
            )!;
        await task;

        // The caller's SaveChanges persists the flag and the staged row deletions together —
        // the transition never commits without its cleanup.
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Assert
        Chapter reloaded = await context
            .Chapters.AsNoTracking()
            .SingleAsync(
                c => c.Id == existingMergedChapter.Id,
                TestContext.Current.CancellationToken
            );
        Assert.False(reloaded.IsUpscaled);
        Assert.Equal(
            0,
            await context.ChapterPageUpscales.CountAsync(
                p => p.ChapterPage.ChapterId == existingMergedChapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal(
            0,
            await context.ChapterUpscaleSyncStates.CountAsync(
                s => s.ChapterId == existingMergedChapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        // The outdated upscaled archive is queued for removal and the re-upscale is queued.
        Assert.Contains(upscaledPath, deferredDeletions);
        Assert.Equal(
            1,
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(
                    context,
                    existingMergedChapter.Id,
                    [PersistedTaskStatus.Pending]
                )
                .CountAsync(TestContext.Current.CancellationToken)
        );
    }

    private static MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.UnifiedTaskScheduler CreateScheduler(
        ApplicationDbContext db
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddTestUnifiedTaskScheduler();
        return TestSchedulerFactory.Create(services.BuildServiceProvider());
    }

    private Library CreateTestLibrary()
    {
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = Path.Combine(_tempDir, "regular"),
            UpscaledLibraryPath = Path.Combine(_tempDir, "upscaled"),
        };

        Directory.CreateDirectory(library.NotUpscaledLibraryPath);
        Directory.CreateDirectory(library.UpscaledLibraryPath!);

        return library;
    }

    private void CreateTestCbzFile(string directory, string fileName, int pageCount)
    {
        string filePath = Path.Combine(directory, fileName);
        using var zip = ZipFile.Open(filePath, ZipArchiveMode.Create);

        for (int i = 1; i <= pageCount; i++)
        {
            var entry = zip.CreateEntry($"{i:D3}.jpg");
            using var stream = entry.Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(".jpg", CreateTestImageBytes());
            stream.Write(pageBytes, 0, pageBytes.Length);
        }

        // Add ComicInfo.xml
        var comicInfoEntry = zip.CreateEntry("ComicInfo.xml");
        using var comicInfoStream = comicInfoEntry.Open();
        using var comicInfoWriter = new StreamWriter(comicInfoStream);
        comicInfoWriter.Write(
            "<?xml version=\"1.0\"?><ComicInfo><Title>Test Chapter</Title></ComicInfo>"
        );
    }

    private static byte[] CreateTestImageBytes(int variant = 1)
    {
        try
        {
            // Create a simple test image using NetVips and convert to byte array
            var image = Image.Black(32, 32) + 128; // Gray test image
            return image.JpegsaveBuffer();
        }
        catch
        {
            // Fallback to minimal JPEG bytes
            return [0xFF, 0xD8, 0xFF, 0xD9]; // Minimal JPEG
        }
    }

    // Helper method to call the private method using reflection
    private async Task<UpscaledMergeResult> CallHandleUpscaledChapterMergingAsync(
        ChapterMergeCoordinator coordinator,
        List<Chapter> chapters,
        MergeInfo mergeInfo,
        Library library
    )
    {
        var method = typeof(ChapterMergeCoordinator).GetMethod(
            "HandleUpscaledChapterMergingAsync",
            BindingFlags.NonPublic | BindingFlags.Instance
        );

        Assert.NotNull(method);

        var invokeResult = method!.Invoke(
            coordinator,
            new object?[]
            {
                chapters,
                mergeInfo,
                library,
                library.NotUpscaledLibraryPath,
                chapters.ToDictionary(c => c.FileName, c => c.RelativePath),
                new List<string>(),
                null,
                CancellationToken.None,
            }
        );
        Assert.NotNull(invokeResult);
        var task = (Task<UpscaledMergeResult>)invokeResult!;
        var result = await task;
        return result;
    }
}

/// <summary>
/// Tests for the corner cases in chapter merge reverting operations
/// </summary>
public class ChapterMergeRevertCornerCaseTests : IAsyncDisposable
{
    private readonly string _tempDir;
    private readonly TestDatabaseHelper.TestDbContext _testDb;

    public ChapterMergeRevertCornerCaseTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "revert_corner_case_tests_" + Guid.NewGuid().ToString("N")[..8]
        );
        Directory.CreateDirectory(_tempDir);
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    private ApplicationDbContext CreateDbContext() => _testDb.Context;

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithMissingUpscaledFile_ShouldHandleGracefully()
    {
        // This tests corner case 2: reverting when RepairUpscaleTask hasn't processed yet
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            CreateScheduler(context)
        );

        // Create test data
        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        var chapter = new Chapter
        {
            FileName = "Chapter 5.cbz",
            RelativePath = "Test Manga/Chapter 5.cbz",
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = upscalerProfile,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(upscalerProfile);
        context.Chapters.Add(chapter);

        // Save first to get the IDs
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapter.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 5.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 5.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
            },
            MergedChapterNumber = "5",
        };

        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create the regular merged chapter file but NOT the upscaled one
        var mergedChapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        string upscaledMergedPath = Path.Combine(
            library.UpscaledLibraryPath!,
            chapter.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 5.cbz", 2);

        // Create one upscaled part but not the other (partial scenario)
        var upscaledSeriesPath = Path.Combine(library.UpscaledLibraryPath!, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesPath);
        CreateTestCbzFile(upscaledSeriesPath, "Chapter 5.1.cbz", 1);
        // Chapter 5.2.cbz is missing - simulating RepairUpscaleTask not completed yet

        // Mock the restoration to return successful results from the regular merged file,
        // and no results from the missing upscaled merged file path (so we don't mask the scenario)
        var testMetadata = new ExtractedMetadata("Test Manga", "Chapter 5.1", "5.1");
        var testMetadata2 = new ExtractedMetadata("Test Manga", "Chapter 5.2", "5.2");
        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string sourcePath = (string)ci.Args()[0]!;
                string stagingDirectory = (string)ci.Args()[2]!;
                if (string.Equals(sourcePath, mergedChapterPath, StringComparison.Ordinal))
                {
                    // Regular restore returns both materialized parts to create Chapter entities
                    return MaterializeRestoredParts(
                        stagingDirectory,
                        ("Chapter 5.1.cbz", testMetadata),
                        ("Chapter 5.2.cbz", testMetadata2)
                    );
                }

                if (string.Equals(sourcePath, upscaledMergedPath, StringComparison.Ordinal))
                {
                    // Upscaled merged file is missing: behave as if nothing could be restored
                    return new List<FoundChapter>();
                }

                // Default fallback (shouldn't be hit)
                return new List<FoundChapter>();
            });

        // Act
        var result = await revertService.RevertMergedChapterAsync(
            chapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, result.Count);

        // Verify that missing upscaled file scenario was handled
        // The method should log warnings about missing upscaled parts and handle gracefully
        logger.ReceivedWithAnyArgs().LogWarning(default!);

        // Verify that individual upscale task was queued specifically for the missing upscaled part (Chapter 5.2.cbz)
        Chapter expectedMissing = context.Chapters.Single(c =>
            c.MangaId == manga.Id && c.FileName == "Chapter 5.2.cbz"
        );
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, expectedMissing.Id)
                .AnyAsync(
                    t => t.Status == PersistedTaskStatus.Pending,
                    TestContext.Current.CancellationToken
                )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithPartialUpscaledContent_ShouldDetectMissingParts()
    {
        // This tests corner case 1: reverting chapter that wasn't merged as full upscaled initially
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue2 = Substitute.For<ITaskQueue>();

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue2,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            CreateScheduler(context)
        );

        // Create test data
        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var upscalerProfile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        var chapter = new Chapter
        {
            FileName = "Chapter 6.cbz",
            RelativePath = "Test Manga/Chapter 6.cbz",
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = upscalerProfile,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(upscalerProfile);
        context.Chapters.Add(chapter);

        // Save first to get the IDs
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapter.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 6.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 6.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
                new()
                {
                    FileName = "Chapter 6.3.cbz",
                    StartPageIndex = 2,
                    EndPageIndex = 2,
                    PageNames = ["003.jpg"],
                },
            },
            MergedChapterNumber = "6",
        };

        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create both regular and upscaled merged chapter files
        var mergedChapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 6.cbz", 3);

        var upscaledMergedPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledMergedPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(upscaledMergedPath)!, "Chapter 6.cbz", 2); // Only 2 pages, missing 1

        // Mock restoration: regular restoration returns all parts, upscaled restoration returns fewer parts
        var testMetadata = new ExtractedMetadata("Test Manga", "Chapter 6.1", "6.1");
        var testMetadata2 = new ExtractedMetadata("Test Manga", "Chapter 6.2", "6.2");
        var testMetadata3 = new ExtractedMetadata("Test Manga", "Chapter 6.3", "6.3");

        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string sourcePath = (string)ci.Args()[0]!;
                string stagingDirectory = (string)ci.Args()[2]!;
                if (string.Equals(sourcePath, upscaledMergedPath, StringComparison.Ordinal))
                {
                    // Upscaled restore from merged upscaled file: return only two parts (simulate partial)
                    return MaterializeRestoredParts(
                        stagingDirectory,
                        ("Chapter 6.1.cbz", testMetadata),
                        ("Chapter 6.2.cbz", testMetadata2)
                    );
                }

                // Regular restore from merged regular file: return all parts to create all Chapter entities
                return MaterializeRestoredParts(
                    stagingDirectory,
                    ("Chapter 6.1.cbz", testMetadata),
                    ("Chapter 6.2.cbz", testMetadata2),
                    ("Chapter 6.3.cbz", testMetadata3)
                );
            });

        // Act
        var result = await revertService.RevertMergedChapterAsync(
            chapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(3, result.Count);

        // Verify that the missing parts were detected and logged
        logger.ReceivedWithAnyArgs().LogWarning(default!);

        // Verify that an upscale task was queued for the specific missing part (Chapter 6.3.cbz)
        Chapter expectedMissing = context.Chapters.Single(c =>
            c.MangaId == manga.Id && c.FileName == "Chapter 6.3.cbz"
        );
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, expectedMissing.Id)
                .AnyAsync(
                    t => t.Status == PersistedTaskStatus.Pending,
                    TestContext.Current.CancellationToken
                )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithTwoMissingUpscaledParts_ShouldQueueTwoUpscaleTasks()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            CreateScheduler(context)
        );

        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        var chapter = new Chapter
        {
            FileName = "Chapter 7.cbz",
            RelativePath = "Test Manga/Chapter 7.cbz",
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(profile);
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapter.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 7.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 7.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
                new()
                {
                    FileName = "Chapter 7.3.cbz",
                    StartPageIndex = 2,
                    EndPageIndex = 2,
                    PageNames = ["003.jpg"],
                },
            },
            MergedChapterNumber = "7",
        };

        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Regular merged exists
        var mergedChapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 7.cbz", 3);

        // Upscaled merged is missing; only one individual upscaled part exists (7.1)
        var upscaledSeriesPath = Path.Combine(library.UpscaledLibraryPath!, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesPath);
        CreateTestCbzFile(upscaledSeriesPath, "Chapter 7.1.cbz", 1);
        var upscaledMergedPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);

        // Mock restoration for regular path -> all parts; upscaled merged path -> none (file missing)
        var md1 = new ExtractedMetadata("Test Manga", "Chapter 7.1", "7.1");
        var md2 = new ExtractedMetadata("Test Manga", "Chapter 7.2", "7.2");
        var md3 = new ExtractedMetadata("Test Manga", "Chapter 7.3", "7.3");
        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string sourcePath = (string)ci.Args()[0]!;
                string stagingDirectory = (string)ci.Args()[2]!;
                if (string.Equals(sourcePath, mergedChapterPath, StringComparison.Ordinal))
                {
                    return MaterializeRestoredParts(
                        stagingDirectory,
                        ("Chapter 7.1.cbz", md1),
                        ("Chapter 7.2.cbz", md2),
                        ("Chapter 7.3.cbz", md3)
                    );
                }

                if (string.Equals(sourcePath, upscaledMergedPath, StringComparison.Ordinal))
                {
                    return new List<FoundChapter>();
                }

                return new List<FoundChapter>();
            });

        // Act
        var restored = await revertService.RevertMergedChapterAsync(
            chapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(3, restored.Count);
        logger.ReceivedWithAnyArgs().LogWarning(default!);

        var missing2 = context.Chapters.Single(c =>
            c.MangaId == manga.Id && c.FileName == "Chapter 7.2.cbz"
        );
        var missing3 = context.Chapters.Single(c =>
            c.MangaId == manga.Id && c.FileName == "Chapter 7.3.cbz"
        );
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, missing2.Id)
                .AnyAsync(
                    t => t.Status == PersistedTaskStatus.Pending,
                    TestContext.Current.CancellationToken
                )
        );
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, missing3.Id)
                .AnyAsync(
                    t => t.Status == PersistedTaskStatus.Pending,
                    TestContext.Current.CancellationToken
                )
        );

        // The single available upscaled part should receive upscaler.json once
        await upscalerJsonHandling
            .Received(1)
            .WriteUpscalerJsonToChapterAsync(
                Arg.Any<string>(),
                Arg.Is<UpscalerProfile>(p => p.Name == profile.Name),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithMissingRegularMergedFile_ShouldThrowFileNotFound()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            CreateScheduler(context)
        );

        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var chapter = new Chapter
        {
            FileName = "Chapter 8.cbz",
            RelativePath = "Test Manga/Chapter 8.cbz",
            Manga = manga,
            IsUpscaled = false,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapter.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 8.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
            },
            MergedChapterNumber = "8",
        };

        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Don't create the regular merged file intentionally

        // Act + Assert
        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await revertService.RevertMergedChapterAsync(
                chapter,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithUpscaledChapterMissingProfile_ShouldNotEnqueueUpscaleTasks()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            TestSchedulerFactory.CreateSubstitute()
        );

        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };

        var chapter = new Chapter
        {
            FileName = "Chapter 9.cbz",
            RelativePath = "Test Manga/Chapter 9.cbz",
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = null, // Missing profile
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapter.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 9.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 9.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
            },
            MergedChapterNumber = "9",
        };

        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create regular merged file
        var mergedChapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 9.cbz", 2);

        // Mock regular restore to return both parts
        var md1 = new ExtractedMetadata("Test Manga", "Chapter 9.1", "9.1");
        var md2 = new ExtractedMetadata("Test Manga", "Chapter 9.2", "9.2");
        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                MaterializeRestoredParts(
                    (string)ci.Args()[2]!,
                    ("Chapter 9.1.cbz", md1),
                    ("Chapter 9.2.cbz", md2)
                )
            );

        // Act
        var restored = await revertService.RevertMergedChapterAsync(
            chapter,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, restored.Count);
        // No profile -> CreateUpscaledRestoredChaptersAsync is skipped -> no tasks
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_Twice_ShouldThrowOnSecondRunAndNoExtraTasks()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        var localizer = Substitute.For<IStringLocalizer<ChapterMergeRevertService>>();
        localizer["Error_NotAMergedChapter", Arg.Any<object[]>()]
            .Returns(new LocalizedString("Error_NotAMergedChapter", "is not a merged chapter"));

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            localizer,
            logger,
            CreateScheduler(context)
        );

        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        var chapter = new Chapter
        {
            FileName = "Chapter 10.cbz",
            RelativePath = "Test Manga/Chapter 10.cbz",
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(profile);
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapter.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 10.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 10.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
            },
            MergedChapterNumber = "10",
        };

        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create both regular and upscaled merged chapter files
        var mergedChapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 10.cbz", 2);

        var upscaledMergedPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledMergedPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(upscaledMergedPath)!, "Chapter 10.cbz", 2);

        // Mock: regular and upscaled restore both return all parts
        var md1 = new ExtractedMetadata("Test Manga", "Chapter 10.1", "10.1");
        var md2 = new ExtractedMetadata("Test Manga", "Chapter 10.2", "10.2");
        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                MaterializeRestoredParts(
                    (string)ci.Args()[2]!,
                    ("Chapter 10.1.cbz", md1),
                    ("Chapter 10.2.cbz", md2)
                )
            );

        // Act: First run should succeed
        var restoredFirst = await revertService.RevertMergedChapterAsync(
            chapter,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(2, restoredFirst.Count);

        // Act + Assert: Second run should throw because merge info was removed with the chapter (cascade delete)
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await revertService.RevertMergedChapterAsync(
                chapter,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Contains("is not a merged chapter", ex2.Message);

        // And no tasks should have been enqueued across runs
        await taskQueue.DidNotReceive().EnqueueAsync(Arg.Any<UpscaleTask>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_TaskQueueEnqueueFailure_ShouldLogAndThrow()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        // Make enqueue throw
        taskQueue
            .When(x => x.EnqueueAsync(Arg.Any<UpscaleTask>()))
            .Do(_ => throw new InvalidOperationException("Queue failure"));

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            TestSchedulerFactory.Create(new ThrowingScopeFactory("Queue failure"))
        );

        var library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        var chapter = new Chapter
        {
            FileName = "Chapter 11.cbz",
            RelativePath = "Test Manga/Chapter 11.cbz",
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(profile);
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapter.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 11.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 11.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
            },
            MergedChapterNumber = "11",
        };

        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Regular merged exists
        var mergedChapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapter.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 11.cbz", 2);

        // Upscaled merged is missing so scheduling will run
        var upscaledSeriesPath = Path.Combine(library.UpscaledLibraryPath!, "Test Manga");
        Directory.CreateDirectory(upscaledSeriesPath);
        // No individual upscaled parts created -> both missing

        // Mock restore from regular merged to create restored chapters
        var md1 = new ExtractedMetadata("Test Manga", "Chapter 11.1", "11.1");
        var md2 = new ExtractedMetadata("Test Manga", "Chapter 11.2", "11.2");
        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string sourcePath = (string)ci.Args()[0]!;
                string stagingDirectory = (string)ci.Args()[2]!;
                if (string.Equals(sourcePath, mergedChapterPath, StringComparison.Ordinal))
                {
                    return MaterializeRestoredParts(
                        stagingDirectory,
                        ("Chapter 11.1.cbz", md1),
                        ("Chapter 11.2.cbz", md2)
                    );
                }

                return new List<FoundChapter>();
            });

        // Act + Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await revertService.RevertMergedChapterAsync(
                chapter,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal("Queue failure", ex.Message);

        // Regular restored chapters should still be present in the DB since save happens before scheduling
        var restoredInDb = context
            .Chapters.Where(c => c.MangaId == manga.Id && c.FileName.StartsWith("Chapter 11."))
            .ToList();
        Assert.Equal(2, restoredInDb.Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_BeforeRepairCompletes_ShouldRemoveRepairAndSchedulePerPartUpscales()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();

        // Use real TaskQueue with in-memory DB
        // Set up a real TaskQueue backed by the in-memory database
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(context);
        services.AddTestUnifiedTaskScheduler();
        ServiceProvider provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var taskQueue = new TaskQueue(
            scopeFactory,
            Substitute.For<ILogger<TaskQueue>>(),
            TestSchedulerFactory.Create(scopeFactory)
        );

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            TestSchedulerFactory.Create(scopeFactory)
        );

        Library library = CreateTestLibrary();
        var manga = new Manga { PrimaryTitle = "Series R", Library = library };
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        var merged = new Chapter
        {
            FileName = "Chapter 20.cbz",
            RelativePath = "Series R/Chapter 20.cbz",
            Manga = manga,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };

        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);
        context.UpscalerProfiles.Add(profile);
        context.Chapters.Add(merged);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var parts = new List<OriginalChapterPart>
        {
            new()
            {
                FileName = "Chapter 20.1.cbz",
                StartPageIndex = 0,
                EndPageIndex = 0,
                PageNames = new List<string> { "001.jpg" },
            },
            new()
            {
                FileName = "Chapter 20.2.cbz",
                StartPageIndex = 1,
                EndPageIndex = 1,
                PageNames = new List<string> { "002.jpg" },
            },
        };

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = merged.Id,
            MergedChapterNumber = "20",
            OriginalParts = parts,
        };
        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create the regular merged file so revert can start
        string mergedChapterPath = Path.Combine(
            library.NotUpscaledLibraryPath,
            merged.RelativePath
        );
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 20.cbz", 2);

        // Simulate a pending RepairUpscaleTask that would be in the queue for this merged chapter
        await taskQueue.EnqueueAsync(new RepairUpscaleTask(merged, profile));

        // Ensure only one upscaled part exists to force scheduling of the other
        var upscaledSeriesDir = Path.Combine(
            library.UpscaledLibraryPath!,
            PathEscaper.EscapeDirectoryName(manga.PrimaryTitle!)
        );
        Directory.CreateDirectory(upscaledSeriesDir);
        // Create only 20.1 upscaled
        CreateTestCbzFile(upscaledSeriesDir, "Chapter 20.1.cbz", 1);

        // Setup restore of regular parts from the regular merged chapter
        var md1 = new ExtractedMetadata("Series R", "Chapter 20.1", "20.1");
        var md2 = new ExtractedMetadata("Series R", "Chapter 20.2", "20.2");
        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Is<string>(p => p == mergedChapterPath),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
                MaterializeRestoredParts(
                    (string)ci.Args()[2]!,
                    ("Chapter 20.1.cbz", md1),
                    ("Chapter 20.2.cbz", md2)
                )
            );

        // Act
        List<Chapter> restored = await revertService.RevertMergedChapterAsync(
            merged,
            TestContext.Current.CancellationToken
        );

        // Assert: the pending RepairUpscaleTask should be removed from the queue
        IReadOnlyList<PersistedTask> upscaleSnapshot = taskQueue.GetUpscaleSnapshot();
        Assert.DoesNotContain(upscaleSnapshot, t =>
            t.Data is RepairUpscaleTask r && r.ChapterId == merged.Id
        );

        // And a per-part UpscalePagesTask should be scheduled for the missing upscaled part (20.2)
        Chapter restored20_2 = restored.Single(c => c.FileName == "Chapter 20.2.cbz");
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(
                    context,
                    restored20_2.Id,
                    [PersistedTaskStatus.Pending]
                )
                .AnyAsync(TestContext.Current.CancellationToken)
        );
    }

    private static MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling.UnifiedTaskScheduler CreateScheduler(
        ApplicationDbContext db
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddTestUnifiedTaskScheduler();
        return TestSchedulerFactory.Create(services.BuildServiceProvider());
    }

    private sealed class ThrowingScopeFactory(string message) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException(message);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RevertMergedChapter_WithDuplicateFilenamesAcrossManga_ShouldEnqueueOnlyForTargetManga()
    {
        // Arrange
        await using ApplicationDbContext context = CreateDbContext();
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        var chapterChangedNotifier = Substitute.For<IChapterChangedNotifier>();
        var upscalerJsonHandling = Substitute.For<IUpscalerJsonHandlingService>();
        var logger = Substitute.For<ILogger<ChapterMergeRevertService>>();
        var taskQueue = Substitute.For<ITaskQueue>();

        var revertService = new ChapterMergeRevertService(
            context,
            chapterPartMerger,
            chapterChangedNotifier,
            upscalerJsonHandling,
            taskQueue,
            Substitute.For<IStringLocalizer<ChapterMergeRevertService>>(),
            logger,
            CreateScheduler(context)
        );

        var library = CreateTestLibrary();
        var mangaA = new Manga { PrimaryTitle = "Series A", Library = library };
        var mangaB = new Manga { PrimaryTitle = "Series B", Library = library };
        var profile = new UpscalerProfile
        {
            Name = "Test Profile",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = ScaleFactor.TwoX,
            CompressionFormat = CompressionFormat.Png,
            Quality = 85,
        };

        // Target merged chapter in Series A
        var chapterA = new Chapter
        {
            FileName = "Chapter 12.cbz",
            RelativePath = "Series A/Chapter 12.cbz",
            Manga = mangaA,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };

        // Pre-existing chapters in both manga with colliding filenames for parts
        var partA1 = new Chapter
        {
            FileName = "Chapter 12.1.cbz",
            RelativePath = "Series A/Chapter 12.1.cbz",
            Manga = mangaA,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        var partA2 = new Chapter
        {
            FileName = "Chapter 12.2.cbz",
            RelativePath = "Series A/Chapter 12.2.cbz",
            Manga = mangaA,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        var partB1 = new Chapter
        {
            FileName = "Chapter 12.1.cbz",
            RelativePath = "Series B/Chapter 12.1.cbz",
            Manga = mangaB,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };
        var partB2 = new Chapter
        {
            FileName = "Chapter 12.2.cbz",
            RelativePath = "Series B/Chapter 12.2.cbz",
            Manga = mangaB,
            IsUpscaled = true,
            UpscalerProfile = profile,
        };

        context.Libraries.Add(library);
        context.MangaSeries.AddRange(mangaA, mangaB);
        context.UpscalerProfiles.Add(profile);
        context.Chapters.AddRange(chapterA, partA1, partA2, partB1, partB2);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var mergeInfo = new MergedChapterInfo
        {
            ChapterId = chapterA.Id,
            OriginalParts = new List<OriginalChapterPart>
            {
                new()
                {
                    FileName = "Chapter 12.1.cbz",
                    StartPageIndex = 0,
                    EndPageIndex = 0,
                    PageNames = ["001.jpg"],
                },
                new()
                {
                    FileName = "Chapter 12.2.cbz",
                    StartPageIndex = 1,
                    EndPageIndex = 1,
                    PageNames = ["002.jpg"],
                },
            },
            MergedChapterNumber = "12",
        };
        context.MergedChapterInfos.Add(mergeInfo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Create regular merged file but not upscaled merged file
        var mergedChapterPath = Path.Combine(library.NotUpscaledLibraryPath, chapterA.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(mergedChapterPath)!);
        CreateTestCbzFile(Path.GetDirectoryName(mergedChapterPath)!, "Chapter 12.cbz", 2);

        // No individual upscaled parts exist for Series A to force scheduling; Series B parts exist but should be ignored
        var md1 = new ExtractedMetadata("Series A", "Chapter 12.1", "12.1");
        var md2 = new ExtractedMetadata("Series A", "Chapter 12.2", "12.2");
        chapterPartMerger
            .RestoreChapterPartsAsync(
                Arg.Any<string>(),
                Arg.Any<List<OriginalChapterPart>>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                string src = (string)ci.Args()[0]!;
                string stagingDirectory = (string)ci.Args()[2]!;
                if (string.Equals(src, mergedChapterPath, StringComparison.Ordinal))
                {
                    return MaterializeRestoredParts(
                        stagingDirectory,
                        ("Chapter 12.1.cbz", md1),
                        ("Chapter 12.2.cbz", md2)
                    );
                }

                return new List<FoundChapter>();
            });

        // Act
        var restored = await revertService.RevertMergedChapterAsync(
            chapterA,
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(2, restored.Count);
        var restoredA1 = restored.Single(c =>
            c.FileName == "Chapter 12.1.cbz" && c.MangaId == mangaA.Id
        );
        var restoredA2 = restored.Single(c =>
            c.FileName == "Chapter 12.2.cbz" && c.MangaId == mangaA.Id
        );

        // Should enqueue only for Series A restored chapters
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, restoredA1.Id)
                .AnyAsync(
                    t => t.Status == PersistedTaskStatus.Pending,
                    TestContext.Current.CancellationToken
                )
        );
        Assert.True(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, restoredA2.Id)
                .AnyAsync(
                    t => t.Status == PersistedTaskStatus.Pending,
                    TestContext.Current.CancellationToken
                )
        );
        // And must not accidentally target Series B chapters with same filenames
        Assert.False(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, partB1.Id)
                .AnyAsync(TestContext.Current.CancellationToken)
        );
        Assert.False(
            await PersistedTaskQueries
                .ForTaskTypeAndChapter<UpscalePagesTask>(context, partB2.Id)
                .AnyAsync(TestContext.Current.CancellationToken)
        );
    }

    private List<FoundChapter> MaterializeRestoredParts(
        string stagingDirectory,
        params (string FileName, ExtractedMetadata Metadata)[] parts
    )
    {
        Directory.CreateDirectory(stagingDirectory);
        var restored = new List<FoundChapter>(parts.Length);
        foreach ((string fileName, ExtractedMetadata metadata) in parts)
        {
            CreateTestCbzFile(stagingDirectory, fileName, 1);
            restored.Add(new FoundChapter(fileName, fileName, ChapterStorageType.Cbz, metadata));
        }

        return restored;
    }

    private Library CreateTestLibrary()
    {
        var library = new Library
        {
            Name = "Test Library",
            NotUpscaledLibraryPath = Path.Combine(_tempDir, "regular"),
            UpscaledLibraryPath = Path.Combine(_tempDir, "upscaled"),
        };

        Directory.CreateDirectory(library.NotUpscaledLibraryPath);
        Directory.CreateDirectory(library.UpscaledLibraryPath!);

        return library;
    }

    private void CreateTestCbzFile(string directory, string fileName, int pageCount)
    {
        string filePath = Path.Combine(directory, fileName);
        using var zip = ZipFile.Open(filePath, ZipArchiveMode.Create);

        for (int i = 1; i <= pageCount; i++)
        {
            var entry = zip.CreateEntry($"{i:D3}.jpg");
            using var stream = entry.Open();
            byte[] pageBytes = MergeTestPageFixtures.FromPayload(".jpg", CreateTestImageBytes());
            stream.Write(pageBytes, 0, pageBytes.Length);
        }

        // Add ComicInfo.xml
        var comicInfoEntry = zip.CreateEntry("ComicInfo.xml");
        using var comicInfoStream = comicInfoEntry.Open();
        using var comicInfoWriter = new StreamWriter(comicInfoStream);
        comicInfoWriter.Write(
            "<?xml version=\"1.0\"?><ComicInfo><Title>Test Chapter</Title></ComicInfo>"
        );
    }

    private static byte[] CreateTestImageBytes()
    {
        try
        {
            var image = Image.Black(16, 16);
            return image.JpegsaveBuffer();
        }
        catch
        {
            return [0xFF, 0xD8, 0xFF, 0xD9]; // Minimal JPEG
        }
    }
}

/// <summary>
///     A file system for merge tests that performs the real move and records where the staging file
///     came from, so a test can assert a publish was a same-directory rename.
/// </summary>
internal static class PublishingFileSystem
{
    public static IFileSystem Create()
    {
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem
            .When(f => f.Move(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()))
            .Do(call =>
                File.Move(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<bool>(2))
            );
        return fileSystem;
    }
}

/// <summary>
/// A merge deletes the part archives it consumed. Those deletes have to follow each chapter row's
/// stored path: a series directory rebuilt from the title can name another file entirely.
/// </summary>
public class ChapterPartDeletionTests : IAsyncDisposable
{
    private readonly TestDatabaseHelper.TestDbContext _testDb;
    private readonly string _tempRoot;

    public ChapterPartDeletionTests()
    {
        _testDb = TestDatabaseHelper.CreateDatabase();
        _tempRoot = Directory.CreateTempSubdirectory().FullName;
    }

    public async ValueTask DisposeAsync()
    {
        await _testDb.DisposeAsync();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChaptersAsync_WhenPartRowDiffersFromTitleDerivation_DeletesStoredPartAndSparesTitleDerivedFile()
    {
        const string title = "Fate/stay night";
        // Guard: for a title the escaper leaves alone the two paths coincide and this test says nothing.
        Assert.NotEqual(title, PathEscaper.EscapeFileName(title));

        ApplicationDbContext context = _testDb.Context;
        var library = new Library
        {
            Name = "MergeLib",
            NotUpscaledLibraryPath = Path.Combine(_tempRoot, "regular"),
            UpscaledLibraryPath = null,
        };
        Directory.CreateDirectory(library.NotUpscaledLibraryPath);

        var manga = new Manga { PrimaryTitle = title, Library = library };
        context.Libraries.Add(library);
        context.MangaSeries.Add(manga);

        // The part rows carry the raw-title spelling the repair bug used to persist.
        var partOne = new Chapter
        {
            FileName = "Chapter 5.1.cbz",
            RelativePath = Path.Combine(title, "Chapter 5.1.cbz"),
            Manga = manga,
        };
        var partTwo = new Chapter
        {
            FileName = "Chapter 5.2.cbz",
            RelativePath = Path.Combine(title, "Chapter 5.2.cbz"),
            Manga = manga,
        };
        manga.Chapters.Add(partOne);
        manga.Chapters.Add(partTwo);
        context.Chapters.AddRange(partOne, partTwo);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The parts themselves, where their rows say they are ...
        string storedDirectory = Path.Combine(library.NotUpscaledLibraryPath, title);
        Directory.CreateDirectory(storedDirectory);
        string storedPartOne = Path.Combine(storedDirectory, "Chapter 5.1.cbz");
        string storedPartTwo = Path.Combine(storedDirectory, "Chapter 5.2.cbz");
        await File.WriteAllTextAsync(
            storedPartOne,
            "part one",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            storedPartTwo,
            "part two",
            TestContext.Current.CancellationToken
        );

        // ... and unrelated files where the title-derived directory would look.
        string titleDerivedDirectory = Path.Combine(
            library.NotUpscaledLibraryPath,
            PathEscaper.EscapeDirectoryName(title)
        );
        Directory.CreateDirectory(titleDerivedDirectory);
        string canaryOne = Path.Combine(titleDerivedDirectory, "Chapter 5.1.cbz");
        string canaryTwo = Path.Combine(titleDerivedDirectory, "Chapter 5.2.cbz");
        await File.WriteAllTextAsync(
            canaryOne,
            "canary one",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            canaryTwo,
            "canary two",
            TestContext.Current.CancellationToken
        );

        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 5.cbz",
                Path.Combine(PathEscaper.EscapeDirectoryName(title), "Chapter 5.cbz"),
                ChapterStorageType.Cbz,
                new ExtractedMetadata(title, "Chapter 5", "5")
            ),
            new List<OriginalChapterPart>
            {
                new() { FileName = "Chapter 5.1.cbz", ChapterNumber = "5.1" },
                new() { FileName = "Chapter 5.2.cbz", ChapterNumber = "5.2" },
            },
            "5"
        );

        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        chapterPartMerger
            .ProcessExistingChapterPartsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<HashSet<int>>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Dictionary<string, List<string>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChapterMergeResult(new List<FoundChapter>(), [mergeInfo]));

        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscaleTaskManager
            .CheckUpscaleCompatibilityForMergeAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new UpscaleCompatibilityResult(true));

        var coordinator = new ChapterMergeCoordinator(
            context,
            chapterPartMerger,
            upscaleTaskManager,
            Substitute.For<ITaskQueue>(),
            Substitute.For<IMetadataHandlingService>(),
            PublishingFileSystem.Create(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            Substitute.For<ILogger<ChapterMergeCoordinator>>(),
            TestSchedulerFactory.CreateSubstitute()
        );

        await coordinator.MergeChaptersAsync(
            [partOne, partTwo],
            library,
            TestContext.Current.CancellationToken
        );

        // The consumed parts are gone from their own paths ...
        Assert.False(File.Exists(storedPartOne));
        Assert.False(File.Exists(storedPartTwo));

        // ... and the files at the title-derived path were never touched.
        Assert.Equal(
            "canary one",
            await File.ReadAllTextAsync(canaryOne, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "canary two",
            await File.ReadAllTextAsync(canaryTwo, TestContext.Current.CancellationToken)
        );

        // The surviving row records where the merge put the merged archive.
        Assert.Equal(Path.Combine("Fate%2Fstay night", "Chapter 5.cbz"), partOne.RelativePath);
    }
}

/// <summary>
/// Pins save-before-delete ordering and protected-original refusal in the merge coordinator: a
/// failed SaveChangesAsync preserves every consumed input part, and an internal symlink that
/// resolves to another chapter's original is never deleted.
/// </summary>
public class ChapterMergeSaveOrderingTests : IAsyncDisposable
{
    private readonly TestDatabase _database;
    private readonly string _root;
    private readonly string _notUpscaledRoot;

    public ChapterMergeSaveOrderingTests()
    {
        _database = TestDatabaseFactory.Create();
        _root = Directory.CreateTempSubdirectory().FullName;
        _notUpscaledRoot = Path.Combine(_root, "regular");
        Directory.CreateDirectory(Path.Combine(_notUpscaledRoot, "Test Manga"));
        using ApplicationDbContext schema = _database.CreateContext();
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChaptersAsync_WhenSaveChangesFails_PreservesOriginalPartFilesAndDoesNotCommitRows()
    {
        Library library;
        Manga manga;
        Chapter partOne;
        Chapter partTwo;
        await using (
            ApplicationDbContext setup = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            )
        )
        {
            library = new Library
            {
                Name = "MergeLib",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            library.MangaSeries.Add(manga);
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            partOne = new Chapter
            {
                FileName = "Chapter 5.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.1.cbz"),
                Manga = manga,
            };
            partTwo = new Chapter
            {
                FileName = "Chapter 5.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.2.cbz"),
                Manga = manga,
            };
            manga.Chapters.Add(partOne);
            manga.Chapters.Add(partTwo);
            setup.Chapters.AddRange(partOne, partTwo);
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        string partOnePath = Path.Combine(_notUpscaledRoot, partOne.RelativePath);
        string partTwoPath = Path.Combine(_notUpscaledRoot, partTwo.RelativePath);
        string mergedPath = Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.cbz");
        await File.WriteAllTextAsync(
            partOnePath,
            "part-one-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            partTwoPath,
            "part-two-bytes",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            mergedPath,
            "merged-output-bytes",
            TestContext.Current.CancellationToken
        );
        string originalPartOneRelative = partOne.RelativePath;

        await using var context = new ThrowingSaveContext(_database.CreateOptions());
        Manga loadedManga = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, TestContext.Current.CancellationToken);
        List<Chapter> loadedParts =
        [
            loadedManga.Chapters.Single(c => c.FileName == "Chapter 5.1.cbz"),
            loadedManga.Chapters.Single(c => c.FileName == "Chapter 5.2.cbz"),
        ];

        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 5.cbz",
                Path.Combine("Test Manga", "Chapter 5.cbz"),
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Test Manga", "Chapter 5", "5")
            ),
            new List<OriginalChapterPart>
            {
                new() { FileName = "Chapter 5.1.cbz", ChapterNumber = "5.1" },
                new() { FileName = "Chapter 5.2.cbz", ChapterNumber = "5.2" },
            },
            "5"
        );
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        chapterPartMerger
            .ProcessExistingChapterPartsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<HashSet<int>>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Dictionary<string, List<string>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChapterMergeResult(new List<FoundChapter>(), [mergeInfo]));
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscaleTaskManager
            .CheckUpscaleCompatibilityForMergeAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new UpscaleCompatibilityResult(true));

        var coordinator = CreateCoordinator(context, chapterPartMerger, upscaleTaskManager);

        await Assert.ThrowsAsync<IOException>(() =>
            coordinator.MergeChaptersAsync(
                loadedParts,
                loadedManga.Library,
                TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(
            "part-one-bytes",
            await File.ReadAllTextAsync(partOnePath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "part-two-bytes",
            await File.ReadAllTextAsync(partTwoPath, TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            "merged-output-bytes",
            await File.ReadAllTextAsync(mergedPath, TestContext.Current.CancellationToken)
        );

        await using ApplicationDbContext verify = _database.CreateContext();
        List<Chapter> rows = await verify
            .Chapters.Where(c => c.MangaId == manga.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, rows.Count);
        Assert.Equal(
            originalPartOneRelative,
            rows.Single(c => c.FileName == "Chapter 5.1.cbz").RelativePath
        );
        Assert.False(
            await verify.MergedChapterInfos.AnyAsync(
                m => m.ChapterId == partOne.Id,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessExistingChapterParts_WhenAdditionSaveChangesFails_PreservesNewPartFile()
    {
        Library library;
        Manga manga;
        Chapter existingMergedChapter;
        Chapter newPartChapter;
        await using (
            ApplicationDbContext setup = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            )
        )
        {
            library = new Library
            {
                Name = "MergeLib",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
            };
            manga = new Manga
            {
                PrimaryTitle = "Test Manga",
                Library = library,
                MergeChapterParts = true,
            };
            library.MangaSeries.Add(manga);
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            existingMergedChapter = new Chapter
            {
                FileName = "Chapter 5.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.cbz"),
                Manga = manga,
            };
            newPartChapter = new Chapter
            {
                FileName = "Chapter 5.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.2.cbz"),
                Manga = manga,
            };
            manga.Chapters.Add(existingMergedChapter);
            manga.Chapters.Add(newPartChapter);
            setup.Chapters.AddRange(existingMergedChapter, newPartChapter);
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
            setup.MergedChapterInfos.Add(
                new MergedChapterInfo
                {
                    ChapterId = existingMergedChapter.Id,
                    MergedChapterNumber = "5",
                    OriginalParts =
                    [
                        new OriginalChapterPart
                        {
                            FileName = "Chapter 5.1.cbz",
                            ChapterNumber = "5.1",
                        },
                    ],
                }
            );
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        string mergedPath = Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.cbz");
        string newPartPath = Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.2.cbz");
        CreateZipWithPages(mergedPath, "0001.png");
        CreateZipWithPages(newPartPath, "0002.png");

        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 5.cbz",
                Path.Combine("Test Manga", "Chapter 5.cbz"),
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Test Manga", "Chapter 5", "5")
            ),
            new List<OriginalChapterPart>
            {
                new() { FileName = "Chapter 5.2.cbz", ChapterNumber = "5.2" },
            },
            "5"
        );
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        chapterPartMerger
            .ProcessExistingChapterPartsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<HashSet<int>>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Dictionary<string, List<string>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChapterMergeResult(new List<FoundChapter>(), [mergeInfo]));
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscaleTaskManager
            .CheckUpscaleCompatibilityForMergeAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new UpscaleCompatibilityResult(true));

        await using var context = new ThrowingSaveContext(_database.CreateOptions());
        Manga loadedManga = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, TestContext.Current.CancellationToken);
        var coordinator = CreateCoordinator(context, chapterPartMerger, upscaleTaskManager);

        await coordinator.ProcessExistingChapterPartsForMergingAsync(
            loadedManga,
            TestContext.Current.CancellationToken
        );

        // The AddParts publish committed the updated archive, but the failed outer save kept the
        // consumed new part file and left the database rows unchanged.
        Assert.True(File.Exists(newPartPath));
        using (var archive = ZipFile.OpenRead(mergedPath))
        {
            Assert.Equal(
                ["0001.png", "0002.png"],
                archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal)
            );
        }

        await using ApplicationDbContext verify = _database.CreateContext();
        Assert.True(
            await verify.Chapters.AnyAsync(
                c => c.Id == newPartChapter.Id,
                TestContext.Current.CancellationToken
            )
        );
        MergedChapterInfo? storedInfo = await verify.MergedChapterInfos.SingleAsync(
            m => m.ChapterId == existingMergedChapter.Id,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(["Chapter 5.1.cbz"], storedInfo.OriginalParts.Select(p => p.FileName));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChaptersAsync_WhenPartPathIsInternalSymlinkToAnotherChapterOriginal_PreservesOriginal()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        Library library;
        Manga manga;
        Chapter partOne;
        Chapter partTwo;
        Chapter otherChapter;
        await using (
            ApplicationDbContext setup = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            )
        )
        {
            library = new Library
            {
                Name = "MergeLib",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = null,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            library.MangaSeries.Add(manga);
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            partOne = new Chapter
            {
                FileName = "Chapter 5.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.1.cbz"),
                Manga = manga,
            };
            partTwo = new Chapter
            {
                FileName = "Chapter 5.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.2.cbz"),
                Manga = manga,
            };
            otherChapter = new Chapter
            {
                FileName = "Other.cbz",
                RelativePath = Path.Combine("Test Manga", "Other.cbz"),
                Manga = manga,
            };
            manga.Chapters.Add(partOne);
            manga.Chapters.Add(partTwo);
            manga.Chapters.Add(otherChapter);
            setup.Chapters.AddRange(partOne, partTwo, otherChapter);
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        string otherOriginalPath = Path.Combine(_notUpscaledRoot, "Test Manga", "Other.cbz");
        await File.WriteAllTextAsync(
            otherOriginalPath,
            "other-chapter-original",
            TestContext.Current.CancellationToken
        );
        string partOnePath = Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.1.cbz");
        try
        {
            File.CreateSymbolicLink(partOnePath, otherOriginalPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        await File.WriteAllTextAsync(
            Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.2.cbz"),
            "part-two-bytes",
            TestContext.Current.CancellationToken
        );

        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 5.cbz",
                Path.Combine("Test Manga", "Chapter 5.cbz"),
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Test Manga", "Chapter 5", "5")
            ),
            new List<OriginalChapterPart>
            {
                new() { FileName = "Chapter 5.1.cbz", ChapterNumber = "5.1" },
                new() { FileName = "Chapter 5.2.cbz", ChapterNumber = "5.2" },
            },
            "5"
        );
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        chapterPartMerger
            .ProcessExistingChapterPartsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<HashSet<int>>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Dictionary<string, List<string>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChapterMergeResult(new List<FoundChapter>(), [mergeInfo]));
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscaleTaskManager
            .CheckUpscaleCompatibilityForMergeAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new UpscaleCompatibilityResult(true));

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        Manga loadedManga = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, TestContext.Current.CancellationToken);
        List<Chapter> loadedParts =
        [
            loadedManga.Chapters.Single(c => c.FileName == "Chapter 5.1.cbz"),
            loadedManga.Chapters.Single(c => c.FileName == "Chapter 5.2.cbz"),
        ];
        var coordinator = CreateCoordinator(context, chapterPartMerger, upscaleTaskManager);

        await coordinator.MergeChaptersAsync(
            loadedParts,
            loadedManga.Library,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            "other-chapter-original",
            await File.ReadAllTextAsync(otherOriginalPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(partOnePath));
        Assert.False(File.Exists(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.cbz")));
        Assert.Equal(
            3,
            await context.Chapters.CountAsync(
                c => c.MangaId == manga.Id,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(
            await context.MergedChapterInfos.AnyAsync(TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MergeChaptersAsync_WhenUpscaledPartSymlinksToNewlyCreatedMergedOriginal_PreservesOriginalAndSymlink()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "Symbolic links require elevated privileges on Windows."
        );

        string upscaledRoot = Path.Combine(_root, "upscaled");
        Directory.CreateDirectory(Path.Combine(upscaledRoot, "Test Manga"));
        Library library;
        Manga manga;
        Chapter partOne;
        Chapter partTwo;
        await using (
            ApplicationDbContext setup = await _database.CreateContextAsync(
                TestContext.Current.CancellationToken
            )
        )
        {
            library = new Library
            {
                Name = "MergeLib",
                NotUpscaledLibraryPath = _notUpscaledRoot,
                UpscaledLibraryPath = upscaledRoot,
            };
            manga = new Manga { PrimaryTitle = "Test Manga", Library = library };
            library.MangaSeries.Add(manga);
            setup.Libraries.Add(library);
            setup.MangaSeries.Add(manga);
            partOne = new Chapter
            {
                FileName = "Chapter 5.1.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.1.cbz"),
                Manga = manga,
            };
            partTwo = new Chapter
            {
                FileName = "Chapter 5.2.cbz",
                RelativePath = Path.Combine("Test Manga", "Chapter 5.2.cbz"),
                Manga = manga,
            };
            manga.Chapters.Add(partOne);
            manga.Chapters.Add(partTwo);
            setup.Chapters.AddRange(partOne, partTwo);
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        string mergedPath = Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.cbz");
        await File.WriteAllTextAsync(
            mergedPath,
            "merged-original",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.1.cbz"),
            "part-one",
            TestContext.Current.CancellationToken
        );
        await File.WriteAllTextAsync(
            Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.2.cbz"),
            "part-two",
            TestContext.Current.CancellationToken
        );
        string upscaledPartOneSymlink = Path.Combine(upscaledRoot, "Test Manga", "Chapter 5.1.cbz");
        string upscaledPartTwo = Path.Combine(upscaledRoot, "Test Manga", "Chapter 5.2.cbz");
        try
        {
            File.CreateSymbolicLink(upscaledPartOneSymlink, mergedPath);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip("Symbolic links are not supported in this environment.");
        }

        await File.WriteAllTextAsync(
            upscaledPartTwo,
            "upscaled-part-two",
            TestContext.Current.CancellationToken
        );

        var mergeInfo = new MergeInfo(
            new FoundChapter(
                "Chapter 5.cbz",
                Path.Combine("Test Manga", "Chapter 5.cbz"),
                ChapterStorageType.Cbz,
                new ExtractedMetadata("Test Manga", "Chapter 5", "5")
            ),
            new List<OriginalChapterPart>
            {
                new() { FileName = "Chapter 5.1.cbz", ChapterNumber = "5.1" },
                new() { FileName = "Chapter 5.2.cbz", ChapterNumber = "5.2" },
            },
            "5"
        );
        var chapterPartMerger = Substitute.For<IChapterPartMerger>();
        chapterPartMerger
            .ProcessExistingChapterPartsAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<HashSet<int>>(),
                Arg.Any<HashSet<string>>(),
                Arg.Any<Dictionary<string, List<string>>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ChapterMergeResult(new List<FoundChapter>(), [mergeInfo]));
        chapterPartMerger
            .MergeChapterPartsAsync(
                Arg.Any<List<FoundChapter>>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<ExtractedMetadata>(),
                Arg.Any<Func<FoundChapter, string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                (
                    new FoundChapter(
                        "Chapter 5.cbz",
                        Path.Combine("Test Manga", "Chapter 5.cbz"),
                        ChapterStorageType.Cbz,
                        new ExtractedMetadata("Test Manga", "Chapter 5", "5")
                    ),
                    new List<OriginalChapterPart>()
                )
            );
        var upscaleTaskManager = Substitute.For<IChapterMergeUpscaleTaskManager>();
        upscaleTaskManager
            .CheckUpscaleCompatibilityForMergeAsync(
                Arg.Any<List<Chapter>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new UpscaleCompatibilityResult(true));

        await using ApplicationDbContext context = await _database.CreateContextAsync(
            TestContext.Current.CancellationToken
        );
        Manga loadedManga = await context
            .MangaSeries.Include(m => m.Library)
            .Include(m => m.Chapters)
            .SingleAsync(m => m.Id == manga.Id, TestContext.Current.CancellationToken);
        List<Chapter> loadedParts =
        [
            loadedManga.Chapters.Single(c => c.FileName == "Chapter 5.1.cbz"),
            loadedManga.Chapters.Single(c => c.FileName == "Chapter 5.2.cbz"),
        ];
        var coordinator = CreateCoordinator(context, chapterPartMerger, upscaleTaskManager);

        await coordinator.MergeChaptersAsync(
            loadedParts,
            loadedManga.Library,
            TestContext.Current.CancellationToken
        );

        // The newly created merged row is a protected original; deleting the upscaled part through an
        // internal symlink to it must be refused, preserving both the original and the symlink entry.
        Assert.Equal(
            "merged-original",
            await File.ReadAllTextAsync(mergedPath, TestContext.Current.CancellationToken)
        );
        Assert.True(File.Exists(upscaledPartOneSymlink));
        Assert.False(File.Exists(upscaledPartTwo));
        Assert.False(File.Exists(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.1.cbz")));
        Assert.False(File.Exists(Path.Combine(_notUpscaledRoot, "Test Manga", "Chapter 5.2.cbz")));
    }

    private static ChapterMergeCoordinator CreateCoordinator(
        ApplicationDbContext context,
        IChapterPartMerger chapterPartMerger,
        IChapterMergeUpscaleTaskManager upscaleTaskManager
    ) =>
        new(
            context,
            chapterPartMerger,
            upscaleTaskManager,
            Substitute.For<ITaskQueue>(),
            Substitute.For<IMetadataHandlingService>(),
            PublishingFileSystem.Create(),
            Substitute.For<ISplitProcessingCoordinator>(),
            Substitute.For<IStringLocalizer<ChapterMergeCoordinator>>(),
            Substitute.For<ILogger<ChapterMergeCoordinator>>(),
            TestSchedulerFactory.CreateSubstitute()
        );

    private static void CreateZipWithPages(string path, params string[] entryNames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string name in entryNames)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            byte[] pageBytes = MergeTestPageFixtures.FromText(name, $"page bytes for {name}");
            stream.Write(pageBytes, 0, pageBytes.Length);
        }
    }

    private sealed class ThrowingSaveContext(DbContextOptions<ApplicationDbContext> options)
        : ApplicationDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            throw new IOException("simulated save failure");
    }
}
