using System.Xml;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.Integrations;
using MangaIngestWithUpscaling.Services.LibraryIntegrity;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Localization;
using MudBlazor;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

[RegisterScoped]
public class MangaMetadataChanger(
    IMetadataHandlingService metadataHandling,
    ApplicationDbContext dbContext,
    IDialogService dialogService,
    ILogger<MangaMetadataChanger> logger,
    ITaskQueue taskQueue,
    IFileSystem fileSystem,
    IChapterChangedNotifier chapterChangedNotifier,
    IStringLocalizer<MangaMetadataChanger> loc
) : IMangaMetadataChanger
{
    /// <inheritdoc/>
    public async Task ApplyMangaTitleToUpscaledAsync(
        Chapter chapter,
        string newTitle,
        string origChapterPath
    )
    {
        if (chapter.Manga == null || chapter.Manga.Library == null)
        {
            throw new ArgumentNullException(loc["Error_MangaOrLibraryNotFound"]);
        }

        string? upscaledLibraryPath = chapter.Manga.Library.UpscaledLibraryPath;
        if (string.IsNullOrEmpty(upscaledLibraryPath))
        {
            throw new InvalidOperationException(loc["Error_UpscaledLibraryPathNotSet"]);
        }

        string notUpscaledRoot = chapter.Manga.Library.NotUpscaledLibraryPath;
        ArchiveDecision rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            notUpscaledRoot,
            upscaledLibraryPath,
            logger
        );
        if (rootDecision.Action == ArchiveMutationDecision.Refuse)
        {
            string message =
                $"Refusing to apply manga title '{newTitle}' to upscaled chapter {chapter.Id}: {rootDecision.Reason}. No files or metadata were changed.";
            logger.LogError(message);
            throw new InvalidOperationException(message);
        }

        string canonicalRelativePath = ChapterArchivePath.Relative(newTitle, chapter.FileName);
        bool titleChanged = !string.Equals(
            newTitle,
            chapter.Manga.PrimaryTitle,
            StringComparison.Ordinal
        );
        string canonicalOriginalPath = Path.Combine(notUpscaledRoot, canonicalRelativePath);
        string legacyOriginalPath = Path.Combine(notUpscaledRoot, chapter.RelativePath);
        bool rowAtCanonical = string.Equals(
            chapter.RelativePath,
            canonicalRelativePath,
            StringComparison.Ordinal
        );
        bool legacyOriginalExists =
            File.Exists(legacyOriginalPath) || fileSystem.FileExists(legacyOriginalPath);
        bool canonicalOriginalExists =
            File.Exists(canonicalOriginalPath) || fileSystem.FileExists(canonicalOriginalPath);
        // A canonical original only makes the canonical row path safe when the row is already there
        // or there is no legacy original, or both originals are byte-identical. When both exist with
        // differing bytes, keep the legacy path so neither original nor archive is overwritten.
        bool originalsCompatible =
            canonicalOriginalExists
            && (
                rowAtCanonical
                || !legacyOriginalExists
                || UpscaledChapterFileHelper.FilesAreByteIdentical(
                    legacyOriginalPath,
                    canonicalOriginalPath
                )
            );
        // A legacy row path is only rebound to the canonical title directory when the title changed,
        // the original already sits there compatibly, or the row is already canonical. Otherwise
        // the archive is reconciled at the row's existing path so the row is never rebound without
        // its original.
        bool useCanonicalRelative = titleChanged || originalsCompatible || rowAtCanonical;
        string targetRelativePath = useCanonicalRelative
            ? canonicalRelativePath
            : chapter.RelativePath;
        string newChapterPath = Path.Combine(upscaledLibraryPath, targetRelativePath);

        bool sourceExists = fileSystem.FileExists(origChapterPath);
        bool targetExists = fileSystem.FileExists(newChapterPath) || File.Exists(newChapterPath);
        if (!sourceExists && !targetExists)
        {
            // Another actor may already have moved the archive to the canonical path; when neither
            // path has it there is nothing to reconcile.
            throw new InvalidOperationException(loc["Error_ChapterFileNotFound"]);
        }

        IReadOnlyCollection<string> ownedSeriesTitles = await GetOwnedSeriesTitlesAsync(
            chapter.Manga,
            newTitle,
            CancellationToken.None
        );

        bool handled = await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
            fileSystem,
            metadataHandling,
            logger,
            chapter,
            origChapterPath,
            newChapterPath,
            newTitle,
            CancellationToken.None,
            ownedSeriesTitles
        );

        bool targetExistsAfter =
            fileSystem.FileExists(newChapterPath) || File.Exists(newChapterPath);
        if (!handled && !targetExistsAfter)
        {
            throw new InvalidOperationException(loc["Error_ChapterFileNotFound"]);
        }

        bool needsIntegrityRecovery =
            !handled
            && targetExistsAfter
            && !ArchiveFileSafety.PathsAreLexicallyEqual(origChapterPath, newChapterPath);

        bool pathChanged = !string.Equals(
            chapter.RelativePath,
            targetRelativePath,
            StringComparison.Ordinal
        );
        if (pathChanged)
        {
            chapter.RelativePath = targetRelativePath;
            var entry = dbContext.Entry(chapter);
            if (entry.State == EntityState.Detached)
            {
                dbContext.Chapters.Attach(chapter);
                entry = dbContext.Entry(chapter);
                entry.Property(c => c.RelativePath).IsModified = true;
            }

            await dbContext.SaveChangesAsync();
        }

        if (needsIntegrityRecovery)
        {
            // The helper preserved the files because either their identity/conflict could not be
            // verified or a source-missing target could not be confirmed as this chapter's archive.
            // The row is saved first so a recovery callback reading the database sees the updated
            // relative path instead of enqueueing recovery against a stale row.
            logger.LogWarning(
                "Could not reconcile upscaled chapter conflict between source {SourcePath} and existing target {TargetPath}; leaving both files for integrity recovery.",
                origChapterPath,
                newChapterPath
            );
            await TryEnqueueIntegrityRecoveryAsync(chapter.Manga.Library);
        }

        if (handled || pathChanged)
        {
            _ = chapterChangedNotifier.Notify(chapter, true);
        }
    }

    /// <inheritdoc/>
    public async Task<RenameResult> ChangeMangaTitle(
        Manga manga,
        string newTitle,
        bool addOldToAlternative = true,
        CancellationToken cancellationToken = default,
        IProgress<MangaRenameProgress>? progress = null
    )
    {
        var possibleCurrent = await dbContext.MangaSeries.FirstOrDefaultAsync(
            m =>
                m.Id != manga.Id
                && // prevent accidental self-merge
                (m.PrimaryTitle == newTitle || m.OtherTitles.Any(t => t.Title == newTitle)),
            cancellationToken: cancellationToken
        );

        if (possibleCurrent != null)
        {
            bool? consentToMerge = await dialogService.ShowMessageBoxAsync(
                loc["Dialog_MergeManga_Title"],
                loc["Dialog_MergeManga_Content"],
                yesText: loc["Dialog_MergeManga_Merge"],
                cancelText: loc["Dialog_MergeManga_Cancel"]
            );
            if (consentToMerge == true)
            {
                await taskQueue.EnqueueAsync(new MergeMangaTask(possibleCurrent, [manga]));
                return RenameResult.Merged;
            }

            return RenameResult.Cancelled;
        }

        // Load library and chapters if not already loaded
        if (!dbContext.Entry(manga).Reference(m => m.Library).IsLoaded)
        {
            await dbContext.Entry(manga).Reference(m => m.Library).LoadAsync(cancellationToken);
        }

        if (!dbContext.Entry(manga).Collection(m => m.Chapters).IsLoaded)
        {
            await dbContext.Entry(manga).Collection(m => m.Chapters).LoadAsync(cancellationToken);
        }

        if (manga.Library == null)
        {
            logger.LogError(loc["Error_MangaMustHaveLibrary"], manga.Id, manga.PrimaryTitle);
            return RenameResult.Cancelled;
        }

        ArchiveDecision rootDecision = string.IsNullOrWhiteSpace(manga.Library.UpscaledLibraryPath)
            ? new ArchiveDecision(
                ArchiveMutationDecision.Proceed,
                "the library has no upscaled root configured"
            )
            : await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                manga.Library.NotUpscaledLibraryPath,
                manga.Library.UpscaledLibraryPath,
                logger,
                cancellationToken
            );
        if (rootDecision.Action == ArchiveMutationDecision.Refuse)
        {
            logger.LogError(
                "Refusing to rename manga {MangaId} ({PrimaryTitle}) because {Reason}. No database or file changes were made.",
                manga.Id,
                manga.PrimaryTitle,
                rootDecision.Reason
            );
            return RenameResult.Cancelled;
        }

        // Step 1: Pre-flight validation - check if all files can be processed and collect operation plan
        var renameOperations = new List<ChapterRenameOperation>();
        var canRenameAllChapters = true;
        var requiresIntegrityRecovery = false;

        var totalChapters = manga.Chapters.Count;
        var checkedChapters = 0;
        progress?.Report(new MangaRenameProgress(totalChapters, 0, RenamePhase.Checking, null));

        foreach (var chapter in manga.Chapters)
        {
            checkedChapters++;
            progress?.Report(
                new MangaRenameProgress(
                    totalChapters,
                    checkedChapters,
                    RenamePhase.Checking,
                    chapter.FileName
                )
            );

            var currentChapterPath = Path.Combine(
                manga.Library.NotUpscaledLibraryPath,
                chapter.RelativePath
            );
            if (!fileSystem.FileExists(currentChapterPath))
            {
                logger.LogWarning(
                    "Chapter file not found: {ChapterPath}. Skipping chapter.",
                    currentChapterPath
                );
                requiresIntegrityRecovery = true;
                continue;
            }

            var newChapterPath = Path.Combine(
                manga.Library.NotUpscaledLibraryPath,
                ChapterArchivePath.Relative(newTitle, chapter.FileName)
            );

            if (fileSystem.FileExists(newChapterPath))
            {
                logger.LogWarning(
                    "Chapter file already exists at target path: {TargetPath}. Cannot rename manga.",
                    newChapterPath
                );
                canRenameAllChapters = false;
                continue;
            }

            // Check if we can read existing metadata
            ExtractedMetadata? existingMetadata = null;
            try
            {
                existingMetadata = await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                    currentChapterPath
                );
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to read metadata from {ChapterPath}. Skipping chapter.",
                    currentChapterPath
                );
                requiresIntegrityRecovery = true;
                continue;
            }

            string? currentUpscaledPath = null;
            string? newUpscaledPath = null;
            if (!string.IsNullOrEmpty(manga.Library.UpscaledLibraryPath))
            {
                currentUpscaledPath = Path.Combine(
                    manga.Library.UpscaledLibraryPath,
                    chapter.RelativePath
                );
                if (fileSystem.FileExists(currentUpscaledPath))
                {
                    newUpscaledPath = Path.Combine(
                        manga.Library.UpscaledLibraryPath,
                        ChapterArchivePath.Relative(newTitle, chapter.FileName)
                    );

                    if (fileSystem.FileExists(newUpscaledPath))
                    {
                        logger.LogWarning(
                            "Upscaled chapter file already exists at target path: {TargetPath}. Cannot rename manga.",
                            newUpscaledPath
                        );
                        canRenameAllChapters = false;
                        continue;
                    }
                }
                else
                {
                    currentUpscaledPath = null; // File doesn't exist, skip upscaled operations
                }
            }

            renameOperations.Add(
                new ChapterRenameOperation
                {
                    Chapter = chapter,
                    CurrentPath = currentChapterPath,
                    NewPath = newChapterPath,
                    CurrentUpscaledPath = currentUpscaledPath,
                    NewUpscaledPath = newUpscaledPath,
                    ExistingMetadata = existingMetadata,
                    CurrentRelativePath = Path.GetRelativePath(
                        manga.Library.NotUpscaledLibraryPath,
                        currentChapterPath
                    ),
                    NewRelativePath = Path.GetRelativePath(
                        manga.Library.NotUpscaledLibraryPath,
                        newChapterPath
                    ),
                }
            );
        }

        if (!canRenameAllChapters)
        {
            logger.LogError(
                "Cannot rename manga {MangaId} ({PrimaryTitle}) due to conflicting target files. Aborting rename.",
                manga.Id,
                manga.PrimaryTitle
            );
            return RenameResult.Cancelled;
        }

        if (renameOperations.Count == 0)
        {
            logger.LogWarning(
                "No chapters found to rename for manga {MangaId} ({PrimaryTitle}). Proceeding with title change only.",
                manga.Id,
                manga.PrimaryTitle
            );
        }

        // Step 2: Perform database operations in a transaction
        progress?.Report(
            new MangaRenameProgress(renameOperations.Count, 0, RenamePhase.Moving, null)
        );

        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // Update manga title
            manga.ChangePrimaryTitle(newTitle, addOldToAlternative);

            // Update chapter relative paths in the database
            foreach (var operation in renameOperations)
            {
                operation.Chapter.RelativePath = operation.NewRelativePath;
            }

            // Save all database changes
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogError(ex, "Database transaction failed during manga rename. Rolling back.");
            return RenameResult.Cancelled;
        }

        // Step 3: If database transaction succeeded, perform file operations
        IReadOnlyCollection<string> ownedSeriesTitles = await GetOwnedSeriesTitlesAsync(
            manga,
            newTitle,
            cancellationToken
        );
        var movedChapters = 0;
        foreach (var operation in renameOperations)
        {
            movedChapters++;
            progress?.Report(
                new MangaRenameProgress(
                    renameOperations.Count,
                    movedChapters,
                    RenamePhase.Moving,
                    operation.Chapter.FileName
                )
            );

            var sourceDir = Path.GetDirectoryName(operation.CurrentPath);
            bool originalReady = false;

            try
            {
                bool sourceExists =
                    fileSystem.FileExists(operation.CurrentPath)
                    || File.Exists(operation.CurrentPath);
                bool targetExists =
                    fileSystem.FileExists(operation.NewPath) || File.Exists(operation.NewPath);

                if (!sourceExists && targetExists)
                {
                    // A concurrent mover/adopter already placed the original at the canonical path;
                    // reconcile its metadata without touching either file.
                    await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
                        metadataHandling,
                        logger,
                        operation.NewPath,
                        newTitle,
                        cancellationToken
                    );
                    originalReady = true;
                    logger.LogInformation(
                        "Chapter {FileName} was already moved to {TargetPath} by a concurrent operation.",
                        operation.Chapter.FileName,
                        operation.NewPath
                    );
                    _ = chapterChangedNotifier.Notify(operation.Chapter, false);
                }
                else if (!sourceExists)
                {
                    // The source vanished after pre-flight; leave a recovery signal for integrity.
                    logger.LogWarning(
                        "Chapter file {SourcePath} disappeared after rename pre-flight; cannot move it to {TargetPath}.",
                        operation.CurrentPath,
                        operation.NewPath
                    );
                    requiresIntegrityRecovery = true;
                }
                else if (targetExists)
                {
                    // A concurrent rename created the target after pre-flight. Page-name equality is
                    // not enough to delete data: only a byte-for-byte identical duplicate may be
                    // removed. Anything else is preserved for integrity recovery.
                    if (
                        UpscaledChapterFileHelper.FilesAreByteIdentical(
                            operation.CurrentPath,
                            operation.NewPath
                        )
                    )
                    {
                        if (
                            !ArchiveFileSafety.TryDeleteDuplicateFile(
                                operation.CurrentPath,
                                operation.NewPath,
                                logger
                            )
                        )
                        {
                            // Same physical file through a symlinked directory/file alias, or the
                            // duplicate could not be removed: preserve both, do not touch target
                            // metadata, and recover later.
                            logger.LogWarning(
                                "Preserved byte-identical chapter file {SourcePath} and target {TargetPath} without deleting either or updating metadata because they could not be proven physically distinct or the duplicate could not be removed.",
                                operation.CurrentPath,
                                operation.NewPath
                            );
                            requiresIntegrityRecovery = true;
                        }
                        else
                        {
                            await UpscaledChapterFileHelper.EnsureSeriesMetadataAsync(
                                metadataHandling,
                                logger,
                                operation.NewPath,
                                newTitle,
                                cancellationToken
                            );
                            originalReady = true;
                            _ = chapterChangedNotifier.Notify(operation.Chapter, false);
                        }
                    }
                    else
                    {
                        logger.LogError(
                            "Chapter file already exists at target path: {TargetPath} and its bytes differ from {SourcePath}. Leaving both files untouched.",
                            operation.NewPath,
                            operation.CurrentPath
                        );
                        requiresIntegrityRecovery = true;
                    }
                }
                else
                {
                    // Create target directory if it doesn't exist
                    var targetDir = Path.GetDirectoryName(operation.NewPath);
                    if (targetDir != null && !Directory.Exists(targetDir))
                    {
                        fileSystem.CreateDirectory(targetDir);
                    }

                    // Update metadata in the source file before moving
                    await metadataHandling.WriteComicInfoAsync(
                        operation.CurrentPath,
                        operation.ExistingMetadata with
                        {
                            Series = newTitle,
                        }
                    );

                    // Move the main chapter file
                    fileSystem.Move(operation.CurrentPath, operation.NewPath);
                    originalReady = true;

                    _ = chapterChangedNotifier.Notify(operation.Chapter, false);
                }
            }
            catch (Exception ex)
            {
                requiresIntegrityRecovery = true;
                logger.LogError(
                    ex,
                    "Failed to move chapter {FileName} from {SourcePath} to {TargetPath}. Database changes have been committed.",
                    operation.Chapter.FileName,
                    operation.CurrentPath,
                    operation.NewPath
                );
            }

            if (!originalReady)
            {
                // The original did not reach the canonical path. Never move the upscaled archive in
                // this state. Only roll the row back to the old path when the old original still
                // exists; otherwise the row stays canonical and the old upscale is left untouched
                // (recovery may drop the dead row, but the preserved old archive remains intact).
                requiresIntegrityRecovery = true;
                bool oldOriginalStillExists =
                    File.Exists(operation.CurrentPath)
                    || fileSystem.FileExists(operation.CurrentPath);
                if (oldOriginalStillExists)
                {
                    bool restored = await TryRestoreChapterRelativePathAsync(
                        operation.Chapter,
                        operation.CurrentRelativePath
                    );
                    if (!restored)
                    {
                        logger.LogError(
                            "Chapter {FileName} relative path rollback failed; chapter {ChapterId} remains at canonical path {RelativePath} while the preserved original is at {SourcePath}. Old upscaled archive {UpscaledPath} was left untouched for manual/integrity recovery.",
                            operation.Chapter.FileName,
                            operation.Chapter.Id,
                            operation.Chapter.RelativePath,
                            operation.CurrentPath,
                            operation.CurrentUpscaledPath
                        );
                    }
                }
                else
                {
                    logger.LogError(
                        "Original chapter file {SourcePath} did not reach canonical target {TargetPath} and no preserved old original exists; leaving chapter {ChapterId} at relative path {RelativePath} and leaving old upscaled archive {UpscaledPath} untouched for integrity recovery.",
                        operation.CurrentPath,
                        operation.NewPath,
                        operation.Chapter.Id,
                        operation.Chapter.RelativePath,
                        operation.CurrentUpscaledPath
                    );
                }
            }
            else if (operation.CurrentUpscaledPath != null && operation.NewUpscaledPath != null)
            {
                // Handle upscaled file independently of the original move: a failure on one must not
                // strand the other under the old title.
                try
                {
                    bool handled =
                        await UpscaledChapterFileHelper.MoveUpscaledFileWithReconciliationAsync(
                            fileSystem,
                            metadataHandling,
                            logger,
                            operation.Chapter,
                            operation.CurrentUpscaledPath,
                            operation.NewUpscaledPath,
                            newTitle,
                            cancellationToken,
                            ownedSeriesTitles
                        );
                    if (handled)
                    {
                        _ = chapterChangedNotifier.Notify(operation.Chapter, true);
                    }

                    bool upscaledTargetExists =
                        fileSystem.FileExists(operation.NewUpscaledPath)
                        || File.Exists(operation.NewUpscaledPath);
                    if (
                        !upscaledTargetExists
                        || (
                            !handled
                            && !ArchiveFileSafety.PathsAreLexicallyEqual(
                                operation.CurrentUpscaledPath,
                                operation.NewUpscaledPath
                            )
                        )
                    )
                    {
                        requiresIntegrityRecovery = true;
                    }
                }
                catch (Exception ex)
                {
                    requiresIntegrityRecovery = true;
                    logger.LogError(
                        ex,
                        "Failed to move upscaled chapter {FileName} from {SourcePath} to {TargetPath}. Database changes have been committed.",
                        operation.Chapter.FileName,
                        operation.CurrentUpscaledPath,
                        operation.NewUpscaledPath
                    );
                }
            }

            // Clean up empty source directory
            if (sourceDir != null)
            {
                FileSystemHelpers.DeleteIfEmpty(sourceDir, logger);
            }
        }

        // Best-effort recovery signal when a post-commit file operation left files stranded or
        // differing; the integrity checker owns reconciling the library state.
        if (requiresIntegrityRecovery)
        {
            await TryEnqueueIntegrityRecoveryAsync(manga.Library);
        }

        // Clean up empty subdirectories in library paths
        _ = Task.Run(() =>
        {
            var pathsToClean = new[]
            {
                manga.Library.NotUpscaledLibraryPath,
                manga.Library.UpscaledLibraryPath,
            }
                .Where(path => path != null)
                .Distinct();

            foreach (var libraryPath in pathsToClean)
            {
                FileSystemHelpers.DeleteEmptySubfolders(libraryPath!, logger);
            }
        });

        progress?.Report(
            new MangaRenameProgress(
                renameOperations.Count,
                renameOperations.Count,
                RenamePhase.Completed,
                null
            )
        );

        return RenameResult.Ok;
    }

    /// <inheritdoc />
    public async Task ChangeChapterTitle(Chapter chapter, string newTitle)
    {
        await dbContext.Entry(chapter).Reference(c => c.Manga).LoadAsync();
        await dbContext.Entry(chapter.Manga).Reference(m => m.Library).LoadAsync();

        try
        {
            await metadataHandling.WriteComicInfoAsync(
                chapter.NotUpscaledFullPath,
                await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                    chapter.NotUpscaledFullPath
                ) with
                {
                    ChapterTitle = newTitle,
                }
            );

            if (chapter.IsUpscaled && chapter.UpscaledFullPath == null)
            {
                logger.LogWarning(
                    "Upscaled chapter file not found: {ChapterPath}",
                    chapter.UpscaledFullPath
                );
                return;
            }

            bool hasUpscaledFile =
                chapter.UpscaledFullPath != null
                && (
                    chapter.IsUpscaled
                    || File.Exists(chapter.UpscaledFullPath)
                    || fileSystem.FileExists(chapter.UpscaledFullPath)
                );

            if (hasUpscaledFile)
            {
                Library? library = chapter.Manga?.Library;
                bool rootsAliased =
                    library is not null
                    && (
                        await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                            library.NotUpscaledLibraryPath,
                            library.UpscaledLibraryPath,
                            logger
                        )
                    ).Action == ArchiveMutationDecision.Refuse;
                string upscaledPath = chapter.UpscaledFullPath!;
                bool upscaledAliasesOriginal =
                    ArchiveFileSafety.ClassifyPathIdentity(
                        chapter.NotUpscaledFullPath,
                        upscaledPath
                    ) != PathIdentity.Different;
                if (rootsAliased || upscaledAliasesOriginal)
                {
                    logger.LogWarning(
                        "Refusing to update upscaled chapter metadata at {UpscaledPath} for chapter {ChapterId} because its path aliases the original chapter {OriginalPath} (library roots aliased: {RootsAliased}). The original metadata was updated once at {OriginalPath}; the aliased upscaled path was left untouched to avoid rewriting the original through an alias.",
                        upscaledPath,
                        chapter.Id,
                        chapter.NotUpscaledFullPath,
                        rootsAliased,
                        chapter.NotUpscaledFullPath
                    );
                }
                else
                {
                    // The upscaled file exists on disk even when the row is not marked upscaled;
                    // keep its ComicInfo.xml in sync with the chapter title too.
                    await metadataHandling.WriteComicInfoAsync(
                        upscaledPath,
                        await metadataHandling.GetSeriesAndTitleFromComicInfoAsync(
                            upscaledPath
                        ) with
                        {
                            ChapterTitle = newTitle,
                        }
                    );
                }
            }
        }
        catch (XmlException ex)
        {
            logger.LogWarning(
                ex,
                "Error parsing ComicInfo XML for chapter {ChapterId} ({ChapterPath})",
                chapter.Id,
                chapter.RelativePath
            );
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error updating metadata for chapter {ChapterId} ({ChapterPath})",
                chapter.Id,
                chapter.RelativePath
            );
        }
    }

    private async Task<IReadOnlyCollection<string>> GetOwnedSeriesTitlesAsync(
        Manga manga,
        string? expectedTitle,
        CancellationToken cancellationToken
    )
    {
        var titles = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(manga.PrimaryTitle))
        {
            titles.Add(manga.PrimaryTitle);
        }

        if (!string.IsNullOrWhiteSpace(expectedTitle))
        {
            titles.Add(expectedTitle);
        }

        foreach (MangaAlternativeTitle alternative in manga.OtherTitles)
        {
            if (!string.IsNullOrWhiteSpace(alternative.Title))
            {
                titles.Add(alternative.Title);
            }
        }

        if (manga.Id != 0)
        {
            try
            {
                List<string> storedTitles = await dbContext
                    .MangaAlternativeTitles.Where(t => t.MangaId == manga.Id)
                    .Select(t => t.Title)
                    .ToListAsync(cancellationToken);
                foreach (string title in storedTitles)
                {
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        titles.Add(title);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not load stored alternative titles for manga {MangaId}; using loaded titles for upscaled target ownership verification.",
                    manga.Id
                );
            }
        }

        return titles;
    }

    private async Task<bool> TryRestoreChapterRelativePathAsync(
        Chapter chapter,
        string relativePath
    )
    {
        if (string.Equals(chapter.RelativePath, relativePath, StringComparison.Ordinal))
        {
            return true;
        }

        chapter.RelativePath = relativePath;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var entry = dbContext.Entry(chapter);
                if (entry.State == EntityState.Detached)
                {
                    dbContext.Chapters.Attach(chapter);
                    entry = dbContext.Entry(chapter);
                    entry.Property(c => c.RelativePath).IsModified = true;
                }

                await dbContext.SaveChangesAsync();
                return true;
            }
            catch (Exception ex)
            {
                if (attempt < 2)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to restore relative path of chapter {ChapterId} to {RelativePath} on attempt {Attempt}; retrying.",
                        chapter.Id,
                        relativePath,
                        attempt
                    );
                }
                else
                {
                    logger.LogError(
                        ex,
                        "Failed to restore relative path of chapter {ChapterId} to {RelativePath} after {Attempts} attempts; the row remains at its canonical path and the preserved original at the old path may be unassociated until manual recovery.",
                        chapter.Id,
                        relativePath,
                        2
                    );
                }
            }
        }

        return false;
    }

    private async Task TryEnqueueIntegrityRecoveryAsync(Library library) =>
        await LibraryIntegrityRecoveryScheduler.TryEnqueueAsync(
            dbContext,
            taskQueue,
            library,
            logger
        );

    private class ChapterRenameOperation
    {
        public required Chapter Chapter { get; set; }
        public required string CurrentPath { get; set; }
        public required string NewPath { get; set; }
        public required string? CurrentUpscaledPath { get; set; }
        public required string? NewUpscaledPath { get; set; }
        public required ExtractedMetadata ExistingMetadata { get; set; }
        public required string CurrentRelativePath { get; set; }
        public required string NewRelativePath { get; set; }
    }
}
