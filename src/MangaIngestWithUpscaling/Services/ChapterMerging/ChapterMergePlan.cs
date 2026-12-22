using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

public enum ChapterMergePlanAction
{
    None,
    CreateNewMerge,
    ExtendExistingMerged,
    RebuildExistingMerged,
    QuarantineOrphan,
    Conflict,
    NeedsRecovery,
}

public enum ChapterMergeUpscaledAction
{
    None,
    MergeUpscaledParts,
    RebuildUpscaledParts,
    ClearUpscaledAndRequeue,
}

/// <summary>
///     A chapter row (or an ingest candidate when <see cref="ChapterId" /> is null) offered to the
///     planner as a potential member of a merged chapter.
/// </summary>
public sealed record ChapterMergeChapter
{
    public int? ChapterId { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    public string? SourceFullPath { get; init; }
    public ChapterStorageType StorageType { get; init; } = ChapterStorageType.Cbz;
    public bool IsUpscaled { get; init; }
    public int? UpscalerProfileId { get; init; }
    public string? ChapterNumber { get; init; }
    public ExtractedMetadata? Metadata { get; init; }
    public string? OriginalComicInfoXml { get; init; }
    public bool IsIngestCandidate => ChapterId is null;

    public static ChapterMergeChapter FromChapter(Chapter chapter)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        return new ChapterMergeChapter
        {
            ChapterId = chapter.Id,
            FileName = chapter.FileName,
            RelativePath = chapter.RelativePath,
            ChapterNumber = ChapterNumberHelper.ExtractChapterNumber(chapter.FileName),
            IsUpscaled = chapter.IsUpscaled,
            UpscalerProfileId = chapter.UpscalerProfileId,
        };
    }

    public static ChapterMergeChapter FromFoundChapter(FoundChapter chapter)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        return new ChapterMergeChapter
        {
            ChapterId = null,
            FileName = chapter.FileName,
            RelativePath = chapter.RelativePath,
            StorageType = chapter.StorageType,
            ChapterNumber = ChapterNumberHelper.ExtractChapterNumber(chapter),
            Metadata = chapter.Metadata,
        };
    }
}

/// <summary>An existing merged-chapter row and its recorded original parts.</summary>
public sealed record ChapterMergeExistingMerged
{
    public int MergedChapterInfoId { get; init; }
    public int ChapterId { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    public string MergedChapterNumber { get; init; } = string.Empty;
    public IReadOnlyList<OriginalChapterPart> OriginalParts { get; init; } = [];
    public bool IsUpscaled { get; init; }
    public int? UpscalerProfileId { get; init; }
    public ExtractedMetadata? Metadata { get; init; }

    public static ChapterMergeExistingMerged FromMergedChapterInfo(MergedChapterInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return new ChapterMergeExistingMerged
        {
            MergedChapterInfoId = info.Id,
            ChapterId = info.ChapterId,
            FileName = info.Chapter?.FileName ?? string.Empty,
            RelativePath = info.Chapter?.RelativePath ?? string.Empty,
            MergedChapterNumber = info.MergedChapterNumber,
            OriginalParts = info.OriginalParts?.ToList() ?? [],
            IsUpscaled = info.Chapter?.IsUpscaled ?? false,
            UpscalerProfileId = info.Chapter?.UpscalerProfileId,
        };
    }
}

/// <summary>
///     Optional, read-only file facts the planner may use to classify membership, orphan targets and
///     malformed archives without performing any filesystem writes of its own.
/// </summary>
public sealed record ChapterMergeFileFacts
{
    public string? RelativePath { get; init; }
    public string? FullPath { get; init; }
    public bool Exists { get; init; }
    public bool? IsValidArchive { get; init; }
    public IReadOnlyList<string>? PageNames { get; init; }
    public int? PageCount { get; init; }
    public string? ContentHash { get; init; }
    public ExtractedMetadata? Metadata { get; init; }
    public string? OriginalComicInfoXml { get; init; }
    public string? Problem { get; init; }
    public bool JournalPresent { get; init; }
    public bool? JournalCommitted { get; init; }
    public string? JournalOperationId { get; init; }

    public int EffectivePageCount => PageCount ?? PageNames?.Count ?? 0;
}

public sealed record ChapterMergeSnapshot
{
    public int? LibraryId { get; init; }
    public int? MangaId { get; init; }
    public string PrimaryTitle { get; init; } = string.Empty;
    public string? LibraryRoot { get; init; }
    public string? UpscaledLibraryRoot { get; init; }
    public IReadOnlyList<ChapterMergeChapter> Chapters { get; init; } = [];
    public IReadOnlyList<ChapterMergeChapter> IngestCandidates { get; init; } = [];
    public IReadOnlyList<ChapterMergeExistingMerged> ExistingMerged { get; init; } = [];
    public IReadOnlyList<string> KnownChapterNumbers { get; init; } = [];
    public IReadOnlyDictionary<string, ChapterMergeFileFacts>? FileFacts { get; init; }
}

public sealed record ChapterMergeOptions
{
    /// <summary>Manual "include latest" switch; when true the latest chapter group is not excluded.</summary>
    public bool IncludeLatestChapters { get; init; }

    /// <summary>
    ///     Optional explicit latest predicate (compatibility with existing grouping callers). Receives
    ///     the base chapter number and returns true when the group must be excluded as latest.
    /// </summary>
    public Func<string, bool>? LatestChapterPredicate { get; init; }

    /// <summary>Operation id recorded on resulting original parts for journal/DB-commit witnessing.</summary>
    public string? OperationId { get; init; }

