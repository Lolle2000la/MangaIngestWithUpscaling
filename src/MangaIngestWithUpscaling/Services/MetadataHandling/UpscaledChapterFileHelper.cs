using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.MetadataHandling;
using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Services.MetadataHandling;

/// <summary>
/// Keeps an upscaled chapter archive in line with the series title and relative path recorded on
/// its <see cref="Chapter"/> row. A rename can race an ongoing local or remote upscale, leaving a
/// stale <c>ComicInfo.xml</c> or an archive stranded under the old title directory; these helpers
/// reconcile those files without overwriting a valid archive at the canonical target path.
/// </summary>
public static class UpscaledChapterFileHelper
{
    /// <summary>
    /// Ensures the archive's ComicInfo.xml carries <paramref name="expectedSeries"/> and has a
    /// corrected chapter number. Writes only when the metadata actually changes; a mock metadata
    /// service that returns no metadata leaves the file untouched. Missing or corrupt archives are
    /// logged and left untouched instead of throwing, so metadata upkeep can never lose an archive.
    /// </summary>
    public static async Task<bool> EnsureSeriesMetadataAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            Task<ExtractedMetadata>? readTask =
                metadataHandling.GetSeriesAndTitleFromComicInfoAsync(filePath);
            if (readTask is null)
            {
                return false;
            }

