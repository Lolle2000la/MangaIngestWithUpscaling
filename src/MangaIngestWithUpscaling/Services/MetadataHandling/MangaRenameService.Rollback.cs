using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

public partial class MangaRenameService
{
    /// <summary>
    ///     Rolls the filesystem back after a pre-commit failure, then lets the caller's exception
    ///     escape (or replaces it with a loud one when the rollback itself could not complete).
    ///     The journal on disk is the source of truth for what to reverse, so it is re-read rather
    ///     than trusting the in-memory record.
    /// </summary>
    private async Task RollbackAfterFailureAsync(
        RenameOperationContext operation,
        Exception failure
    )
    {
        if (!File.Exists(operation.JournalPath))
        {
            // The failure happened before the journal was written (or the journal was already
            // removed): no filesystem mutation of this operation can be outstanding.
            logger.LogWarning(
                "Rename operation {OperationId} failed before its journal was written; no rollback was required.",
                operation.OperationId
            );
            return;
        }

        MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(
            operation.JournalPath,
            CancellationToken.None
        );
        if (read.Status != MangaRenameJournalReadStatus.Valid || read.Record is null)
        {
            logger.LogCritical(
                failure,
                "Rename operation {OperationId} failed and its journal '{JournalPath}' could not be interpreted ({Error}); the journal and its backups were preserved.",
                operation.OperationId,
                operation.JournalPath,
                read.Error ?? read.Status.ToString()
            );
            throw new InvalidOperationException(
                $"Rename operation {operation.OperationId} failed and its journal '{operation.JournalPath}' could not be rolled back ({read.Error ?? read.Status.ToString()}); the journal and its backups were preserved; manual recovery is required.",
                failure
            );
        }

        bool rolledBack = await RollbackAsync(
            operation.JournalPath,
            read.Record,
            operation.Session,
            operation.LibraryRoots
        );
        if (!rolledBack)
        {
            logger.LogCritical(
                failure,
                "Rename operation {OperationId} failed and the rollback of journal '{JournalPath}' did not complete; the journal and its backups were preserved.",
                operation.OperationId,
                operation.JournalPath
            );
            throw new InvalidOperationException(
                $"Rename operation {operation.OperationId} failed and the rollback of journal '{operation.JournalPath}' did not complete; the journal and its backups were preserved; manual recovery is required.",
                failure
            );
        }
    }

