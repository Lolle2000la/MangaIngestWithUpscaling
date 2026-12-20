using System.IO.Compression;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.ChapterRecognition;

namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

public partial class LibraryIntegrityChecker
{
    private const string LegacyPartialCleanupOperation = "legacy partial staging cleanup";

    /// <summary>
    /// Emits the deferred preserved warnings for legacy partial staging candidates collected during
    /// a top-level library scan that cannot proceed to guarded cleanup (for example when the root
    /// scan decision refused or could not verify the configured roots).
    /// </summary>
    private void EmitPreservedLegacyPartialWarnings(Library library, LibraryScanCache scanCache)
    {
        foreach (
            LibraryScanCache.DeferredLegacyPartialCandidate candidate in scanCache.ConsumeDeferredLegacyPartialCandidates(
                library
            )
        )
        {
            LogPreservedLegacyPartial(
                candidate,
                "the library scan could not verify its configured roots for guarded cleanup"
            );
        }
    }

    /// <summary>
    /// Conservatively deletes broken legacy <c>.part-&lt;32hex&gt;.cbz</c> chapter staging files
    /// collected by the top-level library scan. Only a regular non-symlink legacy partial whose ZIP
    /// container cannot be opened and whose non-empty-stem canonical <c>{stem}.cbz</c> sibling is a
    /// regular non-symlink chapter archive with usable pages is eligible. Every other candidate is
    /// preserved and warned about once; deletion goes through the guarded mutation epoch and
    /// <see cref="DeleteArchiveWithEpochAsync" /> path.
    /// </summary>
    private async Task<bool> CleanupBrokenLegacyPartialsAsync(
        Library library,
        LibraryScanCache scanCache,
        CancellationToken cancellationToken
    )
    {
        _testSeams.InvokeBeforeLegacyPartialCleanup();
        cancellationToken.ThrowIfCancellationRequested();
        List<LibraryScanCache.DeferredLegacyPartialCandidate> candidates =
            scanCache.ConsumeDeferredLegacyPartialCandidates(library);
        if (candidates.Count == 0)
        {
            return false;
        }

        var eligible = new List<LibraryScanCache.DeferredLegacyPartialCandidate>();
        foreach (
            IGrouping<
                string,
                LibraryScanCache.DeferredLegacyPartialCandidate
            > rootGroup in candidates.GroupBy(
                candidate => candidate.ConfiguredRoot,
                StringComparer.Ordinal
            )
        )
        {
            // Evaluate read-only first so a root containing only preserved candidates never writes
            // a mutation probe marker.
            var rootEligible = new List<LibraryScanCache.DeferredLegacyPartialCandidate>();
            foreach (LibraryScanCache.DeferredLegacyPartialCandidate candidate in rootGroup)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LegacyPartialEvaluation evaluation = EvaluateLegacyPartialCandidate(candidate);
                switch (evaluation.Decision)
                {
                    case LegacyPartialDecision.Eligible:
                        rootEligible.Add(candidate);
                        break;
                    case LegacyPartialDecision.Preserved:
                        LogPreservedLegacyPartial(candidate, evaluation.Reason);
                        break;
                    case LegacyPartialDecision.SkippedVanished:
                        break;
                }
            }

            if (rootEligible.Count == 0)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (
                !await EnsureRootAllowsMutationAsync(
                    library,
                    LegacyPartialCleanupOperation,
                    scanCache,
                    cancellationToken
                )
            )
            {
                foreach (LibraryScanCache.DeferredLegacyPartialCandidate candidate in rootEligible)
                {
                    LogPreservedLegacyPartial(
                        candidate,
                        "the library root policy refused or could not verify mutation"
                    );
                }

                continue;
            }

            eligible.AddRange(rootEligible);
        }

        if (eligible.Count == 0)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        (OriginalArchiveIndex? _, LibraryScanCache.LibraryMutationCommitEpoch? epoch) =
            await EnsureMutationEpochAsync(dbContext, library, scanCache, cancellationToken);
        if (epoch is null)
        {
            foreach (LibraryScanCache.DeferredLegacyPartialCandidate candidate in eligible)
            {
                LogPreservedLegacyPartial(
                    candidate,
                    "a fresh complete original archive index under the library mutation gate is unavailable"
                );
            }

            return false;
        }

