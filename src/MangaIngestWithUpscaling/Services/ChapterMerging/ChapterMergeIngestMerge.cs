using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     One ingest-time chapter part offered to the planner before it has a library chapter row or a
///     placed archive. <see cref="SourceFullPath" /> is the physical ingest file while
///     <see cref="RelativePath" /> is the renamed ingest-relative path used for identity and
///     stored original-part metadata.
/// </summary>
public sealed record ChapterMergeIngestCandidate(
    string FileName,
    string RelativePath,
    string SourceFullPath,
    string? ChapterNumber,
    ExtractedMetadata Metadata,
    ChapterStorageType StorageType = ChapterStorageType.Cbz
);

/// <summary>
///     Outcome of one planner-driven ingest merge pass for a manga. <see cref="HandledSourcePaths" />
///     contains the ingest source files of candidates that were part of a merge plan (executed,
///     conflicting or failed) and must therefore be excluded from individual placement: consumed
///     files are deleted by post-commit journal recovery, while failed/conflicting inputs are kept in
///     the ingest tree untouched.
/// </summary>
public sealed record ChapterMergeIngestMergeResult(
    IReadOnlyList<MergeInfo> Merges,
    IReadOnlySet<string> HandledSourcePaths,
    IReadOnlyList<ChapterMergeConflict> Conflicts,
    bool ExecutionAttempted
)
{
    public static ChapterMergeIngestMergeResult Empty { get; } =
        new([], new HashSet<string>(StringComparer.Ordinal), [], false);
}
