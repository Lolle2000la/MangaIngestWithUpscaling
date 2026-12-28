using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
///     Mutable state shared by the filesystem phases of one rename attempt. The working protected
///     original snapshot lives in a holder because every verified move replaces it with a delta
///     instance and a failed mutation invalidates it.
/// </summary>
internal sealed class RenameOperationContext(
    int mangaId,
    string targetTitle,
    bool addOldTitleToOtherTitles,
    string operationId,
    ProgressInfo progress,
    Manga manga,
    Data.LibraryManagement.Library library,
    string notUpscaledRoot,
    string? upscaledRoot,
    string[] libraryRoots,
    List<Chapter> chapters,
    LibraryMutationSession session,
    string journalPath
)
{
    public int MangaId { get; } = mangaId;
    public string TargetTitle { get; } = targetTitle;
    public bool AddOldTitleToOtherTitles { get; } = addOldTitleToOtherTitles;
    public string OperationId { get; } = operationId;
    public ProgressInfo Progress { get; } = progress;
    public Manga Manga { get; } = manga;
    public Data.LibraryManagement.Library Library { get; } = library;
    public string NotUpscaledRoot { get; } = notUpscaledRoot;
    public string? UpscaledRoot { get; } = upscaledRoot;
    public string[] LibraryRoots { get; } = libraryRoots;
    public List<Chapter> Chapters { get; } = chapters;
    public LibraryMutationSession Session { get; } = session;
    public string JournalPath { get; } = journalPath;

    public MangaRenameJournalRecord Journal { get; set; } = null!;
    public ProtectedOriginalsHolder ProtectedOriginals { get; } = new();
}

internal sealed class ProtectedOriginalsHolder
{
    public OriginalArchiveIndex? Index { get; set; }
}

public partial class MangaRenameService
{
    /// <summary>
    ///     Preflights every chapter under the held library gate and builds the rename plan. Every
    ///     refusal throws before the journal is written, so a refused rename never touches the
    ///     filesystem. A chapter whose source file is missing is skipped (its row keeps its current
    ///     relative path), matching the interactive rename's skip behaviour.
    /// </summary>
    private async Task<List<MangaRenameJournalChapterEntry>> BuildRenamePlanAsync(
        RenameOperationContext operation,
        CancellationToken cancellationToken
    )
    {
        OriginalArchiveIndex protectedOriginals = operation.ProtectedOriginals.Index!;
        var plan = new List<MangaRenameJournalChapterEntry>();
        var seenTargetPaths = new HashSet<string>(StringComparer.Ordinal);
        int checkedChapters = 0;

        foreach (Chapter chapter in operation.Chapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            checkedChapters++;
            operation.Progress.Total = operation.Chapters.Count;
            operation.Progress.Current = checkedChapters;

            if (
                protectedOriginals.IsStale
                || !protectedOriginals.IsComplete
                || !protectedOriginals.IsChapterPathLookupUsable
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to rename manga {operation.MangaId} because the protected original archive snapshot is no longer usable. No files or database rows were changed."
                );
            }

            if (
                !ChapterArchivePath.TryResolveForMutation(
                    operation.NotUpscaledRoot,
                    chapter.RelativePath,
                    out string sourcePath,
                    out string sourceError
                )
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to rename chapter {chapter.Id} ('{chapter.FileName}'): {sourceError}. No files or database rows were changed."
                );
            }

            if (!fileSystem.FileExists(sourcePath) && !File.Exists(sourcePath))
            {
                // Preserve the interactive rename's skip behaviour: a chapter whose archive file is
                // missing keeps its row and relative path untouched; the title still renames.
                logger.LogWarning(
                    "Chapter file not found: {ChapterPath}. Skipping chapter {ChapterId} for the rename.",
                    sourcePath,
                    chapter.Id
                );
                continue;
            }

            // Moving a chapter's own original is only allowed when it matches that chapter's
            // recorded original identity and is distinct from every other chapter's originals.
            ArchiveDecision ownOriginalDecision = protectedOriginals.Evaluate(
                sourcePath,
                chapter.Id,
                operationTargetsOwnOriginal: true,
                logger
            );
            if (ownOriginalDecision.Action != ArchiveMutationDecision.Proceed)
            {
                throw new InvalidOperationException(
                    $"Refusing to rename chapter {chapter.Id} ('{chapter.FileName}') at {sourcePath}: {ownOriginalDecision.Reason}. No files or database rows were changed."
                );
            }

