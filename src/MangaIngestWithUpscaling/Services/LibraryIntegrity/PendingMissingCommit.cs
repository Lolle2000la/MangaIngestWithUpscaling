using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Testing;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Coordinator seam required by <see cref="PendingMissingCommit" /> to run the missing-chapter
/// commit protocol inside the coordinator's shared mutation-epoch/batch lifecycle. Explicit
/// implementation keeps the coordinator's own surface internal.
/// </summary>
internal interface IPendingMissingCommitCoordinator
{
    Task<(
        OriginalArchiveIndex? Index,
        LibraryScanCache.LibraryMutationCommitEpoch? Epoch
    )> EnsureMutationEpochAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken ct
    );

    void ActivateMutationBatchContext(LibraryScanCache.LibraryMutationCommitEpoch? epoch);

    Task PublishChapterOriginalIndexUpdateAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string? relativePath,
        string? fileName,
        CancellationToken cancellationToken
    );

    Task DisposeTransientEpochAsync(LibraryScanCache.LibraryMutationCommitEpoch? epoch);
}

/// <summary>
/// Owns the deferred missing-chapter commit protocol: draining the scan cache's observed missing
/// intents, opening one fresh commit context and mutation epoch, validating fresh complete filename
/// maps, root mutation policy, row ownership and expected-path absence, and only then removing the
/// chapter row and its guarded upscaled archive. The mutation-epoch/batch lifecycle itself stays in
/// <see cref="LibraryMutationEpochCoordinator" />, reached through the explicit coordinator seam.
/// </summary>
internal sealed class PendingMissingCommit
{
    private readonly LibraryMutationEpochContext _context;
    private readonly IPendingMissingCommitCoordinator _coordinator;

    public PendingMissingCommit(
        LibraryMutationEpochContext context,
        IPendingMissingCommitCoordinator coordinator
    )
    {
        _context = context;
        _coordinator = coordinator;
    }

    private static bool AreSameDatabase(ApplicationDbContext left, ApplicationDbContext right)
    {
        try
        {
            return string.Equals(
                    left.Database.ProviderName,
                    right.Database.ProviderName,
                    StringComparison.Ordinal
                )
                && string.Equals(
                    left.Database.GetConnectionString(),
                    right.Database.GetConnectionString(),
                    StringComparison.Ordinal
                );
        }
        catch
        {
            // If the database identity cannot be compared, prefer the fresh factory context.
            return true;
        }
    }

