using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     Pure, deterministic chapter-part merge planner. It unifies existing merged memberships, active
///     chapter rows and ingest candidates into one ordered membership model and decides what action (if
///     any) should happen for each base chapter number. It never reads or writes the filesystem or
///     database: optional <see cref="ChapterMergeFileFacts" /> and <see cref="ChapterMergeSnapshot.KnownChapterNumbers" />
///     are supplied by the caller.
/// </summary>
public static class ChapterMergePlanner
{
    private const decimal Tolerance = ChapterNumberHelper.DecimalComparisonTolerance;

    private sealed class MemberNode
    {
        public string Identity { get; set; } = string.Empty;
        public int? ChapterId { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string? RelativePath { get; set; }
        public string? SourceFullPath { get; set; }
        public string ChapterNumber { get; set; } = string.Empty;
        public decimal Number { get; set; }
        public bool IsExistingMergedMember { get; set; }
        public bool IsIngestCandidate { get; set; }
        public bool IsUpscaled { get; set; }
        public int? UpscalerProfileId { get; set; }
        public ExtractedMetadata? Metadata { get; set; }
        public string? OriginalComicInfoXml { get; set; }
        public string? ContentHash { get; set; }
        public ChapterMergeFileFacts? Facts { get; set; }
        public OriginalChapterPart? ExistingPart { get; set; }
    }

    private sealed class GroupBuilder
    {
        public decimal BaseNumber { get; init; }
        public string BaseChapterNumber { get; init; } = string.Empty;
        public List<ChapterMergeExistingMerged> ExistingRows { get; } = [];
        public List<MemberNode> ExistingNodes { get; } = [];
        public List<MemberNode> NewNodes { get; } = [];
        public List<string> ExistingMalformedReasons { get; } = [];
        public List<ChapterMergeConflict> Conflicts { get; } = [];
        public bool MetadataNormalizationNeeded { get; set; }
    }

    private sealed record TargetInfo
    {
        public int? TargetChapterId { get; init; }
        public string? TargetFileName { get; init; }
        public string? TargetRelativePath { get; init; }
        public string? TargetFullPath { get; init; }
        public bool TargetIsExistingMerged { get; init; }
        public int? ExistingMergedChapterId { get; init; }
        public int? ExistingMergedChapterInfoId { get; init; }
        public string? TargetRowSourceRelativePath { get; init; }
        public string? TargetRowSourceFullPath { get; init; }
    }

    public static ChapterMergePlanResult CreatePlan(
        ChapterMergeSnapshot snapshot,
        ChapterMergeOptions? options = null
    )
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        options ??= new ChapterMergeOptions();

        var resultConflicts = new List<ChapterMergeConflict>();
        var groups = new Dictionary<decimal, GroupBuilder>();
        List<string?> knownNumbers = CollectKnownChapterNumbers(snapshot);

        HashSet<int> mergedTargetIds = snapshot
            .ExistingMerged.Select(row => row.ChapterId)
            .ToHashSet();

        foreach (ChapterMergeExistingMerged row in snapshot.ExistingMerged)
        {
            if (
                !ChapterNumberHelper.TryParseChapterNumber(
                    row.MergedChapterNumber,
                    out decimal mergedNumber
                )
                || Math.Abs(mergedNumber - Math.Floor(mergedNumber)) > Tolerance
            )
            {
                resultConflicts.Add(
                    new ChapterMergeConflict
                    {
                        Kind = "malformed_existing_merged_number",
                        Reason =
                            $"existing merged chapter row {row.ChapterId} has an invalid merged chapter number '{row.MergedChapterNumber}'",
                        ChapterId = row.ChapterId,
                        FileName = row.FileName,
                        RelativePath = row.RelativePath,
                        ChapterNumber = row.MergedChapterNumber,
                    }
                );
                continue;
            }

            decimal baseNumber = Math.Floor(mergedNumber);
            GroupBuilder group = GetGroup(groups, baseNumber);
            group.ExistingRows.Add(row);

            foreach (OriginalChapterPart part in row.OriginalParts)
            {
                if (
                    !TryResolveChapterNumber(
                        part.ChapterNumber,
                        part.FileName,
                        out string chapterNumber,
                        out decimal number
                    )
                )
                {
                    group.ExistingMalformedReasons.Add(
                        $"malformed_existing_original_part: part '{part.FileName}' in merged chapter {row.ChapterId} has no valid chapter number"
                    );
                    continue;
                }

                if (Math.Floor(number) != baseNumber)
                {
                    group.ExistingMalformedReasons.Add(
                        $"existing_part_base_mismatch: part '{part.FileName}' ({chapterNumber}) does not belong to base {group.BaseChapterNumber}"
                    );
                }

                string? relative = part.OriginalRelativePath;
                var node = new MemberNode
                {
                    Identity = MakeIdentity(relative, part.FileName, chapterNumber),
                    ChapterId = part.OriginalChapterId,
                    FileName = part.FileName,
                    RelativePath = relative,
                    SourceFullPath = ResolveFullPath(snapshot, relative),
                    ChapterNumber = chapterNumber,
                    Number = number,
                    IsExistingMergedMember = true,
                    IsUpscaled = row.IsUpscaled,
                    UpscalerProfileId = row.UpscalerProfileId,
                    Metadata = part.Metadata,
                    OriginalComicInfoXml = part.OriginalComicInfoXml,
                    ContentHash = part.ContentHash,
                    ExistingPart = part,
                };
                group.ExistingNodes.Add(node);
            }
        }

        foreach (ChapterMergeExistingMerged row in snapshot.ExistingMerged)
        {
            if (
                !ChapterNumberHelper.TryParseChapterNumber(
                    row.MergedChapterNumber,
                    out decimal mergedNumber
                )
            )
            {
                continue;
            }

            decimal baseNumber = Math.Floor(mergedNumber);
            if (!groups.TryGetValue(baseNumber, out GroupBuilder? group))
            {
                continue;
            }

            if (group.ExistingRows.Count > 1)
            {
                AddGroupConflict(
                    group,
                    resultConflicts,
                    "duplicate_existing_merged",
                    $"base {group.BaseChapterNumber} has {group.ExistingRows.Count} existing merged chapter rows"
                );
            }
        }

        foreach (ChapterMergeChapter source in snapshot.Chapters.Concat(snapshot.IngestCandidates))
        {
            if (source.ChapterId is int sourceId && mergedTargetIds.Contains(sourceId))
            {
                continue;
            }

            // Folder-stored chapters are converted and placed by the ingest pipeline; the merge
            // writer publishes archive targets and cannot consume a directory, so leaving them out
            // of merge groups keeps them on the individual placement path instead of turning them
            // into a conflict that would mark the source as handled and drop it.
            if (source.StorageType == ChapterStorageType.Folder)
            {
                continue;
            }

            if (
                !TryResolveChapterNumber(
                    source.ChapterNumber,
                    source.FileName,
                    out string chapterNumber,
                    out decimal number
                )
            )
            {
                resultConflicts.Add(
                    new ChapterMergeConflict
                    {
                        Kind = "malformed_chapter_number",
                        Reason =
                            $"chapter '{source.FileName}' has no valid chapter number (value: '{source.ChapterNumber ?? string.Empty}')",
                        ChapterId = source.ChapterId,
                        FileName = source.FileName,
                        RelativePath = source.RelativePath,
                        ChapterNumber = source.ChapterNumber,
                    }
                );
                continue;
            }

            decimal baseNumber = Math.Floor(number);
            GroupBuilder group = GetGroup(groups, baseNumber);
            string? relative = string.IsNullOrWhiteSpace(source.RelativePath)
                ? null
                : source.RelativePath;
            string? fullPath = ResolveFullPath(snapshot, relative, source.SourceFullPath);
            ChapterMergeFileFacts? facts = LookupFacts(snapshot, relative, fullPath);
            var node = new MemberNode
            {
                Identity = MakeIdentity(relative, source.FileName, chapterNumber),
                ChapterId = source.ChapterId,
                FileName = source.FileName,
                RelativePath = relative,
                SourceFullPath = fullPath,
                ChapterNumber = chapterNumber,
                Number = number,
                IsIngestCandidate = source.IsIngestCandidate || source.ChapterId is null,
                IsUpscaled = source.IsUpscaled,
                UpscalerProfileId = source.UpscalerProfileId,
                Metadata = source.Metadata ?? facts?.Metadata,
                OriginalComicInfoXml = source.OriginalComicInfoXml ?? facts?.OriginalComicInfoXml,
                ContentHash = facts?.ContentHash,
                Facts = facts,
            };

            AddNewSource(group, node, resultConflicts);
        }

