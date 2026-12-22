using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

public enum ChapterMergeRecoveryActionKind
{
    RestoreBackupToTarget,
    RestoreUpscaledBackupToTarget,
    DeletePublishedTarget,
    DeleteUpscaledPublishedTarget,
    DeleteBackup,
    DeleteUpscaledBackup,
    DeleteStagingTemp,
    DeleteUpscaledStagingTemp,
    DeleteConsumedFile,
    DeleteUpscaledConsumedFile,
    DeleteRestoredPart,
    DeleteRestoredUpscaledPart,
    DeleteRestoredStagingTemp,
    DeleteMergedArchive,
    DeleteUpscaledMergedArchive,
}

public sealed record ChapterMergeRecoveryAction(
    ChapterMergeRecoveryActionKind Kind,
    string SourcePath,
    string? DestinationPath = null
);

public enum ChapterMergeRecoveryOutcome
{
    RolledBack,
    RolledForward,
    NeedsAttention,
    LeftUntouched,
}

public sealed record ChapterMergeRecoveryDecision(
    ChapterMergeRecoveryOutcome Outcome,
    bool DbCommitted,
    IReadOnlyList<ChapterMergeRecoveryAction> Actions,
    string? Reason,
    bool RemoveJournal,
    bool RequiresPostCommitHandler = false
);

/// <summary>
///     Request passed to an optional post-commit handler when a committed journal still requires
///     follow-up work (task scheduling, upscaler metadata writes). The handler must be idempotent
///     and throw when the action could not be completed; recovery then leaves the journal in place
///     for a retry.
/// </summary>
public sealed record ChapterMergeRecoveryPostCommitRequest(
    ChapterMergeJournalRecord Record,
    string JournalPath,
    IChapterMergeRecoveryMutationGuard? MutationGuard = null
);

public sealed record ChapterMergeObservedFile(bool Exists, string? Hash, bool IsSymlink = false);

public delegate ChapterMergeObservedFile ChapterMergeFileObserver(string path);

public sealed record ChapterMergeRecoveryResult(
    ChapterMergeRecoveryOutcome Outcome,
    bool DbCommitted,
    IReadOnlyList<ChapterMergeRecoveryAction> Actions,
    string? Reason,
    ChapterMergeJournalReadResult JournalRead
);

