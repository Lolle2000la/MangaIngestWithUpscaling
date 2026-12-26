using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;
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
    /// Moves an upscaled archive from <paramref name="sourcePath"/> to <paramref name="targetPath"/>
    /// and reconciles metadata through the mutation boundary: containment/original-archive
    /// protection, an exclusive gate plus permit, identity classification, and structured outcomes.
    /// The helper never overwrites an existing path and never claims success for failed metadata,
    /// unverified targets, aliased paths or differing bytes.
    /// </summary>
    public static async Task<UpscaledFileReconciliationResult> MoveUpscaledFileWithReconciliationAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string sourcePath,
        string targetPath,
        string expectedSeries,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? ownedSeriesTitles = null,
        OriginalArchiveIndex? protectedOriginals = null,
        string? sourceLibraryRootOverride = null,
        LibraryMutationBatch? heldLibraryBatch = null,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader = null,
        bool preserveProtectedOriginalsOnVerifiedSuccess = false,
        Func<CancellationToken, Task<string?>>? validateUnderHeldGateAsync = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetPath))
        {
            string reason =
                $"the source or target path is empty (source: '{sourcePath}', target: '{targetPath}')";
            logger.LogWarning(
                "Refusing to reconcile upscaled chapter {ChapterId} because {Reason}.",
                chapter.Id,
                reason
            );
            return UpscaledFileReconciliationResult.Refused(reason);
        }

        string? upscaledRoot = chapter.Manga?.Library?.UpscaledLibraryPath;
        string? sourceRoot = upscaledRoot;
        string? sourceRootOverrideRefusal = null;
        if (sourceLibraryRootOverride is not null)
        {
            if (
                string.IsNullOrWhiteSpace(sourceLibraryRootOverride)
                || !Path.IsPathRooted(sourceLibraryRootOverride)
            )
            {
                sourceRootOverrideRefusal =
                    $"the source library root override '{sourceLibraryRootOverride}' is not an absolute path";
                logger.LogWarning(
                    "Refusing to reconcile upscaled chapter {ChapterId}: {Reason}.",
                    chapter.Id,
                    sourceRootOverrideRefusal
                );
            }
            else
            {
                sourceRoot = sourceLibraryRootOverride;
            }
        }

        string[] libraryRoots = BuildLibraryRoots(
            chapter.Manga?.Library?.NotUpscaledLibraryPath,
            upscaledRoot,
            sourceRoot
        );
        if (libraryRoots.Length == 0)
        {
            string reason =
                $"the chapter has no configured library root to synchronise a library mutation for";
            logger.LogWarning(
                "Refusing to reconcile upscaled chapter {ChapterId}: {Reason}.",
                chapter.Id,
                reason
            );
            return UpscaledFileReconciliationResult.Refused(reason);
        }

        int ownerChapterId = chapter.Id;
        LibraryMutationSession? ownedSession = null;
        ArchiveMutationLease? chapterLease = null;
        OriginalArchiveIndex? previousOriginals = null;
        OriginalArchiveIndex? originals = null;
        LibraryMutationBatch effectiveBatch;
        Action? markTargetDirectoryCleanup = null;
        string? targetDirectory = null;
        bool createdTargetDirectory = false;
        try
        {
            (MutationIndexResolution? resolution, string? resolutionRefusal) =
                await ResolveMutationIndexAsync(
                    libraryRoots,
                    protectedOriginals,
                    freshOriginalsLoader,
                    heldLibraryBatch,
                    logger,
                    cancellationToken
                );
            if (resolution is null)
            {
                string reason = resolutionRefusal
                    ?? "no trustworthy versioned original archive index is available under the library mutation gate";
                logger.LogWarning(
                    "Refusing to reconcile upscaled chapter {ChapterId}: {Reason}. No file was changed.",
                    chapter.Id,
                    reason
                );
                return UpscaledFileReconciliationResult.Refused(reason);
            }

            ownedSession = resolution.OwnedSession;
            effectiveBatch = resolution.Batch;
            markTargetDirectoryCleanup = effectiveBatch.MarkMutationStarting;
            originals = resolution.Index;
            previousOriginals = resolution.PreviousIndex;

            IDisposable gate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                [sourcePath, targetPath],
                cancellationToken
            );
            IDisposable permit;
            try
            {
                permit = ArchiveMutationPermit.CreateScope([sourcePath, targetPath]);
            }
            catch
            {
                gate.Dispose();
                throw;
            }

            chapterLease = new ArchiveMutationLease(gate, permit);

            if (validateUnderHeldGateAsync is not null)
            {
                string? gateRefusal = await validateUnderHeldGateAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(gateRefusal))
                {
                    logger.LogWarning(
                        "Refusing to reconcile upscaled chapter {ChapterId} after acquiring its gates: {Reason}. No file was changed.",
                        chapter.Id,
                        gateRefusal
                    );
                    InvalidateMutationIndexes(originals, previousOriginals);
                    return UpscaledFileReconciliationResult.Refused(gateRefusal);
                }
            }

            ArchiveDecision sourceLocked = originals.Evaluate(
                sourcePath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (sourceLocked.Action != ArchiveMutationDecision.Proceed)
            {
                InvalidateMutationIndexes(originals, previousOriginals);
                return UpscaledFileReconciliationResult.Refused(sourceLocked.Reason);
            }

            ArchiveDecision targetLocked = originals.Evaluate(
                targetPath,
                ownerChapterId,
                operationTargetsOwnOriginal: false,
                logger
            );
            if (targetLocked.Action != ArchiveMutationDecision.Proceed)
            {
                InvalidateMutationIndexes(originals, previousOriginals);
                return UpscaledFileReconciliationResult.Refused(targetLocked.Reason);
            }

            string? rootRefusal = sourceRootOverrideRefusal;
            if (rootRefusal is null)
            {
                rootRefusal = ValidateUnderConfiguredRoot(
                    sourcePath,
                    sourceRoot,
                    "source",
                    chapter.Id,
                    logger
                );
            }

            if (rootRefusal is null)
            {
                rootRefusal = ValidateUnderConfiguredRoot(
                    targetPath,
                    upscaledRoot,
                    "target",
                    chapter.Id,
                    logger
                );
            }

            if (rootRefusal is not null)
            {
                InvalidateMutationIndexes(originals, previousOriginals);
                return UpscaledFileReconciliationResult.Refused(rootRefusal);
            }

            if (ArchiveFileSafety.PathsAreExactlyEqual(sourcePath, targetPath))
            {
                MetadataEnsureResult metadata = await EnsureSeriesMetadataUnderLeaseAsync(
                    metadataHandling,
                    logger,
                    targetPath,
                    expectedSeries,
                    originals,
                    ownerChapterId,
                    cancellationToken,
                    libraryRoots,
                    effectiveBatch
                );
                if (metadata.Status == MetadataEnsureStatus.Failed)
                {
                    InvalidateMutationIndexes(originals, previousOriginals);
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        $"metadata could not be ensured for '{targetPath}': {metadata.Reason}",
                        recoveryPath: targetPath
                    );
                }

                if (metadata.Status == MetadataEnsureStatus.Updated)
                {
                    if (!preserveProtectedOriginalsOnVerifiedSuccess)
                    {
                        InvalidateMutationIndexes(originals, previousOriginals);
                    }

                    return UpscaledFileReconciliationResult.Success(
                        targetPath,
                        $"metadata updated at '{targetPath}'"
                    );
                }

                return UpscaledFileReconciliationResult.AlreadySatisfied(
                    targetPath,
                    $"metadata already matches at '{targetPath}'"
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
                InvalidateMutationIndexes(originals, previousOriginals);
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    $"source '{sourcePath}' and target '{targetPath}' could not be verified as distinct physical files"
                );
            }

            if (identity == PathIdentity.PossibleAlias)
            {
                InvalidateMutationIndexes(originals, previousOriginals);
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    $"source '{sourcePath}' and target '{targetPath}' may alias the same physical file (case-only path difference that could not be disproved); preserving both"
                );
            }

            if (identity == PathIdentity.Same)
            {
                // Old-title and new-title paths can resolve to the same file through a symlinked
                // directory or file. Never delete either alias or overwrite the sole physical archive.
                // Metadata is written to the resolved physical file: WriteComicInfoAsync replaces the
                // path it is given, so writing through a file-symlink alias would replace the symlink
                // itself and split it from the physical archive. Even when metadata succeeds the
                // move is still unverified for recovery and the caller must not treat it as relocated.
                logger.LogWarning(
                    "Upscaled chapter source {SourcePath} and target {TargetPath} resolve to the same physical file (for example through a symlinked directory or file alias). Refusing to overwrite or delete either path; preserving the physical file and both paths for integrity recovery.",
                    sourcePath,
                    targetPath
                );
                string resolvedPhysicalPath;
                try
                {
                    string resolved = ArchiveFileSafety.ResolvePhysicalPath(targetPath);
                    resolvedPhysicalPath = string.IsNullOrEmpty(resolved) ? targetPath : resolved;
                }
                catch
                {
                    resolvedPhysicalPath = targetPath;
                }

                ArchiveDecision resolvedDecision = originals.Evaluate(
                    resolvedPhysicalPath,
                    ownerChapterId,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (resolvedDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    InvalidateMutationIndexes(originals, previousOriginals);
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        $"source '{sourcePath}' and target '{targetPath}' alias the same physical entry '{resolvedPhysicalPath}', and metadata was refused: {resolvedDecision.Reason}",
                        recoveryPath: targetPath
                    );
                }

                MetadataEnsureResult metadata = await EnsureSeriesMetadataUnderLeaseAsync(
                    metadataHandling,
                    logger,
                    resolvedPhysicalPath,
                    expectedSeries,
                    originals,
                    ownerChapterId,
                    cancellationToken,
                    libraryRoots,
                    effectiveBatch
                );
                InvalidateMutationIndexes(originals, previousOriginals);

                string aliasReason =
                    $"source '{sourcePath}' and target '{targetPath}' resolve to the same physical entry '{resolvedPhysicalPath}'; neither spelling was moved or deleted and both spellings were preserved for integrity recovery"
                    + (
                        metadata.Status == MetadataEnsureStatus.Failed
                            ? $"; metadata could not be ensured: {metadata.Reason}"
                            : $"; metadata at the physical entry is {metadata.Status}"
                    );
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    aliasReason,
                    recoveryPath: targetPath
                );
            }

            bool sourceExists = FileExists(fileSystem, sourcePath);
            bool targetExists = FileExists(fileSystem, targetPath);

            if (!sourceExists)
            {
                if (!targetExists)
                {
                    InvalidateMutationIndexes(originals, previousOriginals);
                    return UpscaledFileReconciliationResult.Refused(
                        $"neither source '{sourcePath}' nor target '{targetPath}' exists"
                    );
                }

                // The source is gone and a file sits at the chapter's expected path. Adopt it only
                // when every property of this chapter's upscaled archive can be verified from the
                // files themselves; anything uncertain preserves the target for integrity recovery.
                (bool verified, string? adoptionFailure) = await TryVerifyAdoptableTargetAsync(
                    fileSystem,
                    metadataHandling,
                    logger,
                    chapter,
                    sourcePath,
                    targetPath,
                    expectedSeries,
                    ownedSeriesTitles,
                    cancellationToken,
                    protectedOriginals: originals
                );
                if (!verified)
                {
                    InvalidateMutationIndexes(originals, previousOriginals);
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        adoptionFailure
                            ?? "the existing target could not be verified as this chapter's upscaled archive"
                    );
                }

                MetadataEnsureResult metadata = await EnsureSeriesMetadataUnderLeaseAsync(
                    metadataHandling,
                    logger,
                    targetPath,
                    expectedSeries,
                    originals,
                    ownerChapterId,
                    cancellationToken,
                    libraryRoots,
                    effectiveBatch
                );
                if (metadata.Status == MetadataEnsureStatus.Failed)
                {
                    InvalidateMutationIndexes(originals, previousOriginals);
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        $"metadata could not be ensured for adopted target '{targetPath}': {metadata.Reason}",
                        recoveryPath: targetPath
                    );
                }

                if (metadata.Status == MetadataEnsureStatus.Updated)
                {
                    if (!preserveProtectedOriginalsOnVerifiedSuccess)
                    {
                        InvalidateMutationIndexes(originals, previousOriginals);
                    }

                    return UpscaledFileReconciliationResult.Success(
                        targetPath,
                        $"adopted verified target '{targetPath}' and updated metadata"
                    );
                }

                return UpscaledFileReconciliationResult.AlreadySatisfied(
                    targetPath,
                    $"adopted verified target '{targetPath}' whose metadata already matches"
                );
            }

            if (!targetExists)
            {
                // Normal case: bring the source metadata forward before moving it. A corrupt/unreadable
                // source archive must not prevent the move itself, but the failed metadata is still
                // reported as needing recovery rather than success.
                MetadataEnsureResult metadata = await EnsureSeriesMetadataUnderLeaseAsync(
                    metadataHandling,
                    logger,
                    sourcePath,
                    expectedSeries,
                    originals,
                    ownerChapterId,
                    cancellationToken,
                    libraryRoots,
                    effectiveBatch
                );

                targetDirectory = Path.GetDirectoryName(targetPath);
                // The directory creation is the first library write when the target directory is
                // missing: mark the held batch before CreateDirectory so the mutation version is
                // published while the library gate is held even if the subsequent move fails.
                createdTargetDirectory = EnsureTargetDirectory(fileSystem, targetPath, logger, () =>
                    effectiveBatch.MarkMutationStarting()
                );

                string? moveLibraryRoot = null;
                if (
                    upscaledRoot is not null
                    && ArchiveFileSafety.IsStrictlyUnderDirectory(sourcePath, upscaledRoot)
                    && ArchiveFileSafety.IsStrictlyUnderDirectory(targetPath, upscaledRoot)
                )
                {
                    moveLibraryRoot = upscaledRoot;
                }
                else if (
                    sourceRoot is not null
                    && ArchiveFileSafety.IsStrictlyUnderDirectory(sourcePath, sourceRoot)
                    && ArchiveFileSafety.IsStrictlyUnderDirectory(targetPath, sourceRoot)
                )
                {
                    moveLibraryRoot = sourceRoot;
                }

                if (moveLibraryRoot is not null)
                {
                    // The boundary-held move acquires the chapter path gate exclusively, so release
                    // the helper's analysis lease first; the library mutation batch stays held and the
                    // boundary re-evaluates both paths under its own chapter gate.
                    chapterLease.Dispose();
                    chapterLease = null;

                    ArchiveDecision moveDecision =
                        await ArchiveMutationBoundary.MoveFileWithHeldLibraryGateAsync(
                            effectiveBatch,
                            fileSystem,
                            sourcePath,
                            targetPath,
                            moveLibraryRoot,
                            logger,
                            originals,
                            ownerChapterId,
                            operationTargetsOwnOriginal: false,
                            cancellationToken,
                            sourceProtection: ArchiveMutationProtectionMode.Distinct,
                            targetProtection: ArchiveMutationProtectionMode.Distinct,
                            invalidateProtectedOriginals: true,
                            preserveProtectedOriginalsOnVerifiedSuccess: preserveProtectedOriginalsOnVerifiedSuccess
                        );

                    if (moveDecision.Action != ArchiveMutationDecision.Proceed)
                    {
                        InvalidateMutationIndexes(originals, previousOriginals);
                        CleanupCreatedTargetDirectory(
                            targetDirectory,
                            createdTargetDirectory,
                            logger,
                            libraryRoots,
                            effectiveBatch.MarkMutationStarting
                        );
                        // Preserve the helper's existing recovery outcome for a failed move:
                        // surface the boundary's refusal/preserve reason through the outer handler
                        // so it is reported as NeedsRecovery with the move failure attached.
                        throw new IOException(
                            moveDecision.Reason ?? "the move could not be completed"
                        );
                    }

                    if (!preserveProtectedOriginalsOnVerifiedSuccess)
                    {
                        InvalidateMutationIndexes(originals, previousOriginals);
                    }
                }
                else
                {
                    // Cross-library relocation: the single-root boundary cannot cover source and
                    // target roots at once, so perform the verified exclusive move under the held
                    // library session, chapter gate and permit.
                    bool sourceAfterMove;
                    bool targetAfterMove;
                    try
                    {
                        effectiveBatch.MarkMutationStarting();
                        fileSystem.Move(sourcePath, targetPath, overwrite: false);
                        targetAfterMove = FileExists(fileSystem, targetPath);
                        sourceAfterMove = FileExists(fileSystem, sourcePath);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        sourceAfterMove = FileExists(fileSystem, sourcePath);
                        targetAfterMove = FileExists(fileSystem, targetPath);
                        if (sourceAfterMove && !targetAfterMove)
                        {
                            CleanupCreatedTargetDirectory(
                                targetDirectory,
                                createdTargetDirectory,
                                logger,
                                libraryRoots,
                                effectiveBatch.MarkMutationStarting
                            );
                            InvalidateMutationIndexes(originals, previousOriginals);
                            return UpscaledFileReconciliationResult.Refused(
                                $"could not move '{sourcePath}' to '{targetPath}': {ex.Message}"
                            );
                        }

                        InvalidateMutationIndexes(originals, previousOriginals);
                        return UpscaledFileReconciliationResult.NeedsRecovery(
                            $"moving '{sourcePath}' to '{targetPath}' failed with ambiguous file state (source exists: {sourceAfterMove}, target exists: {targetAfterMove}): {ex.Message}",
                            recoveryPath: targetAfterMove ? targetPath : sourcePath
                        );
                    }

                    if (!targetAfterMove || sourceAfterMove)
                    {
                        InvalidateMutationIndexes(originals, previousOriginals);
                        return UpscaledFileReconciliationResult.NeedsRecovery(
                            $"moving '{sourcePath}' to '{targetPath}' could not be verified (source exists: {sourceAfterMove}, target exists: {targetAfterMove})",
                            recoveryPath: targetAfterMove ? targetPath : sourcePath
                        );
                    }

                    if (!preserveProtectedOriginalsOnVerifiedSuccess)
                    {
                        InvalidateMutationIndexes(originals, previousOriginals);
                    }
                }

                bool targetAfter = FileExists(fileSystem, targetPath);
                bool sourceAfter = FileExists(fileSystem, sourcePath);
                if (!targetAfter || sourceAfter)
                {
                    InvalidateMutationIndexes(originals, previousOriginals);
                    string stateReason =
                        $"moving '{sourcePath}' to '{targetPath}' could not be verified (source exists: {sourceAfter}, target exists: {targetAfter})";
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        stateReason,
                        recoveryPath: targetAfter ? targetPath : sourcePath
                    );
                }

                CleanupEmptySourceDirectory(
                    chapter,
                    sourcePath,
                    logger,
                    effectiveBatch,
                    libraryRoots
                );
                if (metadata.Status == MetadataEnsureStatus.Failed)
                {
                    InvalidateMutationIndexes(originals, previousOriginals);
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        $"metadata failed for '{sourcePath}' before moving it to '{targetPath}': {metadata.Reason}",
                        recoveryPath: targetPath
                    );
                }

                return UpscaledFileReconciliationResult.Success(
                    targetPath,
                    $"moved '{sourcePath}' to '{targetPath}'"
                );
            }

            // Both files exist and the paths differ. Only a byte-for-byte identical duplicate may be
            // removed: page-name equality does not prove the bytes (or upscaler profile) match, and an
            // unreadable/locked target must never be treated as safe to replace.
            if (!FilesAreByteIdentical(sourcePath, targetPath))
            {
                logger.LogWarning(
                    "Upscaled chapter source {SourcePath} and existing target {TargetPath} both exist but are not byte-identical (or could not be read to verify identity). Refusing to overwrite or delete either file. Leaving both files untouched for integrity recovery.",
                    sourcePath,
                    targetPath
                );
                InvalidateMutationIndexes(originals, previousOriginals);
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    $"source '{sourcePath}' and existing target '{targetPath}' both exist but are not byte-identical (or could not be read to verify identity); preserving both"
                );
            }

            // TryDeleteDuplicateFile always invalidates the snapshot it is handed after a
            // verified deletion. When a caller asked to preserve the working snapshot on
            // verified success, hand the delete an independent O(1) clone at the same version
            // baseline so the working instance remains current for the following metadata ensure.
            // Otherwise capture the post-delete replacement clone now, while the working snapshot
            // is still current, so the refresh below swaps in a non-stale instance without a
            // full entry rebuild (a clone taken after the boundary's invalidation would inherit
            // the stale flag).
            OriginalArchiveIndex deleteOriginals;
            OriginalArchiveIndex? postDeleteReplacement = null;
            if (preserveProtectedOriginalsOnVerifiedSuccess)
            {
                deleteOriginals = originals.Clone();
            }
            else
            {
                deleteOriginals = originals;
                postDeleteReplacement = originals.Clone();
            }
            string duplicateRoot = upscaledRoot ?? sourceRoot ?? libraryRoots[0];
            if (
                !ArchiveMutationBoundary.TryDeleteDuplicateFile(
                    sourcePath,
                    targetPath,
                    logger,
                    protectedOriginals: deleteOriginals,
                    ownerChapterId: ownerChapterId,
                    operationTargetsOwnOriginal: false,
                    cancellationToken: cancellationToken,
                    preservedTargetTargetsOwnOriginal: false,
                    fileSystem: fileSystem,
                    libraryRoot: duplicateRoot,
                    freshOriginalsLoader: null,
                    heldLibraryBatch: effectiveBatch
                )
            )
            {
                // Same physical file through an alias, or the duplicate could not be removed:
                // preserve both and let callers schedule recovery instead of claiming a move.
                // Metadata on the target is not touched until the duplicate is gone.
                InvalidateMutationIndexes(originals, previousOriginals);
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    $"source '{sourcePath}' is a byte-identical duplicate of target '{targetPath}' but could not be deleted; preserving both",
                    recoveryPath: targetPath
                );
            }

            // The verified duplicate deletion only removed a protected-distinct upscaled path; the
            // library's original archive entries are unchanged, so refresh the snapshot from the
            // verified entries at the same version baseline under the still-held mutation batch.
            // A caller that opted to preserve the snapshot on verified success keeps the same
            // index instance instead.
            if (!preserveProtectedOriginalsOnVerifiedSuccess)
            {
                InvalidateMutationIndexes(originals, previousOriginals);
                originals = postDeleteReplacement!;
                previousOriginals = null;
            }

            CleanupEmptySourceDirectory(chapter, sourcePath, logger, effectiveBatch, libraryRoots);
            MetadataEnsureResult targetMetadata = await EnsureSeriesMetadataUnderLeaseAsync(
                metadataHandling,
                logger,
                targetPath,
                expectedSeries,
                originals,
                ownerChapterId,
                cancellationToken,
                libraryRoots,
                effectiveBatch
            );
            if (
                targetMetadata.Status == MetadataEnsureStatus.Failed
                || !preserveProtectedOriginalsOnVerifiedSuccess
            )
            {
                InvalidateMutationIndexes(originals, previousOriginals);
            }

            if (targetMetadata.Status == MetadataEnsureStatus.Failed)
            {
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    $"removed duplicate source '{sourcePath}' but metadata could not be ensured for target '{targetPath}': {targetMetadata.Reason}",
                    recoveryPath: targetPath
                );
            }

            return UpscaledFileReconciliationResult.Success(
                targetPath,
                $"kept target '{targetPath}' and removed byte-identical duplicate source '{sourcePath}'"
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            InvalidateMutationIndexes(originals, previousOriginals);
            string reason =
                $"Moving upscaled chapter file '{sourcePath}' to '{targetPath}' failed unexpectedly: {ex.Message}";
            logger.LogWarning(
                ex,
                "Upscaled chapter source {SourcePath} target {TargetPath} was not reconciled: {Reason}. Preserving all files for integrity recovery.",
                sourcePath,
                targetPath,
                reason
            );
            return UpscaledFileReconciliationResult.NeedsRecovery(
                reason,
                recoveryPath: FileExists(fileSystem, targetPath) ? targetPath : sourcePath
            );
        }
        finally
        {
            // If this call created the target directory, remove it again when it is still empty
            // (refusal, failure, or cancellation after creation). A pre-existing directory is never
            // touched and a directory holding a created/preserved archive is non-empty so kept.
            CleanupCreatedTargetDirectory(
                targetDirectory,
                createdTargetDirectory,
                logger,
                libraryRoots,
                markTargetDirectoryCleanup
            );
            chapterLease?.Dispose();
            if (ownedSession is not null)
            {
                await ownedSession.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Reconciles a just-committed upscaled output with the chapter's current row, following a
    /// rename that may commit before, during, or after assembly. Each iteration reloads the chapter
    /// and recomputes the canonical path/title, moves the output there through the structured
    /// reconciliation helper when needed, ensures <c>Series</c> under the alias-aware gate when the
    /// output is already at the canonical spelling, and reloads again to confirm the row did not
    /// change underneath it. A conflicting target (differing bytes), failed metadata, missing
    /// canonical output or unconverged row is reported as non-satisfied with every file preserved, so
    /// callers never mark the chapter upscaled on an unverified result.
    /// </summary>
    public static async Task<UpscaledFileReconciliationResult> ReconcileCommittedUpscaledOutputAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string committedOutputPath,
        Func<CancellationToken, Task> reloadContextAsync,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? ownedSeriesTitles = null,
        OriginalArchiveIndex? protectedOriginals = null,
        Func<CancellationToken, Task<OriginalArchiveIndex>>? reloadProtectedOriginalsAsync = null,
        string? sourceLibraryRootOverride = null,
        LibraryMutationBatch? heldLibraryBatch = null
    )
    {
        const int maxConvergenceAttempts = 4;
        string currentOutputPath = committedOutputPath;
        bool anyMutation = false;
        OriginalArchiveIndex? heldIndex = protectedOriginals;

        for (int attempt = 0; attempt < maxConvergenceAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LibraryMutationSession? ownedSession = null;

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
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        $"{reason} (output: '{currentOutputPath}')"
                    );
                }

                string[] libraryRoots = BuildLibraryRoots(
                    chapter.Manga?.Library?.NotUpscaledLibraryPath,
                    chapter.Manga?.Library?.UpscaledLibraryPath,
                    sourceLibraryRootOverride
                );
                if (libraryRoots.Length == 0)
                {
                    const string rootReason =
                        "The chapter has no configured library root to synchronise a library mutation for.";
                    logger.LogWarning(
                        "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                        chapter.Id,
                        rootReason
                    );
                    return UpscaledFileReconciliationResult.Refused(
                        $"{rootReason} (output: '{currentOutputPath}')"
                    );
                }

                OriginalArchiveIndex? previousProtectedOriginals = protectedOriginals;
                OriginalArchiveIndex originals;
                LibraryMutationBatch sessionBatch;
                if (heldLibraryBatch is not null)
                {
                    if (!heldLibraryBatch.CoversAll(libraryRoots))
                    {
                        string reason =
                            $"the held library mutation batch does not cover the chapter's library root(s) while reconciling committed output '{currentOutputPath}'";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                            chapter.Id,
                            reason
                        );
                        return UpscaledFileReconciliationResult.Refused(reason);
                    }

                    if (
                        attempt > 0
                        && !LibraryMutationValidation.TryValidateVersionedSnapshot(
                            heldIndex,
                            libraryRoots,
                            heldLibraryBatch,
                            out string? staleHeldIndexReason
                        )
                    )
                    {
                        if (reloadProtectedOriginalsAsync is null)
                        {
                            string reason =
                                $"the protected original archive index became stale while reconciling committed output '{currentOutputPath}' and no reloader was supplied: {staleHeldIndexReason}";
                            logger.LogWarning(
                                "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                                chapter.Id,
                                reason
                            );
                            return UpscaledFileReconciliationResult.NeedsRecovery(reason);
                        }

                        OriginalArchiveIndex? reloaded =
                            await ReloadProtectedOriginalsForHeldBatchAsync(
                                reloadProtectedOriginalsAsync,
                                logger,
                                cancellationToken
                            );
                        string? reloadFailure =
                            reloaded is null ? "the reloader returned no task or null"
                            : LibraryMutationValidation.TryValidateVersionedSnapshot(
                                reloaded,
                                libraryRoots,
                                heldLibraryBatch,
                                out string? reloadedReason
                            )
                                ? null
                            : reloadedReason;
                        if (reloadFailure is not null)
                        {
                            string reason =
                                $"the protected original archive index could not be reloaded and validated under the held library mutation batch while reconciling committed output '{currentOutputPath}': {reloadFailure}";
                            logger.LogWarning(
                                "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                                chapter.Id,
                                reason
                            );
                            return UpscaledFileReconciliationResult.NeedsRecovery(reason);
                        }

                        heldIndex = reloaded;
                    }

                    if (
                        !LibraryMutationValidation.TryValidateVersionedSnapshot(
                            heldIndex,
                            libraryRoots,
                            heldLibraryBatch,
                            out string? heldIndexReason
                        )
                    )
                    {
                        string reason =
                            $"the protected original archive index cannot authorize reconciliation of committed output '{currentOutputPath}' under the held library mutation batch: {heldIndexReason}";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                            chapter.Id,
                            reason
                        );
                        return UpscaledFileReconciliationResult.Refused(reason);
                    }

                    originals = heldIndex!;
                    sessionBatch = heldLibraryBatch;
                }
                else
                {
                    FreshOriginalArchiveIndexLoader? freshLoader = reloadProtectedOriginalsAsync
                        is null
                        ? null
                        : token => reloadProtectedOriginalsAsync(token);
                    ownedSession = await LibraryMutationSession.TryAcquireAsync(
                        libraryRoots,
                        protectedOriginals,
                        freshLoader,
                        logger,
                        cancellationToken,
                        reuseValidatedSnapshot: true
                    );
                    if (ownedSession is null)
                    {
                        string reason =
                            $"the committed output at '{currentOutputPath}' cannot be reconciled without a current versioned original archive index loaded under the library mutation gate";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                            chapter.Id,
                            reason
                        );
                        return UpscaledFileReconciliationResult.Refused(reason);
                    }

                    originals = ownedSession.Index;
                    sessionBatch = ownedSession.Batch;
                }

                ArchiveDecision currentDecision = originals.Evaluate(
                    currentOutputPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                ArchiveDecision canonicalDecision =
                    currentDecision.Action == ArchiveMutationDecision.Proceed
                        ? originals.Evaluate(
                            canonicalPath,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            logger
                        )
                        : currentDecision;
                if (
                    currentDecision.Action != ArchiveMutationDecision.Proceed
                    || canonicalDecision.Action != ArchiveMutationDecision.Proceed
                )
                {
                    string refusalReason =
                        currentDecision.Action != ArchiveMutationDecision.Proceed
                            ? currentDecision.Reason
                            : canonicalDecision.Reason;
                    string reason =
                        $"The committed output '{currentOutputPath}' or canonical path '{canonicalPath}' is not verified as physically distinct from the chapter's original archive: {refusalReason}.";
                    logger.LogWarning(
                        "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                        chapter.Id,
                        reason
                    );
                    return UpscaledFileReconciliationResult.Refused(reason);
                }

                // Exact spelling comparison keeps alias moves on the structured refusal/recovery
                // path below instead of treating two spellings that resolve to one physical file as
                // already canonical.
                if (!ArchiveFileSafety.PathsAreExactlyEqual(currentOutputPath, canonicalPath))
                {
                    UpscaledFileReconciliationResult moveResult =
                        await MoveUpscaledFileWithReconciliationAsync(
                            fileSystem,
                            metadataHandling,
                            logger,
                            chapter,
                            currentOutputPath,
                            canonicalPath,
                            seriesTitle,
                            cancellationToken,
                            ownedSeriesTitles,
                            originals,
                            sourceLibraryRootOverride,
                            heldLibraryBatch: sessionBatch,
                            freshOriginalsLoader: null
                        );

                    if (!moveResult.IsSatisfied)
                    {
                        string reason =
                            $"The committed output at '{currentOutputPath}' could not be moved to '{canonicalPath}': {moveResult.Reason}";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                            chapter.Id,
                            reason
                        );
                        return moveResult.Status == UpscaledReconciliationStatus.Refused
                            ? UpscaledFileReconciliationResult.Refused(
                                reason,
                                moveResult.RecoveryPath
                            )
                            : UpscaledFileReconciliationResult.NeedsRecovery(
                                reason,
                                moveResult.RecoveryPath
                            );
                    }

                    if (moveResult.Status == UpscaledReconciliationStatus.Success)
                    {
                        anyMutation = true;
                        InvalidateMutationIndexes(
                            originals,
                            previousProtectedOriginals is not null
                            && !ReferenceEquals(previousProtectedOriginals, originals)
                                ? previousProtectedOriginals
                                : null
                        );
                    }

                    currentOutputPath = moveResult.FinalPath ?? canonicalPath;

                    // Re-read the row after moving/writing: a rename that committed while we worked
                    // makes the path/title we just used stale, so the loop has to converge on the
                    // newest values.
                    await reloadContextAsync(cancellationToken);

                    string? refreshedCanonicalPath = chapter.UpscaledFullPath;
                    string? refreshedSeriesTitle = chapter.Manga?.PrimaryTitle;
                    if (
                        refreshedCanonicalPath is null
                        || string.IsNullOrEmpty(refreshedSeriesTitle)
                    )
                    {
                        string reason =
                            "The chapter row lost its upscaled path or series title during reconciliation.";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                            chapter.Id,
                            reason
                        );
                        return UpscaledFileReconciliationResult.NeedsRecovery(
                            $"{reason} (output: '{currentOutputPath}')"
                        );
                    }

                    if (
                        ArchiveFileSafety.PathsAreExactlyEqual(
                            refreshedCanonicalPath,
                            canonicalPath
                        )
                        && string.Equals(
                            refreshedSeriesTitle,
                            seriesTitle,
                            StringComparison.Ordinal
                        )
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
                            // The canonical path holds no archive here, so there is no preserved
                            // artifact to name: report the missing output without a recovery path.
                            return UpscaledFileReconciliationResult.NeedsRecovery(reason);
                        }

                        return anyMutation
                            ? UpscaledFileReconciliationResult.Success(
                                canonicalPath,
                                $"reconciled committed upscaled output at '{canonicalPath}'"
                            )
                            : UpscaledFileReconciliationResult.AlreadySatisfied(
                                canonicalPath,
                                $"committed upscaled output already at '{canonicalPath}' with matching metadata"
                            );
                    }

                    // A rename committed while we worked. Track where our archive actually is so the
                    // next iteration moves it to the new canonical path (or adopts it when the rename
                    // already moved it there).
                    currentOutputPath =
                        !FileExists(fileSystem, canonicalPath)
                        && FileExists(fileSystem, refreshedCanonicalPath)
                            ? refreshedCanonicalPath
                            : canonicalPath;
                    continue;
                }

                // The committed output is already spelled exactly like the canonical path. Take the
                // same exclusive gate + permit the move helper uses so metadata writes cannot race a
                // rename or another writer, re-check original protection under the held gate, then
                // ensure metadata on the canonical path.
                MetadataEnsureResult metadata;
                {
                    IDisposable gate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
                        [currentOutputPath, canonicalPath],
                        cancellationToken
                    );
                    IDisposable permit;
                    try
                    {
                        permit = ArchiveMutationPermit.CreateScope([
                            currentOutputPath,
                            canonicalPath,
                        ]);
                    }
                    catch
                    {
                        gate.Dispose();
                        throw;
                    }

                    using ArchiveMutationLease lease = new(gate, permit);
                    ArchiveDecision currentLocked = originals.Evaluate(
                        currentOutputPath,
                        chapter.Id,
                        operationTargetsOwnOriginal: false,
                        logger
                    );
                    ArchiveDecision canonicalLocked =
                        currentLocked.Action == ArchiveMutationDecision.Proceed
                            ? originals.Evaluate(
                                canonicalPath,
                                chapter.Id,
                                operationTargetsOwnOriginal: false,
                                logger
                            )
                            : currentLocked;
                    if (
                        currentLocked.Action != ArchiveMutationDecision.Proceed
                        || canonicalLocked.Action != ArchiveMutationDecision.Proceed
                    )
                    {
                        string lockedReason =
                            currentLocked.Action != ArchiveMutationDecision.Proceed
                                ? currentLocked.Reason
                                : canonicalLocked.Reason;
                        string reason =
                            $"The committed output '{currentOutputPath}' or canonical path '{canonicalPath}' was refused after acquiring its gate: {lockedReason}.";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                            chapter.Id,
                            reason
                        );
                        return UpscaledFileReconciliationResult.Refused(reason);
                    }

                    // Check under the held gate so a concurrent delete cannot slip in between: the
                    // boundary's readable-archive probe would otherwise fail first with an opaque
                    // "missing or unreadable" reason instead of the explicit missing-output one.
                    if (!FileExists(fileSystem, canonicalPath))
                    {
                        string reason =
                            $"The committed upscaled output is missing at the chapter's canonical path '{canonicalPath}'.";
                        logger.LogWarning(
                            "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                            chapter.Id,
                            reason
                        );
                        // The canonical path holds no archive here, so there is no preserved
                        // artifact to name: report the missing output without a recovery path.
                        return UpscaledFileReconciliationResult.NeedsRecovery(reason);
                    }

                    metadata = await ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
                        metadataHandling,
                        logger,
                        canonicalPath,
                        seriesTitle,
                        cancellationToken,
                        protectedOriginals: originals,
                        ownerChapterId: chapter.Id,
                        operationTargetsOwnOriginal: false,
                        freshOriginalsLoader: null,
                        libraryRoots: libraryRoots,
                        heldLibraryMutationBatch: sessionBatch
                    );
                }

                if (metadata.Status == MetadataEnsureStatus.Failed)
                {
                    string reason =
                        $"The committed upscaled output at '{canonicalPath}' could not have its metadata ensured: {metadata.Reason}";
                    logger.LogWarning(
                        "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason} Leaving all files untouched for integrity recovery.",
                        chapter.Id,
                        reason
                    );
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        reason,
                        recoveryPath: canonicalPath
                    );
                }

                if (metadata.Status == MetadataEnsureStatus.Updated)
                {
                    anyMutation = true;
                    InvalidateMutationIndexes(
                        originals,
                        previousProtectedOriginals is not null
                        && !ReferenceEquals(previousProtectedOriginals, originals)
                            ? previousProtectedOriginals
                            : null
                    );
                }

                // Re-read the row after writing: a rename that committed while we worked makes the
                // path/title we just used stale, so the loop has to converge on the newest values.
                await reloadContextAsync(cancellationToken);

                string? refreshedCanonicalPathAfterMetadata = chapter.UpscaledFullPath;
                string? refreshedSeriesTitleAfterMetadata = chapter.Manga?.PrimaryTitle;
                if (
                    refreshedCanonicalPathAfterMetadata is null
                    || string.IsNullOrEmpty(refreshedSeriesTitleAfterMetadata)
                )
                {
                    string reason =
                        "The chapter row lost its upscaled path or series title during reconciliation.";
                    logger.LogWarning(
                        "Committed upscaled output for chapter {ChapterId} was not reconciled: {Reason}",
                        chapter.Id,
                        reason
                    );
                    return UpscaledFileReconciliationResult.NeedsRecovery(
                        $"{reason} (output: '{currentOutputPath}')"
                    );
                }

                if (
                    ArchiveFileSafety.PathsAreExactlyEqual(
                        refreshedCanonicalPathAfterMetadata,
                        canonicalPath
                    )
                    && string.Equals(
                        refreshedSeriesTitleAfterMetadata,
                        seriesTitle,
                        StringComparison.Ordinal
                    )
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
                        // The canonical path holds no archive here, so there is no preserved
                        // artifact to name: report the missing output without a recovery path.
                        return UpscaledFileReconciliationResult.NeedsRecovery(reason);
                    }

                    return anyMutation
                        ? UpscaledFileReconciliationResult.Success(
                            canonicalPath,
                            $"reconciled committed upscaled output at '{canonicalPath}'"
                        )
                        : UpscaledFileReconciliationResult.AlreadySatisfied(
                            canonicalPath,
                            $"committed upscaled output already at '{canonicalPath}' with matching metadata"
                        );
                }

                // A rename committed while the metadata was being written. Track where our archive
                // actually is so the next iteration moves it to the new canonical path (or adopts it
                // when the rename already moved it there).
                currentOutputPath =
                    !FileExists(fileSystem, canonicalPath)
                    && FileExists(fileSystem, refreshedCanonicalPathAfterMetadata)
                        ? refreshedCanonicalPathAfterMetadata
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
                return UpscaledFileReconciliationResult.NeedsRecovery(
                    $"{reason} (output: '{currentOutputPath}')"
                );
            }
            finally
            {
                if (ownedSession is not null)
                {
                    await ownedSession.DisposeAsync();
                }
            }
        }

        string exhaustedReason =
            $"The chapter's title/path kept changing while reconciling the committed upscaled output (output: '{currentOutputPath}').";
        logger.LogWarning(
            "Committed upscaled output for chapter {ChapterId} was not reconciled after {Attempts} attempts: {Reason} Preserving all files for integrity recovery.",
            chapter.Id,
            maxConvergenceAttempts,
            exhaustedReason
        );
        return UpscaledFileReconciliationResult.NeedsRecovery(exhaustedReason);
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

    /// <summary>
    /// Strongly verifies that the existing upscaled archive at <paramref name="targetPath" /> can
    /// be adopted as <paramref name="chapter" />'s upscaled archive: expected canonical path,
    /// metadata (series, title, number), a valid recognized <c>upscaler.json</c> profile marker,
    /// page stems matching the original archive, target ownership/protected-original distinctness,
    /// and a strict structural page check over the target archive (bounded streamed ZIP
    /// central-directory CRC32 over every supported image entry; the extension selects which
    /// entries are pages, each page's format is sniffed from its leading content header and
    /// validated for that recognized container framing: non-empty, completely readable within the
    /// shared entry/archive size bounds, CRC32 matching, and structurally valid for the sniffed
    /// format; non-image entries are skipped and at least one supported image page must exist).
    /// This is not a codec/image decode or semantic
    /// pixel validation: a structurally framed payload whose ZIP CRC32 matches can still pass
    /// when its inner codec data is corrupt. Cheap metadata and profile-marker checks run before
    /// page stems and the streamed structural/CRC validation; <paramref name="cancellationToken" />
    /// is observed throughout and cancellation propagates as
    /// <see cref="OperationCanceledException"/>. Any failure preserves the target and returns
    /// the precise reason.
    /// </summary>
    internal static async Task<(bool Verified, string? Reason)> TryVerifyAdoptableTargetAsync(
        IFileSystem fileSystem,
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        Chapter chapter,
        string sourcePath,
        string targetPath,
        string expectedSeries,
        IReadOnlyCollection<string>? ownedSeriesTitles,
        CancellationToken cancellationToken,
        OriginalArchiveIndex? protectedOriginals = null,
        string? originalArchivePathOverride = null,
        bool suppressFailureWarning = false,
        Func<CancellationToken, Task<ArchiveDecision>>? targetProtectionEvaluator = null
    )
    {
        string? failureReason = null;
        void Refuse(string reason, Exception? exception = null)
        {
            failureReason = reason;
            if (suppressFailureWarning)
            {
                // Callers that run this verification as a precondition of their own guarded
                // operation report the propagated reason themselves; only the per-refusal warning
                // is suppressed, never the reason.
                return;
            }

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
            cancellationToken.ThrowIfCancellationRequested();
            Library? library = chapter.Manga?.Library;
            string? upscaledRoot = library?.UpscaledLibraryPath;
            if (chapter.Manga is null || library is null || string.IsNullOrWhiteSpace(upscaledRoot))
            {
                Refuse("the chapter has no non-empty upscaled library root");
                return (false, failureReason);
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
                return (false, failureReason);
            }

            if (
                !ArchiveFileSafety.IsProvenSameEntry(targetPath, currentExpected)
                && !ArchiveFileSafety.IsProvenSameEntry(targetPath, canonicalExpected)
            )
            {
                Refuse(
                    $"the target is not at the chapter's expected upscaled path ('{currentExpected}' or '{canonicalExpected}')"
                );
                return (false, failureReason);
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
                return (false, failureReason);
            }

            if (!IsPathStrictlyUnderRoot(targetPath, upscaledRoot))
            {
                Refuse($"the target is not inside the upscaled library root '{upscaledRoot}'");
                return (false, failureReason);
            }

            if (targetProtectionEvaluator is not null)
            {
                ArchiveDecision evaluatedDecision = await targetProtectionEvaluator(
                    cancellationToken
                );
                if (evaluatedDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    Refuse(
                        $"the target is not verified as distinct from every protected original archive: {evaluatedDecision.Reason}"
                    );
                    return (false, failureReason);
                }
            }
            else if (protectedOriginals is not null)
            {
                ArchiveDecision targetOriginalsDecision = protectedOriginals.Evaluate(
                    targetPath,
                    chapter.Id,
                    operationTargetsOwnOriginal: false,
                    logger
                );
                if (targetOriginalsDecision.Action != ArchiveMutationDecision.Proceed)
                {
                    Refuse(
                        $"the target is not verified as distinct from every protected original archive: {targetOriginalsDecision.Reason}"
                    );
                    return (false, failureReason);
                }
            }

            string? originalPath =
                !string.IsNullOrWhiteSpace(originalArchivePathOverride)
                && FileExists(fileSystem, originalArchivePathOverride)
                    ? originalArchivePathOverride
                    : TryGetOriginalPath(chapter);
            if (string.IsNullOrWhiteSpace(originalPath) || !FileExists(fileSystem, originalPath))
            {
                Refuse("the original archive is missing");
                return (false, failureReason);
            }

            if (
                ArchiveFileSafety.ClassifyPathIdentity(originalPath, targetPath)
                != PathIdentity.Different
            )
            {
                Refuse(
                    $"the original archive '{originalPath}' is the same path/physical file as the target or its identity could not be verified as distinct"
                );
                return (false, failureReason);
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
                return (false, failureReason);
            }

            if (!originalRead.HasComicInfo)
            {
                Refuse("the original archive has no ComicInfo.xml metadata");
                return (false, failureReason);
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
                return (false, failureReason);
            }

            if (!targetRead.HasComicInfo)
            {
                Refuse("the target archive has no ComicInfo.xml metadata");
                return (false, failureReason);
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
                return (false, failureReason);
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
                return (false, failureReason);
            }

            HashSet<string> ownedSeries = BuildOwnedSeriesTitles(chapter, ownedSeriesTitles);
            string targetSeries = targetRead.Metadata.Series;
            if (string.IsNullOrWhiteSpace(targetSeries) || !ownedSeries.Contains(targetSeries))
            {
                Refuse(
                    $"the target archive's series '{targetSeries}' is empty or not owned by this manga"
                );
                return (false, failureReason);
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
                return (false, failureReason);
            }

            if (!TryNormalizeChapterNumber(targetRead.Metadata.Number, out decimal targetNumber))
            {
                Refuse(
                    $"the target archive chapter number '{targetRead.Metadata.Number}' is missing or not a valid number"
                );
                return (false, failureReason);
            }

            if (targetNumber != expectedNumber)
            {
                Refuse(
                    $"the target archive chapter number '{targetRead.Metadata.Number}' does not match expected number '{expectedNumber.ToString(CultureInfo.InvariantCulture)}'"
                );
                return (false, failureReason);
            }

            // Cheap checks first: the profile marker is a small metadata entry, while page-stem
            // enumeration and strict structural/CRC validation decompress every image entry.
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadUpscalerProfileMarker(targetPath, out _, out string markerFailure))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Refuse(
                    $"the target archive has no valid recognized upscaler.json marker: {markerFailure}"
                );
                return (false, failureReason);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (
                !TryReadArchivePageStems(
                    targetPath,
                    out List<string> targetPages,
                    out string targetPageFailure
                )
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                Refuse($"the target archive page structure is invalid: {targetPageFailure}");
                return (false, failureReason);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (
                !TryReadArchivePageStems(
                    originalPath,
                    out List<string> originalPages,
                    out string originalPageFailure
                )
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                Refuse(
                    $"the original archive page structure could not be verified: {originalPageFailure}"
                );
                return (false, failureReason);
            }

            if (!targetPages.SequenceEqual(originalPages, StringComparer.Ordinal))
            {
                Refuse(
                    "the target archive's page stems do not match the original archive's page stems"
                );
                return (false, failureReason);
            }

            // Page stems alone do not prove the target holds structurally usable image bytes: a
            // valid ComicInfo/upscaler.json archive with empty, unreadable, truncated-stream,
            // CRC32-mismatched, unrecognized-magic, malformed-framing or oversized page entries
            // must fail closed and never authorize adopting the target (or deleting a source in
            // callers that treat verification as permission to clean up). The strict check
            // streams every supported image entry, verifies its container/frame structure and
            // central-directory CRC32 within the shared size bounds, and honors cancellation.
            // It does not decode image data or validate pixels, so a corrupt inner codec payload
            // with valid framing and a matching CRC32 can pass; deletion safety rests on this
            // check combined with target metadata/ownership, the expected canonical path, page
            // stems, size bounds, and distinctness from the preserved original archive.
            cancellationToken.ThrowIfCancellationRequested();
            if (
                !ChapterArchiveValidator.TryValidateAllUsablePages(
                    targetPath,
                    cancellationToken,
                    out string pagePayloadFailure
                )
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                Refuse($"the target archive has unusable pages: {pagePayloadFailure}");
                return (false, failureReason);
            }

            return (true, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Refuse("verification threw an unexpected error", ex);
            return (false, failureReason);
        }
    }

    private static HashSet<string> BuildOwnedSeriesTitles(
        Chapter chapter,
        IReadOnlyCollection<string>? ownedSeriesTitles
    ) => MangaOwnership.BuildOwnedSeriesTitles(chapter, ownedSeriesTitles);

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

    private static bool IsPathStrictlyUnderRoot(string path, string root) =>
        ArchiveFileSafety.IsStrictlyUnderDirectory(path, root);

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

    /// <summary>
    ///     Reads an archive's <c>upscaler.json</c> as a legacy five-field profile root, enforcing
    ///     the same root rules the marker reader applies (exactly one entry, non-empty name,
    ///     defined method/format, positive scaling factor, non-negative quality). Internal for
    ///     direct seam tests of the legacy root rules; production callers go through the
    ///     reconciliation flow.
    /// </summary>
    internal static bool TryReadUpscalerProfileMarker(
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
    ///     Compares two files byte-for-byte through <see cref="ArchiveFileSafety"/>; read errors report
    ///     false so deletions are never based on unreadable archives.
    /// </summary>
    public static bool FilesAreByteIdentical(string leftPath, string rightPath) =>
        ArchiveFileSafety.FilesAreByteIdentical(leftPath, rightPath);

    private static bool FileExists(IFileSystem fileSystem, string path) =>
        fileSystem.FileExists(path) || File.Exists(path);

    private static string[] BuildLibraryRoots(params string?[] roots)
    {
        var distinct = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (!PhysicalPathResolver.TryNormalizeFullPath(root, out string normalized))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                distinct.Add(root);
            }
        }

        return distinct.ToArray();
    }

    private sealed record MutationIndexResolution(
        LibraryMutationBatch Batch,
        OriginalArchiveIndex Index,
        OriginalArchiveIndex? PreviousIndex,
        LibraryMutationSession? OwnedSession
    );

    private static async Task<(
        MutationIndexResolution? Resolution,
        string? Refusal
    )> ResolveMutationIndexAsync(
        IReadOnlyCollection<string> libraryRoots,
        OriginalArchiveIndex? protectedOriginals,
        FreshOriginalArchiveIndexLoader? freshOriginalsLoader,
        LibraryMutationBatch? heldLibraryBatch,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (heldLibraryBatch is not null)
        {
            if (!heldLibraryBatch.CoversAll(libraryRoots))
            {
                return (
                    null,
                    "the held library mutation batch does not cover the chapter's library root(s)"
                );
            }

            OriginalArchiveIndex? index = protectedOriginals;
            // A supplied snapshot that already validates under the held batch (complete,
            // non-stale, version-current and root-covering) is exactly as trustworthy as a fresh
            // load: the version baseline proves no completed mutation epoch landed underneath it.
            // Skip the loader in that case so per-chapter flows reuse one validated snapshot
            // instead of rebuilding the full library index per chapter; a stale, incomplete or
            // uncovered supplied snapshot still falls through to the fresh load.
            bool suppliedSnapshotUsable =
                index is not null
                && IsUsableVersionedIndex(index, libraryRoots, out _, heldLibraryBatch);
            if (!suppliedSnapshotUsable && freshOriginalsLoader is not null)
            {
                Task<OriginalArchiveIndex>? loadTask;
                try
                {
                    loadTask = freshOriginalsLoader(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (null, $"the fresh original archive index loader failed: {ex.Message}");
                }

                if (loadTask is null)
                {
                    return (null, "the fresh original archive index loader returned no task");
                }

                try
                {
                    index = await loadTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (null, $"the fresh original archive index loader failed: {ex.Message}");
                }
            }

            if (
                !IsUsableVersionedIndex(
                    index,
                    libraryRoots,
                    out string? heldFailure,
                    heldLibraryBatch
                )
            )
            {
                return (null, heldFailure);
            }

            return (
                new MutationIndexResolution(
                    heldLibraryBatch,
                    index!,
                    protectedOriginals is not null && !ReferenceEquals(protectedOriginals, index)
                        ? protectedOriginals
                        : null,
                    OwnedSession: null
                ),
                null
            );
        }

        if (protectedOriginals is null && freshOriginalsLoader is null)
        {
            return (
                null,
                "a fresh original archive index loader or a current versioned original archive index is required under the library mutation gate"
            );
        }

        // The loader below runs while the session's held library gate is held. A supplied
        // protected snapshot that still validates against the current gate versions (complete,
        // non-stale, version-current and root-covering) is exactly as current as a fresh load, so
        // the session reuses it instead of rebuilding the whole library index per chapter; a
        // stale, incomplete, unversioned, uncovered or invalid supplied snapshot falls through to
        // the fresh loader (fail-closed reuse).
        FreshOriginalArchiveIndexLoader? reusingLoader = freshOriginalsLoader is null
            ? null
            : BuildReusingFreshLoader(protectedOriginals, libraryRoots, freshOriginalsLoader);
        LibraryMutationSession? session = await LibraryMutationSession.TryAcquireAsync(
            libraryRoots,
            protectedOriginals,
            reusingLoader,
            logger,
            cancellationToken
        );
        if (session is null)
        {
            return (
                null,
                "no current versioned original archive index covering the library root(s) could be validated under the library mutation gate"
            );
        }

        return (
            new MutationIndexResolution(
                session.Batch,
                session.Index,
                protectedOriginals is not null
                && !ReferenceEquals(protectedOriginals, session.Index)
                    ? protectedOriginals
                    : null,
                session
            ),
            null
        );
    }

    private static bool IsUsableVersionedIndex(
        OriginalArchiveIndex? index,
        IReadOnlyCollection<string> libraryRoots,
        out string? reason,
        LibraryMutationBatch? knownBatch = null
    ) =>
        LibraryMutationValidation.TryValidateVersionedSnapshot(
            index,
            libraryRoots,
            knownBatch,
            out reason
        );

    /// <summary>
    ///     Wraps <paramref name="freshOriginalsLoader" /> so a caller-supplied protected snapshot
    ///     is reused (zero database loads) whenever it still validates against the current gate
    ///     versions and covers <paramref name="libraryRoots" />, and only otherwise is the full
    ///     library index reloaded. The wrapper runs under the caller's held library mutation gate,
    ///     so a stale snapshot is detected rather than trusted.
    /// </summary>
    private static FreshOriginalArchiveIndexLoader BuildReusingFreshLoader(
        OriginalArchiveIndex? suppliedSnapshot,
        IReadOnlyCollection<string> libraryRoots,
        FreshOriginalArchiveIndexLoader freshOriginalsLoader
    ) =>
        async cancellationToken =>
        {
            if (
                suppliedSnapshot is not null
                && IsUsableVersionedIndex(suppliedSnapshot, libraryRoots, out _)
            )
            {
                return suppliedSnapshot;
            }

            return await freshOriginalsLoader(cancellationToken).ConfigureAwait(false);
        };

    private static void InvalidateMutationIndexes(
        OriginalArchiveIndex? evaluationIndex,
        OriginalArchiveIndex? previousIndex
    )
    {
        evaluationIndex?.Invalidate();
        if (previousIndex is not null && !ReferenceEquals(previousIndex, evaluationIndex))
        {
            previousIndex.Invalidate();
        }
    }

    private static bool EnsureTargetDirectory(
        IFileSystem fileSystem,
        string targetPath,
        ILogger logger,
        Action? beforeCreate = null
    )
    {
        string? targetDirectory = Path.GetDirectoryName(targetPath);
        if (targetDirectory is null || Directory.Exists(targetDirectory))
        {
            return false;
        }

        beforeCreate?.Invoke();
        fileSystem.CreateDirectory(targetDirectory);
        return true;
    }

    private static void CleanupCreatedTargetDirectory(
        string? targetDirectory,
        bool created,
        ILogger logger,
        IReadOnlyCollection<string?> protectedLibraryRoots,
        Action? markMutation = null
    )
    {
        if (!created || string.IsNullOrEmpty(targetDirectory))
        {
            return;
        }

        EmptyDirectoryCleanup.DeleteIfEmpty(
            targetDirectory,
            logger,
            protectedLibraryRoots,
            markMutation
        );
    }

    internal static void CleanupEmptySourceDirectory(
        Chapter chapter,
        string sourcePath,
        ILogger logger,
        LibraryMutationBatch? heldLibraryBatch = null,
        IReadOnlyCollection<string?>? protectedLibraryRoots = null
    )
    {
        string? directory = Path.GetDirectoryName(sourcePath);
        if (directory is null)
        {
            return;
        }

        Library? library = chapter.Manga?.Library;
        IEnumerable<string?> roots = (protectedLibraryRoots ?? Array.Empty<string?>()).Concat(
            library is null
                ? Array.Empty<string?>()
                : new string?[] { library.NotUpscaledLibraryPath, library.UpscaledLibraryPath }
        );
        // The safe cleanup helper walks upward through empty parents (so a nested chapter directory
        // chain is cleaned completely, not just one level), never removes a configured library root
        // (or an alias/ancestor of one), and marks the held batch only after a directory was
        // actually deleted.
        EmptyDirectoryCleanup.DeleteEmptyParents(
            directory,
            logger,
            roots,
            heldLibraryBatch is null ? null : heldLibraryBatch.MarkMutationStarting
        );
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

    private static string? ValidateUnderConfiguredRoot(
        string path,
        string? upscaledRoot,
        string role,
        int chapterId,
        ILogger logger
    )
    {
        if (string.IsNullOrWhiteSpace(upscaledRoot))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            string reason = $"the {role} path '{path}' is not an absolute path";
            logger.LogWarning(
                "Refusing to reconcile upscaled chapter {ChapterId}: {Reason}.",
                chapterId,
                reason
            );
            return reason;
        }

        if (!ArchiveFileSafety.IsStrictlyUnderDirectory(path, upscaledRoot))
        {
            string reason =
                $"the {role} path '{path}' is not strictly inside the upscaled library root '{upscaledRoot}'";
            logger.LogWarning(
                "Refusing to reconcile upscaled chapter {ChapterId}: {Reason}.",
                chapterId,
                reason
            );
            return reason;
        }

        return null;
    }

    /// <summary>
    /// Runs a caller-supplied protected-original index reloader while the caller already holds
    /// the library mutation batch, translating loader failures/null results into a null snapshot
    /// so the reconciliation attempt can fail closed without re-acquiring the library gate.
    /// </summary>
    private static async Task<OriginalArchiveIndex?> ReloadProtectedOriginalsForHeldBatchAsync(
        Func<CancellationToken, Task<OriginalArchiveIndex>> reloader,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        Task<OriginalArchiveIndex>? reloadTask;
        try
        {
            reloadTask = reloader(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Reloading the protected original archive index under the held library mutation batch failed."
            );
            return null;
        }

        if (reloadTask is null)
        {
            logger.LogWarning(
                "Reloading the protected original archive index under the held library mutation batch returned no task."
            );
            return null;
        }

        try
        {
            return await reloadTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Reloading the protected original archive index under the held library mutation batch failed."
            );
            return null;
        }
    }

    /// <summary>
    /// Ensures metadata for a path covered by the caller's already-held gate/permit. Delegates to
    /// <see cref="ArchiveMutationBoundary.EnsureSeriesMetadataAsync" /> with the protected original
    /// index; the boundary's gate acquisition is permit-aware so this cannot deadlock against the
    /// caller's lease.
    /// </summary>
    private static Task<MetadataEnsureResult> EnsureSeriesMetadataUnderLeaseAsync(
        IMetadataHandlingService metadataHandling,
        ILogger logger,
        string filePath,
        string expectedSeries,
        OriginalArchiveIndex protectedOriginals,
        int ownerChapterId,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string> libraryRoots,
        LibraryMutationBatch heldLibraryBatch
    ) =>
        ArchiveMutationBoundary.EnsureSeriesMetadataAsync(
            metadataHandling,
            logger,
            filePath,
            expectedSeries,
            cancellationToken,
            protectedOriginals,
            ownerChapterId,
            operationTargetsOwnOriginal: false,
            freshOriginalsLoader: null,
            libraryRoots: libraryRoots,
            heldLibraryMutationBatch: heldLibraryBatch
        );
}
