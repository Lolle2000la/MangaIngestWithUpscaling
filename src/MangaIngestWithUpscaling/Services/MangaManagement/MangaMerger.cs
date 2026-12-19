using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.EntityFrameworkCore.Storage;

namespace MangaIngestWithUpscaling.Services.MangaManagement;

[RegisterScoped]
public class MangaMerger(
    ApplicationDbContext dbContext,
    IMetadataHandlingService metadataHandling,
    IMangaMetadataChanger metadataChanger,
    ILogger<MangaMerger> logger,
    IFileSystem fileSystem,
    IChapterChangedNotifier chapterChangedNotifier
) : IMangaMerger
{
    /// <inheritdoc/>
    public async Task MergeAsync(
        Manga primary,
        IEnumerable<Manga> mergedInto,
        CancellationToken cancellationToken = default
    )
    {
        if (!dbContext.Entry(primary).Reference(m => m.Library).IsLoaded)
            await dbContext.Entry(primary).Reference(m => m.Library).LoadAsync(cancellationToken);
        if (!dbContext.Entry(primary).Collection(m => m.OtherTitles).IsLoaded)
        {
            await dbContext
                .Entry(primary)
                .Collection(m => m.OtherTitles)
                .LoadAsync(cancellationToken);
        }

        if (primary.Library == null)
        {
            logger.LogError(
                "Primary manga {MangaId} (Title: {PrimaryTitle}) must have an associated library to be a merge target. Aborting merge.",
                primary.Id,
                primary.PrimaryTitle
            );
            return;
        }

        // A merge moves originals and rewrites metadata; equal/aliased/unavailable roots on the
        // target library would let a move/delete write through the other root. Refuse before any
        // database changes.
        if (
            !await TryValidateLibraryRootsAsync(
                primary.Library,
                primary.Id,
                primary.PrimaryTitle,
                "target",
                cancellationToken
            )
        )
        {
            return;
        }

        OriginalArchiveIndex primaryOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
            dbContext,
            primary.Library,
            cancellationToken
        );
        if (!primaryOriginals.IsComplete || primaryOriginals.IsStale)
        {
            logger.LogError(
                "Refusing to merge into manga {MangaId} ({PrimaryTitle}): the target library original archive index is incomplete ({Reason}). No files or database rows were changed.",
                primary.Id,
                primary.PrimaryTitle,
                primaryOriginals.FailureReason
            );
            return;
        }

        // Snapshot the pre-transaction entries for protection checks after the rows move. The
        // transaction commits the chapters' new primary-library relative paths before files move,
        // so reloading rows then would neither prove old source paths nor allow canonical targets;
        // each successfully moved target is appended so later moves never overwrite it.
        var primaryEntrySnapshot = primaryOriginals.Entries.ToList();

        // Step 1: Check if all files can be moved and collect the operation plan
        var mergeOperations = new List<MergeOperation>();
        var mangasToRemove = new List<Manga>();

        foreach (var manga in mergedInto)
        {
            if (!dbContext.Entry(manga).Reference(m => m.Library).IsLoaded)
                await dbContext.Entry(manga).Reference(m => m.Library).LoadAsync(cancellationToken);
            if (!dbContext.Entry(manga).Collection(m => m.Chapters).IsLoaded)
                await dbContext
                    .Entry(manga)
                    .Collection(m => m.Chapters)
                    .LoadAsync(cancellationToken);
            if (!dbContext.Entry(manga).Collection(m => m.OtherTitles).IsLoaded)
                await dbContext
                    .Entry(manga)
                    .Collection(m => m.OtherTitles)
                    .LoadAsync(cancellationToken);

            if (manga.Library == null)
            {
                // Existing behavior: chapters log and are skipped when the library is missing.
            }
            else
            {
                if (
                    !await TryValidateLibraryRootsAsync(
                        manga.Library,
                        manga.Id,
                        manga.PrimaryTitle,
                        "source",
                        cancellationToken
                    )
                )
                {
                    continue;
                }

                bool sameLibraryAsPrimary =
                    ReferenceEquals(manga.Library, primary.Library)
                    || (manga.Library.Id != 0 && manga.Library.Id == primary.Library.Id);
                if (
                    !sameLibraryAsPrimary
                    && !await AreCrossLibraryRootsProvenDistinctAsync(
                        manga.Library,
                        primary.Library,
                        manga,
                        cancellationToken
                    )
                )
                {
                    continue;
                }
            }

            bool usesPrimaryLibrary =
                manga.Library != null
                && (
                    ReferenceEquals(manga.Library, primary.Library)
                    || (manga.Library.Id != 0 && manga.Library.Id == primary.Library.Id)
                );
            OriginalArchiveIndex sourceOriginals = primaryOriginals;
            if (!usesPrimaryLibrary && manga.Library != null)
            {
                sourceOriginals = await OriginalArchiveIndex.LoadForLibraryAsync(
                    dbContext,
                    manga.Library,
                    cancellationToken
                );
                if (!sourceOriginals.IsComplete || sourceOriginals.IsStale)
                {
                    logger.LogError(
                        "Refusing to merge source manga {MangaId} ({PrimaryTitle}): the source library original archive index is incomplete ({Reason}). Skipping this source and leaving its files untouched.",
                        manga.Id,
                        manga.PrimaryTitle,
                        sourceOriginals.FailureReason
                    );
                    continue;
                }
            }

            var chaptersToMove = new List<ChapterMoveOperation>();
            var canMoveAllChapters = true;

            foreach (var chapter in manga.Chapters)
            {
                if (manga.Library == null)
                {
                    logger.LogWarning(
                        "Manga {MangaId} does not have a library associated. Skipping chapter {ChapterFileName}.",
                        manga.Id,
                        chapter.FileName
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        chapter,
                        manga.Library.NotUpscaledLibraryPath,
                        out string chapterPath,
                        out string sourcePathError
                    )
                )
                {
                    logger.LogError(
                        "Refusing to move chapter {fileName} from {MangaId}: {Error}. Skipping this source and leaving its files untouched.",
                        chapter.FileName,
                        manga.Id,
                        sourcePathError
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                if (!File.Exists(chapterPath))
                {
                    logger.LogWarning(
                        "Chapter {fileName} does not exist in {LibraryId} for {MangaId}. Therefore skipping.",
                        chapter.FileName,
                        manga.LibraryId,
                        manga.Id
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                // The source must be this chapter's own original and distinct from every other
                // chapter's original (an internal symlink pointing at another chapter's original
                // is refused).
                ArchiveDecision sourceDecision = sourceOriginals.Evaluate(
                    chapterPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: true,
                    logger
                );
                if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogWarning(
                        "Cannot move chapter {fileName} from {sourcePath}: {Reason}. Skipping this source and preserving all files and database rows.",
                        chapter.FileName,
                        chapterPath,
                        sourceDecision.Reason
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                string targetRelativePath = ChapterArchivePath.Relative(
                    primary.PrimaryTitle!,
                    chapter.FileName
                );
                if (
                    !ChapterArchivePath.TryResolveForMutation(
                        primary.Library!.NotUpscaledLibraryPath,
                        targetRelativePath,
                        out string targetPath,
                        out string targetPathError
                    )
                )
                {
                    logger.LogError(
                        "Refusing to move chapter {fileName} into the target library: {Error}. Skipping this source and leaving its files untouched.",
                        chapter.FileName,
                        targetPathError
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                // The target must not alias any existing chapter original in either library; a
                // protected conflict skips the source before the database transaction so no row is
                // left aimed at a missing target.
                ArchiveDecision targetPrimaryDecision = primaryOriginals.Evaluate(
                    targetPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                ArchiveDecision targetSourceDecision = sourceOriginals.Evaluate(
                    targetPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (
                    targetPrimaryDecision.Action != ArchiveMutationDecision.Proceed
                    || targetSourceDecision.Action != ArchiveMutationDecision.Proceed
                )
                {
                    string targetReason =
                        targetPrimaryDecision.Action != ArchiveMutationDecision.Proceed
                            ? targetPrimaryDecision.Reason
                            : targetSourceDecision.Reason;
                    logger.LogWarning(
                        "Cannot move chapter {fileName} to {targetPath}: the target aliases a protected original archive ({Reason}). Skipping this source and preserving all files and database rows.",
                        chapter.FileName,
                        targetPath,
                        targetReason
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                if (File.Exists(targetPath))
                {
                    logger.LogWarning(
                        "Chapter {fileName} already exists in the target path {targetPath}. Skipping.",
                        chapter.FileName,
                        targetPath
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                // Check if we can read existing metadata
                ExtractedMetadata? existingMetadata = null;
                try
                {
                    existingMetadata = await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                        chapterPath
                    );
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to read metadata from {chapterPath}. Skipping.",
                        chapterPath
                    );
                    canMoveAllChapters = false;
                    continue;
                }

                string? upscaledSourcePath = null;
                if (
                    chapter.IsUpscaled
                    && manga.Library?.UpscaledLibraryPath != null
                    && !string.IsNullOrEmpty(manga.Library.UpscaledLibraryPath)
                )
                {
                    upscaledSourcePath = Path.Combine(
                        manga.Library.UpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    if (!File.Exists(upscaledSourcePath))
                    {
                        upscaledSourcePath = null; // File doesn't exist, skip upscaled move
                    }
                }

                chaptersToMove.Add(
                    new ChapterMoveOperation
                    {
                        Chapter = chapter,
                        SourcePath = chapterPath,
                        TargetPath = targetPath,
                        UpscaledSourcePath = upscaledSourcePath,
                        ExistingMetadata = existingMetadata,
                        NewRelativePath = Path.GetRelativePath(
                            primary.Library!.NotUpscaledLibraryPath,
                            targetPath
                        ),
                    }
                );
            }

            if (canMoveAllChapters && chaptersToMove.Count > 0)
            {
                mergeOperations.Add(
                    new MergeOperation
                    {
                        SourceManga = manga,
                        ChapterMoves = chaptersToMove,
                        TitlesToTransfer = GetTitlesToTransfer(manga, primary),
                        SourceOriginals = sourceOriginals,
                        TargetOriginals = primaryOriginals,
                        SourceEntries = sourceOriginals.Entries.ToList(),
                        TargetEntries = primaryEntrySnapshot,
                        SourceNotUpscaledRoot = manga.Library?.NotUpscaledLibraryPath,
                    }
                );

                if (chaptersToMove.Count == manga.Chapters.Count)
                {
                    mangasToRemove.Add(manga);
                }
            }
            else if (chaptersToMove.Count == 0 && manga.Chapters.Count == 0)
            {
                // The merged manga has no chapters at all; titles can still be transferred.
                mangasToRemove.Add(manga);
                mergeOperations.Add(
                    new MergeOperation
                    {
                        SourceManga = manga,
                        ChapterMoves = [],
                        TitlesToTransfer = GetTitlesToTransfer(manga, primary),
                        SourceOriginals = sourceOriginals,
                        TargetOriginals = primaryOriginals,
                        SourceEntries = sourceOriginals.Entries.ToList(),
                        TargetEntries = primaryEntrySnapshot,
                        SourceNotUpscaledRoot = manga.Library?.NotUpscaledLibraryPath,
                    }
                );
            }
            else
            {
                logger.LogWarning(
                    "Cannot move all chapters for manga {MangaId} ({PrimaryTitle}). Manga will not be merged.",
                    manga.Id,
                    manga.PrimaryTitle
                );
            }
        }

        if (mergeOperations.Count == 0)
        {
            logger.LogWarning("No merge operations can be performed. Aborting merge.");
            return;
        }

        // Step 2: Perform database operations in a transaction. The library mutation gate for every
        // affected library is held across the commit and the version publication, so a snapshot
        // cannot capture the committed rows with the pre-commit version and a failed/rolled-back
        // transaction publishes nothing.
        string?[] graphRoots = LibraryGraphMutationVersioning.ConfiguredRoots(
            new[] { primary.Library! }
                .Concat(mergeOperations.Select(operation => operation.SourceManga.Library))
                .ToArray()
        );
        LibraryMutationBatch? mergeBatch = null;
        try
        {
            mergeBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                graphRoots,
                cancellationToken
            );
            await using IDbContextTransaction transaction =
                await dbContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                // Update chapter associations in the database
                foreach (var operation in mergeOperations)
                {
                    foreach (var chapterMove in operation.ChapterMoves)
                    {
                        chapterMove.Chapter.RelativePath = chapterMove.NewRelativePath;
                        chapterMove.Chapter.Manga = primary;
                        chapterMove.Chapter.MangaId = primary.Id;
                        primary.Chapters.Add(chapterMove.Chapter);
                        operation.SourceManga.Chapters.Remove(chapterMove.Chapter);
                    }
                }

                // Remove mangas that have no chapters left and handle alternative titles
                foreach (var manga in mangasToRemove)
                {
                    var operation = mergeOperations.First(o => o.SourceManga == manga);

                    dbContext.MangaSeries.Remove(manga);

                    // Transfer alternative titles using EF Core's recommended approach
                    // Phase 1: Remove all existing alternative titles from source
                    foreach (var title in manga.OtherTitles.ToList())
                    {
                        manga.OtherTitles.Remove(title);
                    }

                    // Save changes to delete the old entities first
                    await dbContext.SaveChangesAsync(cancellationToken);

                    // Phase 2: Create new alternative title entities with correct principal
                    foreach (var titleText in operation.TitlesToTransfer)
                    {
                        // Avoid duplicates across multiple merged sources in the same transaction
                        if (
                            !primary.OtherTitles.Any(t =>
                                string.Equals(t.Title, titleText, StringComparison.Ordinal)
                            )
                        )
                        {
                            primary.OtherTitles.Add(
                                new MangaAlternativeTitle
                                {
                                    Title = titleText,
                                    Manga = primary,
                                    MangaId = primary.Id,
                                }
                            );
                        }
                    }
                }

                // Save all database changes
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                mergeBatch.PublishMutationVersion();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(cancellationToken);
                logger.LogError(
                    ex,
                    "Database transaction failed during manga merge. Rolling back."
                );
                throw;
            }
        }
        finally
        {
            mergeBatch?.Dispose();
        }

        // Step 3: If database transaction succeeded, perform file operations and metadata updates
        foreach (var operation in mergeOperations)
        {
            Library? sourceLibrary = operation.SourceManga.Library;
            Library targetLibrary = primary.Library!;
            string sourceRoot = operation.SourceNotUpscaledRoot ?? string.Empty;
            string targetRoot = targetLibrary.NotUpscaledLibraryPath;
            bool sameLibrary = AreSameLibrary(sourceLibrary, targetLibrary);
            foreach (var chapterMove in operation.ChapterMoves)
            {
                try
                {
                    // Snapshot the complete pre-transaction entries plus any targets already moved
                    // by an earlier chapter. The committed rows already point at the new primary
                    // paths, so fresh loaders below validate the live database and then capture
                    // these filesystem-truth entries with the current gate versions.
                    IReadOnlyList<OriginalArchiveEntry> sourceEntriesSnapshot = sameLibrary
                        ? CombineEntries(operation.SourceEntries, operation.TargetEntries)
                        : CombineEntries(operation.SourceEntries);
                    IReadOnlyList<OriginalArchiveEntry> targetEntriesSnapshot = sameLibrary
                        ? CombineEntries(operation.TargetEntries, operation.SourceEntries)
                        : CombineEntries(operation.TargetEntries);

                    var targetDir = Path.GetDirectoryName(chapterMove.TargetPath);
                    if (
                        targetDir != null
                        && !await EnsureMergeTargetDirectoryUnderGateAsync(
                            targetLibrary,
                            targetDir,
                            targetEntriesSnapshot,
                            cancellationToken
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            $"Could not create or validate the target directory '{targetDir}' under the library mutation gate."
                        );
                    }

                    if (
                        string.IsNullOrWhiteSpace(sourceRoot)
                        || sourceLibrary is null
                        || string.IsNullOrWhiteSpace(targetRoot)
                    )
                    {
                        throw new InvalidOperationException(
                            "Cannot resolve the source or target library root for the chapter file operation."
                        );
                    }

                    // Rebuild complete protection indexes from the pre-transaction entries plus any
                    // targets already moved by an earlier chapter; the fresh loaders below supply the
                    // authoritative under-gate snapshot and replace these passed snapshots.
                    operation.SourceOriginals = operation.SourceOriginals.WithEntries(
                        operation.SourceEntries
                    );
                    operation.TargetOriginals = operation.TargetOriginals.WithEntries(
                        operation.TargetEntries
                    );

                    FreshOriginalArchiveIndexLoader metadataLoader = CreateFreshSnapshotLoader(
                        sourceLibrary,
                        () => sourceEntriesSnapshot,
                        [sourceRoot]
                    );

                    // Update metadata in the source file before moving. This rewrites the chapter's
                    // own original, so the boundary proves the source path matches that chapter's
                    // recorded original and is distinct from every other chapter's original; a
                    // failed metadata update is never treated as success and the file is not moved.
                    MetadataEnsureResult metadataResult =
                        await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                            metadataHandling,
                            logger,
                            chapterMove.SourcePath,
                            primary.PrimaryTitle!,
                            cancellationToken,
                            protectedOriginals: operation.SourceOriginals,
                            ownerChapterId: chapterMove.Chapter.Id,
                            operationTargetsOwnOriginal: true,
                            freshOriginalsLoader: metadataLoader,
                            libraryRoots: [sourceRoot]
                        );
                    if (!metadataResult.IsSatisfied)
                    {
                        throw new InvalidOperationException(
                            $"Metadata update failed for chapter file '{chapterMove.SourcePath}': {metadataResult.Reason}"
                        );
                    }

                    // Move the main chapter file through the guarded cross-root boundary: it
                    // re-validates the source as this chapter's own original and the target as
                    // distinct from every original of both libraries inside the alias-aware gate,
                    // never overwrites an existing target and verifies the resulting state. Both
                    // fresh loaders run under the boundary's library gate and replace the
                    // pre-transaction snapshots, failing closed if stale/incomplete/unversioned.
                    ArchiveDecision moveDecision =
                        await ArchiveMutationBoundary.MoveOwnedOriginalFileAsync(
                            fileSystem,
                            chapterMove.SourcePath,
                            chapterMove.TargetPath,
                            sourceRoot,
                            targetRoot,
                            logger,
                            operation.SourceOriginals,
                            operation.TargetOriginals,
                            chapterMove.Chapter.Id,
                            cancellationToken,
                            freshSourceOriginalsLoader: CreateFreshSnapshotLoader(
                                sourceLibrary,
                                () => sourceEntriesSnapshot,
                                [sourceRoot]
                            ),
                            freshTargetOriginalsLoader: CreateFreshSnapshotLoader(
                                targetLibrary,
                                () => targetEntriesSnapshot,
                                [targetRoot]
                            )
                        );
                    if (moveDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to move chapter file '{chapterMove.SourcePath}' to '{chapterMove.TargetPath}': {moveDecision.Reason}"
                        );
                    }

                    operation.TargetEntries.Add(
                        new OriginalArchiveEntry(chapterMove.Chapter.Id, chapterMove.TargetPath)
                    );

                    _ = chapterChangedNotifier.Notify(chapterMove.Chapter, false);

                    // Handle upscaled file if it exists
                    if (
                        chapterMove.UpscaledSourcePath != null
                        && primary.Library?.UpscaledLibraryPath != null
                    )
                    {
                        try
                        {
                            await metadataChanger.ApplyMangaTitleToUpscaledAsync(
                                chapterMove.Chapter,
                                primary.PrimaryTitle!,
                                chapterMove.UpscaledSourcePath
                            );
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(
                                ex,
                                "Failed to update metadata of upscaled chapter {fileName} in {MangaId}.",
                                chapterMove.Chapter.FileName,
                                operation.SourceManga.Id
                            );
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to move chapter {fileName} from {sourcePath} to {targetPath}. Database changes have been committed.",
                        chapterMove.Chapter.FileName,
                        chapterMove.SourcePath,
                        chapterMove.TargetPath
                    );
                }
            }

            // Clean up empty source directories
            if (operation.SourceManga.Library != null)
            {
                string notUpscaledMangaDir = Path.Combine(
                    operation.SourceManga.Library.NotUpscaledLibraryPath,
                    operation.SourceManga.PrimaryTitle
                );
                bool notUpscaledDeleted = await DeleteEmptyDirectoryUnderGateAsync(
                    operation.SourceManga.Library,
                    notUpscaledMangaDir,
                    cancellationToken
                );
                if (!notUpscaledDeleted)
                {
                    logger.LogWarning(
                        "Manga {MangaId} was removed but the folder {notUpscaledMangaDir} was not empty.",
                        operation.SourceManga.Id,
                        notUpscaledMangaDir
                    );
                }

                if (operation.SourceManga.Library.UpscaledLibraryPath != null)
                {
                    string upscaledMangaDir = Path.Combine(
                        operation.SourceManga.Library.UpscaledLibraryPath,
                        operation.SourceManga.PrimaryTitle
                    );
                    await DeleteEmptyDirectoryUnderGateAsync(
                        operation.SourceManga.Library,
                        upscaledMangaDir,
                        cancellationToken
                    );
                }
            }
        }

        // Clean up empty subdirectories in all affected library paths, each under its library's
        // mutation session with a fresh versioned index.
        foreach (
            Library uniqueLibrary in mergedInto
                .Select(m => m.Library)
                .Where(library => library is not null)
                .Distinct()
        )
        {
            await DeleteEmptySubfoldersUnderGateAsync(uniqueLibrary!, cancellationToken);
        }
    }

    private static bool AreSameLibrary(Library? sourceLibrary, Library targetLibrary)
    {
        if (sourceLibrary is null)
        {
            return false;
        }

        if (
            ReferenceEquals(sourceLibrary, targetLibrary)
            || (sourceLibrary.Id != 0 && sourceLibrary.Id == targetLibrary.Id)
        )
        {
            return true;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(sourceLibrary.NotUpscaledLibraryPath),
                Path.GetFullPath(targetLibrary.NotUpscaledLibraryPath),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            );
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<OriginalArchiveEntry> CombineEntries(
        params IEnumerable<OriginalArchiveEntry>[] sources
    )
    {
        var entries = new List<OriginalArchiveEntry>();
        var seen = new HashSet<(int ChapterId, string Path)>();
        foreach (IEnumerable<OriginalArchiveEntry> source in sources)
        {
            foreach (OriginalArchiveEntry entry in source)
            {
                if (seen.Add((entry.ChapterId, entry.Path)))
                {
                    entries.Add(entry);
                }
            }
        }

        return entries;
    }

    /// <summary>
    ///     Builds a fresh-load callback for the boundary: under the held library mutation gate it
    ///     validates that a live complete index can still be loaded for <paramref name="library" />,
    ///     then returns a complete snapshot carrying the caller's filesystem-truth entries (the
    ///     committed rows already point at the post-move paths) with the current gate versions for
    ///     <paramref name="roots" />. A stale/incomplete live load or missing versions fail closed.
    /// </summary>
    private FreshOriginalArchiveIndexLoader CreateFreshSnapshotLoader(
        Library library,
        Func<IReadOnlyList<OriginalArchiveEntry>> entriesProvider,
        IReadOnlyList<string?> roots
    )
    {
        return async ct =>
        {
            OriginalArchiveIndex live = await OriginalArchiveIndex.LoadForLibraryAsync(
                dbContext,
                library,
                ct
            );
            if (!live.IsComplete || live.IsStale)
            {
                return live;
            }

            string? liveStaleReason = live.GetMutationStaleReason();
            if (liveStaleReason is not null)
            {
                return live;
            }

            return OriginalArchiveIndex.FromEntries(
                entriesProvider(),
                isComplete: true,
                failureReason: null,
                libraryRoots: roots
            );
        };
    }

    private async Task<bool> EnsureMergeTargetDirectoryUnderGateAsync(
        Library targetLibrary,
        string targetDirectory,
        IReadOnlyList<OriginalArchiveEntry> entries,
        CancellationToken cancellationToken
    )
    {
        if (Directory.Exists(targetDirectory))
        {
            return true;
        }

        if (
            string.IsNullOrWhiteSpace(targetLibrary.NotUpscaledLibraryPath)
            || !ArchiveFileSafety.IsStrictlyUnderDirectory(
                targetDirectory,
                targetLibrary.NotUpscaledLibraryPath
            )
        )
        {
            logger.LogError(
                "Refusing to create target directory {DirectoryPath}: it is not strictly inside the primary library root.",
                targetDirectory
            );
            return false;
        }

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(targetLibrary);
        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: CreateFreshSnapshotLoader(targetLibrary, () => entries, roots),
            logger,
            cancellationToken
        );
        if (session is null)
        {
            return false;
        }

        await using (session)
        {
            ArchiveDecision decision = session.Index.Evaluate(
                targetDirectory,
                ownerChapterId: 0,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to create target directory {DirectoryPath}: {Reason}",
                    targetDirectory,
                    decision.Reason
                );
                return false;
            }

            if (Directory.Exists(targetDirectory))
            {
                return true;
            }

            session.MarkMutationStarting();
            Directory.CreateDirectory(targetDirectory);
            return true;
        }
    }

    private async Task<bool> DeleteEmptyDirectoryUnderGateAsync(
        Library library,
        string directory,
        CancellationToken cancellationToken
    )
    {
        if (!IsDeletableEmptyDirectory(directory))
        {
            return false;
        }

        LibraryMutationSession? session = await AcquireLibrarySessionAsync(
            library,
            cancellationToken
        );
        if (session is null)
        {
            return false;
        }

        await using (session)
        {
            ArchiveDecision decision = session.Index.Evaluate(
                directory,
                ownerChapterId: 0,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogWarning(
                    "Preserving empty source directory {DirectoryPath}: {Reason}",
                    directory,
                    decision.Reason
                );
                return false;
            }

            if (!IsDeletableEmptyDirectory(directory))
            {
                return false;
            }

            session.MarkMutationStarting();
            return FileSystemHelpers.DeleteIfEmpty(directory, logger);
        }
    }

    private async Task DeleteEmptySubfoldersUnderGateAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath];
        string[] rootsWithEmptySubfolders = roots
            .Where(root => !string.IsNullOrWhiteSpace(root) && HasEmptySubdirectory(root!))
            .Select(root => root!)
            .ToArray();
        if (rootsWithEmptySubfolders.Length == 0)
        {
            return;
        }

        LibraryMutationSession? session = await AcquireLibrarySessionAsync(
            library,
            cancellationToken
        );
        if (session is null)
        {
            return;
        }

        await using (session)
        {
            foreach (string root in rootsWithEmptySubfolders)
            {
                ArchiveDecision decision = session.Index.Evaluate(
                    root,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (decision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogWarning(
                        "Preserving empty subdirectories under library root {LibraryRoot}: {Reason}",
                        root,
                        decision.Reason
                    );
                    continue;
                }

                if (!HasEmptySubdirectory(root))
                {
                    continue;
                }

                session.MarkMutationStarting();
                FileSystemHelpers.DeleteEmptySubfolders(root, logger);
            }
        }
    }

    private static bool HasEmptySubdirectory(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return false;
            }

            foreach (string directory in Directory.GetDirectories(root))
            {
                if (HasEmptySubdirectory(directory))
                {
                    return true;
                }

                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private async Task<LibraryMutationSession?> AcquireLibrarySessionAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        return await LibraryMutationSession.TryAcquireAsync(
            roots,
            snapshot: null,
            freshOriginalsLoader: ct =>
                OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, ct),
            logger,
            cancellationToken
        );
    }

    private static bool IsDeletableEmptyDirectory(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                && !TempSiblingPath.ContainsSafetyArtifact(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any();
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> TryValidateLibraryRootsAsync(
        Library library,
        int mangaId,
        string? mangaTitle,
        string role,
        CancellationToken cancellationToken
    )
    {
        if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            ArchiveDecision decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                logger,
                cancellationToken
            );
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Refusing to merge {Role} manga {MangaId} ({Title}): library {LibraryId} has equal, aliased or unavailable roots: {Reason}. No files or database rows were changed.",
                    role,
                    mangaId,
                    mangaTitle,
                    library.Id,
                    decision.Reason
                );
                return false;
            }

            return true;
        }

        if (
            string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
            || !Directory.Exists(library.NotUpscaledLibraryPath)
        )
        {
            logger.LogError(
                "Refusing to merge {Role} manga {MangaId} ({Title}): library {LibraryId} not-upscaled root '{Root}' is not configured or unavailable. No files or database rows were changed.",
                role,
                mangaId,
                mangaTitle,
                library.Id,
                library.NotUpscaledLibraryPath
            );
            return false;
        }

        return true;
    }

    private async Task<bool> AreCrossLibraryRootsProvenDistinctAsync(
        Library sourceLibrary,
        Library targetLibrary,
        Manga sourceManga,
        CancellationToken cancellationToken
    )
    {
        var sourceRoots = new List<string> { sourceLibrary.NotUpscaledLibraryPath };
        if (!string.IsNullOrWhiteSpace(sourceLibrary.UpscaledLibraryPath))
        {
            sourceRoots.Add(sourceLibrary.UpscaledLibraryPath);
        }

        var targetRoots = new List<string> { targetLibrary.NotUpscaledLibraryPath };
        if (!string.IsNullOrWhiteSpace(targetLibrary.UpscaledLibraryPath))
        {
            targetRoots.Add(targetLibrary.UpscaledLibraryPath);
        }

        foreach (string sourceRoot in sourceRoots)
        {
            foreach (string targetRoot in targetRoots)
            {
                ArchiveDecision decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    sourceRoot,
                    targetRoot,
                    logger,
                    cancellationToken
                );
                if (decision.Action != ArchiveMutationDecision.Proceed)
                {
                    logger.LogError(
                        "Refusing to merge source manga {MangaId} ({PrimaryTitle}): source library {SourceLibraryId} and target library {TargetLibraryId} roots alias or are unavailable ('{SourceRoot}' vs '{TargetRoot}'): {Reason}. Skipping this source and leaving its files untouched.",
                        sourceManga.Id,
                        sourceManga.PrimaryTitle,
                        sourceLibrary.Id,
                        targetLibrary.Id,
                        sourceRoot,
                        targetRoot,
                        decision.Reason
                    );
                    return false;
                }
            }
        }

        return true;
    }

    private List<string> GetTitlesToTransfer(Manga sourceManga, Manga targetManga)
    {
        // Use a HashSet to avoid dupes
        var titlesToTransfer = new HashSet<string>(StringComparer.Ordinal);

        static bool ContainsTitle(IEnumerable<MangaAlternativeTitle> titles, string title)
        {
            return titles.Any(t => string.Equals(t.Title, title, StringComparison.Ordinal));
        }

        // Add source primary title if it isn't the same as target primary title and not already present in target's other titles
        if (
            !string.IsNullOrWhiteSpace(sourceManga.PrimaryTitle)
            && !string.Equals(
                sourceManga.PrimaryTitle,
                targetManga.PrimaryTitle,
                StringComparison.Ordinal
            )
            && !ContainsTitle(targetManga.OtherTitles, sourceManga.PrimaryTitle)
        )
        {
            titlesToTransfer.Add(sourceManga.PrimaryTitle);
        }

        // Collect other titles that should be transferred (not already in target, globally unique)
        foreach (var title in sourceManga.OtherTitles)
        {
            if (
                !string.IsNullOrWhiteSpace(title.Title)
                && !string.Equals(title.Title, targetManga.PrimaryTitle, StringComparison.Ordinal)
                && !ContainsTitle(targetManga.OtherTitles, title.Title)
            )
            {
                titlesToTransfer.Add(title.Title);
            }
        }

        return titlesToTransfer.ToList();
    }

    private class MergeOperation
    {
        public required Manga SourceManga { get; set; }
        public required List<ChapterMoveOperation> ChapterMoves { get; set; }
        public required List<string> TitlesToTransfer { get; set; }
        public required OriginalArchiveIndex SourceOriginals { get; set; }
        public required OriginalArchiveIndex TargetOriginals { get; set; }
        public required List<OriginalArchiveEntry> SourceEntries { get; init; }
        public required List<OriginalArchiveEntry> TargetEntries { get; init; }
        public required string? SourceNotUpscaledRoot { get; init; }
    }

    private class ChapterMoveOperation
    {
        public required Chapter Chapter { get; set; }
        public required string SourcePath { get; set; }
        public required string TargetPath { get; set; }
        public required string? UpscaledSourcePath { get; set; }
        public required ExtractedMetadata ExistingMetadata { get; set; }
        public required string NewRelativePath { get; set; }
    }
}
