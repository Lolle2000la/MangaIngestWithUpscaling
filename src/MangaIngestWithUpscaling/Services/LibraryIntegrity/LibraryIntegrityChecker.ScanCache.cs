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
    internal sealed class CachedOriginalArchiveIndex
    {
        private const int MaxReloadAttempts = 3;
        private readonly object _sync = new();
        private readonly SemaphoreSlim _reloadGate = new(1, 1);
        private OriginalArchiveIndex? _index;
        private long _generation;

        private static bool IsFreshCachedIndex(OriginalArchiveIndex? index) =>
            index is not null
            && index.IsComplete
            && !index.IsStale
            && index.GetMutationStaleReason() is null;

        public async Task<OriginalArchiveIndex> GetAsync(
            Func<CancellationToken, Task<OriginalArchiveIndex>> load,
            CancellationToken cancellationToken
        )
        {
            for (int attempt = 0; ; attempt++)
            {
                long observedGeneration;
                OriginalArchiveIndex? current;
                lock (_sync)
                {
                    current = _index;
                    if (IsFreshCachedIndex(current))
                    {
                        return current!;
                    }

                    observedGeneration = _generation;
                }

                await _reloadGate.WaitAsync(cancellationToken);
                try
                {
                    lock (_sync)
                    {
                        current = _index;
                        if (IsFreshCachedIndex(current))
                        {
                            return current!;
                        }

                        observedGeneration = _generation;
                    }

                    OriginalArchiveIndex loaded;
                    try
                    {
                        loaded = await load(cancellationToken);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        loaded = OriginalArchiveIndex.FromEntries(
                            [],
                            isComplete: false,
                            failureReason: $"could not reload the original archive index: {ex.Message}"
                        );
                    }

                    lock (_sync)
                    {
                        if (_generation == observedGeneration)
                        {
                            _index = loaded;
                            return loaded;
                        }
                    }

                    // An invalidation happened while this load was in flight: the loaded graph may
                    // predate a newly moved/created original, so never publish or return it fresh.
                    loaded.Invalidate();
                    if (attempt + 1 >= MaxReloadAttempts)
                    {
                        // Constant invalidation: return a stale-marked index so every evaluation
                        // fails closed instead of publishing a stale index as fresh.
                        return loaded;
                    }
                }
                finally
                {
                    _reloadGate.Release();
                }
            }
        }

        public void Invalidate()
        {
            lock (_sync)
            {
                _generation++;
                _index?.Invalidate();
            }
        }

        /// <summary>
        /// Re-captures the current mutation version baseline on a still-current complete cached
        /// index after the checker's own successful held-gate batch published its version bump.
        /// Stale/incomplete snapshots are left untouched so the next load reloads fresh.
        /// </summary>
        internal void RefreshBaselineIfCurrent(IEnumerable<string?> libraryRoots)
        {
            lock (_sync)
            {
                OriginalArchiveIndex? current = _index;
                if (current is null || current.IsStale || !current.IsComplete)
                {
                    return;
                }

                current.RefreshMutationVersionBaseline(libraryRoots);
            }
        }

        internal bool TryPublishDelta(
            OriginalArchiveIndex expectedBase,
            int chapterId,
            IReadOnlyList<string> newPaths
        )
        {
            lock (_sync)
            {
                if (
                    !ReferenceEquals(_index, expectedBase)
                    || !expectedBase.IsComplete
                    || expectedBase.IsStale
                )
                {
                    return false;
                }

                OriginalArchiveIndex? newIndex = expectedBase.TryReplaceChapterEntries(
                    chapterId,
                    newPaths
                );
                if (newIndex is null)
                {
                    _generation++;
                    _index?.Invalidate();
                    return false;
                }

                _generation++;
                expectedBase.Invalidate();
                _index = newIndex;
                return true;
            }
        }
    }

    private static void InvalidateSharedOriginalIndex(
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

    private async Task<OriginalArchiveIndex> GetOriginalArchiveIndexAsync(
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
            async token =>
            {
                List<Manga> libraryMangas = await scanCache.GetLibraryGraphAsync(
                    context,
                    library,
                    token
                );
                return await OriginalArchiveIndex.LoadForLibraryAsync(
                    context,
                    library,
                    libraryMangas,
                    token
                );
            },
            cancellationToken
        );
    }

    private async Task<List<Manga>> GetLibraryGraphAsync(
        ApplicationDbContext context,
        Library library,
        LibraryScanCache? scanCache,
        CancellationToken cancellationToken
    )
    {
        if (scanCache is null)
        {
            return await context
                .MangaSeries.Include(m => m.OtherTitles)
                .AsNoTracking()
                .Where(m => m.LibraryId == library.Id)
                .ToListAsync(cancellationToken);
        }

        return await scanCache.GetLibraryGraphAsync(context, library, cancellationToken);
    }

    private async Task<IReadOnlyCollection<string>> GetOwnedSeriesTitlesAsync(
        ApplicationDbContext context,
        Manga manga,
        ILogger logger,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache,
        string? expectedTitle = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        LibraryScanCache cache = scanCache ?? new LibraryScanCache { Counters = _counters };
        HashSet<string> titles = await cache.GetOwnedSeriesTitlesBaseAsync(
            context,
            manga,
            logger,
            cancellationToken
        );
        if (!string.IsNullOrWhiteSpace(expectedTitle))
        {
            titles.Add(expectedTitle);
        }

        return titles;
    }

    internal sealed record ResolvedLibraryRoots(
        string ResolvedNotUpscaledRoot,
        string? ResolvedUpscaledRoot,
        bool NotUpscaledRootSameOrUnderUpscaledRoot,
        bool UpscaledRootSameOrUnderNotUpscaledRoot
    );

    internal sealed record RootFilenameCandidateSnapshot(
        IReadOnlyList<string> Paths,
        bool Complete,
        Exception? Error,
        long Sequence
    );

    /// <summary>
    /// Per-top-level-scan memo of the library-wide original archive index, so each chapter in a
    /// parallel scan reuses one load instead of reloading every manga and chapter of the library.
    /// The index object is invalidated after every mutation that changes original ownership or rows;
    /// the next access reloads it through the calling worker's own DbContext.
    /// </summary>
    internal sealed partial class LibraryScanCache
    {
        public ConcurrentDictionary<int, CachedOriginalArchiveIndex> OriginalIndexes { get; } =
            new();

        private readonly ConcurrentDictionary<int, LibraryGraphEntry> _libraryGraphs = new();

        private readonly ConcurrentDictionary<int, OwnedSeriesTitlesEntry> _ownedSeriesTitles =
            new();

        private readonly ConcurrentDictionary<RootGuardKey, RootGuardEntry> _rootGuards = new();

        private readonly ConcurrentDictionary<
            SafetyArtifactRootKey,
            SafetyArtifactState
        > _safetySurfaces = new();

        private readonly ConcurrentDictionary<LibraryRootKey, ResolvedLibraryRoots> _resolvedRoots =
            new();

        private readonly ConcurrentDictionary<string, RootFilenameEntry> _rootFilenameIndexes = new(
            StringComparer.Ordinal
        );

        private readonly ConcurrentDictionary<
            int,
            CandidateOwnershipSnapshotEntry
        > _candidateOwnershipSnapshots = new();

        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void RefreshCachedOriginalIndexBaselineIfCurrent(
            int libraryId,
            IEnumerable<string?> libraryRoots
        )
        {
            if (OriginalIndexes.TryGetValue(libraryId, out CachedOriginalArchiveIndex? cached))
            {
                cached.RefreshBaselineIfCurrent(libraryRoots);
            }
        }

        /// <summary>
        /// Returns the library's candidate-ownership title snapshot, building it at most once per
        /// library per cache lifetime (until invalidated by a mutation epoch). Building it once
        /// makes per-candidate ownership checks O(own titles) instead of O(all series titles).
        /// </summary>
        public async Task<CandidateOwnershipTitleSnapshot> GetCandidateOwnershipTitleSnapshotAsync(
            ApplicationDbContext context,
            Library library,
            IntegrityCounters counters,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (library.Id == 0)
            {
                List<Manga> uncached = await LoadLibraryGraphAsync(
                    context,
                    library,
                    cancellationToken
                );
                counters.IncrementOwnershipSnapshotBuild();
                return BuildCandidateOwnershipTitleSnapshot(uncached);
            }

            CandidateOwnershipSnapshotEntry entry = _candidateOwnershipSnapshots.GetOrAdd(
                library.Id,
                static _ => new CandidateOwnershipSnapshotEntry()
            );
            lock (entry.Sync)
            {
                if (entry.Value is { } cached)
                {
                    return cached;
                }
            }

            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                lock (entry.Sync)
                {
                    if (entry.Value is { } cached)
                    {
                        return cached;
                    }
                }

                List<Manga> mangas = await GetLibraryGraphAsync(
                    context,
                    library,
                    cancellationToken
                );
                CandidateOwnershipTitleSnapshot snapshot = BuildCandidateOwnershipTitleSnapshot(
                    mangas
                );
                counters.IncrementOwnershipSnapshotBuild();
                lock (entry.Sync)
                {
                    entry.Value ??= snapshot;
                    return entry.Value;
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
            _candidateOwnershipSnapshots.Clear();
        }

        internal static CandidateOwnershipTitleSnapshot BuildCandidateOwnershipTitleSnapshot(
            IReadOnlyList<Manga> libraryMangas
        )
        {
            var snapshot = new CandidateOwnershipTitleSnapshot();
            foreach (Manga libraryManga in libraryMangas)
            {
                var owned = new MangaOwnedTitleSet();
                foreach (string title in EnumerateMangaTitles(libraryManga))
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
                    snapshot.TitleDirectoryMangaCounts.TryGetValue(
                        directory,
                        out int directoryCount
                    );
                    snapshot.TitleDirectoryMangaCounts[directory] = directoryCount + 1;
                }
            }

            return snapshot;
        }

        public async Task<List<Manga>> GetLibraryGraphAsync(
            ApplicationDbContext context,
            Library library,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (library.Id == 0)
            {
                return await LoadLibraryGraphAsync(context, library, cancellationToken);
            }

            LibraryGraphEntry entry = _libraryGraphs.GetOrAdd(library.Id, static _ => new());
            lock (entry.Sync)
            {
                if (entry.Value is { } cached)
                {
                    return cached;
                }
            }

            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                lock (entry.Sync)
                {
                    if (entry.Value is { } cached)
                    {
                        return cached;
                    }
                }

                List<Manga> loaded = await LoadLibraryGraphAsync(
                    context,
                    library,
                    cancellationToken
                );
                lock (entry.Sync)
                {
                    entry.Value ??= loaded;
                    return entry.Value;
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
            CancellationToken cancellationToken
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
                if (entry.Value is { } cached)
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
                    if (entry.Value is { } cached)
                    {
                        HashSet<string> copy = new(cached, StringComparer.Ordinal);
                        AddLoadedSeriesTitles(manga, copy);
                        return copy;
                    }
                }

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
                    entry.Value ??= new HashSet<string>(titles, StringComparer.Ordinal);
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
            var key = new SafetyArtifactRootKey(
                library.Id,
                library.NotUpscaledLibraryPath ?? string.Empty,
                library.UpscaledLibraryPath ?? string.Empty
            );
            SafetyArtifactState state = _safetySurfaces.GetOrAdd(
                key,
                static _ => new SafetyArtifactState()
            );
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

            var key = new SafetyArtifactRootKey(
                library.Id,
                library.NotUpscaledLibraryPath ?? string.Empty,
                library.UpscaledLibraryPath ?? string.Empty
            );
            SafetyArtifactState state = _safetySurfaces.GetOrAdd(
                key,
                static _ => new SafetyArtifactState()
            );
            lock (state.Sync)
            {
                state.Dirty = true;
            }
        }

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

        public IntegrityCounters? Counters { get; set; }

        public RootFilenameCandidateSnapshot SearchRootByFileName(string root, string? fileName)
        {
            string key = NormalizeRootKey(root);
            RootFilenameEntry entry = _rootFilenameIndexes.GetOrAdd(key, _ => new RootFilenameEntry(
                root,
                Counters
            ));
            lock (entry.Sync)
            {
                if (entry.Index is null || entry.Dirty)
                {
                    entry.Rebuild();
                }

                return entry.Snapshot(fileName);
            }
        }

        public void ApplySuccessfulFileMove(string? sourcePath, string? targetPath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetPath))
            {
                return;
            }

            if (PathsNormalizeEqual(sourcePath, targetPath))
            {
                return;
            }

            foreach (RootFilenameEntry entry in SnapshotFilenameEntries())
            {
                bool sourceAffected = IsPathUnderRoot(sourcePath, entry.Root);
                bool targetAffected = IsPathUnderRoot(targetPath, entry.Root);
                if (!sourceAffected && !targetAffected)
                {
                    continue;
                }

                lock (entry.Sync)
                {
                    if (entry.Index is null || !entry.Index.Complete)
                    {
                        entry.Dirty = true;
                        continue;
                    }

                    if (sourceAffected)
                    {
                        RemovePath(entry.Index.Map, sourcePath);
                    }

                    if (targetAffected)
                    {
                        AddPath(entry.Index.Map, targetPath);
                    }
                }
            }
        }

        public void ApplySuccessfulFileDelete(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            foreach (RootFilenameEntry entry in SnapshotFilenameEntries())
            {
                if (!IsPathUnderRoot(path, entry.Root))
                {
                    continue;
                }

                lock (entry.Sync)
                {
                    if (entry.Index is null || !entry.Index.Complete)
                    {
                        entry.Dirty = true;
                        continue;
                    }

                    RemovePath(entry.Index.Map, path);
                }
            }
        }

        public void InvalidateFilenameIndexesForPaths(params string?[] paths)
        {
            RootFilenameEntry[] entries = SnapshotFilenameEntries();
            foreach (RootFilenameEntry entry in entries)
            {
                bool affected = false;
                foreach (string? path in paths)
                {
                    if (!string.IsNullOrWhiteSpace(path) && IsPathUnderRoot(path, entry.Root))
                    {
                        affected = true;
                        break;
                    }
                }

                if (!affected)
                {
                    continue;
                }

                lock (entry.Sync)
                {
                    if (entry.Index is not null)
                    {
                        entry.Dirty = true;
                    }
                }
            }
        }

        private RootFilenameEntry[] SnapshotFilenameEntries()
        {
            if (_rootFilenameIndexes.IsEmpty)
            {
                return [];
            }

            return _rootFilenameIndexes.Values.ToArray();
        }

        private static string NormalizeRootKey(string root) =>
            PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized)
                ? normalized
                : root;

        private static bool PathsNormalizeEqual(string left, string right)
        {
            try
            {
                if (
                    !PhysicalPathResolver.TryNormalizeFullPath(left, out string fullLeft)
                    || !PhysicalPathResolver.TryNormalizeFullPath(right, out string fullRight)
                )
                {
                    return false;
                }

                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return string.Equals(fullLeft, fullRight, comparison);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPathUnderRoot(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            {
                return false;
            }

            try
            {
                if (
                    !PhysicalPathResolver.TryNormalizeFullPath(path, out string fullPath)
                    || !PhysicalPathResolver.TryNormalizeFullPath(root, out string fullRoot)
                )
                {
                    return false;
                }

                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (string.Equals(fullPath, fullRoot, comparison))
                {
                    return true;
                }

                string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;
                return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, comparison);
            }
            catch
            {
                return false;
            }
        }

        private static void RemovePath(Dictionary<string, List<string>> map, string path)
        {
            string fileName = Path.GetFileName(path);
            if (
                string.IsNullOrEmpty(fileName) || !map.TryGetValue(fileName, out List<string>? list)
            )
            {
                return;
            }

            list.RemoveAll(existing => PathsNormalizeEqual(existing, path));
            if (list.Count == 0)
            {
                map.Remove(fileName);
            }
        }

        private static void AddPath(Dictionary<string, List<string>> map, string path)
        {
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName))
            {
                return;
            }

            if (!map.TryGetValue(fileName, out List<string>? list))
            {
                list = [];
                map.Add(fileName, list);
            }

            if (list.Any(existing => PathsNormalizeEqual(existing, path)))
            {
                return;
            }

            list.Add(path);
        }

        private sealed class LibraryGraphEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public List<Manga>? Value;
        }

        private sealed class OwnedSeriesTitlesEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public HashSet<string>? Value;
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
            public bool Surfaced;
            public bool Dirty;
        }

        private sealed class RootFilenameEntry
        {
            public readonly object Sync = new();
            public readonly string Root;
            private readonly IntegrityCounters? _counters;
            public RootFilenameData? Index;
            public bool Dirty;
            public long Sequence;

            public RootFilenameEntry(string root, IntegrityCounters? counters)
            {
                Root = root;
                _counters = counters;
            }

            public void Rebuild()
            {
                _counters?.IncrementFilenameMapBuild(Root);
                Index = BuildRootFilenameData(Root);
                Dirty = false;
                Sequence++;
            }

            public RootFilenameCandidateSnapshot Snapshot(string? fileName)
            {
                if (Index is null)
                {
                    return new([], Complete: false, Error: null, Sequence);
                }

                return Index.CreateSnapshot(fileName, Sequence);
            }
        }

        private static RootFilenameData BuildRootFilenameData(string root)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            bool complete = false;
            Exception? error = null;
            try
            {
                foreach (
                    string entry in Directory.EnumerateFileSystemEntries(
                        root,
                        "*",
                        SearchOption.AllDirectories
                    )
                )
                {
                    string name = Path.GetFileName(entry);
                    if (!map.TryGetValue(name, out List<string>? list))
                    {
                        list = [];
                        map.Add(name, list);
                    }

                    list.Add(entry);
                }

                complete = true;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            return new RootFilenameData(map, complete, error);
        }

        private sealed record RootFilenameData(
            Dictionary<string, List<string>> Map,
            bool Complete,
            Exception? Error
        )
        {
            public RootFilenameCandidateSnapshot CreateSnapshot(string? fileName, long sequence)
            {
                IReadOnlyList<string> paths =
                    !string.IsNullOrEmpty(fileName)
                    && Map.TryGetValue(fileName, out List<string>? list)
                    && list.Count > 0
                        ? list.ToArray()
                        : Array.Empty<string>();
                return new(paths, Complete, Error, sequence);
            }
        }

        private sealed class CandidateOwnershipSnapshotEntry
        {
            public readonly object Sync = new();
            public readonly SemaphoreSlim Gate = new(1, 1);
            public CandidateOwnershipTitleSnapshot? Value;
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
    }
}