    /// <summary>
    /// Commits deferred missing-chapter removals under a single fresh mutation epoch. All intents
    /// are validated against fresh complete filename maps for every configured library root and
    /// the epoch's fresh complete original archive index: a chapter row (and its upscaled archive)
    /// is only removed when the current row still matches the observed intent, no expected original
    /// path exists, no fresh root filename search finds a verified owned original, and the fresh
    /// index proves the upscaled candidate safe to delete. Any unavailable/incomplete/poisoned
    /// epoch or incomplete root enumeration preserves every row and upscaled archive.
    /// </summary>
    /// <remarks>
    ///     Cooperative in-process writers that take the library mutation gate and use the archive
    ///     mutation boundary are serialized with this commit. External processes writing the same
    ///     library roots are not excluded between the fresh load/enumeration and a removal; this is
    ///     a known TOCTOU limitation, which is why every uncertain or incomplete observation fails
    ///     closed and preserves state.
    /// </remarks>
    internal async Task<bool> CommitPendingMissingChaptersAsync(
        Library library,
        LibraryScanCache scanCache,
        CancellationToken ct
    )
    {
        List<MissingChapterIntent> intents = scanCache.TakeMissingChapterIntents();
        if (intents.Count == 0)
        {
            return false;
        }

        _context.TestSeams.InvokeBeforeMissingCommitValidation();

        await using ApplicationDbContext freshCommitContext =
            await _context.DbContextFactory.CreateDbContextAsync(ct);
        ApplicationDbContext commitContext = AreSameDatabase(freshCommitContext, _context.DbContext)
            ? freshCommitContext
            : _context.DbContext;
        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await _coordinator.EnsureMutationEpochAsync(commitContext, library, scanCache, ct);
        if (epochIndex is null || epoch is null)
        {
            _context.Logger.LogWarning(
                "Refusing to commit missing chapter removals for library {LibraryName}: a fresh complete original archive index under the library mutation gate is unavailable. Preserving every chapter row and upscaled archive.",
                library.Name
            );
            return false;
        }

        _coordinator.ActivateMutationBatchContext(epoch);
        try
        {
            List<string> roots = LibraryIntegrityChecker.GetDistinctConfiguredLibraryRoots(library);
            if (!epoch.ValidateAllRootFilenameMapsComplete(roots, out string? rootFailure))
            {
                _context.Logger.LogWarning(
                    "Refusing to commit missing chapter removals for library {LibraryName}: {Reason}. Preserving every chapter row and upscaled archive.",
                    library.Name,
                    rootFailure
                );
                return false;
            }

            _context.TestSeams.InvokeAfterMissingCommitFilenameMapValidation();

            // Fresh root mutation policy revalidation for every relevant root (original and
            // upscaled when configured, plus fresh original availability for original-only
            // libraries) must pass before ANY row removal in this batch.
            if (
                !await _context.EnsureRootAllowsMutationAsync(
                    library,
                    "missing chapter removal",
                    scanCache,
                    ct
                )
            )
            {
                _context.Logger.LogWarning(
                    "Refusing to commit missing chapter removals for library {LibraryName}: the library root mutation policy refused the removal after filename validation. Preserving every chapter row and upscaled archive.",
                    library.Name
                );
                return false;
            }

            // Precompute the library-wide ownership title snapshot once; the fresh epoch index is
            // supplied per intent so ownership checks never iterate all library series.
            LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot titleSnapshot =
                await scanCache.GetCandidateOwnershipTitleSnapshotAsync(
                    commitContext,
                    library,
                    _context.Counters,
                    ct
                );

            // Load every intent's chapter row (with the navigation graphs the checks use) in one
            // query so the commit query count is bounded independent of the number of missing
            // chapters. Rows deleted/changed concurrently are rechecked against the captured intent.
            List<int> intentChapterIds = intents
                .Select(intent => intent.ChapterId)
                .Distinct()
                .ToList();
            List<Chapter> loadedChapters = await commitContext
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.OtherTitles)
                .Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .Where(c => intentChapterIds.Contains(c.Id))
                .ToListAsync(ct);
            var chaptersById = new Dictionary<int, Chapter>(loadedChapters.Count);
            foreach (Chapter loaded in loadedChapters)
            {
                chaptersById[loaded.Id] = loaded;
            }

            bool changed = false;
            foreach (MissingChapterIntent intent in intents.OrderBy(i => i.ChapterId))
            {
                ct.ThrowIfCancellationRequested();
                OriginalArchiveIndex? currentIndex = epoch.CurrentIndex;
                if (currentIndex is null)
                {
                    epoch.Poison();
                    _context.Logger.LogWarning(
                        "Stopping missing chapter commit for library {LibraryName} because the mutation epoch original archive index is unavailable; preserving the remaining chapter rows and upscaled archives.",
                        library.Name
                    );
                    break;
                }

                if (!chaptersById.TryGetValue(intent.ChapterId, out Chapter? chapter))
                {
                    continue;
                }

                int rowMangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
                int rowLibraryId =
                    chapter.Manga?.LibraryId != 0
                        ? chapter.Manga?.LibraryId ?? 0
                        : chapter.Manga?.Library?.Id ?? 0;
                if (
                    rowMangaId != intent.MangaId
                    || (rowLibraryId != 0 && library.Id != 0 && rowLibraryId != library.Id)
                    || !string.Equals(
                        chapter.RelativePath,
                        intent.RelativePath,
                        StringComparison.Ordinal
                    )
                    || !string.Equals(chapter.FileName, intent.FileName, StringComparison.Ordinal)
                    || chapter.IsUpscaled != intent.IsUpscaled
                )
                {
                    _context.Logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) because its row changed after the missing observation (observed manga {ObservedManga}, path '{ObservedPath}', fileName '{ObservedFileName}', isUpscaled {ObservedUpscaled}); never removing from a stale observation.",
                        chapter.FileName,
                        chapter.Id,
                        intent.MangaId,
                        intent.RelativePath,
                        intent.FileName,
                        intent.IsUpscaled
                    );
                    continue;
                }