        var plans = new List<ChapterMergePlan>();
        foreach (GroupBuilder group in groups.Values.OrderBy(g => g.BaseNumber))
        {
            plans.Add(BuildGroupPlan(group, snapshot, options, knownNumbers, resultConflicts));
        }

        return new ChapterMergePlanResult { Plans = plans, Conflicts = resultConflicts };
    }

    /// <summary>
    ///     Maps planner decisions to the UI's new-merge groups and additions-to-existing-merged groups.
    ///     Only non-merged, newly added members are included, so existing merged pages never appear as
    ///     selectable inputs.
    /// </summary>
    public static ChapterMergeActionGroups GetActionGroups(
        ChapterMergePlanResult planResult,
        IReadOnlyCollection<int>? activeChapterIds = null
    )
    {
        ArgumentNullException.ThrowIfNull(planResult);
        var newGroups = new Dictionary<string, IReadOnlyList<ChapterMergePlannedMember>>();
        var additions = new Dictionary<string, IReadOnlyList<ChapterMergePlannedMember>>();

        foreach (ChapterMergePlan plan in planResult.Plans)
        {
            bool selectable(ChapterMergePlannedMember member) =>
                !member.IsExistingMergedMember
                && (
                    activeChapterIds is null
                    || member.ChapterId is not int id
                    || activeChapterIds.Contains(id)
                );

            if (plan.Action == ChapterMergePlanAction.CreateNewMerge)
            {
                List<ChapterMergePlannedMember> members = plan.Members.Where(selectable).ToList();
                if (members.Count > 0)
                {
                    newGroups[plan.BaseChapterNumber] = members;
                }
            }
            else if (
                plan.Action
                is ChapterMergePlanAction.ExtendExistingMerged
                    or ChapterMergePlanAction.RebuildExistingMerged
            )
            {
                List<ChapterMergePlannedMember> members = plan
                    .NewMembers.Where(selectable)
                    .ToList();
                if (members.Count > 0)
                {
                    additions[plan.BaseChapterNumber] = members;
                }
            }
        }

        return new ChapterMergeActionGroups
        {
            NewMergeGroups = newGroups,
            AdditionsToExistingMerged = additions,
        };
    }

    private static ChapterMergePlan BuildGroupPlan(
        GroupBuilder group,
        ChapterMergeSnapshot snapshot,
        ChapterMergeOptions options,
        List<string?> knownNumbers,
        List<ChapterMergeConflict> resultConflicts
    )
    {
        List<MemberNode> sortedAll = SortNodes(group.ExistingNodes.Concat(group.NewNodes));
        List<MemberNode> sortedNew = SortNodes(group.NewNodes);

        if (group.ExistingRows.Count > 1)
        {
            return BuildNonActionablePlan(
                group,
                ChapterMergePlanAction.Conflict,
                group.Conflicts.Select(c => $"{c.Kind}: {c.Reason}").ToList(),
                sortedAll,
                snapshot,
                existing: null,
                newMembers: sortedNew
            );
        }

        ChapterMergeExistingMerged? existingRow =
            group.ExistingRows.Count == 1 ? group.ExistingRows[0] : null;

        // The latest-chapter rule protects new merge groups only. Additions/rebuilds into an
        // existing merged base are continuation of an already-approved merge and stay allowed.
        bool isLatest =
            !options.IncludeLatestChapters
            && existingRow is null
            && (
                options.LatestChapterPredicate is not null
                    ? options.LatestChapterPredicate(group.BaseChapterNumber)
                    : ChapterNumberHelper.IsLatestChapterBase(group.BaseNumber, knownNumbers)
            );
        if (isLatest)
        {
            TargetInfo latestTarget = ResolveTarget(
                group,
                existingRow,
                sortedAll,
                sortedNew,
                snapshot
            );
            return BuildNonePlan(
                group,
                ["latest_chapter_excluded"],
                sortedAll,
                existingRow,
                latestTarget,
                snapshot
            );
        }

        if (group.Conflicts.Count > 0)
        {
            TargetInfo conflictTarget = ResolveTarget(
                group,
                existingRow,
                sortedAll,
                sortedNew,
                snapshot
            );
            return new ChapterMergePlan
            {
                BaseChapterNumber = group.BaseChapterNumber,
                BaseNumber = group.BaseNumber,
                Action = ChapterMergePlanAction.Conflict,
                Reasons = group.Conflicts.Select(c => $"{c.Kind}: {c.Reason}").ToList(),
                Members = sortedAll.Select(n => ToPlannedMember(n, false)).ToList(),
                NewMembers = sortedNew.Select(n => ToPlannedMember(n, false)).ToList(),
                TargetChapterId = conflictTarget.TargetChapterId,
                TargetFileName = conflictTarget.TargetFileName,
                TargetRelativePath = conflictTarget.TargetRelativePath,
                TargetFullPath = conflictTarget.TargetFullPath,
                TargetIsExistingMerged = conflictTarget.TargetIsExistingMerged,
                ExistingMergedChapterId = conflictTarget.ExistingMergedChapterId,
                ExistingMergedChapterInfoId = conflictTarget.ExistingMergedChapterInfoId,
                TargetRowSourceRelativePath = conflictTarget.TargetRowSourceRelativePath,
                TargetRowSourceFullPath = conflictTarget.TargetRowSourceFullPath,
            };
        }

        // Duplicate chapter numbers are conflicts unless the identities were already deduplicated.
        List<string> duplicateReasons = FindDuplicateNumberReasons(sortedAll);
        if (duplicateReasons.Count > 0)
        {
            GroupBuilder conflictGroup = group;
            foreach (string reason in duplicateReasons)
            {
                AddGroupConflict(
                    conflictGroup,
                    resultConflicts,
                    "duplicate_chapter_number",
                    reason
                );
            }

            return BuildNonActionablePlan(
                group,
                ChapterMergePlanAction.Conflict,
                duplicateReasons.Select(r => $"duplicate_chapter_number: {r}").ToList(),
                sortedAll,
                snapshot,
                existingRow,
                sortedNew
            );
        }

        bool hasNewSources = group.NewNodes.Count > 0;

        if (existingRow is null)
        {
            // New merge candidate: only a leading consecutive sequence of at least two members merges.
            int sequenceCount = ChapterNumberHelper.CountLeadingConsecutiveParts(
                sortedAll.Select(n => n.Number).ToList(),
                group.BaseNumber
            );
            List<MemberNode> sequence = sortedAll.Take(sequenceCount).ToList();
            List<MemberNode> unmergeable = sortedAll.Skip(sequenceCount).ToList();

            if (sequence.Count < 2)
            {
                TargetInfo noneTarget = ResolveTarget(
                    group,
                    existingRow,
                    sortedAll,
                    sortedNew,
                    snapshot
                );
                return BuildNonePlan(
                    group,
                    ["no_consecutive_parts"],
                    sortedAll,
                    existingRow,
                    noneTarget,
                    snapshot,
                    unmergeableMembers: unmergeable
                );
            }

            return BuildMergePlan(
                group,
                existingRow,
                sequence,
                newMembers: sequence,
                unmergeable,
                ChapterMergePlanAction.CreateNewMerge,
                extraReasons: [],
                snapshot,
                options,
                resultConflicts,
                validateExisting: false
            );
        }

        if (!hasNewSources)
        {
            if (group.MetadataNormalizationNeeded)
            {
                List<MemberNode> existingSequence = SortNodes(group.ExistingNodes);
                return BuildMergePlan(
                    group,
                    existingRow,
                    existingSequence,
                    newMembers: [],
                    unmergeable: [],
                    ChapterMergePlanAction.RebuildExistingMerged,
                    extraReasons: ["metadata_normalization"],
                    snapshot,
                    options,
                    resultConflicts,
                    validateExisting: true
                );
            }

            TargetInfo existingTarget = ResolveTarget(
                group,
                existingRow,
                sortedAll,
                sortedNew,
                snapshot
            );
            return BuildNonePlan(
                group,
                ["no_new_parts"],
                sortedAll,
                existingRow,
                existingTarget,
                snapshot
            );
        }

        if (group.ExistingMalformedReasons.Count > 0)
        {
            return BuildNonActionablePlan(
                group,
                ChapterMergePlanAction.NeedsRecovery,
                group.ExistingMalformedReasons.ToList(),
                sortedAll,
                snapshot,
                existingRow,
                sortedNew
            );
        }

        int combinedSequenceCount = ChapterNumberHelper.CountLeadingConsecutiveParts(
            sortedAll.Select(n => n.Number).ToList(),
            group.BaseNumber
        );
        List<MemberNode> combinedSequence = sortedAll.Take(combinedSequenceCount).ToList();
        List<MemberNode> combinedUnmergeable = sortedAll.Skip(combinedSequenceCount).ToList();

        bool allExistingInSequence = group.ExistingNodes.All(combinedSequence.Contains);
        if (!allExistingInSequence)
        {
            return BuildNonActionablePlan(
                group,
                ChapterMergePlanAction.NeedsRecovery,
                [
                    "existing_merged_sequence_gap: the existing merged membership is not a contiguous part sequence with the supplied chapters",
                ],
                sortedAll,
                snapshot,
                existingRow,
                sortedNew
            );
        }

        List<MemberNode> selectedNew = combinedSequence
            .Where(n => !n.IsExistingMergedMember)
            .ToList();
        if (selectedNew.Count == 0)
        {
            TargetInfo noneTarget = ResolveTarget(
                group,
                existingRow,
                sortedAll,
                sortedNew,
                snapshot
            );
            return BuildNonePlan(
                group,
                ["new_parts_not_in_consecutive_sequence"],
                sortedAll,
                existingRow,
                noneTarget,
                snapshot,
                unmergeableMembers: combinedUnmergeable
            );
        }

        bool existingAscending = true;
        for (int i = 1; i < group.ExistingNodes.Count; i++)
        {
            if (group.ExistingNodes[i].Number < group.ExistingNodes[i - 1].Number - Tolerance)
            {
                existingAscending = false;
                break;
            }
        }

        decimal maxExisting =
            group.ExistingNodes.Count > 0
                ? group.ExistingNodes.Max(n => n.Number)
                : decimal.MinValue;
        bool appendOnly =
            existingAscending
            && group.ExistingNodes.Count > 0
            && selectedNew.All(n => n.Number > maxExisting + Tolerance)
            && combinedSequence.Take(group.ExistingNodes.Count).SequenceEqual(group.ExistingNodes)
            && !group.MetadataNormalizationNeeded;

        ChapterMergePlanAction action = appendOnly
            ? ChapterMergePlanAction.ExtendExistingMerged
            : ChapterMergePlanAction.RebuildExistingMerged;
        List<string> reasons = [];
        if (!appendOnly && group.MetadataNormalizationNeeded)
        {
            reasons.Add("metadata_normalization");
        }

        return BuildMergePlan(
            group,
            existingRow,
            combinedSequence,
            selectedNew,
            combinedUnmergeable,
            action,
            reasons,
            snapshot,
            options,
            resultConflicts,
            validateExisting: true
        );
    }

