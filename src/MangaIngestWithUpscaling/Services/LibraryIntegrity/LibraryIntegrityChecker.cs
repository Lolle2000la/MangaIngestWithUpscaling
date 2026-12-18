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
        // Parallelize per-chapter within the library using fresh DbContexts per task
        // Compute totals via DB to avoid relying on loaded graphs
        int totalChaptersInLibrary = await dbContext
            .Chapters.Where(c => c.Manga!.Library!.Id == library.Id)
            .CountAsync(cancellationToken ?? CancellationToken.None);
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
            .ToListAsync(cancellationToken ?? CancellationToken.None);
        int anyChange = 0;
        CancellationToken ct = cancellationToken ?? CancellationToken.None;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism,
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
        {
            bool changed = await ProcessChapterByIdAsync(chapterId, token);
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
        int totalChapters = await dbContext
            .Chapters.Where(c => c.MangaId == manga.Id)
            .CountAsync(cancellationToken ?? CancellationToken.None);
        int current = 0;
        progress.Report(
            new IntegrityProgress(totalChapters, current, "manga", $"Checking {manga.PrimaryTitle}")
        );

        List<int> chapterIds = await dbContext
            .Chapters.AsNoTracking()
            .Where(c => c.MangaId == manga.Id)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken ?? CancellationToken.None);
        int anyChange = 0;
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = _maxDegreeOfParallelism,
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(chapterIds, parallelOptions, async (chapterId, token) =>
        {
            bool changed = await ProcessChapterByIdAsync(chapterId, token);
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
            var origIntegrity = await CheckOriginalIntegrity(chapter, cancellationToken);
            var upscaledIntegrity = IntegrityCheckResult.Ok;
            if (
                origIntegrity != IntegrityCheckResult.Missing
                && origIntegrity != IntegrityCheckResult.Invalid
                && origIntegrity != IntegrityCheckResult.MaybeInProgress
            )
                upscaledIntegrity = await CheckUpscaledIntegrity(chapter, cancellationToken);

            if (
                origIntegrity != IntegrityCheckResult.Ok
                || upscaledIntegrity != IntegrityCheckResult.Ok
            )
            {
                logger.LogWarning(
                    "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} has integrity issues. Original: {origIntegrity}, Upscaled: {upscaledIntegrity}. Check the other log messages for more information on the cause of this.\n\nNote that this doesn't have to be a problem as many problems can and probably were corrected.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle,
                    origIntegrity,
                    upscaledIntegrity
                );
                return true;
            }

            return false;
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

    private async Task<bool> PagesEqualSafeAsync(string? originalPath, string? upscaledPath)
    {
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
        CancellationToken? cancellationToken = null
    )
    {
        return await CheckOriginalIntegrity(dbContext, chapter, cancellationToken);
    }

    private async Task<IntegrityCheckResult> CheckOriginalIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null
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

        if (originalOutcome == OriginalFileOutcome.Missing)
        {
            logger.LogWarning(
                "Chapter {chapterFileName} ({chapterId}) of {seriesTitle} is missing. Removing.",
                chapter.FileName,
                chapter.Id,
                chapter.Manga.PrimaryTitle
            );

            if (chapter.IsUpscaled)
            {
                try
                {
                    if (File.Exists(chapter.UpscaledFullPath))
                        File.Delete(chapter.UpscaledFullPath);
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "Failed to delete upscaled chapter {chapterFileName} ({chapterId}) of {seriesTitle}.",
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

                return IntegrityCheckResult.Missing;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to remove chapter {chapterFileName} ({chapterId}) of {seriesTitle} from database.",
                    chapter.FileName,
                    chapter.Id,
                    chapter.Manga.PrimaryTitle
                );

                return IntegrityCheckResult.Invalid;
            }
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

        bool IsExcludedUpscaledSource(string path) =>
            orphanUpscaledSourcePath is not null
            && LibraryIntegrityFileOperations.PathsEqual(path, orphanUpscaledSourcePath);

        bool oldExists = File.Exists(oldPath) && !IsExcludedUpscaledSource(oldPath);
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
                    if (LibraryIntegrityFileOperations.TryDeleteFile(orphanOriginalPath!, logger))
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
                        if (LibraryIntegrityFileOperations.TryDeleteFile(oldPath, logger))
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

            try
            {
                if (Directory.Exists(notRoot))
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
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Could not complete recursive search for chapter '{FileName}' under {Root}.",
                    chapter.FileName,
                    notRoot
                );
            }

            var titleDirectories = new HashSet<string>(StringComparer.Ordinal);
            foreach (string title in mangaTitles)
            {
                titleDirectories.Add(PathEscaper.EscapeDirectoryName(title));
                titleDirectories.Add(title);
            }

            var verifiedCandidates = new List<string>();
            foreach (string candidate in candidatePaths)
            {
                string candidateRelative = Path.GetRelativePath(notRoot, candidate);
                string candidateDirectory = Path.GetDirectoryName(candidateRelative)
                    ?? string.Empty;
                bool directoryMatches = titleDirectories.Contains(candidateDirectory);

                bool metadataMatches = false;
                if (!directoryMatches)
                {
                    ExtractedMetadata? candidateMetadata = await TryReadMetadataAsync(candidate);
                    if (
                        candidateMetadata is not null
                        && mangaTitles.Any(title =>
                            string.Equals(candidateMetadata.Series, title, StringComparison.Ordinal)
                        )
                    )
                    {
                        metadataMatches = true;
                    }
                }

                if (directoryMatches || metadataMatches)
                {
                    verifiedCandidates.Add(candidate);
                }
                else
                {
                    logger.LogDebug(
                        "Ignoring same-named original candidate '{Candidate}' for chapter '{FileName}' ({ChapterId}) of series '{SeriesTitle}' because its directory and metadata do not match this manga.",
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

            if (verifiedCandidates.Count == 0)
            {
                return (OriginalFileOutcome.Missing, changed);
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
                        if (LibraryIntegrityFileOperations.TryDeleteFile(sourcePath, logger))
                        {
                            LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                                sourcePath,
                                notRoot,
                                logger
                            );
                            changed = true;
                            logger.LogInformation(
                                "Deleted duplicate original file '{SourcePath}' while canonical archive '{TargetPath}' exists.",
                                sourceRelative,
                                targetRelative
                            );
                        }

                        finalRelative = targetRelative;
                        changed = true;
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
                if (LibraryIntegrityFileOperations.TryDeleteFile(oldUpscaledPath, logger))
                {
                    LibraryIntegrityFileOperations.CleanupEmptyDirectoriesUpward(
                        oldUpscaledPath,
                        upscaledRoot,
                        logger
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
        CancellationToken? cancellationToken = null
    )
    {
        return await CheckUpscaledIntegrity(dbContext, chapter, cancellationToken);
    }

    private async Task<IntegrityCheckResult> CheckUpscaledIntegrity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null
    )
    {
        CancellationToken ct = cancellationToken ?? CancellationToken.None;
        Library? library = chapter.Manga?.Library;
        string? upscaledRoot = library?.UpscaledLibraryPath;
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

            return await CheckUpscaledArchiveValidity(context, chapter, ct);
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
                return await CheckUpscaledArchiveValidity(context, chapter, ct);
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
        // of a chapter that was already marked upscaled; it is ownership-scoped so same-named
        // archives from other series are never stolen.
        if (chapter.IsUpscaled)
        {
            try
            {
                List<Manga> otherMangas = await context
                    .MangaSeries.Include(m => m.OtherTitles)
                    .AsNoTracking()
                    .Where(m => m.LibraryId == chapter.Manga.LibraryId && m.Id != chapter.MangaId)
                    .ToListAsync(cancellationToken);
                var otherSeriesTitles = new HashSet<string>(StringComparer.Ordinal);
                var otherTitleDirectories = new HashSet<string>(StringComparer.Ordinal);
                foreach (Manga otherManga in otherMangas)
                {
                    foreach (string title in EnumerateMangaTitles(otherManga))
                    {
                        otherSeriesTitles.Add(title);
                        otherTitleDirectories.Add(PathEscaper.EscapeDirectoryName(title));
                        otherTitleDirectories.Add(title);
                    }
                }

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
                            !string.Equals(
                                Path.GetFileName(file),
                                chapter.FileName,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            continue;
                        }

                        string relativePath = Path.GetRelativePath(upscaledRoot, file);
                        string candidateDirectory = Path.GetDirectoryName(relativePath)
                            ?? string.Empty;
                        string? firstSegment =
                            LibraryIntegrityFileOperations.GetFirstDirectorySegment(relativePath);
                        bool directoryOwnedByOtherManga =
                            otherTitleDirectories.Contains(candidateDirectory)
                            || (
                                firstSegment != null && otherTitleDirectories.Contains(firstSegment)
                            );
                        if (directoryOwnedByOtherManga)
                        {
                            continue;
                        }

                        ExtractedMetadata? candidateMetadata = await TryReadMetadataAsync(file);
                        if (
                            candidateMetadata is not null
                            && !string.IsNullOrEmpty(candidateMetadata.Series)
                            && otherSeriesTitles.Contains(candidateMetadata.Series)
                        )
                        {
                            continue;
                        }

                        AddCandidate(relativePath);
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
        CancellationToken? cancellationToken = null
    )
    {
        return await CheckUpscaledArchiveValidity(dbContext, chapter, cancellationToken);
    }

    private async Task<IntegrityCheckResult> CheckUpscaledArchiveValidity(
        ApplicationDbContext context,
        Chapter chapter,
        CancellationToken? cancellationToken = null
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

                if (chapter.UpscaledFullPath != null && File.Exists(chapter.UpscaledFullPath))
                    File.Delete(chapter.UpscaledFullPath);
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
        CancellationToken cancellationToken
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
                cancellationToken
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
                    cancellationToken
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
        CancellationToken cancellationToken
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

        bool anyChanges = false;

        await using ApplicationDbContext orphanContext =
            await dbContextFactory.CreateDbContextAsync(cancellationToken);

        // Collect all found chapters from both upscaled and non-upscaled paths
        var allFoundChapters = new List<(FoundChapter Chapter, bool IsFromUpscaledPath)>();

        // Check NotUpscaled library path
        if (Directory.Exists(library.NotUpscaledLibraryPath))
        {
            try
            {
                var foundChapters = chapterRecognitionService.FindAllChaptersAt(
                    library.NotUpscaledLibraryPath,
                    null,
                    cancellationToken
                );
                await foreach (var foundChapter in foundChapters)
                {
                    allFoundChapters.Add((foundChapter, false));
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error checking for orphaned files in NotUpscaled path {LibraryPath} for library {LibraryName}",
                    library.NotUpscaledLibraryPath,
                    library.Name
                );
            }
        }

        // Check Upscaled library path if it exists
        if (
            !string.IsNullOrEmpty(library.UpscaledLibraryPath)
            && Directory.Exists(library.UpscaledLibraryPath)
        )
        {
            try
            {
                var foundChapters = chapterRecognitionService.FindAllChaptersAt(
                    library.UpscaledLibraryPath,
                    null,
                    cancellationToken
                );
                await foreach (var foundChapter in foundChapters)
                {
                    allFoundChapters.Add((foundChapter, true));
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error checking for orphaned files in Upscaled path {LibraryPath} for library {LibraryName}",
                    library.UpscaledLibraryPath,
                    library.Name
                );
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
                        cancellationToken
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

    private async Task<bool> ProcessOrphanedChapterGroupAsync(
        ApplicationDbContext context,
        Library library,
        ChapterGroup group,
        List<Manga> libraryMangas,
        CancellationToken cancellationToken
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

        Manga? associatedManga = matches.Count == 1 ? matches[0] : null;
        string? groupFileName = group.OriginalChapter?.FileName ?? group.UpscaledChapter?.FileName;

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
        if (originalOutcome == OriginalFileOutcome.Ambiguous)
        {
            logger.LogWarning(
                "Original file candidates for chapter '{FileName}' ({ChapterId}) in series '{SeriesTitle}' are ambiguous. Leaving the chapter and all files untouched.",
                chapter.FileName,
                chapter.Id,
                manga.PrimaryTitle
            );
            return true;
        }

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
                && LibraryIntegrityFileOperations.PathsEqual(path, orphanUpscaledSource);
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

        if (upscaledRoot != null)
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
                bool identical = false;
                bool targetValid = false;
                bool targetVerified = true;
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

                    targetVerified = identical || targetValid;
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
                    targetVerified = targetValid;
                }

                string verificationReason = identical
                    ? "the files are byte-identical"
                    : "the canonical target was verified by page comparison";

                if (chapter.IsUpscaled)
                {
                    if (orphanSourceDiffers)
                    {
                        if (associationConfident && targetVerified)
                        {
                            if (
                                LibraryIntegrityFileOperations.TryDeleteFile(
                                    orphanUpscaledSource!,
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
                                    "Deleted stale duplicate upscaled orphan file '{SourcePath}' for chapter '{FileName}' ({ChapterId}) because the canonical upscale exists at '{CanonicalPath}' and {Reason}.",
                                    orphanUpscaledSource,
                                    chapter.FileName,
                                    chapter.Id,
                                    canonicalUpscaledPath,
                                    verificationReason
                                );
                                changed = true;
                            }
                        }
                        else if (!targetVerified)
                        {
                            logger.LogWarning(
                                "Preserving both upscaled archives for chapter '{FileName}' ({ChapterId}): orphan source '{SourcePath}' differs from canonical target '{CanonicalPath}', and the canonical target could not be verified as a valid upscale.",
                                chapter.FileName,
                                chapter.Id,
                                orphanUpscaledSource,
                                canonicalUpscaledPath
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
                            if (associationConfident)
                            {
                                if (
                                    LibraryIntegrityFileOperations.TryDeleteFile(
                                        orphanUpscaledSource!,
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
                                        "Deleted stale duplicate upscaled source '{SourcePath}' while adopting canonical upscale '{CanonicalPath}' for chapter '{FileName}' ({ChapterId}) because {Reason}.",
                                        orphanUpscaledSource,
                                        canonicalUpscaledPath,
                                        chapter.FileName,
                                        chapter.Id,
                                        verificationReason
                                    );
                                    changed = true;
                                }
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

        if (group.RequiresFileMovement && group.SourcePath != null)
        {
            return group.SourcePath;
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
                if (upscaledRoot == null)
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