            string newRelativePath = ChapterArchivePath.Relative(
                operation.TargetTitle,
                chapter.FileName
            );
            if (
                !ChapterArchivePath.TryResolveForMutation(
                    operation.NotUpscaledRoot,
                    newRelativePath,
                    out string targetPath,
                    out string targetError
                )
            )
            {
                throw new InvalidOperationException(
                    $"Refusing to rename chapter {chapter.Id} ('{chapter.FileName}') to '{newRelativePath}': {targetError}. No files or database rows were changed."
                );
            }

            ArchiveDecision targetDecision = protectedOriginals.Evaluate(
                targetPath,
                chapter.Id,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (targetDecision.Action != ArchiveMutationDecision.Proceed)
            {
                throw new InvalidOperationException(
                    $"Refusing to rename chapter {chapter.Id} ('{chapter.FileName}') to {targetPath}: {targetDecision.Reason}. No files or database rows were changed."
                );
            }

            if (fileSystem.FileExists(targetPath) || File.Exists(targetPath))
            {
                throw new InvalidOperationException(
                    $"Refusing to rename chapter {chapter.Id} ('{chapter.FileName}'): a file already exists at the target path {targetPath}. Unexpected targets are never overwritten; no files or database rows were changed."
                );
            }

            if (!seenTargetPaths.Add(targetPath))
            {
                throw new InvalidOperationException(
                    $"Refusing to rename manga {operation.MangaId}: chapters resolve to the duplicate target path {targetPath}. No files or database rows were changed."
                );
            }

            string? oldUpscaledPath = null;
            string? newUpscaledPath = null;
            MangaRenameJournalFingerprint? upscaledFingerprint = null;
            if (operation.UpscaledRoot is not null)
            {
                string upscaledSource = Path.Combine(operation.UpscaledRoot, chapter.RelativePath);
                if (fileSystem.FileExists(upscaledSource) || File.Exists(upscaledSource))
                {
                    // An upscaled path that resolves to any recorded original (for example an
                    // internal symlink pointing at another chapter's original) must never be moved,
                    // deleted or have its metadata rewritten.
                    if (
                        !ChapterArchivePath.TryResolveForMutation(
                            operation.UpscaledRoot,
                            chapter.RelativePath,
                            out string resolvedUpscaledSource,
                            out string upscaledSourceError
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to rename upscaled chapter {chapter.Id} ('{chapter.FileName}'): {upscaledSourceError}. No files or database rows were changed."
                        );
                    }

                    upscaledSource = resolvedUpscaledSource;
                    ArchiveDecision upscaledSourceDecision = protectedOriginals.Evaluate(
                        upscaledSource,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        logger
                    );
                    if (upscaledSourceDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to rename upscaled chapter {chapter.Id} ('{chapter.FileName}') at {upscaledSource}: {upscaledSourceDecision.Reason}. No files or database rows were changed."
                        );
                    }

                    string newUpscaledRelative = ChapterArchivePath.Relative(
                        operation.TargetTitle,
                        chapter.FileName
                    );
                    if (
                        !ChapterArchivePath.TryResolveForMutation(
                            operation.UpscaledRoot,
                            newUpscaledRelative,
                            out string resolvedUpscaledTarget,
                            out string upscaledTargetError
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to rename upscaled chapter {chapter.Id} ('{chapter.FileName}') to '{newUpscaledRelative}': {upscaledTargetError}. No files or database rows were changed."
                        );
                    }

                    ArchiveDecision upscaledTargetDecision = protectedOriginals.Evaluate(
                        resolvedUpscaledTarget,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        logger
                    );
                    if (upscaledTargetDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to rename upscaled chapter {chapter.Id} ('{chapter.FileName}') to {resolvedUpscaledTarget}: {upscaledTargetDecision.Reason}. No files or database rows were changed."
                        );
                    }

                    if (
                        fileSystem.FileExists(resolvedUpscaledTarget)
                        || File.Exists(resolvedUpscaledTarget)
                    )
                    {
                        throw new InvalidOperationException(
                            $"Refusing to rename upscaled chapter {chapter.Id} ('{chapter.FileName}'): a file already exists at the target upscaled path {resolvedUpscaledTarget}. Unexpected targets are never overwritten; no files or database rows were changed."
                        );
                    }

                    upscaledFingerprint = await MangaRenameJournal.ComputeFingerprintAsync(
                        upscaledSource,
                        cancellationToken
                    );
                    oldUpscaledPath = upscaledSource;
                    newUpscaledPath = resolvedUpscaledTarget;
                }
            }

            MangaRenameJournalFingerprint originalFingerprint =
                await MangaRenameJournal.ComputeFingerprintAsync(sourcePath, cancellationToken)
                ?? throw new InvalidOperationException(
                    $"Refusing to rename chapter {chapter.Id} ('{chapter.FileName}'): the source archive {sourcePath} could not be fingerprinted. No files or database rows were changed."
                );

            // The backup paths are deterministic (operation id + chapter id beside the source) and are
            // computed here, BEFORE the journal is written, so the initial Prepared journal already
            // names every backup a rollback or recovery might need. RunBackupPhaseAsync then only has
            // to create and verify the copies at these exact paths.
            string originalBackupPath = BuildBackupPath(
                operation.OperationId,
                chapter.Id,
                sourcePath,
                upscaled: false
            );
            string? upscaledBackupPath = oldUpscaledPath is null
                ? null
                : BuildBackupPath(
                    operation.OperationId,
                    chapter.Id,
                    oldUpscaledPath,
                    upscaled: true
                );

            plan.Add(
                new MangaRenameJournalChapterEntry
                {
                    ChapterId = chapter.Id,
                    FileName = chapter.FileName,
                    OldRelativePath = chapter.RelativePath,
                    NewRelativePath = newRelativePath,
                    OldOriginalFullPath = sourcePath,
                    NewOriginalFullPath = targetPath,
                    OldUpscaledFullPath = oldUpscaledPath,
                    NewUpscaledFullPath = newUpscaledPath,
                    OriginalBackupPath = originalBackupPath,
                    UpscaledBackupPath = upscaledBackupPath,
                    OriginalBackupFingerprint = originalFingerprint,
                    UpscaledBackupFingerprint = upscaledFingerprint,
                }
            );
        }

        return plan;
    }

    /// <summary>
    ///     Creates and fingerprint-verifies a backup copy for every file that will be rewritten or
    ///     moved, at the deterministic paths the initial journal already recorded. A failure here
    ///     aborts before any original is mutated: partial backups and the journal are cleaned up by
    ///     the caller's failure path. The journal write that records each finished backup uses
    ///     <see cref="CancellationToken.None" /> (critical durability); cancellation is only checked
    ///     between chapters, never inside the persistence.
    /// </summary>
    private async Task RunBackupPhaseAsync(
        RenameOperationContext operation,
        CancellationToken cancellationToken
    )
    {
        operation.Progress.Phase = "BackingUp";
        MangaRenameTestSeams.Hook?.Invoke("phase:BackingUp");
        foreach (MangaRenameJournalChapterEntry entry in operation.Journal.Chapters)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string originalBackupPath = entry.OriginalBackupPath
                ?? throw new InvalidOperationException(
                    $"Refusing to back up chapter {entry.ChapterId}: the rename plan did not record a backup path. No files or database rows were changed."
                );
            await CreateVerifiedBackupAsync(
                entry.OldOriginalFullPath,
                originalBackupPath,
                entry.OriginalBackupFingerprint
            );
            entry.Actions.Add(MangaRenameJournalAction.BackupCreated);

            if (entry.OldUpscaledFullPath is not null && entry.UpscaledBackupPath is not null)
            {
                await CreateVerifiedBackupAsync(
                    entry.OldUpscaledFullPath,
                    entry.UpscaledBackupPath,
                    entry.UpscaledBackupFingerprint
                );
                entry.Actions.Add(MangaRenameJournalAction.UpscaledBackedUp);
            }

            await MangaRenameJournal.WriteAsync(
                operation.JournalPath,
                operation.Journal,
                CancellationToken.None
            );
        }
    }

    /// <summary>
    ///     Rewrites the ComicInfo Series of every original (and its upscaled twin) to the target
    ///     title before any move, through the held-library-gate metadata boundary. Before each
    ///     rewrite the intent action is durably persisted (with <see cref="CancellationToken.None" />),
    ///     so a crash between the intent write and the rewritten fingerprint still lets rollback
    ///     prove the rewrite was intended and restore the backup bytes. The rewritten fingerprint is
    ///     recorded so rollback can prove which bytes a file carries. Cancellation is only checked
    ///     between steps, never inside the journal persistence.
    /// </summary>
    private async Task RunMetadataRewritePhaseAsync(
        RenameOperationContext operation,
        CancellationToken cancellationToken
    )
    {
        operation.Progress.Phase = "RewritingMetadata";
        MangaRenameTestSeams.Hook?.Invoke("phase:RewritingMetadata");

        // The first in-place content change of this operation: mark the mutation so the session
        // publishes its version bump while the gate is still held.
        operation.Session.MarkMutationStarting();

        foreach (MangaRenameJournalChapterEntry entry in operation.Journal.Chapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OriginalArchiveIndex protectedOriginals = RequireWorkingSnapshot(operation);

            // Persist the rewrite intent BEFORE the first in-place mutation of this chapter.
            entry.Actions.Add(MangaRenameJournalAction.MetadataRewriteStarted);
            await MangaRenameJournal.WriteAsync(
                operation.JournalPath,
                operation.Journal,
                CancellationToken.None
            );
            MangaRenameTestSeams.Hook?.Invoke("mutation:OriginalMetadata:intent");
            cancellationToken.ThrowIfCancellationRequested();

            MetadataEnsureResult originalResult =
                await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                    metadataHandling,
                    logger,
                    entry.OldOriginalFullPath,
                    operation.TargetTitle,
                    cancellationToken,
                    protectedOriginals,
                    entry.ChapterId,
                    operationTargetsOwnOriginal: true,
                    freshOriginalsLoader: null,
                    libraryRoots: operation.LibraryRoots,
                    heldLibraryMutationBatch: operation.Session.Batch,
                    existingMetadata: null
                );
            if (!originalResult.IsSatisfied)
            {
                throw new InvalidOperationException(
                    $"Metadata rewrite failed for original chapter {entry.ChapterId} ('{entry.FileName}') at {entry.OldOriginalFullPath}: {originalResult.Reason}"
                );
            }

            entry.OriginalRewrittenFingerprint = await MangaRenameJournal.ComputeFingerprintAsync(
                entry.OldOriginalFullPath,
                CancellationToken.None
            );
            entry.Actions.Add(MangaRenameJournalAction.MetadataRewritten);
            MangaRenameTestSeams.Hook?.Invoke("mutation:OriginalMetadata:done");

            if (entry.OldUpscaledFullPath is not null)
            {
                // The upscaled twin is never the chapter's own original: it must be proven distinct
                // from every recorded original before its metadata is rewritten.
                entry.Actions.Add(MangaRenameJournalAction.UpscaledMetadataRewriteStarted);
                await MangaRenameJournal.WriteAsync(
                    operation.JournalPath,
                    operation.Journal,
                    CancellationToken.None
                );
                MangaRenameTestSeams.Hook?.Invoke("mutation:UpscaledMetadata:intent");
                cancellationToken.ThrowIfCancellationRequested();

                MetadataEnsureResult upscaledResult =
                    await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                        metadataHandling,
                        logger,
                        entry.OldUpscaledFullPath,
                        operation.TargetTitle,
                        cancellationToken,
                        protectedOriginals,
                        entry.ChapterId,
                        operationTargetsOwnOriginal: false,
                        freshOriginalsLoader: null,
                        libraryRoots: operation.LibraryRoots,
                        heldLibraryMutationBatch: operation.Session.Batch,
                        existingMetadata: null
                    );
                if (!upscaledResult.IsSatisfied)
                {
                    throw new InvalidOperationException(
                        $"Metadata rewrite failed for upscaled chapter {entry.ChapterId} ('{entry.FileName}') at {entry.OldUpscaledFullPath}: {upscaledResult.Reason}"
                    );
                }

                entry.UpscaledRewrittenFingerprint =
                    await MangaRenameJournal.ComputeFingerprintAsync(
                        entry.OldUpscaledFullPath,
                        CancellationToken.None
                    );
                entry.Actions.Add(MangaRenameJournalAction.UpscaledMetadataRewritten);
                MangaRenameTestSeams.Hook?.Invoke("mutation:UpscaledMetadata:done");
            }

            await MangaRenameJournal.WriteAsync(
                operation.JournalPath,
                operation.Journal,
                CancellationToken.None
            );
        }
    }

    /// <summary>
    ///     Creates the target directories and moves every original (through the held-library-gate
    ///     boundary, never overwriting) and its upscaled twin (re-validated under the held gate).
    ///     Each verified move deltas the working protected-original snapshot; a failure invalidates
    ///     it and aborts into rollback.
    /// </summary>
    private async Task RunMovePhaseAsync(
        RenameOperationContext operation,
        CancellationToken cancellationToken
    )
    {
        operation.Progress.Phase = "MovingFiles";
        MangaRenameTestSeams.Hook?.Invoke("phase:MovingFiles");

        foreach (MangaRenameJournalChapterEntry entry in operation.Journal.Chapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OriginalArchiveIndex protectedOriginals = RequireWorkingSnapshot(operation);
            operation.Progress.Current++;

            string? targetDir = Path.GetDirectoryName(entry.NewOriginalFullPath);
            if (targetDir is not null && !Directory.Exists(targetDir))
            {
                fileSystem.CreateDirectory(targetDir);
                if (!entry.CreatedDirectories.Contains(targetDir, StringComparer.Ordinal))
                {
                    entry.CreatedDirectories.Add(targetDir);
                    entry.Actions.Add(MangaRenameJournalAction.CreatedDirectory);
                }
            }

            if (
                entry.NewUpscaledFullPath is not null
                && Path.GetDirectoryName(entry.NewUpscaledFullPath) is string upscaledDir
                && !Directory.Exists(upscaledDir)
            )
            {
                fileSystem.CreateDirectory(upscaledDir);
                if (!entry.CreatedDirectories.Contains(upscaledDir, StringComparer.Ordinal))
                {
                    entry.CreatedDirectories.Add(upscaledDir);
                    entry.Actions.Add(MangaRenameJournalAction.CreatedDirectory);
                }
            }

            // Persist the move intent (and any directory this chapter created) BEFORE the first move.
            // A crash after the move but before its completion action is still recoverable because
            // rollback re-witnesses the filesystem state, not just the recorded actions.
            entry.Actions.Add(MangaRenameJournalAction.OriginalMoveStarted);
            await MangaRenameJournal.WriteAsync(
                operation.JournalPath,
                operation.Journal,
                CancellationToken.None
            );
            MangaRenameTestSeams.Hook?.Invoke("mutation:OriginalMove:intent");
            cancellationToken.ThrowIfCancellationRequested();

            ArchiveDecision moveDecision =
                await ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
                    operation.Session.Batch,
                    fileSystem,
                    entry.OldOriginalFullPath,
                    entry.NewOriginalFullPath,
                    operation.NotUpscaledRoot,
                    logger,
                    protectedOriginals,
                    entry.ChapterId,
                    operationTargetsOwnOriginal: false,
                    cancellationToken,
                    sourceProtection: ArchiveMutationProtectionMode.OwnOriginal,
                    targetProtection: ArchiveMutationProtectionMode.OwnOriginalOrDistinct,
                    invalidateProtectedOriginals: true,
                    preserveProtectedOriginalsOnVerifiedSuccess: true
                );
            if (moveDecision.Action != ArchiveMutationDecision.Proceed)
            {
                throw new InvalidOperationException(
                    $"Failed to move original chapter {entry.ChapterId} ('{entry.FileName}') from {entry.OldOriginalFullPath} to {entry.NewOriginalFullPath}: {moveDecision.Reason}"
                );
            }

            OriginalArchiveIndex? movedOriginals = ApplyProtectedOriginalDelta(
                protectedOriginals,
                entry.ChapterId,
                entry.OldOriginalFullPath,
                entry.NewOriginalFullPath
            );
            if (movedOriginals is null)
            {
                InvalidateProtectedOriginals(operation.ProtectedOriginals.Index);
                throw new InvalidOperationException(
                    $"Moved original chapter {entry.ChapterId} ('{entry.FileName}') to {entry.NewOriginalFullPath}, but the protected original archive snapshot could not be updated; refusing to continue."
                );
            }

            operation.ProtectedOriginals.Index = movedOriginals;
            protectedOriginals = movedOriginals;
            entry.Actions.Add(MangaRenameJournalAction.OriginalMoved);
            MangaRenameTestSeams.Hook?.Invoke("mutation:OriginalMove:done");

            if (entry.OldUpscaledFullPath is not null && entry.NewUpscaledFullPath is not null)
            {
                // Re-validate under the still-held gate before the upscaled move: the source must
                // not be a protected original, the target must not exist and must stay distinct.
                ArchiveDecision upscaledSourceDecision = protectedOriginals.Evaluate(
                    entry.OldUpscaledFullPath,
                    entry.ChapterId,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (upscaledSourceDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    throw new InvalidOperationException(
                        $"Refusing to move upscaled chapter {entry.ChapterId} ('{entry.FileName}') from {entry.OldUpscaledFullPath}: {upscaledSourceDecision.Reason}"
                    );
                }

                ArchiveDecision upscaledTargetDecision = protectedOriginals.Evaluate(
                    entry.NewUpscaledFullPath,
                    entry.ChapterId,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (upscaledTargetDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    throw new InvalidOperationException(
                        $"Refusing to move upscaled chapter {entry.ChapterId} ('{entry.FileName}') to {entry.NewUpscaledFullPath}: {upscaledTargetDecision.Reason}"
                    );
                }

                if (
                    fileSystem.FileExists(entry.NewUpscaledFullPath)
                    || File.Exists(entry.NewUpscaledFullPath)
                )
                {
                    throw new InvalidOperationException(
                        $"Refusing to move upscaled chapter {entry.ChapterId} ('{entry.FileName}'): a file already exists at the target upscaled path {entry.NewUpscaledFullPath}."
                    );
                }

                entry.Actions.Add(MangaRenameJournalAction.UpscaledMoveStarted);
                await MangaRenameJournal.WriteAsync(
                    operation.JournalPath,
                    operation.Journal,
                    CancellationToken.None
                );
                MangaRenameTestSeams.Hook?.Invoke("mutation:UpscaledMove:intent");
                cancellationToken.ThrowIfCancellationRequested();

                fileSystem.Move(entry.OldUpscaledFullPath, entry.NewUpscaledFullPath);
                entry.Actions.Add(MangaRenameJournalAction.UpscaledMoved);
                MangaRenameTestSeams.Hook?.Invoke("mutation:UpscaledMove:done");
            }

            await MangaRenameJournal.WriteAsync(
                operation.JournalPath,
                operation.Journal,
                CancellationToken.None
            );
        }
    }

    private OriginalArchiveIndex RequireWorkingSnapshot(RenameOperationContext operation)
    {
        OriginalArchiveIndex? index = operation.ProtectedOriginals.Index;
        if (index is null || index.IsStale || !index.IsComplete)
        {
            throw new InvalidOperationException(
                $"Refusing to continue rename operation {operation.OperationId}: the protected original archive snapshot is no longer usable."
            );
        }

        return index;
    }

    /// <summary>
    ///     Deterministic backup path for one chapter file: the backup artifact sits beside its source
    ///     (so it shares the source directory and extension) and is named purely from the operation id
    ///     and chapter id. Computing it during planning is what lets the initial Prepared journal name
    ///     every backup before any copy exists.
    /// </summary>
    private static string BuildBackupPath(
        string operationId,
        int chapterId,
        string sourcePath,
        bool upscaled
    )
    {
        string directory = Path.GetDirectoryName(sourcePath)!;
        string extension = Path.GetExtension(sourcePath);
        return Path.Combine(
            directory,
            MangaRenameJournal.BackupFileName(operationId, chapterId, upscaled) + extension
        );
    }

    private async Task CreateVerifiedBackupAsync(
        string sourcePath,
        string backupPath,
        MangaRenameJournalFingerprint? expectedFingerprint
    )
    {
        if (File.Exists(backupPath))
        {
            // No journal references a backup at this point (an existing journal would have been
            // recovered first), so a leftover artifact is stale. Replacing it keeps the new backup
            // a faithful copy of the current source bytes.
            logger.LogWarning(
                "Stale rename backup {BackupPath} found while preparing operation backups; it will be replaced.",
                backupPath
            );
        }

        File.Copy(sourcePath, backupPath, overwrite: true);

        // The backup fingerprint is durability-critical (rollback verifies it before trusting the
        // backup), so it is computed with CancellationToken.None.
        MangaRenameJournalFingerprint? backupFingerprint =
            await MangaRenameJournal.ComputeFingerprintAsync(backupPath, CancellationToken.None);
        if (!MangaRenameJournal.FingerprintsMatch(expectedFingerprint, backupFingerprint))
        {
            try
            {
                File.Delete(backupPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    ex,
                    "Could not delete the failed rename backup {BackupPath}.",
                    backupPath
                );
            }

            throw new InvalidOperationException(
                $"The rename backup {backupPath} of {sourcePath} does not match the verified source fingerprint; aborting before any original was mutated."
            );
        }
    }
}
