using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.ChapterMerging;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
/// Shared per-scan cache owned by an integrity check. It holds the graph/index/root-policy and
/// mutation-epoch state plus its invalidation semantics, and receives its counters explicitly.
/// </summary>
internal sealed class LibraryScanCache(IntegrityCounters? counters = null)
{
    public ConcurrentDictionary<int, CachedOriginalArchiveIndex> OriginalIndexes { get; } = new();

    private readonly ConcurrentDictionary<int, LibraryGraphEntry> _libraryGraphs = new();

    private readonly ConcurrentDictionary<int, OwnedSeriesTitlesEntry> _ownedSeriesTitles = new();

    private readonly ConcurrentDictionary<RootGuardKey, RootGuardEntry> _rootGuards = new();

    private readonly ConcurrentDictionary<
        SafetyArtifactRootKey,
        SafetyArtifactState
    > _safetySurfaces = new();

    private readonly ConcurrentDictionary<LibraryRootKey, ResolvedLibraryRoots> _resolvedRoots =
        new();

    // The single shared per-root directory index: one enumeration per root backs both the
    // scan-side filename search and the mutation commit epoch, so the two views can never
    // diverge on moves/deletes and the root is never enumerated twice.
    private readonly ConcurrentDictionary<string, LibraryDirectoryIndex> _rootFilenameIndexes = new(
        StringComparer.Ordinal
    );

    private sealed class JournalRootState
    {
        public readonly object Sync = new();

        /// <summary>
        ///     The root's gate keys, resolved once per scan/root so later lookups read the
        ///     coordinator's generations without repeated filesystem probes.
        /// </summary>
        public LibraryRootSet? RootSet;
        public long MutationVersion;
        public IReadOnlyList<string>? Files;
    }

    private readonly ConcurrentDictionary<string, JournalRootState> _journalFilesByRoot = new(
        StringComparer.Ordinal
    );

