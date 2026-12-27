using System.Data;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

public partial class MangaRenameService
{
    /// <summary>
    ///     What a fresh-context re-witness of the database after a failed commit proves.
    /// </summary>
    private enum RenameCommitWitness
    {
        /// <summary>The database shows the rename fully committed (target title + new chapter paths).</summary>
        Committed,

        /// <summary>The database clearly shows the pre-commit state (old title + old chapter paths).</summary>
        PreCommit,

        /// <summary>
        ///     The outcome cannot be proven either way (mixed state, unreadable database): the
        ///     caller must fail closed and preserve the journal and backups.
        /// </summary>
        Ambiguous,
    }

    /// <summary>
    ///     Commits the title/relative-path change in one Serializable transaction on a fresh
    ///     context, revalidating every pre-flight invariant inside the transaction. The commit
    ///     uses <see cref="CancellationToken.None" />: the non-cancellable phase was already won,
    ///     so a shutdown can no longer abort half of it.
    ///     <para>
    ///         A failure before the transaction starts (or at its start) leaves the database
    ///         untouched, so the filesystem is rolled back deterministically. A failure inside the
    ///         transaction is uncertain: the transaction is rolled back, then a fresh context
    ///         re-witnesses the database. Only a clearly-pre-commit witness rolls the filesystem
    ///         back; a committed witness finalizes forward; an ambiguous witness fails closed
    ///         preserving the journal and backups. A failed filesystem rollback preserves the
    ///         journal and backups and throws loudly instead of reporting success.
    ///     </para>
    /// </summary>
    private async Task RunCommitPhaseAsync(
        RenameOperationContext operation,
        CancellationToken cancellationToken
    )
    {
        MangaRenameJournalRecord journal = operation.Journal;

        // Persist the Committing phase BEFORE the database transaction starts: a crash anywhere
        // inside the transaction leaves a journal recovery can witness against the database. The
        // write is durability-critical, so it uses CancellationToken.None; a failure here happens
        // while the database is still untouched, so the filesystem rollback is deterministic.
        journal.Phase = MangaRenameJournalPhase.Committing;
        try
        {
            await MangaRenameJournal.WriteAsync(
                operation.JournalPath,
                journal,
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            await RollbackFilesystemAfterCommitFailureAsync(
                operation,
                "the Committing journal write failed",
                ex
            );
        }

        // The committed title/relative-path rows are the first library graph mutation of this
        // rename epoch; mark it while the gate is still held.
        operation.Session.MarkMutationStarting();

        await using ApplicationDbContext writeContext = CreateFreshDbContext();
        IDbContextTransaction transaction;
        try
        {
            transaction = await writeContext.Database.BeginTransactionAsync(
                IsolationLevel.Serializable,
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            // The transaction never started: the database is untouched, so the filesystem rollback
            // is deterministic. RollbackFilesystemAfterCommitFailureAsync always throws.
            await RollbackFilesystemAfterCommitFailureAsync(
                operation,
                "starting the commit transaction failed",
                ex
            );
            return;
        }

        await using (transaction)
        {
            try
            {
                Manga? committedManga = await writeContext
                    .MangaSeries.Include(m => m.Library)
                    .Include(m => m.OtherTitles)
                    .Include(m => m.Chapters)
                    .FirstOrDefaultAsync(m => m.Id == operation.MangaId, cancellationToken);
                if (committedManga is null)
                {
                    throw new InvalidOperationException(
                        $"Manga {operation.MangaId} no longer exists when the rename transaction started; nothing was changed."
                    );
                }

                // Revalidate the pre-flight invariants inside the Serializable transaction: the old
                // title, the library, the roots, the chapter rows and the absence of a collision or a
                // deletion marker must all still hold at commit time.
                if (
                    !string.Equals(
                        committedManga.PrimaryTitle,
                        journal.OldTitle,
                        StringComparison.Ordinal
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to commit rename operation {operation.OperationId}: the stored title is '{committedManga.PrimaryTitle}' but the journal expected '{journal.OldTitle}'. No further changes were made."
                    );
                }

                if (committedManga.LibraryId != journal.LibraryId)
                {
                    throw new InvalidOperationException(
                        $"Refusing to commit rename operation {operation.OperationId}: the manga moved to library {committedManga.LibraryId} but the journal recorded library {journal.LibraryId}. No further changes were made."
                    );
                }

                if (
                    !string.Equals(
                        committedManga.Library.NotUpscaledLibraryPath,
                        journal.NotUpscaledRoot,
                        StringComparison.Ordinal
                    )
                    || !string.Equals(
                        committedManga.Library.UpscaledLibraryPath ?? string.Empty,
                        journal.UpscaledRoot ?? string.Empty,
                        StringComparison.Ordinal
                    )
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to commit rename operation {operation.OperationId}: the library roots changed since the journal was written. No further changes were made."
                    );
                }

                bool titleCollision = await writeContext.MangaSeries.AnyAsync(
                    m =>
                        m.Id != operation.MangaId
                        && (
                            m.PrimaryTitle == operation.TargetTitle
                            || m.OtherTitles.Any(t => t.Title == operation.TargetTitle)
                        ),
                    cancellationToken
                );
                if (titleCollision)
                {
                    throw new InvalidOperationException(
                        $"Refusing to commit rename operation {operation.OperationId}: another manga now uses the title '{operation.TargetTitle}'. No further changes were made."
                    );
                }

                List<int> journalChapterIds = journal.Chapters.Select(c => c.ChapterId).ToList();
                bool deletionMarker = await writeContext
                    .DeletionMarkers.AsNoTracking()
                    .AnyAsync(
                        m =>
                            m.MangaId == operation.MangaId
                            || (
                                m.ChapterId != null && journalChapterIds.Contains(m.ChapterId.Value)
                            ),
                        cancellationToken
                    );
                if (deletionMarker)
                {
                    throw new InvalidOperationException(
                        $"Refusing to commit rename operation {operation.OperationId}: a deletion marker now covers the manga or one of its chapters. No further changes were made."
                    );
                }

                Dictionary<int, Chapter> chaptersById = committedManga.Chapters.ToDictionary(c =>
                    c.Id
                );
                foreach (MangaRenameJournalChapterEntry entry in journal.Chapters)
                {
                    if (!chaptersById.TryGetValue(entry.ChapterId, out Chapter? chapterRow))
                    {
                        throw new InvalidOperationException(
                            $"Refusing to commit rename operation {operation.OperationId}: chapter {entry.ChapterId} no longer exists. No further changes were made."
                        );
                    }

                    if (
                        !string.Equals(
                            chapterRow.RelativePath,
                            entry.OldRelativePath,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to commit rename operation {operation.OperationId}: chapter {entry.ChapterId} relative path changed from '{entry.OldRelativePath}' to '{chapterRow.RelativePath}' since pre-flight. No further changes were made."
                        );
                    }

                    // Update the relative path ONLY for chapters whose files were moved: every plan
                    // entry is a chapter whose original reached the new path (a missing source was
                    // skipped at pre-flight and never entered the plan).
                    chapterRow.RelativePath = entry.NewRelativePath;
                }

                committedManga.ChangePrimaryTitle(
                    operation.TargetTitle,
                    operation.AddOldTitleToOtherTitles
                );

                // The commit is the non-cancellable point: the phase was already won, so neither the
                // save nor the commit may be aborted by a token.
                await writeContext.SaveChangesAsync(CancellationToken.None);
                if (
                    MangaRenameTestSeams.CommitFault
                    is Func<MangaRenameCommitFaultContext, Task> commitFault
                )
                {
                    await commitFault(
                        new MangaRenameCommitFaultContext(writeContext, transaction, operation)
                    );
                }

                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception rollbackEx)
                {
                    // A rollback failure must not mask the original failure that triggered this
                    // catch, and the witness below decides the real outcome.
                    logger.LogWarning(
                        rollbackEx,
                        "Failed to roll back the database transaction for rename operation {OperationId}; the original failure is preserved.",
                        operation.OperationId
                    );
                }

                // An exception during the commit is an UNCERTAIN outcome: the commit may have
                // reached the database even though the call threw (a dropped connection mid-commit
                // is the classic case). Re-witness the database in a fresh context before touching
                // the filesystem again — rolling files back over a committed database would
                // destroy the committed state.
                RenameCommitWitness witness = await WitnessCommitStateAsync(operation);
                switch (witness)
                {
                    case RenameCommitWitness.Committed:
                        // The database shows the rename committed: treat the exception as a
                        // post-commit transport failure and finalize forward. The journal phase on
                        // disk is stale, but recovery witnesses the commit from the database.
                        logger.LogCritical(
                            ex,
                            "The database commit for rename operation {OperationId} raised an exception, but a fresh-context witness shows the rename committed; finalizing forward instead of rolling back.",
                            operation.OperationId
                        );
                        break;

                    case RenameCommitWitness.PreCommit:
                        // The database clearly shows the pre-commit state: the commit did not
                        // reach it, so roll the filesystem back too so no partial rename survives.
                        bool rolledBack = await RollbackAsync(
                            operation.JournalPath,
                            journal,
                            operation.Session,
                            operation.LibraryRoots
                        );
                        if (!rolledBack)
                        {
                            logger.LogCritical(
                                ex,
                                "The database commit failed AND the filesystem rollback failed for rename operation {OperationId}; the journal '{JournalPath}' and its backups were preserved.",
                                operation.OperationId,
                                operation.JournalPath
                            );
                            throw new InvalidOperationException(
                                $"Rename operation {operation.OperationId} failed at the database commit and the filesystem rollback did not complete; the journal '{operation.JournalPath}' and its backups were preserved; manual recovery is required.",
                                ex
                            );
                        }

                        logger.LogError(
                            ex,
                            "The database commit failed for rename operation {OperationId}; the database witness confirmed the pre-commit state and the filesystem was rolled back.",
                            operation.OperationId
                        );
                        throw new InvalidOperationException(
                            $"Rename operation {operation.OperationId} failed at the database commit; the filesystem was rolled back and no partial rename survives.",
                            ex
                        );

                    case RenameCommitWitness.Ambiguous:
                    default:
                        // Fail closed: the outcome cannot be proven, so neither rolling the
                        // filesystem back (which could destroy a committed rename) nor finalizing
                        // forward (which could orphan uncommitted files) is safe. Preserve the
                        // journal and backups for a later recovery pass and throw loudly.
                        logger.LogCritical(
                            ex,
                            "The database commit for rename operation {OperationId} failed and a fresh-context witness could not prove whether it committed or not; the journal '{JournalPath}' and its backups were preserved without touching the filesystem.",
                            operation.OperationId,
                            operation.JournalPath
                        );
                        throw new InvalidOperationException(
                            $"Rename operation {operation.OperationId} failed at the database commit and its outcome is ambiguous (the database could not be witnessed); the journal '{operation.JournalPath}' and its backups were preserved; manual recovery is required.",
                            ex
                        );
                }
            }
        }

        // The commit succeeded (or was witnessed as committed despite an exception): record it,
        // then finalize idempotently under the still-held gate.
        journal.Phase = MangaRenameJournalPhase.DbCommitted;
        try
        {
            await MangaRenameJournal.WriteAsync(
                operation.JournalPath,
                journal,
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            // The database is committed; a stale journal phase is recoverable because recovery
            // witnesses the commit from the database, never from the phase alone.
            logger.LogCritical(
                ex,
                "Could not persist the DbCommitted phase for rename journal '{JournalPath}' after a successful commit; recovery will witness the commit from the database.",
                operation.JournalPath
            );
        }

        await FinalizeCommittedRenameAsync(
            operation.JournalPath,
            journal,
            operation.Session,
            operation.LibraryRoots,
            CancellationToken.None
        );

        operation.Progress.Current = operation.Progress.Total;
        operation.Progress.Phase = "Completed";
    }

    /// <summary>
    ///     Re-witnesses the database in a fresh context after a failed commit: the committed
    ///     state is proven by the target title on the manga row together with every journal
    ///     chapter row carrying its new relative path; the pre-commit state is proven by the old
    ///     title together with every chapter row still carrying its old relative path. Anything
    ///     else — a mixed state, a missing manga, an unreadable database — is <see
    ///     cref="RenameCommitWitness.Ambiguous" />. Never throws.
    /// </summary>
    private async Task<RenameCommitWitness> WitnessCommitStateAsync(
        RenameOperationContext operation
    )
    {
        try
        {
            await using ApplicationDbContext witnessContext = CreateFreshDbContext();
            Manga? witnessManga = await witnessContext
                .MangaSeries.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == operation.MangaId, CancellationToken.None);
            if (witnessManga is null)
            {
                return RenameCommitWitness.Ambiguous;
            }

            MangaRenameJournalRecord journal = operation.Journal;
            bool titleCommitted = string.Equals(
                witnessManga.PrimaryTitle,
                operation.TargetTitle,
                StringComparison.Ordinal
            );
            bool titlePreCommit = string.Equals(
                witnessManga.PrimaryTitle,
                journal.OldTitle,
                StringComparison.Ordinal
            );
            if (!titleCommitted && !titlePreCommit)
            {
                return RenameCommitWitness.Ambiguous;
            }

            Dictionary<int, string> pathsByChapterId = await witnessContext
                .Chapters.AsNoTracking()
                .Where(c => c.MangaId == operation.MangaId)
                .ToDictionaryAsync(c => c.Id, c => c.RelativePath, CancellationToken.None);

            foreach (MangaRenameJournalChapterEntry entry in journal.Chapters)
            {
                string expectedPath = titleCommitted
                    ? entry.NewRelativePath
                    : entry.OldRelativePath;
                if (
                    !pathsByChapterId.TryGetValue(entry.ChapterId, out string? actualPath)
                    || !string.Equals(actualPath, expectedPath, StringComparison.Ordinal)
                )
                {
                    return RenameCommitWitness.Ambiguous;
                }
            }

            return titleCommitted ? RenameCommitWitness.Committed : RenameCommitWitness.PreCommit;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not witness the database state after a failed commit for rename operation {OperationId}; treating the outcome as ambiguous.",
                operation.OperationId
            );
            return RenameCommitWitness.Ambiguous;
        }
    }

    /// <summary>
    ///     Handles a commit-phase failure that happened before (or at) the transaction start, while
    ///     the database is still untouched: the filesystem rollback is deterministic, so it runs
    ///     unconditionally and the original exception is never reported as a clean outcome. Always
    ///     throws — either a loud "rolled back" error or a louder "rollback failed, artifacts
    ///     preserved" error.
    /// </summary>
    private async Task RollbackFilesystemAfterCommitFailureAsync(
        RenameOperationContext operation,
        string reason,
        Exception failure
    )
    {
        bool rolledBack = await RollbackAsync(
            operation.JournalPath,
            operation.Journal,
            operation.Session,
            operation.LibraryRoots
        );
        if (!rolledBack)
        {
            logger.LogCritical(
                failure,
                "Rename operation {OperationId} failed before its database commit ({Reason}) AND the filesystem rollback failed; the journal '{JournalPath}' and its backups were preserved.",
                operation.OperationId,
                reason,
                operation.JournalPath
            );
            throw new InvalidOperationException(
                $"Rename operation {operation.OperationId} failed before its database commit ({reason}) and the filesystem rollback did not complete; the journal '{operation.JournalPath}' and its backups were preserved; manual recovery is required.",
                failure
            );
        }

        logger.LogError(
            failure,
            "Rename operation {OperationId} failed before its database commit ({Reason}); the filesystem was rolled back.",
            operation.OperationId,
            reason
        );
        throw new InvalidOperationException(
            $"Rename operation {operation.OperationId} failed before its database commit ({reason}); the filesystem was rolled back and no partial rename survives.",
            failure
        );
    }

    /// <summary>
    ///     Idempotent post-commit finalization: record the cleanup phase, delete the backups,
    ///     remove only the empty source directories (walking upward under the protected roots),
    ///     and delete the journal. Runs under the still-held library gate so no other mutation
    ///     interleaves with the cleanup. A backup whose path fails containment, or that cannot be
    ///     deleted, keeps the journal (a later recovery pass can retry the finalization) instead of
    ///     leaking an invisible backup artifact.
    /// </summary>
    private async Task FinalizeCommittedRenameAsync(
        string journalPath,
        MangaRenameJournalRecord journal,
        LibraryMutationSession session,
        string[] libraryRoots,
        CancellationToken cancellationToken
    )
    {
        // Record the cleanup start before deleting anything.
        journal.Phase = MangaRenameJournalPhase.Cleanup;
        try
        {
            await MangaRenameJournal.WriteAsync(journalPath, journal, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not record the cleanup phase for rename journal '{JournalPath}'; continuing the finalization.",
                journalPath
            );
        }

        // Prove every backup path lies strictly inside the roots this journal was written against
        // BEFORE touching it, and track delete failures: a backup that cannot be deleted must keep
        // the journal so a later recovery pass can retry, instead of leaking an invisible artifact.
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
                    "Finalization of rename operation {OperationId} refused to delete a backup outside the configured library roots; the journal '{JournalPath}' was preserved.",
                    journal.OperationId,
                    journalPath
                );
                throw new InvalidOperationException(
                    $"Rename operation {journal.OperationId} committed, but finalization refused to delete a backup outside the configured library roots; the journal '{journalPath}' was preserved; manual recovery is required.",
                    ex
                );
            }
        }

        bool allBackupsDeleted = true;
        foreach (MangaRenameJournalChapterEntry entry in journal.Chapters)
        {
            allBackupsDeleted &= MangaRenameJournal.TryDeleteBackup(
                entry.OriginalBackupPath,
                logger,
                journal.OperationId
            );
            allBackupsDeleted &= MangaRenameJournal.TryDeleteBackup(
                entry.UpscaledBackupPath,
                logger,
                journal.OperationId
            );
        }

        // Clean up only the directories the moves emptied (walking upward), never a recursive
        // sweep of the library tree, which could delete unrelated empty directories.
        foreach (MangaRenameJournalChapterEntry entry in journal.Chapters)
        {
            string? oldSourceDir = Path.GetDirectoryName(entry.OldOriginalFullPath);
            if (oldSourceDir is not null)
            {
                EmptyDirectoryCleanup.DeleteEmptyParents(
                    oldSourceDir,
                    logger,
                    libraryRoots,
                    session.MarkMutationStarting
                );
            }

            if (entry.OldUpscaledFullPath is not null)
            {
                string? upscaledSourceDir = Path.GetDirectoryName(entry.OldUpscaledFullPath);
                if (
                    upscaledSourceDir is not null
                    && (
                        oldSourceDir is null
                        || !ArchiveFileSafety.PathsAreExactlyEqual(upscaledSourceDir, oldSourceDir)
                    )
                )
                {
                    EmptyDirectoryCleanup.DeleteEmptyParents(
                        upscaledSourceDir,
                        logger,
                        libraryRoots,
                        session.MarkMutationStarting
                    );
                }
            }
        }

        if (!allBackupsDeleted)
        {
            // The database is committed, so this is a cleanup failure, not a rename failure. Keep
            // the journal (witness: committed) so a later recovery pass can retry deleting the
            // leftover backups instead of stranding them invisibly.
            logger.LogCritical(
                "At least one backup of rename operation {OperationId} could not be deleted during finalization; the journal '{JournalPath}' was preserved so a later recovery pass can retry the cleanup.",
                journal.OperationId,
                journalPath
            );
            throw new InvalidOperationException(
                $"Rename operation {journal.OperationId} committed, but at least one of its backups could not be deleted; the journal '{journalPath}' was preserved; a retry of the finalization (or recovery) will complete the cleanup."
            );
        }

        try
        {
            MangaRenameJournal.Delete(journalPath);
        }
        catch (Exception ex)
        {
            // Post-commit: the database is the source of truth and already committed. A journal
            // that cannot be deleted is cleaned up by a later recovery pass (witness: committed).
            logger.LogError(
                ex,
                "Could not delete rename journal '{JournalPath}' after a committed rename; a later recovery pass will complete the cleanup.",
                journalPath
            );
        }

        journal.Phase = MangaRenameJournalPhase.Completed;
    }
}