        ActivateMutationBatchContext(epoch);
        bool anyDeleted = false;
        try
        {
            for (int index = 0; index < eligible.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                LibraryScanCache.DeferredLegacyPartialCandidate candidate = eligible[index];
                if (epoch.CurrentIndex is null)
                {
                    for (int remaining = index; remaining < eligible.Count; remaining++)
                    {
                        LogPreservedLegacyPartial(
                            eligible[remaining],
                            "the library mutation epoch became unavailable or was poisoned"
                        );
                    }

                    break;
                }

                // Recheck symlink status, canonical usability and partial brokenness immediately
                // before each delete, inside the held mutation epoch.
                LegacyPartialEvaluation recheck = EvaluateLegacyPartialCandidate(candidate);
                if (recheck.Decision == LegacyPartialDecision.SkippedVanished)
                {
                    continue;
                }

                if (recheck.Decision != LegacyPartialDecision.Eligible)
                {
                    LogPreservedLegacyPartial(candidate, recheck.Reason);
                    continue;
                }

                _testSeams.InvokeBeforeLegacyPartialDeletion(candidate.Path);
                cancellationToken.ThrowIfCancellationRequested();

                bool deleted = await DeleteArchiveWithEpochAsync(
                    candidate.Path,
                    candidate.ConfiguredRoot,
                    library,
                    scanCache,
                    epoch,
                    ownerChapterId: 0,
                    operationTargetsOwnOriginal: false,
                    LegacyPartialCleanupOperation,
                    cancellationToken
                );
                if (!deleted)
                {
                    // DeleteArchiveWithEpochAsync already logged a warning containing the current
                    // path and operation; preserve the remaining candidates without further
                    // deletion attempts.
                    for (int remaining = index + 1; remaining < eligible.Count; remaining++)
                    {
                        LogPreservedLegacyPartial(
                            eligible[remaining],
                            "deletion of another legacy partial staging file was refused or failed"
                        );
                    }

                    break;
                }

                anyDeleted = true;
                logger.LogInformation(
                    "Removed broken legacy partial staging file '{LegacyPartialPath}' during {Operation}; its canonical sibling '{CanonicalPath}' in the {RootKind} library root is valid and usable.",
                    candidate.Path,
                    LegacyPartialCleanupOperation,
                    recheck.CanonicalPath,
                    candidate.RootKind
                );
            }
        }
        finally
        {
            await DisposeTransientEpochAsync(epoch);
        }

