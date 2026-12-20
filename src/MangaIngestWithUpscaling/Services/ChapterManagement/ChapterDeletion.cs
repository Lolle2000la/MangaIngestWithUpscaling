using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

[RegisterScoped]
public class ChapterDeletion(ApplicationDbContext dbContext, ILogger<ChapterDeletion> logger)
    : IChapterDeletion
{
    /// <inheritdoc />
    public async Task<ChapterDeletionResult> DeleteChapterAsync(
        Chapter chapter,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chapter);
        cancellationToken.ThrowIfCancellationRequested();
        Library? library = chapter.Manga?.Library;
        var files = new List<ChapterFileDeletionResult>();
        bool rowRemoved = false;
        string? error = null;

        bool deleteNormalRequested = deleteNormal && library is not null;
        bool deleteUpscaledRequested = deleteUpscaled && chapter.IsUpscaled && library is not null;
        string?[] roots = library is null ? [] : LibraryMutationValidation.ConfiguredRoots(library);
        ArchiveDecision? upscaledRootDecision = null;
        if (deleteUpscaledRequested)
        {
            upscaledRootDecision = await EvaluateRootAliasPolicyAsync(library!, cancellationToken)
                .ConfigureAwait(false);
        }

        LibraryMutationSession? session = null;
        if (
            library is not null
            && roots.Length > 0
            && (deleteNormalRequested || deleteUpscaledRequested)
        )
        {
            session = await AcquireDeletionSessionAsync(library, cancellationToken)
                .ConfigureAwait(false);
        }

        try
        {
            if (library is not null)
            {
                if (deleteNormalRequested)
                {
                    files.Add(
                        await DeleteNormalArchiveAsync(
                                chapter,
                                library,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                if (deleteUpscaledRequested)
                {
                    files.Add(
                        await DeleteUpscaledArchiveAsync(
                                chapter,
                                library,
                                upscaledRootDecision,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }
            }
            else
            {
                logger.LogWarning(
                    "Skipping file deletion for chapter {ChapterId}: the chapter has no library. The chapter row is still removed from the context.",
                    chapter.Id
                );
            }

            dbContext.Chapters.Remove(chapter);
            if (session is not null)
            {
                try
                {
                    await SaveChangesOffContextAsync(cancellationToken).ConfigureAwait(false);
                    session.MarkMutationStarting();
                    rowRemoved = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to remove chapter {ChapterId} after file deletion processing.",
                        chapter.Id
                    );
                    error = ex.Message;
                }
            }
            else
            {
                try
                {
                    await LibraryGraphMutationVersioning
                        .SaveGraphChangesAsync(
                            dbContext,
                            roots,
                            token => SaveChangesOffContextAsync(token),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    rowRemoved = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to remove chapter {ChapterId} without a held library mutation session.",
                        chapter.Id
                    );
                    error = ex.Message;
                }
            }
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        return new ChapterDeletionResult(chapter.Id, rowRemoved, files, error);
    }

    /// <inheritdoc />
    public async Task<UpscaledFileDeletionResult> DeleteUpscaledFileAsync(
        Chapter chapter,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(chapter);
        cancellationToken.ThrowIfCancellationRequested();
        if (!chapter.IsUpscaled)
        {
            return new UpscaledFileDeletionResult(
                chapter.Id,
                null,
                ChapterFileDeletionStatus.AlreadyAbsent,
                true,
                "the chapter is not marked as upscaled"
            );
        }

        Library? library = chapter.Manga?.Library;
        if (library is null)
        {
            logger.LogWarning(
                "Refusing to delete upscaled archive for chapter {ChapterId}: the chapter has no library.",
                chapter.Id
            );
            return new UpscaledFileDeletionResult(
                chapter.Id,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                "the chapter has no library"
            );
        }

        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return new UpscaledFileDeletionResult(
                chapter.Id,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                "the upscaled library root is not configured"
            );
        }

        string upscaledRoot = library.UpscaledLibraryPath;
        ArchiveDecision rootDecision = await EvaluateRootAliasPolicyAsync(
                library,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (rootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Reason}. The file was preserved.",
                chapter.Id,
                rootDecision.Reason
            );
            return new UpscaledFileDeletionResult(
                chapter.Id,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                rootDecision.Reason
            );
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
            return new UpscaledFileDeletionResult(
                chapter.Id,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                pathError
            );
        }

        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        LibraryMutationSession? session = await AcquireDeletionSessionAsync(
                library,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (session is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            logger.LogError(
                "Refusing to delete upscaled chapter archive {UpscaledPath} for chapter {ChapterId}: {Reason}. The file was preserved.",
                upscaledPath,
                chapter.Id,
                reason
            );
            return new UpscaledFileDeletionResult(
                chapter.Id,
                upscaledPath,
                ChapterFileDeletionStatus.PreservedRefused,
                false,
                reason
            );
        }

        try
        {
            bool existed = File.Exists(upscaledPath);
            ArchiveDecision decision;
            try
            {
                decision = await session
                    .DeleteFileWithHeldGateAsync(
                        upscaledPath,
                        upscaledRoot,
                        logger,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        cancellationToken: cancellationToken,
                        invalidateProtectedOriginals: false
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to delete upscaled archive {UpscaledPath} for chapter {ChapterId}. The file was preserved.",
                    upscaledPath,
                    chapter.Id
                );
                return new UpscaledFileDeletionResult(
                    chapter.Id,
                    upscaledPath,
                    ChapterFileDeletionStatus.Failed,
                    false,
                    ex.Message
                );
            }

            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Upscaled chapter archive {UpscaledPath} for chapter {ChapterId} was preserved: {Reason}",
                    upscaledPath,
                    chapter.Id,
                    decision.Reason
                );
                return new UpscaledFileDeletionResult(
                    chapter.Id,
                    upscaledPath,
                    MapDeletionDecision(decision.Action),
                    false,
                    decision.Reason
                );
            }

            if (existed)
            {
                string? cleanupDirectory = Path.GetDirectoryName(upscaledPath);
                if (cleanupDirectory is not null)
                {
                    EmptyDirectoryCleanup.DeleteIfEmpty(
                        cleanupDirectory,
                        logger,
                        roots,
                        session.MarkMutationStarting
                    );
                }
            }

            chapter.IsUpscaled = false;
            try
            {
                await SaveChangesOffContextAsync(cancellationToken).ConfigureAwait(false);
                session.MarkMutationStarting();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                chapter.IsUpscaled = true;
                throw;
            }
            catch (Exception ex)
            {
                chapter.IsUpscaled = true;
                logger.LogError(
                    ex,
                    "Deleted upscaled chapter archive {UpscaledPath} for chapter {ChapterId} but failed to clear IsUpscaled.",
                    upscaledPath,
                    chapter.Id
                );
                return new UpscaledFileDeletionResult(
                    chapter.Id,
                    upscaledPath,
                    ChapterFileDeletionStatus.Failed,
                    false,
                    ex.Message
                );
            }

            return new UpscaledFileDeletionResult(
                chapter.Id,
                upscaledPath,
                existed
                    ? ChapterFileDeletionStatus.Deleted
                    : ChapterFileDeletionStatus.AlreadyAbsent,
                true,
                decision.Reason
            );
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<MangaDeletionResult> DeleteMangaAsync(
        Manga manga,
        bool deleteNormal,
        bool deleteUpscaled,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(manga);
        cancellationToken.ThrowIfCancellationRequested();

        var mangaEntry = dbContext.Entry(manga);
        if (!mangaEntry.Collection(m => m.Chapters).IsLoaded)
        {
            await mangaEntry
                .Collection(m => m.Chapters)
                .LoadAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        if (manga.Library is null && !mangaEntry.Reference(m => m.Library).IsLoaded)
        {
            await mangaEntry
                .Reference(m => m.Library)
                .LoadAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        Library? library = manga.Library;
        string?[] roots = library is null ? [] : LibraryMutationValidation.ConfiguredRoots(library);
        List<Chapter> chapters = manga.Chapters.ToList();
        ArchiveDecision? upscaledRootDecision = null;
        if (deleteUpscaled && library is not null && chapters.Any(chapter => chapter.IsUpscaled))
        {
            upscaledRootDecision = await EvaluateRootAliasPolicyAsync(library, cancellationToken)
                .ConfigureAwait(false);
        }

        LibraryMutationSession? session = null;
        if (library is not null && roots.Length > 0 && (deleteNormal || deleteUpscaled))
        {
            session = await AcquireDeletionSessionAsync(library, cancellationToken)
                .ConfigureAwait(false);
        }

        var chapterFiles = new List<(Chapter Chapter, List<ChapterFileDeletionResult> Files)>();
        bool rowRemoved = false;
        string? error = null;
        try
        {
            foreach (Chapter chapter in chapters)
            {
                var files = new List<ChapterFileDeletionResult>();
                if (library is not null && deleteNormal)
                {
                    files.Add(
                        await DeleteNormalArchiveAsync(
                                chapter,
                                library,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                if (library is not null && deleteUpscaled && chapter.IsUpscaled)
                {
                    files.Add(
                        await DeleteUpscaledArchiveAsync(
                                chapter,
                                library,
                                upscaledRootDecision,
                                session,
                                roots,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                chapterFiles.Add((chapter, files));
            }

            foreach (Chapter chapter in chapters)
            {
                dbContext.Chapters.Remove(chapter);
            }

            dbContext.MangaSeries.Remove(manga);
            if (session is not null)
            {
                try
                {
                    await SaveChangesOffContextAsync(cancellationToken).ConfigureAwait(false);
                    session.MarkMutationStarting();
                    rowRemoved = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to remove manga {MangaId} and its chapters after file deletion processing.",
                        manga.Id
                    );
                    error = ex.Message;
                }
            }
            else
            {
                try
                {
                    await LibraryGraphMutationVersioning
                        .SaveGraphChangesAsync(
                            dbContext,
                            roots,
                            token => SaveChangesOffContextAsync(token),
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    rowRemoved = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to remove manga {MangaId} and its chapters without a held library mutation session.",
                        manga.Id
                    );
                    error = ex.Message;
                }
            }
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        return new MangaDeletionResult(
            manga.Id,
            rowRemoved,
            chapterFiles
                .Select(item => new ChapterDeletionResult(item.Chapter.Id, rowRemoved, item.Files))
                .ToList(),
            error
        );
    }

    private Task SaveChangesOffContextAsync(CancellationToken cancellationToken) =>
        Task.Run(() => dbContext.SaveChangesAsync(cancellationToken), cancellationToken);

    private async Task<LibraryMutationSession?> AcquireDeletionSessionAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        if (roots.Length == 0)
        {
            return null;
        }

        return await LibraryMutationSession
            .TryAcquireAsync(
                roots,
                snapshot: null,
                freshOriginalsLoader: token =>
                    Task.Run(
                        () => OriginalArchiveIndex.LoadForLibraryAsync(dbContext, library, token),
                        token
                    ),
                logger,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<ArchiveDecision> EvaluateRootAliasPolicyAsync(
        Library library,
        CancellationToken cancellationToken
    )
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
            return await Task.Run(
                    () =>
                        ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                            notUpscaledRoot,
                            upscaledRoot,
                            logger,
                            cancellationToken
                        ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ArchiveDecision(
                ArchiveMutationDecision.Refuse,
                $"the not-upscaled root '{notUpscaledRoot}' and upscaled root '{upscaledRoot}' could not be verified as distinct ({ex.Message})"
            );
        }
    }

    private async Task<ChapterFileDeletionResult> DeleteNormalArchiveAsync(
        Chapter chapter,
        Library library,
        LibraryMutationSession? session,
        IReadOnlyCollection<string?> roots,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath))
        {
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                "the not-upscaled library root is not configured"
            );
        }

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
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                pathError
            );
        }

        if (session is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                normalPath,
                ChapterFileDeletionStatus.PreservedRefused,
                reason
            );
        }

        bool existed = File.Exists(normalPath);
        try
        {
            ArchiveDecision decision = await session
                .DeleteFileWithHeldGateAsync(
                    normalPath,
                    library.NotUpscaledLibraryPath,
                    logger,
                    chapter.Id,
                    operationTargetsOwnOriginal: true,
                    cancellationToken: cancellationToken,
                    invalidateProtectedOriginals: false
                )
                .ConfigureAwait(false);
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Normal chapter archive {NormalPath} for chapter {ChapterId} was preserved: {Reason}",
                    normalPath,
                    chapter.Id,
                    decision.Reason
                );
                return new ChapterFileDeletionResult(
                    ChapterDeletionFileKind.Normal,
                    normalPath,
                    MapDeletionDecision(decision.Action),
                    decision.Reason
                );
            }

            if (existed)
            {
                string? cleanupDirectory = Path.GetDirectoryName(normalPath);
                if (cleanupDirectory is not null)
                {
                    EmptyDirectoryCleanup.DeleteIfEmpty(
                        cleanupDirectory,
                        logger,
                        roots,
                        session.MarkMutationStarting
                    );
                }
            }

            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                normalPath,
                existed
                    ? ChapterFileDeletionStatus.Deleted
                    : ChapterFileDeletionStatus.AlreadyAbsent,
                decision.Reason
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to delete normal chapter archive {NormalPath} for chapter {ChapterId}. The file was preserved.",
                normalPath,
                chapter.Id
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Normal,
                normalPath,
                ChapterFileDeletionStatus.Failed,
                ex.Message
            );
        }
    }

    private async Task<ChapterFileDeletionResult> DeleteUpscaledArchiveAsync(
        Chapter chapter,
        Library library,
        ArchiveDecision? rootDecision,
        LibraryMutationSession? session,
        IReadOnlyCollection<string?> roots,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                "the upscaled library root is not configured"
            );
        }

        string upscaledRoot = library.UpscaledLibraryPath;
        if (rootDecision is null || rootDecision.Value.Action != ArchiveMutationDecision.Proceed)
        {
            string reason = rootDecision?.Reason
                ?? "the upscaled library root aliases the not-upscaled root or could not be verified as distinct";
            logger.LogError(
                "Refusing to delete upscaled chapter archive for chapter {ChapterId}: {Reason}. The file was preserved.",
                chapter.Id,
                reason
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                reason
            );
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
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                null,
                ChapterFileDeletionStatus.PreservedRefused,
                pathError
            );
        }

        if (session is null)
        {
            const string reason =
                "a current complete versioned original archive index could not be loaded under the library mutation gate";
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                upscaledPath,
                ChapterFileDeletionStatus.PreservedRefused,
                reason
            );
        }

        bool existed = File.Exists(upscaledPath);
        try
        {
            ArchiveDecision decision = await session
                .DeleteFileWithHeldGateAsync(
                    upscaledPath,
                    upscaledRoot,
                    logger,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken,
                    invalidateProtectedOriginals: false
                )
                .ConfigureAwait(false);
            if (decision.Action != ArchiveMutationDecision.Proceed)
            {
                logger.LogError(
                    "Upscaled chapter archive {UpscaledPath} for chapter {ChapterId} was preserved: {Reason}",
                    upscaledPath,
                    chapter.Id,
                    decision.Reason
                );
                return new ChapterFileDeletionResult(
                    ChapterDeletionFileKind.Upscaled,
                    upscaledPath,
                    MapDeletionDecision(decision.Action),
                    decision.Reason
                );
            }

            if (existed)
            {
                string? cleanupDirectory = Path.GetDirectoryName(upscaledPath);
                if (cleanupDirectory is not null)
                {
                    EmptyDirectoryCleanup.DeleteIfEmpty(
                        cleanupDirectory,
                        logger,
                        roots,
                        session.MarkMutationStarting
                    );
                }
            }

            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                upscaledPath,
                existed
                    ? ChapterFileDeletionStatus.Deleted
                    : ChapterFileDeletionStatus.AlreadyAbsent,
                decision.Reason
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to delete upscaled chapter archive {UpscaledPath} for chapter {ChapterId}. The file was preserved.",
                upscaledPath,
                chapter.Id
            );
            return new ChapterFileDeletionResult(
                ChapterDeletionFileKind.Upscaled,
                upscaledPath,
                ChapterFileDeletionStatus.Failed,
                ex.Message
            );
        }
    }

    private static ChapterFileDeletionStatus MapDeletionDecision(ArchiveMutationDecision action) =>
        action switch
        {
            ArchiveMutationDecision.Refuse or ArchiveMutationDecision.Unavailable =>
                ChapterFileDeletionStatus.PreservedRefused,
            ArchiveMutationDecision.Preserve or ArchiveMutationDecision.NeedsRecovery =>
                ChapterFileDeletionStatus.PreservedForRecovery,
            _ => ChapterFileDeletionStatus.Failed,
        };
}