    /// <summary>
    ///     Completes a pre-commit rollback of a rename journal. The rollback intent is persisted
    ///     first (durably, with <see cref="CancellationToken.None" />) so a crash mid-rollback is
    ///     recognised and completed instead of rolled forward. Every chapter is then re-witnessed
    ///     against the filesystem — recorded actions are never trusted alone — reversed (moves
    ///     undone, backups restored over rewritten bytes) and the operation-created empty
    ///     directories removed. Only after every chapter succeeded is the restoration state
    ///     durably recorded (<see cref="MangaRenameJournalRecord.RollbackCompleted" />, also with
    ///     <see cref="CancellationToken.None" />), and only then are the backups and the journal
    ///     deleted. A pass that finds the completion state already set skips the chapter rollback
    ///     and goes straight to cleanup, so a crash after the backups were deleted (or a failed
    ///     backup/journal delete) retries the cleanup instead of failing on the now-missing
    ///     backups. On any failure the artifacts are preserved and <see langword="false" /> is
    ///     returned so the caller fails loudly instead of reporting a clean cancellation. The
    ///     rollback is never aborted by the token that triggered it: it is the one operation that
    ///     must finish.
    /// </summary>
    private async Task<bool> RollbackAsync(
        string journalPath,
        MangaRenameJournalRecord journal,
        LibraryMutationSession session,
        string[] libraryRoots
    )
    {
        if (!journal.RollbackCompleted)
        {
            try
            {
                journal.RollbackRequested = true;
                journal.Error ??= "pre-commit rollback requested";
                await MangaRenameJournal.WriteAsync(journalPath, journal, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogCritical(
                    ex,
                    "Could not persist the rollback request for rename journal '{JournalPath}'; the filesystem was not touched.",
                    journalPath
                );
                return false;
            }

            var createdDirectories = new List<string>();
            foreach (
                MangaRenameJournalChapterEntry entry in journal.Chapters.AsEnumerable().Reverse()
            )
            {
                try
                {
                    await RollbackChapterAsync(journal, entry, createdDirectories);
                }
                catch (Exception ex)
                {
                    logger.LogCritical(
                        ex,
                        "Rollback of rename operation {OperationId} failed for chapter {ChapterId}; journal '{JournalPath}' and its backups were preserved.",
                        journal.OperationId,
                        entry.ChapterId,
                        journalPath
                    );
                    return false;
                }
            }

            // Remove only the directories this operation created, deepest first, and only while
            // they are empty. A non-empty created directory may hold bytes we do not own:
            // preserve it. This runs BEFORE the completion state is written: a crash in between
            // re-runs the idempotent chapter loop instead of stranding the directories.
            foreach (string directory in createdDirectories.Distinct().Reverse())
            {
                if (
                    Directory.Exists(directory)
                    && EmptyDirectoryCleanup.IsDeletableEmptyDirectory(directory, libraryRoots)
                )
                {
                    Directory.Delete(directory);
                }
            }
        }

        // Every file is restored: durably record that fact BEFORE deleting any artifact, so a
        // crash (or a failed delete) after this point turns the next recovery pass into a pure
        // cleanup retry instead of a rollback re-run over missing backups.
        if (!journal.RollbackCompleted)
        {
            journal.RollbackCompleted = true;
            try
            {
                await MangaRenameJournal.WriteAsync(journalPath, journal, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogCritical(
                    ex,
                    "The rollback of rename operation {OperationId} restored every file but the completion state could not be persisted; the backups and journal '{JournalPath}' were preserved.",
                    journal.OperationId,
                    journalPath
                );
                return false;
            }
        }

        // A backup that cannot be deleted (or whose path fails containment) keeps the journal so a
        // later recovery pass can retry, instead of leaking an invisible backup with nothing to
        // find it.
        foreach (MangaRenameJournalChapterEntry entry in journal.Chapters)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(entry.OriginalBackupPath))
                {
                    ValidateRollbackPath(
                        entry.OriginalBackupPath,
                        journal.NotUpscaledRoot,
                        "original backup"
                    );
                }

                if (!string.IsNullOrWhiteSpace(entry.UpscaledBackupPath))
                {
                    ValidateRollbackPath(
                        entry.UpscaledBackupPath,
                        journal.UpscaledRoot,
                        "upscaled backup"
                    );
                }
            }
            catch (InvalidOperationException ex)
            {
                logger.LogCritical(
                    ex,
                    "Rollback of rename operation {OperationId} refused to delete a backup outside the configured library roots; journal '{JournalPath}' and its backups were preserved.",
                    journal.OperationId,
                    journalPath
                );
                return false;
            }
        }

        bool backupsDeleted = true;
        foreach (MangaRenameJournalChapterEntry entry in journal.Chapters)
        {
            backupsDeleted &= MangaRenameJournal.TryDeleteBackup(
                entry.OriginalBackupPath,
                logger,
                journal.OperationId
            );
            backupsDeleted &= MangaRenameJournal.TryDeleteBackup(
                entry.UpscaledBackupPath,
                logger,
                journal.OperationId
            );
        }

        if (!backupsDeleted)
        {
            logger.LogCritical(
                "The rollback of rename operation {OperationId} restored every file but at least one backup could not be deleted; journal '{JournalPath}' was preserved so a later recovery pass can retry the cleanup.",
                journal.OperationId,
                journalPath
            );
            return false;
        }

