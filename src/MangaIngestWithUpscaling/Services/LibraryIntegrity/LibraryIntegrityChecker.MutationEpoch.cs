using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.Analysis;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.Analysis;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.CbzConversion;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

public partial class LibraryIntegrityChecker
{
    internal sealed class ActiveMutationBatch
    {
        public required int LibraryId { get; init; }
        public required LibraryScanCache.LibraryMutationCommitEpoch Epoch { get; init; }
        public required LibraryMutationBatch Batch { get; init; }
        public required bool TransientEpoch { get; init; }
        public ActiveMutationBatch? Parent { get; set; }
        public int Depth { get; set; }
        public bool Released { get; set; }
    }

    /// <summary>
    /// Ambient per-logical-operation stack of held mutation batches. Nested guarded calls in the
    /// same logical operation reuse the already-held batch (the library gate is not reentrant);
    /// sibling parallel chapter workers start with no batch and each acquire their own only around
    /// an actual mutation.
    /// </summary>
    private readonly AsyncLocal<ActiveMutationBatch?> _activeMutationBatches = new();

    /// <summary>
    /// Activates the batch lease returned by <see cref="EnsureMutationEpochAsync" /> in the
    /// caller's async context. AsyncLocal values set inside an async helper do not flow back to the
    /// awaiting caller, so the caller must publish the lease in its own context before making
    /// nested guarded calls or disposing it.
    /// </summary>
    private void ActivateMutationBatchContext(LibraryScanCache.LibraryMutationCommitEpoch? epoch)
    {
        if (epoch is null)
        {
            return;
        }

        ActiveMutationBatch? state = epoch.ActiveBatchScope;
        if (
            state is not null
            && !state.Released
            && ReferenceEquals(state.Epoch, epoch)
            && !ReferenceEquals(_activeMutationBatches.Value, state)
        )
        {
            _activeMutationBatches.Value = state;
        }
    }

    private ActiveMutationBatch? FindActiveMutationBatch(int libraryId)
    {
        ActiveMutationBatch? state = _activeMutationBatches.Value;
        while (state is not null)
        {
            if (!state.Released && state.LibraryId == libraryId)
            {
                return state;
            }

            state = state.Parent;
        }

        return null;
    }

    private ActiveMutationBatch? FindActiveStateForEpoch(
        LibraryScanCache.LibraryMutationCommitEpoch epoch
    )
    {
        ActiveMutationBatch? state = _activeMutationBatches.Value;
        while (state is not null)
        {
            if (!state.Released && ReferenceEquals(state.Epoch, epoch))
            {
                return state;
            }

            state = state.Parent;
        }

        return null;
    }

    private void RemoveActiveState(ActiveMutationBatch target)
    {
        ActiveMutationBatch? previous = null;
        ActiveMutationBatch? current = _activeMutationBatches.Value;
        while (current is not null)
        {
            if (ReferenceEquals(current, target))
            {
                if (previous is null)
                {
                    _activeMutationBatches.Value = current.Parent;
                }
                else
                {
                    previous.Parent = current.Parent;
                }

                return;
            }

            previous = current;
            current = current.Parent;
        }
    }