    private static ChapterMergePlan BuildMergePlan(
        GroupBuilder group,
        ChapterMergeExistingMerged? existingRow,
        List<MemberNode> resultingNodes,
        List<MemberNode> newMembers,
        List<MemberNode> unmergeable,
        ChapterMergePlanAction action,
        List<string> extraReasons,
        ChapterMergeSnapshot snapshot,
        ChapterMergeOptions options,
        List<ChapterMergeConflict> resultConflicts,
        bool validateExisting
    )
    {
        var reasons = new List<string>(extraReasons);

        if (validateExisting && existingRow is not null)
        {
            if (existingRow.OriginalParts.Count == 0)
            {
                return BuildNonActionablePlan(
                    group,
                    ChapterMergePlanAction.NeedsRecovery,
                    ["existing_merged_no_original_parts"],
                    resultingNodes,
                    snapshot,
                    existingRow,
                    newMembers
                );
            }

            if (options.ValidateExistingPageMetadata)
            {
                string? metadataError = ValidateExistingPageMetadata(existingRow);
                if (metadataError is not null)
                {
                    AddGroupConflict(
                        group,
                        resultConflicts,
                        "malformed_existing_original_parts",
                        metadataError
                    );
                    return BuildNonActionablePlan(
                        group,
                        ChapterMergePlanAction.NeedsRecovery,
                        [$"malformed_existing_original_parts: {metadataError}"],
                        resultingNodes,
                        snapshot,
                        existingRow,
                        newMembers
                    );
                }
            }
        }

        foreach (MemberNode node in newMembers)
        {
            string? sourceProblem = ValidateNewMemberSource(node);
            if (sourceProblem is not null)
            {
                AddGroupConflict(group, resultConflicts, "source_problem", sourceProblem, node);
                return BuildNonActionablePlan(
                    group,
                    ChapterMergePlanAction.Conflict,
                    [sourceProblem],
                    resultingNodes,
                    snapshot,
                    existingRow,
                    newMembers
                );
            }
        }

        TargetInfo target = ResolveTarget(
            group,
            existingRow,
            resultingNodes,
            newMembers,
            snapshot,
            out bool targetIsMemberInput
        );
        ChapterMergeFileFacts? targetFacts = LookupFacts(
            snapshot,
            target.TargetRelativePath,
            target.TargetFullPath
        );

        if (existingRow is not null && targetFacts is not null)
        {
            if (!targetFacts.Exists)
            {
                AddGroupConflict(
                    group,
                    resultConflicts,
                    "existing_merged_target_missing",
                    $"existing merged target '{target.TargetRelativePath ?? target.TargetFullPath}' does not exist"
                );
                return BuildNonActionablePlan(
                    group,
                    ChapterMergePlanAction.Conflict,
                    ["existing_merged_target_missing"],
                    resultingNodes,
                    snapshot,
                    existingRow,
                    newMembers,
                    target,
                    targetIsMemberInput
                );
            }

            if (
                targetFacts.IsValidArchive == false
                || !string.IsNullOrWhiteSpace(targetFacts.Problem)
            )
            {
                AddGroupConflict(
                    group,
                    resultConflicts,
                    "existing_merged_target_invalid",
                    $"existing merged target '{target.TargetRelativePath ?? target.TargetFullPath}' is not a readable archive"
                );
                return BuildNonActionablePlan(
                    group,
                    ChapterMergePlanAction.NeedsRecovery,
                    ["existing_merged_target_invalid"],
                    resultingNodes,
                    snapshot,
                    existingRow,
                    newMembers,
                    target,
                    targetIsMemberInput
                );
            }

            if (options.ValidateExistingPageMetadata && existingRow.OriginalParts.Count > 0)
            {
                string? archiveMetadataError = ValidateExistingPageMetadata(
                    existingRow,
                    targetFacts.EffectivePageCount
                );
                if (archiveMetadataError is not null)
                {
                    AddGroupConflict(
                        group,
                        resultConflicts,
                        "malformed_existing_original_parts",
                        archiveMetadataError
                    );
                    return BuildNonActionablePlan(
                        group,
                        ChapterMergePlanAction.NeedsRecovery,
                        [$"malformed_existing_original_parts: {archiveMetadataError}"],
                        resultingNodes,
                        snapshot,
                        existingRow,
                        newMembers,
                        target,
                        targetIsMemberInput
                    );
                }
            }
        }

        if (
            existingRow is null
            && target.TargetChapterId is null
            && !targetIsMemberInput
            && targetFacts is not null
            && targetFacts.Exists
        )
        {
            if (targetFacts.JournalPresent)
            {
                string reason =
                    targetFacts.JournalCommitted == true
                        ? $"orphan_target_committed_journal: target '{target.TargetRelativePath ?? target.TargetFullPath}' exists without a chapter row and has a committed merge journal '{targetFacts.JournalOperationId}' awaiting recovery"
                        : $"orphan_target_uncommitted_journal: target '{target.TargetRelativePath ?? target.TargetFullPath}' exists without a chapter row and has an uncommitted merge journal '{targetFacts.JournalOperationId}'";
                AddGroupConflict(group, resultConflicts, "orphan_target_journal", reason);
                return BuildNonActionablePlan(
                    group,
                    ChapterMergePlanAction.NeedsRecovery,
                    [reason],
                    resultingNodes,
                    snapshot,
                    existingRow,
                    newMembers,
                    target,
                    targetIsMemberInput
                );
            }

            AddGroupConflict(
                group,
                resultConflicts,
                "orphan_target",
                $"target '{target.TargetRelativePath ?? target.TargetFullPath}' already exists on disk without a chapter row; refusing to overwrite"
            );
            return BuildNonActionablePlan(
                group,
                ChapterMergePlanAction.QuarantineOrphan,
                [
                    "orphan_target_exists: target already exists on disk without a chapter row; refusing to overwrite",
                ],
                resultingNodes,
                snapshot,
                existingRow,
                newMembers,
                target,
                targetIsMemberInput
            );
        }

        return BuildComputedMergePlan(
            group,
            existingRow,
            resultingNodes,
            newMembers,
            unmergeable,
            action,
            reasons,
            snapshot,
            options,
            target,
            targetIsMemberInput,
            targetFacts
        );
    }

