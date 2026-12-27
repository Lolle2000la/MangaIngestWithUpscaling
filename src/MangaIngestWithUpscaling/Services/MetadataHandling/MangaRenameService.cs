using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
///     Journaled whole-manga rename implementation. The durable journal
///     (<see cref="MangaRenameJournal" />) is written before the first filesystem mutation, every
///     significant action is persisted atomically, and the database title/relative-path change is
///     committed in one Serializable transaction only after the non-cancellable phase is won. An
///     interrupted rename is recovered by re-witnessing the commit from the live database — never
///     from the journal phase alone — and then rolling forward or back.
/// </summary>
[RegisterScoped]
public partial class MangaRenameService(
    ILogger<MangaRenameService> logger,
    IFileSystem fileSystem,
    IMetadataHandlingService metadataHandling,
    ITaskLockService taskLockService,
    IDbContextFactory<ApplicationDbContext> dbContextFactory
) : IMangaRenameService
{
    /// <summary>
    ///     Outcome of the most recent recovery pass on this instance. The startup hosted service
    ///     reads it (through the concrete type) to decide which stranded Processing rename tasks
    ///     to cancel versus requeue.
    /// </summary>
    internal MangaRenameRecoveryResult LastRecoveryResult { get; private set; } =
        MangaRenameRecoveryResult.Empty;

    private ApplicationDbContext CreateFreshDbContext() => dbContextFactory.CreateDbContext();

    /// <inheritdoc />
    public async Task ExecuteAsync(
        int mangaId,
        string targetTitle,
        bool addOldTitleToOtherTitles,
        string operationId,
        ProgressInfo progress,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (string.IsNullOrWhiteSpace(targetTitle))
        {
            throw new ArgumentException("the target title must not be empty", nameof(targetTitle));
        }

        if (!MangaRenameJournal.IsValidOperationId(operationId))
        {
            throw new ArgumentException(
                $"operation id '{operationId}' is not a valid rename operation id",
                nameof(operationId)
            );
        }

        progress.Total = 0;
        progress.Current = 0;
        progress.Phase = "Preparing";

        // Reject when another active task is already mutating this manga. The current task is
        // excluded through the task execution context, so a retried task never locks itself out.
        await taskLockService.EnsureCanExecuteMangaMutationAsync(
            [mangaId],
            null,
            cancellationToken
        );

        // 1. Fresh-load the manga, library and chapters, and validate the roots fail-closed.
        await using ApplicationDbContext loadContext = CreateFreshDbContext();
        Manga? manga = await loadContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .Include(m => m.OtherTitles)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
        if (manga is null)
        {
            throw new InvalidOperationException(
                $"Manga {mangaId} no longer exists; refusing the rename. No files or database rows were changed."
            );
        }

        Library library = manga.Library;
        string notUpscaledRoot = library.NotUpscaledLibraryPath;
        string? upscaledRoot = string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
            ? null
            : library.UpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(notUpscaledRoot))
        {
            throw new InvalidOperationException(
                $"Library {library.Id} has no not-upscaled root configured; refusing to rename manga {mangaId} fail-closed. No files or database rows were changed."
            );
        }

        ArchiveDecision rootDecision = upscaledRoot is null
            ? new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                "the library has no upscaled root configured"
            )
            : await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                notUpscaledRoot,
                upscaledRoot,
                logger,
                cancellationToken
            );
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId} ({manga.PrimaryTitle}) to '{targetTitle}': {rootDecision.Reason}. No files or database rows were changed."
            );
        }

        string[] libraryRoots = BuildLibraryRoots(library);
        if (libraryRoots.Length == 0)
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId} ({manga.PrimaryTitle}) because the library has no configured root to synchronise library mutations for. No files or database rows were changed."
            );
        }

        // Refuse when a deletion marker covers this manga or any of its chapters.
        List<int> chapterIds = manga.Chapters.Select(c => c.Id).ToList();
        if (await HasDeletionMarkersAsync(mangaId, chapterIds, cancellationToken))
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId} ({manga.PrimaryTitle}) because a deletion marker covers it or one of its chapters. No files or database rows were changed."
            );
        }

        // 2. Wait for the library mutation gate and load the versioned original archive index once
        // under it (the same protocol the interactive rename uses).
        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            libraryRoots,
            snapshot: null,
            freshOriginalsLoader: token => LoadFreshOriginalArchiveIndexAsync(library, token),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId} ({manga.PrimaryTitle}) because the library mutation gate could not be acquired or a fresh complete original archive index could not be validated under it. No files or database rows were changed."
            );
        }

        await using LibraryMutationSession renameSession = session;

        // Reload the manga/chapter rows under the held gate: a rename that waited on the gate must
        // pre-flight the stored rows, never stale instances captured before the wait.
        await using ApplicationDbContext gatedContext = CreateFreshDbContext();
        Manga? gatedManga = await gatedContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.Library)
            .Include(m => m.OtherTitles)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
        if (gatedManga is null)
        {
            throw new InvalidOperationException(
                $"Manga {mangaId} no longer exists under the library mutation gate; refusing the rename. No files or database rows were changed."
            );
        }

        if (
            !string.Equals(
                gatedManga.Library.NotUpscaledLibraryPath,
                notUpscaledRoot,
                StringComparison.Ordinal
            )
            || !string.Equals(
                gatedManga.Library.UpscaledLibraryPath ?? string.Empty,
                upscaledRoot ?? string.Empty,
                StringComparison.Ordinal
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId} ({gatedManga.PrimaryTitle}) because its library roots changed while waiting for the library mutation gate. No files or database rows were changed."
            );
        }

        manga = gatedManga;

        // 3. A journal for this operation already exists: recover it before anything else.
        string journalPath = MangaRenameJournal.JournalPath(notUpscaledRoot, operationId);
        if (File.Exists(journalPath))
        {
            await RecoverExistingJournalAsync(
                journalPath,
                operationId,
                mangaId,
                notUpscaledRoot,
                upscaledRoot,
                renameSession,
                libraryRoots,
                progress,
                cancellationToken
            );
        }

        // 4. Collision recheck under fresh data: never auto-merge, refuse instead.
        await using ApplicationDbContext collisionContext = CreateFreshDbContext();
        bool titleCollision = await collisionContext.MangaSeries.AnyAsync(
            m =>
                m.Id != mangaId
                && (
                    m.PrimaryTitle == targetTitle || m.OtherTitles.Any(t => t.Title == targetTitle)
                ),
            cancellationToken
        );
        if (titleCollision)
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId} ({manga.PrimaryTitle}) to '{targetTitle}': another manga already uses that title. Merging is never performed automatically. No files or database rows were changed."
            );
        }

        if (string.Equals(manga.PrimaryTitle, targetTitle, StringComparison.Ordinal))
        {
            // Idempotent retry: the stored title is already the target, so an earlier attempt
            // committed and finalized. There is nothing left to rename.
            logger.LogInformation(
                "Manga {MangaId} already carries the target title '{TargetTitle}'; treating rename operation {OperationId} as a committed no-op.",
                mangaId,
                targetTitle,
                operationId
            );
            progress.Current = progress.Total;
            progress.Phase = "Completed";
            return;
        }

        var operation = new RenameOperationContext(
            mangaId,
            targetTitle,
            addOldTitleToOtherTitles,
            operationId,
            progress,
            manga,
            library,
            notUpscaledRoot,
            upscaledRoot,
            libraryRoots,
            manga.Chapters.OrderBy(c => c.Id).ToList(),
            renameSession,
            journalPath
        );

        progress.Phase = "Checking";

        // The working protected-original snapshot starts at the index loaded under the gate.
        operation.ProtectedOriginals.Index = renameSession.Index;

        // 5. Preflight every chapter under the held gate; any refusal aborts before the journal
        // is written, so a refused rename never touches the filesystem.
        List<MangaRenameJournalChapterEntry> plan = await BuildRenamePlanAsync(
            operation,
            cancellationToken
        );
        progress.Total = plan.Count;
        progress.Current = 0;

        // 6. Write the Prepared journal BEFORE any filesystem mutation (including backups).
        var journal = new MangaRenameJournalRecord
        {
            OperationId = operationId,
            MangaId = mangaId,
            LibraryId = library.Id,
            NotUpscaledRoot = notUpscaledRoot,
            UpscaledRoot = upscaledRoot,
            OldTitle = manga.PrimaryTitle,
            TargetTitle = targetTitle,
            AddOldTitleToOtherTitles = addOldTitleToOtherTitles,
            OldOtherTitles = manga.OtherTitles.Select(t => t.Title).ToList(),
            Chapters = plan,
            Phase = MangaRenameJournalPhase.Prepared,
        };

        // Cancellation is checked between steps, never inside the journal persistence: the Prepared
        // journal is the durability anchor for everything that follows, so once we start writing it
        // it must complete (CancellationToken.None).
        cancellationToken.ThrowIfCancellationRequested();
        await MangaRenameJournal.WriteAsync(journalPath, journal, CancellationToken.None);
        operation.Journal = journal;

        try
        {
            // 7. Backups, metadata rewrites and moves, each journaled atomically.
            await RunBackupPhaseAsync(operation, cancellationToken);
            await RunMetadataRewritePhaseAsync(operation, cancellationToken);
            await RunMovePhaseAsync(operation, cancellationToken);

            // 8. Win the non-cancellable phase immediately before the database commit. A cancel that
            // was requested before this point wins the race and the operation rolls back; one that
            // arrives after the phase is entered is refused so the commit always completes.
            cancellationToken.ThrowIfCancellationRequested();
            MangaRenameTestSeams.Hook?.Invoke("phase:Committing");
            progress.Phase = "Committing";
            if (!progress.TryEnterNonCancellablePhase())
            {
                throw new OperationCanceledException(
                    $"Rename operation {operationId} was cancelled before the database commit."
                );
            }
        }
        catch (Exception ex)
        {
            // Every pre-commit failure rolls the filesystem back before its exception escapes.
            // Exceptions after the commit are handled by the commit phase itself: the database is
            // committed there, so rolling files back would destroy the committed state.
            await RollbackAfterFailureAsync(operation, ex);
            throw;
        }

        // 9. Commit the title/relative-path change in one Serializable transaction, then finalize
        // idempotently under the still-held gate.
        await RunCommitPhaseAsync(operation, CancellationToken.None);
    }

    /// <summary>
    ///     Handles a journal that already exists when <see cref="ExecuteAsync" /> starts: a
    ///     requested rollback is completed (and the task ends cancelled), a witnessed-committed
    ///     journal is finalized, and an incomplete pre-commit journal is rolled back so the fresh
    ///     attempt below can proceed with the same stable operation id.
    /// </summary>
    private async Task RecoverExistingJournalAsync(
        string journalPath,
        string operationId,
        int mangaId,
        string notUpscaledRoot,
        string? upscaledRoot,
        LibraryMutationSession session,
        string[] libraryRoots,
        ProgressInfo progress,
        CancellationToken cancellationToken
    )
    {
        MangaRenameJournalReadResult read = await MangaRenameJournal.ReadAsync(
            journalPath,
            cancellationToken
        );
        if (read.Status is not MangaRenameJournalReadStatus.Valid || read.Record is null)
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId}: the existing rename journal '{journalPath}' could not be interpreted ({read.Error ?? read.Status.ToString()}). It was left untouched; no files or database rows were changed."
            );
        }

        MangaRenameJournalRecord journal = read.Record;
        if (journal.MangaId != mangaId)
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId}: the existing rename journal '{journalPath}' belongs to manga {journal.MangaId}. It was left untouched; no files or database rows were changed."
            );
        }

        // The journal must name exactly the library roots this attempt is running under, and every
        // path it references must lie strictly inside them. A foreign or corrupt journal that points
        // outside the configured roots is refused before any file is touched.
        if (
            !string.Equals(journal.NotUpscaledRoot, notUpscaledRoot, StringComparison.Ordinal)
            || !string.Equals(
                journal.UpscaledRoot ?? string.Empty,
                upscaledRoot ?? string.Empty,
                StringComparison.Ordinal
            )
        )
        {
            throw new InvalidOperationException(
                $"Refusing to rename manga {mangaId}: the existing rename journal '{journalPath}' was written against different library roots ('{journal.NotUpscaledRoot}'/'{journal.UpscaledRoot ?? "-"}' vs '{notUpscaledRoot}'/'{upscaledRoot ?? "-"}'). It was left untouched; no files or database rows were changed."
            );
        }

        MangaRenameJournal.ValidateEntryContainment(journal, notUpscaledRoot, upscaledRoot);

        logger.LogInformation(
            "Recovering rename journal '{JournalPath}' (phase {Phase}, rollback requested: {RollbackRequested}) before continuing operation {OperationId}.",
            journalPath,
            journal.Phase,
            journal.RollbackRequested,
            operationId
        );

        // Witness the database state; the phase alone is never trusted.
        await using ApplicationDbContext witnessContext = CreateFreshDbContext();
        Manga? witnessedManga = await witnessContext
            .MangaSeries.AsNoTracking()
            .Include(m => m.OtherTitles)
            .Include(m => m.Chapters)
            .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
        if (witnessedManga is null)
        {
            throw new InvalidOperationException(
                $"Manga {mangaId} no longer exists while recovering rename journal '{journalPath}'; the rename state is ambiguous. The journal and its backups were left untouched."
            );
        }

        bool committed = string.Equals(
            witnessedManga.PrimaryTitle,
            journal.TargetTitle,
            StringComparison.Ordinal
        );

        if (journal.RollbackRequested)
        {
            if (committed)
            {
                throw new InvalidOperationException(
                    $"Ambiguous rename state for operation {operationId}: the journal '{journalPath}' requested a rollback but the database shows the rename committed. The journal and its backups were left untouched."
                );
            }

            bool rolledBack = await RollbackAsync(journalPath, journal, session, libraryRoots);
            if (!rolledBack)
            {
                throw new InvalidOperationException(
                    $"The cancelled rename operation {operationId} could not finish its journal rollback ('{journalPath}'). The journal and its backups were preserved; manual recovery is required."
                );
            }

            // The user cancelled this operation: complete the cancellation instead of re-renaming.
            progress.Current = progress.Total;
            progress.Phase = "Completed";
            throw new OperationCanceledException(
                $"Rename operation {operationId} had been cancelled; its journal rollback completed and no files or database rows retain the rename."
            );
        }

        if (committed)
        {
            await FinalizeCommittedRenameAsync(
                journalPath,
                journal,
                session,
                libraryRoots,
                CancellationToken.None
            );
            progress.Current = progress.Total;
            progress.Phase = "Completed";
            return;
        }

        // Incomplete pre-commit journal: finish the rollback, then the caller continues with a
        // fresh attempt under the same stable operation id.
        bool preCommitRolledBack = await RollbackAsync(journalPath, journal, session, libraryRoots);
        if (!preCommitRolledBack)
        {
            throw new InvalidOperationException(
                $"The interrupted rename operation {operationId} could not roll back its journal '{journalPath}'. The journal and its backups were preserved; manual recovery is required."
            );
        }
    }

    private static string[] BuildLibraryRoots(Library library)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (
            string? root in new[] { library.NotUpscaledLibraryPath, library.UpscaledLibraryPath }
        )
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                roots.Add(root);
            }
        }

        return roots.ToArray();
    }

    private async Task<bool> HasDeletionMarkersAsync(
        int mangaId,
        IReadOnlyList<int> chapterIds,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext context = CreateFreshDbContext();
        return await context
            .DeletionMarkers.AsNoTracking()
            .AnyAsync(
                m =>
                    m.MangaId == mangaId
                    || (m.ChapterId != null && chapterIds.Contains(m.ChapterId.Value)),
                cancellationToken
            );
    }

    private async Task<OriginalArchiveIndex> LoadFreshOriginalArchiveIndexAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        await using ApplicationDbContext freshContext = CreateFreshDbContext();
        return await OriginalArchiveIndex.LoadForLibraryAsync(
            freshContext,
            library,
            cancellationToken
        );
    }

    /// <summary>
    ///     Applies a verified move to the working protected-original snapshot with the same cheap
    ///     per-chapter delta the interactive rename uses, so later chapters are evaluated in
    ///     constant work instead of rebuilding the whole index. A null result invalidates the
    ///     snapshot: the caller must fail closed rather than mutate against a broken snapshot.
    /// </summary>
    private static OriginalArchiveIndex? ApplyProtectedOriginalDelta(
        OriginalArchiveIndex? protectedOriginals,
        int chapterId,
        string oldPath,
        string newPath
    )
    {
        if (protectedOriginals is null || !protectedOriginals.IsChapterPathLookupUsable)
        {
            return null;
        }

        return protectedOriginals.HasChapterPath(chapterId, oldPath)
            ? protectedOriginals.TryMoveChapterPath(chapterId, oldPath, newPath)
            : protectedOriginals.TryAddChapterPaths(chapterId, [newPath]);
    }

    private static void InvalidateProtectedOriginals(OriginalArchiveIndex? protectedOriginals) =>
        protectedOriginals?.Invalidate();
}

