using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>
/// Shared service for common chapter processing operations used by both IngestProcessor and LibraryIntegrityChecker.
/// </summary>
[RegisterScoped]
public partial class ChapterProcessingService(
    ApplicationDbContext dbContext,
    IUpscalerJsonHandlingService upscalerJsonHandlingService,
    IFileSystem fileSystem,
    IStringLocalizer<ChapterProcessingService> localizer,
    ILogger<ChapterProcessingService> logger,
    IDbContextFactory<ApplicationDbContext>? dbContextFactory = null
) : IChapterProcessingService
{
    /// <summary>
    /// Detects if a chapter file is upscaled based on upscaler.json presence and path patterns.
    /// </summary>
    /// <param name="filePath">Full path to the chapter file</param>
    /// <param name="relativePath">Relative path of the chapter file</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A tuple indicating if the file is upscaled and the upscaler profile DTO if found</returns>
    public async Task<(
        bool IsUpscaled,
        UpscalerProfileJsonDto? UpscalerProfile
    )> DetectUpscaledFileAsync(
        string filePath,
        string relativePath,
        CancellationToken cancellationToken
    )
    {
        // First check for upscaler.json - this overrides path-based detection
        var upscalerProfileDto = await upscalerJsonHandlingService.ReadUpscalerJsonAsync(
            filePath,
            cancellationToken
        );
        if (upscalerProfileDto != null)
        {
            return (true, upscalerProfileDto);
        }

        // Fall back to path-based detection
        bool isUpscaledByPath = IsUpscaledChapterRegex().IsMatch(relativePath);
        return (isUpscaledByPath, null);
    }

    /// <summary>
    /// Finds an existing upscaler profile or creates a new one based on the DTO.
    /// </summary>
    /// <param name="dto">The upscaler profile DTO</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The upscaler profile, or null if creation failed</returns>
    public async Task<UpscalerProfile?> FindOrCreateUpscalerProfileAsync(
        UpscalerProfileJsonDto dto,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Try to find an existing profile with matching characteristics
            var existingProfile = await dbContext.UpscalerProfiles.FirstOrDefaultAsync(
                p =>
                    p.Name == dto.Name
                    && p.UpscalerMethod == dto.UpscalerMethod
                    && (int)p.ScalingFactor == dto.ScalingFactor,
                cancellationToken
            );

            if (existingProfile != null)
            {
                return existingProfile;
            }

            // For now, we'll just log that we found the profile but not create it automatically
            // as this might require more validation and user approval
            logger.LogWarning(
                "Upscaler profile '{ProfileName}' not found in database. Manual creation may be required.",
                dto.Name
            );

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error finding or creating upscaler profile for {ProfileName}",
                dto.Name
            );
            return null;
        }
    }

    /// <summary>
    /// Finds or creates a manga series entity.
    /// </summary>
    /// <param name="library">The library</param>
    /// <param name="seriesTitle">The series title</param>
    /// <param name="originalSeriesTitle">The original series title (for alternative titles)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The manga series entity</returns>
    public async Task<Manga> GetOrCreateMangaSeriesAsync(
        Library library,
        string seriesTitle,
        string? originalSeriesTitle,
        CancellationToken cancellationToken
    )
    {
        // Try to find existing series (also considering alternate names)
        var seriesEntity = await dbContext
            .MangaSeries.Include(s => s.OtherTitles)
            .Include(s => s.Chapters)
            .Include(s => s.UpscalerProfilePreference)
            .FirstOrDefaultAsync(
                s =>
                    s.LibraryId == library.Id
                    && (
                        s.PrimaryTitle == seriesTitle
                        || s.OtherTitles.Any(an => an.Title == seriesTitle)
                    ),
                cancellationToken
            );

        if (seriesEntity == null)
        {
            seriesEntity = new Manga
            {
                PrimaryTitle = seriesTitle,
                OtherTitles = new List<MangaAlternativeTitle>(),
                Library = library,
                LibraryId = library.Id,
                Chapters = new List<Chapter>(),
            };

            // Add original as alternative title if different
            if (
                !string.IsNullOrEmpty(originalSeriesTitle)
                && !string.Equals(originalSeriesTitle, seriesTitle, StringComparison.Ordinal)
            )
            {
                seriesEntity.OtherTitles.Add(
                    new MangaAlternativeTitle { Manga = seriesEntity, Title = originalSeriesTitle }
                );
            }

            dbContext.MangaSeries.Add(seriesEntity);
            await dbContext.SaveChangesAsync(cancellationToken);

            logger.LogInformation(
                "Created new manga series '{SeriesTitle}' in library '{LibraryName}'",
                seriesTitle,
                library.Name
            );
        }

        // Ensure collections are initialized
        seriesEntity.Chapters ??= new List<Chapter>();
        seriesEntity.OtherTitles ??= new List<MangaAlternativeTitle>();

        return seriesEntity;
    }

    /// <summary>
    /// Moves an upscaled file to the correct upscaled library location under the library mutation
    /// gate, validating a fresh complete versioned original-archive snapshot before the first write.
    /// </summary>
    /// <param name="sourcePath">Source file path</param>
    /// <param name="library">The library</param>
    /// <param name="targetRelativePath">Target relative path in upscaled library</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public void MoveUpscaledFileToLibrary(
        string sourcePath,
        Library library,
        string targetRelativePath,
        CancellationToken cancellationToken
    ) =>
        MoveUpscaledFileToLibrary(
            sourcePath,
            library,
            targetRelativePath,
            cancellationToken,
            heldLibraryMutationBatch: null,
            protectedOriginals: null
        );

    /// <summary>
    /// Moves an upscaled file to the correct upscaled library location. When
    /// <paramref name="heldLibraryMutationBatch" /> is supplied the caller already owns the library
    /// mutation gate and publication; the batch is validated to cover the library roots, the
    /// supplied <paramref name="protectedOriginals" /> must be a current complete versioned snapshot
    /// covering them, and the batch is marked before the first write without acquiring or releasing
    /// the gate or publishing. The source and target chapter archive write gate plus a mutation
    /// permit are still acquired for the move (permit-aware, so an outer gate/permit covering both
    /// paths does not deadlock). Without a held batch this acquires a
    /// <see cref="LibraryMutationSession" /> for the library roots, loads and validates a fresh
    /// versioned index under the gate, marks before the first write, and publishes on dispose.
    /// </summary>
    public void MoveUpscaledFileToLibrary(
        string sourcePath,
        Library library,
        string targetRelativePath,
        CancellationToken cancellationToken,
        LibraryMutationBatch? heldLibraryMutationBatch,
        OriginalArchiveIndex? protectedOriginals = null
    )
    {
        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            throw new InvalidOperationException(
                localizer["Error_UpscaledLibraryPathNotConfigured"]
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        string upscaledRoot = library.UpscaledLibraryPath;
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        if (
            !ChapterArchivePath.TryResolveForMutation(
                upscaledRoot,
                targetRelativePath,
                out string targetPath,
                out string targetPathError
            )
        )
        {
            throw new InvalidOperationException(targetPathError);
        }

        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        try
        {
            if (heldLibraryMutationBatch is not null)
            {
                ValidateHeldBatch(sourcePath, roots, protectedOriginals, heldLibraryMutationBatch);

                // Canonical lock order: the caller already holds the library batch, so acquire the
                // chapter gate and permit here. The gate acquisition is permit-aware: a caller that
                // already holds the real gate for both paths (and a covering permit, as the
                // integrity checker does) gets a no-op scope instead of deadlocking, while any other
                // caller is serialized against concurrent chapter writers.
                using IDisposable chapterGate = ChapterArchiveWriteGate.Acquire([
                    sourcePath,
                    targetPath,
                ]);
                using IDisposable permit = ArchiveMutationPermit.CreateScope([
                    sourcePath,
                    targetPath,
                ]);
                ValidateMovePaths(sourcePath, targetPath, protectedOriginals!);
                heldLibraryMutationBatch.MarkMutationStarting();
                CreateDirectoryAndMove(sourcePath, targetPath, targetDirectory);
            }
            else
            {
                RequireContextFactoryForFreshIndexLoad();
                LibraryMutationSession session = LibraryMutationSession.Acquire(
                    roots,
                    snapshot: protectedOriginals,
                    freshOriginalsLoader: () => LoadOriginalIndex(library, cancellationToken),
                    logger,
                    reuseValidatedSnapshot: true
                );
                using (session)
                {
                    // Canonical lock order: library roots (session) -> chapter paths -> permit.
                    using IDisposable chapterGate = ChapterArchiveWriteGate.Acquire([
                        sourcePath,
                        targetPath,
                    ]);
                    using IDisposable permit = ArchiveMutationPermit.CreateScope([
                        sourcePath,
                        targetPath,
                    ]);
                    ValidateMovePaths(sourcePath, targetPath, session.Index);
                    session.MarkMutationStarting();
                    CreateDirectoryAndMove(sourcePath, targetPath, targetDirectory);
                }
            }

            logger.LogInformation(
                "Moved upscaled file from '{SourcePath}' to '{TargetPath}' in library '{LibraryName}'",
                sourcePath,
                targetPath,
                library.Name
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
                "Failed to move upscaled file from '{SourcePath}' to upscaled library path in library '{LibraryName}'",
                sourcePath,
                library.Name
            );
            throw; // Re-throw to indicate the operation failed
        }
    }

    /// <summary>
    ///     Asynchronous counterpart of the held-batch and non-held move overloads: waits for the
    ///     library mutation gate and loads the fresh original archive index without blocking the caller
    ///     or the continuous thread pool, and never uses the scoped <see cref="ApplicationDbContext" />
    ///     for the index load.
    /// </summary>
    public async Task MoveUpscaledFileToLibraryAsync(
        string sourcePath,
        Library library,
        string targetRelativePath,
        CancellationToken cancellationToken = default,
        LibraryMutationBatch? heldLibraryMutationBatch = null,
        OriginalArchiveIndex? protectedOriginals = null
    )
    {
        if (string.IsNullOrEmpty(library.UpscaledLibraryPath))
        {
            throw new InvalidOperationException(
                localizer["Error_UpscaledLibraryPathNotConfigured"]
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        string upscaledRoot = library.UpscaledLibraryPath;
        string?[] roots = LibraryMutationValidation.ConfiguredRoots(library);
        if (
            !ChapterArchivePath.TryResolveForMutation(
                upscaledRoot,
                targetRelativePath,
                out string targetPath,
                out string targetPathError
            )
        )
        {
            throw new InvalidOperationException(targetPathError);
        }

        string targetDirectory = Path.GetDirectoryName(targetPath)!;
        try
        {
            if (heldLibraryMutationBatch is not null)
            {
                ValidateHeldBatch(sourcePath, roots, protectedOriginals, heldLibraryMutationBatch);

                // Canonical lock order: caller-held library batch -> chapter paths -> permit. The
                // chapter gate acquisition is permit-aware and asynchronous, so an outer gate/permit
                // covering both paths becomes a no-op instead of deadlocking.
                using IDisposable chapterGate = await ChapterArchiveWriteGate
                    .AcquireAsync([sourcePath, targetPath], cancellationToken)
                    .ConfigureAwait(false);
                using IDisposable permit = ArchiveMutationPermit.CreateScope([
                    sourcePath,
                    targetPath,
                ]);
                ValidateMovePaths(sourcePath, targetPath, protectedOriginals!);
                heldLibraryMutationBatch.MarkMutationStarting();
                CreateDirectoryAndMove(sourcePath, targetPath, targetDirectory);
            }
            else
            {
                RequireContextFactoryForFreshIndexLoad();
                LibraryMutationSession session = await LibraryMutationSession
                    .AcquireAsync(
                        roots,
                        snapshot: protectedOriginals,
                        freshOriginalsLoader: token => LoadOriginalIndexAsync(library, token),
                        logger,
                        cancellationToken,
                        reuseValidatedSnapshot: true
                    )
                    .ConfigureAwait(false);
                using (session)
                {
                    // Canonical lock order: library roots (session) -> chapter paths -> permit.
                    using IDisposable chapterGate = await ChapterArchiveWriteGate
                        .AcquireAsync([sourcePath, targetPath], cancellationToken)
                        .ConfigureAwait(false);
                    using IDisposable permit = ArchiveMutationPermit.CreateScope([
                        sourcePath,
                        targetPath,
                    ]);
                    ValidateMovePaths(sourcePath, targetPath, session.Index);
                    session.MarkMutationStarting();
                    CreateDirectoryAndMove(sourcePath, targetPath, targetDirectory);
                }
            }

            logger.LogInformation(
                "Moved upscaled file from '{SourcePath}' to '{TargetPath}' in library '{LibraryName}'",
                sourcePath,
                targetPath,
                library.Name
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
                "Failed to move upscaled file from '{SourcePath}' to upscaled library path in library '{LibraryName}'",
                sourcePath,
                library.Name
            );
            throw; // Re-throw to indicate the operation failed
        }
    }

    private void ValidateHeldBatch(
        string sourcePath,
        string?[] roots,
        OriginalArchiveIndex? protectedOriginals,
        LibraryMutationBatch heldLibraryMutationBatch
    )
    {
        if (!heldLibraryMutationBatch.CoversAll(roots))
        {
            throw new InvalidOperationException(
                "the held library mutation batch does not cover the library roots for the upscaled archive move"
            );
        }

        string? snapshotFailure = LibraryMutationValidation.ValidateVersionedSnapshot(
            protectedOriginals,
            roots,
            heldLibraryMutationBatch
        );
        if (snapshotFailure is not null)
        {
            throw new InvalidOperationException(
                $"refusing to move upscaled file '{sourcePath}': {snapshotFailure}"
            );
        }
    }

    private const string FreshContextLoaderUnavailableMessage =
        "moving an upscaled file without a held library mutation batch requires an IDbContextFactory<ApplicationDbContext> for a fresh original archive index load";

    private void RequireContextFactoryForFreshIndexLoad()
    {
        if (dbContextFactory is null)
        {
            throw new InvalidOperationException(FreshContextLoaderUnavailableMessage);
        }
    }

    private async Task<OriginalArchiveIndex> LoadOriginalIndexAsync(
        Library library,
        CancellationToken cancellationToken
    )
    {
        RequireContextFactoryForFreshIndexLoad();
        await using ApplicationDbContext indexContext = await dbContextFactory!
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        return await OriginalArchiveIndex
            .LoadForLibraryAsync(indexContext, library, cancellationToken)
            .ConfigureAwait(false);
    }

    private OriginalArchiveIndex LoadOriginalIndex(
        Library library,
        CancellationToken cancellationToken
    )
    {
        RequireContextFactoryForFreshIndexLoad();
        // This API is synchronous and can be reached from a synchronisation context; run the async
        // index load off it so an EF continuation cannot be posted back to a blocked dispatcher.
        // Kept only for the synchronous public overload's source compatibility and always uses a
        // short-lived factory context owned exclusively by this call, never the scoped context.
        return Task.Run(
                async () =>
                {
                    await using ApplicationDbContext indexContext = await dbContextFactory!
                        .CreateDbContextAsync(cancellationToken)
                        .ConfigureAwait(false);
                    return await OriginalArchiveIndex
                        .LoadForLibraryAsync(indexContext, library, cancellationToken)
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();
    }

    private void ValidateMovePaths(string sourcePath, string targetPath, OriginalArchiveIndex index)
    {
        ArchiveDecision sourceDecision = index.Evaluate(
            sourcePath,
            ownerChapterId: 0,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (sourceDecision.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"refusing to move upscaled file '{sourcePath}': {sourceDecision.Reason}"
            );
        }

        ArchiveDecision targetDecision = index.Evaluate(
            targetPath,
            ownerChapterId: 0,
            operationTargetsOwnOriginal: false,
            logger
        );
        if (targetDecision.Action != ArchiveMutationDecision.Proceed)
        {
            throw new InvalidOperationException(
                $"refusing to move upscaled file to '{targetPath}': {targetDecision.Reason}"
            );
        }

        bool sourceExists = File.Exists(sourcePath) || fileSystem.FileExists(sourcePath);
        if (!sourceExists)
        {
            throw new InvalidOperationException(
                $"refusing to move upscaled file '{sourcePath}': the source archive does not exist"
            );
        }

        if (
            ArchiveFileSafety.IsExistingDirectoryEntryOrLink(targetPath)
            || fileSystem.FileExists(targetPath)
        )
        {
            throw new InvalidOperationException(
                $"refusing to move upscaled file to '{targetPath}': the target already exists and would be overwritten"
            );
        }
    }

    private void CreateDirectoryAndMove(
        string sourcePath,
        string targetPath,
        string targetDirectory
    )
    {
        if (!Directory.Exists(targetDirectory))
        {
            Directory.CreateDirectory(targetDirectory);
        }

        fileSystem.Move(sourcePath, targetPath);
    }

    /// <summary>
    /// Gets the canonical path by removing _upscaled folder components.
    /// </summary>
    /// <param name="relativePath">The relative path to canonicalize</param>
    /// <returns>The canonical path</returns>
    public static string GetCanonicalPath(string relativePath)
    {
        return IsUpscaledChapterRegex()
            .Replace(relativePath, "")
            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Regular expression to detect upscaled chapters (matches _upscaled folder in path).
    /// </summary>
    [GeneratedRegex(@"(?:^|[\\/])_upscaled(?=[\\/])", RegexOptions.IgnoreCase)]
    private static partial Regex IsUpscaledChapterRegex();
}