    private static ChapterMergePlan BuildComputedMergePlan(
        GroupBuilder group,
        ChapterMergeExistingMerged? existingRow,
        List<MemberNode> resultingNodes,
        List<MemberNode> newMembers,
        List<MemberNode> unmergeable,
        ChapterMergePlanAction action,
        List<string> reasons,
        ChapterMergeSnapshot snapshot,
        ChapterMergeOptions options,
        TargetInfo target,
        bool targetIsMemberInput,
        ChapterMergeFileFacts? targetFacts
    )
    {
        var resultingParts = new List<OriginalChapterPart>();
        var predictedMembers = new List<ChapterMergePlannedMember>();
        var expectedPageNames = new List<string>();
        int pageCounter = 0;

        bool extendExisting =
            action == ChapterMergePlanAction.ExtendExistingMerged && existingRow is not null;
        List<string> existingMergedPageNames = targetFacts?.PageNames?.ToList() ?? [];
        int appendedPageNumber = 1;
        if (extendExisting)
        {
            int maxExistingNumber = 0;
            foreach (string existingName in existingMergedPageNames)
            {
                if (
                    int.TryParse(
                        Path.GetFileNameWithoutExtension(existingName),
                        out int existingNumber
                    )
                )
                {
                    maxExistingNumber = Math.Max(maxExistingNumber, existingNumber);
                }
            }

            appendedPageNumber = maxExistingNumber + 1;
        }

        foreach (MemberNode node in resultingNodes)
        {
            int pageCount;
            List<string> sourcePageNames;
            if (node.IsExistingMergedMember && node.ExistingPart is not null)
            {
                pageCount = node.ExistingPart.EndPageIndex - node.ExistingPart.StartPageIndex + 1;
                sourcePageNames = node.ExistingPart.PageNames?.ToList() ?? [];
            }
            else
            {
                sourcePageNames = node.Facts?.PageNames?.ToList() ?? [];
                pageCount = node.Facts?.PageCount ?? sourcePageNames.Count;
            }

            if (pageCount < 0)
            {
                pageCount = 0;
            }

            int startIndex = pageCounter;
            int endIndex = pageCounter + pageCount - 1;
            var memberResultingPageNames = new List<string>();

            // Extending an existing merged archive preserves its existing page entry names; rebuilds
            // and new merges use canonical numeric names in resulting order.
            bool preserveExistingRange =
                extendExisting
                && node.IsExistingMergedMember
                && node.ExistingPart is not null
                && node.ExistingPart.StartPageIndex >= 0
                && node.ExistingPart.StartPageIndex + pageCount <= existingMergedPageNames.Count;

            if (preserveExistingRange)
            {
                for (int i = 0; i < pageCount; i++)
                {
                    string preserved = existingMergedPageNames[
                        node.ExistingPart!.StartPageIndex + i
                    ];
                    memberResultingPageNames.Add(preserved);
                    expectedPageNames.Add(preserved);
                }
            }
            else
            {
                for (int i = 0; i < pageCount; i++)
                {
                    string extension;
                    if (i < sourcePageNames.Count)
                    {
                        extension = Path.GetExtension(sourcePageNames[i]);
                    }
                    else if (node.IsExistingMergedMember && node.ExistingPart is not null)
                    {
                        int oldPageIndex = node.ExistingPart.StartPageIndex + i;
                        extension =
                            oldPageIndex >= 0 && oldPageIndex < existingMergedPageNames.Count
                                ? Path.GetExtension(existingMergedPageNames[oldPageIndex])
                                : string.Empty;
                    }
                    else
                    {
                        extension = string.Empty;
                    }

                    string mergedName =
                        extendExisting && !node.IsExistingMergedMember
                            ? $"{appendedPageNumber++:D4}{extension}"
                            : $"{pageCounter + i:D4}{extension}";
                    memberResultingPageNames.Add(mergedName);
                    expectedPageNames.Add(mergedName);
                }
            }

            pageCounter += pageCount;

            // A legacy resulting part with no stored page names can be filled with the page entry
            // names the rewritten archive actually carries: preserved names for an extension or the
            // canonical names generated for a rebuild. Parts with stored source page names keep them.
            List<string> resultingPartPageNames =
                sourcePageNames.Count > 0 ? sourcePageNames : memberResultingPageNames.ToList();

            var resultingPart = new OriginalChapterPart
            {
                FileName = node.FileName,
                ChapterNumber = node.ChapterNumber,
                Metadata = BuildResultingPartMetadata(node, snapshot),
                OriginalComicInfoXml = node.OriginalComicInfoXml
                    ?? node.Facts?.OriginalComicInfoXml
                    ?? node.ExistingPart?.OriginalComicInfoXml,
                PageNames = resultingPartPageNames,
                StartPageIndex = startIndex,
                EndPageIndex = endIndex,
                OriginalRelativePath = node.RelativePath ?? node.ExistingPart?.OriginalRelativePath,
                OriginalChapterId = node.ChapterId ?? node.ExistingPart?.OriginalChapterId,
                ContentHash = node.ContentHash
                    ?? node.Facts?.ContentHash
                    ?? node.ExistingPart?.ContentHash,
                OperationId = options.OperationId ?? node.ExistingPart?.OperationId,
            };
            resultingParts.Add(resultingPart);

            predictedMembers.Add(
                ToPlannedMember(node, target.TargetChapterId == node.ChapterId) with
                {
                    StartPageIndex = startIndex,
                    EndPageIndex = endIndex,
                    PageNames = sourcePageNames,
                    ResultingPageNames = memberResultingPageNames,
                }
            );
        }

        ChapterMergePlan plan = new()
        {
            BaseChapterNumber = group.BaseChapterNumber,
            BaseNumber = group.BaseNumber,
            Action = action,
            Reasons = reasons,
            Members = predictedMembers,
            NewMembers = predictedMembers
                .Where(member =>
                    newMembers.Any(n =>
                        string.Equals(n.Identity, member.Identity, StringComparison.Ordinal)
                    )
                )
                .ToList(),
            UnmergeableMembers = unmergeable.Select(n => ToPlannedMember(n, false)).ToList(),
            TargetChapterId = target.TargetChapterId,
            TargetFileName = target.TargetFileName,
            TargetRelativePath = target.TargetRelativePath,
            TargetFullPath = target.TargetFullPath,
            TargetIsExistingMerged = target.TargetIsExistingMerged,
            ExistingMergedChapterId = target.ExistingMergedChapterId,
            ExistingMergedChapterInfoId = target.ExistingMergedChapterInfoId,
            TargetIsMemberInput = targetIsMemberInput,
            TargetPreExistsOnDisk = targetFacts?.Exists
                ?? (existingRow is not null || targetIsMemberInput),
            TargetRowSourceRelativePath = target.TargetRowSourceRelativePath,
            TargetRowSourceFullPath = target.TargetRowSourceFullPath,
            ResultingOriginalParts = resultingParts,
            ExpectedPageCount = pageCounter,
            ExpectedMergedPageNames = expectedPageNames,
        };

        return plan with
        {
            UpscalePlan = BuildUpscalePlan(plan, existingRow, resultingNodes, snapshot),
        };
    }