    /// <summary>
    ///     Reject existing merged rows whose recorded page ranges/page names cannot be reconstructed
    ///     before modifying them. Kept on by default; compatibility grouping supplies valid stubs.
    /// </summary>
    public bool ValidateExistingPageMetadata { get; init; } = true;
}

public sealed record ChapterMergeUpscaledMember
{
    public string ChapterNumber { get; init; } = string.Empty;
    public string? SourceRelativePath { get; init; }
    public string? SourceFullPath { get; init; }
    public string? TargetRelativePath { get; init; }
    public string? TargetFullPath { get; init; }
    public int? ExpectedPageCount { get; init; }
    public bool IsExistingMergedMember { get; init; }
    public bool IsUpscaled { get; init; }
}

public sealed record ChapterMergeUpscalePlan
{
    public ChapterMergeUpscaledAction Action { get; init; } = ChapterMergeUpscaledAction.None;
    public string? TargetRelativePath { get; init; }
    public string? TargetFullPath { get; init; }
    public int ExpectedPageCount { get; init; }
    public bool ClearUpscaled { get; init; }
    public bool RequeueUpscale { get; init; }
    public IReadOnlyList<ChapterMergeUpscaledMember> Members { get; init; } = [];

    public static ChapterMergeUpscalePlan None { get; } = new();
}

public sealed record ChapterMergePlannedMember
{
    public string Identity { get; init; } = string.Empty;
    public int? ChapterId { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string? RelativePath { get; init; }
    public string? SourceFullPath { get; init; }
    public string ChapterNumber { get; init; } = string.Empty;
    public decimal ParsedChapterNumber { get; init; }
    public bool IsExistingMergedMember { get; init; }
    public bool IsIngestCandidate { get; init; }
    public bool IsTargetSource { get; init; }
    public bool IsUpscaled { get; init; }
    public int? UpscalerProfileId { get; init; }
    public ExtractedMetadata? Metadata { get; init; }
    public string? OriginalComicInfoXml { get; init; }
    public string? ContentHash { get; init; }

    /// <summary>Predicted start page index in the resulting merged archive.</summary>
    public int? StartPageIndex { get; init; }

    /// <summary>Predicted end page index in the resulting merged archive.</summary>
    public int? EndPageIndex { get; init; }

    /// <summary>Source page names preserved in the resulting <see cref="OriginalChapterPart" />.</summary>
    public IReadOnlyList<string> PageNames { get; init; } = [];

    /// <summary>Predicted entry names in the resulting merged archive for this member's pages.</summary>
    public IReadOnlyList<string> ResultingPageNames { get; init; } = [];

    public ChapterMergeFileFacts? Facts { get; init; }
    public OriginalChapterPart? ExistingOriginalPart { get; init; }
}

public sealed record ChapterMergePlan
{
    public string BaseChapterNumber { get; init; } = string.Empty;
    public decimal BaseNumber { get; init; }
    public ChapterMergePlanAction Action { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public IReadOnlyList<ChapterMergePlannedMember> Members { get; init; } = [];
    public IReadOnlyList<ChapterMergePlannedMember> NewMembers { get; init; } = [];
    public IReadOnlyList<ChapterMergePlannedMember> UnmergeableMembers { get; init; } = [];

    public int? TargetChapterId { get; init; }
    public string? TargetFileName { get; init; }
    public string? TargetRelativePath { get; init; }
    public string? TargetFullPath { get; init; }
    public bool TargetIsExistingMerged { get; init; }
    public int? ExistingMergedChapterId { get; init; }
    public int? ExistingMergedChapterInfoId { get; init; }
    public bool TargetIsMemberInput { get; init; }
    public bool TargetPreExistsOnDisk { get; init; }

    /// <summary>
    ///     Stored relative path of the chapter row reused as the merged target row when that row's
    ///     old archive path differs from <see cref="TargetRelativePath" />. The old file is a consumed
    ///     source archive that the executor deletes only after a committed database save.
    /// </summary>
    public string? TargetRowSourceRelativePath { get; init; }

    /// <summary>Full path of <see cref="TargetRowSourceRelativePath" /> when it is known.</summary>
    public string? TargetRowSourceFullPath { get; init; }

    public IReadOnlyList<OriginalChapterPart> ResultingOriginalParts { get; init; } = [];
    public int ExpectedPageCount { get; init; }
    public IReadOnlyList<string> ExpectedMergedPageNames { get; init; } = [];
    public ChapterMergeUpscalePlan UpscalePlan { get; init; } = ChapterMergeUpscalePlan.None;

    public bool ClearUpscaled => UpscalePlan.ClearUpscaled;
}

public sealed record ChapterMergeConflict
{
    public string Kind { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string? BaseChapterNumber { get; init; }
    public int? ChapterId { get; init; }
    public string? FileName { get; init; }
    public string? RelativePath { get; init; }
    public string? ChapterNumber { get; init; }
}

public sealed record ChapterMergePlanResult
{
    public IReadOnlyList<ChapterMergePlan> Plans { get; init; } = [];
    public IReadOnlyList<ChapterMergeConflict> Conflicts { get; init; } = [];
}

public sealed record ChapterMergeActionGroups
{
    public IReadOnlyDictionary<
        string,
        IReadOnlyList<ChapterMergePlannedMember>
    > NewMergeGroups { get; init; } =
        new Dictionary<string, IReadOnlyList<ChapterMergePlannedMember>>();

    public IReadOnlyDictionary<
        string,
        IReadOnlyList<ChapterMergePlannedMember>
    > AdditionsToExistingMerged { get; init; } =
        new Dictionary<string, IReadOnlyList<ChapterMergePlannedMember>>();

    public bool HasAny => NewMergeGroups.Count > 0 || AdditionsToExistingMerged.Count > 0;
}