        try
        {
            MangaRenameJournal.Delete(journalPath);
        }
        catch (Exception ex)
        {
            logger.LogCritical(
                ex,
                "The rollback of rename operation {OperationId} restored every file but the journal '{JournalPath}' could not be deleted; a later recovery pass will complete the cleanup.",
                journal.OperationId,
                journalPath
            );
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Reverses one chapter's filesystem state. The recorded <see cref="MangaRenameJournalAction" />
    ///     list is NOT trusted alone: the filesystem is re-witnessed for both the original and the
    ///     upscaled paths regardless of which actions were durably recorded, so a crash between a
    ///     mutation and its completion action is still reversed. Every restored file must
    ///     fingerprint-match its backup, its recorded rewritten state, or be covered by a rewrite
    ///     intent that was durably persisted before the mutation; anything else is ambiguous, thrown,
    ///     never guessed. Created directories are queued for the caller, which deletes them only
    ///     after every chapter has rolled back successfully.
    /// </summary>
    private async Task RollbackChapterAsync(
        MangaRenameJournalRecord journal,
        MangaRenameJournalChapterEntry entry,
        List<string> createdDirectories
    )
    {
        MangaRenameTestSeams.Hook?.Invoke($"rollback:chapter:{entry.ChapterId}");

        // 1. Undo the original move from the witnessed filesystem state, not from the actions list.
        UndoRecordedMove(
            entry.OldOriginalFullPath,
            entry.NewOriginalFullPath,
            journal.NotUpscaledRoot,
            "original",
            entry.ChapterId
        );

        // 2. Undo the upscaled move when the entry has one.
        if (entry.OldUpscaledFullPath is not null && entry.NewUpscaledFullPath is not null)
        {
            UndoRecordedMove(
                entry.OldUpscaledFullPath,
                entry.NewUpscaledFullPath,
                journal.UpscaledRoot,
                "upscaled",
                entry.ChapterId
            );
        }

        // 3. Restore the original bytes from the backup whenever the backup exists and the state or
        // the recorded intent indicates the file was mutated (or is missing).
        await RestoreChapterBytesAsync(journal, entry, upscaled: false);

        // 4. Restore the upscaled bytes under the same rules.
        if (entry.OldUpscaledFullPath is not null)
        {
            await RestoreChapterBytesAsync(journal, entry, upscaled: true);
        }

        // 5. Queue the directories this chapter created; the caller deletes them only after every
        // chapter rolled back successfully.
        createdDirectories.AddRange(entry.CreatedDirectories);
    }

    /// <summary>
    ///     Moves a file back from its new path to its old path based purely on the witnessed
    ///     filesystem state: target exists and source does not means the move happened (or is
    ///     unfinished) and is reversed; source exists and target does not means it never happened
    ///     (or was already reversed) and is left alone; both existing is ambiguous and throws; both
    ///     missing leaves the backup restore to recreate the file.
    /// </summary>
    private void UndoRecordedMove(
        string oldPath,
        string newPath,
        string? root,
        string description,
        int chapterId
    )
    {
        bool sourceExists = FileMayExist(oldPath);
        bool targetExists = FileMayExist(newPath);
        if (targetExists && !sourceExists)
        {
            ValidateRollbackPath(newPath, root, $"{description} target");
            ValidateRollbackPath(oldPath, root, $"{description} source");
            EnsureParentDirectory(oldPath);
            fileSystem.Move(newPath, oldPath);
            if (!FileMayExist(oldPath) || FileMayExist(newPath))
            {
                throw new InvalidOperationException(
                    $"moving the {description} of chapter {chapterId} back from {newPath} to {oldPath} did not produce the expected state."
                );
            }
        }
        else if (sourceExists && targetExists)
        {
            throw new InvalidOperationException(
                $"ambiguous rollback state for chapter {chapterId}: both the old ({oldPath}) and the new ({newPath}) {description} paths exist."
            );
        }
        // Source exists and target does not: nothing to reverse. Both missing: the backup restore
        // below recreates the file (or fails loudly when no backup exists).
    }

    /// <summary>
    ///     Restores one side (original or upscaled twin) of a chapter from its backup. The restore
    ///     runs whenever a backup exists; the bytes at the destination are overwritten only when
    ///     they match the backup, match the recorded rewritten fingerprint, or a rewrite intent was
    ///     durably recorded before the mutation (the file may then carry rewrite bytes that were
    ///     never fingerprinted because the crash landed in between). Unknown bytes without a
    ///     recorded intent fail closed.
    /// </summary>
    private async Task RestoreChapterBytesAsync(
        MangaRenameJournalRecord journal,
        MangaRenameJournalChapterEntry entry,
        bool upscaled
    )
    {
        string? destinationPath = upscaled ? entry.OldUpscaledFullPath : entry.OldOriginalFullPath;
        if (destinationPath is null)
        {
            return;
        }

        string? backupPath = upscaled ? entry.UpscaledBackupPath : entry.OriginalBackupPath;
        MangaRenameJournalFingerprint? backupFingerprint = upscaled
            ? entry.UpscaledBackupFingerprint
            : entry.OriginalBackupFingerprint;
        MangaRenameJournalFingerprint? rewrittenFingerprint = upscaled
            ? entry.UpscaledRewrittenFingerprint
            : entry.OriginalRewrittenFingerprint;
        string? root = upscaled ? journal.UpscaledRoot : journal.NotUpscaledRoot;
        bool rewriteIntentRecorded = upscaled
            ? entry.Actions.Contains(MangaRenameJournalAction.UpscaledMetadataRewriteStarted)
                || entry.Actions.Contains(MangaRenameJournalAction.UpscaledMetadataRewritten)
            : entry.Actions.Contains(MangaRenameJournalAction.MetadataRewriteStarted)
                || entry.Actions.Contains(MangaRenameJournalAction.MetadataRewritten);

        bool backupExists = !string.IsNullOrWhiteSpace(backupPath) && File.Exists(backupPath);
        if (!backupExists)
        {
            // The backup is gone (deleted by an earlier rollback pass that then crashed before
            // deleting the journal, or never completed). When the destination already carries the
            // recorded pre-rewrite bytes, the restore this pass would have performed already
            // happened — or the file was never mutated at all — so the rollback may continue,
            // regardless of any recorded mutation intent.
            if (FileMayExist(destinationPath))
            {
                MangaRenameJournalFingerprint? currentFingerprint =
                    await MangaRenameJournal.ComputeFingerprintAsync(
                        destinationPath,
                        CancellationToken.None
                    );
                if (MangaRenameJournal.FingerprintsMatch(backupFingerprint, currentFingerprint))
                {
                    return;
                }
            }

            if (rewriteIntentRecorded)
            {
                throw new InvalidOperationException(
                    $"the rename backup needed to restore the {(upscaled ? "upscaled twin of" : "original")} chapter {entry.ChapterId} is missing ({backupPath ?? "no backup path recorded"}) and the file at {destinationPath} does not carry the recorded pre-rewrite bytes, but a metadata rewrite of it was recorded; the original bytes cannot be verified or restored."
                );
            }

            // No proven mutation and no backup: the file must still sit at its recorded source
            // path with its recorded original bytes. Anything else is an unexplained state and
            // fails closed.
            if (!FileMayExist(destinationPath))
            {
                throw new InvalidOperationException(
                    $"the {(upscaled ? "upscaled twin of" : "original")} chapter {entry.ChapterId} is missing at {destinationPath} and no backup exists to restore it."
                );
            }

            throw new InvalidOperationException(
                $"the {(upscaled ? "upscaled twin of" : "original")} chapter {entry.ChapterId} at {destinationPath} carries bytes that do not match the recorded pre-rewrite fingerprint, no backup exists to verify or restore it, and no mutation intent was recorded; the rollback state is ambiguous."
            );
        }

        ValidateRollbackPath(destinationPath, root, "restore destination");
        ValidateRollbackPath(backupPath!, root, "backup source");
        await RestoreFromBackupAsync(
            destinationPath,
            backupPath!,
            backupFingerprint,
            rewrittenFingerprint,
            rewriteIntentRecorded
        );
    }

    /// <summary>
    ///     Proves the backup carries the recorded pre-rewrite bytes, then makes
    ///     <paramref name="destinationPath" /> carry exactly those bytes: overwriting a file that
    ///     still carries the recorded rewritten state (or, when a rewrite intent was durably
    ///     recorded, unknown bytes that may be unfingerprinted rewrite output), restoring a missing
    ///     file from the backup, or doing nothing when the destination already matches the backup.
    ///     The destination check runs FIRST: a destination that already carries the recorded
    ///     pre-rewrite bytes proves the restore already happened (or the file was never mutated —
    ///     e.g. a crash mid-backup-copy left a partial backup behind), so it succeeds regardless
    ///     of the backup's state. Any other content is ambiguous and throws. Every fingerprint is
    ///     computed with <see cref="CancellationToken.None" />: the rollback must not be abortable
    ///     by the very cancellation that triggered it.
    /// </summary>
    private async Task RestoreFromBackupAsync(
        string destinationPath,
        string backupPath,
        MangaRenameJournalFingerprint? backupFingerprint,
        MangaRenameJournalFingerprint? rewrittenFingerprint,
        bool allowUnknownOverwrite
    )
    {
        MangaRenameJournalFingerprint? currentFingerprint = File.Exists(destinationPath)
            ? await MangaRenameJournal.ComputeFingerprintAsync(
                destinationPath,
                CancellationToken.None
            )
            : null;

        if (
            currentFingerprint is not null
            && MangaRenameJournal.FingerprintsMatch(backupFingerprint, currentFingerprint)
        )
        {
            // The destination already carries the pre-rewrite bytes: nothing to restore, whatever
            // the backup carries (a partial backup from an interrupted copy must not fail this).
            return;
        }

        MangaRenameJournalFingerprint? actualBackupFingerprint =
            await MangaRenameJournal.ComputeFingerprintAsync(backupPath, CancellationToken.None);
        if (!MangaRenameJournal.FingerprintsMatch(backupFingerprint, actualBackupFingerprint))
        {
            throw new InvalidOperationException(
                $"the rename backup {backupPath} does not match its recorded fingerprint and the file at {destinationPath} does not carry the pre-rewrite bytes; refusing to restore unverified bytes over {destinationPath}."
            );
        }

        if (currentFingerprint is not null)
        {
            if (
                (
                    rewrittenFingerprint is not null
                    && MangaRenameJournal.FingerprintsMatch(
                        rewrittenFingerprint,
                        currentFingerprint
                    )
                ) || allowUnknownOverwrite
            )
            {
                File.Copy(backupPath, destinationPath, overwrite: true);
            }
            else
            {
                throw new InvalidOperationException(
                    $"the file at {destinationPath} carries bytes that are neither the backup nor the recorded rewritten state, and no rewrite intent was recorded for it; the rollback state is ambiguous."
                );
            }
        }
        else
        {
            EnsureParentDirectory(destinationPath);
            File.Copy(backupPath, destinationPath);
        }

        MangaRenameJournalFingerprint? restoredFingerprint =
            await MangaRenameJournal.ComputeFingerprintAsync(
                destinationPath,
                CancellationToken.None
            );
        if (!MangaRenameJournal.FingerprintsMatch(backupFingerprint, restoredFingerprint))
        {
            throw new InvalidOperationException(
                $"the file restored at {destinationPath} does not match the backup fingerprint."
            );
        }
    }

    private bool FileMayExist(string path) => fileSystem.FileExists(path) || File.Exists(path);

    private static void ValidateRollbackPath(string path, string? root, string description)
    {
        if (
            string.IsNullOrWhiteSpace(root)
            || !PhysicalPathResolver.TryNormalizeFullPath(root, out string normalizedRoot)
            || !PhysicalPathResolver.TryNormalizeFullPath(path, out string normalizedPath)
            || !ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, normalizedRoot)
        )
        {
            throw new InvalidOperationException(
                $"the rollback path '{path}' ({description}) is not strictly inside its recorded library root; refusing to move unvalidated bytes."
            );
        }
    }

    private static void EnsureParentDirectory(string filePath)
    {
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