    /// <summary>
    /// Acquires a library mutation batch lease for one guarded mutation operation and returns the
    /// cached epoch snapshot verified/refreshed under that held gate. The gate is NOT held between
    /// operations: every call acquires it, checks the epoch snapshot is still current (versions,
    /// stale/complete state), reloads fresh when another writer mutated the library, and returns a
    /// lease that publishes the version bump and releases the gate when disposed. Nested calls in
    /// the same logical operation share the held batch instead of re-acquiring the non-reentrant
    /// library gate. Callers release via <see cref="DisposeTransientEpochAsync" /> (the shared
    /// finally seam) which finalizes the outermost lease.
    /// </summary>
    private async Task<(
        OriginalArchiveIndex? Index,
        LibraryScanCache.LibraryMutationCommitEpoch? Epoch
    )> EnsureMutationEpochAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken ct
    )
    {
        ActiveMutationBatch? existing = FindActiveMutationBatch(library.Id);
        if (existing is not null)
        {
            // Reusing the active batch must only happen for a usable epoch snapshot. A poisoned or
            // otherwise unavailable nested epoch refuses without taking an extra depth reference,
            // so the outer operation's finally seam still finalizes and releases the one held batch.
            OriginalArchiveIndex? existingIndex = existing.Epoch.CurrentIndex;
            if (existingIndex is null)
            {
                return (null, null);
            }

            existing.Depth++;
            return (existingIndex, existing.Epoch);
        }

        LibraryMutationBatch batch;
        try
        {
            batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                [library.NotUpscaledLibraryPath, library.UpscaledLibraryPath],
                ct
            );
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null);
        }

        try
        {
            (
                OriginalArchiveIndex? index,
                LibraryScanCache.LibraryMutationCommitEpoch? epoch
            ) epochResult;
            if (scanCache is not null)
            {
                epochResult = await scanCache.AcquireEpochUnderHeldBatchAsync(
                    context,
                    library,
                    _counters,
                    ct
                );
            }
            else
            {
                (
                    LibraryScanCache.LibraryMutationCommitEpoch? transientEpoch,
                    OriginalArchiveIndex? transientIndex,
                    _
                ) = await LibraryScanCache.LibraryMutationCommitEpoch.CreateUnderHeldBatchAsync(
                    cache: null,
                    context,
                    library,
                    _counters,
                    ct
                );
                epochResult = (transientIndex, transientEpoch);
            }

            if (epochResult.index is null || epochResult.epoch is null)
            {
                await batch.DisposeAsync();
                return (null, null);
            }

            var state = new ActiveMutationBatch
            {
                LibraryId = library.Id,
                Epoch = epochResult.epoch,
                Batch = batch,
                TransientEpoch = scanCache is null,
                Parent = _activeMutationBatches.Value,
                Depth = 1,
            };
            epochResult.epoch.AttachBatch(batch);
            epochResult.epoch.ActiveBatchScope = state;
            return (epochResult.index, epochResult.epoch);
        }
        catch
        {
            await batch.DisposeAsync();
            throw;
        }
    }

    private async Task DisposeTransientEpochAsync(
        LibraryScanCache.LibraryMutationCommitEpoch? epoch
    )
    {
        if (epoch is null)
        {
            return;
        }

        ActiveMutationBatch? state = FindActiveStateForEpoch(epoch) ?? epoch.ActiveBatchScope;
        if (state is null)
        {
            if (epoch.IsTransient)
            {
                await epoch.DisposeAsync();
            }

            return;
        }

        state.Depth--;
        if (state.Depth > 0)
        {
            return;
        }

        state.Released = true;
        RemoveActiveState(state);

        LibraryScanCache.LibraryMutationCommitEpoch epochToFinalize = state.Epoch;
        LibraryMutationBatch batch = state.Batch;
        if (ReferenceEquals(epochToFinalize.ActiveBatchScope, state))
        {
            epochToFinalize.ActiveBatchScope = null;
        }
        try
        {
            if (batch.MutationStarted)
            {
                try
                {
                    epochToFinalize.PublishBatchMutationVersionAndRefreshBaseline(batch);
                }
                catch
                {
                    epochToFinalize.Poison();
                }
            }
        }
        finally
        {
            epochToFinalize.DetachBatch(batch);
            if (state.TransientEpoch)
            {
                epochToFinalize.Dispose();
            }

            await batch.DisposeAsync();
        }
    }

    private async Task PublishChapterOriginalIndexUpdateAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string? relativePath,
        string? fileName,
        CancellationToken cancellationToken
    )
    {
        if (scanCache is null || library.Id == 0)
        {
            InvalidateSharedOriginalIndex(library, scanCache);
            return;
        }

        LibraryScanCache.LibraryMutationCommitEpoch? activeEpoch = scanCache.GetActiveMutationEpoch(
            library.Id
        );
        const int maxCachedDeltaPublishAttempts = 3;
        IReadOnlyList<string>? resolvedPaths = null;
        OriginalArchiveIndex? lastIndex = null;
        bool cachedPublished = false;
        for (int attempt = 0; attempt < maxCachedDeltaPublishAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OriginalArchiveIndex index = await GetOriginalArchiveIndexAsync(
                context,
                library,
                cancellationToken,
                scanCache
            );
            lastIndex = index;
            if (
                !IsUsableOriginalIndex(index)
                || !index.TryBuildChapterEntryPaths(
                    mangaId,
                    relativePath,
                    fileName,
                    out IReadOnlyList<string> paths
                )
            )
            {
                break;
            }

            resolvedPaths ??= paths;
            if (
                scanCache.OriginalIndexes.TryGetValue(
                    library.Id,
                    out CachedOriginalArchiveIndex? cached
                ) && cached.TryPublishDelta(index, chapterId, paths)
            )
            {
                cachedPublished = true;
                break;
            }
        }

        if (!cachedPublished)
        {
            // Only a cached-index delta that still cannot be published after bounded retries
            // invalidates the cached index. A concurrent reference race is expected and must not
            // poison the independently updated mutation epoch.
            InvalidateSharedOriginalIndex(library, scanCache, lastIndex);
        }

        // Update the active epoch snapshot independently of the cached-index publish outcome so a
        // concurrent cached-delta race never poisons a healthy epoch. Only an unavailable epoch
        // snapshot or a delta the epoch itself cannot apply poisons it (fail closed).
        if (activeEpoch is not null)
        {
            ActiveMutationBatch? activeBatch = FindActiveMutationBatch(library.Id);
            if (activeBatch is null || !ReferenceEquals(activeBatch.Epoch, activeEpoch))
            {
                // Never mutate a cached epoch snapshot outside a held mutation batch.
                activeEpoch.Poison();
                return;
            }

            OriginalArchiveIndex? epochIndex = activeEpoch.CurrentIndex;
            if (epochIndex is null)
            {
                activeEpoch.Poison();
            }
            else
            {
                bool epochUpdated;
                if (
                    epochIndex.TryBuildChapterEntryPaths(
                        mangaId,
                        relativePath,
                        fileName,
                        out IReadOnlyList<string> epochPaths
                    )
                )
                {
                    epochUpdated = activeEpoch.TryReplaceChapterEntries(chapterId, epochPaths);
                }
                else if (resolvedPaths is not null)
                {
                    epochUpdated = activeEpoch.TryReplaceChapterEntries(chapterId, resolvedPaths);
                }
                else
                {
                    epochUpdated = false;
                }

                if (!epochUpdated)
                {
                    activeEpoch.Poison();
                }
                else
                {
                    activeEpoch.TrySetRowMangaId(chapterId, mangaId);
                    activeEpoch.MarkSharedIndexSynchronized();
                }
            }
        }
    }

    private void UpdateActiveEpochRowPathForChapter(
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string relativePath,
        string fileName
    )
    {
        if (scanCache is null)
        {
            return;
        }

        LibraryScanCache.LibraryMutationCommitEpoch? epoch = scanCache.GetActiveMutationEpoch(
            library.Id
        );
        if (epoch is null)
        {
            return;
        }

        ActiveMutationBatch? activeBatch = FindActiveMutationBatch(library.Id);
        if (activeBatch is null || !ReferenceEquals(activeBatch.Epoch, epoch))
        {
            // Never update a cached epoch snapshot outside a held mutation batch.
            epoch.Poison();
            return;
        }

        OriginalArchiveIndex? epochIndex = epoch.CurrentIndex;
        if (epochIndex is null)
        {
            return;
        }

        if (
            epochIndex.TryBuildChapterEntryPaths(
                mangaId,
                relativePath,
                fileName,
                out IReadOnlyList<string> paths
            )
        )
        {
            epoch.TryReplaceChapterEntries(chapterId, paths);
            epoch.TrySetRowMangaId(chapterId, mangaId);
            return;
        }

        if (
            !string.IsNullOrWhiteSpace(library.NotUpscaledLibraryPath)
            && !string.IsNullOrWhiteSpace(relativePath)
        )
        {
            try
            {
                epoch.TryReplaceChapterEntries(
                    chapterId,
                    [Path.Combine(library.NotUpscaledLibraryPath, relativePath)]
                );
                epoch.TrySetRowMangaId(chapterId, mangaId);
            }
            catch
            {
                // Mapping update is best effort; a failed delta poisons the epoch fail-closed.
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

    private sealed record ChapterPathRow(
        int Id,
        int MangaId,
        string? RelativePath,
        string? FileName
    );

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
    private async Task<bool> CommitPendingMissingChaptersAsync(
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

        InvokeBeforeMissingCommitValidation();

        await using ApplicationDbContext freshCommitContext =
            await dbContextFactory.CreateDbContextAsync(ct);
        ApplicationDbContext commitContext = AreSameDatabase(freshCommitContext, dbContext)
            ? freshCommitContext
            : dbContext;
        (OriginalArchiveIndex? epochIndex, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(commitContext, library, scanCache, ct);
        if (epochIndex is null || epoch is null)
        {
            logger.LogWarning(
                "Refusing to commit missing chapter removals for library {LibraryName}: a fresh complete original archive index under the library mutation gate is unavailable. Preserving every chapter row and upscaled archive.",
                library.Name
            );
            return false;
        }

        ActivateMutationBatchContext(epoch);
        try
        {
            List<string> roots = GetDistinctConfiguredLibraryRoots(library);
            if (!epoch.ValidateAllRootFilenameMapsComplete(roots, out string? rootFailure))
            {
                logger.LogWarning(
                    "Refusing to commit missing chapter removals for library {LibraryName}: {Reason}. Preserving every chapter row and upscaled archive.",
                    library.Name,
                    rootFailure
                );
                return false;
            }

            InvokeAfterMissingCommitFilenameMapValidation();

            // Fresh root mutation policy revalidation for every relevant root (original and
            // upscaled when configured, plus fresh original availability for original-only
            // libraries) must pass before ANY row removal in this batch.
            if (
                !await EnsureRootAllowsMutationAsync(
                    library,
                    "missing chapter removal",
                    scanCache,
                    ct
                )
            )
            {
                logger.LogWarning(
                    "Refusing to commit missing chapter removals for library {LibraryName}: the library root mutation policy refused the removal after filename validation. Preserving every chapter row and upscaled archive.",
                    library.Name
                );
                return false;
            }

            // Precompute the library-wide ownership title snapshot once; the fresh epoch index is
            // supplied per intent so ownership checks never iterate all library series.
            CandidateOwnershipTitleSnapshot titleSnapshot =
                await scanCache.GetCandidateOwnershipTitleSnapshotAsync(
                    commitContext,
                    library,
                    _counters,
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
                    logger.LogWarning(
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
                    logger.LogWarning(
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
                    logger.LogWarning(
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
                    logger.LogWarning(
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
                        logger.LogWarning(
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
                    skipUpscaledPaths.Any(skip => IsSameOrAliasPath(skip, path));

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

                List<string> mangaTitles = EnumerateMangaTitles(chapter.Manga).ToList();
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
                            logger.LogWarning(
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
                                    logger.LogWarning(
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
                            catch (Exception ex)
                            {
                                logger.LogWarning(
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

                            CandidateOwnershipContext ownership = CreateCandidateOwnershipContext(
                                library,
                                chapter.Manga,
                                mangaTitles,
                                titleSnapshot,
                                currentIndex,
                                unverifiableReason: null
                            );
                            CandidateOwnershipResult ownershipResult =
                                await EvaluateCandidateOwnershipAsync(
                                    ownership,
                                    candidatePath,
                                    candidateRelative,
                                    chapter.Id
                                );
                            if (
                                ownershipResult.Rejection
                                == CandidateOwnershipRejection.IndexUnverifiable
                            )
                            {
                                logger.LogWarning(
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
                                == CandidateOwnershipRejection.OtherChapterOriginal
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
                                logger.LogWarning(
                                    "Preserving chapter {chapterFileName} ({chapterId}) of {seriesTitle} during missing commit because an owned original archive remains or appeared at '{CandidatePath}'.",
                                    chapter.FileName,
                                    chapter.Id,
                                    chapter.Manga.PrimaryTitle,
                                    candidatePath
                                );
                            }
                            else
                            {
                                logger.LogWarning(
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
                                logger
                            );
                            if (deleteGuard.Action != ArchiveMutationDecision.Proceed)
                            {
                                logger.LogWarning(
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
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to determine whether upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} can be deleted. Preserving the upscaled archive.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );
                    }
                }

                InvokeBeforeMissingChapterRowRemoval(chapter.Id);
                if (
                    !await EnsureRootAllowsMutationAsync(
                        library,
                        "missing chapter removal",
                        scanCache,
                        ct
                    )
                )
                {
                    logger.LogWarning(
                        "Refusing missing chapter removal for chapter {chapterFileName} ({chapterId}) of {seriesTitle} in library {LibraryName} because the library root mutation policy refused the removal at row-removal time. Preserving this and all remaining chapter rows and upscaled archives.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        library.Name
                    );
                    break;
                }

                logger.LogWarning(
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
                    logger.LogError(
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

                await PublishChapterOriginalIndexUpdateAsync(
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
                    bool rootAllowed = await EnsureRootAllowsMutationAsync(
                        library,
                        "upscaled archive removal",
                        scanCache,
                        ct
                    );
                    bool deleted =
                        rootAllowed
                        && await DeleteArchiveWithEpochAsync(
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
                        logger.LogWarning(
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
            await DisposeTransientEpochAsync(epoch);
        }
    }

    internal sealed partial class LibraryScanCache
    {
        private readonly ConcurrentDictionary<int, MutationEpochEntry> _mutationEpochs = new();

        private readonly object _missingSync = new();

        private readonly Dictionary<int, MissingChapterIntent> _missingIntents = new();

        /// <summary>
        /// Records a deferred missing-chapter removal intent observed during analysis. Deduplicated
        /// by chapter id; thread-safe for parallel chapter scans.
        /// </summary>
        public void RecordMissingChapter(
            int chapterId,
            int mangaId,
            string relativePath,
            string fileName,
            bool isUpscaled
        )
        {
            lock (_missingSync)
            {
                _missingIntents[chapterId] = new MissingChapterIntent(
                    chapterId,
                    mangaId,
                    relativePath,
                    fileName,
                    isUpscaled
                );
            }
        }

        /// <summary>Atomically drains all deferred missing-chapter removal intents.</summary>
        public List<MissingChapterIntent> TakeMissingChapterIntents()
        {
            lock (_missingSync)
            {
                var intents = new List<MissingChapterIntent>(_missingIntents.Values);
                _missingIntents.Clear();
                return intents;
            }
        }

        /// <summary>
        /// Marks every cached original index stale and drops the candidate-ownership title
        /// snapshot cache. Called when a destructive mutation epoch is created so no cached
        /// authorization survives across the epoch boundary.
        /// </summary>
        /// <remarks>
        /// Scan-wide root filename maps are deliberately not invalidated here. Guarded mutations
        /// apply their exact move/delete delta to those maps and failure paths invalidate the
        /// affected paths, so marking every root dirty forced a second recursive root enumeration
        /// whenever a parallel chapter worker searched after the mutation epoch was opened. That
        /// made the per-root build count depend on chapter scheduling; the epoch owns a separate
        /// fresh all-root map for commit-time missing-chapter validation.
        /// </remarks>
        public void InvalidateCachesForMutationEpoch()
        {
            foreach (CachedOriginalArchiveIndex cached in OriginalIndexes.Values)
            {
                cached.Invalidate();
            }

            _candidateOwnershipSnapshots.Clear();
        }

        /// <summary>
        /// Obtains (or reloads) the cached library mutation epoch while the caller already holds the
        /// library mutation gate through a <see cref="LibraryMutationBatch" />. Verifies the cached
        /// snapshot is still current under the gate (stale/complete/version coverage), reloads a
        /// fresh index + row inventory and clears derived maps when another writer advanced the
        /// versions between batches, and fails closed when a complete load cannot be produced.
        /// </summary>
        public async Task<(
            OriginalArchiveIndex? Index,
            LibraryMutationCommitEpoch? Epoch
        )> AcquireEpochUnderHeldBatchAsync(
            ApplicationDbContext context,
            Library library,
            IntegrityCounters counters,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            Counters ??= counters;
            MutationEpochEntry entry = _mutationEpochs.GetOrAdd(
                library.Id,
                static _ => new MutationEpochEntry()
            );
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                LibraryMutationCommitEpoch? existing;
                lock (entry.Sync)
                {
                    existing = entry.Epoch;
                }

                if (existing is not null)
                {
                    if (existing.IsDisposed)
                    {
                        lock (entry.Sync)
                        {
                            entry.Epoch = null;
                        }

                        existing = null;
                    }
                    else
                    {
                        bool current = await existing.EnsureCurrentUnderHeldBatchAsync(
                            context,
                            cancellationToken
                        );
                        return (current ? existing.CurrentIndex : null, existing);
                    }
                }

                (LibraryMutationCommitEpoch? createdEpoch, OriginalArchiveIndex? createdIndex, _) =
                    await LibraryMutationCommitEpoch.CreateUnderHeldBatchAsync(
                        this,
                        context,
                        library,
                        counters,
                        cancellationToken
                    );
                if (createdEpoch is null || createdIndex is null)
                {
                    return (null, null);
                }

                lock (entry.Sync)
                {
                    entry.Epoch = createdEpoch;
                }

                return (createdIndex, createdEpoch);
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        public LibraryMutationCommitEpoch? GetActiveMutationEpoch(int libraryId)
        {
            if (!_mutationEpochs.TryGetValue(libraryId, out MutationEpochEntry? entry))
            {
                return null;
            }

            lock (entry.Sync)
            {
                return entry.Epoch;
            }
        }

        public void PoisonActiveMutationEpoch(int libraryId)
        {
            GetActiveMutationEpoch(libraryId)?.Poison();
        }

        public void PoisonActiveMutationEpochIfSame(int libraryId, LibraryMutationCommitEpoch epoch)
        {
            if (!_mutationEpochs.TryGetValue(libraryId, out MutationEpochEntry? entry))
            {
                return;
            }

            lock (entry.Sync)
            {
                if (ReferenceEquals(entry.Epoch, epoch))
                {
                    entry.Epoch = null;
                }
            }
        }

        /// <summary>
        /// Disposes and drops every active mutation epoch owned by this cache. Releasing the epoch
        /// releases its library mutation gate and invalidates its snapshot; idempotent.
        /// </summary>
        public async Task ReleaseMutationEpochsAsync()
        {
            var epochs = new List<LibraryMutationCommitEpoch>();
            foreach (KeyValuePair<int, MutationEpochEntry> pair in _mutationEpochs.ToArray())
            {
                lock (pair.Value.Sync)
                {
                    if (pair.Value.Epoch is { } epoch)
                    {
                        pair.Value.Epoch = null;
                        epochs.Add(epoch);
                    }
                }
            }

            foreach (LibraryMutationCommitEpoch epoch in epochs)
            {
                await epoch.DisposeAsync();
            }
        }

        private sealed class MutationEpochEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public LibraryMutationCommitEpoch? Epoch;
        }

        private sealed class EpochRootFilenameState
        {
            public readonly object Sync = new();
            public required string Root { get; init; }
            public RootFilenameData? Data;
            public bool Dirty;
            public long Sequence;
        }

        /// <summary>
        /// Cached library-wide mutation epoch snapshot: one fresh complete original archive index,
        /// row path inventory and lazy complete per-root filename maps that receive the same
        /// move/delete/create deltas as the filesystem mutations. The library mutation gate is NOT
        /// held between mutation batches; each mutation operation acquires a batch lease, verifies
        /// this snapshot is still current under the gate, reloads/reloads-or-poisons when a writer
        /// advanced the versions, and publishes its version bump while still holding the gate when
        /// the batch completes. External writers can still race the filesystem, which is why
        /// evaluation remains fail-closed on any incomplete or unverifiable state.
        /// </summary>
        internal sealed class LibraryMutationCommitEpoch : IAsyncDisposable, IDisposable
        {
            private readonly object _sync = new();
            private readonly SemaphoreSlim _reloadGate = new(1, 1);
            private readonly LibraryScanCache? _cache;
            private readonly Library _library;
            private readonly IntegrityCounters _counters;
            private readonly object _rootMapsSync = new();
            private readonly Dictionary<string, EpochRootFilenameState> _rootMaps = new(
                StringComparer.Ordinal
            );
            private OriginalArchiveIndex? _index;
            private LibraryMutationBatch? _activeBatch;
            private bool _poisoned;
            private bool _disposed;
            private bool _hasUnsyncedSharedIndexDelta;

            /// <summary>
            /// Fresh chapter id -> normalized expected original row path inventory loaded once at
            /// epoch creation (and refreshed on a reload). Used only to detect a missing DB row path
            /// whose original may have been renamed/moved onto a mutation candidate. All access
            /// happens under <see cref="_sync" />.
            /// </summary>
            private Dictionary<int, string> RowPathByChapter { get; set; } = new();

            /// <summary>
            /// Fresh chapter id -> manga id loaded with the row path inventory so moved-original
            /// conflict detection can be scoped to the candidate's owning series. All access happens
            /// under <see cref="_sync" />.
            /// </summary>
            private Dictionary<int, int> RowMangaIdByChapter { get; set; } = new();

            /// <summary>
            /// Normalized row file name -> chapter ids whose expected original row path has that
            /// file name. Lets moved-original conflict detection inspect only same-named candidate
            /// rows instead of scanning every chapter row per mutation. All access happens under
            /// <see cref="_sync" />.
            /// </summary>
            private Dictionary<string, List<int>> RowChapterIdsByRowFileName { get; set; } =
                new(RowFileNameComparer);

            private static StringComparer RowFileNameComparer =>
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal;

            private sealed record RowPathInventory(
                Dictionary<int, string> Paths,
                Dictionary<int, int> MangaIds
            );

            private LibraryMutationCommitEpoch(
                LibraryScanCache? cache,
                Library library,
                IntegrityCounters counters,
                OriginalArchiveIndex index,
                RowPathInventory rowPathInventory
            )
            {
                _cache = cache;
                _library = library;
                _counters = counters;
                _index = index;
                ApplyRowInventoryLocked(rowPathInventory);
                IsTransient = cache is null;
            }

            public bool IsTransient { get; }

            public int LibraryId => _library.Id;

            /// <summary>
            /// The library mutation batch currently held by the logical mutation operation that is
            /// using this epoch. Only one mutation batch per library can be held at a time because
            /// the library gate serialises them.
            /// </summary>
            internal LibraryMutationBatch Batch =>
                _activeBatch
                ?? throw new InvalidOperationException(
                    "no library mutation batch is currently held for this epoch"
                );

            /// <summary>
            /// The currently held batch scope for this epoch, set by the checker's batch lease
            /// manager and activated in the awaiting caller's context. Null when no batch is held.
            /// </summary>
            internal ActiveMutationBatch? ActiveBatchScope { get; set; }

            internal void AttachBatch(LibraryMutationBatch batch)
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _activeBatch = batch;
                }
            }

            internal void DetachBatch(LibraryMutationBatch batch)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_activeBatch, batch))
                    {
                        _activeBatch = null;
                    }
                }
            }

            public bool IsDisposed
            {
                get
                {
                    lock (_sync)
                    {
                        return _disposed;
                    }
                }
            }

            public bool IsUsable => CurrentIndex is not null;

            public bool IsPoisoned
            {
                get
                {
                    lock (_sync)
                    {
                        return _poisoned;
                    }
                }
            }

            public OriginalArchiveIndex? CurrentIndex
            {
                get
                {
                    lock (_sync)
                    {
                        if (_disposed || _poisoned)
                        {
                            return null;
                        }

                        OriginalArchiveIndex? current = _index;
                        if (current is null || current.IsStale || !current.IsComplete)
                        {
                            return null;
                        }

                        return current;
                    }
                }
            }

            /// <summary>
            /// Creates a new epoch snapshot while the caller already holds the library mutation gate
            /// (through a <see cref="LibraryMutationBatch" />). Does not acquire or own the gate, and
            /// does not mark the batch as mutated. On failure returns null without throwing for
            /// non-cancellation errors; cancellation propagates.
            /// </summary>
            internal static async Task<(
                LibraryMutationCommitEpoch? Epoch,
                OriginalArchiveIndex? Index,
                string? FailureReason
            )> CreateUnderHeldBatchAsync(
                LibraryScanCache? cache,
                ApplicationDbContext context,
                Library library,
                IntegrityCounters counters,
                CancellationToken cancellationToken
            )
            {
                (OriginalArchiveIndex? loaded, RowPathInventory? rowPaths, string? failure) =
                    await TryLoadFreshSnapshotAsync(
                        cache,
                        context,
                        library,
                        counters,
                        cancellationToken
                    );
                if (loaded is null || rowPaths is null)
                {
                    return (
                        null,
                        null,
                        failure ?? "the fresh original archive index is unavailable"
                    );
                }

                counters.IncrementEpochCreate();
                var epoch = new LibraryMutationCommitEpoch(
                    cache,
                    library,
                    counters,
                    loaded,
                    rowPaths
                );
                return (epoch, loaded, null);
            }

            private static async Task<(
                OriginalArchiveIndex? Index,
                RowPathInventory? Rows,
                string? FailureReason
            )> TryLoadFreshSnapshotAsync(
                LibraryScanCache? cache,
                ApplicationDbContext context,
                Library library,
                IntegrityCounters counters,
                CancellationToken cancellationToken
            )
            {
                cache?.InvalidateCachesForMutationEpoch();
                counters.IncrementEpochIndexLoad();
                OriginalArchiveIndex loaded;
                try
                {
                    loaded = await OriginalArchiveIndex.LoadForLibraryAsync(
                        context,
                        library,
                        cancellationToken
                    );
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (
                        null,
                        null,
                        $"could not load a fresh original archive index: {ex.Message}"
                    );
                }

                if (loaded is null)
                {
                    return (null, null, "the fresh original archive index was null");
                }

                if (loaded.IsStale || !loaded.IsComplete)
                {
                    string reason = loaded.IsStale
                        ? "the fresh original archive index is already stale"
                        : $"the fresh original archive index is incomplete ({loaded.FailureReason ?? "unknown load failure"})";
                    loaded.Invalidate();
                    return (null, null, reason);
                }

                RowPathInventory rowPaths;
                try
                {
                    rowPaths = await LoadRowPathInventoryAsync(context, library, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    loaded.Invalidate();
                    throw;
                }
                catch (Exception ex)
                {
                    loaded.Invalidate();
                    return (
                        null,
                        null,
                        $"could not load the fresh chapter row path inventory: {ex.Message}"
                    );
                }

                return (loaded, rowPaths, null);
            }

            /// <summary>
            /// Called with the library mutation gate held: verifies this snapshot is still current
            /// for every covered root (not stale, complete, captured versions still match and cover
            /// the roots) and reloads a fresh index/row inventory and clears derived maps when
            /// another writer advanced the versions. Returns false (and poisons the epoch) when a
            /// fresh complete load cannot be produced; fail closed.
            /// </summary>
            internal async Task<bool> EnsureCurrentUnderHeldBatchAsync(
                ApplicationDbContext context,
                CancellationToken cancellationToken
            )
            {
                await _reloadGate.WaitAsync(cancellationToken);
                try
                {
                    bool alreadyCurrent;
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            return false;
                        }

                        alreadyCurrent = !_poisoned && IsIndexCurrentLocked(_index);
                    }

                    if (alreadyCurrent)
                    {
                        return true;
                    }

                    (OriginalArchiveIndex? loaded, RowPathInventory? rowPaths, string? failure) =
                        await TryLoadFreshSnapshotAsync(
                            _cache,
                            context,
                            _library,
                            _counters,
                            cancellationToken
                        );
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            loaded?.Invalidate();
                            return false;
                        }

                        OriginalArchiveIndex? previous = _index;
                        if (loaded is null || rowPaths is null)
                        {
                            previous?.Invalidate();
                            PoisonLocked();
                            return false;
                        }

                        _index = loaded;
                        _poisoned = false;
                        _hasUnsyncedSharedIndexDelta = false;
                        ApplyRowInventoryLocked(rowPaths);
                        previous?.Invalidate();
                        ClearRootMapsLocked();
                        return true;
                    }
                }
                finally
                {
                    _reloadGate.Release();
                }
            }

            private bool IsIndexCurrentLocked(OriginalArchiveIndex? index)
            {
                string?[] roots = [_library.NotUpscaledLibraryPath, _library.UpscaledLibraryPath];
                return OriginalArchiveIndex.TryValidateVersionedSnapshot(index, roots, out _);
            }

            /// <summary>
            /// Publishes this batch's mutation version while the gate is still held and re-captures
            /// the epoch's version baseline only when the cached index deltas and any built root
            /// filename maps fully reflect the completed mutation. Returns false (and poisons the
            /// epoch) when the snapshot cannot be proven to reflect the write.
            /// </summary>
            internal bool PublishBatchMutationVersionAndRefreshBaseline(LibraryMutationBatch batch)
            {
                lock (_sync)
                {
                    if (_disposed || _poisoned)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? current = _index;
                    if (current is null || current.IsStale || !current.IsComplete)
                    {
                        PoisonLocked();
                        return false;
                    }

                    if (!AllBuiltRootFilenameMapsReflectCurrentStateLocked())
                    {
                        PoisonLocked();
                        return false;
                    }

                    batch.PublishMutationVersion();
                    string?[] roots =
                    [
                        _library.NotUpscaledLibraryPath,
                        _library.UpscaledLibraryPath,
                    ];
                    if (!current.RefreshMutationVersionBaseline(roots))
                    {
                        PoisonLocked();
                        return false;
                    }

                    bool unsyncedSharedIndex = _hasUnsyncedSharedIndexDelta;
                    _hasUnsyncedSharedIndexDelta = false;
                    if (_cache is not null)
                    {
                        if (unsyncedSharedIndex)
                        {
                            InvalidateSharedOriginalIndex(_library, _cache);
                        }
                        else
                        {
                            _cache.RefreshCachedOriginalIndexBaselineIfCurrent(_library.Id, roots);
                        }
                    }

                    return true;
                }
            }

            private bool AllBuiltRootFilenameMapsReflectCurrentStateLocked()
            {
                lock (_rootMapsSync)
                {
                    foreach (EpochRootFilenameState state in _rootMaps.Values)
                    {
                        lock (state.Sync)
                        {
                            if (state.Dirty)
                            {
                                return false;
                            }

                            if (state.Data is not null && !state.Data.Complete)
                            {
                                return false;
                            }
                        }
                    }
                }

                return true;
            }

            private static async Task<RowPathInventory> LoadRowPathInventoryAsync(
                ApplicationDbContext context,
                Library library,
                CancellationToken cancellationToken
            )
            {
                var paths = new Dictionary<int, string>();
                var mangaIds = new Dictionary<int, int>();
                string? notRoot = library.NotUpscaledLibraryPath;
                if (string.IsNullOrWhiteSpace(notRoot))
                {
                    return new RowPathInventory(paths, mangaIds);
                }

                var rows = await context
                    .Chapters.AsNoTracking()
                    .Where(c => c.Manga!.Library!.Id == library.Id)
                    .Select(c => new
                    {
                        c.Id,
                        c.MangaId,
                        c.RelativePath,
                    })
                    .ToListAsync(cancellationToken);
                foreach (var row in rows)
                {
                    if (row.Id <= 0 || string.IsNullOrWhiteSpace(row.RelativePath))
                    {
                        continue;
                    }

                    try
                    {
                        string combined = Path.Combine(notRoot, row.RelativePath);
                        if (
                            PhysicalPathResolver.TryNormalizeFullPath(
                                combined,
                                out string normalized
                            )
                        )
                        {
                            paths[row.Id] = normalized;
                            mangaIds[row.Id] = row.MangaId;
                        }
                    }
                    catch
                    {
                        // An unconstructable row path cannot take part in moved-original detection.
                    }
                }

                return new RowPathInventory(paths, mangaIds);
            }

            private void ApplyRowInventoryLocked(RowPathInventory inventory)
            {
                RowPathByChapter = inventory.Paths;
                RowMangaIdByChapter = inventory.MangaIds;
                RowChapterIdsByRowFileName = new Dictionary<string, List<int>>(RowFileNameComparer);
                foreach (KeyValuePair<int, string> pair in inventory.Paths)
                {
                    IndexRowFileNameLocked(pair.Key, pair.Value);
                }
            }

            private void IndexRowFileNameLocked(int chapterId, string rowPath)
            {
                string? fileName = TryGetRowFileName(rowPath);
                if (fileName is null)
                {
                    return;
                }

                if (!RowChapterIdsByRowFileName.TryGetValue(fileName, out List<int>? chapterIds))
                {
                    chapterIds = [];
                    RowChapterIdsByRowFileName[fileName] = chapterIds;
                }

                if (!chapterIds.Contains(chapterId))
                {
                    chapterIds.Add(chapterId);
                }
            }

            private void UnindexRowFileNameLocked(int chapterId, string rowPath)
            {
                string? fileName = TryGetRowFileName(rowPath);
                if (fileName is null)
                {
                    return;
                }

                if (RowChapterIdsByRowFileName.TryGetValue(fileName, out List<int>? chapterIds))
                {
                    chapterIds.Remove(chapterId);
                    if (chapterIds.Count == 0)
                    {
                        RowChapterIdsByRowFileName.Remove(fileName);
                    }
                }
            }

            private static string? TryGetRowFileName(string? rowPath)
            {
                if (string.IsNullOrWhiteSpace(rowPath))
                {
                    return null;
                }

                try
                {
                    string fileName = Path.GetFileName(rowPath);
                    return string.IsNullOrEmpty(fileName) ? null : fileName;
                }
                catch
                {
                    return null;
                }
            }

            private void RemoveRowPathLocked(int chapterId)
            {
                if (RowPathByChapter.TryGetValue(chapterId, out string? existingPath))
                {
                    UnindexRowFileNameLocked(chapterId, existingPath);
                }

                RowPathByChapter.Remove(chapterId);
                RowMangaIdByChapter.Remove(chapterId);
            }

            private static string? NormalizeRowPath(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return null;
                }

                try
                {
                    return PhysicalPathResolver.TryNormalizeFullPath(path, out string normalized)
                        ? normalized
                        : path;
                }
                catch
                {
                    return null;
                }
            }

            private static StringComparison PathComponentComparison =>
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

            private static bool PathComponentEquals(string? left, string? right) =>
                !string.IsNullOrEmpty(left)
                && !string.IsNullOrEmpty(right)
                && string.Equals(left, right, PathComponentComparison);

            /// <summary>
            /// Returns a fail-closed refusal reason when the candidate cannot be proven distinct
            /// from every protected original archive path, or when the candidate may be a
            /// protected original renamed/moved away from a missing DB row path. Central path
            /// validation, index version/protected-alias evaluation and epoch state are checked
            /// first, before any row-map membership or filesystem-existence shortcut: an invalid
            /// candidate path, a null/stale/incomplete/unversioned index, an unverifiable alias
            /// evaluation, a protected-original match not provably owned by the operation, or a
            /// disposed/poisoned epoch is always refused even for a new/absent target whose file
            /// name is not in the row map. Only when the candidate is proven distinct from all
            /// indexed protected originals does the row check apply: a missing DB row path with
            /// the candidate's file name in the same series (owned by
            /// <paramref name="ownerChapterId" /> or by the candidate directory's manga titles)
            /// whose expected original is absent but whose candidate exists is refused, because
            /// the candidate may be that moved original. External writers still have the
            /// unavoidable TOCTOU window between this check and the filesystem mutation;
            /// cooperative in-process writers are serialized by the library gate.
            /// </summary>
            public string? FindMovedOriginalConflict(
                string? candidatePath,
                OriginalArchiveIndex? index,
                int ownerChapterId,
                bool operationTargetsOwnOriginal = false
            ) =>
                FindMovedOriginalConflictCore(
                    candidatePath,
                    index,
                    ignoredRowChapterId: null,
                    ownerChapterId,
                    operationTargetsOwnOriginal
                );

            /// <summary>
            /// Same fail-closed evaluation as <see cref="FindMovedOriginalConflict" />, except a
            /// protected-original match owned by <paramref name="ignoredRowChapterId" /> is
            /// treated as owned by the operation instead of refused.
            /// </summary>
            public string? FindMovedOriginalConflictIgnoringChapter(
                string? candidatePath,
                OriginalArchiveIndex? index,
                int ignoredRowChapterId,
                int ownerChapterId,
                bool operationTargetsOwnOriginal = false
            ) =>
                FindMovedOriginalConflictCore(
                    candidatePath,
                    index,
                    ignoredRowChapterId > 0 ? ignoredRowChapterId : null,
                    ownerChapterId,
                    operationTargetsOwnOriginal
                );

            private string? FindMovedOriginalConflictCore(
                string? candidatePath,
                OriginalArchiveIndex? index,
                int? ignoredRowChapterId,
                int ownerChapterId,
                bool operationTargetsOwnOriginal
            )
            {
                // Fail closed on any candidate that cannot participate in the central protected
                // original evaluation, before any row-map membership or existence shortcut runs.
                if (string.IsNullOrWhiteSpace(candidatePath))
                {
                    return $"candidate path '{candidatePath ?? "(null)"}' is empty or whitespace and could not be verified as distinct from protected original archive paths; refusing to mutate";
                }

                bool candidateRooted;
                try
                {
                    candidateRooted = Path.IsPathRooted(candidatePath);
                }
                catch
                {
                    candidateRooted = false;
                }

                if (
                    !candidateRooted
                    || !PhysicalPathResolver.TryNormalizeFullPath(
                        candidatePath,
                        out string normalizedCandidate
                    )
                    || !Path.IsPathRooted(normalizedCandidate)
                )
                {
                    return $"candidate path '{candidatePath}' could not be normalized to a rooted path and verified as distinct from protected original archive paths; refusing to mutate";
                }

                string candidateFileName;
                try
                {
                    candidateFileName = Path.GetFileName(normalizedCandidate);
                }
                catch
                {
                    return $"candidate path '{candidatePath}' has no inspectable file name and could not be verified as distinct from protected original archive paths; refusing to mutate";
                }

                if (string.IsNullOrEmpty(candidateFileName))
                {
                    return $"candidate path '{candidatePath}' does not name a file and could not be verified as distinct from protected original archive paths; refusing to mutate";
                }

                string? epochRefusal = GetEpochStateRefusal(candidatePath);
                if (epochRefusal is not null)
                {
                    return epochRefusal;
                }

                if (index is null)
                {
                    return $"candidate '{candidatePath}' could not be verified as distinct from protected original archive paths because the original archive index is unavailable; refusing to mutate";
                }

                string? indexStaleReason = index.GetMutationStaleReason();
                if (indexStaleReason is not null)
                {
                    return $"candidate '{candidatePath}' could not be verified as distinct from protected original archive paths ({indexStaleReason}); refusing to mutate";
                }

                // Evaluate protected-original identity and alias matching before the row-map or
                // filesystem-existence shortcuts so false "new file" conclusions cannot bypass
                // the central guard.
                OriginalAliasResult aliasResult = index.FindSameOrAliasPath(
                    normalizedCandidate,
                    excludedChapterId: null
                );
                if (aliasResult.Status == OriginalAliasStatus.Unverifiable)
                {
                    return $"candidate '{candidatePath}' could not be verified as distinct from protected original archive paths ({aliasResult.UnverifiableReason ?? "the original archive index could not be verified"}); refusing to mutate";
                }

                if (aliasResult.Status == OriginalAliasStatus.Match)
                {
                    OriginalArchiveEntry? matchedEntry = aliasResult.MatchedEntry;
                    if (matchedEntry is null)
                    {
                        return $"candidate '{candidatePath}' matched a protected original archive path whose owning chapter is unknown; refusing to mutate";
                    }

                    bool ownedByOperation =
                        (ignoredRowChapterId is int ignored && matchedEntry.ChapterId == ignored)
                        || (
                            operationTargetsOwnOriginal
                            && ownerChapterId > 0
                            && matchedEntry.ChapterId == ownerChapterId
                        );
                    if (!ownedByOperation)
                    {
                        return $"candidate '{candidatePath}' matches protected original archive path '{matchedEntry.Path}' owned by chapter {matchedEntry.ChapterId}; refusing to mutate";
                    }

                    return GetEpochStateRefusal(candidatePath);
                }

                if (aliasResult.Status != OriginalAliasStatus.NoMatch)
                {
                    return $"candidate '{candidatePath}' could not be verified as distinct from protected original archive paths (unexpected alias evaluation status {aliasResult.Status}); refusing to mutate";
                }

                epochRefusal = GetEpochStateRefusal(candidatePath);
                if (epochRefusal is not null)
                {
                    return epochRefusal;
                }

                // Index by normalized file name: only rows whose expected original has this file
                // name can conflict, so a mutation never scans the whole library row inventory.
                List<(int ChapterId, string RowPath, int MangaId)> rows;
                lock (_sync)
                {
                    epochRefusal = GetEpochStateRefusal(candidatePath);
                    if (epochRefusal is not null)
                    {
                        return epochRefusal;
                    }

                    if (
                        !RowChapterIdsByRowFileName.TryGetValue(
                            candidateFileName,
                            out List<int>? chapterIds
                        )
                        || chapterIds.Count == 0
                    )
                    {
                        return null;
                    }

                    rows = new List<(int, string, int)>(chapterIds.Count);
                    foreach (int chapterId in chapterIds)
                    {
                        if (ignoredRowChapterId is int ignored && chapterId == ignored)
                        {
                            continue;
                        }

                        if (!RowPathByChapter.TryGetValue(chapterId, out string? rowPath))
                        {
                            continue;
                        }

                        RowMangaIdByChapter.TryGetValue(chapterId, out int rowMangaId);
                        rows.Add((chapterId, rowPath, rowMangaId));
                    }
                }

                if (rows.Count == 0)
                {
                    return GetEpochStateRefusal(candidatePath);
                }

                // Candidate directory ownership depends only on the candidate's position and each
                // manga's titles; cache the per-manga answer for this candidate instead of
                // re-escaping titles for every row.
                string candidateDirectory = string.Empty;
                string? candidateFirstSegment = null;
                bool candidateRootKnown = false;
                foreach (
                    string? rawRoot in new[]
                    {
                        _library.NotUpscaledLibraryPath,
                        _library.UpscaledLibraryPath,
                    }
                )
                {
                    if (string.IsNullOrWhiteSpace(rawRoot))
                    {
                        continue;
                    }

                    if (
                        !PhysicalPathResolver.TryNormalizeFullPath(
                            rawRoot,
                            out string normalizedRoot
                        )
                    )
                    {
                        continue;
                    }

                    if (
                        !ArchiveFileSafety.IsStrictlyUnderDirectory(
                            normalizedCandidate,
                            normalizedRoot
                        )
                    )
                    {
                        continue;
                    }

                    try
                    {
                        string relative = Path.GetRelativePath(normalizedRoot, normalizedCandidate);
                        candidateDirectory = Path.GetDirectoryName(relative) ?? string.Empty;
                        candidateFirstSegment =
                            LibraryIntegrityFileOperations.GetFirstDirectorySegment(relative);
                        candidateRootKnown = true;
                    }
                    catch
                    {
                        candidateDirectory = string.Empty;
                        candidateFirstSegment = null;
                        candidateRootKnown = false;
                    }

                    break;
                }

                var directoryOwnershipByManga = new Dictionary<int, bool>();
                bool CandidateDirectoryOwnedByManga(int mangaId)
                {
                    if (directoryOwnershipByManga.TryGetValue(mangaId, out bool cached))
                    {
                        return cached;
                    }

                    bool owned = false;
                    if (candidateRootKnown && mangaId > 0)
                    {
                        IReadOnlyList<string>? titles = index.GetTitlesForManga(mangaId);
                        if (titles is not null && titles.Count > 0)
                        {
                            foreach (string? title in titles)
                            {
                                if (string.IsNullOrEmpty(title))
                                {
                                    continue;
                                }

                                string escaped;
                                try
                                {
                                    escaped = PathEscaper.EscapeDirectoryName(title);
                                }
                                catch
                                {
                                    escaped = title;
                                }

                                if (
                                    PathComponentEquals(candidateDirectory, title)
                                    || PathComponentEquals(candidateDirectory, escaped)
                                    || (
                                        candidateFirstSegment is not null
                                        && (
                                            PathComponentEquals(candidateFirstSegment, title)
                                            || PathComponentEquals(candidateFirstSegment, escaped)
                                        )
                                    )
                                )
                                {
                                    owned = true;
                                    break;
                                }
                            }
                        }
                    }

                    directoryOwnershipByManga[mangaId] = owned;
                    return owned;
                }

                bool candidateExists;
                try
                {
                    candidateExists =
                        File.Exists(normalizedCandidate)
                        || ArchiveFileSafety.IsExistingDirectoryEntryOrLink(normalizedCandidate)
                        || ArchiveFileSafety.IsUnresolvableLinkEntry(normalizedCandidate);
                }
                catch
                {
                    return $"candidate '{candidatePath}' could not be inspected for a moved-original conflict; refusing to mutate";
                }

                if (!candidateExists)
                {
                    return GetEpochStateRefusal(candidatePath);
                }

                foreach ((int chapterId, string rowPath, int rowMangaId) in rows)
                {
                    _counters.IncrementMovedOriginalConflictRowEvaluation();
                    if (ignoredRowChapterId is int ignored && chapterId == ignored)
                    {
                        continue;
                    }

                    string rowFileName;
                    try
                    {
                        rowFileName = Path.GetFileName(rowPath);
                    }
                    catch
                    {
                        return $"candidate '{candidatePath}' could not be verified against expected original path '{rowPath}' for chapter {chapterId}; refusing to mutate because the expected path could not be inspected";
                    }

                    if (
                        string.IsNullOrEmpty(rowFileName)
                        || !string.Equals(candidateFileName, rowFileName, PathComponentComparison)
                    )
                    {
                        continue;
                    }

                    bool sameOwnerChapter = ownerChapterId > 0 && ownerChapterId == chapterId;
                    if (!sameOwnerChapter && !CandidateDirectoryOwnedByManga(rowMangaId))
                    {
                        continue;
                    }

                    bool rowStillExists;
                    try
                    {
                        rowStillExists =
                            File.Exists(rowPath)
                            || ArchiveFileSafety.IsExistingDirectoryEntryOrLink(rowPath)
                            || ArchiveFileSafety.IsUnresolvableLinkEntry(rowPath);
                    }
                    catch
                    {
                        return $"candidate '{candidatePath}' could not be verified as distinct from expected original path '{rowPath}' for chapter {chapterId}; refusing to mutate because the expected path could not be inspected";
                    }

                    if (rowStillExists)
                    {
                        continue;
                    }

                    return $"candidate '{candidatePath}' may be the moved original archive expected at '{rowPath}' for chapter {chapterId}; refusing to mutate because the expected path is absent and the candidate has the same file name";
                }

                return GetEpochStateRefusal(candidatePath);
            }

            private string? GetEpochStateRefusal(string candidatePath)
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return $"the library mutation commit epoch is disposed for candidate '{candidatePath}'; refusing to mutate";
                    }

                    if (_poisoned)
                    {
                        return $"the library mutation commit epoch is poisoned for candidate '{candidatePath}'; refusing to mutate";
                    }
                }

                return null;
            }

            public bool ReplaceChapterEntries(int chapterId, IReadOnlyList<string> paths) =>
                TryReplaceChapterEntries(chapterId, paths);

            public bool MoveChapterPath(int chapterId, string sourcePath, string targetPath) =>
                TryMoveChapterPath(chapterId, sourcePath, targetPath);

            public bool RemoveChapterPath(int chapterId, string path) =>
                TryRemoveChapterPath(chapterId, path);

            public bool AddChapterPaths(int chapterId, IReadOnlyList<string> paths) =>
                TryAddChapterPaths(chapterId, paths);

            public bool TryReplaceChapterEntries(int chapterId, IReadOnlyList<string> newPaths)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryReplaceChapterEntries(
                        chapterId,
                        newPaths
                    );
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    if (newPaths.Count > 0)
                    {
                        SetRowPathLocked(chapterId, newPaths[0]);
                    }
                    else
                    {
                        RemoveRowPathLocked(chapterId);
                    }

                    return true;
                }
            }

            private void SetRowPathLocked(int chapterId, string? path)
            {
                if (RowPathByChapter.TryGetValue(chapterId, out string? existingPath))
                {
                    UnindexRowFileNameLocked(chapterId, existingPath);
                }

                string? normalized = NormalizeRowPath(path);
                if (normalized is null || !Path.IsPathRooted(normalized))
                {
                    RowPathByChapter.Remove(chapterId);
                    return;
                }

                RowPathByChapter[chapterId] = normalized;
                IndexRowFileNameLocked(chapterId, normalized);
            }

            public bool TryMoveChapterPath(int chapterId, string sourcePath, string targetPath)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryMoveChapterPath(
                        chapterId,
                        sourcePath,
                        targetPath
                    );
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    if (
                        RowPathByChapter.TryGetValue(chapterId, out string? mappedRowPath)
                        && EpochPathsMatch(mappedRowPath, sourcePath)
                    )
                    {
                        SetRowPathLocked(chapterId, targetPath);
                    }

                    return true;
                }
            }

            public bool TryRemoveChapterPath(int chapterId, string path)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryRemoveChapterPath(chapterId, path);
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    if (
                        RowPathByChapter.TryGetValue(chapterId, out string? mappedRowPath)
                        && EpochPathsMatch(mappedRowPath, path)
                    )
                    {
                        RemoveRowPathLocked(chapterId);
                    }

                    return true;
                }
            }

            private void RemoveMappedRowPathLocked(int chapterId, string path)
            {
                if (
                    RowPathByChapter.TryGetValue(chapterId, out string? mappedRowPath)
                    && EpochPathsMatch(mappedRowPath, path)
                )
                {
                    RemoveRowPathLocked(chapterId);
                }
            }

            public bool TrySetRowMangaId(int chapterId, int mangaId)
            {
                if (chapterId <= 0 || mangaId <= 0)
                {
                    return false;
                }

                lock (_sync)
                {
                    if (_disposed || _poisoned || !RowPathByChapter.ContainsKey(chapterId))
                    {
                        return false;
                    }

                    RowMangaIdByChapter[chapterId] = mangaId;
                    return true;
                }
            }

            public bool TryRemoveChapterPathIfIndexed(int chapterId, string path)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    // HasChapterPath reports "not indexed" for a mutation-stale or unbacked
                    // snapshot (missing root/title metadata), so refuse both before the absence
                    // shortcut would otherwise treat an unusable snapshot as a successful no-op
                    // instead of failing closed like TryRemoveChapterPath.
                    if (
                        current.GetMutationStaleReason() is not null
                        || !current.IsChapterPathLookupUsable
                    )
                    {
                        PoisonLocked();
                        return false;
                    }

                    if (!current.HasChapterPath(chapterId, path))
                    {
                        return true;
                    }

                    OriginalArchiveIndex? updated = current.TryRemoveChapterPath(chapterId, path);
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    RemoveMappedRowPathLocked(chapterId, path);
                    return true;
                }
            }

            public bool TryAddChapterPaths(int chapterId, IReadOnlyList<string> paths)
            {
                lock (_sync)
                {
                    OriginalArchiveIndex? current = UsableIndexLocked();
                    if (current is null)
                    {
                        return false;
                    }

                    OriginalArchiveIndex? updated = current.TryAddChapterPaths(chapterId, paths);
                    if (updated is null)
                    {
                        PoisonLocked();
                        return false;
                    }

                    _index = RefreshCapturedBaselineLocked(updated);
                    current.Invalidate();
                    // Keep the epoch row-path inventory consistent with the updated index: a
                    // chapter without an indexed row path yet adopts its first added path. An
                    // already tracked chapter keeps its existing DB row path (an added path is an
                    // additional indexed original alias, not a row relocation).
                    if (paths.Count > 0 && !RowPathByChapter.ContainsKey(chapterId))
                    {
                        SetRowPathLocked(chapterId, paths[0]);
                    }

                    return true;
                }
            }

            private static bool EpochPathsMatch(string? left, string? right)
            {
                if (ReferenceEquals(left, right))
                {
                    return true;
                }

                if (left is null || right is null)
                {
                    return false;
                }

                if (
                    PhysicalPathResolver.TryNormalizeFullPath(left, out string normalizedLeft)
                    && PhysicalPathResolver.TryNormalizeFullPath(right, out string normalizedRight)
                )
                {
                    return string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
                }

                return string.Equals(left, right, StringComparison.Ordinal);
            }

            private OriginalArchiveIndex? UsableIndexLocked()
            {
                if (_disposed || _poisoned)
                {
                    return null;
                }

                OriginalArchiveIndex? current = _index;
                if (current is null || current.IsStale || !current.IsComplete)
                {
                    return null;
                }

                return current;
            }

            private OriginalArchiveIndex RefreshCapturedBaselineLocked(OriginalArchiveIndex updated)
            {
                // The epoch holds the library mutation gate while applying its own deltas; re-capture
                // the current version baseline so its own under-gate snapshot stays current if this
                // batch has published (or a future per-batch worker publishes) a version bump.
                updated.RefreshMutationVersionBaseline([
                    _library.NotUpscaledLibraryPath,
                    _library.UpscaledLibraryPath,
                ]);
                _hasUnsyncedSharedIndexDelta = true;
                return updated;
            }

            internal void MarkSharedIndexSynchronized()
            {
                lock (_sync)
                {
                    _hasUnsyncedSharedIndexDelta = false;
                }
            }

            public void Poison()
            {
                lock (_sync)
                {
                    PoisonLocked();
                }
            }

            private void PoisonLocked()
            {
                _poisoned = true;
                OriginalArchiveIndex? old = _index;
                _index = null;
                old?.Invalidate();
                RowPathByChapter.Clear();
                RowMangaIdByChapter.Clear();
                RowChapterIdsByRowFileName.Clear();
                ClearRootMapsLocked();
            }

            private void ClearRootMapsLocked()
            {
                lock (_rootMapsSync)
                {
                    foreach (EpochRootFilenameState state in _rootMaps.Values)
                    {
                        lock (state.Sync)
                        {
                            state.Data = null;
                            state.Dirty = false;
                            state.Sequence++;
                        }
                    }
                }
            }

            private EpochRootFilenameState GetOrCreateRootState(string root)
            {
                string key = NormalizeRootKey(root);
                lock (_rootMapsSync)
                {
                    if (!_rootMaps.TryGetValue(key, out EpochRootFilenameState? state))
                    {
                        state = new EpochRootFilenameState { Root = root };
                        _rootMaps[key] = state;
                    }

                    return state;
                }
            }

            public RootFilenameCandidateSnapshot EnsureRootFilenameSnapshot(
                string root,
                string? fileName,
                bool forceFresh = false
            )
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    return new([], Complete: false, Error: null, 0);
                }

                bool usable;
                lock (_sync)
                {
                    usable = !_disposed && !_poisoned;
                }

                EpochRootFilenameState state = GetOrCreateRootState(root);
                lock (state.Sync)
                {
                    if (!usable)
                    {
                        return new([], Complete: false, Error: null, state.Sequence);
                    }

                    if (state.Data is null || state.Dirty || forceFresh)
                    {
                        bool provablyEmptyDirectory = false;
                        try
                        {
                            provablyEmptyDirectory =
                                Directory.Exists(state.Root)
                                && !Directory.EnumerateFileSystemEntries(state.Root).Any();
                        }
                        catch
                        {
                            // An unreadable root falls through to the recursive build, which records
                            // the incomplete enumeration and fails closed.
                        }

                        if (provablyEmptyDirectory)
                        {
                            // Completeness for an empty root needs no recursive enumeration (and no
                            // filename-map build): it provably contains no candidate paths.
                            state.Data = new RootFilenameData(
                                new Dictionary<string, List<string>>(StringComparer.Ordinal),
                                Complete: true,
                                Error: null
                            );
                        }
                        else
                        {
                            _counters.IncrementEpochFilenameMapBuild();
                            _counters.IncrementFilenameMapBuild(state.Root);
                            state.Data = BuildRootFilenameData(state.Root);
                        }

                        state.Dirty = false;
                        state.Sequence++;
                    }

                    return state.Data.CreateSnapshot(fileName, state.Sequence);
                }
            }

            public bool ValidateAllRootFilenameMapsComplete(
                IReadOnlyList<string> roots,
                out string? failureReason
            )
            {
                failureReason = null;
                if (roots.Count == 0)
                {
                    failureReason = "no configured library roots are available";
                    return false;
                }

                foreach (string root in roots)
                {
                    RootFilenameCandidateSnapshot snapshot = EnsureRootFilenameSnapshot(
                        root,
                        fileName: null
                    );
                    if (!snapshot.Complete)
                    {
                        failureReason =
                            $"the fresh filename map for library root '{root}' could not be completed ({snapshot.Error?.Message ?? "incomplete enumeration"})";
                        return false;
                    }
                }

                return true;
            }

            public RootFilenameCandidateSnapshot SearchRootFileName(
                string root,
                string? fileName
            ) => EnsureRootFilenameSnapshot(root, fileName);

            public void ApplyFileMove(string? sourcePath, string? targetPath)
            {
                if (
                    string.IsNullOrWhiteSpace(sourcePath)
                    || string.IsNullOrWhiteSpace(targetPath)
                    || PathsNormalizeEqual(sourcePath, targetPath)
                )
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    bool sourceAffected = IsPathUnderRoot(sourcePath, state.Root);
                    bool targetAffected = IsPathUnderRoot(targetPath, state.Root);
                    if (!sourceAffected && !targetAffected)
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is null)
                        {
                            continue;
                        }

                        if (!state.Data.Complete)
                        {
                            state.Dirty = true;
                            continue;
                        }

                        if (sourceAffected)
                        {
                            RemovePath(state.Data.Map, sourcePath);
                        }

                        if (targetAffected)
                        {
                            AddPath(state.Data.Map, targetPath);
                        }
                    }
                }
            }

            public void ApplyFileDelete(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    if (!IsPathUnderRoot(path, state.Root))
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is null)
                        {
                            continue;
                        }

                        if (!state.Data.Complete)
                        {
                            state.Dirty = true;
                            continue;
                        }

                        RemovePath(state.Data.Map, path);
                    }
                }
            }

            public void ApplyFileCreate(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    if (!IsPathUnderRoot(path, state.Root))
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is null)
                        {
                            continue;
                        }

                        if (!state.Data.Complete)
                        {
                            state.Dirty = true;
                            continue;
                        }

                        AddPath(state.Data.Map, path);
                    }
                }
            }

            public void InvalidateFilenameMapsForPaths(params string?[] paths)
            {
                if (paths.Length == 0)
                {
                    return;
                }

                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    bool affected = false;
                    foreach (string? path in paths)
                    {
                        if (!string.IsNullOrWhiteSpace(path) && IsPathUnderRoot(path, state.Root))
                        {
                            affected = true;
                            break;
                        }
                    }

                    if (!affected)
                    {
                        continue;
                    }

                    lock (state.Sync)
                    {
                        if (state.Data is not null)
                        {
                            state.Dirty = true;
                        }
                    }
                }
            }

            public void InvalidateAllFilenameMaps()
            {
                foreach (EpochRootFilenameState state in SnapshotRootStates())
                {
                    lock (state.Sync)
                    {
                        if (state.Data is not null)
                        {
                            state.Dirty = true;
                        }
                    }
                }
            }

            private EpochRootFilenameState[] SnapshotRootStates()
            {
                lock (_rootMapsSync)
                {
                    return _rootMaps.Count == 0 ? [] : _rootMaps.Values.ToArray();
                }
            }

            public void Dispose()
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    OriginalArchiveIndex? old = _index;
                    _index = null;
                    _poisoned = true;
                    _activeBatch = null;
                    old?.Invalidate();
                    RowPathByChapter.Clear();
                    RowMangaIdByChapter.Clear();
                    RowChapterIdsByRowFileName.Clear();
                    ClearRootMapsLocked();
                    _rootMaps.Clear();
                    _cache?.PoisonActiveMutationEpochIfSame(_library.Id, this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