    /// <summary>
    ///     Returns the merge/revert journal files under <paramref name="root" />, reusing the cached
    ///     enumeration only while the root's published library mutation version is unchanged. A
    ///     negative result is still the fast path that avoids a recursive walk per orphan/chapter, but
    ///     a merge/revert that commits (or a recovery that deletes a journal) advances the version and
    ///     invalidates the cached negative or stale positive result. The root's gate keys are resolved
    ///     once per scan/root; every later lookup compares the cached version against the coordinator's
    ///     current generations without re-probing the filesystem.
    /// </summary>
    public IReadOnlyList<string> GetJournalFilesForRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return [];
        }

        string key = NormalizeRootKey(root);
        JournalRootState state = _journalFilesByRoot.GetOrAdd(
            key,
            static _ => new JournalRootState()
        );
        lock (state.Sync)
        {
            state.RootSet ??= LibraryRootSet.Create([root]);
            long version = CurrentMutationVersion(state.RootSet);
            if (state.Files is not null && state.MutationVersion == version)
            {
                return state.Files;
            }

            IReadOnlyList<string> files = ChapterMergeJournal.EnumerateJournalFiles(root);
            state.Files = files;
            state.MutationVersion = version;
            return files;
        }
    }

    /// <summary>
    ///     Drops every cached journal enumeration while keeping each root's resolved gate keys, so a
    ///     mutation-triggered invalidation re-enumerates without re-probing the filesystem.
    /// </summary>
    private void InvalidateJournalFilesCache()
    {
        foreach (JournalRootState state in _journalFilesByRoot.Values)
        {
            lock (state.Sync)
            {
                state.Files = null;
            }
        }
    }

    private static long CurrentMutationVersion(LibraryRootSet rootSet)
    {
        IReadOnlyDictionary<string, long> generations = LibraryMutationCoordinator
            .CaptureStamp(rootSet)
            .Generations;
        long sum = 0;
        foreach (long value in generations.Values)
        {
            sum += value;
        }

        return sum;
    }

    private static LibraryMutationStamp CaptureLibraryMutationStamp(Library library) =>
        LibraryMutationCoordinator.CaptureStamp(
            LibraryRootSet.Create([library.NotUpscaledLibraryPath, library.UpscaledLibraryPath])
        );

    /// <summary>
    /// True when a source cache entry stamped by <see cref="CaptureLibraryMutationStamp" /> is
    /// still usable for the coordinator's current mutation versions. An empty stamp means the
    /// library has no valid roots (so no version can advance); a missing or unversioned stamp
    /// cannot be proven current and is treated as stale.
    /// </summary>
    private static bool IsSourceCacheStampCurrent(LibraryMutationStamp? stamp) =>
        stamp is not null && (stamp.IsEmpty || stamp.GetCurrentRefusal(out _) is null);

    public bool HasJournalFilesUnderAnyRoot(IEnumerable<string?> roots)
    {
        foreach (string? root in roots)
        {
            if (GetJournalFilesForRoot(root).Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    private readonly ConcurrentDictionary<
        int,
        CandidateOwnershipSnapshotEntry
    > _candidateOwnershipSnapshots = new();

    private int _disposed;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void RefreshCachedOriginalIndexBaselineIfCurrent(
        int libraryId,
        LibraryRootSet libraryRoots
    )
    {
        if (OriginalIndexes.TryGetValue(libraryId, out CachedOriginalArchiveIndex? cached))
        {
            cached.RefreshBaselineIfCurrent(libraryRoots);
        }
    }

    /// <summary>
    /// Compatibility overload resolving <paramref name="libraryRoots" /> once through
    /// <see cref="LibraryRootSet.Create" />; see
    /// <see cref="RefreshCachedOriginalIndexBaselineIfCurrent(int, LibraryRootSet)" />.
    /// </summary>
    public void RefreshCachedOriginalIndexBaselineIfCurrent(
        int libraryId,
        IEnumerable<string?> libraryRoots
    ) =>
        RefreshCachedOriginalIndexBaselineIfCurrent(libraryId, LibraryRootSet.Create(libraryRoots));

    /// <summary>
    /// Returns the library's candidate-ownership title snapshot, building it at most once per
    /// library per cache lifetime (until invalidated by a mutation epoch). Building it once
    /// makes per-candidate ownership checks O(own titles) instead of O(all series titles).
    /// </summary>
    public async Task<LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot> GetCandidateOwnershipTitleSnapshotAsync(
        ApplicationDbContext context,
        Library library,
        IntegrityCounters counters,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (library.Id == 0)
        {
            List<Manga> uncached = await LoadLibraryGraphAsync(context, library, cancellationToken);
            counters.IncrementOwnershipSnapshotBuild();
            return BuildCandidateOwnershipTitleSnapshot(uncached);
        }

        CandidateOwnershipSnapshotEntry entry = _candidateOwnershipSnapshots.GetOrAdd(
            library.Id,
            static _ => new CandidateOwnershipSnapshotEntry()
        );
        lock (entry.Sync)
        {
            if (entry.Value is { } cached && IsSourceCacheStampCurrent(entry.Stamp))
            {
                return cached;
            }
        }

        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (entry.Sync)
            {
                if (entry.Value is { } cached && IsSourceCacheStampCurrent(entry.Stamp))
                {
                    return cached;
                }
            }

            (List<Manga> mangas, LibraryMutationStamp stamp) = await GetLibraryGraphWithStampAsync(
                context,
                library,
                cancellationToken
            );
            LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot snapshot =
                BuildCandidateOwnershipTitleSnapshot(mangas);
            counters.IncrementOwnershipSnapshotBuild();
            lock (entry.Sync)
            {
                entry.Value = snapshot;
                entry.Stamp = stamp;
                return snapshot;
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ReleaseMutationEpochsAsync().GetAwaiter().GetResult();
        OriginalIndexes.Clear();
        _libraryGraphs.Clear();
        _ownedSeriesTitles.Clear();
        _rootGuards.Clear();
        _safetySurfaces.Clear();
        _resolvedRoots.Clear();
        _rootFilenameIndexes.Clear();
        _journalFilesByRoot.Clear();
        _candidateOwnershipSnapshots.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await ReleaseMutationEpochsAsync();
        OriginalIndexes.Clear();
        _libraryGraphs.Clear();
        _ownedSeriesTitles.Clear();
        _rootGuards.Clear();
        _safetySurfaces.Clear();
        _resolvedRoots.Clear();
        _rootFilenameIndexes.Clear();
        _journalFilesByRoot.Clear();
        _candidateOwnershipSnapshots.Clear();
    }

    internal static LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot BuildCandidateOwnershipTitleSnapshot(
        IReadOnlyList<Manga> libraryMangas
    )
    {
        var snapshot = new LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot();
        foreach (Manga libraryManga in libraryMangas)
        {
            var owned = new LibraryIntegrityChecker.MangaOwnedTitleSet();
            foreach (string title in LibraryIntegrityChecker.EnumerateMangaTitles(libraryManga))
            {
                if (string.IsNullOrEmpty(title))
                {
                    continue;
                }

                owned.SeriesTitles.Add(title);
                owned.TitleDirectories.Add(PathEscaper.EscapeDirectoryName(title));
                owned.TitleDirectories.Add(title);
            }

            if (libraryManga.Id != 0 && !snapshot.MangaOwnedTitles.ContainsKey(libraryManga.Id))
            {
                snapshot.MangaOwnedTitles[libraryManga.Id] = owned;
            }

            foreach (string title in owned.SeriesTitles)
            {
                snapshot.SeriesTitleMangaCounts.TryGetValue(title, out int titleCount);
                snapshot.SeriesTitleMangaCounts[title] = titleCount + 1;
            }

            foreach (string directory in owned.TitleDirectories)
            {
                snapshot.TitleDirectoryMangaCounts.TryGetValue(directory, out int directoryCount);
                snapshot.TitleDirectoryMangaCounts[directory] = directoryCount + 1;
            }
        }

        return snapshot;
    }

    public async Task<List<Manga>> GetLibraryGraphAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken
    ) => (await GetLibraryGraphWithStampAsync(context, library, cancellationToken)).Mangas;

    /// <summary>
    /// Returns the cached library manga graph together with the mutation stamp captured before
    /// the graph query that produced it. A cached graph whose stamp no longer matches the
    /// coordinator's current mutation versions is reloaded so callers cannot derive fresh
    /// titles/ownership from a pre-mutation graph.
    /// </summary>
    private async Task<(
        List<Manga> Mangas,
        LibraryMutationStamp Stamp
    )> GetLibraryGraphWithStampAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (library.Id == 0)
        {
            LibraryMutationStamp uncachedStamp = CaptureLibraryMutationStamp(library);
            List<Manga> uncached = await LoadLibraryGraphAsync(context, library, cancellationToken);
            return (uncached, uncachedStamp);
        }

        LibraryGraphEntry entry = _libraryGraphs.GetOrAdd(library.Id, static _ => new());
        lock (entry.Sync)
        {
            if (entry.Value is { } cached && IsSourceCacheStampCurrent(entry.Stamp))
            {
                return (cached, entry.Stamp!);
            }
        }

        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (entry.Sync)
            {
                if (entry.Value is { } cached && IsSourceCacheStampCurrent(entry.Stamp))
                {
                    return (cached, entry.Stamp!);
                }
            }

            LibraryMutationStamp stamp = CaptureLibraryMutationStamp(library);
            List<Manga> loaded = await LoadLibraryGraphAsync(context, library, cancellationToken);
            lock (entry.Sync)
            {
                entry.Value = loaded;
                entry.Stamp = stamp;
                return (loaded, stamp);
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static Task<List<Manga>> LoadLibraryGraphAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken
    ) =>
        context
            .MangaSeries.Include(m => m.OtherTitles)
            .AsNoTracking()
            .Where(m => m.LibraryId == library.Id)
            .ToListAsync(cancellationToken);

    public async Task<HashSet<string>> GetOwnedSeriesTitlesBaseAsync(
        ApplicationDbContext? context,
        Manga manga,
        ILogger logger,
        CancellationToken cancellationToken,
        Library? library = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        int mangaId = manga.Id;
        if (context is null || mangaId == 0)
        {
            return CollectLoadedSeriesTitles(manga);
        }

        OwnedSeriesTitlesEntry entry = _ownedSeriesTitles.GetOrAdd(mangaId, static _ => new());
        lock (entry.Sync)
        {
            if (
                entry.Value is { } cached
                && (library is null || IsSourceCacheStampCurrent(entry.Stamp))
            )
            {
                HashSet<string> copy = new(cached, StringComparer.Ordinal);
                AddLoadedSeriesTitles(manga, copy);
                return copy;
            }
        }

        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (entry.Sync)
            {
                if (
                    entry.Value is { } cached
                    && (library is null || IsSourceCacheStampCurrent(entry.Stamp))
                )
                {
                    HashSet<string> copy = new(cached, StringComparer.Ordinal);
                    AddLoadedSeriesTitles(manga, copy);
                    return copy;
                }
            }

            LibraryMutationStamp? stamp = library is null
                ? null
                : CaptureLibraryMutationStamp(library);
            int libraryId = library?.Id ?? manga.LibraryId;

            HashSet<string> titles = CollectLoadedSeriesTitles(manga);
            try
            {
                List<string> storedTitles = await context
                    .MangaAlternativeTitles.Where(t => t.MangaId == mangaId)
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
                logger?.LogWarning(
                    ex,
                    "Could not load stored alternative titles for manga {MangaId}; using loaded titles.",
                    mangaId
                );
                // A failed stored-title query must not poison the scan cache; the next call
                // retries the database and this caller gets the loaded-title fallback.
                return titles;
            }

            lock (entry.Sync)
            {
                entry.Value = new HashSet<string>(titles, StringComparer.Ordinal);
                entry.LibraryId = libraryId;
                entry.Stamp = stamp;
                HashSet<string> copy = new(entry.Value, StringComparer.Ordinal);
                AddLoadedSeriesTitles(manga, copy);
                return copy;
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static HashSet<string> CollectLoadedSeriesTitles(Manga manga)
    {
        var titles = new HashSet<string>(StringComparer.Ordinal);
        AddLoadedSeriesTitles(manga, titles);
        return titles;
    }

    private static void AddLoadedSeriesTitles(Manga manga, HashSet<string> titles)
    {
        if (!string.IsNullOrWhiteSpace(manga.PrimaryTitle))
        {
            titles.Add(manga.PrimaryTitle);
        }

        foreach (MangaAlternativeTitle alternative in manga.OtherTitles ?? [])
        {
            if (!string.IsNullOrWhiteSpace(alternative.Title))
            {
                titles.Add(alternative.Title);
            }
        }
    }

    /// <summary>
    /// Returns the mutation-entry root policy decision for <paramref name="library" />.
    /// </summary>
    /// <remarks>
    /// The reversible bind-mount probe (<see cref="ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync" />)
    /// is deliberately performed once per root set per scan: parallel first mutations
    /// single-flight through the per-key gate, and the resulting decision is cached. Every
    /// subsequent mutation still revalidates the configured roots (existence, readability,
    /// same/aliased identity) with the non-mutating scan policy in
    /// <see cref="RevalidateRootMutationDecisionAsync" />. This narrows, but does not
    /// eliminate, the TOCTOU window for a bind-mount alias created after the first probe; that
    /// trade-off is intentional for the scan performance requirement. A failed revalidation
    /// drops the cached proceed so the next attempt probes again.
    /// </remarks>
    public async Task<ArchiveDecision> GetOrEvaluateRootMutationDecisionAsync(
        Library library,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        var key = new RootGuardKey(
            library.Id,
            library.NotUpscaledLibraryPath ?? string.Empty,
            library.UpscaledLibraryPath ?? string.Empty
        );
        RootGuardEntry entry = _rootGuards.GetOrAdd(key, static _ => new());
        ArchiveDecision? cached;
        int revision;
        lock (entry.Sync)
        {
            cached = entry.Decision;
            revision = entry.Revision;
        }

        if (cached is { } existingDecision)
        {
            return await RevalidateRootMutationDecisionAsync(
                entry,
                existingDecision,
                revision,
                library,
                logger,
                cancellationToken
            );
        }

        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (entry.Sync)
            {
                cached = entry.Decision;
                revision = entry.Revision;
            }

            if (cached is null)
            {
                ArchiveDecision decision =
                    await ArchiveFileSafety.EvaluateLibraryRootAliasesForMutationAsync(
                        library.NotUpscaledLibraryPath,
                        library.UpscaledLibraryPath,
                        logger,
                        cancellationToken
                    );
                lock (entry.Sync)
                {
                    entry.Decision = decision;
                    entry.Revision++;
                }

                return decision;
            }

            existingDecision = cached.Value;
        }
        finally
        {
            entry.Gate.Release();
        }

        return await RevalidateRootMutationDecisionAsync(
            entry,
            existingDecision,
            revision,
            library,
            logger,
            cancellationToken
        );
    }

    private static async Task<ArchiveDecision> RevalidateRootMutationDecisionAsync(
        RootGuardEntry entry,
        ArchiveDecision cached,
        int observedRevision,
        Library library,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (cached.Action != ArchiveMutationDecision.Proceed)
        {
            // A cached refusal/unavailability stays fail-closed for the whole scan and never
            // authorizes a mutation attempt.
            return cached;
        }

        ArchiveDecision scanDecision =
            await ArchiveFileSafety.EvaluateLibraryRootAliasesForScanAsync(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath,
                logger,
                cancellationToken
            );
        if (scanDecision.Action == ArchiveMutationDecision.Proceed)
        {
            lock (entry.Sync)
            {
                if (entry.Decision == cached && entry.Revision == observedRevision)
                {
                    return cached;
                }
            }

            return new ArchiveDecision(
                ArchiveMutationDecision.Refuse,
                "the library root mutation policy cache changed during validation; failing closed"
            );
        }

        // Roots became missing, equal, symlinked or ambiguous mid-scan: invalidate the cached
        // proceed so the next attempt re-probes, and fail this operation closed.
        lock (entry.Sync)
        {
            if (entry.Decision == cached)
            {
                entry.Decision = null;
                entry.Revision++;
            }
        }

        return scanDecision;
    }

    public bool TryRunSafetyArtifactSurfaceOnce(Library library, Action<HashSet<string>> run)
    {
        SafetyArtifactState state = GetSafetyArtifactState(library);
        lock (state.Sync)
        {
            if (state.Surfaced && !state.Dirty)
            {
                return false;
            }

            state.Surfaced = true;
            state.Dirty = false;
            try
            {
                run(state.SeenArtifactPaths);
                return true;
            }
            catch
            {
                state.Dirty = true;
                throw;
            }
        }
    }

    public void MarkSafetyArtifactsDirty(Library? library)
    {
        if (library is null)
        {
            return;
        }

        SafetyArtifactState state = GetSafetyArtifactState(library);
        lock (state.Sync)
        {
            state.Dirty = true;
        }
    }

    /// <summary>
    /// Records a legacy partial staging candidate discovered by the top-level library scan's safety
    /// artifact surface so its warning can be deferred to the guarded cleanup pass.
    /// </summary>
    public void AddDeferredLegacyPartialCandidate(
        Library library,
        DeferredLegacyPartialCandidate candidate
    )
    {
        SafetyArtifactState state = GetSafetyArtifactState(library);
        lock (state.Sync)
        {
            state.LegacyPartialCandidates.Add(candidate);
        }
    }

    /// <summary>
    /// Atomically drains the deferred legacy partial staging candidates collected for
    /// <paramref name="library" /> during the current scan.
    /// </summary>
    public List<DeferredLegacyPartialCandidate> ConsumeDeferredLegacyPartialCandidates(
        Library library
    )
    {
        SafetyArtifactState state = GetSafetyArtifactState(library);
        lock (state.Sync)
        {
            if (state.LegacyPartialCandidates.Count == 0)
            {
                return [];
            }

            var candidates = new List<DeferredLegacyPartialCandidate>(
                state.LegacyPartialCandidates
            );
            state.LegacyPartialCandidates.Clear();
            return candidates;
        }
    }

    private SafetyArtifactState GetSafetyArtifactState(Library library)
    {
        var key = new SafetyArtifactRootKey(
            library.Id,
            library.NotUpscaledLibraryPath ?? string.Empty,
            library.UpscaledLibraryPath ?? string.Empty
        );
        return _safetySurfaces.GetOrAdd(key, static _ => new SafetyArtifactState());
    }

    internal readonly record struct DeferredLegacyPartialCandidate(
        string Path,
        string ConfiguredRoot,
        string RootKind,
        string ScanScope
    );

    public ResolvedLibraryRoots GetResolvedLibraryRoots(Library library)
    {
        var key = new LibraryRootKey(
            library.Id,
            library.NotUpscaledLibraryPath ?? string.Empty,
            library.UpscaledLibraryPath ?? string.Empty
        );
        return _resolvedRoots.GetOrAdd(
            key,
            static (_, currentLibrary) => ComputeResolvedLibraryRoots(currentLibrary),
            library
        );
    }

    public static ResolvedLibraryRoots ComputeResolvedLibraryRoots(Library library)
    {
        string rawNotRoot = library.NotUpscaledLibraryPath;
        string resolvedNotRoot = string.IsNullOrEmpty(rawNotRoot)
            ? string.Empty
            : ArchiveFileSafety.ResolvePhysicalPath(rawNotRoot);
        string? resolvedUpscaledRoot = null;
        if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            resolvedUpscaledRoot = ArchiveFileSafety.ResolvePhysicalPath(
                library.UpscaledLibraryPath
            );
        }

        bool notRootSameOrUnderUpscaled =
            resolvedUpscaledRoot is not null
            && !string.IsNullOrEmpty(resolvedNotRoot)
            && ArchiveFileSafety.IsSameOrUnderResolvedDirectory(
                resolvedNotRoot,
                resolvedUpscaledRoot
            );
        bool upscaledRootSameOrUnderNotRoot =
            resolvedUpscaledRoot is not null
            && !string.IsNullOrEmpty(resolvedNotRoot)
            && ArchiveFileSafety.IsSameOrUnderResolvedDirectory(
                resolvedUpscaledRoot,
                resolvedNotRoot
            );
        return new ResolvedLibraryRoots(
            resolvedNotRoot,
            resolvedUpscaledRoot,
            notRootSameOrUnderUpscaled,
            upscaledRootSameOrUnderNotRoot
        );
    }

    public IntegrityCounters? Counters { get; private set; } = counters;

    internal void AttachCounters(IntegrityCounters counters)
    {
        Counters ??= counters;
    }

    public RootFilenameCandidateSnapshot SearchRootByFileName(string root, string? fileName)
    {
        string key = NormalizeRootKey(root);
        LibraryDirectoryIndex index = _rootFilenameIndexes.GetOrAdd(
            key,
            _ => new LibraryDirectoryIndex(root, Counters)
        );
        return index.EnsureSnapshot(
            fileName,
            forceFresh: false,
            countAsEpochBuild: false,
            usable: true
        );
    }

    /// <summary>
    ///     Returns the shared per-root directory index, creating it on first use. The mutation epoch
    ///     tracks and mutates these same instances, so one enumeration per root backs both views.
    /// </summary>
    internal LibraryDirectoryIndex GetOrCreateDirectoryIndex(string root)
    {
        string key = NormalizeRootKey(root);
        return _rootFilenameIndexes.GetOrAdd(key, _ => new LibraryDirectoryIndex(root, Counters));
    }

    public void ApplySuccessfulFileMove(string? sourcePath, string? targetPath)
    {
        if (
            string.IsNullOrWhiteSpace(sourcePath)
            || string.IsNullOrWhiteSpace(targetPath)
            || LibraryDirectoryIndex.PathsNormalizeEqual(sourcePath, targetPath)
        )
        {
            return;
        }

        foreach (LibraryDirectoryIndex entry in SnapshotFilenameEntries())
        {
            entry.ApplyMove(sourcePath, targetPath);
        }
    }

    public void ApplySuccessfulFileDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        foreach (LibraryDirectoryIndex entry in SnapshotFilenameEntries())
        {
            entry.ApplyDelete(path);
        }
    }

    public void InvalidateFilenameIndexesForPaths(params string?[] paths)
    {
        // A path mutation may create or remove a journal (journal files are siblings of targets).
        InvalidateJournalFilesCache();
        LibraryDirectoryIndex[] entries = SnapshotFilenameEntries();
        foreach (LibraryDirectoryIndex entry in entries)
        {
            bool affected = false;
            foreach (string? path in paths)
            {
                if (
                    !string.IsNullOrWhiteSpace(path)
                    && LibraryDirectoryIndex.IsPathUnderRoot(path, entry.Root)
                )
                {
                    affected = true;
                    break;
                }
            }

            if (!affected)
            {
                continue;
            }

            entry.Invalidate();
        }
    }

    private LibraryDirectoryIndex[] SnapshotFilenameEntries()
    {
        if (_rootFilenameIndexes.IsEmpty)
        {
            return [];
        }

        return _rootFilenameIndexes.Values.ToArray();
    }

    private static string NormalizeRootKey(string root) =>
        PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized) ? normalized : root;

    private sealed class LibraryGraphEntry
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim Gate = new(1, 1);
        public List<Manga>? Value;
        public LibraryMutationStamp? Stamp;
    }

    private sealed class OwnedSeriesTitlesEntry
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim Gate = new(1, 1);
        public HashSet<string>? Value;
        public int LibraryId;
        public LibraryMutationStamp? Stamp;
    }

    private sealed class RootGuardEntry
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim Gate = new(1, 1);
        public ArchiveDecision? Decision;
        public int Revision;
    }

    private sealed class SafetyArtifactState
    {
        public readonly object Sync = new();
        public readonly HashSet<string> SeenArtifactPaths = new(StringComparer.Ordinal);
        public readonly List<DeferredLegacyPartialCandidate> LegacyPartialCandidates = new();
        public bool Surfaced;
        public bool Dirty;
    }

    private sealed class CandidateOwnershipSnapshotEntry
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim Gate = new(1, 1);
        public LibraryIntegrityChecker.CandidateOwnershipTitleSnapshot? Value;
        public LibraryMutationStamp? Stamp;
    }

    private readonly record struct RootGuardKey(
        int LibraryId,
        string NotUpscaledRoot,
        string UpscaledRoot
    );

    private readonly record struct SafetyArtifactRootKey(
        int LibraryId,
        string NotUpscaledRoot,
        string UpscaledRoot
    );

    private readonly record struct LibraryRootKey(
        int LibraryId,
        string NotUpscaledRoot,
        string UpscaledRoot
    );

    internal static void InvalidateSharedOriginalIndex(
        Library? library,
        LibraryScanCache? scanCache,
        OriginalArchiveIndex? index = null
    )
    {
        index?.Invalidate();
        if (
            library is not null
            && library.Id != 0
            && scanCache is not null
            && scanCache.OriginalIndexes.TryGetValue(
                library.Id,
                out CachedOriginalArchiveIndex? cached
            )
        )
        {
            cached.Invalidate();
        }
    }

    internal static async Task<OriginalArchiveIndex> GetOriginalArchiveIndexAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache
    )
    {
        if (scanCache is null || library.Id == 0)
        {
            return await OriginalArchiveIndex.LoadForLibraryAsync(
                context,
                library,
                cancellationToken
            );
        }

        CachedOriginalArchiveIndex cached = scanCache.OriginalIndexes.GetOrAdd(
            library.Id,
            static _ => new CachedOriginalArchiveIndex()
        );
        return await cached.GetAsync(
            (token, refreshMutationChangedSources) =>
                scanCache.LoadOriginalArchiveIndexAsync(
                    context,
                    library,
                    refreshMutationChangedSources,
                    token
                ),
            cancellationToken
        );
    }

    /// <summary>
    /// Builds the library's original archive index for a cache-backed load. A version-stale
    /// reload clears the cached library graph, per-series titles and candidate-ownership
    /// snapshots and queries the library graph directly so the rebuilt index derives its titles
    /// from the rows the new mutation version covers. The same check applies to source caches
    /// populated before any baseline existed: a populated source cache whose captured mutation
    /// stamp no longer matches the coordinator's current versions is refreshed the same way, so a
    /// first baseline load cannot capture a new stamp over a pre-mutation graph. Same-data loads
    /// keep sharing the current cached graph.
    /// </summary>
    private async Task<OriginalArchiveIndex> LoadOriginalArchiveIndexAsync(
        ApplicationDbContext context,
        Library library,
        bool refreshMutationChangedSources,
        CancellationToken cancellationToken
    )
    {
        // Capture one baseline stamp before judging source-cache freshness. Comparing every
        // populated source cache against the same baseline removes the check-then-recapture
        // window where a publication between validation and index build could pair old graph
        // rows with a newly captured stamp.
        LibraryMutationStamp baselineStamp = CaptureLibraryMutationStamp(library);
        if (refreshMutationChangedSources || HasStaleLibrarySourceCache(library.Id, baselineStamp))
        {
            InvalidateLibrarySourceCachesForMutationVersionChange();
            OriginalArchiveIndex direct = await OriginalArchiveIndex.LoadForLibraryAsync(
                context,
                library,
                cancellationToken
            );
            return RejectBuiltIndexIfMutationAdvanced(direct);
        }

        (List<Manga> libraryMangas, LibraryMutationStamp graphStamp) =
            await GetLibraryGraphWithStampAsync(context, library, cancellationToken);
        if (AfterGraphAcquiredBeforeIndexBuild is { } hook)
        {
            await hook();
        }

        OriginalArchiveIndex built = await OriginalArchiveIndex.LoadForLibraryAsync(
            context,
            library,
            libraryMangas,
            graphStamp,
            cancellationToken
        );
        return RejectBuiltIndexIfMutationAdvanced(built);
    }

    /// <summary>
    ///     Test-only hook invoked after source-cache freshness validation and graph acquisition,
    ///     immediately before the index is built from that graph. Null in production.
    /// </summary>
    internal Func<Task>? AfterGraphAcquiredBeforeIndexBuild { get; set; }

    /// <summary>
    ///     Fails closed when the mutation stamp paired with an index no longer matches the
    ///     coordinator's current generations: drops the source caches derived from the stale
    ///     graph and marks the index stale so it is never returned as fresh. The cache retries
    ///     with a source refresh; direct callers see a stale index and refuse to mutate.
    /// </summary>
    private OriginalArchiveIndex RejectBuiltIndexIfMutationAdvanced(OriginalArchiveIndex index)
    {
        bool stampVersionChanged = false;
        if (index.MutationStamp.IsVersioned)
        {
            index.MutationStamp.GetCurrentRefusal(out stampVersionChanged);
        }

        index.GetMutationStaleReason(out bool indexVersionChanged);
        if (stampVersionChanged || indexVersionChanged)
        {
            InvalidateLibrarySourceCachesForMutationVersionChange();
            index.Invalidate();
        }

        return index;
    }

    /// <summary>
    /// True when a populated library graph, owned series titles or candidate-ownership snapshot
    /// entry for <paramref name="libraryId" /> was stamped under a mutation version the
    /// coordinator has since advanced (or has no verifiable stamp). An absent entry is not stale:
    /// the caller then populates it from the current database state.
    /// </summary>
    private bool HasStaleLibrarySourceCache(int libraryId, LibraryMutationStamp baselineStamp)
    {
        if (_libraryGraphs.TryGetValue(libraryId, out LibraryGraphEntry? graph))
        {
            lock (graph.Sync)
            {
                if (
                    graph.Value is not null
                    && !IsSourceCacheStampCurrentForBaseline(graph.Stamp, baselineStamp)
                )
                {
                    return true;
                }
            }
        }

        if (
            _candidateOwnershipSnapshots.TryGetValue(
                libraryId,
                out CandidateOwnershipSnapshotEntry? ownership
            )
        )
        {
            lock (ownership.Sync)
            {
                if (
                    ownership.Value is not null
                    && !IsSourceCacheStampCurrentForBaseline(ownership.Stamp, baselineStamp)
                )
                {
                    return true;
                }
            }
        }

        foreach (KeyValuePair<int, OwnedSeriesTitlesEntry> pair in _ownedSeriesTitles)
        {
            OwnedSeriesTitlesEntry owned = pair.Value;
            lock (owned.Sync)
            {
                if (
                    owned.Value is not null
                    && owned.LibraryId == libraryId
                    && !IsSourceCacheStampCurrentForBaseline(owned.Stamp, baselineStamp)
                )
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    ///     True when a source-cache entry's captured stamp matches the coherent baseline stamp
    ///     captured before validation. An empty baseline (no valid library roots) only matches an
    ///     empty entry stamp; an unversioned or mismatched stamp is stale.
    /// </summary>
    private static bool IsSourceCacheStampCurrentForBaseline(
        LibraryMutationStamp? stamp,
        LibraryMutationStamp baselineStamp
    )
    {
        if (stamp is null)
        {
            return false;
        }

        if (baselineStamp.IsEmpty)
        {
            return stamp.IsEmpty;
        }

        if (!baselineStamp.IsVersioned || !stamp.IsVersioned)
        {
            return false;
        }

        if (stamp.Generations.Count != baselineStamp.Generations.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, long> pair in baselineStamp.Generations)
        {
            if (!stamp.Generations.TryGetValue(pair.Key, out long value) || value != pair.Value)
            {
                return false;
            }
        }

        return true;
    }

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
    /// snapshot cache. Called when a mutation epoch load really fails or its shared baseline
    /// cannot be validated, so no cached authorization survives a state the epoch could not
    /// adopt. The unified epoch load itself reuses this cache's baseline (see
    /// <see cref="LibraryMutationCommitEpoch" />) and deliberately does NOT invalidate it when
    /// the epoch derives from the same data.
    /// </summary>
    /// <remarks>
    /// Shared root directory indexes are deliberately not invalidated here. Guarded mutations
    /// apply their exact move/delete delta to those indexes and failure paths invalidate the
    /// affected roots, so marking every root dirty forced a second recursive root enumeration
    /// whenever a parallel chapter worker searched after the mutation epoch was opened. That
    /// made the per-root build count depend on chapter scheduling; the epoch's commit-time
    /// missing-chapter validation reads the same shared indexes, which stay complete and
    /// delta-current for as long as no unguarded write dirties them.
    /// </remarks>
    public void InvalidateCachesForMutationEpoch()
    {
        foreach (CachedOriginalArchiveIndex cached in OriginalIndexes.Values)
        {
            cached.Invalidate();
        }

        InvalidateJournalFilesCache();
        InvalidateLibrarySourceCachesForMutationVersionChange();
    }

    /// <summary>
    /// Drops the scan cache's library graph, per-series title and candidate-ownership title
    /// snapshots so they are reloaded from the database. Called when a cached original archive
    /// baseline is reloaded after a mutation version change and on real epoch invalidation; never
    /// for a same-data reuse of a current baseline.
    /// </summary>
    private void InvalidateLibrarySourceCachesForMutationVersionChange()
    {
        _libraryGraphs.Clear();
        _ownedSeriesTitles.Clear();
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
        CancellationToken cancellationToken,
        LibraryRootSet? libraryRoots = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        AttachCounters(counters);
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
                    cancellationToken,
                    libraryRoots: libraryRoots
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

    /// <summary>
    /// Cached library-wide mutation epoch snapshot: one fresh complete original archive index
    /// (derived from the scan cache's <see cref="CachedOriginalArchiveIndex" /> when the cache
    /// backs this epoch, so one database build per library backs both views; the epoch then
    /// re-resolves the baseline's entry paths against the current filesystem with no DB re-query,
    /// keeping its guards honest across filesystem changes that did not advance the mutation
    /// version), row path inventory and lazy complete per-root filename maps that receive the
    /// same move/delete/create deltas as the filesystem mutations. When the epoch is cache-backed its
    /// per-root maps are the scan cache's shared <see cref="LibraryDirectoryIndex" /> instances, so
    /// one enumeration per root backs both views and a single delta application updates both. The
    /// library mutation gate is NOT held between mutation batches; each mutation operation acquires
    /// a batch lease, verifies this snapshot is still current under the gate, reloads/reloads-or-poisons
    /// when a writer advanced the versions, and publishes its version bump while still holding the
    /// gate when the batch completes. External writers can still race the filesystem, which is why
    /// evaluation remains fail-closed on any incomplete or unverifiable state.
    /// </summary>
    internal sealed class LibraryMutationCommitEpoch : IAsyncDisposable, IDisposable
    {
        private readonly object _sync = new();
        private readonly SemaphoreSlim _reloadGate = new(1, 1);
        private readonly LibraryScanCache? _cache;
        private readonly Library _library;
        private readonly LibraryRootSet _libraryRoots;
        private readonly IntegrityCounters _counters;
        private readonly object _rootMapsSync = new();
        private readonly Dictionary<string, LibraryDirectoryIndex> _rootMaps = new(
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
            LibraryRootSet libraryRoots,
            IntegrityCounters counters,
            OriginalArchiveIndex index,
            RowPathInventory rowPathInventory
        )
        {
            _cache = cache;
            _library = library;
            _libraryRoots = libraryRoots;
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
        internal LibraryMutationEpochCoordinator.ActiveMutationBatch? ActiveBatchScope { get; set; }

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
            CancellationToken cancellationToken,
            LibraryRootSet? libraryRoots = null
        )
        {
            LibraryRootSet effectiveRoots = libraryRoots
                ?? LibraryRootSet.Create([
                    library.NotUpscaledLibraryPath,
                    library.UpscaledLibraryPath,
                ]);
            (OriginalArchiveIndex? loaded, RowPathInventory? rowPaths, string? failure) =
                await TryLoadFreshSnapshotAsync(
                    cache,
                    context,
                    library,
                    counters,
                    cancellationToken,
                    effectiveRoots
                );
            if (loaded is null || rowPaths is null)
            {
                return (null, null, failure ?? "the fresh original archive index is unavailable");
            }

            counters.IncrementEpochCreate();
            var epoch = new LibraryMutationCommitEpoch(
                cache,
                library,
                effectiveRoots,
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
            CancellationToken cancellationToken,
            LibraryRootSet? requiredRoots = null
        )
        {
            counters.IncrementEpochIndexLoad();

            // Unified scan-cache/epoch view: with a cache the epoch derives from the library's
            // CachedOriginalArchiveIndex instead of building a second full index, so one DB
            // build per library backs both views. The cached baseline is reused when it still
            // validates under the held gate and is loaded through the scan-cached library graph
            // when it must be rebuilt. The epoch then re-resolves the baseline's entry paths
            // against the current filesystem (no DB re-query; stamp, not-root and titles are
            // shared) before guarding any mutation, because the baseline resolved them at build
            // time and a filesystem change that did not advance the mutation version — an
            // original archive replaced by a symlink mid-scan, say — would otherwise leave those
            // resolved paths stale and the guard could authorize a delete onto a live target.
            // The cached baseline is only invalidated on a real load failure or version/coverage
            // mismatch, never when the epoch loads the same data.
            bool sharedCacheLoad = cache is not null && library.Id != 0;
            OriginalArchiveIndex loaded;
            try
            {
                if (sharedCacheLoad)
                {
                    CachedOriginalArchiveIndex cached = cache!.OriginalIndexes.GetOrAdd(
                        library.Id,
                        static _ => new CachedOriginalArchiveIndex()
                    );
                    LibraryScanCache refreshCache = cache!;
                    loaded = await cached.GetAsync(
                        (token, refreshMutationChangedSources) =>
                            refreshCache.LoadOriginalArchiveIndexAsync(
                                context,
                                library,
                                refreshMutationChangedSources,
                                token
                            ),
                        cancellationToken
                    );
                }
                else
                {
                    loaded = await OriginalArchiveIndex.LoadForLibraryAsync(
                        context,
                        library,
                        cancellationToken
                    );
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                cache?.InvalidateCachesForMutationEpoch();
                return (null, null, $"could not load a fresh original archive index: {ex.Message}");
            }

            if (loaded is null)
            {
                cache?.InvalidateCachesForMutationEpoch();
                return (null, null, "the fresh original archive index was null");
            }

            if (loaded.IsStale || !loaded.IsComplete)
            {
                string reason = loaded.IsStale
                    ? "the fresh original archive index is already stale"
                    : $"the fresh original archive index is incomplete ({loaded.FailureReason ?? "unknown load failure"})";
                loaded.Invalidate();
                cache?.InvalidateCachesForMutationEpoch();
                return (null, null, reason);
            }

            if (sharedCacheLoad)
            {
                if (
                    requiredRoots is not null
                    && !LibraryMutationValidation.TryValidateVersionedSnapshot(
                        loaded,
                        requiredRoots,
                        out string? validationReason
                    )
                )
                {
                    // A real version/coverage mismatch: coordinate invalidation so no cached
                    // authorization survives across the epoch boundary, and fail closed.
                    loaded.Invalidate();
                    cache!.InvalidateCachesForMutationEpoch();
                    return (
                        null,
                        null,
                        $"the shared original archive index could not be validated for the mutation epoch ({validationReason})"
                    );
                }

                // Re-resolve the baseline's entry paths against the current filesystem. The
                // cached baseline resolved them when it was built, so a filesystem change that
                // did not advance the mutation version would leave those resolved paths stale
                // and the epoch's guards could authorize a mutation onto a stale physical
                // identity. WithEntries rebuilds a distinct instance — the epoch's deltas and
                // invalidations never touch the cached baseline — sharing the stamp, not-root
                // and titles, with no database re-query, so one DB build still backs both views.
                loaded = loaded.WithEntries(loaded.Entries);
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
        /// the roots) and reloads a fresh index/row inventory and invalidates the derived root
        /// maps when another writer advanced the versions. Returns false (and poisons the epoch)
        /// when a fresh complete load cannot be produced; fail closed.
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
                        cancellationToken,
                        _libraryRoots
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

        private bool IsIndexCurrentLocked(OriginalArchiveIndex? index) =>
            LibraryMutationValidation.TryValidateVersionedSnapshot(index, _libraryRoots, out _);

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
                OriginalArchiveIndex? refreshed = current.RefreshMutationVersionBaseline(
                    batch.RootSet
                );
                if (refreshed is null)
                {
                    PoisonLocked();
                    return false;
                }

                // The old snapshot keeps its captured stamp untouched and fails closed through
                // the generation mismatch; only this epoch moves to the refreshed sharing copy.
                _index = refreshed;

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
                        _cache.RefreshCachedOriginalIndexBaselineIfCurrent(
                            _library.Id,
                            batch.RootSet
                        );
                    }
                }

                return true;
            }
        }

        private bool AllBuiltRootFilenameMapsReflectCurrentStateLocked()
        {
            lock (_rootMapsSync)
            {
                foreach (LibraryDirectoryIndex state in _rootMaps.Values)
                {
                    if (!state.ReflectsCurrentState())
                    {
                        return false;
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
                    if (PhysicalPathResolver.TryNormalizeFullPath(combined, out string normalized))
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

                if (!PhysicalPathResolver.TryNormalizeFullPath(rawRoot, out string normalizedRoot))
                {
                    continue;
                }

                if (
                    !ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedCandidate, normalizedRoot)
                )
                {
                    continue;
                }

                try
                {
                    string relative = Path.GetRelativePath(normalizedRoot, normalizedCandidate);
                    candidateDirectory = Path.GetDirectoryName(relative) ?? string.Empty;
                    candidateFirstSegment = LibraryIntegrityFileOperations.GetFirstDirectorySegment(
                        relative
                    );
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

                OriginalArchiveIndex? refreshed = RefreshCapturedBaselineLocked(updated);
                if (refreshed is null)
                {
                    PoisonLocked();
                    return false;
                }

                _index = refreshed;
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

                OriginalArchiveIndex? refreshed = RefreshCapturedBaselineLocked(updated);
                if (refreshed is null)
                {
                    PoisonLocked();
                    return false;
                }

                _index = refreshed;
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

                OriginalArchiveIndex? refreshed = RefreshCapturedBaselineLocked(updated);
                if (refreshed is null)
                {
                    PoisonLocked();
                    return false;
                }

                _index = refreshed;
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

                OriginalArchiveIndex? refreshed = RefreshCapturedBaselineLocked(updated);
                if (refreshed is null)
                {
                    PoisonLocked();
                    return false;
                }

                _index = refreshed;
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

                OriginalArchiveIndex? refreshed = RefreshCapturedBaselineLocked(updated);
                if (refreshed is null)
                {
                    PoisonLocked();
                    return false;
                }

                _index = refreshed;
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

        private OriginalArchiveIndex? RefreshCapturedBaselineLocked(OriginalArchiveIndex updated)
        {
            // The epoch holds the library mutation gate while applying its own deltas; re-capture
            // the current version baseline so its own under-gate snapshot stays current if this
            // batch has published (or a future per-batch worker publishes) a version bump. The
            // refreshed index shares entry storage with the delta result; a null result means the
            // baseline cannot be re-captured and the caller must poison fail-closed.
            OriginalArchiveIndex? refreshed = updated.RefreshMutationVersionBaseline(_libraryRoots);
            if (refreshed is null)
            {
                return null;
            }

            _hasUnsyncedSharedIndexDelta = true;
            return refreshed;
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
                foreach (LibraryDirectoryIndex state in _rootMaps.Values)
                {
                    if (_cache is null)
                    {
                        // A transient epoch owns its directory indexes: drop their built data
                        // with it, exactly like Dispose does.
                        state.Reset();
                    }
                    else
                    {
                        // A cache-backed epoch shares the scan cache's per-root indexes, whose
                        // documented semantics keep them alive across epoch lifecycle events
                        // (see Dispose). Never Reset a shared map: that would silently clear
                        // its dirty state and force a full re-enumeration. Invalidate marks it
                        // dirty so the next access rebuilds it fail-closed while any existing
                        // dirty state is preserved.
                        state.Invalidate();
                    }
                }
            }
        }

        private LibraryDirectoryIndex GetOrCreateRootState(string root)
        {
            string key = NormalizeRootKey(root);
            lock (_rootMapsSync)
            {
                if (_rootMaps.TryGetValue(key, out LibraryDirectoryIndex? tracked))
                {
                    return tracked;
                }

                // With a scan cache the epoch shares the cache's per-root index so one enumeration
                // per root backs both views; a transient epoch owns its private index.
                LibraryDirectoryIndex state = _cache is not null
                    ? _cache.GetOrCreateDirectoryIndex(root)
                    : new LibraryDirectoryIndex(root, _counters);
                _rootMaps[key] = state;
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

            LibraryDirectoryIndex state = GetOrCreateRootState(root);
            return state.EnsureSnapshot(fileName, forceFresh, countAsEpochBuild: true, usable);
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
                // The shared per-root index may have been built during the scan phase, before
                // external writes that the commit protocol must still see (an original appearing
                // mid-scan is exactly what this validation guards against). Re-enumerate so the
                // commit decides on the filesystem state at commit time, not at scan-build time.
                RootFilenameCandidateSnapshot snapshot = EnsureRootFilenameSnapshot(
                    root,
                    fileName: null,
                    forceFresh: true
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

        public RootFilenameCandidateSnapshot SearchRootFileName(string root, string? fileName) =>
            EnsureRootFilenameSnapshot(root, fileName);

        public void ApplyFileMove(string? sourcePath, string? targetPath)
        {
            if (
                string.IsNullOrWhiteSpace(sourcePath)
                || string.IsNullOrWhiteSpace(targetPath)
                || LibraryDirectoryIndex.PathsNormalizeEqual(sourcePath, targetPath)
            )
            {
                return;
            }

            foreach (LibraryDirectoryIndex state in SnapshotRootStates())
            {
                state.ApplyMove(sourcePath, targetPath);
            }
        }

        public void ApplyFileDelete(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            foreach (LibraryDirectoryIndex state in SnapshotRootStates())
            {
                state.ApplyDelete(path);
            }
        }

        public void ApplyFileCreate(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            foreach (LibraryDirectoryIndex state in SnapshotRootStates())
            {
                state.ApplyCreate(path);
            }
        }

        public void InvalidateFilenameMapsForPaths(params string?[] paths)
        {
            if (paths.Length == 0)
            {
                return;
            }

            foreach (LibraryDirectoryIndex state in SnapshotRootStates())
            {
                bool affected = false;
                foreach (string? path in paths)
                {
                    if (
                        !string.IsNullOrWhiteSpace(path)
                        && LibraryDirectoryIndex.IsPathUnderRoot(path, state.Root)
                    )
                    {
                        affected = true;
                        break;
                    }
                }

                if (!affected)
                {
                    continue;
                }

                state.Invalidate();
            }
        }

        public void InvalidateAllFilenameMaps()
        {
            foreach (LibraryDirectoryIndex state in SnapshotRootStates())
            {
                state.Invalidate();
            }
        }

        private LibraryDirectoryIndex[] SnapshotRootStates()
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
                if (_cache is null)
                {
                    // A transient epoch owns its directory indexes; drop their built data with it.
                    ClearRootMapsLocked();
                }

                // A cache-backed epoch shares its directory indexes with the scan cache, whose
                // documented semantics keep scan-wide root maps alive across epoch lifecycle
                // events; only this epoch's tracking is dropped here.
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