                if (chapter.Manga is null)
                {
                    _context.Logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) because its manga navigation is unavailable during missing commit.",
                        chapter.FileName,
                        chapter.Id
                    );
                    continue;
                }

                if (
                    !currentIndex.TryBuildChapterEntryPaths(
                        rowMangaId,
                        chapter.RelativePath,
                        chapter.FileName,
                        out IReadOnlyList<string> expectedPaths
                    )
                    || expectedPaths.Count == 0
                )
                {
                    _context.Logger.LogWarning(
                        "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} because its expected original paths could not be built from the fresh original archive index.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    continue;
                }

                bool preserved = false;
                foreach (string expectedPath in expectedPaths)
                {
                    if (
                        File.Exists(expectedPath)
                        || ArchiveFileSafety.IsExistingDirectoryEntryOrLink(expectedPath)
                        || ArchiveFileSafety.IsUnresolvableLinkEntry(expectedPath)
                    )
                    {
                        _context.Logger.LogWarning(
                            "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because expected original path '{ExpectedPath}' exists or is an unverifiable entry/link.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle,
                            expectedPath
                        );
                        preserved = true;
                        break;
                    }
                }

                if (preserved)
                {
                    continue;
                }

                var skipUpscaledPaths = new List<string>();
                if (chapter.IsUpscaled)
                {
                    try
                    {
                        string? upscaledFullPath = chapter.UpscaledFullPath;
                        if (!string.IsNullOrEmpty(upscaledFullPath))
                        {
                            skipUpscaledPaths.Add(upscaledFullPath);
                        }
                    }
                    catch
                    {
                        // Unexpressible upscaled path; absolute paths below still apply.
                    }
                }

                if (!string.IsNullOrEmpty(library.UpscaledLibraryPath))
                {
                    try
                    {
                        skipUpscaledPaths.Add(
                            Path.Combine(library.UpscaledLibraryPath, chapter.RelativePath)
                        );
                    }
                    catch
                    {
                        // Ignore unconstructable path.
                    }

                    if (
                        !string.IsNullOrEmpty(chapter.FileName)
                        && !string.IsNullOrEmpty(chapter.Manga.PrimaryTitle)
                    )
                    {
                        try
                        {
                            skipUpscaledPaths.Add(
                                Path.Combine(
                                    library.UpscaledLibraryPath,
                                    ChapterArchivePath.Relative(
                                        chapter.Manga.PrimaryTitle,
                                        chapter.FileName
                                    )
                                )
                            );
                        }
                        catch
                        {
                            // Ignore unconstructable path.
                        }
                    }
                }

                bool MatchesOwnUpscaled(string path) =>
                    skipUpscaledPaths.Any(skip =>
                        LibraryIntegrityChecker.IsSameOrAliasPath(skip, path)
                    );

                var candidateNames = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(chapter.FileName))
                {
                    candidateNames.Add(chapter.FileName);
                }

                string relativeFileName = Path.GetFileName(chapter.RelativePath);
                if (!string.IsNullOrEmpty(relativeFileName))
                {
                    candidateNames.Add(relativeFileName);
                }

                List<string> mangaTitles = LibraryIntegrityChecker
                    .EnumerateMangaTitles(chapter.Manga)
                    .ToList();
                var seenCandidates = new HashSet<string>(
                    OperatingSystem.IsWindows()
                        ? StringComparer.OrdinalIgnoreCase
                        : StringComparer.Ordinal
                );
                foreach (string candidateName in candidateNames)
                {
                    if (preserved)
                    {
                        break;
                    }

                    foreach (string root in roots)
                    {
                        RootFilenameCandidateSnapshot snapshot = epoch.SearchRootFileName(
                            root,
                            candidateName
                        );
                        if (!snapshot.Complete)
                        {
                            _context.Logger.LogWarning(
                                snapshot.Error,
                                "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because the fresh filename map for root '{Root}' is incomplete.",
                                chapter.FileName,
                                chapter.Id,
                                chapter.Manga.PrimaryTitle,
                                root
                            );
                            preserved = true;
                            break;
                        }

                        foreach (string candidatePath in snapshot.Paths)
                        {
                            string candidateKey = PhysicalPathResolver.TryNormalizeFullPath(
                                candidatePath,
                                out string normalizedCandidate
                            )
                                ? normalizedCandidate
                                : candidatePath;
                            if (!seenCandidates.Add(candidateKey))
                            {
                                continue;
                            }

                            if (MatchesOwnUpscaled(candidatePath))
                            {
                                continue;
                            }

                            if (!File.Exists(candidatePath))
                            {
                                if (ArchiveFileSafety.IsUnresolvableLinkEntry(candidatePath))
                                {
                                    _context.Logger.LogWarning(
                                        "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because same-named original candidate '{CandidatePath}' is an unresolvable link entry.",
                                        chapter.FileName,
                                        chapter.Id,
                                        chapter.Manga.PrimaryTitle,
                                        candidatePath
                                    );
                                    preserved = true;
                                    break;
                                }

                                continue;
                            }

                            string candidateRelative;
                            try
                            {
                                candidateRelative = Path.GetRelativePath(
                                    library.NotUpscaledLibraryPath,
                                    candidatePath
                                );
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _context.Logger.LogWarning(
                                    ex,
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because candidate '{CandidatePath}' could not be related to the library root.",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath
                                );
                                preserved = true;
                                break;
                            }

                            LibraryIntegrityChecker.CandidateOwnershipContext ownership =
                                LibraryIntegrityChecker.CreateCandidateOwnershipContext(
                                    library,
                                    chapter.Manga,
                                    mangaTitles,
                                    titleSnapshot,
                                    currentIndex,
                                    unverifiableReason: null
                                );
                            LibraryIntegrityChecker.CandidateOwnershipResult ownershipResult =
                                await _context.EvaluateCandidateOwnershipAsync(
                                    ownership,
                                    candidatePath,
                                    candidateRelative,
                                    chapter.Id
                                );
                            if (
                                ownershipResult.Rejection
                                == LibraryIntegrityChecker
                                    .CandidateOwnershipRejection
                                    .IndexUnverifiable
                            )
                            {
                                _context.Logger.LogWarning(
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because candidate ownership of '{CandidatePath}' could not be verified ({Reason}).",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath,
                                    ownershipResult.UnverifiableReason
                                );
                                preserved = true;
                                break;
                            }

                            if (
                                ownershipResult.Rejection
                                == LibraryIntegrityChecker
                                    .CandidateOwnershipRejection
                                    .OtherChapterOriginal
                            )
                            {
                                // Only a candidate proven to be another chapter's indexed original
                                // may be ignored; every other ownership outcome (owned, not owned,
                                // conflicting or unknown/unreadable metadata) preserves this
                                // chapter and its upscaled archive, matching the Unverified policy.
                                continue;
                            }

                            if (ownershipResult.IsOwned)
                            {
                                _context.Logger.LogWarning(
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because an owned original archive remains or appeared at '{CandidatePath}'.",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath
                                );
                            }
                            else
                            {
                                _context.Logger.LogWarning(
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because a same-named candidate '{CandidatePath}' could not be verified as another chapter's original (ownership: {Rejection}).",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath,
                                    ownershipResult.Rejection
                                );
                            }

                            preserved = true;
                            break;
                        }

                        if (preserved)
                        {
                            break;
                        }
                    }
                }

                if (preserved)
                {
                    continue;
                }

                string? upscaledPathToDelete = null;
                if (chapter.IsUpscaled)
                {
                    try
                    {
                        string? upscaledFullPath = chapter.UpscaledFullPath;
                        if (
                            !string.IsNullOrEmpty(library.UpscaledLibraryPath)
                            && upscaledFullPath is not null
                            && File.Exists(upscaledFullPath)
                        )
                        {
                            ArchiveDecision deleteGuard = currentIndex.Evaluate(
                                upscaledFullPath,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                _context.Logger
                            );
                            if (deleteGuard.Action != ArchiveMutationDecision.Proceed)
                            {
                                _context.Logger.LogWarning(
                                    "Refusing to delete upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as the original archive or could not be verified distinct from it. Preserving it.",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    upscaledFullPath
                                );
                            }
                            else
                            {
                                upscaledPathToDelete = upscaledFullPath;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _context.Logger.LogError(
                            ex,
                            "Failed to determine whether upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} can be deleted. Preserving the upscaled archive.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );
                    }
                }

                _context.TestSeams.InvokeBeforeMissingChapterRowRemoval(chapter.Id);
                if (
                    !await _context.EnsureRootAllowsMutationAsync(
                        library,
                        "missing chapter removal",
                        scanCache,
                        ct
                    )
                )
                {
                    _context.Logger.LogWarning(
                        "Refusing missing chapter removal for chapter {chapterFileName} ({chapterId}) of {seriesTitle} in library {LibraryName} because the library root mutation policy refused the removal at row-removal time. Preserving this and all remaining chapter rows and upscaled archives.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        library.Name
                    );
                    break;
                }

                _context.Logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Removing.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );

                int removedChapterId = chapter.Id;
                int removedMangaId = rowMangaId;
                string seriesTitle = chapter.Manga.PrimaryTitle;
                epoch.Batch.MarkMutationStarting();
                commitContext.Remove(chapter);
                try
                {
                    await commitContext.SaveChangesAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    try
                    {
                        commitContext.Entry(chapter).State = EntityState.Unchanged;
                    }
                    catch
                    {
                        // Restoring tracker state is best effort; the persisted row is untouched.
                    }

                    epoch.Poison();
                    throw;
                }
                catch (Exception ex)
                {
                    try
                    {
                        commitContext.Entry(chapter).State = EntityState.Unchanged;
                    }
                    catch
                    {
                        // Restoring tracker state is best effort; the persisted row is untouched.
                    }

                    epoch.Poison();
                    _context.Logger.LogError(
                        ex,
                        "Failed to remove chapter {chapterFileName} ({chapterId}) of {seriesTitle} from database. Preserving its upscaled archive.",
                        chapter.FileName,
                        chapter.Id,
                        seriesTitle
                    );
                    break;
                }

                chaptersById.Remove(removedChapterId);
                changed = true;
                if (!epoch.TryReplaceChapterEntries(removedChapterId, Array.Empty<string>()))
                {
                    epoch.Poison();
                }

                await _coordinator.PublishChapterOriginalIndexUpdateAsync(
                    commitContext,
                    library,
                    scanCache,
                    removedChapterId,
                    removedMangaId,
                    relativePath: null,
                    fileName: null,
                    ct
                );

                if (upscaledPathToDelete is not null)
                {
                    bool rootAllowed = await _context.EnsureRootAllowsMutationAsync(
                        library,
                        "upscaled archive removal",
                        scanCache,
                        ct
                    );
                    bool deleted =
                        rootAllowed
                        && await _context.DeleteArchiveWithEpochAsync(
                            upscaledPathToDelete,
                            library.UpscaledLibraryPath!,
                            library,
                            scanCache,
                            epoch,
                            removedChapterId,
                            operationTargetsOwnOriginal: false,
                            "upscaled archive removal",
                            ct
                        );
                    if (!deleted)
                    {
                        _context.Logger.LogWarning(
                            "Refusing to delete upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as the original archive or could not be verified safe to delete. Preserving it.",
                            chapter.FileName,
                            chapter.Id,
                            seriesTitle,
                            upscaledPathToDelete
                        );
                    }
                }
            }

            return changed;
        }
        finally
        {
            await _coordinator.DisposeTransientEpochAsync(epoch);
        }
    }
}

internal sealed record MissingChapterIntent(
    int ChapterId,
    int MangaId,
    string RelativePath,
    string FileName,
    bool IsUpscaled
);