/// <summary>
///     Internal test seam for deterministic fault injection in the journaled rename. It is always
///     <see langword="null" /> in production, so reading it allocates nothing and changes no
///     behaviour. The hook is backed by an <see cref="AsyncLocal{T}" /> so it flows through awaits
///     into the work under test and stays isolated between concurrently running tests; a test that
///     installs a hook must restore its previous value in a <c>finally</c> block.
/// </summary>
internal static class MangaRenameTestSeams
{
    private static readonly AsyncLocal<Action<string>?> HookState = new();

    private static readonly AsyncLocal<Func<
        MangaRenameCommitFaultContext,
        Task
    >?> CommitFaultState = new();

    /// <summary>
    ///     Invoked at named points of a rename so a test can throw or cancel at an exact moment.
    ///     <see langword="null" /> in production. Point names:
    ///     <list type="bullet">
    ///       <item><description><c>phase:BackingUp</c>, <c>phase:RewritingMetadata</c>, <c>phase:MovingFiles</c>, <c>phase:Committing</c> — before each phase starts.</description></item>
    ///       <item><description><c>mutation:OriginalMetadata:intent</c>, <c>mutation:OriginalMetadata:done</c>, <c>mutation:UpscaledMetadata:intent</c>, <c>mutation:UpscaledMetadata:done</c>, <c>mutation:OriginalMove:intent</c>, <c>mutation:OriginalMove:done</c>, <c>mutation:UpscaledMove:intent</c>, <c>mutation:UpscaledMove:done</c> — around each mutation; the <c>:intent</c> point fires after the intent was durably persisted and before the mutation, the <c>:done</c> point fires after the mutation but before its completion was persisted.</description></item>
    ///       <item><description><c>rollback:chapter:&lt;id&gt;</c> — before each chapter's rollback.</description></item>
    ///     </list>
    /// </summary>
    internal static Action<string>? Hook
    {
        get => HookState.Value;
        set => HookState.Value = value;
    }