        return anyDeleted;
    }

    private LegacyPartialEvaluation EvaluateLegacyPartialCandidate(
        LibraryScanCache.DeferredLegacyPartialCandidate candidate
    )
    {
        RegularFileState partialState = InspectRegularFile(candidate.Path);
        if (partialState == RegularFileState.Missing)
        {
            return new LegacyPartialEvaluation(LegacyPartialDecision.SkippedVanished, null, null);
        }

        if (partialState != RegularFileState.Regular)
        {
            return Preserved("it is not a regular file or is a symlink/reparse point");
        }

        string fileName = Path.GetFileName(candidate.Path);
        if (
            !TempSiblingPath.TryGetLegacyPartialCanonicalSiblingName(
                fileName,
                out string canonicalName
            )
        )
        {
            return Preserved(
                "it is not a legacy staging file for a chapter archive (<stem>.part-<32hex>.cbz with a non-empty stem)"
            );
        }

        switch (ClassifyLegacyPartialZip(candidate.Path))
        {
            case LegacyPartialZipState.Missing:
                return new LegacyPartialEvaluation(
                    LegacyPartialDecision.SkippedVanished,
                    null,
                    null
                );
            case LegacyPartialZipState.Openable:
                return Preserved(
                    "its ZIP container opens, so it may still hold recoverable staging data"
                );
            case LegacyPartialZipState.Unreadable:
                return Preserved("its ZIP container could not be inspected");
            case LegacyPartialZipState.Broken:
                break;
        }

        string? directory = Path.GetDirectoryName(candidate.Path);
        if (string.IsNullOrEmpty(directory))
        {
            return Preserved("its parent directory could not be determined");
        }

        string canonicalPath = Path.Combine(directory, canonicalName);
        if (
            !IsStrictlyUnderConfiguredRoot(candidate.Path, candidate.ConfiguredRoot)
            || !IsStrictlyUnderConfiguredRoot(canonicalPath, candidate.ConfiguredRoot)
        )
        {
            return Preserved(
                "it or its canonical sibling is not strictly under the configured library root"
            );
        }

        RegularFileState canonicalState = InspectRegularFile(canonicalPath);
        if (canonicalState != RegularFileState.Regular)
        {
            string canonicalDescription =
                canonicalState == RegularFileState.Missing
                    ? $"the canonical sibling '{canonicalPath}' is missing"
                    : $"the canonical sibling '{canonicalPath}' is not a regular non-symlink file";
            return Preserved(canonicalDescription);
        }

        ChapterArchiveValidationResult validation;
        try
        {
            validation = ChapterArchiveValidator.Validate(canonicalPath);
        }
        catch (Exception)
        {
            return Preserved($"the canonical sibling '{canonicalPath}' could not be validated");
        }

        if (validation != ChapterArchiveValidationResult.HasUsablePages)
        {
            return Preserved(
                $"the canonical sibling '{canonicalPath}' is not a usable chapter archive ({validation})"
            );
        }

        return new LegacyPartialEvaluation(LegacyPartialDecision.Eligible, canonicalPath, null);
    }

    private static LegacyPartialEvaluation Preserved(string? reason) =>
        new(LegacyPartialDecision.Preserved, null, reason);

    private void LogPreservedLegacyPartial(
        LibraryScanCache.DeferredLegacyPartialCandidate candidate,
        string? reason
    )
    {
        string detail = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" Reason: {reason}.";
        logger.LogWarning(
            "Preserved legacy partial upscale staging file '{ArtifactPath}' was found in the {RootKind} library root during {ScanScope}; it is a preserved recovery/staging artifact requiring attention and was left untouched.{Detail}",
            candidate.Path,
            candidate.RootKind,
            candidate.ScanScope,
            detail
        );
    }

    private static bool IsStrictlyUnderConfiguredRoot(string path, string configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot))
        {
            return false;
        }

        return ArchiveFileSafety.IsStrictlyUnderDirectoryBothWays(path, configuredRoot);
    }

    private static RegularFileState InspectRegularFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return ArchiveFileSafety.IsExistingDirectoryEntryOrLink(path)
                    ? RegularFileState.LinkOrNonRegular
                    : RegularFileState.Missing;
            }

            if (info.LinkTarget is not null)
            {
                return RegularFileState.LinkOrNonRegular;
            }

            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                return RegularFileState.LinkOrNonRegular;
            }

            return RegularFileState.Regular;
        }
        catch (FileNotFoundException)
        {
            return RegularFileState.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return RegularFileState.Missing;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            return RegularFileState.Inaccessible;
        }
    }

    private static LegacyPartialZipState ClassifyLegacyPartialZip(string path)
    {
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(path);
            return LegacyPartialZipState.Openable;
        }
        catch (FileNotFoundException)
        {
            return LegacyPartialZipState.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return LegacyPartialZipState.Missing;
        }
        catch (InvalidDataException)
        {
            return LegacyPartialZipState.Broken;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            return LegacyPartialZipState.Unreadable;
        }
    }

    private enum RegularFileState
    {
        Missing,
        Regular,
        LinkOrNonRegular,
        Inaccessible,
    }

    private enum LegacyPartialDecision
    {
        Eligible,
        SkippedVanished,
        Preserved,
    }

    private enum LegacyPartialZipState
    {
        Missing,
        Openable,
        Broken,
        Unreadable,
    }

    private readonly record struct LegacyPartialEvaluation(
        LegacyPartialDecision Decision,
        string? CanonicalPath,
        string? Reason
    );
}
