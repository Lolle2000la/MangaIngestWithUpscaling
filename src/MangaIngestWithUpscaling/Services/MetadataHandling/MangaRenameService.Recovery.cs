using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

public partial class MangaRenameService
{
    /// <inheritdoc />
    public async Task RecoverPendingJournalsAsync(CancellationToken cancellationToken = default)
    {
        MangaRenameRecoveryResult result = await RecoverCoreAsync(
            libraryId: null,
            cancellationToken
        );
        LastRecoveryResult = result;
        ThrowIfRecoveryNeedsAttention(result);
    }

    /// <inheritdoc />
    public async Task RecoverLibraryAsync(
        int libraryId,
        CancellationToken cancellationToken = default
    )
    {
        MangaRenameRecoveryResult result = await RecoverCoreAsync(libraryId, cancellationToken);
        LastRecoveryResult = result;
        ThrowIfRecoveryNeedsAttention(result);
    }

    /// <summary>
    ///     Fail-closed gate for the public recovery methods: journals that could not be resolved
    ///     safely are surfaced loudly and abort the caller (startup) instead of being swallowed.
    /// </summary>
    private void ThrowIfRecoveryNeedsAttention(MangaRenameRecoveryResult result)
    {
        if (!result.NeedsAttention)
        {
            return;
        }

        string details = string.Join(
            "; ",
            result.Failures.Select(f =>
                $"operation '{f.OperationId}' ({f.JournalPath}): {f.Reason}"
            )
        );
        logger.LogCritical(
            "Manga rename journal recovery could not resolve {Count} journal(s): {Details}. The unresolved journals, their backups and the affected library state were left untouched; the application must not run on top of ambiguous rename state.",
            result.Failures.Count,
            details
        );
        throw new InvalidOperationException(
            $"Manga rename journal recovery left unresolved state: {details}"
        );
    }

    /// <summary>
    ///     Enumerates rename journals fresh from the database across all (or one) libraries'
    ///     configured roots and recovers each one under that library's mutation gate. The journal
    ///     phase is never trusted alone: the live database witnesses whether the rename committed.
    ///     Per-journal failures are collected into the result instead of aborting the pass, so one
    ///     ambiguous journal cannot hide the state of the others.
    /// </summary>
    private async Task<MangaRenameRecoveryResult> RecoverCoreAsync(
        int? libraryId,
        CancellationToken cancellationToken
    )
    {
        var completedOperationIds = new List<string>();
        var rolledBackRequestedOperationIds = new List<string>();
        var rolledBackForRetryOperationIds = new List<string>();
        var failures = new List<MangaRenameRecoveryFailure>();
        var skippedJournalPaths = new List<string>();

        await using ApplicationDbContext context = CreateFreshDbContext();
        IQueryable<Library> libraryQuery = context.Libraries.AsNoTracking();
        if (libraryId.HasValue)
        {
            libraryQuery = libraryQuery.Where(l => l.Id == libraryId.Value);
        }

        List<Library> libraries = await libraryQuery.ToListAsync(cancellationToken);
        if (libraryId.HasValue && libraries.Count == 0)
        {
            // The library row is gone, so its former roots are unknown and any journal that lived
            // there cannot be located. Surface it instead of pretending the state is clean.
            logger.LogWarning(
                "Library {LibraryId} no longer exists; any rename journals under its former roots cannot be located and were left untouched.",
                libraryId.Value
            );
        }

        foreach (Library library in libraries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string notUpscaledRoot = library.NotUpscaledLibraryPath;
            if (string.IsNullOrWhiteSpace(notUpscaledRoot))
            {
                continue;
            }

            IReadOnlyList<string> journalFiles = MangaRenameJournal.EnumerateJournalFiles(
                notUpscaledRoot
            );
            if (journalFiles.Count == 0)
            {
                continue;
            }

            string? upscaledRoot = string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                ? null
                : library.UpscaledLibraryPath;
            string[] libraryRoots = BuildLibraryRoots(library);

            // Acquire the library gate once per library that carries journals: recovery moves and
            // restores files, so it runs under the same held-gate protocol as a live rename.
            LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
                libraryRoots,
                snapshot: null,
                freshOriginalsLoader: token => LoadFreshOriginalArchiveIndexAsync(library, token),
                logger,
                cancellationToken
            );
            if (session is null)
            {
                foreach (string journalFile in journalFiles)
                {
                    failures.Add(
                        new MangaRenameRecoveryFailure(
                            ExtractOperationIdFromJournalPath(journalFile),
                            journalFile,
                            "the library mutation gate could not be acquired or a fresh complete original archive index could not be validated under it"
                        )
                    );
                }

                continue;
            }

            await using (session)
            {
                foreach (string journalPath in journalFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(
                        journalPath,
                        cancellationToken
                    );
                    if (
                        read.Status is not MangaRenameJournalReadStatus.Valid
                        || read.Record is null
                    )
                    {
                        // A malformed or foreign journal cannot be interpreted safely: refuse to
                        // complete it, leave it untouched and surface it as a warning.
                        logger.LogWarning(
                            "Refusing to interpret rename journal '{JournalPath}': {Error}. It was left untouched.",
                            journalPath,
                            read.Error ?? read.Status.ToString()
                        );
                        skippedJournalPaths.Add(journalPath);
                        continue;
                    }

                    try
                    {
                        await RecoverOneJournalAsync(
                            journalPath,
                            read.Record,
                            library,
                            notUpscaledRoot,
                            upscaledRoot,
                            libraryRoots,
                            session,
                            completedOperationIds,
                            rolledBackRequestedOperationIds,
                            rolledBackForRetryOperationIds,
                            failures,
                            cancellationToken
                        );
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger.LogCritical(
                            ex,
                            "Recovery of rename journal '{JournalPath}' failed; the journal and its backups were left untouched.",
                            journalPath
                        );
                        failures.Add(
                            new MangaRenameRecoveryFailure(
                                read.Record.OperationId,
                                journalPath,
                                ex.Message
                            )
                        );
                    }
                }
            }
        }