    private static ChapterMergeUpscalePlan BuildUpscalePlan(
        ChapterMergePlan plan,
        ChapterMergeExistingMerged? existingRow,
        IReadOnlyList<MemberNode> resultingNodes,
        ChapterMergeSnapshot snapshot
    )
    {
        bool anyUpscaled = existingRow?.IsUpscaled == true || resultingNodes.Any(n => n.IsUpscaled);
        if (!anyUpscaled)
        {
            return ChapterMergeUpscalePlan.None;
        }

        bool allUpscaled =
            (existingRow is null || existingRow.IsUpscaled)
            && resultingNodes.All(n => n.IsUpscaled);
        var profiles = resultingNodes.Select(n => n.UpscalerProfileId).Distinct().ToList();
        bool profileCompatible = profiles.Count <= 1;
        string? upscaledTargetRelative = plan.TargetRelativePath;
        string? upscaledTargetFull =
            !string.IsNullOrWhiteSpace(snapshot.UpscaledLibraryRoot)
            && !string.IsNullOrWhiteSpace(plan.TargetRelativePath)
                ? ChapterArchivePath.In(snapshot.UpscaledLibraryRoot, plan.TargetRelativePath)
                : null;

        if (allUpscaled && profileCompatible)
        {
            ChapterMergeUpscaledAction action =
                plan.Action == ChapterMergePlanAction.RebuildExistingMerged
                    ? ChapterMergeUpscaledAction.RebuildUpscaledParts
                    : ChapterMergeUpscaledAction.MergeUpscaledParts;
            return new ChapterMergeUpscalePlan
            {
                Action = action,
                TargetRelativePath = upscaledTargetRelative,
                TargetFullPath = upscaledTargetFull,
                ExpectedPageCount = plan.ExpectedPageCount,
                Members = resultingNodes
                    .Select(node => new ChapterMergeUpscaledMember
                    {
                        ChapterNumber = node.ChapterNumber,
                        SourceRelativePath = node.RelativePath,
                        SourceFullPath = ResolveFullPath(
                            snapshot,
                            node.RelativePath,
                            node.SourceFullPath,
                            snapshot.UpscaledLibraryRoot
                        ),
                        TargetRelativePath = upscaledTargetRelative,
                        TargetFullPath = upscaledTargetFull,
                        ExpectedPageCount = node.IsExistingMergedMember
                            ? node.ExistingPart is not null
                                ? node.ExistingPart.EndPageIndex
                                    - node.ExistingPart.StartPageIndex
                                    + 1
                                : null
                            : node.Facts?.EffectivePageCount,
                        IsExistingMergedMember = node.IsExistingMergedMember,
                        IsUpscaled = node.IsUpscaled,
                    })
                    .ToList(),
            };
        }

        return new ChapterMergeUpscalePlan
        {
            Action = ChapterMergeUpscaledAction.ClearUpscaledAndRequeue,
            TargetRelativePath = upscaledTargetRelative,
            TargetFullPath = upscaledTargetFull,
            ExpectedPageCount = plan.ExpectedPageCount,
            ClearUpscaled = true,
            RequeueUpscale = true,
            Members = resultingNodes
                .Select(node => new ChapterMergeUpscaledMember
                {
                    ChapterNumber = node.ChapterNumber,
                    SourceRelativePath = node.RelativePath,
                    SourceFullPath = ResolveFullPath(
                        snapshot,
                        node.RelativePath,
                        node.SourceFullPath,
                        snapshot.UpscaledLibraryRoot
                    ),
                    TargetRelativePath = upscaledTargetRelative,
                    TargetFullPath = upscaledTargetFull,
                    ExpectedPageCount = null,
                    IsExistingMergedMember = node.IsExistingMergedMember,
                    IsUpscaled = node.IsUpscaled,
                })
                .ToList(),
        };
    }

    private static ChapterMergePlan BuildNonePlan(
        GroupBuilder group,
        IReadOnlyList<string> reasons,
        IReadOnlyList<MemberNode> sortedAll,
        ChapterMergeExistingMerged? existingRow,
        TargetInfo target,
        ChapterMergeSnapshot snapshot,
        IReadOnlyList<MemberNode>? unmergeableMembers = null
    )
    {
        IReadOnlyList<MemberNode> unmergeable = unmergeableMembers ?? Array.Empty<MemberNode>();
        return new ChapterMergePlan
        {
            BaseChapterNumber = group.BaseChapterNumber,
            BaseNumber = group.BaseNumber,
            Action = ChapterMergePlanAction.None,
            Reasons = reasons,
            Members = sortedAll.Select(n => ToPlannedMember(n, false)).ToList(),
            NewMembers = [],
            UnmergeableMembers = unmergeable.Select(n => ToPlannedMember(n, false)).ToList(),
            TargetChapterId = target.TargetChapterId,
            TargetFileName = target.TargetFileName,
            TargetRelativePath = target.TargetRelativePath,
            TargetFullPath = target.TargetFullPath,
            TargetIsExistingMerged = target.TargetIsExistingMerged,
            ExistingMergedChapterId = target.ExistingMergedChapterId,
            ExistingMergedChapterInfoId = target.ExistingMergedChapterInfoId,
            TargetRowSourceRelativePath = target.TargetRowSourceRelativePath,
            TargetRowSourceFullPath = target.TargetRowSourceFullPath,
            ResultingOriginalParts = existingRow?.OriginalParts.ToList() ?? [],
            TargetIsMemberInput = ComputeTargetIsMemberInput(target, sortedAll),
        };
    }

    private static ChapterMergePlan BuildNonActionablePlan(
        GroupBuilder group,
        ChapterMergePlanAction action,
        IReadOnlyList<string> reasons,
        IReadOnlyList<MemberNode> nodes,
        ChapterMergeSnapshot snapshot,
        ChapterMergeExistingMerged? existing,
        IReadOnlyList<MemberNode> newMembers,
        TargetInfo? targetOverride = null,
        bool? targetIsMemberInputOverride = null
    )
    {
        TargetInfo target = targetOverride
            ?? ResolveTarget(group, existing, nodes, newMembers, snapshot);
        bool targetIsMemberInput = targetIsMemberInputOverride
            ?? ComputeTargetIsMemberInput(target, nodes);
        ChapterMergeFileFacts? targetFacts = LookupFacts(
            snapshot,
            target.TargetRelativePath,
            target.TargetFullPath
        );
        return new ChapterMergePlan
        {
            BaseChapterNumber = group.BaseChapterNumber,
            BaseNumber = group.BaseNumber,
            Action = action,
            Reasons = reasons,
            Members = nodes.Select(n => ToPlannedMember(n, false)).ToList(),
            NewMembers = newMembers.Select(n => ToPlannedMember(n, false)).ToList(),
            TargetChapterId = target.TargetChapterId,
            TargetFileName = target.TargetFileName,
            TargetRelativePath = target.TargetRelativePath,
            TargetFullPath = target.TargetFullPath,
            TargetIsExistingMerged = target.TargetIsExistingMerged,
            ExistingMergedChapterId = target.ExistingMergedChapterId,
            ExistingMergedChapterInfoId = target.ExistingMergedChapterInfoId,
            TargetIsMemberInput = targetIsMemberInput,
            TargetPreExistsOnDisk = targetFacts?.Exists
                ?? (existing is not null || targetIsMemberInput),
            TargetRowSourceRelativePath = target.TargetRowSourceRelativePath,
            TargetRowSourceFullPath = target.TargetRowSourceFullPath,
        };
    }

