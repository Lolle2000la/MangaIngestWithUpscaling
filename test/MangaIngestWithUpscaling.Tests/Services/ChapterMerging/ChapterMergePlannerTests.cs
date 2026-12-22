using System.Globalization;
using System.Text;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Tests.Services.ChapterMerging;

public class ChapterMergePlannerTests
{
    private const string LibraryRoot = "/library";

    private static ChapterMergeChapter Row(
        int id,
        string fileName,
        string? relativePath = null,
        string? chapterNumber = null,
        bool isUpscaled = false,
        int? profile = null
    ) =>
        new()
        {
            ChapterId = id,
            FileName = fileName,
            RelativePath = relativePath ?? Path.Combine("Series", fileName),
            ChapterNumber = chapterNumber,
            IsUpscaled = isUpscaled,
            UpscalerProfileId = profile,
        };

    private static ChapterMergeChapter Ingest(
        string fileName,
        string? relativePath = null,
        string? chapterNumber = null
    ) =>
        new()
        {
            ChapterId = null,
            FileName = fileName,
            RelativePath = relativePath ?? fileName,
            ChapterNumber = chapterNumber,
        };

    private static ChapterMergeFileFacts Facts(string relativePath, params string[] pages) =>
        new()
        {
            RelativePath = relativePath,
            Exists = true,
            IsValidArchive = true,
            PageNames = pages,
            PageCount = pages.Length,
            ContentHash = ContentHash.ComputeSha256Hex(
                Encoding.UTF8.GetBytes(relativePath + "|" + string.Join(",", pages))
            ),
        };

    private static OriginalChapterPart Part(
        string fileName,
        string number,
        int start,
        int end,
        string[] pageNames,
        string? relativePath = null,
        int? chapterId = null,
        string? contentHash = null
    ) =>
        new()
        {
            FileName = fileName,
            ChapterNumber = number,
            StartPageIndex = start,
            EndPageIndex = end,
            PageNames = pageNames.ToList(),
            OriginalRelativePath = relativePath,
            OriginalChapterId = chapterId,
            ContentHash = contentHash,
            Metadata = new ExtractedMetadata("Series", $"Chapter {number}", number),
        };

