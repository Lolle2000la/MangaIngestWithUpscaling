using System.Collections.Concurrent;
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
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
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

[RegisterScoped]
public partial class LibraryIntegrityChecker(
    ApplicationDbContext dbContext,
    IDbContextFactory<ApplicationDbContext> dbContextFactory,
    IMetadataHandlingService metadataHandling,
    IChapterInIngestRecognitionService chapterRecognitionService,
    IChapterProcessingService chapterProcessingService,
    ITaskQueue taskQueue,
    ICbzConverter cbzConverter,
    ILogger<LibraryIntegrityChecker> logger,
    IOptions<IntegrityCheckerConfig> configOptions,
    ISplitProcessingCoordinator splitProcessingCoordinator,
    ISplitProcessingStateManager stateManager,
    IStringLocalizer<LibraryIntegrityChecker> localizer
) : ILibraryIntegrityChecker
{
    // Bound concurrency to avoid overloading disk/CPU and to keep services thread-safe
    private readonly int _maxDegreeOfParallelism = Math.Clamp(
        configOptions?.Value?.MaxParallelism ?? Environment.ProcessorCount,
        2,
        64
    );

    private readonly int _progressReportInterval = Math.Clamp(
        configOptions?.Value?.MaxParallelism ?? Environment.ProcessorCount,
        10,
        64
    );

    private readonly bool _fixImageExtensions = configOptions?.Value?.FixImageExtensions ?? false;

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(CancellationToken? cancellationToken = null)
    {
        return await CheckIntegrity(new Progress<IntegrityProgress>(_ => { }), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;

        // Load libraries just for progress grouping; chapter processing will be parallelized per-library
        var libraries = await dbContext
            .Libraries.AsNoTracking()
            .Include(l => l.UpscalerProfile)
            .Include(l => l.MangaSeries)
                .ThenInclude(m => m.Chapters)
                    .ThenInclude(c => c.UpscalerProfile)
            .Include(l => l.MangaSeries)
                .ThenInclude(m => m.OtherTitles)
            .ToListAsync(ct);

        int totalChapters = libraries.SelectMany(l => l.MangaSeries).Sum(m => m.Chapters.Count);
        int current = 0;
        progress.Report(
            new IntegrityProgress(totalChapters, current, "all", "Starting integrity check")
        );
        // Track any change flag across libraries in a thread-safe way
        int anyChange = 0;

        foreach (Library library in libraries)
        {
            progress.Report(
                new IntegrityProgress(totalChapters, current, "library", $"Checking {library.Name}")
            );

            bool libraryChanged = await CheckIntegrity(
                library,
                new Progress<IntegrityProgress>(p =>
                {
                    int currentAfter = current;
                    if (p.Scope == "chapter")
                    {
                        // Atomically increment the shared chapter counter; cap separately for reporting
                        currentAfter = Interlocked.Increment(ref current);
                    }

                    int cappedCurrent = currentAfter > totalChapters ? totalChapters : currentAfter;
                    progress.Report(
                        new IntegrityProgress(
                            totalChapters,
                            cappedCurrent,
                            p.Scope,
                            p.StatusMessage
                        )
                    );
                }),
                ct
            );

            if (libraryChanged)
            {
                Interlocked.Exchange(ref anyChange, 1);
            }

            progress.Report(
                new IntegrityProgress(
                    totalChapters,
                    current,
                    "library",
                    $"Completed {library.Name}"
                )
            );
        }

        progress.Report(new IntegrityProgress(totalChapters, totalChapters, "all", "Completed"));
        return anyChange == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(
        Library library,
        CancellationToken? cancellationToken = null
    )
    {
        return await CheckIntegrity(
            library,
            new Progress<IntegrityProgress>(_ => { }),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        Library library,
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        string? refusalReason = await GetLibraryRootRefusalReasonAsync(library, ct);
        if (refusalReason is not null)
        {
            logger.LogError(
                "Refusing to check integrity of library {LibraryName} because its configured roots were refused: {Reason}",
                library.Name,
                refusalReason
            );
            return false;
        }

        // Parallelize per-chapter within the library using fresh DbContexts per task
        // Compute totals via DB to avoid relying on loaded graphs
        int totalChaptersInLibrary = await dbContext
            .Chapters.Where(c => c.Manga!.Library!.Id == library.Id)
            .CountAsync(ct);
        int currentInLibrary = 0;
        progress.Report(
            new IntegrityProgress(
                totalChaptersInLibrary,
                currentInLibrary,
                "library",
                $"Checking {library.Name}"
            )
        );

        List<int> chapterIds = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.Manga!.Library!.Id == library.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);
        int anyChange = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism,
            CancellationToken = ct,
        };
        var scanCache = new LibraryScanCache();

        await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
        {
            bool changed = await ProcessChapterByIdAsync(chapterId, token, scanCache);
            if (changed)
            {
                Interlocked.Exchange(ref anyChange, 1);
            }

            int curr = Interlocked.Increment(ref currentInLibrary);
            // Report progress every few chapters, and always at the last chapter
            if (curr % _progressReportInterval == 0 || curr == totalChaptersInLibrary)
            {
                progress.Report(
                    new IntegrityProgress(
                        totalChaptersInLibrary,
                        curr,
                        "chapter",
                        $"Checked chapter {chapterId} in {library.Name}"
                    )
                );
            }
        });

        // Check for orphaned files after processing existing chapters
        bool orphanedFilesFound = await CheckForOrphanedFiles(
            library,
            progress,
            totalChaptersInLibrary,
            ct
        );
        if (orphanedFilesFound)
        {
            Interlocked.Exchange(ref anyChange, 1);
        }

        progress.Report(
            new IntegrityProgress(
                totalChaptersInLibrary,
                totalChaptersInLibrary,
                "library",
                $"Completed {library.Name}"
            )
        );
        return anyChange == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(Manga manga, CancellationToken? cancellationToken = null)
    {
        return await CheckIntegrity(
            manga,
            new Progress<IntegrityProgress>(_ => { }),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        Manga manga,
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library? library = manga.Library;
        if (library is null)
        {
            library = await dbContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == manga.LibraryId, ct);
            library ??= await dbContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.MangaSeries.Any(m => m.Id == manga.Id), ct);
        }

        string? refusalReason = library is null
            ? null
            : await GetLibraryRootRefusalReasonAsync(library, ct);
        if (refusalReason is not null)
        {
            logger.LogError(
                "Refusing to check integrity of manga {SeriesTitle} in library {LibraryName} because its configured roots were refused: {Reason}",
                manga.PrimaryTitle,
                library!.Name,
                refusalReason
            );
            return false;
        }

        int totalChapters = await dbContext
            .Chapters.Where(c => c.MangaId == manga.Id)
            .CountAsync(ct);
        int current = 0;
        progress.Report(
            new IntegrityProgress(totalChapters, current, "manga", $"Checking {manga.PrimaryTitle}")
        );

        List<int> chapterIds = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);
        int anyChange = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism,
            CancellationToken = ct,
        };
        var scanCache = new LibraryScanCache();

        await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
        {
            bool changed = await ProcessChapterByIdAsync(chapterId, token, scanCache);
            if (changed)
            {
                Interlocked.Exchange(ref anyChange, 1);
            }

            int curr = Interlocked.Increment(ref current);
            progress.Report(
                new IntegrityProgress(
                    totalChapters,
                    curr,
                    "chapter",
                    $"Checked chapter {chapterId} in {manga.PrimaryTitle}"
                )
            );
        });

        if (library != null)
        {
            bool orphanChanged = await CheckForOrphanedFiles(
                library,
                progress,
                totalChapters,
                ct,
                targetManga: manga
            );
            if (orphanChanged)
            {
                Interlocked.Exchange(ref anyChange, 1);
            }
        }

        progress.Report(
            new IntegrityProgress(
                totalChapters,
                totalChapters,
                "manga",
                $"Completed {manga.PrimaryTitle}"
            )
        );
        return anyChange == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> CheckIntegrity(
        Chapter chapter,
        CancellationToken? cancellationToken = null
    )
    {
        try
        {
            CancellationToken ct = cancellationToken ?? CancellationToken.None;
            Library? library = await ResolveChapterLibraryAsync(chapter, ct);
            string? refusalReason = await GetLibraryRootRefusalReasonAsync(library, ct);
            if (refusalReason is not null)
            {
                logger.LogError(
                    "Refusing to check integrity of chapter {chapterFileName} ({chapterId}) of {seriesTitle} because its library's configured roots were refused: {Reason}. Preserving the chapter and its files.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga?.PrimaryTitle,
                    refusalReason
                );
                return true; // Root alias refusal needs attention and must not mutate anything
            }

            var scanCache = new LibraryScanCache();
            var origIntegrity = await CheckOriginalIntegrity(chapter, cancellationToken, scanCache);
            var upscaledIntegrity = IntegrityCheckResult.Ok;
            if (
                origIntegrity != IntegrityCheckResult.Missing
                && origIntegrity != IntegrityCheckResult.Invalid
                && origIntegrity != IntegrityCheckResult.MaybeInProgress
            )
                upscaledIntegrity = await CheckUpscaledIntegrity(
                    chapter,
                    cancellationToken,
                    scanCache
                );

            bool chapterChanged =
                origIntegrity != IntegrityCheckResult.Ok
                || upscaledIntegrity != IntegrityCheckResult.Ok;
            if (chapterChanged)
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} has integrity issues. Original: {origIntegrity}, Upscaled: {upscaledIntegrity}. Check the other log messages for more information on the cause of this.\n\nNote that this doesn't have to be a problem as many problems can and probably were corrected.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle,
                    origIntegrity,
                    upscaledIntegrity
                );
            }

            bool orphanChanged = await ReconcileOrphansForChapterMangaAsync(
                chapter,
                cancellationToken ?? CancellationToken.None
            );
            return chapterChanged || orphanChanged;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An error occurred while checking integrity of chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return true; // An error indicates a problem that needs attention
        }
    }

    /// <summary>
    /// Resolves the owning library for a chapter, loading it through the context when the
    /// navigation properties are not populated. Returns null when no library can be resolved.
    /// </summary>
    private async Task<Library?> ResolveChapterLibraryAsync(
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        Library? library = chapter.Manga?.Library;
        if (library != null)
        {
            return library;
        }

        int mangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
        if (mangaId != 0)
        {
            Manga? manga = await dbContext
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
            if (manga?.Library != null)
            {
                return manga.Library;
            }
        }

        int libraryId = chapter.Manga is { LibraryId: > 0 } mangaNavigation
            ? mangaNavigation.LibraryId
            : 0;

        if (libraryId > 0)
        {
            return await dbContext
                .Libraries.AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == libraryId, cancellationToken);
        }

        return null;
    }

    /// <summary>
    /// Entry-point guard over the central root alias policy. Returns null when the operation may
    /// proceed: either the library has no configured upscaled root (originals are still checked
    /// normally) or the policy allows the operation. Returns the refusal reason when the configured
    /// roots are equal, symlink-aliased, bind-mounted or otherwise unverifiable and all mutation
    /// must be skipped.
    /// </summary>
    private async Task<string?> GetLibraryRootRefusalReasonAsync(
        Library? library,
        CancellationToken cancellationToken
    )
    {
        if (library is null || string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
        {
            return null;
        }

        ArchiveDecision decision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
            library.NotUpscaledLibraryPath,
            library.UpscaledLibraryPath,
            logger,
            cancellationToken
        );
        return decision.Action == ArchiveMutationDecision.Refuse ? decision.Reason : null;
    }

    private async Task<bool> ReconcileOrphansForChapterMangaAsync(
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        int mangaId = chapter.MangaId != 0 ? chapter.MangaId : chapter.Manga?.Id ?? 0;
        if (mangaId == 0)
        {
            return false;
        }

        try
        {
            Manga? manga = await dbContext
                .MangaSeries.AsNoTracking()
                .Include(m => m.Library)
                .FirstOrDefaultAsync(m => m.Id == mangaId, cancellationToken);
            if (manga?.Library == null)
            {
                return false;
            }

            int chapterCount = await dbContext.Chapters.CountAsync(
                c => c.MangaId == mangaId,
                cancellationToken
            );
            return await CheckForOrphanedFiles(
                manga.Library,
                new Progress<IntegrityProgress>(_ => { }),
                chapterCount,
                cancellationToken,
                targetManga: manga
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not reconcile orphaned files for manga {MangaId}.",
                mangaId
            );
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> CheckIntegrity(
        Chapter chapter,
        IProgress<IntegrityProgress> progress,
        CancellationToken? cancellationToken = null
    )
    {
        progress.Report(
            new IntegrityProgress(null, null, "status", $"Checking {chapter.FileName}")
        );
        bool changed = await CheckIntegrity(chapter, cancellationToken);
        // Signal chapter completion; callers increment when Scope == "chapter"
        progress.Report(
            new IntegrityProgress(null, null, "chapter", $"Checked {chapter.FileName}")
        );
        return changed;
    }

    /// <summary>
    /// Checks metadata and corrects it if necessary.
    /// </summary>
    /// <param name="metadata">The metadata to check.</param>
    /// <param name="expectedSeries">The series title the chapter belongs to.</param>
    /// <param name="corrected">The possibly corrected metadata</param>
    /// <returns><c>true</c> if no changes necessary, <c>false</c> if something has was corrected.</returns>
    private bool CheckMetadata(
        ExtractedMetadata metadata,
        string expectedSeries,
        out ExtractedMetadata corrected
    )
    {
        var correctedMetadata = metadata.CheckAndCorrect();
        if (!string.Equals(correctedMetadata.Series, expectedSeries, StringComparison.Ordinal))
        {
            correctedMetadata = correctedMetadata with { Series = expectedSeries };
        }

        if (correctedMetadata != metadata)
        {
            corrected = correctedMetadata;
            return false;
        }

        corrected = metadata;
        return true;
    }

    private async Task<ExtractedMetadata?> TryReadMetadataAsync(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
        {
            return null;
        }

        try
        {
            Task<ExtractedMetadata>? readTask =
                metadataHandling.GetSeriesAndTitleFromComicInfoAsync(filePath);
            if (readTask is null)
            {
                return null;
            }

            return await readTask;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not read metadata from {Path}.", filePath);
            return null;
        }
    }

    /// <summary>
    /// Ensures the archive at <paramref name="filePath"/> has the expected series metadata and a
    /// corrected chapter number. Leaves the file untouched when the metadata cannot be read.
    /// </summary>
    private async Task<bool> EnsureArchiveMetadataAsync(
        string? filePath,
        string expectedSeries,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        ExtractedMetadata? original = await TryReadMetadataAsync(filePath);
        if (original is null)
        {
            return false;
        }

        ExtractedMetadata corrected = original.CheckAndCorrect();
        if (!string.Equals(corrected.Series, expectedSeries, StringComparison.Ordinal))
        {
            corrected = corrected with { Series = expectedSeries };
        }

        if (corrected == original)
        {
            return false;
        }

        await metadataHandling.WriteComicInfoAsync(filePath, corrected);
        return true;
    }

    internal async Task<bool> PagesEqualSafeAsync(string? originalPath, string? upscaledPath)
    {
        if (
            string.IsNullOrEmpty(originalPath)
            || string.IsNullOrEmpty(upscaledPath)
            || LibraryIntegrityFileOperations.PathsEqual(originalPath, upscaledPath)
            || ArchiveFileSafety.AreSamePhysicalFile(originalPath, upscaledPath)
        )
        {
            logger.LogWarning(
                "Refusing to compare archive '{UpscaledPath}' against '{OriginalPath}' because the paths are missing, identical or the same physical file.",
                upscaledPath,
                originalPath
            );
            return false;
        }

        try
        {
            Task<bool>? compareTask = metadataHandling.PagesEqualAsync(originalPath, upscaledPath);
            if (compareTask is null)
            {
                return false;
            }

            return await compareTask;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to compare page sets of {OriginalPath} and {UpscaledPath}.",
                originalPath,
                upscaledPath
            );
            return false;
        }
    }

    private sealed record ChapterOriginalPath(int ChapterId, string Path);

    private sealed record ChapterPathRow(
        int Id,
        int MangaId,
        string? RelativePath,
        string? FileName
    );

    /// <summary>
    /// Per-top-level-scan memo of the library-wide chapter original path index, so each chapter in a
    /// parallel scan reuses one load instead of reloading every manga and chapter of the library.
    /// </summary>
    private sealed class LibraryScanCache
    {
        public ConcurrentDictionary<
            int,
            Lazy<Task<IReadOnlyList<ChapterOriginalPath>>>
        > ChapterOriginalPaths { get; } = new();
    }

    private sealed class CandidateOwnershipContext
    {
        public required string NotRoot { get; init; }
        public required HashSet<string> OwnSeriesTitles { get; init; }
        public required HashSet<string> OwnTitleDirectories { get; init; }
        public required HashSet<string> OtherSeriesTitles { get; init; }
        public required HashSet<string> OtherTitleDirectories { get; init; }
        public required IReadOnlyList<ChapterOriginalPath> ChapterOriginalPaths { get; init; }
    }

    private enum CandidateOwnershipRejection
    {
        None,
        OtherChapterOriginal,
        ConflictingOwnership,
        NotOwned,
    }

    private sealed record CandidateOwnershipResult(
        bool IsOwned,
        CandidateOwnershipRejection Rejection,
        string CandidateDirectory,
        string MetadataSeries
    );

    /// <summary>
    /// Returns true when <paramref name="upscaledFullPath"/> is lexically or physically the same
    /// file as any original archive in the library: the current chapter's row or canonical title
    /// paths, another chapter's original archive path, or any file that resolves under the
    /// not-upscaled library root (for example through a symlinked directory or file alias).
    /// Conservatively returns true when the paths cannot be resolved, so a deletion is never
    /// authorized on an unverifiable alias.
    /// </summary>
    private async Task<bool> IsUpscaledArchiveAliasOfOriginal(
        ApplicationDbContext context,
        Library library,
        Chapter chapter,
        string upscaledFullPath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        try
        {
            string? currentOriginalPath = null;
            try
            {
                currentOriginalPath = chapter.NotUpscaledFullPath;
            }
            catch
            {
                // Navigation properties may not be populated; the explicit paths below still apply.
            }

            if (IsPathOrPhysicalAlias(upscaledFullPath, currentOriginalPath))
            {
                return true;
            }

            List<string> mangaTitles =
                chapter.Manga != null
                    ? await GetMangaTitlesAsync(context, chapter.Manga, cancellationToken)
                    : [];

            if (!string.IsNullOrEmpty(library.NotUpscaledLibraryPath))
            {
                if (!string.IsNullOrEmpty(chapter.FileName) && mangaTitles.Count > 0)
                {
                    foreach (string title in mangaTitles)
                    {
                        if (string.IsNullOrEmpty(title))
                        {
                            continue;
                        }

                        string canonicalOriginal = Path.Combine(
                            library.NotUpscaledLibraryPath,
                            ChapterArchivePath.Relative(title, chapter.FileName)
                        );
                        if (IsPathOrPhysicalAlias(upscaledFullPath, canonicalOriginal))
                        {
                            return true;
                        }
                    }
                }

                string resolvedUpscaled = ArchiveFileSafety.ResolvePhysicalPath(upscaledFullPath);
                string resolvedNotUpscaledRoot = ArchiveFileSafety.ResolvePhysicalPath(
                    library.NotUpscaledLibraryPath
                );
                // A legitimate layout may nest the upscaled root inside the not-upscaled root
                // (e.g. orig=/lib, upscaled=/lib/upscaled). Files that resolve inside the
                // configured upscaled root are not originals merely because that root sits under
                // the not-upscaled root; only aliases equal to or outside the upscaled root fall
                // back to the conservative under-root check.
                bool underUpscaledRoot = false;
                if (!string.IsNullOrWhiteSpace(library.UpscaledLibraryPath))
                {
                    string resolvedUpscaledRoot = ArchiveFileSafety.ResolvePhysicalPath(
                        library.UpscaledLibraryPath
                    );
                    underUpscaledRoot =
                        !IsPathSameOrUnderDirectory(resolvedNotUpscaledRoot, resolvedUpscaledRoot)
                        && IsPathSameOrUnderDirectory(resolvedUpscaled, resolvedUpscaledRoot);
                }

                if (
                    !underUpscaledRoot
                    && IsPathSameOrUnderDirectory(resolvedUpscaled, resolvedNotUpscaledRoot)
                )
                {
                    return true;
                }
            }

            IReadOnlyList<ChapterOriginalPath> chapterOriginalPaths =
                await GetLibraryChapterOriginalPathsAsync(
                    context,
                    library,
                    cancellationToken,
                    scanCache
                );
            return chapterOriginalPaths.Any(entry =>
                IsPathOrPhysicalAlias(entry.Path, upscaledFullPath)
            );
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not verify whether upscaled archive '{UpscaledPath}' is an original archive; refusing to delete it.",
                upscaledFullPath
            );
            return true;
        }
    }

    private async Task<bool> ShouldRefuseUpscaledArchiveAsOriginalAliasAsync(
        ApplicationDbContext context,
        Chapter chapter,
        string? upscaledPath,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        if (string.IsNullOrEmpty(upscaledPath))
        {
            return false;
        }

        Library? library = chapter.Manga?.Library;
        if (library is null)
        {
            // Without the owning library the original archive paths cannot be resolved; fail closed.
            return true;
        }

        return await IsUpscaledArchiveAliasOfOriginal(
            context,
            library,
            chapter,
            upscaledPath,
            cancellationToken,
            scanCache
        );
    }

    private static bool IsPathSameOrUnderDirectory(string path, string directory)
    {
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(fullPath, fullDirectory, comparison))
        {
            return true;
        }

        string relative = Path.GetRelativePath(fullDirectory, fullPath);
        if (string.IsNullOrEmpty(relative) || relative == ".")
        {
            return true;
        }

        if (Path.IsPathRooted(relative))
        {
            return false;
        }

        string[] segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries
        );
        return segments.Length == 0 || !string.Equals(segments[0], "..", StringComparison.Ordinal);
    }

    private static bool IsPathOrPhysicalAlias(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
        {
            return false;
        }

        try
        {
            return LibraryIntegrityFileOperations.PathsEqual(left, right)
                || ArchiveFileSafety.AreSamePhysicalFile(left, right);
        }
        catch
        {
            // Unverifiable paths are treated as a possible alias so a deletion is never authorized.
            return true;
        }
    }

    private async Task<CandidateOwnershipContext> LoadCandidateOwnershipContextAsync(
        ApplicationDbContext context,
        Library library,
        Manga? manga,
        IReadOnlyList<string> mangaTitles,
        CancellationToken cancellationToken
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        List<Manga> libraryMangas = await context
            .MangaSeries.Include(m => m.OtherTitles)
            .AsNoTracking()
            .Where(m => m.LibraryId == library.Id)
            .ToListAsync(cancellationToken);

        var ownSeriesTitles = new HashSet<string>(StringComparer.Ordinal);
        var ownTitleDirectories = new HashSet<string>(StringComparer.Ordinal);
        void AddOwnTitle(string? title)
        {
            if (string.IsNullOrEmpty(title))
            {
                return;
            }

            ownSeriesTitles.Add(title);
            ownTitleDirectories.Add(PathEscaper.EscapeDirectoryName(title));
            ownTitleDirectories.Add(title);
        }

        foreach (string title in mangaTitles)
        {
            AddOwnTitle(title);
        }

        if (manga != null)
        {
            foreach (string title in EnumerateMangaTitles(manga))
            {
                AddOwnTitle(title);
            }
        }

        var otherSeriesTitles = new HashSet<string>(StringComparer.Ordinal);
        var otherTitleDirectories = new HashSet<string>(StringComparer.Ordinal);
        var titlesByMangaId = new Dictionary<int, List<string>>();
        foreach (Manga libraryManga in libraryMangas)
        {
            bool isCurrentManga = manga != null && manga.Id != 0 && libraryManga.Id == manga.Id;
            var titles = new List<string>();
            if (isCurrentManga)
            {
                titles.AddRange(ownSeriesTitles);
            }

            foreach (string title in EnumerateMangaTitles(libraryManga))
            {
                if (!titles.Contains(title, StringComparer.Ordinal))
                {
                    titles.Add(title);
                }

                if (isCurrentManga)
                {
                    AddOwnTitle(title);
                }
                else
                {
                    otherSeriesTitles.Add(title);
                    otherTitleDirectories.Add(PathEscaper.EscapeDirectoryName(title));
                    otherTitleDirectories.Add(title);
                }
            }

            titlesByMangaId[libraryManga.Id] = titles;
        }

        List<ChapterPathRow> chapterRows = await context
            .Chapters.AsNoTracking()
            .Where(c => c.Manga.LibraryId == library.Id)
            .Select(c => new ChapterPathRow(c.Id, c.MangaId, c.RelativePath, c.FileName))
            .ToListAsync(cancellationToken);

        List<ChapterOriginalPath> chapterOriginalPaths = BuildChapterOriginalPaths(
            notRoot,
            titlesByMangaId,
            chapterRows
        );

        return new CandidateOwnershipContext
        {
            NotRoot = notRoot,
            OwnSeriesTitles = ownSeriesTitles,
            OwnTitleDirectories = ownTitleDirectories,
            OtherSeriesTitles = otherSeriesTitles,
            OtherTitleDirectories = otherTitleDirectories,
            ChapterOriginalPaths = chapterOriginalPaths,
        };
    }

    private static List<ChapterOriginalPath> BuildChapterOriginalPaths(
        string notRoot,
        Dictionary<int, List<string>> titlesByMangaId,
        IReadOnlyList<ChapterPathRow> chapterRows
    )
    {
        var chapterOriginalPaths = new List<ChapterOriginalPath>();
        foreach (ChapterPathRow row in chapterRows)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(row.RelativePath))
            {
                try
                {
                    paths.Add(Path.Combine(notRoot, row.RelativePath));
                }
                catch
                {
                    // An invalid stored path cannot identify a real archive.
                }
            }

            if (
                !string.IsNullOrEmpty(row.FileName)
                && titlesByMangaId.TryGetValue(row.MangaId, out List<string>? rowTitles)
            )
            {
                foreach (string title in rowTitles)
                {
                    try
                    {
                        paths.Add(
                            Path.Combine(notRoot, ChapterArchivePath.Relative(title, row.FileName))
                        );
                    }
                    catch
                    {
                        // An unconstructable canonical path cannot identify a real archive.
                    }
                }
            }

            foreach (string path in paths)
            {
                chapterOriginalPaths.Add(new ChapterOriginalPath(row.Id, path));
            }
        }

        return chapterOriginalPaths;
    }

    private async Task<IReadOnlyList<ChapterOriginalPath>> LoadLibraryChapterOriginalPathsAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        List<Manga> libraryMangas = await context
            .MangaSeries.Include(m => m.OtherTitles)
            .AsNoTracking()
            .Where(m => m.LibraryId == library.Id)
            .ToListAsync(cancellationToken);

        var titlesByMangaId = new Dictionary<int, List<string>>();
        foreach (Manga libraryManga in libraryMangas)
        {
            var titles = new List<string>();
            foreach (string title in EnumerateMangaTitles(libraryManga))
            {
                if (!titles.Contains(title, StringComparer.Ordinal))
                {
                    titles.Add(title);
                }
            }

            titlesByMangaId[libraryManga.Id] = titles;
        }

        List<ChapterPathRow> chapterRows = await context
            .Chapters.AsNoTracking()
            .Where(c => c.Manga.LibraryId == library.Id)
            .Select(c => new ChapterPathRow(c.Id, c.MangaId, c.RelativePath, c.FileName))
            .ToListAsync(cancellationToken);

        return BuildChapterOriginalPaths(notRoot, titlesByMangaId, chapterRows);
    }

    private async Task<IReadOnlyList<ChapterOriginalPath>> GetLibraryChapterOriginalPathsAsync(
        ApplicationDbContext context,
        Library library,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache
    )
    {
        if (scanCache is null || library.Id == 0)
        {
            return await LoadLibraryChapterOriginalPathsAsync(context, library, cancellationToken);
        }

        Lazy<Task<IReadOnlyList<ChapterOriginalPath>>> lazy =
            scanCache.ChapterOriginalPaths.GetOrAdd(library.Id, _ => new Lazy<
                Task<IReadOnlyList<ChapterOriginalPath>>
            >(
                () => LoadLibraryChapterOriginalPathsAsync(context, library, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication
            ));

        try
        {
            return await lazy.Value;
        }
        catch
        {
            // A faulted or cancelled load must not poison the cache for later chapters.
            scanCache.ChapterOriginalPaths.TryRemove(
                new KeyValuePair<int, Lazy<Task<IReadOnlyList<ChapterOriginalPath>>>>(
                    library.Id,
                    lazy
                )
            );
            throw;
        }
    }

    private static bool OwnsTitleDirectory(
        string directory,
        string? firstSegment,
        HashSet<string> directories
    ) =>
        directories.Contains(directory)
        || (firstSegment != null && directories.Contains(firstSegment));

    private async Task<CandidateOwnershipResult> EvaluateCandidateOwnershipAsync(
        CandidateOwnershipContext ownership,
        string candidatePath,
        string candidateRelative,
        int? excludedChapterId
    )
    {
        string candidateDirectory = Path.GetDirectoryName(candidateRelative) ?? string.Empty;
        string? candidateFirstSegment = LibraryIntegrityFileOperations.GetFirstDirectorySegment(
            candidateRelative
        );

        bool otherChapterOriginal = ownership.ChapterOriginalPaths.Any(entry =>
            (excludedChapterId == null || entry.ChapterId != excludedChapterId)
            && IsPathOrPhysicalAlias(entry.Path, candidatePath)
        );

        bool directoryOwnedByOther = OwnsTitleDirectory(
            candidateDirectory,
            candidateFirstSegment,
            ownership.OtherTitleDirectories
        );
        bool directoryOwnedByCurrent = OwnsTitleDirectory(
            candidateDirectory,
            candidateFirstSegment,
            ownership.OwnTitleDirectories
        );

        ExtractedMetadata? candidateMetadata = await TryReadMetadataAsync(candidatePath);
        string candidateSeries = candidateMetadata?.Series ?? string.Empty;
        bool hasMetadataSeries = !string.IsNullOrEmpty(candidateSeries);
        bool metadataOwnedByOther =
            hasMetadataSeries && ownership.OtherSeriesTitles.Contains(candidateSeries);
        bool metadataOwnedByCurrent =
            hasMetadataSeries && ownership.OwnSeriesTitles.Contains(candidateSeries);

        if (otherChapterOriginal)
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.OtherChapterOriginal,
                candidateDirectory,
                candidateSeries
            );
        }

        if (
            directoryOwnedByOther
            || metadataOwnedByOther
            || (directoryOwnedByCurrent && hasMetadataSeries && !metadataOwnedByCurrent)
        )
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.ConflictingOwnership,
                candidateDirectory,
                candidateSeries
            );
        }

        if (!directoryOwnedByCurrent && !metadataOwnedByCurrent)
        {
            return new CandidateOwnershipResult(
                false,
                CandidateOwnershipRejection.NotOwned,
                candidateDirectory,
                candidateSeries
            );
        }

        return new CandidateOwnershipResult(
            true,
            CandidateOwnershipRejection.None,
            candidateDirectory,
            candidateSeries
        );
    }

    private async Task<List<string>> GetMangaTitlesAsync(
        ApplicationDbContext context,
        Manga manga,
        CancellationToken cancellationToken
    )
    {
        var titles = new List<string>();
        if (!string.IsNullOrEmpty(manga.PrimaryTitle))
        {
            titles.Add(manga.PrimaryTitle);
        }

        if (manga.OtherTitles is { Count: > 0 })
        {
            foreach (var alternative in manga.OtherTitles)
            {
                if (!string.IsNullOrEmpty(alternative.Title))
                {
                    titles.Add(alternative.Title);
                }
            }
        }

        if (manga.Id != 0)
        {
            try
            {
                var storedTitles = await context
                    .MangaAlternativeTitles.AsNoTracking()
                    .Where(t => t.MangaId == manga.Id)
                    .Select(t => t.Title)
                    .ToListAsync(cancellationToken);
                titles.AddRange(storedTitles.Where(t => !string.IsNullOrEmpty(t)));
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "Could not load alternative titles for manga {MangaId}.",
                    manga.Id
                );
            }
        }

        return titles.Distinct(StringComparer.Ordinal).ToList();
    }

    private async Task<IntegrityCheckResult> CheckOriginalIntegrity(
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        return await CheckOriginalIntegrity(dbContext, chapter, cancellationToken, scanCache);
    }

    private async Task<IntegrityCheckResult> CheckOriginalIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library library = chapter.Manga.Library;
        List<string> mangaTitles = await GetMangaTitlesAsync(context, chapter.Manga, ct);

        var (originalOutcome, originalChanged) = await ReconcileChapterOriginalFileAsync(
            context,
            library,
            chapter.Manga,
            chapter,
            mangaTitles,
            orphanOriginalRelativePath: null,
            orphanUpscaledSourcePath: null,
            groupFileName: null,
            uniqueFileNameMatch: false,
            associationConfident: true,
            ct
        );

        if (originalOutcome == OriginalFileOutcome.Ambiguous)
        {
            logger.LogWarning(
                "Original chapter file {chapterFileName} ({chapterId}) of {seriesTitle} could not be located unambiguously. Leaving the chapter and its files untouched.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return IntegrityCheckResult.Invalid;
        }

        if (originalOutcome == OriginalFileOutcome.Unverified)
        {
            logger.LogWarning(
                "Original chapter file {chapterFileName} ({chapterId}) of {seriesTitle} could not be verified as owned by this series. Leaving the chapter and its files untouched.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return IntegrityCheckResult.Invalid;
        }

        if (originalOutcome == OriginalFileOutcome.Missing)
        {
            logger.LogWarning(
                "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Removing.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );

            // Decide whether the upscaled archive may be deleted before mutating anything, so a
            // failed row removal cannot leave the row without its upscaled file.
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
                        if (
                            await IsUpscaledArchiveAliasOfOriginal(
                                context,
                                library,
                                chapter,
                                upscaledFullPath,
                                ct,
                                scanCache
                            )
                        )
                        {
                            logger.LogWarning(
                                "Refusing to delete upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as the original archive. Preserving it.",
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

            context.Remove(chapter);
            try
            {
                await context.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to remove chapter {chapterFileName} ({chapterId}) of {seriesTitle} from database. Preserving its upscaled archive.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                try
                {
                    context.Entry(chapter).State = EntityState.Unchanged;
                }
                catch
                {
                    // Restoring tracker state is best effort; the persisted row is untouched.
                }

                return IntegrityCheckResult.Invalid;
            }

            if (upscaledPathToDelete is not null)
            {
                try
                {
                    File.Delete(upscaledPathToDelete);
                }
                catch (Exception ex)
                {
                    // The row is already gone; a leftover upscaled file is recoverable and must
                    // not fail the removal.
                    logger.LogError(
                        ex,
                        "Failed to delete upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} after removing its database row.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                }
            }

            return IntegrityCheckResult.Missing;
        }

        // Fix image extensions if needed and enabled in configuration
        bool extensionsFixed = false;
        if (_fixImageExtensions)
        {
            try
            {
                if (cbzConverter.FixImageExtensionsInCbz(chapter.NotUpscaledFullPath))
                {
                    logger.LogInformation(
                        "Fixed image file extensions in original chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    extensionsFixed = true;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to fix image extensions in original chapter {chapterFileName} ({chapterId}) of {seriesTitle}. Continuing with other checks.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
            }
        }

        ExtractedMetadata? metadata;
        try
        {
            Task<ExtractedMetadata>? metadataTask =
                metadataHandling.GetSeriesAndTitleFromComicInfoAsync(chapter.NotUpscaledFullPath);
            if (metadataTask is null)
            {
                logger.LogWarning(
                    "Could not read metadata of original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                return IntegrityCheckResult.Invalid;
            }

            metadata = await metadataTask;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to read metadata of original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return IntegrityCheckResult.Invalid;
        }

        if (metadata is null)
        {
            logger.LogWarning(
                "Metadata reader returned no metadata for original chapter {chapterFileName} ({chapterId}) of {seriesTitle}; treating the chapter as invalid.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            return IntegrityCheckResult.Invalid;
        }

        // Check if split detection is needed
        if (
            chapter.Manga?.Library?.StripDetectionMode is { } mode
            && mode != Shared.Data.Analysis.StripDetectionMode.None
        )
        {
            if (await splitProcessingCoordinator.ShouldProcessAsync(chapter.Id, mode, context, ct))
            {
                await splitProcessingCoordinator.EnqueueDetectionAsync(chapter.Id, context, ct);
            }
        }

        // Check split integrity
        var splitIntegrityResult = await CheckSplitIntegrity(context, chapter, ct);
        if (splitIntegrityResult != IntegrityCheckResult.Ok)
        {
            return splitIntegrityResult;
        }

        if (
            !CheckMetadata(
                metadata,
                chapter.Manga?.PrimaryTitle ?? string.Empty,
                out var correctedMetadata
            )
        )
        {
            logger.LogWarning(
                "Metadata of chapter {chapterFileName} ({chapterId}) of {seriesTitle} is incorrect. Correcting.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga?.PrimaryTitle
            );
            await metadataHandling.WriteComicInfoAsync(
                chapter.NotUpscaledFullPath,
                correctedMetadata
            );
            return IntegrityCheckResult.Corrected;
        }

        return originalChanged || extensionsFixed
            ? IntegrityCheckResult.Corrected
            : IntegrityCheckResult.Ok;
    }

    private enum OriginalFileOutcome
    {
        Ok,
        Missing,
        Ambiguous,
        Unverified,
    }

    /// <summary>
    /// Repairs a chapter's original archive path (path/title mismatch, stranded archive under an old
    /// title directory, row pointing at a moved archive) without deleting the only original copy.
    /// </summary>
    private async Task<(
        OriginalFileOutcome Outcome,
        bool Changed
    )> ReconcileChapterOriginalFileAsync(
        ApplicationDbContext context,
        Library library,
        Manga manga,
        Chapter chapter,
        IReadOnlyList<string> mangaTitles,
        string? orphanOriginalRelativePath,
        string? orphanUpscaledSourcePath,
        string? groupFileName,
        bool uniqueFileNameMatch,
        bool associationConfident,
        CancellationToken cancellationToken
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        string oldRelative = chapter.RelativePath;
        string oldRelativeDirectory = Path.GetDirectoryName(oldRelative) ?? string.Empty;
        string oldPath = Path.Combine(notRoot, oldRelative);
        string canonicalDirectory = PathEscaper.EscapeDirectoryName(manga.PrimaryTitle);
        bool changed = false;

        string canonicalOriginalCandidatePath = Path.Combine(
            notRoot,
            ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName)
        );

        bool IsExcludedUpscaledSource(string path)
        {
            if (
                orphanUpscaledSourcePath is null
                || !LibraryIntegrityFileOperations.PathsEqual(path, orphanUpscaledSourcePath)
            )
            {
                return false;
            }

            // The chapter's own original file is never an "orphan upscale", even when its metadata
            // or path makes it look upscaled: treating it as an upscale source would move or delete
            // the only original copy.
            if (LibraryIntegrityFileOperations.PathsEqual(path, oldPath))
            {
                return false;
            }

            try
            {
                if (
                    File.Exists(chapter.NotUpscaledFullPath)
                    && LibraryIntegrityFileOperations.PathsEqual(path, chapter.NotUpscaledFullPath)
                )
                {
                    return false;
                }
            }
            catch
            {
                // Navigation properties may not be populated; oldPath already covers the row path.
            }

            if (
                File.Exists(canonicalOriginalCandidatePath)
                && LibraryIntegrityFileOperations.PathsEqual(path, canonicalOriginalCandidatePath)
            )
            {
                return false;
            }

            return true;
        }

        // Conservatively treat whatever exists at the chapter's original row path as the original,
        // regardless of whether it was detected as an upscaled file elsewhere.
        bool oldExists = File.Exists(oldPath);
        string? orphanOriginalPath = orphanOriginalRelativePath is not null
            ? Path.Combine(notRoot, orphanOriginalRelativePath)
            : null;
        bool orphanOriginalExists =
            orphanOriginalPath is not null
            && File.Exists(orphanOriginalPath)
            && !IsExcludedUpscaledSource(orphanOriginalPath);

        string finalRelative = oldRelative;
        string? locatedSourceRelative = null;

        if (oldExists)
        {
            if (
                orphanOriginalExists
                && !LibraryIntegrityFileOperations.PathsEqual(orphanOriginalPath!, oldPath)
            )
            {
                bool identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                    oldPath,
                    orphanOriginalPath!
                );
                bool canDeleteOrphan =
                    associationConfident
                    && uniqueFileNameMatch
                    && identical
                    && !LibraryIntegrityFileOperations.PathsEqual(orphanOriginalPath!, oldPath);

                if (canDeleteOrphan)
                {
                    if (
                        ArchiveFileSafety.TryDeleteDuplicateFile(
                            orphanOriginalPath!,
                            oldPath,
                            logger
                        )
                    )
                    {
                        LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                            orphanOriginalPath!,
                            notRoot,
                            logger
                        );
                        logger.LogInformation(
                            "Deleted orphaned duplicate original file '{FileName}' at '{SourcePath}' (identical to the existing chapter archive).",
                            groupFileName ?? chapter.FileName,
                            orphanOriginalRelativePath
                        );
                        changed = true;
                    }
                    else
                    {
                        logger.LogWarning(
                            "Could not delete orphaned duplicate original file '{SourcePath}'. Leaving it in place.",
                            orphanOriginalPath
                        );
                    }
                }
                else
                {
                    logger.LogWarning(
                        "Preserving orphaned original file '{SourcePath}' because it differs from (or could not be verified identical to) the existing original for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                        orphanOriginalRelativePath,
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle
                    );
                }
            }

            string targetRelative = string.Equals(
                oldRelativeDirectory,
                canonicalDirectory,
                StringComparison.Ordinal
            )
                ? oldRelative
                : ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName);
            string targetPath = Path.Combine(notRoot, targetRelative);

            if (!LibraryIntegrityFileOperations.PathsEqual(oldPath, targetPath))
            {
                if (File.Exists(targetPath))
                {
                    bool identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        oldPath,
                        targetPath
                    );
                    if (identical)
                    {
                        if (ArchiveFileSafety.TryDeleteDuplicateFile(oldPath, targetPath, logger))
                        {
                            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                                oldPath,
                                notRoot,
                                logger
                            );
                            finalRelative = targetRelative;
                            changed = true;
                            logger.LogInformation(
                                "Replaced duplicate original chapter file at old path '{OldPath}' with canonical archive '{TargetPath}'.",
                                oldRelative,
                                targetRelative
                            );
                        }
                        else
                        {
                            logger.LogWarning(
                                "Could not delete duplicate original chapter file at old path '{OldPath}'. Preserving both files and keeping the chapter on '{OldPath}'.",
                                oldRelative,
                                oldRelative
                            );
                            finalRelative = oldRelative;
                        }
                    }
                    else
                    {
                        logger.LogWarning(
                            "Canonical original archive '{TargetPath}' already exists and differs from the chapter's archive at '{OldPath}'. Preserving both files.",
                            targetRelative,
                            oldRelative
                        );
                        finalRelative = oldRelative;
                    }
                }
                else if (
                    LibraryIntegrityFileOperations.MoveFile(
                        oldPath,
                        targetPath,
                        logger,
                        overwrite: false
                    )
                )
                {
                    LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                        oldPath,
                        notRoot,
                        logger
                    );
                    finalRelative = targetRelative;
                    changed = true;
                    logger.LogInformation(
                        "Relocated original chapter file '{FileName}' from '{OldRelativePath}' to '{TargetRelativePath}'.",
                        chapter.FileName,
                        oldRelative,
                        targetRelative
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Failed to relocate original chapter file '{OldPath}' to canonical path '{TargetPath}'. Leaving it in place.",
                        oldPath,
                        targetPath
                    );
                    finalRelative = oldRelative;
                }
            }
        }
        else
        {
            var candidatePaths = new List<string>();
            void AddCandidate(string path)
            {
                if (
                    !File.Exists(path)
                    || IsExcludedUpscaledSource(path)
                    || candidatePaths.Any(existing =>
                        LibraryIntegrityFileOperations.PathsEqual(existing, path)
                    )
                )
                {
                    return;
                }

                candidatePaths.Add(path);
            }

            string relativeFileName = Path.GetFileName(oldRelative);
            AddCandidate(
                Path.Combine(
                    notRoot,
                    ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName)
                )
            );
            foreach (string title in mangaTitles)
            {
                AddCandidate(
                    Path.Combine(notRoot, ChapterArchivePath.Relative(title, chapter.FileName))
                );
                if (
                    !string.IsNullOrEmpty(relativeFileName)
                    && !string.Equals(relativeFileName, chapter.FileName, StringComparison.Ordinal)
                )
                {
                    AddCandidate(
                        Path.Combine(notRoot, ChapterArchivePath.Relative(title, relativeFileName))
                    );
                }
            }

            if (orphanOriginalExists)
            {
                AddCandidate(orphanOriginalPath!);
            }

            bool recursiveSearchCompleted = false;
            if (string.IsNullOrWhiteSpace(notRoot) || !Directory.Exists(notRoot))
            {
                logger.LogWarning(
                    "Could not search for original chapter file '{FileName}' ({ChapterId}) under the not-upscaled library root '{Root}' because it is missing or inaccessible; treating the chapter as unverified.",
                    chapter.FileName,
                    chapter.Id,
                    notRoot
                );
            }
            else
            {
                try
                {
                    foreach (
                        string file in Directory.EnumerateFiles(
                            notRoot,
                            "*",
                            SearchOption.AllDirectories
                        )
                    )
                    {
                        if (
                            string.Equals(
                                Path.GetFileName(file),
                                chapter.FileName,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            AddCandidate(file);
                        }
                    }

                    recursiveSearchCompleted = true;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Could not complete recursive search for chapter '{FileName}' ({ChapterId}) under {Root}; treating the chapter as unverified.",
                        chapter.FileName,
                        chapter.Id,
                        notRoot
                    );
                }
            }

            CandidateOwnershipContext ownership = await LoadCandidateOwnershipContextAsync(
                context,
                library,
                manga,
                mangaTitles,
                cancellationToken
            );

            var verifiedCandidates = new List<string>();
            foreach (string candidate in candidatePaths)
            {
                string candidateRelative = Path.GetRelativePath(notRoot, candidate);
                CandidateOwnershipResult ownershipResult = await EvaluateCandidateOwnershipAsync(
                    ownership,
                    candidate,
                    candidateRelative,
                    chapter.Id
                );
                if (ownershipResult.IsOwned)
                {
                    verifiedCandidates.Add(candidate);
                    continue;
                }

                if (ownershipResult.Rejection == CandidateOwnershipRejection.OtherChapterOriginal)
                {
                    logger.LogWarning(
                        "Ignoring same-named original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because it is another chapter's original archive path.",
                        candidateRelative,
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle
                    );
                }
                else if (
                    ownershipResult.Rejection == CandidateOwnershipRejection.ConflictingOwnership
                )
                {
                    logger.LogWarning(
                        "Ignoring same-named original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because its ownership conflicts with another series (directory: '{Directory}', metadata series: '{MetadataSeries}').",
                        candidateRelative,
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle,
                        ownershipResult.CandidateDirectory,
                        ownershipResult.MetadataSeries
                    );
                }
                else
                {
                    logger.LogDebug(
                        "Ignoring same-named original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because its directory and metadata are not owned by this manga.",
                        candidateRelative,
                        chapter.FileName,
                        chapter.Id,
                        manga.PrimaryTitle
                    );
                }
            }

            if (verifiedCandidates.Count > 1)
            {
                logger.LogWarning(
                    "Found multiple possible original files for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}': {Candidates}. Leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle,
                    string.Join(", ", verifiedCandidates)
                );
                return (OriginalFileOutcome.Ambiguous, changed);
            }

            // An incomplete or failed search can never prove the original is absent, and a
            // candidate found from a partial listing must not be adopted or relocated on that
            // basis: treat the chapter as unverified so the row and its upscaled archive survive.
            if (verifiedCandidates.Count <= 1 && !recursiveSearchCompleted)
            {
                logger.LogWarning(
                    "The search for original chapter file '{FileName}' ({ChapterId}) of series '{SeriesTitle}' under '{Root}' could not be completed; treating the chapter as unverified and leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle,
                    notRoot
                );
                return (OriginalFileOutcome.Unverified, changed);
            }

            if (verifiedCandidates.Count == 0)
            {
                if (candidatePaths.Count == 0)
                {
                    return (OriginalFileOutcome.Missing, changed);
                }

                logger.LogWarning(
                    "Found same-named original candidate file(s) for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}', but none could be verified as owned by this series. Leaving the chapter and all candidate files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle
                );
                return (OriginalFileOutcome.Unverified, changed);
            }

            candidatePaths = verifiedCandidates;
            string sourcePath = candidatePaths[0];
            string sourceRelative = Path.GetRelativePath(notRoot, sourcePath);
            locatedSourceRelative = sourceRelative;
            string sourceDirectory = Path.GetDirectoryName(sourceRelative) ?? string.Empty;
            string targetRelative = string.Equals(
                sourceDirectory,
                canonicalDirectory,
                StringComparison.Ordinal
            )
                ? sourceRelative
                : ChapterArchivePath.Relative(manga.PrimaryTitle, chapter.FileName);
            string targetPath = Path.Combine(notRoot, targetRelative);

            if (!LibraryIntegrityFileOperations.PathsEqual(sourcePath, targetPath))
            {
                if (File.Exists(targetPath))
                {
                    bool identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        sourcePath,
                        targetPath
                    );
                    if (identical)
                    {
                        if (
                            ArchiveFileSafety.TryDeleteDuplicateFile(sourcePath, targetPath, logger)
                        )
                        {
                            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                                sourcePath,
                                notRoot,
                                logger
                            );
                            finalRelative = targetRelative;
                            changed = true;
                            logger.LogInformation(
                                "Deleted duplicate original file '{SourcePath}' while canonical archive '{TargetPath}' exists.",
                                sourceRelative,
                                targetRelative
                            );
                        }
                        else
                        {
                            logger.LogWarning(
                                "Could not delete duplicate original file '{SourcePath}' while canonical archive '{TargetPath}' exists. Preserving both files and keeping the chapter on the verified source '{SourcePath}'.",
                                sourceRelative,
                                targetRelative,
                                sourceRelative
                            );
                            finalRelative = sourceRelative;
                            if (
                                !string.Equals(
                                    chapter.RelativePath,
                                    sourceRelative,
                                    StringComparison.Ordinal
                                )
                            )
                            {
                                changed = true;
                            }
                        }
                    }
                    else
                    {
                        logger.LogWarning(
                            "Found original archive '{SourcePath}' and a differing canonical archive '{TargetPath}' for chapter '{FileName}' ({ChapterId}). Preserving both files and keeping the row on the verified source.",
                            sourceRelative,
                            targetRelative,
                            chapter.FileName,
                            chapter.Id
                        );
                        finalRelative = sourceRelative;
                        if (
                            !string.Equals(
                                chapter.RelativePath,
                                sourceRelative,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            changed = true;
                        }
                    }
                }
                else if (
                    LibraryIntegrityFileOperations.MoveFile(
                        sourcePath,
                        targetPath,
                        logger,
                        overwrite: false
                    )
                )
                {
                    LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                        sourcePath,
                        notRoot,
                        logger
                    );
                    finalRelative = targetRelative;
                    changed = true;
                    logger.LogInformation(
                        "Located original chapter file '{FileName}' at '{SourcePath}' and relocated it to '{TargetRelativePath}'.",
                        chapter.FileName,
                        sourceRelative,
                        targetRelative
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Failed to move original chapter file from '{SourcePath}' to '{TargetPath}'. Leaving it untouched.",
                        sourcePath,
                        targetPath
                    );
                    finalRelative = oldRelative;
                }
            }
            else
            {
                finalRelative = targetRelative;
                if (!string.Equals(chapter.RelativePath, targetRelative, StringComparison.Ordinal))
                {
                    changed = true;
                    logger.LogInformation(
                        "Updated chapter '{FileName}' ({ChapterId}) path to located archive '{RelativePath}'.",
                        chapter.FileName,
                        chapter.Id,
                        targetRelative
                    );
                }
            }
        }

        if (!string.Equals(chapter.RelativePath, finalRelative, StringComparison.Ordinal))
        {
            string oldRowRelative = chapter.RelativePath;
            chapter.RelativePath = finalRelative;
            changed = true;
            var priorUpscaledRelatives = new List<string>();
            if (
                !string.IsNullOrEmpty(locatedSourceRelative)
                && !string.Equals(locatedSourceRelative, finalRelative, StringComparison.Ordinal)
            )
            {
                priorUpscaledRelatives.Add(locatedSourceRelative);
            }

            if (
                !string.Equals(oldRowRelative, finalRelative, StringComparison.Ordinal)
                && !priorUpscaledRelatives.Contains(oldRowRelative, StringComparer.Ordinal)
            )
            {
                priorUpscaledRelatives.Add(oldRowRelative);
            }

            foreach (string priorRelative in priorUpscaledRelatives)
            {
                await RelocateUpscaledAfterOriginalPathChangeAsync(
                    library,
                    priorRelative,
                    finalRelative,
                    cancellationToken
                );
            }

            await context.SaveChangesAsync(cancellationToken);
        }

        return (OriginalFileOutcome.Ok, changed);
    }

    private async Task RelocateUpscaledAfterOriginalPathChangeAsync(
        Library library,
        string oldRelative,
        string newRelative,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrEmpty(library.UpscaledLibraryPath)
            || string.Equals(oldRelative, newRelative, StringComparison.Ordinal)
        )
        {
            return;
        }

        try
        {
            string upscaledRoot = library.UpscaledLibraryPath;
            string oldUpscaledPath = Path.Combine(upscaledRoot, oldRelative);
            string newUpscaledPath = Path.Combine(upscaledRoot, newRelative);
            if (LibraryIntegrityFileOperations.PathsEqual(oldUpscaledPath, newUpscaledPath))
            {
                return;
            }

            if (!File.Exists(oldUpscaledPath))
            {
                return;
            }

            if (!File.Exists(newUpscaledPath))
            {
                if (
                    MoveUpscaledFileIntoLibrary(
                        library,
                        oldUpscaledPath,
                        newRelative,
                        newUpscaledPath,
                        cancellationToken
                    )
                )
                {
                    LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                        oldUpscaledPath,
                        upscaledRoot,
                        logger
                    );
                    logger.LogInformation(
                        "Relocated upscaled archive from '{OldPath}' to '{NewPath}' after original path change.",
                        oldRelative,
                        newRelative
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Failed to relocate upscaled archive from '{OldPath}' to '{NewPath}'.",
                        oldRelative,
                        newRelative
                    );
                }
            }
            else if (
                LibraryIntegrityFileOperations.FilesAreByteIdentical(
                    oldUpscaledPath,
                    newUpscaledPath
                )
            )
            {
                if (
                    ArchiveFileSafety.TryDeleteDuplicateFile(
                        oldUpscaledPath,
                        newUpscaledPath,
                        logger
                    )
                )
                {
                    LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                        oldUpscaledPath,
                        upscaledRoot,
                        logger
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Could not delete duplicate upscaled archive '{OldPath}' while canonical archive '{NewPath}' exists. Preserving both files.",
                        oldRelative,
                        newRelative
                    );
                }
            }
            else
            {
                logger.LogWarning(
                    "Both upscaled archive '{OldPath}' and canonical archive '{NewPath}' exist and differ; preserving both files.",
                    oldRelative,
                    newRelative
                );
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to relocate upscaled archive from '{OldRelative}' to '{NewRelative}'.",
                oldRelative,
                newRelative
            );
        }
    }

    private async Task<IntegrityCheckResult> CheckSplitIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken cancellationToken
    )
    {
        var splitState = await context
            .ChapterSplitProcessingStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChapterId == chapter.Id, cancellationToken);

        if (splitState == null)
        {
            // No split processing state - nothing to check
            return IntegrityCheckResult.Ok;
        }

        var findings = await context
            .StripSplitFindings.AsNoTracking()
            .Where(f => f.ChapterId == chapter.Id)
            .ToListAsync(cancellationToken);

        // A chapter left at Processing with no live apply/detection task is stale: the task was
        // canceled or removed (or the process died between enqueue and processing), and neither the
        // cancel path nor RemoveTaskAsync resets the split state. Reset it so the pill does not spin
        // forever and the apply can be re-run.
        if (splitState.Status == SplitProcessingStatus.Processing)
        {
            bool hasLiveTask =
                await splitProcessingCoordinator.HasExistingApplyTaskAsync(
                    chapter.Id,
                    context,
                    cancellationToken
                ) || await HasExistingDetectionTaskAsync(context, chapter.Id, cancellationToken);
            if (!hasLiveTask)
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) is stuck at split status 'Processing' with no live apply/detection task. Resetting so the split application can be re-run.",
                    chapter.FileName,
                    chapter.Id
                );

                if (findings.Count > 0)
                {
                    await stateManager.SetDetectedAsync(
                        chapter.Id,
                        splitState.LastProcessedDetectorVersion,
                        context,
                        cancellationToken
                    );
                }
                else
                {
                    await stateManager.DeleteStateAsync(chapter.Id, context, cancellationToken);
                }

                return IntegrityCheckResult.Corrected;
            }
        }

        if (splitState.Status == SplitProcessingStatus.NoSplitsFound)
        {
            if (findings.Any())
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) has split status 'NoSplitsFound' but findings exist. Resetting status to Detected.",
                    chapter.FileName,
                    chapter.Id
                );

                await stateManager.SetDetectedAsync(
                    chapter.Id,
                    splitState.LastProcessedDetectorVersion,
                    context,
                    cancellationToken
                );

                return IntegrityCheckResult.Corrected;
            }

            if (
                splitState.LastProcessedDetectorVersion
                < SplitDetectionService.CURRENT_DETECTOR_VERSION
            )
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) has split status 'NoSplitsFound' but detection is missing or outdated. Resetting state to ensure re-detection.",
                    chapter.FileName,
                    chapter.Id
                );

                // Removing the state (instead of just changing the status) forces the next integrity
                // check to go through the normal detection pipeline with a clean slate. This avoids
                // having to emulate intermediate status transitions for older detector versions and
                // keeps all version-upgrade semantics centralized in the detection logic itself.
                await stateManager.DeleteStateAsync(chapter.Id, context, cancellationToken);

                return IntegrityCheckResult.Corrected;
            }
        }

        if (splitState.Status == SplitProcessingStatus.Detected && findings.Count == 0)
        {
            logger.LogInformation(
                "Chapter {chapterFileName} ({chapterId}) has split status 'Detected' but 0 findings. Updating status to 'NoSplitsFound'.",
                chapter.FileName,
                chapter.Id
            );

            await stateManager.SetNoSplitsFoundAsync(
                chapter.Id,
                SplitDetectionService.CURRENT_DETECTOR_VERSION,
                context,
                cancellationToken
            );
            return IntegrityCheckResult.Corrected;
        }

        // Check 1: Status is "Applied" but no findings exist
        // However, if LastProcessedDetectorVersion > 0, it means detection was run and found no splits,
        // so this is a valid state (e.g., for large digital banners that can't be split)
        if (
            splitState.Status == SplitProcessingStatus.Applied
            && findings.Count == 0
            && splitState.LastProcessedDetectorVersion == 0
        )
        {
            logger.LogWarning(
                "Chapter {chapterFileName} ({chapterId}) has split status 'Applied' but no split findings exist and detection was never run. Resetting status to Detected.",
                chapter.FileName,
                chapter.Id
            );

            await stateManager.SetDetectedAsync(chapter.Id, 0, context, cancellationToken);

            return IntegrityCheckResult.Corrected;
        }

        // Check 2: Findings exist but status indicates they were never detected
        if (
            findings.Count > 0
            && splitState.LastProcessedDetectorVersion == 0
            && splitState.Status != SplitProcessingStatus.Detected
        )
        {
            logger.LogWarning(
                "Chapter {chapterFileName} ({chapterId}) has {count} split findings but LastProcessedDetectorVersion is 0. Correcting.",
                chapter.FileName,
                chapter.Id,
                findings.Count
            );

            await stateManager.SetDetectedAsync(
                chapter.Id,
                findings.Max(f => f.DetectorVersion),
                context,
                cancellationToken
            );

            return IntegrityCheckResult.Corrected;
        }

        // Check 3: Findings exist with splits but status is "Applied" - verify splits were actually applied
        if (
            splitState.Status == SplitProcessingStatus.Applied
            && findings.Any()
            && File.Exists(chapter.NotUpscaledFullPath)
        )
        {
            try
            {
                using var archive = System.IO.Compression.ZipFile.OpenRead(
                    chapter.NotUpscaledFullPath
                );
                var imageFiles = archive
                    .Entries.Where(e =>
                        Shared.Constants.ImageConstants.SupportedImageExtensions.Contains(
                            Path.GetExtension(e.Name).ToLower()
                        )
                    )
                    .Select(e => Path.GetFileNameWithoutExtension(e.Name))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                // Check if any split parts exist in the archive
                bool hasSplitParts = false;
                foreach (var finding in findings)
                {
                    // Look for _part1, _part2, etc. suffixes
                    if (
                        imageFiles.Any(f =>
                            f.StartsWith(
                                finding.PageFileName + "_part",
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                    )
                    {
                        hasSplitParts = true;
                        break;
                    }
                }

                // Check if original unsplit pages still exist
                bool hasOriginalPages = findings.Any(finding =>
                    imageFiles.Contains(finding.PageFileName)
                );

                if (!hasSplitParts && hasOriginalPages)
                {
                    logger.LogWarning(
                        "Chapter {chapterFileName} ({chapterId}) has split status 'Applied' but split parts are not found in archive. Re-enqueueing split application.",
                        chapter.FileName,
                        chapter.Id
                    );

                    await stateManager.SetDetectedAsync(
                        chapter.Id,
                        splitState.LastProcessedDetectorVersion,
                        context,
                        cancellationToken
                    );

                    // Re-enqueue split application
                    await taskQueue.EnqueueAsync(
                        new ApplySplitsTask(chapter, splitState.LastProcessedDetectorVersion)
                    );

                    return IntegrityCheckResult.Corrected;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to verify split application for chapter {chapterFileName} ({chapterId}). Skipping split integrity check.",
                    chapter.FileName,
                    chapter.Id
                );
            }
        }

        return IntegrityCheckResult.Ok;
    }

    private async Task<IntegrityCheckResult> CheckUpscaledIntegrity(
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        return await CheckUpscaledIntegrity(dbContext, chapter, cancellationToken, scanCache);
    }

    private async Task<IntegrityCheckResult> CheckUpscaledIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library? library = chapter.Manga?.Library;
        string? upscaledRoot = string.IsNullOrEmpty(library?.UpscaledLibraryPath)
            ? null
            : library.UpscaledLibraryPath;
        List<string> mangaTitles =
            library != null
                ? await GetMangaTitlesAsync(context, chapter.Manga!, ct)
                : [chapter.Manga?.PrimaryTitle ?? string.Empty];
        string canonicalRelative =
            library != null
                ? LibraryIntegrityFileOperations.ComputeCanonicalRelativePath(
                    chapter.Manga!,
                    chapter
                )
                : chapter.RelativePath;
        string? canonicalPath =
            upscaledRoot != null ? Path.Combine(upscaledRoot, canonicalRelative) : null;
        bool canonicalExists = canonicalPath != null && File.Exists(canonicalPath);

        if (!chapter.IsUpscaled)
        {
            if (!canonicalExists)
            {
                if (upscaledRoot != null)
                {
                    AlternateUpscaleOutcome alternateOutcome =
                        await TryRelocateAlternateUpscaledAsync(
                            context,
                            chapter,
                            canonicalRelative,
                            canonicalPath!,
                            mangaTitles,
                            ct
                        );
                    if (alternateOutcome == AlternateUpscaleOutcome.Relocated)
                    {
                        return IntegrityCheckResult.Corrected;
                    }
                }

                return IntegrityCheckResult.Ok;
            }

            bool hasExistingUpscaleTask = await HasExistingUpscaleTaskAsync(
                context,
                chapter.Id,
                ct
            );

            // Do not modify the chapter from under the processing task unless the canonical
            // upscale already has the expected page set (the task already produced it).
            if (hasExistingUpscaleTask)
            {
                bool pagesEqual = await PagesEqualSafeAsync(
                    chapter.NotUpscaledFullPath,
                    canonicalPath
                );
                if (!pagesEqual)
                {
                    return IntegrityCheckResult.MaybeInProgress;
                }
            }

            await EnsureChapterPathMatchesCanonicalAsync(
                context,
                library!,
                chapter,
                canonicalRelative,
                ct
            );

            return await CheckUpscaledArchiveValidity(context, chapter, ct, scanCache);
        }
        else
        {
            if (canonicalExists)
            {
                await EnsureChapterPathMatchesCanonicalAsync(
                    context,
                    library!,
                    chapter,
                    canonicalRelative,
                    ct
                );
                return await CheckUpscaledArchiveValidity(context, chapter, ct, scanCache);
            }

            if (upscaledRoot != null)
            {
                AlternateUpscaleOutcome alternateOutcome = await TryRelocateAlternateUpscaledAsync(
                    context,
                    chapter,
                    canonicalRelative,
                    canonicalPath!,
                    mangaTitles,
                    ct
                );
                if (alternateOutcome == AlternateUpscaleOutcome.Relocated)
                {
                    return IntegrityCheckResult.Corrected;
                }

                if (alternateOutcome == AlternateUpscaleOutcome.Unverified)
                {
                    return IntegrityCheckResult.Ok;
                }

                if (alternateOutcome == AlternateUpscaleOutcome.Ambiguous)
                {
                    // More than one plausible archive: keep the entity intact and let a human decide.
                    return IntegrityCheckResult.Invalid;
                }
            }

            logger.LogWarning(
                "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Marking as not upscaled.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga?.PrimaryTitle
            );
            chapter.IsUpscaled = false;
            await context.SaveChangesAsync(ct);
            return IntegrityCheckResult.Missing;
        }
    }

    private enum AlternateUpscaleOutcome
    {
        None,
        Relocated,
        Ambiguous,
        Unverified,
    }

    private async Task EnsureChapterPathMatchesCanonicalAsync(
        ApplicationDbContext context,
        Library library,
        Chapter chapter,
        string canonicalRelative,
        CancellationToken cancellationToken
    )
    {
        if (
            string.Equals(chapter.RelativePath, canonicalRelative, StringComparison.Ordinal)
            || string.IsNullOrEmpty(library.NotUpscaledLibraryPath)
        )
        {
            return;
        }

        string oldRelative = chapter.RelativePath;
        string canonicalOriginal = Path.Combine(library.NotUpscaledLibraryPath, canonicalRelative);
        string oldOriginal = Path.Combine(library.NotUpscaledLibraryPath, oldRelative);
        bool oldExists = File.Exists(oldOriginal);
        bool canonicalExists = File.Exists(canonicalOriginal);
        if (oldExists)
        {
            if (!canonicalExists)
            {
                // Original still lives only at the old path.
                return;
            }

            if (
                !LibraryIntegrityFileOperations.FilesAreByteIdentical(
                    oldOriginal,
                    canonicalOriginal
                )
            )
            {
                // Both originals exist and differ: keep the row on the verified old source.
                return;
            }
        }
        else if (!canonicalExists)
        {
            // Neither path has an original; do not rebind to an unoccupied canonical path.
            return;
        }

        chapter.RelativePath = canonicalRelative;
        await RelocateUpscaledAfterOriginalPathChangeAsync(
            library,
            oldRelative,
            canonicalRelative,
            cancellationToken
        );
        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task<AlternateUpscaleOutcome> TryRelocateAlternateUpscaledAsync(
        ApplicationDbContext context,
        Chapter chapter,
        string canonicalRelative,
        string canonicalPath,
        IReadOnlyList<string> mangaTitles,
        CancellationToken cancellationToken
    )
    {
        string? upscaledRoot = chapter.Manga.Library.UpscaledLibraryPath;
        if (string.IsNullOrEmpty(upscaledRoot))
        {
            return AlternateUpscaleOutcome.None;
        }

        var candidatePaths = new List<string>();
        void AddCandidate(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
            {
                return;
            }

            string fullPath = Path.Combine(upscaledRoot, relativePath);
            if (
                LibraryIntegrityFileOperations.PathsEqual(fullPath, canonicalPath)
                || !File.Exists(fullPath)
                || candidatePaths.Any(existing =>
                    LibraryIntegrityFileOperations.PathsEqual(existing, fullPath)
                )
            )
            {
                return;
            }

            candidatePaths.Add(fullPath);
        }

        string relativeFileName = Path.GetFileName(chapter.RelativePath);
        foreach (string title in mangaTitles)
        {
            AddCandidate(ChapterArchivePath.Relative(title, chapter.FileName));
            if (
                !string.IsNullOrEmpty(relativeFileName)
                && !string.Equals(relativeFileName, chapter.FileName, StringComparison.Ordinal)
            )
            {
                AddCandidate(ChapterArchivePath.Relative(title, relativeFileName));
            }
        }

        // The row path itself may already point at the upscaled archive, just under a stale
        // directory; include it as a candidate to repair a drifted path.
        AddCandidate(chapter.RelativePath);

        // Legacy/old-title directories may not be in PrimaryTitle/OtherTitles (for example after
        // a rename with addOldToAlternative:false). This recursive fallback is only for recovery
        // of a chapter that was already marked upscaled; every candidate (title-based, row-path
        // and recursive) is ownership-checked below before it can be adopted.
        if (chapter.IsUpscaled)
        {
            try
            {
                if (Directory.Exists(upscaledRoot))
                {
                    foreach (
                        string file in Directory.EnumerateFiles(
                            upscaledRoot,
                            "*",
                            SearchOption.AllDirectories
                        )
                    )
                    {
                        if (
                            string.Equals(
                                Path.GetFileName(file),
                                chapter.FileName,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            AddCandidate(Path.GetRelativePath(upscaledRoot, file));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not complete recursive search for alternate upscale '{FileName}' under {Root}.",
                    chapter.FileName,
                    upscaledRoot
                );
            }
        }

        if (candidatePaths.Count > 0)
        {
            CandidateOwnershipContext ownership = await LoadCandidateOwnershipContextAsync(
                context,
                chapter.Manga.Library,
                chapter.Manga,
                mangaTitles,
                cancellationToken
            );

            var filteredCandidates = new List<string>();
            foreach (string candidate in candidatePaths)
            {
                string candidateRelative = Path.GetRelativePath(upscaledRoot, candidate);
                CandidateOwnershipResult ownershipResult = await EvaluateCandidateOwnershipAsync(
                    ownership,
                    candidate,
                    candidateRelative,
                    chapter.Id
                );
                if (ownershipResult.IsOwned)
                {
                    filteredCandidates.Add(candidate);
                    continue;
                }

                if (ownershipResult.Rejection == CandidateOwnershipRejection.OtherChapterOriginal)
                {
                    logger.LogWarning(
                        "Ignoring alternate upscale candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) because it is an existing chapter's original archive path.",
                        candidate,
                        chapter.FileName,
                        chapter.Id
                    );
                }
                else if (
                    ownershipResult.Rejection == CandidateOwnershipRejection.ConflictingOwnership
                )
                {
                    logger.LogWarning(
                        "Ignoring alternate upscale candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) because its ownership conflicts with another series (directory: '{Directory}', metadata series: '{MetadataSeries}').",
                        candidate,
                        chapter.FileName,
                        chapter.Id,
                        ownershipResult.CandidateDirectory,
                        ownershipResult.MetadataSeries
                    );
                }
                else
                {
                    logger.LogDebug(
                        "Ignoring alternate upscale candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because its directory and metadata are not owned by this manga.",
                        candidate,
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                }
            }

            candidatePaths = filteredCandidates;
        }

        if (candidatePaths.Count == 0)
        {
            return AlternateUpscaleOutcome.None;
        }

        if (candidatePaths.Count > 1)
        {
            logger.LogWarning(
                "Found multiple possible upscaled archives for chapter {chapterFileName} ({chapterId}) of {seriesTitle}: {Candidates}. Leaving them untouched.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle,
                string.Join(", ", candidatePaths)
            );
            return AlternateUpscaleOutcome.Ambiguous;
        }

        string sourcePath = candidatePaths[0];
        string sourceRelative = Path.GetRelativePath(upscaledRoot, sourcePath);

        UpscalerProfileJsonDto? profileDto = null;
        try
        {
            var (_, detectedProfile) = await chapterProcessingService.DetectUpscaledFileAsync(
                sourcePath,
                sourceRelative,
                cancellationToken
            );
            profileDto = detectedProfile;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not detect upscaler profile for alternate upscale {SourcePath}.",
                sourcePath
            );
        }

        string notRoot = chapter.Manga.Library.NotUpscaledLibraryPath;
        string canonicalOriginal = Path.Combine(notRoot, canonicalRelative);
        string oldOriginal = Path.Combine(notRoot, chapter.RelativePath);
        bool rowAlreadyCanonical = string.Equals(
            chapter.RelativePath,
            canonicalRelative,
            StringComparison.Ordinal
        );
        bool oldOriginalExists = !rowAlreadyCanonical && File.Exists(oldOriginal);
        bool canonicalOriginalExists = File.Exists(canonicalOriginal);
        bool canAdoptAtCanonical = rowAlreadyCanonical
            ? canonicalOriginalExists
            : canonicalOriginalExists
                && (
                    !oldOriginalExists
                    || LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        oldOriginal,
                        canonicalOriginal
                    )
                );
        if (!canAdoptAtCanonical)
        {
            logger.LogWarning(
                "Cannot adopt alternate upscale '{SourcePath}' at canonical path '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}): canonical original '{CanonicalOriginal}' is missing or differs from the row's original '{OldOriginal}'. Leaving the row and source untouched.",
                sourcePath,
                canonicalPath,
                chapter.FileName,
                chapter.Id,
                canonicalOriginal,
                oldOriginal
            );
            return AlternateUpscaleOutcome.Unverified;
        }

        string originalForComparison = Path.Combine(
            chapter.Manga.Library.NotUpscaledLibraryPath,
            chapter.RelativePath
        );

        if (File.Exists(canonicalPath))
        {
            bool targetVerified = await PagesEqualSafeAsync(originalForComparison, canonicalPath);
            if (!targetVerified)
            {
                logger.LogWarning(
                    "Canonical upscaled archive '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive '{OriginalPath}'. Preserving both files, leaving source '{SourcePath}' untouched, and not adopting the canonical target.",
                    canonicalPath,
                    chapter.FileName,
                    chapter.Id,
                    originalForComparison,
                    sourcePath
                );
                return AlternateUpscaleOutcome.Unverified;
            }

            logger.LogWarning(
                "Canonical upscaled archive '{CanonicalPath}' was already present while relocating '{SourcePath}'. Adopting the verified canonical target and keeping the source untouched.",
                canonicalPath,
                sourcePath
            );
        }
        else
        {
            bool sourceVerified = await PagesEqualSafeAsync(originalForComparison, sourcePath);
            if (!sourceVerified)
            {
                logger.LogWarning(
                    "Alternate upscaled archive '{SourcePath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive '{OriginalPath}'. Leaving it untouched at its current path and leaving IsUpscaled unchanged.",
                    sourcePath,
                    chapter.FileName,
                    chapter.Id,
                    originalForComparison
                );
                return AlternateUpscaleOutcome.Unverified;
            }

            if (
                !MoveUpscaledFileIntoLibrary(
                    chapter.Manga.Library,
                    sourcePath,
                    canonicalRelative,
                    canonicalPath,
                    cancellationToken
                )
            )
            {
                logger.LogWarning(
                    "Failed to relocate alternate upscaled archive from '{SourcePath}' to '{CanonicalPath}'.",
                    sourcePath,
                    canonicalPath
                );
                return AlternateUpscaleOutcome.None;
            }

            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                sourcePath,
                upscaledRoot,
                logger
            );
            logger.LogInformation(
                "Relocated upscaled archive for chapter {chapterFileName} ({chapterId}) from '{SourcePath}' to canonical path '{CanonicalPath}'.",
                chapter.FileName,
                chapter.Id,
                sourceRelative,
                canonicalRelative
            );
        }

        if (!string.Equals(chapter.RelativePath, canonicalRelative, StringComparison.Ordinal))
        {
            chapter.RelativePath = canonicalRelative;
        }

        if (profileDto != null)
        {
            await AssignUpscalerProfileFromDtoAsync(
                context,
                chapter,
                profileDto,
                cancellationToken
            );
        }

        await EnsureArchiveMetadataAsync(
            canonicalPath,
            chapter.Manga.PrimaryTitle,
            cancellationToken
        );
        chapter.IsUpscaled = true;
        await context.SaveChangesAsync(cancellationToken);
        return AlternateUpscaleOutcome.Relocated;
    }

    private static async Task AssignUpscalerProfileFromDtoAsync(
        ApplicationDbContext context,
        Chapter chapter,
        UpscalerProfileJsonDto dto,
        CancellationToken cancellationToken
    )
    {
        var profile = await context.UpscalerProfiles.FirstOrDefaultAsync(
            p =>
                p.Name == dto.Name
                && p.UpscalerMethod == dto.UpscalerMethod
                && (int)p.ScalingFactor == dto.ScalingFactor,
            cancellationToken
        );
        if (profile != null)
        {
            chapter.UpscalerProfileId = profile.Id;
        }
    }

    private async Task<IntegrityCheckResult> CheckUpscaledArchiveValidity(
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        return await CheckUpscaledArchiveValidity(dbContext, chapter, cancellationToken, scanCache);
    }

    private async Task<IntegrityCheckResult> CheckUpscaledArchiveValidity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null,
        LibraryScanCache? scanCache = null
    )
    {
        try
        {
            if (chapter.UpscaledFullPath == null)
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing a path. Marking as not upscaled.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                chapter.IsUpscaled = false;
                await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
                return IntegrityCheckResult.Missing;
            }

            if (!File.Exists(chapter.UpscaledFullPath))
            {
                if (chapter.IsUpscaled)
                {
                    logger.LogWarning(
                        "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Marking as not upscaled.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    chapter.IsUpscaled = false;
                    await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
                    return IntegrityCheckResult.Missing;
                }

                // Two missing archives must never compare as a valid upscale.
                return IntegrityCheckResult.Ok;
            }

            // Guard before any comparison, metadata read/write, repair scheduling, adoption or
            // deletion: a symlinked/aliased upscaled path (or one that resolves to an original
            // archive) must never be classified or mutated as an upscale.
            if (
                await ShouldRefuseUpscaledArchiveAsOriginalAliasAsync(
                    context,
                    chapter,
                    chapter.UpscaledFullPath,
                    cancellationToken ?? CancellationToken.None,
                    scanCache
                )
            )
            {
                logger.LogWarning(
                    "Refusing to verify upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as an original archive or is an original archive path. Preserving the files and leaving IsUpscaled unchanged.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle,
                    chapter.UpscaledFullPath
                );
                return IntegrityCheckResult.Invalid;
            }

            // Fix image extensions in upscaled file if needed and enabled in configuration
            bool upscaledExtensionsFixed = false;
            if (_fixImageExtensions)
            {
                try
                {
                    if (cbzConverter.FixImageExtensionsInCbz(chapter.UpscaledFullPath))
                    {
                        logger.LogInformation(
                            "Fixed image file extensions in upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );
                        upscaledExtensionsFixed = true;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to fix image extensions in upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}. Continuing with other checks.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                }
            }

            if (await PagesEqualSafeAsync(chapter.NotUpscaledFullPath, chapter.UpscaledFullPath))
            {
                ExtractedMetadata? metadata = await TryReadMetadataAsync(chapter.UpscaledFullPath);
                bool metadataCorrected = false;
                if (
                    metadata is not null
                    && !CheckMetadata(
                        metadata,
                        chapter.Manga.PrimaryTitle,
                        out var correctedMetadata
                    )
                )
                {
                    logger.LogWarning(
                        "Metadata of upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} is incorrect. Correcting.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                    await metadataHandling.WriteComicInfoAsync(
                        chapter.UpscaledFullPath,
                        correctedMetadata
                    );
                    metadataCorrected = true;
                }

                if (chapter.IsUpscaled)
                {
                    return (upscaledExtensionsFixed || metadataCorrected)
                        ? IntegrityCheckResult.Corrected
                        : IntegrityCheckResult.Ok;
                }

                logger.LogInformation(
                    "A seemingly valid upscale was found for {chapterFileName}({chapterId}) of {seriesTitle}. Marking chapter as upscaled.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                chapter.IsUpscaled = true;
                await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
                return IntegrityCheckResult.Corrected;
            }
            else
            {
                // Analyze the differences to see if repair is possible
                PageDifferenceResult differences =
                    await metadataHandling.AnalyzePageDifferencesAsync(
                        chapter.NotUpscaledFullPath,
                        chapter.UpscaledFullPath
                    );

                // An unreadable archive is not repairable, but it must not fall through to deletion:
                // a periodic scan deleting a valid upscale because a source was momentarily locked or
                // half-written would destroy the user's work. Corrupt is terminal; ReadFailed skips.
                if (differences.Corrupt || differences.ReadFailed)
                {
                    logger.LogWarning(
                        "Could not analyze the archives of upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} ({reason}); skipping without deleting the upscale.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        differences.Corrupt ? "corrupt" : "unreadable"
                    );
                    return differences.Corrupt
                        ? IntegrityCheckResult.Invalid
                        : IntegrityCheckResult.MaybeInProgress;
                }

                if (differences.CanRepair)
                {
                    logger.LogInformation(
                        "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} has integrity issues but can be repaired. Missing pages: {missingCount}, Extra pages: {extraCount}. Scheduling repair task.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        differences.MissingPages.Count,
                        differences.ExtraPages.Count
                    );

                    // Check if a repair task is already queued for this chapter to avoid duplicates
                    bool hasExistingRepairTask = await HasExistingRepairTaskAsync(
                        context,
                        chapter.Id,
                        cancellationToken ?? CancellationToken.None
                    );

                    if (!hasExistingRepairTask)
                    {
                        // Schedule repair task instead of deleting
                        if (chapter.Manga?.EffectiveUpscalerProfile != null)
                        {
                            var repairTask = new RepairUpscaleTask(
                                chapter,
                                chapter.Manga.EffectiveUpscalerProfile
                            );
                            await taskQueue.EnqueueAsync(repairTask);

                            logger.LogInformation(
                                "Scheduled repair task for chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                                chapter.FileName,
                                chapter.Id,
                                chapter.Manga.PrimaryTitle
                            );

                            return IntegrityCheckResult.Corrected;
                        }
                        else
                        {
                            logger.LogWarning(
                                "Cannot schedule repair for chapter {chapterFileName} ({chapterId}) of {seriesTitle} - no upscaler profile available",
                                chapter.FileName,
                                chapter.Id,
                                chapter.Manga?.PrimaryTitle
                            );
                        }
                    }
                    else
                    {
                        logger.LogDebug(
                            "Repair task already exists for chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );
                        return IntegrityCheckResult.MaybeInProgress;
                    }
                }
                else
                {
                    logger.LogWarning(
                        "Upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} has integrity issues that cannot be repaired. Will fall back to deletion.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle
                    );
                }

                throw new InvalidDataException(localizer["Error_UpscaledChapterPageCountMismatch"]);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "An invalid upscale was found for {chapterFileName} ({chapterId}) of {seriesTitle}. Attempting repair before deletion.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );
            try
            {
                if (
                    await ShouldRefuseUpscaledArchiveAsOriginalAliasAsync(
                        context,
                        chapter,
                        chapter.UpscaledFullPath,
                        cancellationToken ?? CancellationToken.None,
                        scanCache
                    )
                )
                {
                    logger.LogWarning(
                        "Refusing to verify upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as an original archive or is an original archive path. Preserving the files and leaving IsUpscaled unchanged.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga.PrimaryTitle,
                        chapter.UpscaledFullPath
                    );
                    return IntegrityCheckResult.Invalid;
                }

                // Try to analyze differences one more time in case the exception was from something else
                PageDifferenceResult differences =
                    await metadataHandling.AnalyzePageDifferencesAsync(
                        chapter.NotUpscaledFullPath,
                        chapter.UpscaledFullPath
                    );

                // As above: never delete on an unreadable archive. Corrupt is terminal; ReadFailed
                // skips this scan.
                if (differences.Corrupt || differences.ReadFailed)
                {
                    logger.LogWarning(
                        "Could not analyze the archives of chapter {chapterFileName} ({chapterId}) of {seriesTitle} ({reason}); skipping without deleting the upscale.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle,
                        differences.Corrupt ? "corrupt" : "unreadable"
                    );
                    return differences.Corrupt
                        ? IntegrityCheckResult.Invalid
                        : IntegrityCheckResult.MaybeInProgress;
                }

                if (differences.AreEqual)
                {
                    logger.LogInformation(
                        "Re-analysis of upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} found matching page sets. Treating the upscale as valid instead of deleting it.",
                        chapter.FileName,
                        chapter.Id,
                        chapter.Manga?.PrimaryTitle
                    );
                    if (!chapter.IsUpscaled)
                    {
                        chapter.IsUpscaled = true;
                        await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
                        return IntegrityCheckResult.Corrected;
                    }

                    return IntegrityCheckResult.Ok;
                }

                if (differences.CanRepair && chapter.Manga?.EffectiveUpscalerProfile != null)
                {
                    // Check if a repair task is already queued for this chapter
                    bool hasExistingRepairTask = await HasExistingRepairTaskAsync(
                        context,
                        chapter.Id,
                        cancellationToken ?? CancellationToken.None
                    );

                    if (!hasExistingRepairTask)
                    {
                        var repairTask = new RepairUpscaleTask(
                            chapter,
                            chapter.Manga.EffectiveUpscalerProfile
                        );
                        await taskQueue.EnqueueAsync(repairTask);

                        logger.LogInformation(
                            "Scheduled repair task for damaged chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );

                        return IntegrityCheckResult.Corrected;
                    }
                    else
                    {
                        logger.LogDebug(
                            "Repair task already exists for damaged chapter {chapterFileName} ({chapterId}) of {seriesTitle}",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga.PrimaryTitle
                        );
                        return IntegrityCheckResult.MaybeInProgress;
                    }
                }

                // Fall back to deletion if repair is not possible
                logger.LogWarning(
                    "Cannot repair chapter {chapterFileName} ({chapterId}) of {seriesTitle}. Falling back to deletion.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga?.PrimaryTitle
                );

                string? invalidUpscaledFullPath = chapter.UpscaledFullPath;
                if (
                    !string.IsNullOrEmpty(chapter.Manga?.Library?.UpscaledLibraryPath)
                    && invalidUpscaledFullPath is not null
                    && File.Exists(invalidUpscaledFullPath)
                )
                {
                    if (
                        await IsUpscaledArchiveAliasOfOriginal(
                            context,
                            chapter.Manga.Library,
                            chapter,
                            invalidUpscaledFullPath,
                            cancellationToken ?? CancellationToken.None,
                            scanCache
                        )
                    )
                    {
                        logger.LogWarning(
                            "Refusing to delete invalid upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle} because '{UpscaledPath}' resolves to the same physical file as the original archive. Preserving it.",
                            chapter.FileName,
                            chapter.Id,
                            chapter.Manga?.PrimaryTitle,
                            invalidUpscaledFullPath
                        );
                    }
                    else
                    {
                        File.Delete(invalidUpscaledFullPath);
                    }
                }

                if (chapter.IsUpscaled)
                {
                    chapter.IsUpscaled = false;
                    await context.SaveChangesAsync(cancellationToken ?? CancellationToken.None);
                }

                return IntegrityCheckResult.Invalid;
            }
            catch (Exception ex2)
            {
                logger.LogError(
                    ex2,
                    "Failed to repair or delete invalid upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );
                return IntegrityCheckResult.Invalid;
            }
        }
    }

    // Process a single chapter by ID with its own DbContext for safe parallelization
    private async Task<bool> ProcessChapterByIdAsync(
        int chapterId,
        CancellationToken cancellationToken,
        LibraryScanCache? scanCache = null
    )
    {
        await using ApplicationDbContext context = await dbContextFactory.CreateDbContextAsync(
            cancellationToken
        );

        // Load the chapter with minimal required relationships for logging and repair decisions
        var chapter = await context
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
                    .ThenInclude(l => l.UpscalerProfile)
            .Include(c => c.Manga)
                .ThenInclude(m => m.UpscalerProfilePreference)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, cancellationToken);

        if (chapter == null)
        {
            // Nothing to do; treat as no changes
            return false;
        }

        try
        {
            IntegrityCheckResult origIntegrity = await CheckOriginalIntegrity(
                context,
                chapter,
                cancellationToken,
                scanCache
            );
            var upscaledIntegrity = IntegrityCheckResult.Ok;
            if (
                origIntegrity != IntegrityCheckResult.Missing
                && origIntegrity != IntegrityCheckResult.Invalid
                && origIntegrity != IntegrityCheckResult.MaybeInProgress
            )
            {
                upscaledIntegrity = await CheckUpscaledIntegrity(
                    context,
                    chapter,
                    cancellationToken,
                    scanCache
                );
            }

            return origIntegrity != IntegrityCheckResult.Ok
                || upscaledIntegrity != IntegrityCheckResult.Ok;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An error occurred while checking integrity of chapter {chapterId}.",
                chapterId
            );
            return true; // conservative: treat as needing attention
        }
    }

    private static async Task<bool> HasExistingUpscaleTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<UpscaleTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    private static async Task<bool> HasExistingRepairTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<RepairUpscaleTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    private static async Task<bool> HasExistingDetectionTaskAsync(
        ApplicationDbContext context,
        int chapterId,
        CancellationToken cancellationToken
    )
    {
        return await PersistedTaskQueries
            .ForTaskTypeAndChapter<DetectSplitCandidatesTask>(
                context,
                chapterId,
                [PersistedTaskStatus.Pending, PersistedTaskStatus.Processing]
            )
            .AnyAsync(cancellationToken);
    }

    private bool MoveUpscaledFileIntoLibrary(
        Library library,
        string sourcePath,
        string targetRelativePath,
        string targetPath,
        CancellationToken cancellationToken
    )
    {
        if (LibraryIntegrityFileOperations.PathsEqual(sourcePath, targetPath))
        {
            return File.Exists(targetPath);
        }

        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return false;
        }

        try
        {
            chapterProcessingService.MoveUpscaledFileToLibrary(
                sourcePath,
                library,
                targetRelativePath,
                cancellationToken
            );
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to move upscaled file from {SourcePath} to {TargetPath} via ChapterProcessingService.",
                sourcePath,
                targetPath
            );
            return false;
        }
    }

    /// <summary>
    /// Checks for orphaned files in the library directories that don't have corresponding chapter entities.
    /// Creates missing chapter entities for valid chapter files found, properly handling original/upscaled file pairs.
    /// </summary>
    /// <param name="library">The library to check for orphaned files</param>
    /// <param name="progress">Progress reporter</param>
    /// <param name="baseProgressCount">Base count for progress reporting</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if any orphaned files were found and entities were created</returns>
    private async Task<bool> CheckForOrphanedFiles(
        Library library,
        IProgress<IntegrityProgress> progress,
        int baseProgressCount,
        CancellationToken cancellationToken,
        Manga? targetManga = null
    )
    {
        progress.Report(
            new IntegrityProgress(
                baseProgressCount,
                baseProgressCount,
                "library",
                $"Checking for orphaned files in {library.Name}"
            )
        );

        string? refusalReason = await GetLibraryRootRefusalReasonAsync(library, cancellationToken);
        if (refusalReason is not null)
        {
            logger.LogError(
                "Refusing to scan for orphaned files in library {LibraryName} because its configured roots were refused: {Reason}",
                library.Name,
                refusalReason
            );
            return false;
        }

        bool anyChanges = false;

        await using ApplicationDbContext orphanContext =
            await dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Collect all found chapters from both upscaled and non-upscaled paths
        var allFoundChapters = new List<(FoundChapter Chapter, bool IsFromUpscaledPath)>();

        // Check NotUpscaled library path
        if (Directory.Exists(library.NotUpscaledLibraryPath))
        {
            foreach (
                FoundChapter foundChapter in await FindFoundChaptersSafeAsync(
                    library.NotUpscaledLibraryPath,
                    library,
                    cancellationToken
                )
            )
            {
                allFoundChapters.Add((foundChapter, false));
            }
        }

        // Check Upscaled library path if it exists
        if (
            !string.IsNullOrEmpty(library.UpscaledLibraryPath)
            && Directory.Exists(library.UpscaledLibraryPath)
        )
        {
            foreach (
                FoundChapter foundChapter in await FindFoundChaptersSafeAsync(
                    library.UpscaledLibraryPath,
                    library,
                    cancellationToken
                )
            )
            {
                allFoundChapters.Add((foundChapter, true));
            }
        }

        // Group files by their canonical path (treating original and upscaled as variants of the same chapter)
        var chapterGroups = await GroupChaptersByCanonicalPath(
            allFoundChapters,
            library,
            cancellationToken
        );

        List<Manga> libraryMangas = await orphanContext
            .MangaSeries.Include(m => m.OtherTitles)
            .Include(m => m.Library)
            .Where(m => m.LibraryId == library.Id)
            .ToListAsync(cancellationToken);

        Manga? scopedManga = null;
        if (targetManga != null)
        {
            scopedManga = libraryMangas.FirstOrDefault(m => m.Id == targetManga.Id);
            if (scopedManga == null)
            {
                return false;
            }
        }

        // Process each chapter group
        foreach (var group in chapterGroups)
        {
            try
            {
                anyChanges =
                    await ProcessOrphanedChapterGroupAsync(
                        orphanContext,
                        library,
                        group,
                        libraryMangas,
                        cancellationToken,
                        scopedManga
                    ) || anyChanges;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to process orphaned chapter group with canonical path '{CanonicalPath}'",
                    group.CanonicalRelativePath
                );
            }
        }

        return anyChanges;
    }

    private async Task<List<FoundChapter>> FindFoundChaptersSafeAsync(
        string rootPath,
        Library library,
        CancellationToken cancellationToken
    )
    {
        var found = new List<FoundChapter>();
        try
        {
            IAsyncEnumerable<FoundChapter>? foundChapters =
                chapterRecognitionService.FindAllChaptersAt(rootPath, null, cancellationToken);
            if (foundChapters is null)
            {
                return found;
            }

            await foreach (FoundChapter foundChapter in foundChapters)
            {
                found.Add(foundChapter);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error checking for orphaned files in path {LibraryPath} for library {LibraryName}",
                rootPath,
                library.Name
            );
        }

        return found;
    }

    private async Task<bool> ProcessOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        List<Manga> libraryMangas,
        CancellationToken cancellationToken,
        Manga? targetManga = null
    )
    {
        List<Manga> matches = ResolveOrphanAssociation(group, libraryMangas);
        if (matches.Count > 1)
        {
            logger.LogWarning(
                "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') matches multiple manga series ({Matches}). Leaving everything untouched.",
                group.CanonicalRelativePath,
                group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName,
                string.Join(", ", matches.Select(m => $"{m.PrimaryTitle} (#{m.Id})"))
            );
            return false;
        }

        string? groupFileName = group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName;
        Manga? associatedManga;
        if (targetManga != null)
        {
            if (matches.Count == 0 || matches[0].Id != targetManga.Id)
            {
                if (matches.Count == 0)
                {
                    logger.LogWarning(
                        "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') could not be unambiguously associated with manga '{SeriesTitle}'. Leaving it untouched.",
                        group.CanonicalRelativePath,
                        groupFileName,
                        targetManga.PrimaryTitle
                    );
                }
                else
                {
                    logger.LogWarning(
                        "Orphaned chapter group '{CanonicalPath}' (file '{FileName}') belongs to manga '{MatchedSeries}' rather than '{SeriesTitle}'. Leaving it untouched.",
                        group.CanonicalRelativePath,
                        groupFileName,
                        matches[0].PrimaryTitle,
                        targetManga.PrimaryTitle
                    );
                }

                return false;
            }

            associatedManga = matches[0];
        }
        else
        {
            associatedManga = matches.Count == 1 ? matches[0] : null;
        }

        OrphanChapterLookup lookup = await FindExistingChapterForGroupAsync(
            context,
            library,
            group,
            associatedManga,
            groupFileName,
            cancellationToken
        );
        if (lookup.Ambiguous)
        {
            logger.LogWarning(
                "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') was ambiguous. Leaving everything untouched.",
                group.CanonicalRelativePath,
                groupFileName
            );
            return false;
        }

        if (lookup.Chapter != null)
        {
            Manga resolvedManga = lookup.Manga ?? lookup.Chapter.Manga;
            if (targetManga != null && resolvedManga.Id != targetManga.Id)
            {
                logger.LogWarning(
                    "Chapter lookup for orphaned chapter group '{CanonicalPath}' (file '{FileName}') resolved to another manga ('{ResolvedSeries}') instead of '{SeriesTitle}'. Leaving everything untouched.",
                    group.CanonicalRelativePath,
                    groupFileName,
                    resolvedManga.PrimaryTitle,
                    targetManga.PrimaryTitle
                );
                return false;
            }

            return await ReconcileExistingChapterForOrphanAsync(
                context,
                library,
                group,
                lookup.Chapter,
                resolvedManga,
                lookup.UniqueFileNameMatch,
                associatedManga != null,
                cancellationToken
            );
        }

        if (group.UpscaledChapter != null && group.OriginalChapter == null)
        {
            logger.LogWarning(
                "Found upscaled orphan file '{FileName}' without matching original file. Skipping until original is found.",
                group.UpscaledChapter.FileName
            );
            return false;
        }

        if (group.OriginalChapter == null)
        {
            logger.LogWarning(
                "Chapter group with canonical path {CanonicalPath} has no chapters",
                group.CanonicalRelativePath
            );
            return false;
        }

        if (associatedManga == null)
        {
            logger.LogWarning(
                "Found orphaned original file '{FileName}' at '{RelativePath}' with series '{SeriesTitle}' that cannot be associated unambiguously with an existing manga in library '{LibraryName}'. Leaving it untouched and not creating a new series.",
                group.OriginalChapter.FileName,
                group.OriginalChapter.RelativePath,
                group.OriginalChapter.Metadata.Series,
                library.Name
            );
            return false;
        }

        return await CreateChapterEntityForOrphanedChapterGroupAsync(
            context,
            library,
            group,
            associatedManga,
            cancellationToken
        );
    }

    private static IEnumerable<string> EnumerateMangaTitles(Manga manga)
    {
        if (!string.IsNullOrEmpty(manga.PrimaryTitle))
        {
            yield return manga.PrimaryTitle;
        }

        if (manga.OtherTitles != null)
        {
            foreach (var alternative in manga.OtherTitles)
            {
                if (!string.IsNullOrEmpty(alternative.Title))
                {
                    yield return alternative.Title;
                }
            }
        }
    }

    private static List<Manga> ResolveOrphanAssociation(
        ChapterGroup group,
        List<Manga> libraryMangas
    )
    {
        var metadataSeries = new List<string>();
        void AddSeries(string? series)
        {
            if (
                !string.IsNullOrEmpty(series)
                && !metadataSeries.Contains(series, StringComparer.Ordinal)
            )
            {
                metadataSeries.Add(series);
            }
        }

        AddSeries(group.OriginalChapter?.Metadata.Series);
        AddSeries(group.UpscaledChapter?.Metadata.Series);

        string? firstDirectorySegment = LibraryIntegrityFileOperations.GetFirstDirectorySegment(
            group.CanonicalRelativePath
        );

        var matched = new Dictionary<int, Manga>();
        foreach (Manga manga in libraryMangas)
        {
            bool isMatch = false;
            foreach (string title in EnumerateMangaTitles(manga))
            {
                if (
                    metadataSeries.Any(series =>
                        string.Equals(series, title, StringComparison.Ordinal)
                    )
                )
                {
                    isMatch = true;
                    break;
                }

                if (firstDirectorySegment != null)
                {
                    string escapedTitle = PathEscaper.EscapeDirectoryName(title);
                    if (
                        string.Equals(firstDirectorySegment, escapedTitle, StringComparison.Ordinal)
                        || string.Equals(firstDirectorySegment, title, StringComparison.Ordinal)
                    )
                    {
                        isMatch = true;
                        break;
                    }
                }
            }

            if (isMatch)
            {
                matched[manga.Id] = manga;
            }
        }

        return matched.Values.ToList();
    }

    private async Task<OrphanChapterLookup> FindExistingChapterForGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Manga? associatedManga,
        string? groupFileName,
        CancellationToken cancellationToken
    )
    {
        var exactMatches = await context
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Where(c =>
                c.Manga.LibraryId == library.Id && c.RelativePath == group.CanonicalRelativePath
            )
            .ToListAsync(cancellationToken);

        if (exactMatches.Count > 1)
        {
            return new OrphanChapterLookup { Ambiguous = true };
        }

        Chapter? exactChapter = exactMatches.Count == 1 ? exactMatches[0] : null;
        if (
            exactChapter != null
            && associatedManga != null
            && exactChapter.MangaId != associatedManga.Id
        )
        {
            return new OrphanChapterLookup { Ambiguous = true };
        }

        Manga? lookupManga = associatedManga ?? exactChapter?.Manga;
        List<Chapter> scopedChapters = [];
        if (associatedManga != null)
        {
            scopedChapters = await context
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .Where(c => c.MangaId == associatedManga.Id)
                .ToListAsync(cancellationToken);
        }
        else if (exactChapter != null)
        {
            scopedChapters = await context
                .Chapters.Include(c => c.Manga)
                    .ThenInclude(m => m.Library)
                .Where(c => c.MangaId == exactChapter.MangaId)
                .ToListAsync(cancellationToken);
        }

        int fileNameMatchCount = 0;
        Chapter? fileNameMatch = null;
        if (!string.IsNullOrEmpty(groupFileName))
        {
            foreach (Chapter candidate in scopedChapters)
            {
                if (string.Equals(candidate.FileName, groupFileName, StringComparison.Ordinal))
                {
                    fileNameMatchCount++;
                    fileNameMatch = candidate;
                }
            }
        }

        if (exactChapter != null)
        {
            return new OrphanChapterLookup
            {
                Chapter = exactChapter,
                Manga = lookupManga ?? exactChapter.Manga,
                UniqueFileNameMatch = fileNameMatchCount == 1,
            };
        }

        if (associatedManga != null)
        {
            if (fileNameMatchCount > 1)
            {
                return new OrphanChapterLookup { Ambiguous = true };
            }

            if (fileNameMatchCount == 1 && fileNameMatch != null)
            {
                return new OrphanChapterLookup
                {
                    Chapter = fileNameMatch,
                    Manga = associatedManga,
                    UniqueFileNameMatch = true,
                };
            }
        }

        return new OrphanChapterLookup { Manga = lookupManga };
    }

    /// <summary>
    /// Returns true when <paramref name="candidatePath"/> is, or physically aliases, the original
    /// archive path of an existing chapter in the library (the chapter row's own path or its
    /// canonical title paths). Such a file must never be verified, moved, adopted or deleted as an
    /// orphan upscale.
    /// </summary>
    private async Task<bool> IsExistingChapterOriginalPathAsync(
        ApplicationDbContext context,
        Library library,
        Manga? manga,
        Chapter? chapter,
        string? candidatePath,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrEmpty(candidatePath)
            || string.IsNullOrEmpty(library.NotUpscaledLibraryPath)
        )
        {
            return false;
        }

        try
        {
            if (chapter != null)
            {
                if (!string.IsNullOrEmpty(chapter.RelativePath))
                {
                    string rowPath = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    if (IsPathOrPhysicalAlias(rowPath, candidatePath))
                    {
                        return true;
                    }
                }

                if (IsPathOrPhysicalAlias(chapter.NotUpscaledFullPath, candidatePath))
                {
                    return true;
                }
            }

            List<string> mangaTitles =
                manga != null ? await GetMangaTitlesAsync(context, manga, cancellationToken) : [];
            if (chapter != null && !string.IsNullOrEmpty(chapter.FileName))
            {
                foreach (string title in mangaTitles)
                {
                    if (string.IsNullOrEmpty(title))
                    {
                        continue;
                    }

                    string canonicalOriginal = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        ChapterArchivePath.Relative(title, chapter.FileName)
                    );
                    if (IsPathOrPhysicalAlias(canonicalOriginal, candidatePath))
                    {
                        return true;
                    }
                }
            }

            CandidateOwnershipContext ownership = await LoadCandidateOwnershipContextAsync(
                context,
                library,
                manga,
                mangaTitles,
                cancellationToken
            );
            return ownership.ChapterOriginalPaths.Any(entry =>
                IsPathOrPhysicalAlias(entry.Path, candidatePath)
            );
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Could not verify whether '{CandidatePath}' is an existing chapter original path.",
                candidatePath
            );
            // Conservative: an unverifiable candidate must not be treated as a safe orphan upscale.
            return true;
        }
    }

    private async Task<string?> NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
        ApplicationDbContext context,
        Library library,
        Manga manga,
        Chapter chapter,
        string? orphanUpscaledSource,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(orphanUpscaledSource))
        {
            return orphanUpscaledSource;
        }

        if (
            await IsExistingChapterOriginalPathAsync(
                context,
                library,
                manga,
                chapter,
                orphanUpscaledSource,
                cancellationToken
            )
        )
        {
            logger.LogWarning(
                "Archive at existing chapter original path '{SourcePath}' was detected as upscaled; treating conservatively as the chapter's original; preserving it.",
                orphanUpscaledSource
            );
            return null;
        }

        return orphanUpscaledSource;
    }

    private async Task<bool> ReconcileExistingChapterForOrphanAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Chapter chapter,
        Manga manga,
        bool uniqueFileNameMatch,
        bool associationConfident,
        CancellationToken cancellationToken
    )
    {
        string notRoot = library.NotUpscaledLibraryPath;
        string? upscaledRoot = library.UpscaledLibraryPath;
        List<string> mangaTitles = await GetMangaTitlesAsync(context, manga, cancellationToken);
        string? groupFileName = group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName;
        string? orphanUpscaledSource = GetOrphanUpscaledSourcePath(library, group);
        orphanUpscaledSource = await NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
            context,
            library,
            manga,
            chapter,
            orphanUpscaledSource,
            cancellationToken
        );

        var (originalOutcome, originalChanged) = await ReconcileChapterOriginalFileAsync(
            context,
            library,
            manga,
            chapter,
            mangaTitles,
            group.OriginalChapter?.RelativePath,
            orphanUpscaledSource,
            groupFileName,
            uniqueFileNameMatch,
            associationConfident,
            cancellationToken
        );
        if (
            originalOutcome == OriginalFileOutcome.Ambiguous
            || originalOutcome == OriginalFileOutcome.Unverified
        )
        {
            if (originalOutcome == OriginalFileOutcome.Ambiguous)
            {
                logger.LogWarning(
                    "Original file candidates for chapter '{FileName}' ({ChapterId}) in series '{SeriesTitle}' are ambiguous. Leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle
                );
            }
            else
            {
                logger.LogWarning(
                    "Original file candidates for chapter '{FileName}' ({ChapterId}) in series '{SeriesTitle}' could not be verified as owned by this series. Leaving the chapter and all files untouched.",
                    chapter.FileName,
                    chapter.Id,
                    manga.PrimaryTitle
                );
            }

            return true;
        }

        // The chapter's row path may have changed during original reconciliation (for example from
        // an old title directory to the canonical path); re-check so the original is never treated
        // as an orphan upscale.
        orphanUpscaledSource = await NeutralizeOrphanUpscaledSourceIfChapterOriginalAsync(
            context,
            library,
            manga,
            chapter,
            orphanUpscaledSource,
            cancellationToken
        );

        bool changed = originalChanged;

        string canonicalRelative = LibraryIntegrityFileOperations.ComputeCanonicalRelativePath(
            manga,
            chapter
        );
        if (!string.Equals(chapter.RelativePath, canonicalRelative, StringComparison.Ordinal))
        {
            string oldRowOriginalPath = Path.Combine(notRoot, chapter.RelativePath);
            string canonicalOriginalPath = Path.Combine(notRoot, canonicalRelative);
            bool IsExcludedUpscaledSource(string path) =>
                orphanUpscaledSource != null
                && LibraryIntegrityFileOperations.PathsEqual(path, orphanUpscaledSource)
                && !LibraryIntegrityFileOperations.PathsEqual(path, oldRowOriginalPath)
                && !(
                    File.Exists(canonicalOriginalPath)
                    && LibraryIntegrityFileOperations.PathsEqual(path, canonicalOriginalPath)
                );
            bool oldRowHasOriginal =
                File.Exists(oldRowOriginalPath) && !IsExcludedUpscaledSource(oldRowOriginalPath);
            bool canonicalOriginalExists =
                File.Exists(canonicalOriginalPath)
                && !IsExcludedUpscaledSource(canonicalOriginalPath);
            if (
                originalOutcome == OriginalFileOutcome.Ok
                && canonicalOriginalExists
                && !oldRowHasOriginal
            )
            {
                string oldRelative = chapter.RelativePath;
                chapter.RelativePath = canonicalRelative;
                await RelocateUpscaledAfterOriginalPathChangeAsync(
                    library,
                    oldRelative,
                    canonicalRelative,
                    cancellationToken
                );
                changed = true;
            }
            else
            {
                canonicalRelative = chapter.RelativePath;
            }
        }

        if (!string.IsNullOrEmpty(upscaledRoot))
        {
            string canonicalUpscaledPath = Path.Combine(upscaledRoot, canonicalRelative);
            bool targetExists = File.Exists(canonicalUpscaledPath);
            bool orphanSourceExists =
                orphanUpscaledSource != null && File.Exists(orphanUpscaledSource);
            bool orphanSourceDiffers =
                orphanSourceExists
                && !LibraryIntegrityFileOperations.PathsEqual(
                    orphanUpscaledSource!,
                    canonicalUpscaledPath
                );

            if (targetExists)
            {
                if (
                    orphanSourceExists
                    && !orphanSourceDiffers
                    && !string.Equals(
                        orphanUpscaledSource,
                        canonicalUpscaledPath,
                        StringComparison.Ordinal
                    )
                )
                {
                    logger.LogWarning(
                        "Orphaned upscaled file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) resolves to the same physical file as canonical upscale '{CanonicalPath}'. Treating them as a single file and preserving it.",
                        orphanUpscaledSource,
                        chapter.FileName,
                        chapter.Id,
                        canonicalUpscaledPath
                    );
                }

                bool identical = false;
                bool targetValid = false;
                if (orphanSourceDiffers)
                {
                    identical = LibraryIntegrityFileOperations.FilesAreByteIdentical(
                        orphanUpscaledSource!,
                        canonicalUpscaledPath
                    );
                    if (!identical || !chapter.IsUpscaled)
                    {
                        string originalForComparison = Path.Combine(
                            library.NotUpscaledLibraryPath,
                            chapter.RelativePath
                        );
                        targetValid = await PagesEqualSafeAsync(
                            originalForComparison,
                            canonicalUpscaledPath
                        );
                    }
                }
                else if (!chapter.IsUpscaled)
                {
                    // The only upscaled file is the canonical target itself; verify it against
                    // the original before marking the chapter upscaled.
                    string originalForComparison = Path.Combine(
                        library.NotUpscaledLibraryPath,
                        chapter.RelativePath
                    );
                    targetValid = await PagesEqualSafeAsync(
                        originalForComparison,
                        canonicalUpscaledPath
                    );
                }

                if (chapter.IsUpscaled)
                {
                    if (orphanSourceDiffers)
                    {
                        // Deleting a duplicate archive requires byte-for-byte identity with the
                        // preserved canonical target; page-name equality alone authorizes a move,
                        // never a delete.
                        if (associationConfident && identical)
                        {
                            if (
                                ArchiveFileSafety.TryDeleteDuplicateFile(
                                    orphanUpscaledSource!,
                                    canonicalUpscaledPath,
                                    logger
                                )
                            )
                            {
                                CleanupEmptyDirectoriesForSource(
                                    library,
                                    orphanUpscaledSource!,
                                    logger
                                );
                                logger.LogInformation(
                                    "Deleted stale duplicate upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) because the canonical upscale exists at '{CanonicalPath}' and the files are byte-identical.",
                                    orphanUpscaledSource,
                                    chapter.FileName,
                                    chapter.Id,
                                    canonicalUpscaledPath
                                );
                                changed = true;
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Could not delete stale duplicate upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) while canonical upscale '{CanonicalPath}' exists. Preserving both files.",
                                    orphanUpscaledSource,
                                    chapter.FileName,
                                    chapter.Id,
                                    canonicalUpscaledPath
                                );
                            }
                        }
                        else if (!identical)
                        {
                            logger.LogWarning(
                                "Preserving both upscaled archives for chapter '{FileName}' ({ChapterId}): orphan source '{SourcePath}' differs byte-wise from canonical target '{CanonicalPath}' (page comparison: {TargetValid}). Deleting a duplicate requires byte-identical content.",
                                chapter.FileName,
                                chapter.Id,
                                orphanUpscaledSource,
                                canonicalUpscaledPath,
                                targetValid
                            );
                        }
                        else
                        {
                            logger.LogWarning(
                                "Preserving orphaned upscaled source '{SourcePath}' because its series association is not unambiguous.",
                                orphanUpscaledSource
                            );
                        }
                    }

                    if (group.UpscalerProfileDto != null && chapter.UpscalerProfileId == null)
                    {
                        await ApplyProfileFromDtoWithChapterServiceAsync(
                            chapter,
                            group.UpscalerProfileDto,
                            cancellationToken
                        );
                        if (chapter.UpscalerProfileId != null)
                        {
                            changed = true;
                        }
                    }
                }
                else
                {
                    if (!targetValid)
                    {
                        logger.LogWarning(
                            "Canonical upscaled archive '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive (orphan source: '{SourcePath}'). Preserving files untouched and not adopting the canonical target.",
                            canonicalUpscaledPath,
                            chapter.FileName,
                            chapter.Id,
                            orphanUpscaledSource
                        );
                    }
                    else
                    {
                        if (orphanSourceDiffers)
                        {
                            // Adopting a page-verified canonical target is safe, but deleting the
                            // source is only allowed when it is byte-identical to the target.
                            if (associationConfident && identical)
                            {
                                if (
                                    ArchiveFileSafety.TryDeleteDuplicateFile(
                                        orphanUpscaledSource!,
                                        canonicalUpscaledPath,
                                        logger
                                    )
                                )
                                {
                                    CleanupEmptyDirectoriesForSource(
                                        library,
                                        orphanUpscaledSource!,
                                        logger
                                    );
                                    logger.LogInformation(
                                        "Deleted stale duplicate upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because the files are byte-identical.",
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        chapter.FileName,
                                        chapter.Id
                                    );
                                    changed = true;
                                }
                                else
                                {
                                    logger.LogWarning(
                                        "Could not delete stale duplicate upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}). Preserving both files.",
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        chapter.FileName,
                                        chapter.Id
                                    );
                                }
                            }
                            else if (!identical)
                            {
                                logger.LogWarning(
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because the files are not byte-identical. Deleting a duplicate requires byte-identical content.",
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath,
                                    chapter.FileName,
                                    chapter.Id
                                );
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Preserving upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' because its series association is not unambiguous.",
                                    orphanUpscaledSource,
                                    canonicalUpscaledPath
                                );
                            }
                        }

                        if (
                            !string.Equals(
                                chapter.RelativePath,
                                canonicalRelative,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            string oldRelative = chapter.RelativePath;
                            chapter.RelativePath = canonicalRelative;
                            await RelocateUpscaledAfterOriginalPathChangeAsync(
                                library,
                                oldRelative,
                                canonicalRelative,
                                cancellationToken
                            );
                        }

                        chapter.IsUpscaled = true;
                        await ApplyProfileFromDtoWithChapterServiceAsync(
                            chapter,
                            group.UpscalerProfileDto,
                            cancellationToken
                        );
                        if (
                            await EnsureArchiveMetadataAsync(
                                canonicalUpscaledPath,
                                manga.PrimaryTitle,
                                cancellationToken
                            )
                        )
                        {
                            changed = true;
                        }

                        logger.LogInformation(
                            "Adopted canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                            canonicalUpscaledPath,
                            chapter.FileName,
                            chapter.Id,
                            manga.PrimaryTitle
                        );
                        changed = true;
                    }
                }
            }
            else if (orphanSourceExists)
            {
                string originalForComparison = Path.Combine(
                    library.NotUpscaledLibraryPath,
                    chapter.RelativePath
                );
                bool sourceVerified = await PagesEqualSafeAsync(
                    originalForComparison,
                    orphanUpscaledSource!
                );
                if (!sourceVerified)
                {
                    logger.LogWarning(
                        "Orphaned upscale '{SourcePath}' for chapter '{FileName}' ({ChapterId}) could not be verified against the original archive '{OriginalPath}'. Leaving it untouched at its current path and leaving IsUpscaled unchanged.",
                        orphanUpscaledSource,
                        chapter.FileName,
                        chapter.Id,
                        originalForComparison
                    );
                }
                else
                {
                    bool moved = false;
                    if (
                        !LibraryIntegrityFileOperations.PathsEqual(
                            orphanUpscaledSource!,
                            canonicalUpscaledPath
                        )
                    )
                    {
                        moved = MoveUpscaledFileIntoLibrary(
                            library,
                            orphanUpscaledSource!,
                            canonicalRelative,
                            canonicalUpscaledPath,
                            cancellationToken
                        );
                        if (moved)
                        {
                            CleanupEmptyDirectoriesForSource(
                                library,
                                orphanUpscaledSource!,
                                logger
                            );
                            logger.LogInformation(
                                "Moved orphaned upscale '{SourcePath}' to canonical path '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}).",
                                orphanUpscaledSource,
                                canonicalUpscaledPath,
                                chapter.FileName,
                                chapter.Id
                            );
                            changed = true;
                        }
                        else
                        {
                            logger.LogWarning(
                                "Failed to move orphaned upscale '{SourcePath}' to canonical path '{CanonicalPath}'. Leaving it untouched.",
                                orphanUpscaledSource,
                                canonicalUpscaledPath
                            );
                        }
                    }

                    if (moved || File.Exists(canonicalUpscaledPath))
                    {
                        if (
                            !string.Equals(
                                chapter.RelativePath,
                                canonicalRelative,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            string oldRelative = chapter.RelativePath;
                            chapter.RelativePath = canonicalRelative;
                            await RelocateUpscaledAfterOriginalPathChangeAsync(
                                library,
                                oldRelative,
                                canonicalRelative,
                                cancellationToken
                            );
                        }

                        chapter.IsUpscaled = true;
                        await ApplyProfileFromDtoWithChapterServiceAsync(
                            chapter,
                            group.UpscalerProfileDto,
                            cancellationToken
                        );
                        if (
                            await EnsureArchiveMetadataAsync(
                                canonicalUpscaledPath,
                                manga.PrimaryTitle,
                                cancellationToken
                            )
                        )
                        {
                            changed = true;
                        }

                        logger.LogInformation(
                            "Adopted moved upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}'.",
                            canonicalUpscaledPath,
                            chapter.FileName,
                            chapter.Id,
                            manga.PrimaryTitle
                        );
                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        return changed;
    }

    private static string? GetOrphanUpscaledSourcePath(Library library, ChapterGroup group)
    {
        if (group.UpscaledChapter == null)
        {
            return null;
        }

        if (group.SourcePath != null)
        {
            // A file detected as upscaled inside the not-upscaled root (upscaler.json or a
            // "_upscaled" path segment) lives at its actual physical location. Returning a guessed
            // upscaled-root path would hide that it is an original-root file from callers that
            // must protect existing chapter originals.
            bool sourceUnderNotUpscaledRoot = false;
            if (!string.IsNullOrEmpty(library.NotUpscaledLibraryPath))
            {
                try
                {
                    sourceUnderNotUpscaledRoot = LibraryIntegrityFileOperations.IsUnderDirectory(
                        group.SourcePath,
                        library.NotUpscaledLibraryPath
                    );
                }
                catch
                {
                    sourceUnderNotUpscaledRoot = false;
                }
            }

            if (group.RequiresFileMovement || sourceUnderNotUpscaledRoot)
            {
                return group.SourcePath;
            }
        }

        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            return group.SourcePath;
        }

        return Path.Combine(library.UpscaledLibraryPath, group.UpscaledChapter.RelativePath);
    }

    private void CleanupEmptyDirectoriesForSource(
        Library library,
        string sourcePath,
        ILogger logger
    )
    {
        string? root = null;
        if (
            !string.IsNullOrEmpty(library.UpscaledLibraryPath)
            && LibraryIntegrityFileOperations.IsUnderDirectory(
                sourcePath,
                library.UpscaledLibraryPath
            )
        )
        {
            root = library.UpscaledLibraryPath;
        }
        else if (
            LibraryIntegrityFileOperations.IsUnderDirectory(
                sourcePath,
                library.NotUpscaledLibraryPath
            )
        )
        {
            root = library.NotUpscaledLibraryPath;
        }

        if (root != null)
        {
            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(sourcePath, root, logger);
        }
    }

    private async Task ApplyProfileFromDtoWithChapterServiceAsync(
        Chapter chapter,
        UpscalerProfileJsonDto? dto,
        CancellationToken cancellationToken
    )
    {
        if (dto == null)
        {
            return;
        }

        try
        {
            var upscalerProfile = await chapterProcessingService.FindOrCreateUpscalerProfileAsync(
                dto,
                cancellationToken
            );
            if (upscalerProfile != null)
            {
                chapter.UpscalerProfileId = upscalerProfile.Id;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not resolve upscaler profile '{ProfileName}' for chapter {chapterFileName} ({chapterId}).",
                dto.Name,
                chapter.FileName,
                chapter.Id
            );
        }
    }

    /// <summary>
    /// Groups found chapters by their canonical path, combining original and upscaled variants.
    /// Also detects upscaled files by upscaler.json and handles file movement.
    /// </summary>
    private async Task<List<ChapterGroup>> GroupChaptersByCanonicalPath(
        List<(FoundChapter Chapter, bool IsFromUpscaledPath)> allFoundChapters,
        Library library,
        CancellationToken cancellationToken
    )
    {
        var groups = new Dictionary<string, ChapterGroup>();

        foreach (var (chapter, isFromUpscaledPath) in allFoundChapters)
        {
            // Determine canonical path (remove _upscaled folder from path if present)
            string canonicalPath = ChapterProcessingService.GetCanonicalPath(chapter.RelativePath);

            if (!groups.TryGetValue(canonicalPath, out var group))
            {
                group = new ChapterGroup { CanonicalRelativePath = canonicalPath };
                groups[canonicalPath] = group;
            }

            if (isFromUpscaledPath)
            {
                group.UpscaledChapter = chapter;
                // Try to extract upscaler profile from the upscaled file
                string fullPath = Path.Combine(library.UpscaledLibraryPath!, chapter.RelativePath);
                var (_, upscalerProfile) = await chapterProcessingService.DetectUpscaledFileAsync(
                    fullPath,
                    chapter.RelativePath,
                    cancellationToken
                );
                group.UpscalerProfileDto = upscalerProfile;
            }
            else
            {
                // Use shared service to detect if this file is upscaled
                string fullPath = Path.Combine(
                    library.NotUpscaledLibraryPath,
                    chapter.RelativePath
                );
                var (isUpscaled, upscalerProfile) =
                    await chapterProcessingService.DetectUpscaledFileAsync(
                        fullPath,
                        chapter.RelativePath,
                        cancellationToken
                    );

                if (isUpscaled)
                {
                    // This is an upscaled file - it should be moved to upscaled folder if upscaler.json was found
                    group.UpscaledChapter = chapter;
                    group.UpscalerProfileDto = upscalerProfile;
                    group.RequiresFileMovement = upscalerProfile != null; // Only move files with upscaler.json
                    group.SourcePath = fullPath;
                }
                else
                {
                    group.OriginalChapter = chapter;
                }
            }
        }

        return groups.Values.ToList();
    }

    /// <summary>
    /// Gets the canonical path by removing _upscaled folder components.
    /// </summary>
    private static string GetCanonicalPath(string relativePath)
    {
        return ChapterProcessingService.GetCanonicalPath(relativePath);
    }

    /// <summary>
    /// Creates a chapter entity for an orphaned chapter group, handling both original and upscaled variants.
    /// Moves files to correct locations, fixes metadata, and handles duplicate detection.
    /// </summary>
    private async Task<bool> CreateChapterEntityForOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        Manga manga,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (group.OriginalChapter == null)
            {
                logger.LogWarning(
                    "Skipping upscaled-only orphan group '{CanonicalPath}': no original file to associate.",
                    group.CanonicalRelativePath
                );
                return false;
            }

            string notRoot = library.NotUpscaledLibraryPath;
            string? upscaledRoot = library.UpscaledLibraryPath;
            FoundChapter originalChapter = group.OriginalChapter;
            string canonicalRelative = ChapterArchivePath.Relative(
                manga.PrimaryTitle,
                originalChapter.FileName
            );
            string sourceOriginalPath = Path.Combine(notRoot, originalChapter.RelativePath);
            string targetOriginalPath = Path.Combine(notRoot, canonicalRelative);

            if (
                await IsExistingChapterOriginalPathAsync(
                    context,
                    library,
                    manga,
                    null,
                    sourceOriginalPath,
                    cancellationToken
                )
            )
            {
                logger.LogWarning(
                    "Orphaned original '{SourcePath}' is an existing chapter's original path. Leaving it untouched and skipping chapter creation.",
                    originalChapter.RelativePath
                );
                return false;
            }

            if (!LibraryIntegrityFileOperations.PathsEqual(sourceOriginalPath, targetOriginalPath))
            {
                if (File.Exists(targetOriginalPath))
                {
                    if (
                        File.Exists(sourceOriginalPath)
                        && !LibraryIntegrityFileOperations.FilesAreByteIdentical(
                            sourceOriginalPath,
                            targetOriginalPath
                        )
                    )
                    {
                        logger.LogWarning(
                            "Cannot create chapter entity for orphaned original '{SourcePath}': canonical path '{TargetPath}' already exists with different content. Preserving both files and skipping.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                        return false;
                    }

                    if (File.Exists(sourceOriginalPath))
                    {
                        logger.LogInformation(
                            "Orphaned original '{SourcePath}' is byte-identical to existing canonical archive '{TargetPath}'. Creating chapter pointing at the canonical archive and leaving the source untouched.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                    }
                }
                else
                {
                    if (!File.Exists(sourceOriginalPath))
                    {
                        logger.LogWarning(
                            "Orphaned original file '{FileName}' at '{SourcePath}' does not exist. Skipping chapter creation.",
                            originalChapter.FileName,
                            sourceOriginalPath
                        );
                        return false;
                    }

                    if (
                        !LibraryIntegrityFileOperations.MoveFile(
                            sourceOriginalPath,
                            targetOriginalPath,
                            logger,
                            overwrite: false
                        )
                    )
                    {
                        logger.LogWarning(
                            "Failed to move orphaned original '{SourcePath}' to canonical path '{TargetPath}'. Skipping chapter creation.",
                            originalChapter.RelativePath,
                            canonicalRelative
                        );
                        return false;
                    }

                    LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                        sourceOriginalPath,
                        notRoot,
                        logger
                    );
                    logger.LogInformation(
                        "Moved orphaned original file '{FileName}' to correct location '{TargetPath}'.",
                        originalChapter.FileName,
                        canonicalRelative
                    );
                }
            }
            else if (!File.Exists(targetOriginalPath))
            {
                logger.LogWarning(
                    "Orphaned original file '{FileName}' at '{SourcePath}' does not exist. Skipping chapter creation.",
                    originalChapter.FileName,
                    targetOriginalPath
                );
                return false;
            }

            bool hasUpscaled = false;
            string? finalUpscaledPath = null;
            if (group.UpscaledChapter != null)
            {
                if (string.IsNullOrEmpty(upscaledRoot))
                {
                    hasUpscaled = false;
                    logger.LogWarning(
                        "Skipping upscaled archive for orphaned chapter '{FileName}' during creation because the library has no upscaled library path configured.",
                        originalChapter.FileName
                    );
                }
                else
                {
                    string? sourceUpscaled = GetOrphanUpscaledSourcePath(library, group);
                    if (
                        sourceUpscaled != null
                        && (
                            LibraryIntegrityFileOperations.PathsEqual(
                                sourceUpscaled,
                                targetOriginalPath
                            )
                            || LibraryIntegrityFileOperations.PathsEqual(
                                sourceUpscaled,
                                sourceOriginalPath
                            )
                            || await IsExistingChapterOriginalPathAsync(
                                context,
                                library,
                                manga,
                                null,
                                sourceUpscaled,
                                cancellationToken
                            )
                        )
                    )
                    {
                        logger.LogWarning(
                            "Archive '{SourcePath}' detected as upscaled for orphaned chapter '{FileName}' is an existing chapter original path; treating conservatively as the original and preserving it.",
                            sourceUpscaled,
                            originalChapter.FileName
                        );
                        sourceUpscaled = null;
                    }

                    string targetUpscaled = Path.Combine(upscaledRoot, canonicalRelative);
                    finalUpscaledPath = targetUpscaled;
                    bool targetExists = File.Exists(targetUpscaled);
                    bool sourceExists = sourceUpscaled != null && File.Exists(sourceUpscaled);

                    if (
                        sourceUpscaled != null
                        && LibraryIntegrityFileOperations.PathsEqual(sourceUpscaled, targetUpscaled)
                    )
                    {
                        if (!targetExists)
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Expected upscaled archive '{TargetPath}' for orphaned chapter is missing.",
                                canonicalRelative
                            );
                        }
                        else
                        {
                            bool verified = await PagesEqualSafeAsync(
                                targetOriginalPath,
                                targetUpscaled
                            );
                            hasUpscaled = verified;
                            if (!verified)
                            {
                                logger.LogWarning(
                                    "Canonical upscaled archive '{TargetPath}' for orphaned chapter could not be verified against the original archive. Preserving it untouched and creating the chapter as not upscaled.",
                                    canonicalRelative
                                );
                            }
                        }
                    }
                    else if (targetExists)
                    {
                        bool sameContent =
                            sourceExists
                            && LibraryIntegrityFileOperations.FilesAreByteIdentical(
                                sourceUpscaled!,
                                targetUpscaled
                            );
                        bool targetValid = await PagesEqualSafeAsync(
                            targetOriginalPath,
                            targetUpscaled
                        );

                        if (targetValid)
                        {
                            hasUpscaled = true;
                            if (sourceExists)
                            {
                                logger.LogInformation(
                                    sameContent
                                        ? "Upscaled source '{SourcePath}' is byte-identical to existing canonical archive '{TargetPath}' and the target is verified. Leaving the source untouched."
                                        : "Upscaled source '{SourcePath}' is preserved while adopting verified canonical archive '{TargetPath}'.",
                                    sourceUpscaled,
                                    canonicalRelative
                                );
                            }
                        }
                        else
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Existing canonical upscaled archive '{TargetPath}' could not be verified against the original (source '{SourcePath}'). Preserving all files and creating the chapter as not upscaled.",
                                canonicalRelative,
                                sourceUpscaled
                            );
                        }
                    }
                    else if (sourceExists)
                    {
                        bool sourceVerified = await PagesEqualSafeAsync(
                            targetOriginalPath,
                            sourceUpscaled!
                        );
                        if (!sourceVerified)
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Orphaned upscaled file '{SourcePath}' for chapter '{FileName}' could not be verified against the original archive. Leaving it untouched at its current path and creating the chapter as not upscaled.",
                                sourceUpscaled,
                                originalChapter.FileName
                            );
                        }
                        else if (
                            MoveUpscaledFileIntoLibrary(
                                library,
                                sourceUpscaled!,
                                canonicalRelative,
                                targetUpscaled,
                                cancellationToken
                            )
                        )
                        {
                            CleanupEmptyDirectoriesForSource(library, sourceUpscaled!, logger);
                            logger.LogInformation(
                                "Moved orphaned upscaled file '{FileName}' to canonical location '{TargetPath}'.",
                                group.UpscaledChapter.FileName,
                                canonicalRelative
                            );
                            hasUpscaled = true;
                        }
                        else
                        {
                            hasUpscaled = false;
                            logger.LogWarning(
                                "Failed to move orphaned upscaled file '{SourcePath}' to canonical path '{TargetPath}'. Preserving the source untouched and creating the chapter as not upscaled.",
                                sourceUpscaled,
                                canonicalRelative
                            );
                        }
                    }
                    else
                    {
                        hasUpscaled = false;
                        logger.LogWarning(
                            "Both source upscaled archive '{SourcePath}' and canonical target '{TargetPath}' are missing for orphaned chapter '{FileName}'. Creating the chapter as not upscaled.",
                            sourceUpscaled,
                            canonicalRelative,
                            originalChapter.FileName
                        );
                    }
                }
            }

            await EnsureArchiveMetadataAsync(
                targetOriginalPath,
                manga.PrimaryTitle,
                cancellationToken
            );
            if (hasUpscaled && finalUpscaledPath != null)
            {
                await EnsureArchiveMetadataAsync(
                    finalUpscaledPath,
                    manga.PrimaryTitle,
                    cancellationToken
                );
            }

            var chapter = new Chapter
            {
                MangaId = manga.Id,
                Manga = manga,
                FileName = originalChapter.FileName,
                RelativePath = canonicalRelative,
                IsUpscaled = hasUpscaled,
            };

            await ApplyProfileFromDtoWithChapterServiceAsync(
                chapter,
                group.UpscalerProfileDto,
                cancellationToken
            );

            context.Chapters.Add(chapter);
            await context.SaveChangesAsync(cancellationToken);

            string variants =
                group.OriginalChapter != null && group.UpscaledChapter != null
                    ? "original and upscaled"
                : group.OriginalChapter != null ? "original only"
                : "upscaled only";

            logger.LogInformation(
                "Created chapter entity for orphaned files ({Variants}) '{FileName}' in series '{SeriesTitle}' (Library: '{LibraryName}')",
                variants,
                chapter.FileName,
                manga.PrimaryTitle,
                library.Name
            );

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to create chapter entity for orphaned chapter group with canonical path '{CanonicalPath}'",
                group.CanonicalRelativePath
            );
            return false;
        }
    }

    private sealed class OrphanChapterLookup
    {
        public Chapter? Chapter { get; set; }
        public Manga? Manga { get; set; }
        public bool Ambiguous { get; set; }
        public bool UniqueFileNameMatch { get; set; }
    }

    /// <summary>
    /// Represents a group of chapter files (original and/or upscaled variants) that belong to the same logical chapter.
    /// </summary>
    private class ChapterGroup
    {
        public required string CanonicalRelativePath { get; set; }
        public FoundChapter? OriginalChapter { get; set; }
        public FoundChapter? UpscaledChapter { get; set; }
        public UpscalerProfileJsonDto? UpscalerProfileDto { get; set; }
        public bool RequiresFileMovement { get; set; }
        public string? SourcePath { get; set; }
    }

    private enum IntegrityCheckResult
    {
        Ok,
        Missing,
        Invalid,
        Corrected,
        MaybeInProgress,
    }
}
