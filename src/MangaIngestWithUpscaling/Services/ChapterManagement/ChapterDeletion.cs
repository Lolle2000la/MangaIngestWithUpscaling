using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

[RegisterScoped]
public class ChapterDeletion(ApplicationDbContext dbContext, ILogger<ChapterDeletion> logger)
    : IChapterDeletion
{
    /// <inheritdoc/>
    /// <remarks>
    /// File deletions are validated against the library roots and the library's original-archive
    /// index. The chapter row is still removed from the context as before, even when a file deletion
    /// is refused and the file preserved for integrity recovery; the caller persists that removal.
    /// </remarks>
    public void DeleteChapter(Chapter chapter, bool deleteNormal, bool deleteUpscaled)
    {
        Library? library = chapter.Manga?.Library;
        if (library is null)
        {
            logger.LogWarning(
                "Skipping file deletion for chapter {ChapterId}: the chapter has no library. The chapter row is still removed from the context.",
                chapter.Id
            );
            dbContext.Chapters.Remove(chapter);
            return;
        }

        bool deleteNormalApplies = deleteNormal;
        bool deleteUpscaledApplies =
            deleteUpscaled
            && chapter.IsUpscaled
            && !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath);
        if (!deleteNormalApplies && !deleteUpscaledApplies)
        {
            dbContext.Chapters.Remove(chapter);
            return;
        }

        OriginalArchiveIndex protectedOriginals = LoadOriginalIndex(library);

        if (deleteNormalApplies)
        {
            DeleteNormalArchive(chapter, library, ref protectedOriginals);
        }

        if (deleteUpscaledApplies)
        {
            DeleteUpscaledArchive(chapter, library, ref protectedOriginals);
        }

        dbContext.Chapters.Remove(chapter);
    }

    /// <inheritdoc/>
    public void DeleteManga(Manga manga, bool deleteNormal, bool deleteUpscaled)
    {
        foreach (var chapter in manga.Chapters)
        {
            DeleteChapter(chapter, deleteNormal, deleteUpscaled);
        }

        dbContext.MangaSeries.Remove(manga);
    }

    private OriginalArchiveIndex LoadOriginalIndex(Library library)
    {
        try
        {
            // DeleteChapter is synchronous and called from Blazor UI handlers on the renderer
            // dispatcher thread. Run the async load off the caller's synchronization context so an
            // async EF continuation cannot be posted back to the blocked dispatcher thread.
            return Task.Run(() =>
                    OriginalArchiveIndex.LoadForLibraryAsync(
                        dbContext,
                        library,
                        CancellationToken.None
                    )
                )
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not load the original archive index for library {LibraryId}; refusing file deletions.",
                library.Id
            );
            return OriginalArchiveIndex.FromEntries(
                [],
                isComplete: false,
                failureReason: $"could not load the original archive index: {ex.Message}"
            );
        }
    }

    private void DeleteNormalArchive(
        Chapter chapter,
        Library library,
        ref OriginalArchiveIndex protectedOriginals
    )
    {
        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                library.NotUpscaledLibraryPath,
                out string normalPath,
                out string pathError
            )
        )
        {
            logger.LogError(
                "Refusing to delete normal chapter archive for chapter {ChapterId}: {Error}. The file was preserved.",
                chapter.Id,
                pathError
            );
            return;
        }

        // A normal archive is the chapter's own original: it may only be deleted when the index
        // proves it matches that chapter's recorded original and is distinct from every other
        // chapter's original.
        ArchiveDecision ownDecision = protectedOriginals.Evaluate(
            normalPath,
            chapter.Id,
            operationTargetsOwnOriginal: true,
            logger
        );
        if (ownDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to delete normal chapter archive {NormalPath} for chapter {ChapterId}: {Reason}. The file was preserved.",
                normalPath,
                chapter.Id,
                ownDecision.Reason
            );
            return;
        }

        if (!File.Exists(normalPath))
        {
            return;
        }

        protectedOriginals = RefreshIndex(protectedOriginals, library);
        ArchiveDecision decision = ArchiveMutationBoundary.DeleteFile(
            normalPath,
            library.NotUpscaledLibraryPath,
            logger,
            protectedOriginals,
            chapter.Id,
            operationTargetsOwnOriginal: true
        );
        if (decision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Normal chapter archive {NormalPath} for chapter {ChapterId} was preserved: {Reason}",
                normalPath,
                chapter.Id,
                decision.Reason
            );
            return;
        }

        var normalDir = Path.GetDirectoryName(normalPath);
        if (normalDir != null)
        {
            FileSystemHelpers.DeleteIfEmpty(normalDir, logger);
        }
    }

    private void DeleteUpscaledArchive(
        Chapter chapter,
        Library library,
        ref OriginalArchiveIndex protectedOriginals
    )
    {
        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return;
        }

        string upscaledRoot = library.UpscaledLibraryPath;
        // A preceding normal-archive delete invalidates the index it was evaluated with.
        protectedOriginals = RefreshIndex(protectedOriginals, library);

        // An upscaled archive must never be deleted when the upscaled root could alias the
        // not-upscaled root (same directory, symlink, case-only alias, bind mount or unverifiable
        // identity): the path could be a chapter's original, especially when deleteNormal is
        // false. Use the central mutation root policy, which runs the reversible bind-mount probe
        // and only proceeds when the roots are proven distinct; any refusal or unavailable probe
        // preserves the original. This refusal happens before any path lookup.
        ArchiveDecision rootDecision = EvaluateRootAliasPolicy(library);
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Reason}. The file was preserved.",
                chapter.Id,
                rootDecision.Reason
            );
            return;
        }

        if (
            !ChapterArchivePath.TryResolveForMutation(
                chapter,
                upscaledRoot,
                out string upscaledPath,
                out string pathError
            )
        )
        {
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Error}. The file was preserved.",
                chapter.Id,
                pathError
            );
            return;
        }

        // An upscaled archive is auxiliary content: it must be proven distinct from every recorded
        // original (including an internal symlink under the upscaled root pointing at another
        // chapter's original).
        ArchiveDecision protectedDecision = protectedOriginals.Evaluate(
            upscaledPath,
            chapter.Id,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (protectedDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to delete upscaled chapter archive {UpscaledPath} for chapter {ChapterId}: {Reason}. The file was preserved.",
                upscaledPath,
                chapter.Id,
                protectedDecision.Reason
            );
            return;
        }

        if (!File.Exists(upscaledPath))
        {
            return;
        }

        protectedOriginals = RefreshIndex(protectedOriginals, library);
        ArchiveDecision decision = ArchiveMutationBoundary.DeleteFile(
            upscaledPath,
            upscaledRoot,
            logger,
            protectedOriginals,
            chapter.Id,
            operationTargetsOwnOriginal: false
        );
        if (decision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Upscaled chapter archive {UpscaledPath} for chapter {ChapterId} was preserved: {Reason}",
                upscaledPath,
                chapter.Id,
                decision.Reason
            );
            return;
        }

        var upscaledDir = Path.GetDirectoryName(upscaledPath);
        if (upscaledDir != null)
        {
            FileSystemHelpers.DeleteIfEmpty(upscaledDir, logger);
        }
    }

    private ArchiveDecision EvaluateRootAliasPolicy(Library library)
    {
        string? notUpscaledRoot = library.NotUpscaledLibraryPath;
        string? upscaledRoot = library.UpscaledLibraryPath;
        if (string.IsNullOrWhiteSpace(notUpscaledRoot) || string.IsNullOrWhiteSpace(upscaledRoot))
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Refuse,
                "the not-upscaled and upscaled library roots are not both configured, so they cannot be proven distinct"
            );
        }

        try
        {
            // DeleteChapter is synchronous; run the async probe off the caller's synchronization
            // context so it cannot deadlock and always rethrow nothing (a probe failure refuses).
            return Task.Run(() =>
                    ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                        notUpscaledRoot,
                        upscaledRoot,
                        logger,
                        CancellationToken.None
                    )
                )
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Refuse,
                $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' could not be verified as distinct ({ex.Message})"
            );
        }
    }

    /// <summary>
    /// Returns a fresh index after a mutation invalidated it. A stale index is never rebuilt from
    /// its own possibly outdated entries (which would launder stale uncertainty into a complete
    /// index); it is reloaded from the database and fails closed when the reload is incomplete.
    /// </summary>
    private OriginalArchiveIndex RefreshIndex(OriginalArchiveIndex index, Library library)
    {
        if (!index.IsStale)
        {
            return index;
        }

        return LoadOriginalIndex(library);
    }
}