    private static ChapterMergePlanResult Plan(
        ChapterMergeSnapshot snapshot,
        bool includeLatest = true,
        string? operationId = null
    ) =>
        ChapterMergePlanner.CreatePlan(
            snapshot,
            new ChapterMergeOptions
            {
                IncludeLatestChapters = includeLatest,
                OperationId = operationId,
            }
        );

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_ConsecutiveParts_CreatesNewMergeWithRangesAndTarget()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(1, "Chapter 5.1.cbz"),
                Row(2, "Chapter 5.2.cbz"),
                Row(3, "Chapter 5.3.cbz"),
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [Path.Combine("Series", "Chapter 5.1.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 5.1.cbz"),
                    "a001.jpg",
                    "a002.jpg"
                ),
                [Path.Combine("Series", "Chapter 5.2.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 5.2.cbz"),
                    "b001.png"
                ),
                [Path.Combine("Series", "Chapter 5.3.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 5.3.cbz"),
                    "c001.webp",
                    "c002.webp"
                ),
            },
        };

        ChapterMergePlanResult result = Plan(snapshot, operationId: "op-1");

        ChapterMergePlan plan = Assert.Single(result.Plans);
        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, plan.Action);
        Assert.Equal("5", plan.BaseChapterNumber);
        Assert.Equal(
            ["Chapter 5.1.cbz", "Chapter 5.2.cbz", "Chapter 5.3.cbz"],
            plan.Members.Select(m => m.FileName)
        );
        Assert.Equal(3, plan.NewMembers.Count);
        Assert.Equal(5, plan.ExpectedPageCount);
        Assert.Equal(
            ["0000.jpg", "0001.jpg", "0002.png", "0003.webp", "0004.webp"],
            plan.ExpectedMergedPageNames
        );
        Assert.Equal(3, plan.ResultingOriginalParts.Count);

        OriginalChapterPart first = plan.ResultingOriginalParts[0];
        Assert.Equal((0, 1), (first.StartPageIndex, first.EndPageIndex));
        Assert.Equal(["a001.jpg", "a002.jpg"], first.PageNames);
        Assert.Equal(Path.Combine("Series", "Chapter 5.1.cbz"), first.OriginalRelativePath);
        Assert.Equal(1, first.OriginalChapterId);
        Assert.Equal("op-1", first.OperationId);
        Assert.NotNull(first.ContentHash);
        Assert.Equal(64, first.ContentHash!.Length);

        OriginalChapterPart second = plan.ResultingOriginalParts[1];
        Assert.Equal((2, 2), (second.StartPageIndex, second.EndPageIndex));

        OriginalChapterPart third = plan.ResultingOriginalParts[2];
        Assert.Equal((3, 4), (third.StartPageIndex, third.EndPageIndex));
        Assert.Equal(1, plan.TargetChapterId);
        Assert.Equal("Chapter 5.cbz", plan.TargetFileName);
        Assert.Equal(Path.Combine("Series", "Chapter 5.cbz"), plan.TargetRelativePath);
        Assert.False(plan.TargetIsMemberInput);
        Assert.False(plan.TargetIsExistingMerged);
        Assert.Equal(Path.Combine("Series", "Chapter 5.1.cbz"), plan.TargetRowSourceRelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_TwoParts_TargetsGeneratedBaseFileNameInReusedRowsStoredDirectory()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "New Title",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(11, "Chapter 20.1.cbz", "Old Dir/Chapter 20.1.cbz"),
                Row(12, "Chapter 20.2.cbz", "Old Dir/Chapter 20.2.cbz"),
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                ["Old Dir/Chapter 20.1.cbz"] = Facts("Old Dir/Chapter 20.1.cbz", "a.jpg", "b.jpg"),
                ["Old Dir/Chapter 20.2.cbz"] = Facts("Old Dir/Chapter 20.2.cbz", "c.jpg"),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot, operationId: "op-20").Plans);

        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, plan.Action);
        Assert.Equal(11, plan.TargetChapterId);
        Assert.Equal("Chapter 20.cbz", plan.TargetFileName);
        Assert.Equal("Old Dir/Chapter 20.cbz", plan.TargetRelativePath);
        Assert.Equal(Path.Combine(LibraryRoot, "Old Dir", "Chapter 20.cbz"), plan.TargetFullPath);
        Assert.False(plan.TargetIsMemberInput);
        Assert.Equal("Old Dir/Chapter 20.1.cbz", plan.TargetRowSourceRelativePath);
        Assert.Equal(
            Path.Combine(LibraryRoot, "Old Dir", "Chapter 20.1.cbz"),
            plan.TargetRowSourceFullPath
        );
        Assert.Equal(
            [
                Path.Combine("Old Dir", "Chapter 20.1.cbz"),
                Path.Combine("Old Dir", "Chapter 20.2.cbz"),
            ],
            plan.Members.Select(m => m.RelativePath)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_BaseChapterPlusPart_TargetsBaseInPlaceWithoutConsumingBase()
    {
        const string baseRelative = "Stored/Chapter 20.cbz";
        const string partRelative = "Stored/Chapter 20.2.cbz";
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "New Title",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(20, "Chapter 20.cbz", baseRelative),
                Row(21, "Chapter 20.2.cbz", partRelative),
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [baseRelative] = Facts(baseRelative, "a.jpg"),
                [partRelative] = Facts(partRelative, "b.jpg"),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, plan.Action);
        Assert.Equal(20, plan.TargetChapterId);
        Assert.Equal("Chapter 20.cbz", plan.TargetFileName);
        Assert.Equal(baseRelative, plan.TargetRelativePath);
        Assert.True(plan.TargetIsMemberInput);
        Assert.Null(plan.TargetRowSourceRelativePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_StopsAtGap_AndRejectsInvalidStarts()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(1, "Chapter 1.1.cbz"),
                Row(2, "Chapter 1.2.cbz"),
                Row(3, "Chapter 1.5.cbz"),
                Row(4, "Chapter 2.2.cbz"),
                Row(5, "Chapter 2.4.cbz"),
            ],
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergePlan base1 = result.Plans.Single(p => p.BaseChapterNumber == "1");
        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, base1.Action);
        Assert.Equal(["Chapter 1.1.cbz", "Chapter 1.2.cbz"], base1.Members.Select(m => m.FileName));
        Assert.Equal(["Chapter 1.5.cbz"], base1.UnmergeableMembers.Select(m => m.FileName));

        ChapterMergePlan base2 = result.Plans.Single(p => p.BaseChapterNumber == "2");
        Assert.Equal(ChapterMergePlanAction.None, base2.Action);
        Assert.Contains("no_consecutive_parts", base2.Reasons);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_SupportsBaseFollowedByDotTwoSpecialCase_AndRejectsBaseDotThree()
    {
        var valid = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(1, "Chapter 22.cbz"),
                Row(2, "Chapter 22.2.cbz"),
                Row(3, "Chapter 22.3.cbz"),
            ],
        };

        ChapterMergePlan validPlan = Assert.Single(Plan(valid).Plans);
        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, validPlan.Action);
        Assert.Equal(
            ["Chapter 22.cbz", "Chapter 22.2.cbz", "Chapter 22.3.cbz"],
            validPlan.Members.Select(m => m.FileName)
        );

        var invalid = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 22.cbz"), Row(2, "Chapter 22.3.cbz")],
        };

        ChapterMergePlan invalidPlan = Assert.Single(Plan(invalid).Plans);
        Assert.Equal(ChapterMergePlanAction.None, invalidPlan.Action);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_UnnumberedChapter_IsReportedAsMalformedConflict()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Bonus.cbz"), Row(2, "Chapter 5.1.cbz")],
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergeConflict conflict = Assert.Single(result.Conflicts, c =>
            c.Kind == "malformed_chapter_number"
        );
        Assert.Equal("Bonus.cbz", conflict.FileName);
        Assert.DoesNotContain(result.Plans, p => p.Action == ChapterMergePlanAction.CreateNewMerge);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public void PlannerAndNumberHelper_ParseInvariantly_UnderCommaDecimalCultures(
        string cultureName
    )
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = new CultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            Assert.True(ChapterNumberHelper.TryParseChapterNumber("5.1", out decimal parsed));
            Assert.Equal(5.1m, parsed);
            Assert.True(ChapterNumberHelper.TryGetBaseChapterNumber("5.1", out string baseNumber));
            Assert.Equal("5", baseNumber);
            Assert.True(ChapterNumberHelper.IsChapterPartNumber("5.3", "5"));

            var snapshot = new ChapterMergeSnapshot
            {
                PrimaryTitle = "Series",
                LibraryRoot = LibraryRoot,
                Chapters =
                [
                    Row(1, "Chapter 5.1.cbz"),
                    Row(2, "Chapter 5.2.cbz"),
                    Row(3, "Chapter 5.3.cbz"),
                ],
            };

            ChapterMergePlanResult result = Plan(snapshot);

            ChapterMergePlan plan = Assert.Single(result.Plans);
            Assert.Equal(ChapterMergePlanAction.CreateNewMerge, plan.Action);
            Assert.Equal("5", plan.BaseChapterNumber);
            Assert.Equal([5.1m, 5.2m, 5.3m], plan.Members.Select(m => m.ParsedChapterNumber));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_LatestChapterGroup_IsExcludedUnlessManuallyIncluded()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 7.1.cbz"), Row(2, "Chapter 7.2.cbz")],
        };

        ChapterMergePlan excluded = Assert.Single(Plan(snapshot, includeLatest: false).Plans);
        Assert.Equal(ChapterMergePlanAction.None, excluded.Action);
        Assert.Contains("latest_chapter_excluded", excluded.Reasons);

        ChapterMergePlan included = Assert.Single(Plan(snapshot, includeLatest: true).Plans);
        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, included.Action);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_ExtendsExistingMerged_WithAppendedConsecutivePart()
    {
        const string mergedRelative = "Old Title/Chapter 1.cbz";
        const string part13Relative = "Old Title/Chapter 1.3.cbz";
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 50,
            ChapterId = 100,
            FileName = "Chapter 1.cbz",
            RelativePath = mergedRelative,
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part(
                    "Chapter 1.1.cbz",
                    "1.1",
                    0,
                    1,
                    ["p1.jpg", "p2.png"],
                    "Old Title/Chapter 1.1.cbz",
                    1
                ),
                Part(
                    "Chapter 1.2.cbz",
                    "1.2",
                    2,
                    3,
                    ["p3.jpg", "p4.jpg"],
                    "Old Title/Chapter 1.2.cbz",
                    2
                ),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "New Title",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(3, "Chapter 1.3.cbz", part13Relative)],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [part13Relative] = Facts(part13Relative, "n1.jpg", "n2.jpg"),
                [mergedRelative] = new()
                {
                    RelativePath = mergedRelative,
                    Exists = true,
                    IsValidArchive = true,
                    PageNames = ["p1.jpg", "p2.png", "p3.jpg", "p4.jpg"],
                    PageCount = 4,
                },
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot, operationId: "op-extend").Plans);

        Assert.Equal(ChapterMergePlanAction.ExtendExistingMerged, plan.Action);
        Assert.Equal(3, plan.Members.Count);
        Assert.Equal("Chapter 1.3.cbz", Assert.Single(plan.NewMembers).FileName);
        Assert.Equal(6, plan.ExpectedPageCount);
        Assert.Equal(mergedRelative, plan.TargetRelativePath);
        Assert.Equal(100, plan.TargetChapterId);
        Assert.True(plan.TargetIsExistingMerged);
        Assert.False(plan.TargetIsMemberInput);

        OriginalChapterPart appended = plan.ResultingOriginalParts[2];
        Assert.Equal("1.3", appended.ChapterNumber);
        Assert.Equal((4, 5), (appended.StartPageIndex, appended.EndPageIndex));
        Assert.Equal(["n1.jpg", "n2.jpg"], appended.PageNames);
        Assert.Equal(part13Relative, appended.OriginalRelativePath);
        Assert.Equal(3, appended.OriginalChapterId);
        Assert.Equal("op-extend", appended.OperationId);
        Assert.All(plan.ResultingOriginalParts, part =>
            Assert.Equal("op-extend", part.OperationId)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_RebuildsExistingMerged_WhenNewPartSortsBeforeExistingMembers()
    {
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Series/Chapter 1.cbz",
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part(
                    "Chapter 1.2.cbz",
                    "1.2",
                    0,
                    1,
                    ["a.jpg", "b.jpg"],
                    "Series/Chapter 1.2.cbz",
                    2
                ),
                Part(
                    "Chapter 1.3.cbz",
                    "1.3",
                    2,
                    3,
                    ["c.jpg", "d.jpg"],
                    "Series/Chapter 1.3.cbz",
                    3
                ),
            ],
        };
        const string part11Relative = "Series/Chapter 1.1.cbz";
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 1.1.cbz", part11Relative)],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [part11Relative] = Facts(part11Relative, "x.jpg", "y.jpg"),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.RebuildExistingMerged, plan.Action);
        Assert.Equal(
            ["Chapter 1.1.cbz", "Chapter 1.2.cbz", "Chapter 1.3.cbz"],
            plan.Members.Select(m => m.FileName)
        );
        Assert.Equal(
            ["1.1", "1.2", "1.3"],
            plan.ResultingOriginalParts.Select(p => p.ChapterNumber)
        );
        Assert.Equal(
            (0, 1),
            (
                plan.ResultingOriginalParts[0].StartPageIndex,
                plan.ResultingOriginalParts[0].EndPageIndex
            )
        );
        Assert.Equal(
            (2, 3),
            (
                plan.ResultingOriginalParts[1].StartPageIndex,
                plan.ResultingOriginalParts[1].EndPageIndex
            )
        );
        Assert.Equal(
            (4, 5),
            (
                plan.ResultingOriginalParts[2].StartPageIndex,
                plan.ResultingOriginalParts[2].EndPageIndex
            )
        );
        Assert.Equal(6, plan.ExpectedPageCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_RebuildsExistingMerged_WhenBaseChapterArrives()
    {
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 22.cbz",
            RelativePath = "Series/Chapter 22.cbz",
            MergedChapterNumber = "22",
            OriginalParts =
            [
                Part("Chapter 22.2.cbz", "22.2", 0, 0, ["a.jpg"], "Series/Chapter 22.2.cbz", 2),
                Part("Chapter 22.3.cbz", "22.3", 1, 1, ["b.jpg"], "Series/Chapter 22.3.cbz", 3),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 22.cbz", "Incoming/Chapter 22.cbz")],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [Path.Combine("Series", "Chapter 22.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 22.cbz"),
                    "0001.jpg",
                    "0002.jpg"
                ),
                [Path.Combine("Incoming", "Chapter 22.cbz")] = Facts(
                    Path.Combine("Incoming", "Chapter 22.cbz"),
                    "base.jpg"
                ),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.RebuildExistingMerged, plan.Action);
        Assert.Equal(
            ["Chapter 22.cbz", "Chapter 22.2.cbz", "Chapter 22.3.cbz"],
            plan.Members.Select(m => m.FileName)
        );
        Assert.Equal(
            ["22", "22.2", "22.3"],
            plan.ResultingOriginalParts.Select(p => p.ChapterNumber)
        );
        Assert.Equal(10, plan.TargetChapterId);
        Assert.Equal(Path.Combine("Series", "Chapter 22.cbz"), plan.TargetRelativePath);
        Assert.True(plan.TargetIsExistingMerged);
        Assert.False(plan.TargetIsMemberInput);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_BaseChapterInPlace_AllowsTargetToEqualMemberInput()
    {
        const string baseRelative = "Old Name/Chapter 20.cbz";
        const string partRelative = "Old Name/Chapter 20.2.cbz";
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "New Name",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(10, "Chapter 20.cbz", baseRelative),
                Row(11, "Chapter 20.2.cbz", partRelative),
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [baseRelative] = Facts(baseRelative, "base.jpg", "base2.jpg"),
                [partRelative] = Facts(partRelative, "part.jpg"),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, plan.Action);
        Assert.Equal(["Chapter 20.cbz", "Chapter 20.2.cbz"], plan.Members.Select(m => m.FileName));
        Assert.Equal(10, plan.TargetChapterId);
        Assert.Equal("Chapter 20.cbz", plan.TargetFileName);
        Assert.Equal(baseRelative, plan.TargetRelativePath);
        Assert.True(plan.TargetIsMemberInput);
        Assert.Equal(3, plan.ExpectedPageCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_IdempotentRerunOfAlreadyMergedMembers_ReturnsNone()
    {
        var existingPart = Part(
            "Chapter 1.1.cbz",
            "1.1",
            0,
            0,
            ["a.jpg"],
            "Series/Chapter 1.1.cbz",
            1,
            "hash-1"
        );
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Series/Chapter 1.cbz",
            MergedChapterNumber = "1",
            OriginalParts = [existingPart],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 1.1.cbz", "Series/Chapter 1.1.cbz")],
            ExistingMerged = [existing],
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot, operationId: "new-op").Plans);

        Assert.Equal(ChapterMergePlanAction.None, plan.Action);
        Assert.Empty(plan.NewMembers);
        Assert.Equal([existingPart], plan.ResultingOriginalParts);
        Assert.Null(plan.ResultingOriginalParts[0].OperationId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_DuplicateChapterNumber_IsAConflict()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(1, "Chapter 1.1 v1.cbz"),
                Row(2, "Chapter 1.1 v2.cbz"),
                Row(3, "Chapter 1.2.cbz"),
            ],
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergePlan plan = Assert.Single(result.Plans);
        Assert.Equal(ChapterMergePlanAction.Conflict, plan.Action);
        Assert.Contains(result.Conflicts, c => c.Kind == "duplicate_chapter_number");
        Assert.Empty(plan.ResultingOriginalParts);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_IdenticalDuplicateIdentity_IsDedupedRatherThanConflicted()
    {
        var duplicate = Row(1, "Chapter 5.1.cbz");
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [duplicate, duplicate],
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.None, plan.Action);
        Assert.DoesNotContain(Plan(snapshot).Conflicts, c => c.Kind == "duplicate_chapter_number");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_IdentityMismatch_IsAConflict()
    {
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Series/Chapter 1.cbz",
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part("Chapter 1.1.cbz", "1.1", 0, 0, ["a.jpg"], "Series/Chapter 1.1.cbz", 1),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 1.9.cbz", "Series/Chapter 1.1.cbz")],
            ExistingMerged = [existing],
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergePlan plan = Assert.Single(result.Plans);
        Assert.Equal(ChapterMergePlanAction.Conflict, plan.Action);
        Assert.Contains(result.Conflicts, c => c.Kind == "identity_mismatch");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0, 2, new[] { "a.jpg", "b.jpg" })]
    [InlineData(1, 0, new[] { "a.jpg" })]
    public void CreatePlan_MalformedLegacyExistingParts_NeedsRecovery(
        int start,
        int end,
        string[] pageNames
    )
    {
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Series/Chapter 1.cbz",
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part("Chapter 1.1.cbz", "1.1", start, end, pageNames, "Series/Chapter 1.1.cbz", 1),
            ],
        };
        const string part12Relative = "Series/Chapter 1.2.cbz";
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(2, "Chapter 1.2.cbz", part12Relative)],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [part12Relative] = Facts(part12Relative, "n.jpg"),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.NeedsRecovery, plan.Action);
        Assert.Contains(plan.Reasons, reason =>
            reason.Contains("malformed_existing_original_parts", StringComparison.Ordinal)
        );
        Assert.Empty(plan.ResultingOriginalParts);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("empty")]
    public void CreatePlan_MissingOrInvalidSourceFacts_IsAConflict(string kind)
    {
        const string part1 = "Series/Chapter 5.1.cbz";
        const string part2 = "Series/Chapter 5.2.cbz";
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 5.1.cbz"), Row(2, "Chapter 5.2.cbz")],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [part1] = Facts(part1, "a.jpg"),
                [part2] = kind switch
                {
                    "missing" => new ChapterMergeFileFacts { RelativePath = part2, Exists = false },
                    "invalid" => new ChapterMergeFileFacts
                    {
                        RelativePath = part2,
                        Exists = true,
                        IsValidArchive = false,
                        Problem = "bad zip",
                    },
                    _ => new ChapterMergeFileFacts
                    {
                        RelativePath = part2,
                        Exists = true,
                        IsValidArchive = true,
                        PageNames = [],
                        PageCount = 0,
                    },
                },
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.Conflict, plan.Action);
        Assert.Empty(plan.ResultingOriginalParts);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_UsesStoredRowDirectory_AndEscapesCanonicalTitleForNewTargets()
    {
        var storedSnapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "New Title",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(1, "Chapter 3.1.cbz", "Old Title/Chapter 3.1.cbz"),
                Row(2, "Chapter 3.2.cbz", "Old Title/Chapter 3.2.cbz"),
            ],
        };

        ChapterMergePlan storedPlan = Assert.Single(Plan(storedSnapshot).Plans);
        Assert.Equal("Old Title/Chapter 3.cbz", storedPlan.TargetRelativePath);
        Assert.Equal("Old Title/Chapter 3.1.cbz", storedPlan.TargetRowSourceRelativePath);

        var ingestSnapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Bad/Title",
            LibraryRoot = LibraryRoot,
            IngestCandidates = [Ingest("Chapter 7.1.cbz"), Ingest("Chapter 7.2.cbz")],
        };

        ChapterMergePlan ingestPlan = Assert.Single(Plan(ingestSnapshot).Plans);
        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, ingestPlan.Action);
        Assert.Null(ingestPlan.TargetChapterId);
        Assert.Equal("Chapter 7.cbz", ingestPlan.TargetFileName);
        Assert.Equal(Path.Combine("Bad%2FTitle", "Chapter 7.cbz"), ingestPlan.TargetRelativePath);
        Assert.Equal(
            Path.Combine(LibraryRoot, "Bad%2FTitle", "Chapter 7.cbz"),
            ingestPlan.TargetFullPath
        );
        Assert.False(ingestPlan.TargetIsMemberInput);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false, null, ChapterMergePlanAction.QuarantineOrphan)]
    [InlineData(true, false, ChapterMergePlanAction.NeedsRecovery)]
    [InlineData(true, true, ChapterMergePlanAction.NeedsRecovery)]
    public void CreatePlan_PreExistingTargetWithoutRow_IsClassifiedAsOrphan(
        bool journalPresent,
        bool? journalCommitted,
        ChapterMergePlanAction expectedAction
    )
    {
        const string targetRelative = "Series/Chapter 7.cbz";
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            IngestCandidates =
            [
                Ingest("Chapter 7.1.cbz", "Ingest/Chapter 7.1.cbz"),
                Ingest("Chapter 7.2.cbz", "Ingest/Chapter 7.2.cbz"),
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [targetRelative] = new()
                {
                    RelativePath = targetRelative,
                    FullPath = Path.Combine(LibraryRoot, targetRelative),
                    Exists = true,
                    IsValidArchive = true,
                    PageNames = ["old.jpg"],
                    PageCount = 1,
                    JournalPresent = journalPresent,
                    JournalCommitted = journalCommitted,
                    JournalOperationId = journalPresent ? "pending-op" : null,
                },
            },
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergePlan plan = Assert.Single(result.Plans);
        Assert.Equal(expectedAction, plan.Action);
        Assert.True(plan.TargetPreExistsOnDisk);
        Assert.False(plan.TargetIsMemberInput);
        Assert.Empty(plan.ResultingOriginalParts);
        Assert.Contains(result.Conflicts, c =>
            c.Kind == (journalPresent ? "orphan_target_journal" : "orphan_target")
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_IngestCandidateWithSameRelativePathAsOrphanTarget_IsNotMemberInput()
    {
        const string targetRelative = "Series/Chapter 20.cbz";
        const string ingestRoot = "/ingest";
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            IngestCandidates =
            [
                new ChapterMergeChapter
                {
                    FileName = "Chapter 20.cbz",
                    RelativePath = targetRelative,
                    SourceFullPath = Path.Combine(ingestRoot, targetRelative),
                    ChapterNumber = "20",
                },
                new ChapterMergeChapter
                {
                    FileName = "Chapter 20.2.cbz",
                    RelativePath = "Series/Chapter 20.2.cbz",
                    SourceFullPath = Path.Combine(ingestRoot, "Series", "Chapter 20.2.cbz"),
                    ChapterNumber = "20.2",
                },
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [targetRelative] = new()
                {
                    RelativePath = targetRelative,
                    FullPath = Path.Combine(LibraryRoot, targetRelative),
                    Exists = true,
                    IsValidArchive = true,
                    PageNames = ["old.jpg"],
                    PageCount = 1,
                },
                [Path.Combine(ingestRoot, targetRelative)] = Facts(
                    Path.Combine(ingestRoot, targetRelative),
                    "base.jpg"
                ),
                [Path.Combine(ingestRoot, "Series", "Chapter 20.2.cbz")] = Facts(
                    Path.Combine(ingestRoot, "Series", "Chapter 20.2.cbz"),
                    "part.jpg"
                ),
            },
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergePlan plan = Assert.Single(result.Plans);
        Assert.Equal(ChapterMergePlanAction.QuarantineOrphan, plan.Action);
        Assert.False(plan.TargetIsMemberInput);
        Assert.Contains(result.Conflicts, c => c.Kind == "orphan_target");
        Assert.Empty(plan.ResultingOriginalParts);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_ExistingMergedArchiveWithExtraPage_IsNeedsRecovery()
    {
        const string mergedRelative = "Series/Chapter 20.cbz";
        const string partRelative = "Series/Chapter 20.3.cbz";
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 20.cbz",
            RelativePath = mergedRelative,
            MergedChapterNumber = "20",
            OriginalParts =
            [
                Part("Chapter 20.1.cbz", "20.1", 0, 0, ["0001.jpg"], "Series/Chapter 20.1.cbz", 1),
                Part("Chapter 20.2.cbz", "20.2", 1, 1, ["0002.jpg"], "Series/Chapter 20.2.cbz", 2),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(3, "Chapter 20.3.cbz", partRelative)],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [partRelative] = Facts(partRelative, "new.jpg"),
                [mergedRelative] = new()
                {
                    RelativePath = mergedRelative,
                    FullPath = Path.Combine(LibraryRoot, mergedRelative),
                    Exists = true,
                    IsValidArchive = true,
                    PageNames = ["0001.jpg", "0002.jpg", "0003.jpg"],
                    PageCount = 3,
                },
            },
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergePlan plan = Assert.Single(result.Plans);
        Assert.Equal(ChapterMergePlanAction.NeedsRecovery, plan.Action);
        Assert.Contains(plan.Reasons, reason =>
            reason.Contains("malformed_existing_original_parts", StringComparison.Ordinal)
        );
        Assert.Empty(plan.ResultingOriginalParts);
        Assert.Contains(result.Conflicts, c => c.Kind == "malformed_existing_original_parts");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_ExistingMergedBase_IsNotExcludedAsLatestWhenNewPartArrives()
    {
        const string mergedRelative = "Series/Chapter 20.cbz";
        const string partRelative = "Series/Chapter 20.3.cbz";
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 20.cbz",
            RelativePath = mergedRelative,
            MergedChapterNumber = "20",
            OriginalParts =
            [
                Part("Chapter 20.1.cbz", "20.1", 0, 0, ["0001.jpg"], "Series/Chapter 20.1.cbz", 1),
                Part("Chapter 20.2.cbz", "20.2", 1, 1, ["0002.jpg"], "Series/Chapter 20.2.cbz", 2),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(3, "Chapter 20.3.cbz", partRelative)],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [partRelative] = Facts(partRelative, "new.jpg"),
                [mergedRelative] = new()
                {
                    RelativePath = mergedRelative,
                    FullPath = Path.Combine(LibraryRoot, mergedRelative),
                    Exists = true,
                    IsValidArchive = true,
                    PageNames = ["0001.jpg", "0002.jpg"],
                    PageCount = 2,
                },
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot, includeLatest: false).Plans);

        Assert.Equal(ChapterMergePlanAction.ExtendExistingMerged, plan.Action);
        Assert.Equal("20", plan.BaseChapterNumber);
        Assert.Equal("Chapter 20.3.cbz", Assert.Single(plan.NewMembers).FileName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_AllUpscaledMembers_ProducesUpscaledMergePlan()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            UpscaledLibraryRoot = "/upscaled",
            Chapters =
            [
                Row(1, "Chapter 8.1.cbz", isUpscaled: true, profile: 7),
                Row(2, "Chapter 8.2.cbz", isUpscaled: true, profile: 7),
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [Path.Combine("Series", "Chapter 8.1.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 8.1.cbz"),
                    "a.png",
                    "b.png"
                ),
                [Path.Combine("Series", "Chapter 8.2.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 8.2.cbz"),
                    "c.png",
                    "d.png"
                ),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.CreateNewMerge, plan.Action);
        Assert.Equal(ChapterMergeUpscaledAction.MergeUpscaledParts, plan.UpscalePlan.Action);
        Assert.False(plan.ClearUpscaled);
        Assert.False(plan.UpscalePlan.ClearUpscaled);
        Assert.Equal(4, plan.UpscalePlan.ExpectedPageCount);
        Assert.Equal(2, plan.UpscalePlan.Members.Count);
        Assert.Equal(
            Path.Combine("/upscaled", "Series", "Chapter 8.cbz"),
            plan.UpscalePlan.TargetFullPath
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_MixedUpscaledMembers_ClearsUpscaledAndRequeues()
    {
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            UpscaledLibraryRoot = "/upscaled",
            Chapters =
            [
                Row(1, "Chapter 8.1.cbz", isUpscaled: true, profile: 7),
                Row(2, "Chapter 8.2.cbz"),
            ],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [Path.Combine("Series", "Chapter 8.1.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 8.1.cbz"),
                    "a.png"
                ),
                [Path.Combine("Series", "Chapter 8.2.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 8.2.cbz"),
                    "b.png"
                ),
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergeUpscaledAction.ClearUpscaledAndRequeue, plan.UpscalePlan.Action);
        Assert.True(plan.ClearUpscaled);
        Assert.True(plan.UpscalePlan.ClearUpscaled);
        Assert.True(plan.UpscalePlan.RequeueUpscale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetActionGroups_MapsCreateAndExtendDecisionsToUiGroupsWithoutExistingMembers()
    {
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Series/Chapter 1.cbz",
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part("Chapter 1.1.cbz", "1.1", 0, 0, ["a.jpg"], "Series/Chapter 1.1.cbz", 1),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters =
            [
                Row(2, "Chapter 1.2.cbz"),
                Row(3, "Chapter 2.1.cbz"),
                Row(4, "Chapter 2.2.cbz"),
            ],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [Path.Combine("Series", "Chapter 1.2.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 1.2.cbz"),
                    "b.jpg"
                ),
                [Path.Combine("Series", "Chapter 2.1.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 2.1.cbz"),
                    "c.jpg"
                ),
                [Path.Combine("Series", "Chapter 2.2.cbz")] = Facts(
                    Path.Combine("Series", "Chapter 2.2.cbz"),
                    "d.jpg"
                ),
            },
        };

        ChapterMergePlanResult plans = Plan(snapshot);
        ChapterMergeActionGroups groups = ChapterMergePlanner.GetActionGroups(plans);

        Assert.Equal([2], groups.NewMergeGroups.Keys.Select(int.Parse));
        Assert.Equal(
            ["Chapter 2.1.cbz", "Chapter 2.2.cbz"],
            groups.NewMergeGroups["2"].Select(m => m.FileName)
        );
        Assert.Equal([1], groups.AdditionsToExistingMerged.Keys.Select(int.Parse));
        Assert.Equal(
            ["Chapter 1.2.cbz"],
            groups.AdditionsToExistingMerged["1"].Select(m => m.FileName)
        );
        Assert.All(groups.AdditionsToExistingMerged["1"], member =>
            Assert.False(member.IsExistingMergedMember)
        );
        Assert.True(groups.HasAny);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SnapshotBuilder_FromManga_ExcludesMergedTargetRowsAndKeepsStoredPaths()
    {
        var library = new Library
        {
            Id = 5,
            Name = "Library",
            NotUpscaledLibraryPath = LibraryRoot,
            UpscaledLibraryPath = "/upscaled",
        };
        var manga = new Manga
        {
            Id = 9,
            PrimaryTitle = "Series",
            Library = library,
        };
        var mergedChapter = new Chapter
        {
            Id = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Stored/Chapter 1.cbz",
            Manga = manga,
            MangaId = manga.Id,
        };
        var part = new Chapter
        {
            Id = 1,
            FileName = "Chapter 1.1.cbz",
            RelativePath = "Stored/Chapter 1.1.cbz",
            Manga = manga,
            MangaId = manga.Id,
        };
        var other = new Chapter
        {
            Id = 2,
            FileName = "Chapter 2.cbz",
            RelativePath = "Stored/Chapter 2.cbz",
            Manga = manga,
            MangaId = manga.Id,
        };
        manga.Chapters.AddRange([mergedChapter, part, other]);
        var mergedInfo = new MergedChapterInfo
        {
            Id = 3,
            ChapterId = mergedChapter.Id,
            Chapter = mergedChapter,
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part("Chapter 1.1.cbz", "1.1", 0, 0, ["a.jpg"], "Stored/Chapter 1.1.cbz", 1),
            ],
        };

        ChapterMergeSnapshot snapshot = ChapterMergeSnapshotBuilder.FromManga(
            manga,
            candidateChapters: manga.Chapters,
            mergedChapterInfos: [mergedInfo]
        );

        Assert.Equal(9, snapshot.MangaId);
        Assert.Equal(5, snapshot.LibraryId);
        Assert.Equal(LibraryRoot, snapshot.LibraryRoot);
        Assert.Equal("/upscaled", snapshot.UpscaledLibraryRoot);
        Assert.DoesNotContain(snapshot.Chapters, chapter => chapter.ChapterId == 10);
        Assert.Contains(snapshot.Chapters, chapter => chapter.ChapterId == 1);
        ChapterMergeExistingMerged mapped = Assert.Single(snapshot.ExistingMerged);
        Assert.Equal("Stored/Chapter 1.cbz", mapped.RelativePath);
        Assert.Contains("2", snapshot.KnownChapterNumbers);
        Assert.Contains("1.1", snapshot.KnownChapterNumbers);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_MatchingLegacyMemberWithNewRowMetadata_RebuildsForNormalization()
    {
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Series/Chapter 1.cbz",
            MergedChapterNumber = "1",
            OriginalParts = [Part("Chapter 1.1.cbz", "1.1", 0, 0, ["a.jpg"])],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 1.1.cbz")],
            ExistingMerged = [existing],
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.RebuildExistingMerged, plan.Action);
        Assert.Contains("metadata_normalization", plan.Reasons);
        Assert.Empty(plan.NewMembers);
        OriginalChapterPart part = Assert.Single(plan.ResultingOriginalParts);
        Assert.Equal(Path.Combine("Series", "Chapter 1.1.cbz"), part.OriginalRelativePath);
        Assert.Equal(1, part.OriginalChapterId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_DuplicateExistingMergedRowsForSameBase_IsAConflict()
    {
        var first = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 1.cbz",
            RelativePath = "Series/Chapter 1.cbz",
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part("Chapter 1.1.cbz", "1.1", 0, 0, ["a.jpg"], "Series/Chapter 1.1.cbz", 1),
            ],
        };
        var second = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 2,
            ChapterId = 11,
            FileName = "Chapter 1 (2).cbz",
            RelativePath = "Series/Chapter 1 (2).cbz",
            MergedChapterNumber = "1",
            OriginalParts =
            [
                Part("Chapter 1.2.cbz", "1.2", 0, 0, ["b.jpg"], "Series/Chapter 1.2.cbz", 2),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            ExistingMerged = [first, second],
        };

        ChapterMergePlanResult result = Plan(snapshot);

        ChapterMergePlan plan = Assert.Single(result.Plans);
        Assert.Equal(ChapterMergePlanAction.Conflict, plan.Action);
        Assert.Contains(result.Conflicts, c => c.Kind == "duplicate_existing_merged");
        Assert.Empty(plan.ResultingOriginalParts);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OriginalChapterPart_JsonBackwardCompatibilityAndEqualityIncludeNewFields()
    {
        const string legacyJson = """
            {
              "FileName": "Chapter 1.1.cbz",
              "ChapterNumber": "1.1",
              "Metadata": { "Series": "Series", "ChapterTitle": "Chapter 1.1", "Number": "1.1" },
              "OriginalComicInfoXml": null,
              "PageNames": ["001.jpg"],
              "StartPageIndex": 0,
              "EndPageIndex": 0
            }
            """;

        OriginalChapterPart? legacy =
            System.Text.Json.JsonSerializer.Deserialize<OriginalChapterPart>(legacyJson);

        Assert.NotNull(legacy);
        Assert.Null(legacy!.OriginalRelativePath);
        Assert.Null(legacy.OriginalChapterId);
        Assert.Null(legacy.ContentHash);
        Assert.Null(legacy.OperationId);

        var withHash = new OriginalChapterPart
        {
            FileName = legacy.FileName,
            ChapterNumber = legacy.ChapterNumber,
            Metadata = legacy.Metadata,
            OriginalComicInfoXml = legacy.OriginalComicInfoXml,
            PageNames = legacy.PageNames.ToList(),
            StartPageIndex = legacy.StartPageIndex,
            EndPageIndex = legacy.EndPageIndex,
            ContentHash = "abc",
        };
        Assert.NotEqual(legacy, withHash);
        Assert.NotEqual(legacy.GetHashCode(), withHash.GetHashCode());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_LegacyEmptyPageNames_ExtendsAndPopulatesPreservedArchiveNames()
    {
        const string mergedRelative = "Series/Chapter 20.cbz";
        const string part13Relative = "Series/Chapter 20.3.cbz";
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 20.cbz",
            RelativePath = mergedRelative,
            MergedChapterNumber = "20",
            OriginalParts =
            [
                Part("Chapter 20.1.cbz", "20.1", 0, 1, [], "Series/Chapter 20.1.cbz", 1),
                Part("Chapter 20.2.cbz", "20.2", 2, 2, [], "Series/Chapter 20.2.cbz", 2),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(3, "Chapter 20.3.cbz", part13Relative)],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [part13Relative] = Facts(part13Relative, "n1.png"),
                [mergedRelative] = new()
                {
                    RelativePath = mergedRelative,
                    Exists = true,
                    IsValidArchive = true,
                    PageNames = ["p1.jpg", "p2.jpg", "p3.jpg"],
                    PageCount = 3,
                },
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot, operationId: "op-legacy").Plans);

        Assert.Equal(ChapterMergePlanAction.ExtendExistingMerged, plan.Action);
        Assert.Equal(["p1.jpg", "p2.jpg"], plan.ResultingOriginalParts[0].PageNames);
        Assert.Equal(["p3.jpg"], plan.ResultingOriginalParts[1].PageNames);
        Assert.Equal(["n1.png"], plan.ResultingOriginalParts[2].PageNames);
        Assert.Equal(["p1.jpg", "p2.jpg", "p3.jpg", "0001.png"], plan.ExpectedMergedPageNames);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreatePlan_LegacyEmptyPageNames_RebuildsWithCanonicalNames()
    {
        const string mergedRelative = "Series/Chapter 20.cbz";
        const string part11Relative = "Series/Chapter 20.1.cbz";
        var existing = new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = 1,
            ChapterId = 10,
            FileName = "Chapter 20.cbz",
            RelativePath = mergedRelative,
            MergedChapterNumber = "20",
            OriginalParts =
            [
                Part("Chapter 20.2.cbz", "20.2", 0, 0, [], "Series/Chapter 20.2.cbz", 2),
                Part("Chapter 20.3.cbz", "20.3", 1, 1, [], "Series/Chapter 20.3.cbz", 3),
            ],
        };
        var snapshot = new ChapterMergeSnapshot
        {
            PrimaryTitle = "Series",
            LibraryRoot = LibraryRoot,
            Chapters = [Row(1, "Chapter 20.1.cbz", part11Relative)],
            ExistingMerged = [existing],
            FileFacts = new Dictionary<string, ChapterMergeFileFacts>
            {
                [part11Relative] = Facts(part11Relative, "x.jpg"),
                [mergedRelative] = new()
                {
                    RelativePath = mergedRelative,
                    Exists = true,
                    IsValidArchive = true,
                    PageNames = ["p2.png", "p3.png"],
                    PageCount = 2,
                },
            },
        };

        ChapterMergePlan plan = Assert.Single(Plan(snapshot).Plans);

        Assert.Equal(ChapterMergePlanAction.RebuildExistingMerged, plan.Action);
        Assert.Equal(
            ["Chapter 20.1.cbz", "Chapter 20.2.cbz", "Chapter 20.3.cbz"],
            plan.ResultingOriginalParts.Select(part => part.FileName)
        );
        Assert.Equal(["x.jpg"], plan.ResultingOriginalParts[0].PageNames);
        Assert.Equal(["0001.png"], plan.ResultingOriginalParts[1].PageNames);
        Assert.Equal(["0002.png"], plan.ResultingOriginalParts[2].PageNames);
        Assert.Equal(["0000.jpg", "0001.png", "0002.png"], plan.ExpectedMergedPageNames);
    }
}