            ExtractedMetadata? original = await readTask;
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not update metadata for upscaled chapter {FilePath} while ensuring series {ExpectedSeries}; leaving the archive metadata unchanged.",
                filePath,
                expectedSeries
            );
            return false;
        }
    }

    /// <summary>
    /// Moves an upscaled archive from <paramref name="sourcePath"/> to <paramref name="targetPath"/>
    /// and reconciles metadata, without overwriting or deleting an archive whose identity cannot be
    /// proven. An existing target is only treated as the same archive when the two files are
    /// byte-for-byte identical and physically distinct; any other target/source combination
    /// preserves both files unchanged.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the target now holds the chapter (moved, verified an already-relocated
    /// target, or reconciled byte-identical duplicates); <c>false</c> when neither source nor target
    /// exists, when an in-place reconciliation made no change, or when differing/unverifiable/aliased
    /// archives were preserved for integrity recovery.
    /// </returns>
    public static async Task<bool> MoveUpscaledFileWithReconciliationAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string sourcePath,
        string targetPath,
        string expectedSeries,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? ownedSeriesTitles = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetPath))
        {
            logger.LogWarning(
                "Refusing to reconcile upscaled chapter {ChapterId} because the source or target path is empty (source: {SourcePath}, target: {TargetPath}).",
                chapter.Id,
                sourcePath,
                targetPath
            );
            return false;
        }

        if (!IsDistinctFromOriginalArchive(chapter, sourcePath, "source", logger))
        {
            return false;
        }

        if (!IsDistinctFromOriginalArchive(chapter, targetPath, "target", logger))
        {
            return false;
        }

        if (ArchiveFileSafety.PathsAreLexicallyEqual(sourcePath, targetPath))
        {
            return await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                cancellationToken
            );
        }

        PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(sourcePath, targetPath);
        if (identity == PathIdentity.Unknown)
        {
            logger.LogWarning(
                "Upscaled chapter source {SourcePath} and target {TargetPath} could not be verified as distinct physical files (invalid path, broken/looping symlink or inaccessible location). Refusing to overwrite, delete or rewrite either path; preserving both for integrity recovery.",
                sourcePath,
                targetPath
            );
            return false;
        }

        if (identity == PathIdentity.Same)
        {
            // Old-title and new-title paths can resolve to the same file through a symlinked
            // directory or file. Never delete either alias or overwrite the sole physical archive;
            // metadata on the target is the same physical file, so updating it is a single safe
            // mutation, but the caller still has to treat the move as unverified for recovery.
            // Write metadata to the resolved physical file: WriteComicInfoAsync replaces the path
            // it is given, so writing through a file-symlink alias would replace the symlink
            // itself and split it from the physical archive.
            logger.LogWarning(
                "Upscaled chapter source {SourcePath} and target {TargetPath} resolve to the same physical file (for example through a symlinked directory or file alias). Refusing to overwrite or delete either path; preserving the physical file and both paths for integrity recovery.",
                sourcePath,
                targetPath
            );
            string metadataTargetPath;
            try
            {
                string resolved = ArchiveFileSafety.ResolvePhysicalPath(targetPath);
                metadataTargetPath = string.IsNullOrEmpty(resolved) ? targetPath : resolved;
            }
            catch
            {
                metadataTargetPath = targetPath;
            }

            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                metadataTargetPath,
                expectedSeries,
                cancellationToken
            );
            return false;
        }

        if (!FileExists(fileSystem, sourcePath))
        {
            if (!FileExists(fileSystem, targetPath))
            {
                return false;
            }

            // The source is gone and a file sits at the chapter's expected path. Adopt it only
            // when every property of this chapter's upscaled archive can be verified from the
            // files themselves; anything uncertain preserves the target for integrity recovery.
            bool verified = await TryVerifyAdoptableTargetAsync(
                fileSystem,
                metadataHandling,
                logger,
                chapter,
                sourcePath,
                targetPath,
                expectedSeries,
                ownedSeriesTitles,
                cancellationToken
            );
            if (!verified)
            {
                return false;
            }

            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                cancellationToken
            );
            return true;
        }

        if (!FileExists(fileSystem, targetPath))
        {
            // Normal case: bring the source metadata forward before moving it. A corrupt/unreadable
            // source archive must not prevent the move itself; leave metadata for integrity recovery.
            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                sourcePath,
                expectedSeries,
                cancellationToken
            );

            EnsureTargetDirectory(fileSystem, targetPath);
            fileSystem.Move(sourcePath, targetPath);
            CleanupEmptySourceDirectory(chapter, sourcePath, logger);
            return true;
        }

        // Both files exist and the paths differ. Only a byte-for-byte identical duplicate may be
        // removed: page-name equality does not prove the bytes (or upscaler profile) match, and an
        // unreadable/locked target must never be treated as safe to replace.
        if (FilesAreByteIdentical(sourcePath, targetPath))
        {
            if (!ArchiveFileSafety.TryDeleteDuplicateFile(sourcePath, targetPath, logger))
            {
                // Same physical file through an alias, or the duplicate could not be removed:
                // preserve both and let callers schedule recovery instead of claiming a move.
                // Metadata on the target is not touched until the duplicate is gone.
                return false;
            }

            CleanupEmptySourceDirectory(chapter, sourcePath, logger);
            await EnsureSeriesMetadataAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                cancellationToken
            );
            return true;
        }

        logger.LogWarning(
            "Upscaled chapter source {SourcePath} and existing target {TargetPath} both exist but are not byte-identical (or could not be read to verify identity). Refusing to overwrite or delete either file. Leaving both files untouched for integrity recovery.",
            sourcePath,
            targetPath
        );
        return false;
    }

    /// <summary>
    /// Reconciles a just-committed upscaled output with the chapter's current row, following a
    /// rename that may commit before, during, or after assembly. Each iteration reloads the chapter
    /// and recomputes the canonical path/title, moves the output there through the byte-identity
    /// safety helper when needed, updates <c>Series</c>, and reloads again to confirm the row did
    /// not change underneath it. A conflicting target (differing bytes) or a missing/unconverged
    /// output is reported as not reconciled with every file preserved, so callers never mark the
    /// chapter upscaled or delete data on an unverified result.
    /// </summary>
    public static async Task<CommittedOutputReconciliationResult> ReconcileCommittedUpscaledOutputAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string committedOutputPath,
        Func<CancellationToken, Task> reloadContextAsync,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? ownedSeriesTitles = null
    )
    {
        const int maxConvergenceAttempts = 4;
        string currentOutputPath = committedOutputPath;

        for (int attempt = 0; attempt < maxConvergenceAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await reloadContextAsync(cancellationToken);

                string? canonicalPath = chapter.UpscaledFullPath;
                string? seriesTitle = chapter.Manga?.PrimaryTitle;
                if (canonicalPath is null || string.IsNullOrEmpty(seriesTitle))
                {
                    string reason = "The chapter row has no current upscaled path or series title.";
                    logger.LogWarning(
                        "Cannot reconcile committed upscaled output {OutputPath}: {Reason}",
                        currentOutputPath,
                        reason
                    );
                    return CommittedOutputReconciliationResult.NotReconciled(
                        currentOutputPath,
                        reason
                    );
                }

                if (
                    !IsDistinctFromOriginalArchive(
                        chapter,
                        currentOutputPath,
                        "committed output",
                        logger
                    )
                    || !IsDistinctFromOriginalArchive(
                        chapter,
                        canonicalPath,
                        "canonical output",
                        logger
                    )
                )
                {
                    string reason =
                        $"The committed output '{currentOutputPath}' or canonical path '{canonicalPath}' is not verified as physically distinct from the chapter's original archive.";
                    logger.LogWarning(
                        "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                        chapter.Id,
                        reason
                    );
                    return CommittedOutputReconciliationResult.NotReconciled(
                        currentOutputPath,
                        reason
                    );
                }

                // Lexical comparison keeps alias moves on the refusal path below instead of
                // treating two spellings that resolve to one physical file as already canonical.
                if (!ArchiveFileSafety.PathsAreLexicallyEqual(currentOutputPath, canonicalPath))
                {
                    bool reconciled = await MoveUpscaledFileWithReconciliationAsync(
                        fileSystem,
                        metadataHandling,
                        logger,
                        chapter,
                        currentOutputPath,
                        canonicalPath,
                        seriesTitle,
                        cancellationToken,
                        ownedSeriesTitles
                    );

                    if (!reconciled)
                    {
                        string reason =
                            $"The committed output at '{currentOutputPath}' could not be moved to '{canonicalPath}' without risking an overwrite or unverified identity.";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                            chapter.Id,
                            reason
                        );
                        return CommittedOutputReconciliationResult.NotReconciled(
                            currentOutputPath,
                            reason
                        );
                    }

                    currentOutputPath = canonicalPath;
                }

                await EnsureSeriesMetadataAsync(
                    metadataHandling,
                    logger,
                    canonicalPath,
                    seriesTitle,
                    cancellationToken
                );

                // Re-read the row after moving/writing: a rename that committed while we worked makes
                // the path/title we just used stale, so the loop has to converge on the newest values.
                await reloadContextAsync(cancellationToken);

                string? refreshedCanonicalPath = chapter.UpscaledFullPath;
                string? refreshedSeriesTitle = chapter.Manga?.PrimaryTitle;
                if (refreshedCanonicalPath is null || string.IsNullOrEmpty(refreshedSeriesTitle))
                {
                    string reason =
                        "The chapter row lost its upscaled path or series title during reconciliation.";
                    logger.LogWarning(
                        "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                        chapter.Id,
                        reason
                    );
                    return CommittedOutputReconciliationResult.NotReconciled(
                        currentOutputPath,
                        reason
                    );
                }

                if (
                    ArchiveFileSafety.PathsAreLexicallyEqual(refreshedCanonicalPath, canonicalPath)
                    && string.Equals(refreshedSeriesTitle, seriesTitle, StringComparison.Ordinal)
                )
                {
                    if (!FileExists(fileSystem, canonicalPath))
                    {
                        string reason =
                            $"The committed upscaled output is missing at the chapter's canonical path '{canonicalPath}'.";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                            chapter.Id,
                            reason
                        );
                        return CommittedOutputReconciliationResult.NotReconciled(
                            currentOutputPath,
                            reason
                        );
                    }

                    return CommittedOutputReconciliationResult.Success(canonicalPath);
                }

                // A rename committed while the metadata was being written. Track where our archive
                // actually is so the next iteration moves it to the new canonical path (or adopts it
                // when the rename already moved it there).
                currentOutputPath =
                    !FileExists(fileSystem, canonicalPath)
                    && FileExists(fileSystem, refreshedCanonicalPath)
                        ? refreshedCanonicalPath
                        : canonicalPath;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string reason =
                    $"Reconciling committed upscaled output failed unexpectedly: {ex.Message}";
                logger.LogWarning(
                    ex,
                    "Committed upscaled output for chapter {ChapterId} at {OutputPath} was not reconciled: {Reason} Preserving all files for integrity recovery.",
                    chapter.Id,
                    currentOutputPath,
                    reason
                );
                return CommittedOutputReconciliationResult.NotReconciled(currentOutputPath, reason);
            }
        }

        string exhaustedReason =
            "The chapter's title/path kept changing while reconciling the committed upscaled output.";
        logger.LogWarning(
            "Committed upscaled output for chapter {ChapterId} was not reconciled after {Attempts} attempts: {Reason} Preserving all files for integrity recovery.",
            chapter.Id,
            maxConvergenceAttempts,
            exhaustedReason
        );
        return CommittedOutputReconciliationResult.NotReconciled(
            currentOutputPath,
            exhaustedReason
        );
    }

    private static readonly JsonSerializerOptions UpscalerMarkerJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static Regex? _chapterNumberFallbackRegex;
    private static Regex ChapterNumberFallbackRegex =>
        _chapterNumberFallbackRegex ??= new Regex(
            @"\d+(?:\.\d+)?",
            RegexOptions.CultureInvariant | RegexOptions.Compiled
        );

    private static async Task<bool> TryVerifyAdoptableTargetAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string sourcePath,
        string targetPath,
        string expectedSeries,
        IReadOnlyCollection<string>? ownedSeriesTitles,
        CancellationToken cancellationToken
    )
    {
        void Refuse(string reason, Exception? exception = null)
        {
            string message =
                "Upscaled chapter source {SourcePath} is missing and existing target {TargetPath} could not be verified as this chapter's upscaled archive: {Reason}. Preserving the target and refusing to report success; leaving recovery to the integrity checker.";
            if (exception is not null)
            {
                logger.LogWarning(exception, message, sourcePath, targetPath, reason);
            }
            else
            {
                logger.LogWarning(message, sourcePath, targetPath, reason);
            }
        }

        try
        {
            Library? library = chapter.Manga?.Library;
            string? upscaledRoot = library?.UpscaledLibraryPath;
            if (chapter.Manga is null || library is null || string.IsNullOrWhiteSpace(upscaledRoot))
            {
                Refuse("the chapter has no non-empty upscaled library root");
                return false;
            }

            string currentExpected;
            string canonicalExpected;
            try
            {
                currentExpected = Path.Combine(upscaledRoot, chapter.RelativePath);
                canonicalExpected = Path.Combine(
                    upscaledRoot,
                    ChapterArchivePath.Relative(expectedSeries, chapter.FileName)
                );
            }
            catch (Exception ex)
            {
                Refuse("the chapter's expected upscaled path could not be constructed", ex);
                return false;
            }

            if (
                !ArchiveFileSafety.PathsEqual(targetPath, currentExpected)
                && !ArchiveFileSafety.PathsEqual(targetPath, canonicalExpected)
            )
            {
                Refuse(
                    $"the target is not at the chapter's expected upscaled path ('{currentExpected}' or '{canonicalExpected}')"
                );
                return false;
            }

            if (
                !ArchiveFileSafety.PathsAreLexicallyEqual(currentExpected, canonicalExpected)
                && FileExists(fileSystem, currentExpected)
                && FileExists(fileSystem, canonicalExpected)
            )
            {
                Refuse(
                    $"both expected candidate paths exist ('{currentExpected}' and '{canonicalExpected}'), so the target competes with another candidate"
                );
                return false;
            }

            if (!IsPathStrictlyUnderRoot(targetPath, upscaledRoot))
            {
                Refuse($"the target is not inside the upscaled library root '{upscaledRoot}'");
                return false;
            }

            string? originalPath = TryGetOriginalPath(chapter);
            if (string.IsNullOrWhiteSpace(originalPath) || !FileExists(fileSystem, originalPath))
            {
                Refuse("the original archive is missing");
                return false;
            }

            if (
                ArchiveFileSafety.ClassifyPathIdentity(originalPath, targetPath)
                != PathIdentity.Different
            )
            {
                Refuse(
                    $"the original archive '{originalPath}' is the same path/physical file as the target or its identity could not be verified as distinct"
                );
                return false;
            }

            ComicInfoReadResult originalRead;
            try
            {
                originalRead = await metadataHandling.ReadComicInfoAsync(originalPath);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Refuse("the original archive metadata could not be read", ex);
                return false;
            }

            if (!originalRead.HasComicInfo)
            {
                Refuse("the original archive has no ComicInfo.xml metadata");
                return false;
            }

            ComicInfoReadResult targetRead;
            try
            {
                targetRead = await metadataHandling.ReadComicInfoAsync(targetPath);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Refuse("the target archive metadata could not be read", ex);
                return false;
            }

            if (!targetRead.HasComicInfo)
            {
                Refuse("the target archive has no ComicInfo.xml metadata");
                return false;
            }

            ExtractedMetadata originalMetadata = originalRead.Metadata;
            string? expectedTitle = !string.IsNullOrWhiteSpace(originalMetadata.ChapterTitle)
                ? originalMetadata.ChapterTitle
                : Path.GetFileNameWithoutExtension(chapter.FileName);
            if (string.IsNullOrWhiteSpace(expectedTitle))
            {
                Refuse(
                    "the expected chapter title could not be established from the original archive or chapter filename"
                );
                return false;
            }

            if (
                !TryExtractExpectedChapterNumber(
                    originalMetadata,
                    chapter.FileName,
                    out decimal expectedNumber
                )
            )
            {
                Refuse(
                    "the expected chapter number could not be reliably established from the original archive or chapter filename"
                );
                return false;
            }

            HashSet<string> ownedSeries = BuildOwnedSeriesTitles(chapter, ownedSeriesTitles);
            string targetSeries = targetRead.Metadata.Series;
            if (string.IsNullOrWhiteSpace(targetSeries) || !ownedSeries.Contains(targetSeries))
            {
                Refuse(
                    $"the target archive's series '{targetSeries}' is empty or not owned by this manga"
                );
                return false;
            }

            string? targetTitle = targetRead.Metadata.ChapterTitle;
            if (
                string.IsNullOrWhiteSpace(targetTitle)
                || !string.Equals(targetTitle, expectedTitle, StringComparison.Ordinal)
            )
            {
                Refuse(
                    $"the target archive chapter title '{targetTitle}' does not match expected chapter title '{expectedTitle}'"
                );
                return false;
            }

            if (!TryNormalizeChapterNumber(targetRead.Metadata.Number, out decimal targetNumber))
            {
                Refuse(
                    $"the target archive chapter number '{targetRead.Metadata.Number}' is missing or not a valid number"
                );
                return false;
            }

            if (targetNumber != expectedNumber)
            {
                Refuse(
                    $"the target archive chapter number '{targetRead.Metadata.Number}' does not match expected number '{expectedNumber.ToString(CultureInfo.InvariantCulture)}'"
                );
                return false;
            }

            if (
                !TryReadArchivePageStems(
                    targetPath,
                    out List<string> targetPages,
                    out string targetPageFailure
                )
            )
            {
                Refuse($"the target archive page structure is invalid: {targetPageFailure}");
                return false;
            }

            if (
                !TryReadArchivePageStems(
                    originalPath,
                    out List<string> originalPages,
                    out string originalPageFailure
                )
            )
            {
                Refuse(
                    $"the original archive page structure could not be verified: {originalPageFailure}"
                );
                return false;
            }

            if (!targetPages.SequenceEqual(originalPages, StringComparer.Ordinal))
            {
                Refuse(
                    "the target archive's page stems do not match the original archive's page stems"
                );
                return false;
            }

            if (!TryReadUpscalerProfileMarker(targetPath, out _, out string markerFailure))
            {
                Refuse(
                    $"the target archive has no valid recognized upscaler.json marker: {markerFailure}"
                );
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Refuse("verification threw an unexpected error", ex);
            return false;
        }
    }

    private static HashSet<string> BuildOwnedSeriesTitles(
        Chapter chapter,
        IReadOnlyCollection<string>? ownedSeriesTitles
    )
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        if (ownedSeriesTitles is not null)
        {
            foreach (string? title in ownedSeriesTitles)
            {
                if (!string.IsNullOrWhiteSpace(title))
                {
                    owned.Add(title);
                }
            }

            return owned;
        }

        if (!string.IsNullOrWhiteSpace(chapter.Manga?.PrimaryTitle))
        {
            owned.Add(chapter.Manga.PrimaryTitle);
        }

        foreach (MangaAlternativeTitle? alternative in chapter.Manga?.OtherTitles ?? [])
        {
            if (!string.IsNullOrWhiteSpace(alternative.Title))
            {
                owned.Add(alternative.Title);
            }
        }

        return owned;
    }

    private static bool TryNormalizeChapterNumber(string? raw, out decimal value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return decimal.TryParse(
            raw.Trim(),
            NumberStyles.AllowLeadingSign
                | NumberStyles.AllowDecimalPoint
                | NumberStyles.AllowLeadingWhite
                | NumberStyles.AllowTrailingWhite,
            CultureInfo.InvariantCulture,
            out value
        );
    }

    private static bool TryExtractExpectedChapterNumber(
        ExtractedMetadata originalMetadata,
        string fileName,
        out decimal value
    )
    {
        if (TryNormalizeChapterNumber(originalMetadata.Number, out value))
        {
            return true;
        }

        try
        {
            ExtractedMetadata corrected = originalMetadata.CheckAndCorrect();
            if (TryNormalizeChapterNumber(corrected.Number, out value))
            {
                return true;
            }
        }
        catch
        {
            // Fall through to filename-based extraction.
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (!string.IsNullOrWhiteSpace(stem))
        {
            try
            {
                ExtractedMetadata corrected = new ExtractedMetadata(
                    originalMetadata.Series ?? string.Empty,
                    stem,
                    null
                ).CheckAndCorrect();
                if (TryNormalizeChapterNumber(corrected.Number, out value))
                {
                    return true;
                }
            }
            catch
            {
                // Fall through to a conservative numeric-token extraction.
            }

            var distinctNumbers = new HashSet<decimal>();
            foreach (Match match in ChapterNumberFallbackRegex.Matches(stem))
            {
                if (TryNormalizeChapterNumber(match.Value, out decimal parsed))
                {
                    distinctNumbers.Add(parsed);
                }
            }

            if (distinctNumbers.Count == 1)
            {
                value = distinctNumbers.Single();
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool IsPathStrictlyUnderRoot(string path, string root)
    {
        try
        {
            if (
                !ArchiveFileSafety.TryResolvePhysicalPath(path, out string resolvedPath)
                || !ArchiveFileSafety.TryResolvePhysicalPath(root, out string resolvedRoot)
            )
            {
                return false;
            }

            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedPath));
            string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedRoot));
            string rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return fullPath.Length > rootWithSeparator.Length
                && fullPath.StartsWith(rootWithSeparator, comparison);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadArchivePageStems(
        string archivePath,
        out List<string> pageStems,
        out string failureReason
    )
    {
        pageStems = [];
        failureReason = string.Empty;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string fullName = entry.FullName;
                if (string.IsNullOrEmpty(fullName) || fullName.Contains('\0'))
                {
                    failureReason = "archive contains an entry with an empty or invalid name";
                    return false;
                }

                string normalized = fullName.Replace('\\', '/');
                if (normalized.StartsWith('/') || IsDriveQualifiedPath(normalized))
                {
                    failureReason = $"archive entry '{fullName}' has a rooted or unsafe path";
                    return false;
                }

                string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (
                    segments.Length == 0
                    || segments.Any(segment => segment == "." || segment == "..")
                )
                {
                    failureReason =
                        $"archive entry '{fullName}' has an empty, relative or unsafe path segment";
                    return false;
                }

                bool isDirectory = normalized.EndsWith('/') || string.IsNullOrEmpty(entry.Name);
                if (isDirectory)
                {
                    continue;
                }

                string extension = Path.GetExtension(normalized);
                if (!ImageConstants.IsSupportedImageExtension(extension))
                {
                    continue;
                }

                string stem = Path.GetFileNameWithoutExtension(normalized);
                if (string.IsNullOrWhiteSpace(stem) || stem == "." || stem == "..")
                {
                    failureReason = $"image entry '{fullName}' has an empty or invalid page stem";
                    return false;
                }

                if (!seenStems.Add(stem))
                {
                    failureReason = $"archive contains duplicate page stem '{stem}'";
                    return false;
                }

                pageStems.Add(stem);
            }

            if (pageStems.Count == 0)
            {
                failureReason = "archive contains no supported image pages";
                return false;
            }

            pageStems.Sort(StringComparer.Ordinal);
            return true;
        }
        catch (Exception ex)
        {
            pageStems = [];
            failureReason = $"could not read archive entries ({ex.GetType().Name})";
            return false;
        }
    }

    private static bool IsDriveQualifiedPath(string normalizedPath) =>
        normalizedPath.Length >= 2 && char.IsLetter(normalizedPath[0]) && normalizedPath[1] == ':';

    private static bool TryReadUpscalerProfileMarker(
        string archivePath,
        out UpscalerProfileJsonDto? profile,
        out string failureReason
    )
    {
        profile = null;
        failureReason = string.Empty;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            var markerEntries = archive
                .Entries.Where(entry =>
                    string.Equals(entry.FullName, "upscaler.json", StringComparison.Ordinal)
                )
                .ToList();
            if (markerEntries.Count == 0)
            {
                failureReason = "upscaler.json entry is missing";
                return false;
            }

            if (markerEntries.Count > 1)
            {
                failureReason = "archive contains multiple upscaler.json entries";
                return false;
            }

            using Stream stream = markerEntries[0].Open();
            UpscalerProfileJsonDto? dto = JsonSerializer.Deserialize<UpscalerProfileJsonDto>(
                stream,
                UpscalerMarkerJsonOptions
            );
            if (dto is null)
            {
                failureReason = "upscaler.json deserialized to null";
                return false;
            }

            if (string.IsNullOrWhiteSpace(dto.Name))
            {
                failureReason = "upscaler.json has an empty Name";
                return false;
            }

            if (!Enum.IsDefined(dto.UpscalerMethod))
            {
                failureReason = "upscaler.json has an undefined UpscalerMethod";
                return false;
            }

            if (dto.ScalingFactor <= 0)
            {
                failureReason = "upscaler.json has a non-positive ScalingFactor";
                return false;
            }

            if (!Enum.IsDefined(dto.CompressionFormat))
            {
                failureReason = "upscaler.json has an undefined CompressionFormat";
                return false;
            }

            if (dto.Quality < 0)
            {
                failureReason = "upscaler.json has a negative Quality";
                return false;
            }

            profile = dto;
            return true;
        }
        catch (Exception ex)
        {
            failureReason = $"upscaler.json could not be parsed as a valid profile ({ex.Message})";
            return false;
        }
    }

    /// <summary>
    /// Compares two files byte-for-byte through <see cref="ArchiveFileSafety"/>; read errors report
    /// false so deletions are never based on unreadable archives.
    /// </summary>
    public static bool FilesAreByteIdentical(string leftPath, string rightPath) =>
        ArchiveFileSafety.FilesAreByteIdentical(leftPath, rightPath);

    /// <summary>
    /// Compares two paths after normalisation through <see cref="ArchiveFileSafety.PathsEqual"/>.
    /// </summary>
    internal static bool PathsEqual(string? left, string? right) =>
        ArchiveFileSafety.PathsEqual(left, right);

    private static bool FileExists(IFileSystem fileSystem, string path) =>
        fileSystem.FileExists(path) || File.Exists(path);

    private static void EnsureTargetDirectory(IFileSystem fileSystem, string targetPath)
    {
        string? targetDirectory = Path.GetDirectoryName(targetPath);
        if (targetDirectory is not null && !Directory.Exists(targetDirectory))
        {
            fileSystem.CreateDirectory(targetDirectory);
        }
    }

    internal static void CleanupEmptySourceDirectory(
        Chapter chapter,
        string sourcePath,
        ILogger logger
    )
    {
        string? directory = Path.GetDirectoryName(sourcePath);
        if (directory is null)
        {
            return;
        }

        Library? library = chapter.Manga?.Library;
        // Never remove the library root itself, even if it happens to be empty.
        if (
            library is not null
            && (
                PathsEqual(directory, library.UpscaledLibraryPath)
                || PathsEqual(directory, library.NotUpscaledLibraryPath)
            )
        )
        {
            return;
        }

        FileSystemHelpers.DeleteIfEmpty(directory, logger);
    }

    private static string? TryGetOriginalPath(Chapter chapter)
    {
        try
        {
            return chapter.Manga?.Library is null ? null : chapter.NotUpscaledFullPath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Fails closed unless the chapter's original archive path is known and the candidate upscaled
    /// path is proven physically distinct from it. A path that resolves to the original archive
    /// (or whose identity cannot be verified) must never be rewritten, moved or deleted as if it
    /// were an upscaled output.
    /// </summary>
    private static bool IsDistinctFromOriginalArchive(
        Chapter chapter,
        string candidatePath,
        string candidateRole,
        ILogger logger
    )
    {
        string? originalPath = TryGetOriginalPath(chapter);
        if (string.IsNullOrWhiteSpace(originalPath))
        {
            logger.LogWarning(
                "Refusing to mutate {CandidateRole} path {CandidatePath} for chapter {ChapterId} because the chapter's original archive path is missing or unknown; preserving both paths (original archive path: {OriginalPath}).",
                candidateRole,
                candidatePath,
                chapter.Id,
                originalPath ?? "<unknown>"
            );
            return false;
        }

        PathIdentity identity = ArchiveFileSafety.ClassifyPathIdentity(originalPath, candidatePath);
        if (identity != PathIdentity.Different)
        {
            logger.LogWarning(
                identity == PathIdentity.Same
                    ? "Refusing to mutate {CandidateRole} path {CandidatePath} for chapter {ChapterId} because it resolves to the same physical file as the chapter's original archive path {OriginalPath}; preserving both paths."
                    : "Refusing to mutate {CandidateRole} path {CandidatePath} for chapter {ChapterId} because its identity could not be verified as distinct from the chapter's original archive path {OriginalPath} (empty, invalid, broken/looping symlink or inaccessible path); preserving both paths.",
                candidateRole,
                candidatePath,
                chapter.Id,
                originalPath
            );
            return false;
        }

        return true;
    }

    /// <summary>Outcome of reconciling a committed upscale with the chapter's current path.</summary>
    public sealed record CommittedOutputReconciliationResult(
        bool Reconciled,
        string Path,
        string? FailureReason
    )
    {
        public static CommittedOutputReconciliationResult Success(string path) =>
            new(true, path, null);

        public static CommittedOutputReconciliationResult NotReconciled(
            string path,
            string failureReason
        ) => new(false, path, failureReason);
    }
}