        if (
            completedOperationIds.Count > 0
            || rolledBackRequestedOperationIds.Count > 0
            || rolledBackForRetryOperationIds.Count > 0
            || failures.Count > 0
        )
        {
            logger.LogInformation(
                "Manga rename journal recovery finished: {Completed} committed journal(s) finalized, {RolledBackRequested} cancelled-operation journal(s) rolled back, {RolledBackRetry} interrupted journal(s) rolled back for retry, {Failed} unresolved.",
                completedOperationIds.Count,
                rolledBackRequestedOperationIds.Count,
                rolledBackForRetryOperationIds.Count,
                failures.Count
            );
        }

        return new MangaRenameRecoveryResult
        {
            CompletedOperationIds = completedOperationIds,
            RolledBackRequestedOperationIds = rolledBackRequestedOperationIds,
            RolledBackForRetryOperationIds = rolledBackForRetryOperationIds,
            Failures = failures,
            SkippedJournalPaths = skippedJournalPaths,
        };
    }

    /// <summary>
    ///     Recovers one journal for one library. The database is consulted as the commit witness:
    ///     the target title on the manga row is the atomic marker of the committed transaction.
    ///     Committed journals roll forward (deterministic cleanup), pre-commit journals roll back,
    ///     and every state that cannot be proven (deleted manga, unexpected title, rollback
    ///     requested against a committed database, changed roots) fails closed and is left
    ///     untouched.
    /// </summary>
    private async Task RecoverOneJournalAsync(
        string journalPath,
        MangaRenameJournalRecord journal,
        Library library,
        string notUpscaledRoot,
        string? upscaledRoot,
        string[] libraryRoots,
        LibraryMutationSession session,
        List<string> completedOperationIds,
        List<string> rolledBackRequestedOperationIds,
        List<string> rolledBackForRetryOperationIds,
        List<MangaRenameRecoveryFailure> failures,
        CancellationToken cancellationToken
    )
    {
        if (
            !string.Equals(journal.NotUpscaledRoot, notUpscaledRoot, StringComparison.Ordinal)
            || !string.Equals(
                journal.UpscaledRoot ?? string.Empty,
                upscaledRoot ?? string.Empty,
                StringComparison.Ordinal
            )
        )
        {
            failures.Add(
                new MangaRenameRecoveryFailure(
                    journal.OperationId,
                    journalPath,
                    $"the library roots changed since the journal was written (journal: '{journal.NotUpscaledRoot}'/'{journal.UpscaledRoot ?? "-"}', library: '{notUpscaledRoot}'/'{upscaledRoot ?? "-"}')"
                )
            );
            return;
        }

        // Even with matching roots, every path the journal references must lie strictly inside them.
        // A foreign or corrupt journal naming a path outside the configured roots is refused before
        // any file is touched.
        try
        {
            MangaRenameJournal.ValidateEntryContainment(journal, notUpscaledRoot, upscaledRoot);
        }
        catch (InvalidOperationException ex)
        {
            failures.Add(
                new MangaRenameRecoveryFailure(journal.OperationId, journalPath, ex.Message)
            );
            return;
        }

        await using ApplicationDbContext witnessContext = CreateFreshDbContext();
        Manga? manga = await witnessContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == journal.MangaId, cancellationToken);
        if (manga is null)
        {
            failures.Add(
                new MangaRenameRecoveryFailure(
                    journal.OperationId,
                    journalPath,
                    $"manga {journal.MangaId} was deleted; the journal's rename state is ambiguous"
                )
            );
            return;
        }

        bool committed = string.Equals(
            manga.PrimaryTitle,
            journal.TargetTitle,
            StringComparison.Ordinal
        );
        bool preCommit = string.Equals(
            manga.PrimaryTitle,
            journal.OldTitle,
            StringComparison.Ordinal
        );
        if (!committed && !preCommit)
        {
            failures.Add(
                new MangaRenameRecoveryFailure(
                    journal.OperationId,
                    journalPath,
                    $"the manga title is '{manga.PrimaryTitle}', which is neither the journal's old title '{journal.OldTitle}' nor its target '{journal.TargetTitle}'"
                )
            );
            return;
        }

        if (journal.RollbackRequested)
        {
            if (committed)
            {
                failures.Add(
                    new MangaRenameRecoveryFailure(
                        journal.OperationId,
                        journalPath,
                        "the journal requested a rollback but the database shows the rename committed; the states are contradictory"
                    )
                );
                return;
            }

            bool rolledBack = await RollbackAsync(journalPath, journal, session, libraryRoots);
            if (!rolledBack)
            {
                failures.Add(
                    new MangaRenameRecoveryFailure(
                        journal.OperationId,
                        journalPath,
                        "the requested rollback could not be completed"
                    )
                );
                return;
            }

            // The user had cancelled this operation: record it as a requested rollback so the
            // startup reconciliation cancels the stranded task instead of re-running the rename.
            rolledBackRequestedOperationIds.Add(journal.OperationId);
            return;
        }

        if (committed)
        {
            // Roll forward: the files are already at their committed locations; complete the
            // deterministic cleanup (backups, empty source directories, journal).
            await FinalizeCommittedRenameAsync(
                journalPath,
                journal,
                session,
                libraryRoots,
                cancellationToken
            );
            completedOperationIds.Add(journal.OperationId);
            return;
        }

        // Pre-commit with no rollback request: the operation was merely interrupted (not cancelled
        // by the user). Finish the rollback so the restored state is clean, then record it as a
        // for-retry rollback so the startup reconciliation requeues the stranded task and a replay
        // renames again from the restored state.
        bool preCommitRolledBack = await RollbackAsync(journalPath, journal, session, libraryRoots);
        if (!preCommitRolledBack)
        {
            failures.Add(
                new MangaRenameRecoveryFailure(
                    journal.OperationId,
                    journalPath,
                    "the pre-commit rollback could not be completed"
                )
            );
            return;
        }

        rolledBackForRetryOperationIds.Add(journal.OperationId);
    }

    private static string ExtractOperationIdFromJournalPath(string journalPath)
    {
        string name = Path.GetFileName(journalPath);
        if (
            name.StartsWith(MangaRenameJournal.JournalFilePrefix, StringComparison.Ordinal)
            && name.EndsWith(".json", StringComparison.Ordinal)
        )
        {
            return name[MangaRenameJournal.JournalFilePrefix.Length..^".json".Length];
        }

        return name;
    }
}