    /// <summary>
    ///     Invoked inside the commit phase after <c>SaveChangesAsync</c> has staged the rename's
    ///     title/relative-path changes and before <c>transaction.CommitAsync</c> runs, so a test
    ///     can drive the commit outcome itself through the handed context and transaction:
    ///     commit the transaction and then throw (a committed-but-failed commit the service must
    ///     witness and finalize forward), throw without committing (a pre-commit failure the
    ///     service must roll the filesystem back for), or leave the database in a state that is
    ///     neither the old nor the target title and throw (an ambiguous outcome the service must
    ///     fail closed on, preserving the journal and backups). Returning normally lets the
    ///     service commit. <see langword="null" /> in production; a test that installs a hook
    ///     must restore its previous value in a <c>finally</c> block.
    /// </summary>
    internal static Func<MangaRenameCommitFaultContext, Task>? CommitFault
    {
        get => CommitFaultState.Value;
        set => CommitFaultState.Value = value;
    }
}

/// <summary>
///     The database state handed to <see cref="MangaRenameTestSeams.CommitFault" /> at the commit
///     seam: the write context that staged the rename's title/relative-path changes, the still-open
///     Serializable transaction about to commit them, and the operation context being committed.
///     A test drives the outcome from here — committing or rolling the transaction back, rewriting
///     the rows, and then throwing — while the service's commit-witness logic decides what the
///     resulting state proves.
/// </summary>
internal sealed class MangaRenameCommitFaultContext(
    ApplicationDbContext context,
    IDbContextTransaction transaction,
    RenameOperationContext operation
)
{
    public ApplicationDbContext Context { get; } = context;
    public IDbContextTransaction Transaction { get; } = transaction;
    public RenameOperationContext Operation { get; } = operation;
}