    private static TargetInfo ResolveTarget(
        GroupBuilder group,
        ChapterMergeExistingMerged? existingRow,
        IReadOnlyList<MemberNode> memberNodes,
        IReadOnlyList<MemberNode> newMembers,
        ChapterMergeSnapshot snapshot
    ) => ResolveTarget(group, existingRow, memberNodes, newMembers, snapshot, out _);

    private static TargetInfo ResolveTarget(
        GroupBuilder group,
        ChapterMergeExistingMerged? existingRow,
        IReadOnlyList<MemberNode> memberNodes,
        IReadOnlyList<MemberNode> newMembers,
        ChapterMergeSnapshot snapshot,
        out bool targetIsMemberInput
    )
    {
        if (existingRow is not null)
        {
            TargetInfo info = new()
            {
                TargetChapterId = existingRow.ChapterId,
                TargetFileName = existingRow.FileName,
                TargetRelativePath = existingRow.RelativePath,
                TargetFullPath = ResolveFullPath(snapshot, existingRow.RelativePath),
                TargetIsExistingMerged = true,
                ExistingMergedChapterId = existingRow.ChapterId,
                ExistingMergedChapterInfoId = existingRow.MergedChapterInfoId,
            };
            targetIsMemberInput = ComputeTargetIsMemberInput(info, memberNodes);
            return info;
        }

        List<MemberNode> rowNodes = memberNodes
            .Where(n => !n.IsExistingMergedMember && n.ChapterId is not null)
            .ToList();
        MemberNode? baseNode = rowNodes.FirstOrDefault(n =>
            ChapterNumberHelper.IsChapterBase(n.Number, group.BaseNumber)
        );
        if (baseNode is not null && !string.IsNullOrWhiteSpace(baseNode.RelativePath))
        {
            // Base chapter arrival in place: the base row's stored path is the destination and is
            // also a member input, so the publisher must back the file up before replacing it.
            TargetInfo baseInfo = new()
            {
                TargetChapterId = baseNode.ChapterId,
                TargetFileName = baseNode.FileName,
                TargetRelativePath = baseNode.RelativePath,
                TargetFullPath = baseNode.SourceFullPath
                    ?? ResolveFullPath(snapshot, baseNode.RelativePath),
            };
            targetIsMemberInput = ComputeTargetIsMemberInput(baseInfo, memberNodes);
            return baseInfo;
        }

        MemberNode? targetNode = baseNode
            ?? (
                rowNodes.Count > 0
                    ? rowNodes
                        .OrderBy(n => n.Number)
                        .ThenBy(n => n.FileName, StringComparer.OrdinalIgnoreCase)
                        .First()
                    : null
            );
        MemberNode? firstForName = targetNode
            ?? memberNodes
                .OrderBy(n => n.Number)
                .ThenBy(n => n.FileName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        if (firstForName is null)
        {
            targetIsMemberInput = false;
            return new TargetInfo();
        }

        string generatedFileName = ChapterNumberHelper.GenerateMergedFileName(
            firstForName.FileName,
            group.BaseChapterNumber
        );
        string escapedFileName = PathEscaper.EscapeFileName(generatedFileName);
        string relativePath;
        if (targetNode is not null)
        {
            // Reuse the lowest member row for the database row, but publish to the generated merged
            // file name inside that row's stored relative directory (never to its part file name).
            string normalizedStored = NormalizeRelativePath(targetNode.RelativePath);
            string storedDirectory = Path.GetDirectoryName(normalizedStored) ?? string.Empty;
            relativePath = string.IsNullOrEmpty(storedDirectory)
                ? escapedFileName
                : Path.Combine(storedDirectory, escapedFileName);
        }
        else
        {
            relativePath = ChapterArchivePath.Relative(snapshot.PrimaryTitle, generatedFileName);
        }

        TargetInfo newTargetInfo = new()
        {
            TargetChapterId = targetNode?.ChapterId,
            TargetFileName = escapedFileName,
            TargetRelativePath = relativePath,
            TargetFullPath = string.IsNullOrWhiteSpace(snapshot.LibraryRoot)
                ? null
                : ChapterArchivePath.In(snapshot.LibraryRoot, relativePath),
        };
        if (targetNode is not null)
        {
            bool sameAsTarget =
                RelativePathsEqual(newTargetInfo.TargetRelativePath, targetNode.RelativePath)
                || FullPathsEqual(newTargetInfo.TargetFullPath, targetNode.SourceFullPath);
            if (!sameAsTarget)
            {
                newTargetInfo = newTargetInfo with
                {
                    TargetRowSourceRelativePath = targetNode.RelativePath,
                    TargetRowSourceFullPath = targetNode.SourceFullPath
                        ?? ResolveFullPath(snapshot, targetNode.RelativePath),
                };
            }
        }

        targetIsMemberInput = ComputeTargetIsMemberInput(newTargetInfo, memberNodes);
        return newTargetInfo;
    }

    private static bool ComputeTargetIsMemberInput(
        TargetInfo target,
        IReadOnlyList<MemberNode> memberNodes
    )
    {
        foreach (MemberNode node in memberNodes)
        {
            bool targetHasFullPath = !string.IsNullOrWhiteSpace(target.TargetFullPath);
            bool nodeHasFullPath = !string.IsNullOrWhiteSpace(node.SourceFullPath);
            if (targetHasFullPath && nodeHasFullPath)
            {
                // Both physical paths are known: only the same physical file counts as a member
                // input. Equal relative paths under different roots (for example an ingest root
                // and the library root) are different files and must never authorize overwriting
                // a pre-existing library target.
                if (FullPathsEqual(target.TargetFullPath, node.SourceFullPath))
                {
                    return true;
                }

                continue;
            }

            // Without both physical paths, a relative path comparison is only meaningful for
            // library-owned rows under the same library root. Ingest candidates use paths relative
            // to their ingest root, so their relative path cannot identify a library target.
            if (node.IsIngestCandidate)
            {
                continue;
            }

            if (targetHasFullPath || nodeHasFullPath)
            {
                continue;
            }

            if (RelativePathsEqual(target.TargetRelativePath, node.RelativePath))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ValidateExistingPageMetadata(ChapterMergeExistingMerged row) =>
        ValidateExistingPageMetadata(row, null);

    private static string? ValidateExistingPageMetadata(
        ChapterMergeExistingMerged row,
        int? archivePageCount
    )
    {
        int expectedStart = 0;
        foreach (OriginalChapterPart part in row.OriginalParts)
        {
            if (part.StartPageIndex < 0 || part.EndPageIndex < part.StartPageIndex)
            {
                return $"part '{part.FileName}' has an invalid page range {part.StartPageIndex}..{part.EndPageIndex}";
            }

            int count = part.EndPageIndex - part.StartPageIndex + 1;
            // Legacy pre-release incremental-add rows persisted no page names. Treat null/empty
            // as compatible so those merged rows can still be extended or rebuilt; a populated
            // list must still match the recorded page range exactly.
            int pageNameCount = part.PageNames?.Count ?? 0;
            if (pageNameCount != 0 && pageNameCount != count)
            {
                return $"part '{part.FileName}' has {pageNameCount} page names for a page range of {count} pages";
            }

            if (archivePageCount is int pageCount && part.EndPageIndex >= pageCount)
            {
                return $"part '{part.FileName}' has page range {part.StartPageIndex}..{part.EndPageIndex} outside the merged archive's {pageCount} pages";
            }

            if (part.StartPageIndex != expectedStart)
            {
                return $"part '{part.FileName}' starts at page {part.StartPageIndex}, expected {expectedStart}";
            }

            expectedStart = part.EndPageIndex + 1;
        }

        if (archivePageCount is int actualPageCount && expectedStart != actualPageCount)
        {
            return $"recorded part ranges cover {expectedStart} pages but the merged archive contains {actualPageCount} image pages";
        }

        return null;
    }

    private static ExtractedMetadata BuildResultingPartMetadata(
        MemberNode node,
        ChapterMergeSnapshot snapshot
    )
    {
        ExtractedMetadata? source = node.Metadata
            ?? node.Facts?.Metadata
            ?? node.ExistingPart?.Metadata;
        string series = !string.IsNullOrWhiteSpace(snapshot.PrimaryTitle)
            ? snapshot.PrimaryTitle
            : source?.Series ?? string.Empty;
        string title = !string.IsNullOrWhiteSpace(source?.ChapterTitle)
            ? source!.ChapterTitle!
            : Path.GetFileNameWithoutExtension(node.FileName);
        string number = !string.IsNullOrWhiteSpace(source?.Number)
            ? source!.Number!
            : node.ChapterNumber;
        return new ExtractedMetadata(series, title, number).CheckAndCorrect();
    }

    private static string? ValidateNewMemberSource(MemberNode node)
    {
        ChapterMergeFileFacts? facts = node.Facts;
        if (facts is null)
        {
            return null;
        }

        if (!facts.Exists)
        {
            return $"source_missing: source archive for '{node.FileName}' was not found";
        }

        if (facts.IsValidArchive == false || !string.IsNullOrWhiteSpace(facts.Problem))
        {
            return $"source_invalid: source archive for '{node.FileName}' is not a valid archive{(!string.IsNullOrWhiteSpace(facts.Problem) ? $": {facts.Problem}" : string.Empty)}";
        }

        if (
            facts.PageNames is not null
            && facts.PageCount is int pageCount
            && facts.PageNames.Count != pageCount
        )
        {
            return $"source_page_count_mismatch: source archive for '{node.FileName}' reports {facts.PageCount} pages but {facts.PageNames.Count} page names";
        }

        if (
            (facts.PageNames is not null || facts.PageCount is not null)
            && facts.EffectivePageCount <= 0
        )
        {
            return $"source_empty: source archive for '{node.FileName}' has no pages";
        }

        return null;
    }

    private static List<string> FindDuplicateNumberReasons(IReadOnlyList<MemberNode> sorted)
    {
        var reasons = new List<string>();
        for (int i = 1; i < sorted.Count; i++)
        {
            if (Math.Abs(sorted[i].Number - sorted[i - 1].Number) < Tolerance)
            {
                reasons.Add(
                    $"chapter number '{sorted[i].ChapterNumber}' is present on multiple distinct members ('{sorted[i - 1].FileName}' and '{sorted[i].FileName}')"
                );
            }
        }

        return reasons;
    }

    private static void AddNewSource(
        GroupBuilder group,
        MemberNode node,
        List<ChapterMergeConflict> resultConflicts
    )
    {
        if (
            group.NewNodes.Any(existing =>
                string.Equals(existing.Identity, node.Identity, StringComparison.Ordinal)
            )
        )
        {
            return;
        }

        MemberNode? samePath = group.NewNodes.FirstOrDefault(existing =>
            RelativePathsEqual(existing.RelativePath, node.RelativePath)
            && !string.Equals(existing.Identity, node.Identity, StringComparison.Ordinal)
        );
        if (samePath is not null)
        {
            AddGroupConflict(
                group,
                resultConflicts,
                "identity_mismatch",
                $"sources '{samePath.FileName}' ({samePath.ChapterNumber}) and '{node.FileName}' ({node.ChapterNumber}) share the stored relative path '{node.RelativePath}' but describe different chapters",
                node
            );
            return;
        }

        MemberNode? sameId = group.NewNodes.FirstOrDefault(existing =>
            existing.ChapterId is not null
            && node.ChapterId is not null
            && existing.ChapterId == node.ChapterId
            && !string.Equals(existing.Identity, node.Identity, StringComparison.Ordinal)
        );
        if (sameId is not null)
        {
            AddGroupConflict(
                group,
                resultConflicts,
                "identity_mismatch",
                $"chapter row {node.ChapterId} appears with conflicting identities '{sameId.FileName}' ({sameId.ChapterNumber}) and '{node.FileName}' ({node.ChapterNumber})",
                node
            );
            return;
        }

        if (FindMatchingExisting(group, node, resultConflicts) is not null)
        {
            return;
        }

        group.NewNodes.Add(node);
    }

    private static MemberNode? FindMatchingExisting(
        GroupBuilder group,
        MemberNode node,
        List<ChapterMergeConflict> resultConflicts
    )
    {
        foreach (MemberNode existing in group.ExistingNodes)
        {
            bool numberMatches = Math.Abs(existing.Number - node.Number) < Tolerance;
            bool fileNameMatches = string.Equals(
                existing.FileName,
                node.FileName,
                StringComparison.OrdinalIgnoreCase
            );
            bool relativeBoth =
                !string.IsNullOrWhiteSpace(existing.RelativePath)
                && !string.IsNullOrWhiteSpace(node.RelativePath);
            bool relativeMatches =
                relativeBoth && RelativePathsEqual(existing.RelativePath, node.RelativePath);

            bool identityMatches;
            if (relativeBoth)
            {
                identityMatches = relativeMatches && fileNameMatches && numberMatches;
            }
            else
            {
                identityMatches = fileNameMatches && numberMatches;
            }

            bool sameRowId =
                existing.ChapterId is not null
                && node.ChapterId is not null
                && existing.ChapterId == node.ChapterId;

            if (identityMatches)
            {
                NormalizeMatchedExisting(existing, node, group);
                return existing;
            }

            if (sameRowId)
            {
                AddGroupConflict(
                    group,
                    resultConflicts,
                    "identity_mismatch",
                    $"chapter row {node.ChapterId} previously represented '{existing.FileName}' ({existing.ChapterNumber}) but now appears as '{node.FileName}' ({node.ChapterNumber})",
                    node
                );
                return existing;
            }

            if (relativeBoth && relativeMatches && (!fileNameMatches || !numberMatches))
            {
                AddGroupConflict(
                    group,
                    resultConflicts,
                    "identity_mismatch",
                    $"path '{node.RelativePath}' was recorded for '{existing.FileName}' ({existing.ChapterNumber}) but now describes '{node.FileName}' ({node.ChapterNumber})",
                    node
                );
                return existing;
            }

            if (
                !relativeBoth
                && string.IsNullOrWhiteSpace(existing.RelativePath)
                && fileNameMatches
                && !numberMatches
            )
            {
                AddGroupConflict(
                    group,
                    resultConflicts,
                    "identity_mismatch",
                    $"file '{node.FileName}' was recorded as chapter '{existing.ChapterNumber}' but now reports '{node.ChapterNumber}'",
                    node
                );
                return existing;
            }
        }

        return null;
    }

    private static void NormalizeMatchedExisting(
        MemberNode existing,
        MemberNode candidate,
        GroupBuilder group
    )
    {
        bool changed = false;
        if (
            string.IsNullOrWhiteSpace(existing.RelativePath)
            && !string.IsNullOrWhiteSpace(candidate.RelativePath)
        )
        {
            existing.RelativePath = candidate.RelativePath;
            existing.SourceFullPath = candidate.SourceFullPath;
            changed = true;
        }

        if (existing.ChapterId is null && candidate.ChapterId is not null)
        {
            existing.ChapterId = candidate.ChapterId;
            changed = true;
        }

        if (
            string.IsNullOrWhiteSpace(existing.ContentHash)
            && !string.IsNullOrWhiteSpace(candidate.Facts?.ContentHash)
        )
        {
            existing.ContentHash = candidate.Facts!.ContentHash;
            changed = true;
        }

        if (
            string.IsNullOrWhiteSpace(existing.OriginalComicInfoXml)
            && !string.IsNullOrWhiteSpace(
                candidate.OriginalComicInfoXml ?? candidate.Facts?.OriginalComicInfoXml
            )
        )
        {
            existing.OriginalComicInfoXml = candidate.OriginalComicInfoXml
                ?? candidate.Facts?.OriginalComicInfoXml;
            changed = true;
        }

        if (existing.Metadata is null && candidate.Metadata is not null)
        {
            existing.Metadata = candidate.Metadata;
            changed = true;
        }

        if (changed)
        {
            existing.Identity = MakeIdentity(
                existing.RelativePath,
                existing.FileName,
                existing.ChapterNumber
            );
            group.MetadataNormalizationNeeded = true;
        }
    }

    private static List<MemberNode> SortNodes(IEnumerable<MemberNode> nodes) =>
        nodes
            .OrderBy(n => n.Number)
            .ThenBy(n => n.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.Identity, StringComparer.Ordinal)
            .ToList();

    private static ChapterMergePlannedMember ToPlannedMember(
        MemberNode node,
        bool isTargetSource
    ) =>
        new()
        {
            Identity = node.Identity,
            ChapterId = node.ChapterId,
            FileName = node.FileName,
            RelativePath = node.RelativePath,
            SourceFullPath = node.SourceFullPath,
            ChapterNumber = node.ChapterNumber,
            ParsedChapterNumber = node.Number,
            IsExistingMergedMember = node.IsExistingMergedMember,
            IsIngestCandidate = node.IsIngestCandidate,
            IsTargetSource = isTargetSource,
            IsUpscaled = node.IsUpscaled,
            UpscalerProfileId = node.UpscalerProfileId,
            Metadata = node.Metadata ?? node.ExistingPart?.Metadata,
            OriginalComicInfoXml = node.OriginalComicInfoXml
                ?? node.ExistingPart?.OriginalComicInfoXml,
            ContentHash = node.ContentHash
                ?? node.Facts?.ContentHash
                ?? node.ExistingPart?.ContentHash,
            PageNames = node.ExistingPart?.PageNames?.ToList()
                ?? node.Facts?.PageNames?.ToList()
                ?? [],
            Facts = node.Facts,
            ExistingOriginalPart = node.ExistingPart,
        };

    private static GroupBuilder GetGroup(
        Dictionary<decimal, GroupBuilder> groups,
        decimal baseNumber
    )
    {
        if (groups.TryGetValue(baseNumber, out GroupBuilder? existing))
        {
            return existing;
        }

        var created = new GroupBuilder
        {
            BaseNumber = baseNumber,
            BaseChapterNumber = ChapterNumberHelper.FormatChapterNumber(baseNumber),
        };
        groups[baseNumber] = created;
        return created;
    }

    private static bool TryResolveChapterNumber(
        string? explicitNumber,
        string fileName,
        out string chapterNumber,
        out decimal number
    )
    {
        chapterNumber = explicitNumber ?? string.Empty;
        if (string.IsNullOrWhiteSpace(chapterNumber))
        {
            chapterNumber = ChapterNumberHelper.ExtractChapterNumber(fileName) ?? string.Empty;
        }

        return ChapterNumberHelper.TryParseChapterNumber(chapterNumber, out number);
    }

    private static string MakeIdentity(string? relativePath, string fileName, string chapterNumber)
    {
        string canonicalNumber = ChapterNumberHelper.TryParseChapterNumber(
            chapterNumber,
            out decimal parsed
        )
            ? ChapterNumberHelper.FormatChapterNumber(parsed)
            : chapterNumber.Trim();
        string relative = NormalizeRelativePath(relativePath);
        return string.IsNullOrEmpty(relative)
            ? $"{fileName}|{canonicalNumber}"
            : $"{relative}|{fileName}|{canonicalNumber}";
    }

    private static string NormalizeRelativePath(string? relativePath) =>
        string.IsNullOrWhiteSpace(relativePath)
            ? string.Empty
            : relativePath.Replace('\\', '/').TrimStart('/');

    private static bool RelativePathsEqual(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && string.Equals(
            NormalizeRelativePath(left),
            NormalizeRelativePath(right),
            StringComparison.OrdinalIgnoreCase
        );

    private static bool FullPathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            );
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string? ResolveFullPath(
        ChapterMergeSnapshot snapshot,
        string? relativePath,
        string? explicitFullPath = null,
        string? rootOverride = null
    )
    {
        if (!string.IsNullOrWhiteSpace(explicitFullPath))
        {
            return explicitFullPath;
        }

        string? root = rootOverride ?? snapshot.LibraryRoot;
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        return ChapterArchivePath.In(root, relativePath);
    }

    private static ChapterMergeFileFacts? LookupFacts(
        ChapterMergeSnapshot snapshot,
        string? relativePath,
        string? fullPath
    )
    {
        IReadOnlyDictionary<string, ChapterMergeFileFacts>? facts = snapshot.FileFacts;
        if (facts is null)
        {
            return null;
        }

        if (
            !string.IsNullOrWhiteSpace(fullPath)
            && facts.TryGetValue(fullPath, out ChapterMergeFileFacts? byFull)
        )
        {
            return byFull;
        }

        if (
            !string.IsNullOrWhiteSpace(relativePath)
            && facts.TryGetValue(relativePath, out ChapterMergeFileFacts? byRelative)
        )
        {
            if (
                string.IsNullOrWhiteSpace(fullPath)
                || string.IsNullOrWhiteSpace(byRelative.FullPath)
                || FullPathsEqual(byRelative.FullPath, fullPath)
            )
            {
                return byRelative;
            }
        }

        foreach (ChapterMergeFileFacts candidate in facts.Values)
        {
            if (
                !string.IsNullOrWhiteSpace(relativePath)
                && RelativePathsEqual(candidate.RelativePath, relativePath)
                && (
                    string.IsNullOrWhiteSpace(fullPath)
                    || string.IsNullOrWhiteSpace(candidate.FullPath)
                    || FullPathsEqual(candidate.FullPath, fullPath)
                )
            )
            {
                return candidate;
            }

            if (
                !string.IsNullOrWhiteSpace(fullPath) && FullPathsEqual(candidate.FullPath, fullPath)
            )
            {
                return candidate;
            }
        }

        return null;
    }

    private static List<string?> CollectKnownChapterNumbers(ChapterMergeSnapshot snapshot)
    {
        var known = new List<string?>();
        known.AddRange(snapshot.KnownChapterNumbers);
        foreach (ChapterMergeChapter chapter in snapshot.Chapters.Concat(snapshot.IngestCandidates))
        {
            string number = !string.IsNullOrWhiteSpace(chapter.ChapterNumber)
                ? chapter.ChapterNumber
                : ChapterNumberHelper.ExtractChapterNumber(chapter.FileName) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(number))
            {
                known.Add(number);
            }
        }

        foreach (ChapterMergeExistingMerged row in snapshot.ExistingMerged)
        {
            known.Add(row.MergedChapterNumber);
            foreach (OriginalChapterPart part in row.OriginalParts)
            {
                if (!string.IsNullOrWhiteSpace(part.ChapterNumber))
                {
                    known.Add(part.ChapterNumber);
                }
            }
        }

        return known;
    }

    private static void AddGroupConflict(
        GroupBuilder group,
        List<ChapterMergeConflict> resultConflicts,
        string kind,
        string reason,
        MemberNode? node = null
    )
    {
        var conflict = new ChapterMergeConflict
        {
            Kind = kind,
            Reason = reason,
            BaseChapterNumber = group.BaseChapterNumber,
            ChapterId = node?.ChapterId,
            FileName = node?.FileName,
            RelativePath = node?.RelativePath,
            ChapterNumber = node?.ChapterNumber,
        };
        group.Conflicts.Add(conflict);
        resultConflicts.Add(conflict);
    }
}
