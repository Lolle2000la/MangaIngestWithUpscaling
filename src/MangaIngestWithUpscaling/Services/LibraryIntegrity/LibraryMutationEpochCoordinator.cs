using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Testing;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Explicit host context for checker-owned guarded mutation operations. The coordinator owns the
/// mutation-epoch/batch lifecycle and delegates the missing-chapter commit protocol to
/// <see cref="PendingMissingCommit" />, while the checker keeps the archive guards, ownership
/// evaluation and guarded delete operations this context delegates to.
/// </summary>
internal sealed class LibraryMutationEpochContext
{
    private readonly LibraryIntegrityChecker _checker;

    public LibraryMutationEpochContext(
        LibraryIntegrityChecker checker,
        ApplicationDbContext dbContext,
        IDbContextFactory<ApplicationDbContext> dbContextFactory,
        ILogger logger,
        IntegrityCounters counters,
        LibraryIntegrityTestSeams testSeams
    )
    {
        _checker = checker;
        DbContext = dbContext;
        DbContextFactory = dbContextFactory;
        Logger = logger;
        Counters = counters;
        TestSeams = testSeams;
    }

    public ApplicationDbContext DbContext { get; }

    public IDbContextFactory<ApplicationDbContext> DbContextFactory { get; }

    public ILogger Logger { get; }

    public IntegrityCounters Counters { get; }

    public LibraryIntegrityTestSeams TestSeams { get; }

    public Task<bool> EnsureRootAllowsMutationAsync(
        Library? library,
        string operation,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    ) => _checker.EnsureRootAllowsMutationAsync(library, operation, scanCache, cancellationToken);

    public Task<LibraryIntegrityChecker.CandidateOwnershipResult> EvaluateCandidateOwnershipAsync(
        LibraryIntegrityChecker.CandidateOwnershipContext ownership,
        string candidatePath,
        string candidateRelative,
        int? excludedChapterId
    ) =>
        _checker.EvaluateCandidateOwnershipAsync(
            ownership,
            candidatePath,
            candidateRelative,
            excludedChapterId
        );

    public Task<bool> DeleteArchiveWithEpochAsync(
        string path,
        string libraryRoot,
        Library library,
        LibraryScanCache? scanCache,
        LibraryScanCache.LibraryMutationCommitEpoch epoch,
        int ownerChapterId,
        bool operationTargetsOwnOriginal,
        string operation,
        CancellationToken cancellationToken
    ) =>
        _checker.DeleteArchiveWithEpochAsync(
            path,
            libraryRoot,
            library,
            scanCache,
            epoch,
            ownerChapterId,
            operationTargetsOwnOriginal,
            operation,
            cancellationToken
        );
}

/// <summary>
/// Owns the per-checker mutation-epoch/batch lifecycle: the ambient held-batch stack, lease
/// activation/finalization, active epoch row-path updates and index delta publication. The deferred
/// missing-chapter commit protocol lives in <see cref="PendingMissingCommit" />, which reaches this
/// lifecycle through <see cref="IPendingMissingCommitCoordinator" />. Every filesystem/database
/// mutation remains guarded by the library mutation gate and the fresh complete epoch snapshot; any
/// unavailable, incomplete or poisoned state fails closed exactly as before.
/// </summary>
internal sealed class LibraryMutationEpochCoordinator : IPendingMissingCommitCoordinator
{
    private readonly LibraryMutationEpochContext _context;

    private readonly PendingMissingCommit _pendingMissingCommit;

    public LibraryMutationEpochCoordinator(LibraryMutationEpochContext context)
    {
        _context = context;
        _pendingMissingCommit = new PendingMissingCommit(context, this);
    }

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
    internal void ActivateMutationBatchContext(LibraryScanCache.LibraryMutationCommitEpoch? epoch)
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
    internal async Task<(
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
                    _context.Counters,
                    ct,
                    libraryRoots: batch.RootSet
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
                    _context.Counters,
                    ct,
                    libraryRoots: batch.RootSet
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

    internal async Task DisposeTransientEpochAsync(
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

    internal async Task PublishChapterOriginalIndexUpdateAsync(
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
            LibraryScanCache.InvalidateSharedOriginalIndex(library, scanCache);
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
            OriginalArchiveIndex index = await LibraryScanCache.GetOriginalArchiveIndexAsync(
                context,
                library,
                cancellationToken,
                scanCache
            );
            lastIndex = index;
            if (
                !LibraryIntegrityChecker.IsUsableOriginalIndex(index)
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
            LibraryScanCache.InvalidateSharedOriginalIndex(library, scanCache, lastIndex);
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

    internal void UpdateActiveEpochRowPathForChapter(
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

    /// <summary>
    /// Commits deferred missing-chapter removals under a single fresh mutation epoch by delegating
    /// to <see cref="PendingMissingCommit" />, which owns the validation and removal protocol.
    /// </summary>
    internal Task<bool> CommitPendingMissingChaptersAsync(
        Library library,
        LibraryScanCache scanCache,
        CancellationToken ct
    ) => _pendingMissingCommit.CommitPendingMissingChaptersAsync(library, scanCache, ct);

    Task<(
        OriginalArchiveIndex? Index,
        LibraryScanCache.LibraryMutationCommitEpoch? Epoch
    )> IPendingMissingCommitCoordinator.EnsureMutationEpochAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken ct
    ) => EnsureMutationEpochAsync(context, library, scanCache, ct);

    void IPendingMissingCommitCoordinator.ActivateMutationBatchContext(
        LibraryScanCache.LibraryMutationCommitEpoch? epoch
    ) => ActivateMutationBatchContext(epoch);

    Task IPendingMissingCommitCoordinator.PublishChapterOriginalIndexUpdateAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        int chapterId,
        int mangaId,
        string? relativePath,
        string? fileName,
        CancellationToken cancellationToken
    ) =>
        PublishChapterOriginalIndexUpdateAsync(
            context,
            library,
            scanCache,
            chapterId,
            mangaId,
            relativePath,
            fileName,
            cancellationToken
        );

    Task IPendingMissingCommitCoordinator.DisposeTransientEpochAsync(
        LibraryScanCache.LibraryMutationCommitEpoch? epoch
    ) => DisposeTransientEpochAsync(epoch);
}