/// <summary>
///     Recovery engine for <see cref="ChapterMergeJournal" /> records. Decisions are computed from the
///     durable record's fingerprints, observed file contents and the database-commit witness, never
///     from the phase alone, so a crash between a write and its phase update is still recoverable.
/// </summary>
public static class ChapterMergeJournalRecovery
{
    public static ChapterMergeObservedFile ObserveFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ChapterMergeObservedFile(false, null);
        }

        try
        {
            FileInfo info = new(path);
            if (info.LinkTarget is not null)
            {
                return new ChapterMergeObservedFile(true, null, IsSymlink: true);
            }

            if (!info.Exists)
            {
                return new ChapterMergeObservedFile(false, null);
            }

            using FileStream stream = new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.SequentialScan
            );
            return new ChapterMergeObservedFile(true, ContentHash.ComputeSha256Hex(stream));
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or NotSupportedException
                        or System.Security.SecurityException
            )
        {
            return new ChapterMergeObservedFile(true, null);
        }
    }

    public static Task<ChapterMergeRecoveryDecision> PlanRecoveryAsync(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe,
        Func<
            ChapterMergeJournalRecord,
            CancellationToken,
            Task<ChapterMergeDbCommitState>
        > isDbCommitted,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(isDbCommitted);
        return PlanRecoveryCoreAsync(record, observe, isDbCommitted, cancellationToken);
    }

    public static Task<ChapterMergeRecoveryDecision> PlanRecoveryAsync(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe,
        Func<CancellationToken, Task<ChapterMergeDbCommitState>> isDbCommitted,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(isDbCommitted);
        return PlanRecoveryCoreAsync(
            record,
            observe,
            (_, ct) => isDbCommitted(ct),
            cancellationToken
        );
    }

    private static async Task<ChapterMergeRecoveryDecision> PlanRecoveryCoreAsync(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe,
        Func<
            ChapterMergeJournalRecord,
            CancellationToken,
            Task<ChapterMergeDbCommitState>
        > isDbCommitted,
        CancellationToken cancellationToken
    )
    {
        ChapterMergeDbCommitState commitState = await isDbCommitted(record, cancellationToken);
        if (commitState == ChapterMergeDbCommitState.Unknown)
        {
            // An unknown commit witness must never trigger a destructive rollback: the database
            // may already hold the committed result while a transient error or unavailable fresh
            // context prevented proving it. Leave the journal and all files untouched for retry.
            return new ChapterMergeRecoveryDecision(
                ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: false,
                Actions: [],
                Reason: "the database commit witness is unavailable; leaving the journal and all files untouched for retry",
                RemoveJournal: false
            );
        }

        bool dbCommitted = commitState == ChapterMergeDbCommitState.Committed;
        if (record.Kind == ChapterMergeJournalKind.Revert)
        {
            return dbCommitted
                ? PlanRevertForward(record, observe)
                : PlanRevertRollback(record, observe);
        }

        return dbCommitted ? PlanForward(record, observe) : PlanRollback(record, observe);
    }

    private static ChapterMergeRecoveryDecision PlanRollback(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe
    )
    {
        var actions = new List<ChapterMergeRecoveryAction>();
        string? attentionReason = null;
        void FlagAttention(string reason) => attentionReason ??= reason;

        PlanRollbackTarget(
            record.TargetPreExisted,
            record.TargetFullPath,
            record.BackupPath,
            record.StagingTempPath,
            record.TargetPreHash,
            record.TargetPostHash,
            "target",
            isUpscaled: false,
            observe,
            actions,
            FlagAttention
        );

        if (attentionReason is null && record.Upscaled is not null)
        {
            PlanRollbackTarget(
                record.Upscaled.TargetPreExisted,
                record.Upscaled.TargetFullPath ?? string.Empty,
                record.Upscaled.BackupPath,
                record.Upscaled.StagingTempPath,
                record.Upscaled.TargetPreHash,
                record.Upscaled.TargetPostHash,
                "upscaled target",
                isUpscaled: true,
                observe,
                actions,
                FlagAttention
            );
        }

        if (attentionReason is not null)
        {
            // A partial rollback is more dangerous than leaving the state for an operator: do not
            // apply any of the accumulated actions and keep the journal as the durable record.
            return new ChapterMergeRecoveryDecision(
                ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: false,
                Actions: [],
                Reason: attentionReason,
                RemoveJournal: false
            );
        }

        // Consumed part files are deliberately preserved before the database commit: the old DB rows
        // still reference them unless the transaction committed.
        return new ChapterMergeRecoveryDecision(
            ChapterMergeRecoveryOutcome.RolledBack,
            DbCommitted: false,
            Actions: actions,
            Reason: null,
            RemoveJournal: true
        );
    }

    private static void PlanRollbackTarget(
        bool targetPreExisted,
        string? targetPath,
        string? backupPath,
        string? stagingPath,
        string? preHash,
        string? postHash,
        string label,
        bool isUpscaled,
        ChapterMergeFileObserver observe,
        List<ChapterMergeRecoveryAction> actions,
        Action<string> flagAttention
    )
    {
        ChapterMergeObservedFile target = string.IsNullOrWhiteSpace(targetPath)
            ? new ChapterMergeObservedFile(false, null)
            : observe(targetPath);
        ChapterMergeObservedFile backup = string.IsNullOrWhiteSpace(backupPath)
            ? new ChapterMergeObservedFile(false, null)
            : observe(backupPath);

        if (target.Exists && target.IsSymlink)
        {
            flagAttention($"{label} path is a symbolic link");
            return;
        }

        if (backup.Exists && backup.IsSymlink)
        {
            flagAttention($"{label} backup is a symbolic link");
            return;
        }

        bool targetMatchesPost = target.Exists && ContentHash.Matches(postHash, target.Hash);
        bool targetMatchesPre = target.Exists && ContentHash.Matches(preHash, target.Hash);

        if (targetPreExisted)
        {
            if (string.IsNullOrWhiteSpace(preHash))
            {
                flagAttention($"{label} pre-hash is missing for a pre-existing target");
                return;
            }

            if (backup.Exists)
            {
                if (!ContentHash.Matches(preHash, backup.Hash))
                {
                    flagAttention($"{label} backup does not match the recorded pre-hash");
                    return;
                }

                if (!target.Exists)
                {
                    actions.Add(RestoreAction(backupPath!, targetPath!, isUpscaled));
                }
                else if (targetMatchesPre)
                {
                    actions.Add(DeleteBackupAction(backupPath!, isUpscaled));
                }
                else if (targetMatchesPost)
                {
                    actions.Add(DeleteTargetAction(targetPath!, isUpscaled));
                    actions.Add(RestoreAction(backupPath!, targetPath!, isUpscaled));
                }
                else
                {
                    flagAttention(
                        $"{label} exists but matches neither the recorded pre-hash nor published post-hash"
                    );
                    return;
                }
            }
            else if (target.Exists && targetMatchesPre)
            {
                // The previous archive never moved; nothing to restore.
            }
            else if (target.Exists && targetMatchesPost)
            {
                flagAttention(
                    $"{label} published file exists but its backup is missing; cannot restore the previous archive"
                );
                return;
            }
            else if (!target.Exists)
            {
                flagAttention($"{label} and backup are both missing for a pre-existing target");
                return;
            }
            else
            {
                flagAttention($"{label} is unexpected and its backup is missing");
                return;
            }
        }
        else
        {
            if (backup.Exists)
            {
                flagAttention($"{label} has an unexpected backup although it did not pre-exist");
                return;
            }

            if (target.Exists)
            {
                if (!targetMatchesPost)
                {
                    flagAttention(
                        $"{label} exists but does not match the recorded published post-hash"
                    );
                    return;
                }

                actions.Add(DeleteTargetAction(targetPath!, isUpscaled));
            }
        }

        if (!string.IsNullOrWhiteSpace(stagingPath))
        {
            ChapterMergeObservedFile staging = observe(stagingPath);
            if (staging.Exists)
            {
                if (staging.IsSymlink)
                {
                    flagAttention($"{label} staging temp is a symbolic link");
                    return;
                }

                actions.Add(
                    new ChapterMergeRecoveryAction(
                        isUpscaled
                            ? ChapterMergeRecoveryActionKind.DeleteUpscaledStagingTemp
                            : ChapterMergeRecoveryActionKind.DeleteStagingTemp,
                        stagingPath
                    )
                );
            }
        }
    }

    private static ChapterMergeRecoveryDecision PlanRevertRollback(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe
    )
    {
        var actions = new List<ChapterMergeRecoveryAction>();
        var conflicts = new List<string>();
        ChapterMergeJournalRevertFiles? revert = record.Revert;

        // A base-in-place revert restored an original part onto the merged archive's own path by
        // moving the merged archive aside to a durable backup. Roll the replacement back before the
        // ordinary restored-part cleanup: delete the published restored part and move its backup
        // back to the merged archive path. Crash windows before the backup move or before publish
        // resolve through the recorded pre/post hashes without touching the live archive.
        if (!string.IsNullOrWhiteSpace(revert?.RestoredInPlacePartHash))
        {
            PlanRollbackTarget(
                record.TargetPreExisted,
                record.TargetFullPath,
                record.BackupPath,
                stagingPath: null,
                record.TargetPreHash,
                revert!.RestoredInPlacePartHash,
                "merged archive replaced in place",
                isUpscaled: false,
                observe,
                actions,
                conflicts.Add
            );
        }

        if (!string.IsNullOrWhiteSpace(revert?.UpscaledRestoredInPlacePartHash))
        {
            PlanRollbackTarget(
                targetPreExisted: true,
                revert!.UpscaledMergedArchivePath,
                revert.UpscaledMergedArchiveBackupPath,
                stagingPath: null,
                revert.UpscaledMergedArchiveHash,
                revert.UpscaledRestoredInPlacePartHash,
                "upscaled merged archive replaced in place",
                isUpscaled: true,
                observe,
                actions,
                conflicts.Add
            );
        }

        PlanRevertPublishedDeletes(
            revert?.RestoredParts,
            isUpscaled: false,
            observe,
            actions,
            conflicts
        );
        PlanRevertPublishedDeletes(
            revert?.RestoredUpscaledParts,
            isUpscaled: true,
            observe,
            actions,
            conflicts
        );
        PlanRevertStagingDeletes(record, observe, actions, conflicts);

        if (conflicts.Count > 0)
        {
            return new ChapterMergeRecoveryDecision(
                ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: false,
                Actions: [],
                Reason: string.Join("; ", conflicts),
                RemoveJournal: false
            );
        }

        return new ChapterMergeRecoveryDecision(
            ChapterMergeRecoveryOutcome.RolledBack,
            DbCommitted: false,
            Actions: actions,
            Reason: null,
            RemoveJournal: true
        );
    }

    private static ChapterMergeRecoveryDecision PlanRevertForward(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe
    )
    {
        var actions = new List<ChapterMergeRecoveryAction>();
        var conflicts = new List<string>();
        VerifyRevertForwardRestoredState(record, observe, conflicts);
        if (conflicts.Count > 0)
        {
            return new ChapterMergeRecoveryDecision(
                ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: true,
                Actions: [],
                Reason: string.Join("; ", conflicts),
                RemoveJournal: false
            );
        }

        ChapterMergeJournalPostCommitActions? postCommit = record.PostCommit;
        ChapterMergeJournalRevertFiles? revert = record.Revert;

        // A preserved or boundary-refused merged archive must never be auto-deleted by a raw
        // recovery delete: the refusal usually means the path aliases a protected original.
        bool preserveMergedArchive =
            postCommit?.PreserveMergedArchive == true
            || postCommit?.MergedArchiveDeleteRefused == true;
        bool mergedArchiveReplaced = !string.IsNullOrWhiteSpace(revert?.RestoredInPlacePartHash);
        if (mergedArchiveReplaced)
        {
            // A base-in-place revert replaced the merged archive with its restored base part; the
            // consumed archive lives in the replacement backup and must be cleaned up, while the
            // restored part at the target path is verified and kept.
            VerifyRestoredInPlacePart(
                record.TargetFullPath,
                revert!.RestoredInPlacePartHash!,
                "restored base part at the merged archive path",
                observe,
                conflicts
            );
            if (!preserveMergedArchive)
            {
                PlanCleanupDelete(
                    record.BackupPath,
                    isUpscaled: false,
                    isBackup: true,
                    observe,
                    actions,
                    conflicts,
                    expectedHash: record.TargetPreHash
                );
            }
        }
        else
        {
            PlanRevertMergedArchiveDelete(
                record.TargetFullPath,
                record.TargetPostHash,
                isUpscaled: false,
                observe,
                actions,
                conflicts,
                preserve: preserveMergedArchive
            );
        }

        if (revert is not null)
        {
            bool preserveUpscaledArchive = postCommit?.PreserveUpscaledMergedArchive == true;
            bool upscaledArchiveReplaced = !string.IsNullOrWhiteSpace(
                revert.UpscaledRestoredInPlacePartHash
            );
            if (upscaledArchiveReplaced)
            {
                VerifyRestoredInPlacePart(
                    revert.UpscaledMergedArchivePath,
                    revert.UpscaledRestoredInPlacePartHash!,
                    "restored upscaled base part at the upscaled merged archive path",
                    observe,
                    conflicts
                );
                if (!preserveUpscaledArchive)
                {
                    PlanCleanupDelete(
                        revert.UpscaledMergedArchiveBackupPath,
                        isUpscaled: true,
                        isBackup: true,
                        observe,
                        actions,
                        conflicts,
                        expectedHash: revert.UpscaledMergedArchiveHash
                    );
                }
            }
            else
            {
                PlanRevertMergedArchiveDelete(
                    revert.UpscaledMergedArchivePath,
                    revert.UpscaledMergedArchiveHash,
                    isUpscaled: true,
                    observe,
                    actions,
                    conflicts,
                    preserve: preserveUpscaledArchive
                );
            }
        }

        PlanRevertStagingDeletes(record, observe, actions, conflicts);

        if (conflicts.Count > 0)
        {
            return new ChapterMergeRecoveryDecision(
                ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: true,
                Actions: [],
                Reason: string.Join("; ", conflicts),
                RemoveJournal: false
            );
        }

        bool requiresPostCommitHandler =
            postCommit is not null
            && (
                postCommit.UpscalerMetadataPaths.Count > 0
                || postCommit.MissingUpscalePartFileNames.Count > 0
            );
        return new ChapterMergeRecoveryDecision(
            ChapterMergeRecoveryOutcome.RolledForward,
            DbCommitted: true,
            Actions: actions,
            Reason: null,
            RemoveJournal: true,
            RequiresPostCommitHandler: requiresPostCommitHandler
        );
    }

    private static void VerifyRevertForwardRestoredState(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe,
        List<string> conflicts
    )
    {
        ChapterMergeJournalRevertFiles? revert = record.Revert;
        if (revert is null)
        {
            conflicts.Add(
                "revert journal has no recorded restored-part state; leaving the merged archive and journal untouched"
            );
            return;
        }

        IReadOnlyList<OriginalChapterPart>? resulting = record.ResultingOriginalParts;
        if (resulting is null || resulting.Count == 0)
        {
            conflicts.Add(
                "revert journal has no recorded resulting original parts to verify restored files against; leaving the merged archive and journal untouched"
            );
            return;
        }

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string targetFileName = Path.GetFileName(record.TargetFullPath);
        bool normalRestoredInPlace = !string.IsNullOrWhiteSpace(revert.RestoredInPlacePartHash);
        bool upscaledRestoredInPlace = !string.IsNullOrWhiteSpace(
            revert.UpscaledRestoredInPlacePartHash
        );

        VerifyRestoredEntryFiles(revert.RestoredParts, "restored part", observe, conflicts);
        VerifyRestoredEntryFiles(
            revert.RestoredUpscaledParts,
            "restored upscaled part",
            observe,
            conflicts
        );
        VerifyRestoredEntryCoverage(
            resulting,
            revert.RestoredParts,
            normalRestoredInPlace,
            targetFileName,
            "restored part",
            pathComparison,
            conflicts
        );

        bool preserveUpscaled = record.PostCommit?.PreserveUpscaledMergedArchive == true;
        bool upscaledRestoreRequired =
            !preserveUpscaled
            && (
                upscaledRestoredInPlace
                || !string.IsNullOrWhiteSpace(revert.UpscaledMergedArchivePath)
            );
        if (upscaledRestoreRequired)
        {
            VerifyRestoredEntryCoverage(
                resulting,
                revert.RestoredUpscaledParts,
                upscaledRestoredInPlace,
                targetFileName,
                "restored upscaled part",
                pathComparison,
                conflicts
            );
        }
    }

    private static void VerifyRestoredEntryFiles(
        IReadOnlyList<ChapterMergeJournalConsumedFile>? entries,
        string label,
        ChapterMergeFileObserver observe,
        List<string> conflicts
    )
    {
        if (entries is null)
        {
            return;
        }

        foreach (ChapterMergeJournalConsumedFile entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.FullPath))
            {
                conflicts.Add(
                    $"{label} entry path is missing; leaving the merged archive and journal untouched"
                );
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.ContentHash))
            {
                conflicts.Add(
                    $"{label} '{entry.FullPath}' has no recorded content hash; leaving the merged archive and journal untouched"
                );
                continue;
            }

            ChapterMergeObservedFile file = observe(entry.FullPath);
            if (file.IsSymlink)
            {
                conflicts.Add(
                    $"{label} '{entry.FullPath}' is a symbolic link after the database commit; left in place"
                );
                continue;
            }

            if (!file.Exists)
            {
                conflicts.Add(
                    $"{label} '{entry.FullPath}' is missing after the database commit; leaving the merged archive and journal untouched"
                );
                continue;
            }

            if (!ContentHash.Matches(entry.ContentHash, file.Hash))
            {
                conflicts.Add(
                    $"{label} '{entry.FullPath}' does not match the recorded restored-part hash after the database commit; left in place"
                );
            }
        }
    }

    private static void VerifyRestoredEntryCoverage(
        IReadOnlyList<OriginalChapterPart> resulting,
        IReadOnlyList<ChapterMergeJournalConsumedFile>? entries,
        bool restoredInPlace,
        string targetFileName,
        string label,
        StringComparison pathComparison,
        List<string> conflicts
    )
    {
        var expectedFileNames = new List<string>();
        bool sawInPlacePart = false;
        foreach (OriginalChapterPart part in resulting)
        {
            if (string.IsNullOrWhiteSpace(part.FileName))
            {
                conflicts.Add(
                    $"revert journal has a resulting original part without a file name; cannot verify {label}s; leaving the merged archive and journal untouched"
                );
                return;
            }

            if (restoredInPlace && string.Equals(part.FileName, targetFileName, pathComparison))
            {
                sawInPlacePart = true;
                continue;
            }

            expectedFileNames.Add(part.FileName);
        }

        if (restoredInPlace && !sawInPlacePart)
        {
            conflicts.Add(
                $"revert journal records an in-place {label} hash but no resulting original part matches target file name '{targetFileName}'; leaving the merged archive and journal untouched"
            );
            return;
        }

        var recordedFileNames = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (ChapterMergeJournalConsumedFile entry in entries ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.FullPath))
            {
                continue;
            }

            string fileName = Path.GetFileName(entry.FullPath);
            if (
                !expectedFileNames.Any(expected =>
                    string.Equals(expected, fileName, pathComparison)
                )
            )
            {
                conflicts.Add(
                    $"{label} '{entry.FullPath}' does not correspond to a resulting original part; leaving the merged archive and journal untouched"
                );
                continue;
            }

            if (!recordedFileNames.Add(fileName))
            {
                conflicts.Add(
                    $"revert journal records more than one {label} entry for '{fileName}'; leaving the merged archive and journal untouched"
                );
            }
        }

        foreach (string expectedFileName in expectedFileNames)
        {
            if (!recordedFileNames.Contains(expectedFileName))
            {
                conflicts.Add(
                    $"revert journal has no recorded {label} entry with a content hash for '{expectedFileName}'; leaving the merged archive and journal untouched"
                );
            }
        }
    }

    private static void VerifyRestoredInPlacePart(
        string? path,
        string expectedHash,
        string label,
        ChapterMergeFileObserver observe,
        List<string> conflicts
    )
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            conflicts.Add($"{label}: the restored path is missing from the journal");
            return;
        }

        ChapterMergeObservedFile file = observe(path);
        if (file.IsSymlink)
        {
            conflicts.Add($"{label} '{path}' is a symbolic link after the database commit");
            return;
        }

        if (!file.Exists)
        {
            conflicts.Add($"{label} '{path}' is missing after the database commit");
            return;
        }

        if (!ContentHash.Matches(expectedHash, file.Hash))
        {
            conflicts.Add(
                $"{label} '{path}' does not match the recorded restored-part hash after the database commit; left in place"
            );
        }
    }

    private static void PlanRevertPublishedDeletes(
        IReadOnlyList<ChapterMergeJournalConsumedFile>? restoredParts,
        bool isUpscaled,
        ChapterMergeFileObserver observe,
        List<ChapterMergeRecoveryAction> actions,
        List<string> conflicts
    )
    {
        if (restoredParts is null)
        {
            return;
        }

        foreach (ChapterMergeJournalConsumedFile part in restoredParts)
        {
            if (string.IsNullOrWhiteSpace(part.FullPath))
            {
                conflicts.Add("revert journal restored part path is missing");
                continue;
            }

            ChapterMergeObservedFile file = observe(part.FullPath);
            if (file.IsSymlink)
            {
                conflicts.Add($"restored part '{part.FullPath}' is a symbolic link; left in place");
                continue;
            }

            if (!file.Exists)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(part.ContentHash))
            {
                conflicts.Add(
                    $"restored part '{part.FullPath}' has no recorded content hash; left in place"
                );
                continue;
            }

            if (!ContentHash.Matches(part.ContentHash, file.Hash))
            {
                conflicts.Add(
                    $"restored part '{part.FullPath}' changed since this attempt published it; left in place"
                );
                continue;
            }

            actions.Add(
                new ChapterMergeRecoveryAction(
                    isUpscaled
                        ? ChapterMergeRecoveryActionKind.DeleteRestoredUpscaledPart
                        : ChapterMergeRecoveryActionKind.DeleteRestoredPart,
                    part.FullPath
                )
            );
        }
    }

    private static void PlanRevertStagingDeletes(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe,
        List<ChapterMergeRecoveryAction> actions,
        List<string> conflicts
    )
    {
        var stagingPaths = new List<string>();
        if (!string.IsNullOrWhiteSpace(record.StagingTempPath))
        {
            stagingPaths.Add(record.StagingTempPath);
        }

        if (record.Revert?.StagingTempPaths is not null)
        {
            stagingPaths.AddRange(
                record.Revert.StagingTempPaths.Where(path => !string.IsNullOrWhiteSpace(path))
            );
        }

        foreach (string path in stagingPaths.Distinct(StringComparer.Ordinal))
        {
            ChapterMergeObservedFile staging = observe(path);
            if (!staging.Exists)
            {
                continue;
            }

            if (staging.IsSymlink)
            {
                conflicts.Add($"staging temp '{path}' is a symbolic link; left in place");
                continue;
            }

            actions.Add(
                new ChapterMergeRecoveryAction(
                    ChapterMergeRecoveryActionKind.DeleteRestoredStagingTemp,
                    path
                )
            );
        }
    }

    private static void PlanRevertMergedArchiveDelete(
        string? path,
        string? recordedHash,
        bool isUpscaled,
        ChapterMergeFileObserver observe,
        List<ChapterMergeRecoveryAction> actions,
        List<string> conflicts,
        bool preserve = false
    )
    {
        if (string.IsNullOrWhiteSpace(path) || preserve)
        {
            return;
        }

        ChapterMergeObservedFile file = observe(path);
        if (!file.Exists)
        {
            // After the database commit the merged archive is meant to be gone.
            return;
        }

        if (file.IsSymlink)
        {
            conflicts.Add(
                $"{(isUpscaled ? "upscaled merged archive" : "merged archive")} '{path}' is a symbolic link; left in place"
            );
            return;
        }

        if (!ContentHash.Matches(recordedHash, file.Hash))
        {
            conflicts.Add(
                $"{(isUpscaled ? "upscaled merged archive" : "merged archive")} '{path}' does not match the recorded pre-revert hash; left in place"
            );
            return;
        }

        actions.Add(
            new ChapterMergeRecoveryAction(
                isUpscaled
                    ? ChapterMergeRecoveryActionKind.DeleteUpscaledMergedArchive
                    : ChapterMergeRecoveryActionKind.DeleteMergedArchive,
                path
            )
        );
    }

    private static ChapterMergeRecoveryDecision PlanForward(
        ChapterMergeJournalRecord record,
        ChapterMergeFileObserver observe
    )
    {
        // After the database commit the new archive is authoritative. Never restore the old backup:
        // if the target is missing or changed, the state needs an operator.
        string? verificationFailure = VerifyPublishedTarget(
            record.TargetFullPath,
            record.TargetPostHash,
            "target",
            observe
        );
        if (
            verificationFailure is null
            && record.Upscaled is not null
            && !string.IsNullOrWhiteSpace(record.Upscaled.TargetFullPath)
        )
        {
            verificationFailure = VerifyPublishedTarget(
                record.Upscaled.TargetFullPath,
                record.Upscaled.TargetPostHash,
                "upscaled target",
                observe
            );
        }

        if (verificationFailure is not null)
        {
            return new ChapterMergeRecoveryDecision(
                ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: true,
                Actions: [],
                Reason: verificationFailure,
                RemoveJournal: false
            );
        }

        var actions = new List<ChapterMergeRecoveryAction>();
        var conflicts = new List<string>();

        PlanConsumedDeletes(record.ConsumedFiles, isUpscaled: false, observe, actions, conflicts);
        if (record.Upscaled is not null)
        {
            PlanConsumedDeletes(
                record.Upscaled.ConsumedFiles,
                isUpscaled: true,
                observe,
                actions,
                conflicts
            );
        }

        PlanCleanupDelete(
            record.StagingTempPath,
            isUpscaled: false,
            isBackup: false,
            observe,
            actions,
            conflicts
        );
        PlanCleanupDelete(
            record.BackupPath,
            isUpscaled: false,
            isBackup: true,
            observe,
            actions,
            conflicts,
            expectedHash: record.TargetPreExisted ? record.TargetPreHash : null
        );

        if (record.Upscaled is not null)
        {
            PlanCleanupDelete(
                record.Upscaled.StagingTempPath,
                isUpscaled: true,
                isBackup: false,
                observe,
                actions,
                conflicts
            );
            PlanCleanupDelete(
                record.Upscaled.BackupPath,
                isUpscaled: true,
                isBackup: true,
                observe,
                actions,
                conflicts,
                expectedHash: record.Upscaled.TargetPreExisted
                    ? record.Upscaled.TargetPreHash
                    : null
            );
        }

        if (conflicts.Count > 0)
        {
            return new ChapterMergeRecoveryDecision(
                ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: true,
                Actions: actions,
                Reason: string.Join("; ", conflicts),
                RemoveJournal: false
            );
        }

        bool requiresPostCommitHandler = record.PostCommit?.RequiresFullUpscale == true;
        return new ChapterMergeRecoveryDecision(
            ChapterMergeRecoveryOutcome.RolledForward,
            DbCommitted: true,
            Actions: actions,
            Reason: null,
            RemoveJournal: true,
            RequiresPostCommitHandler: requiresPostCommitHandler
        );
    }

    private static string? VerifyPublishedTarget(
        string targetPath,
        string? postHash,
        string label,
        ChapterMergeFileObserver observe
    )
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return $"{label} path is missing from the journal";
        }

        ChapterMergeObservedFile target = observe(targetPath);
        if (target.IsSymlink)
        {
            return $"{label} is a symbolic link after commit";
        }

        if (!target.Exists)
        {
            return $"{label} is missing after the database commit; refusing to restore the old backup";
        }

        if (!ContentHash.Matches(postHash, target.Hash))
        {
            return $"{label} does not match the recorded published post-hash after commit";
        }

        return null;
    }

    private static void PlanConsumedDeletes(
        IReadOnlyList<ChapterMergeJournalConsumedFile> consumedFiles,
        bool isUpscaled,
        ChapterMergeFileObserver observe,
        List<ChapterMergeRecoveryAction> actions,
        List<string> conflicts
    )
    {
        foreach (ChapterMergeJournalConsumedFile consumed in consumedFiles)
        {
            ChapterMergeObservedFile file = observe(consumed.FullPath);
            if (file.IsSymlink)
            {
                conflicts.Add(
                    $"consumed file '{consumed.FullPath}' is a symbolic link; left in place"
                );
                continue;
            }

            if (!file.Exists)
            {
                // Already deleted: the desired post-commit state.
                continue;
            }

            if (ContentHash.Matches(consumed.ContentHash, file.Hash))
            {
                actions.Add(
                    new ChapterMergeRecoveryAction(
                        isUpscaled
                            ? ChapterMergeRecoveryActionKind.DeleteUpscaledConsumedFile
                            : ChapterMergeRecoveryActionKind.DeleteConsumedFile,
                        consumed.FullPath
                    )
                );
            }
            else
            {
                conflicts.Add(
                    $"consumed file '{consumed.FullPath}' changed or has no recorded hash; left in place"
                );
            }
        }
    }

    private static void PlanCleanupDelete(
        string? path,
        bool isUpscaled,
        bool isBackup,
        ChapterMergeFileObserver observe,
        List<ChapterMergeRecoveryAction> actions,
        List<string> conflicts,
        string? expectedHash = null
    )
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        ChapterMergeObservedFile observed = observe(path);
        if (!observed.Exists)
        {
            return;
        }

        if (observed.IsSymlink)
        {
            conflicts.Add(
                $"{(isBackup ? "backup" : "staging temp")} '{path}' is a symbolic link; left in place"
            );
            return;
        }

        if (
            isBackup
            && !string.IsNullOrWhiteSpace(expectedHash)
            && !ContentHash.Matches(expectedHash, observed.Hash)
        )
        {
            conflicts.Add(
                $"backup '{path}' does not match its recorded content hash; left in place"
            );
            return;
        }

        ChapterMergeRecoveryActionKind kind = (isUpscaled, isBackup) switch
        {
            (false, true) => ChapterMergeRecoveryActionKind.DeleteBackup,
            (true, true) => ChapterMergeRecoveryActionKind.DeleteUpscaledBackup,
            (false, false) => ChapterMergeRecoveryActionKind.DeleteStagingTemp,
            (true, false) => ChapterMergeRecoveryActionKind.DeleteUpscaledStagingTemp,
        };
        actions.Add(new ChapterMergeRecoveryAction(kind, path));
    }

    private static ChapterMergeRecoveryAction RestoreAction(
        string backupPath,
        string targetPath,
        bool isUpscaled
    ) =>
        new(
            isUpscaled
                ? ChapterMergeRecoveryActionKind.RestoreUpscaledBackupToTarget
                : ChapterMergeRecoveryActionKind.RestoreBackupToTarget,
            backupPath,
            targetPath
        );

    private static ChapterMergeRecoveryAction DeleteTargetAction(
        string targetPath,
        bool isUpscaled
    ) =>
        new(
            isUpscaled
                ? ChapterMergeRecoveryActionKind.DeleteUpscaledPublishedTarget
                : ChapterMergeRecoveryActionKind.DeletePublishedTarget,
            targetPath
        );

    private static ChapterMergeRecoveryAction DeleteBackupAction(
        string backupPath,
        bool isUpscaled
    ) =>
        new(
            isUpscaled
                ? ChapterMergeRecoveryActionKind.DeleteUpscaledBackup
                : ChapterMergeRecoveryActionKind.DeleteBackup,
            backupPath
        );

    /// <summary>
    ///     Removes staging-created destination directories recorded in the journal after a rollback
    ///     deleted the published target. Only directories proven strictly under the journal's
    ///     allowed library roots (<see cref="ChapterMergeJournalRecord.LibraryRoot" /> or
    ///     <see cref="ChapterMergeJournalRecord.UpscaledLibraryRoot" />) are considered; invalid,
    ///     out-of-root and root paths are ignored. Removal is deepest-first, non-recursive and
    ///     only when still empty, so pre-existing, non-empty or concurrently populated directories
    ///     are preserved. Best-effort with a warning; never fails recovery.
    /// </summary>
    private static void CleanupRecordedCreatedEmptyDirectories(
        ChapterMergeJournalRecord record,
        ILogger? logger
    )
    {
        if (record.CreatedDirectories is null || record.CreatedDirectories.Count == 0)
        {
            return;
        }

        var allowedRoots = new List<string>();
        foreach (string? root in new[] { record.LibraryRoot, record.UpscaledLibraryRoot })
        {
            if (ChapterMergeRootRules.TryNormalizeRoot(root, out string normalizedRoot))
            {
                allowedRoots.Add(normalizedRoot);
            }
        }

        if (allowedRoots.Count == 0)
        {
            return;
        }

        var candidates = new List<string>();
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (string? directory in record.CreatedDirectories)
        {
            if (
                string.IsNullOrWhiteSpace(directory)
                || !PhysicalPathResolver.TryNormalizeFullPath(directory, out string normalized)
                || !allowedRoots.Any(root =>
                    ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(normalized, root)
                )
            )
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                candidates.Add(normalized);
            }
        }

        // A child path is always longer than its parent, so longest-first is deepest-first and a
        // parent created together with its child can be removed once its child is gone.
        candidates.Sort((left, right) => right.Length.CompareTo(left.Length));
        foreach (string directory in candidates)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                if (new DirectoryInfo(directory).LinkTarget is not null)
                {
                    continue;
                }

                if (Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    continue;
                }

                Directory.Delete(directory, recursive: false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(
                    ex,
                    "Could not remove journal-recorded created directory {Directory}.",
                    directory
                );
            }
        }
    }

    /// <summary>
    ///     Reads, decides and applies recovery for one journal file. Malformed or foreign journals are
    ///     reported and left untouched. Pass <paramref name="heldBatch" /> when the caller already owns
    ///     the library mutation gate; the recovery marks the first destructive write on it but never
    ///     acquires or publishes a second batch.
    /// </summary>
    public static async Task<ChapterMergeRecoveryResult> RecoverAsync(
        string journalPath,
        Func<
            ChapterMergeJournalRecord,
            CancellationToken,
            Task<ChapterMergeDbCommitState>
        > isDbCommitted,
        LibraryMutationBatch? heldBatch = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        Func<ChapterMergeRecoveryPostCommitRequest, CancellationToken, Task>? postCommitHandler =
            null,
        IChapterMergeRecoveryMutationGuard? mutationGuard = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        ArgumentNullException.ThrowIfNull(isDbCommitted);

        ChapterMergeJournalReadResult read = await ChapterMergeJournal.ReadAsync(
            journalPath,
            cancellationToken
        );
        if (read.Status != ChapterMergeJournalReadStatus.Valid || read.Record is null)
        {
            logger?.LogWarning(
                "Left merge journal {JournalPath} untouched: {Reason}.",
                journalPath,
                read.Error ?? read.Status.ToString()
            );
            return new ChapterMergeRecoveryResult(
                read.Status == ChapterMergeJournalReadStatus.Missing
                    ? ChapterMergeRecoveryOutcome.LeftUntouched
                    : ChapterMergeRecoveryOutcome.NeedsAttention,
                DbCommitted: false,
                Actions: [],
                Reason: read.Error ?? read.Status.ToString(),
                JournalRead: read
            );
        }

        var observedCache = new Dictionary<string, ChapterMergeObservedFile>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        ChapterMergeObservedFile ObserveCached(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return new ChapterMergeObservedFile(false, null);
            }

            if (!observedCache.TryGetValue(path, out ChapterMergeObservedFile? observed))
            {
                observed = ObserveFile(path);
                observedCache[path] = observed;
            }

            return observed;
        }

        ChapterMergeRecoveryDecision decision = await PlanRecoveryAsync(
            read.Record,
            ObserveCached,
            isDbCommitted,
            cancellationToken
        );

        var errors = new List<string>();
        if (decision.Actions.Count > 0 || decision.RemoveJournal)
        {
            heldBatch?.MarkMutationStarting();
        }

        bool publishedTargetDeleted = false;
        foreach (ChapterMergeRecoveryAction action in decision.Actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                switch (action.Kind)
                {
                    case ChapterMergeRecoveryActionKind.RestoreBackupToTarget:
                    case ChapterMergeRecoveryActionKind.RestoreUpscaledBackupToTarget:
                        if (string.IsNullOrWhiteSpace(action.DestinationPath))
                        {
                            errors.Add(
                                $"restore action for '{action.SourcePath}' has no destination"
                            );
                            break;
                        }

                        if (mutationGuard is null)
                        {
                            errors.Add(
                                $"{action.Kind} from '{action.SourcePath}' to '{action.DestinationPath}' refused: no recovery mutation guard was supplied; every file was preserved"
                            );
                            break;
                        }

                        {
                            ArchiveDecision restoreDecision = await mutationGuard.MoveFileAsync(
                                read.Record,
                                action.SourcePath,
                                action.DestinationPath,
                                _ =>
                                {
                                    File.Move(
                                        action.SourcePath,
                                        action.DestinationPath,
                                        overwrite: false
                                    );
                                    return Task.CompletedTask;
                                },
                                cancellationToken
                            );
                            if (restoreDecision.Action != ArchiveMutationDecision.Proceed)
                            {
                                errors.Add(
                                    $"{action.Kind} from '{action.SourcePath}' to '{action.DestinationPath}' refused: {restoreDecision.Reason}"
                                );
                            }
                        }

                        break;
                    case ChapterMergeRecoveryActionKind.DeletePublishedTarget:
                    case ChapterMergeRecoveryActionKind.DeleteUpscaledPublishedTarget:
                        if (!File.Exists(action.SourcePath))
                        {
                            publishedTargetDeleted = true;
                            break;
                        }

                        if (mutationGuard is null)
                        {
                            errors.Add(
                                $"{action.Kind} '{action.SourcePath}' refused: no recovery mutation guard was supplied; the file was preserved"
                            );
                            break;
                        }

                        {
                            ArchiveDecision targetDeleteDecision =
                                await mutationGuard.DeleteOwnOrDistinctAsync(
                                    read.Record,
                                    action.SourcePath,
                                    cancellationToken
                                );
                            if (targetDeleteDecision.Action != ArchiveMutationDecision.Proceed)
                            {
                                errors.Add(
                                    $"{action.Kind} '{action.SourcePath}' refused: {targetDeleteDecision.Reason}"
                                );
                            }
                            else
                            {
                                publishedTargetDeleted = true;
                            }
                        }

                        break;
                    case ChapterMergeRecoveryActionKind.DeleteBackup:
                    case ChapterMergeRecoveryActionKind.DeleteUpscaledBackup:
                    case ChapterMergeRecoveryActionKind.DeleteStagingTemp:
                    case ChapterMergeRecoveryActionKind.DeleteUpscaledStagingTemp:
                    case ChapterMergeRecoveryActionKind.DeleteRestoredPart:
                    case ChapterMergeRecoveryActionKind.DeleteRestoredUpscaledPart:
                    case ChapterMergeRecoveryActionKind.DeleteRestoredStagingTemp:
                        if (!File.Exists(action.SourcePath))
                        {
                            break;
                        }

                        if (mutationGuard is null)
                        {
                            errors.Add(
                                $"{action.Kind} '{action.SourcePath}' refused: no recovery mutation guard was supplied; the file was preserved"
                            );
                            break;
                        }

                        {
                            ArchiveDecision cleanupDecision = await mutationGuard.DeleteAsync(
                                read.Record,
                                action.SourcePath,
                                cancellationToken
                            );
                            if (cleanupDecision.Action != ArchiveMutationDecision.Proceed)
                            {
                                errors.Add(
                                    $"{action.Kind} '{action.SourcePath}' refused: {cleanupDecision.Reason}"
                                );
                            }
                        }

                        break;
                    case ChapterMergeRecoveryActionKind.DeleteConsumedFile:
                    case ChapterMergeRecoveryActionKind.DeleteUpscaledConsumedFile:
                    case ChapterMergeRecoveryActionKind.DeleteMergedArchive:
                    case ChapterMergeRecoveryActionKind.DeleteUpscaledMergedArchive:
                        if (!File.Exists(action.SourcePath))
                        {
                            break;
                        }

                        if (mutationGuard is null)
                        {
                            errors.Add(
                                $"{action.Kind} '{action.SourcePath}' refused: no recovery mutation guard was supplied; the file was preserved"
                            );
                            break;
                        }

                        ArchiveDecision deleteDecision = await mutationGuard.DeleteAsync(
                            read.Record,
                            action.SourcePath,
                            cancellationToken
                        );
                        if (deleteDecision.Action != ArchiveMutationDecision.Proceed)
                        {
                            errors.Add(
                                $"{action.Kind} '{action.SourcePath}' refused: {deleteDecision.Reason}"
                            );
                        }

                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{action.Kind} '{action.SourcePath}' failed: {ex.Message}");
                break;
            }
        }

        bool postCommitFailed = false;
        if (decision.RequiresPostCommitHandler)
        {
            if (postCommitHandler is null)
            {
                errors.Add(
                    "required post-commit actions are still outstanding and no recovery handler is available"
                );
                postCommitFailed = true;
            }
            else
            {
                try
                {
                    await postCommitHandler(
                        new ChapterMergeRecoveryPostCommitRequest(
                            read.Record,
                            journalPath,
                            mutationGuard
                        ),
                        cancellationToken
                    );
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"required post-commit action failed: {ex.Message}");
                    postCommitFailed = true;
                }
            }
        }

        bool removeJournal = decision.RemoveJournal && errors.Count == 0 && !postCommitFailed;
        if (removeJournal)
        {
            try
            {
                ChapterMergeJournal.Delete(journalPath);
            }
            catch (Exception ex)
            {
                errors.Add($"could not remove journal '{journalPath}': {ex.Message}");
                removeJournal = false;
            }
        }

        if (publishedTargetDeleted)
        {
            // Runs after the journal was removed so a journal that lived inside a created target
            // directory no longer makes that directory look non-empty.
            CleanupRecordedCreatedEmptyDirectories(read.Record, logger);
        }

        ChapterMergeRecoveryOutcome outcome = decision.Outcome;
        string? reason = decision.Reason;
        if (errors.Count > 0)
        {
            outcome = ChapterMergeRecoveryOutcome.NeedsAttention;
            string applyReason = string.Join("; ", errors);
            reason = string.IsNullOrWhiteSpace(reason) ? applyReason : $"{reason}; {applyReason}";
        }

        if (outcome == ChapterMergeRecoveryOutcome.NeedsAttention)
        {
            logger?.LogWarning(
                "Merge recovery for journal {JournalPath} needs attention: {Reason}.",
                journalPath,
                reason
            );
        }
        else
        {
            logger?.LogInformation(
                "Merge recovery for journal {JournalPath} finished with outcome {Outcome}.",
                journalPath,
                outcome
            );
        }

        return new ChapterMergeRecoveryResult(
            outcome,
            decision.DbCommitted,
            decision.Actions,
            reason,
            read
        );
    }
}
