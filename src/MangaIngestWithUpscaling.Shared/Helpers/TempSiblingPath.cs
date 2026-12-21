using Microsoft.Extensions.Logging;

namespace MangaIngestWithUpscaling.Shared.Helpers;

/// <summary>
///     Names the replacement a rewrite builds beside its destination, and reclaims the ones an
///     interrupted run left behind. Shared so the web application's split/repair paths and the Shared
///     archive rewriters produce names the same sweep recognises.
/// </summary>
public static class TempSiblingPath
{
    /// <summary>
    ///     How long a temp replacement is left alone before a sweep may reclaim it — long enough that a
    ///     replace still in progress, here or on another replica, is never touched.
    /// </summary>
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromHours(24);

    /// <summary>
    ///     Prefix of temporary/probe entries created by safety helpers (for example
    ///     <c>.miwu-delete-*.tmp</c> duplicates and <c>.miwu-root-alias-probe-*.tmp</c> root probes).
    ///     No entry under this prefix is ever a normal replacement, and durable safety artifacts must
    ///     never be swept or treated as an empty directory's throwaway content.
    /// </summary>
    public const string SafetyTempPrefix = ".miwu-";

    /// <summary>Root alias probe markers: <c>.miwu-root-alias-probe-&lt;guid&gt;.tmp</c>.</summary>
    public const string RootAliasProbePrefix = ".miwu-root-alias-probe-";

    /// <summary>
    ///     Quarantined duplicate/recovery bytes: <c>.miwu-delete-&lt;guid&gt;.tmp</c>. Never swept;
    ///     surfaced as a warning when encountered.
    /// </summary>
    public const string DeleteQuarantinePrefix = ".miwu-delete-";

    /// <summary>Staged publish archive awaiting commit: <c>.miwu-staged-&lt;guid&gt;.cbz</c>.</summary>
    public const string StagedSafetyPrefix = ".miwu-staged-";

    /// <summary>Backup archive of a chapter about to be replaced: <c>.miwu-backup-&lt;guid&gt;.cbz</c>.</summary>
    public const string BackupSafetyPrefix = ".miwu-backup-";

    /// <summary>
    /// <summary>
    ///     Durable merge/revert journal sibling to its target:
    ///     <c>.miwu-merge-journal-&lt;operationId&gt;.json</c>. Never swept; a stale journal is the
    ///     recovery record of an interrupted operation.
    /// </summary>
    public const string MergeJournalPrefix = ".miwu-merge-journal-";

    /// <summary>
    ///     Quarantined bytes set aside during recovery: <c>.miwu-quarantine-*</c>. Never swept; surfaced
    ///     as a warning when encountered.
    /// </summary>
    public const string QuarantineSafetyPrefix = ".miwu-quarantine-";

    /// <summary>File name of the durable journal for <paramref name="operationId" />.</summary>
    public static string MergeJournalFileName(string operationId) =>
        $"{MergeJournalPrefix}{operationId}.json";

    /// <summary>
    ///     Prefix of run-owned transient upscale artifacts written directly in the upscaled library
    ///     root while an upscale runs without holding the library mutation gate:
    ///     <c>.miwu-upscale-&lt;runId&gt;.cbz</c> (staging output) and
    ///     <c>.miwu-upscale-&lt;runId&gt;.source.cbz</c> (private source snapshot). These belong to one
    ///     in-flight run, are never a chapter or a durable recovery artifact, and must not be
    ///     surfaced as preserved safety artifacts while an upscale may still be active.
    /// </summary>
    public const string UpscaleRunArtifactPrefix = ".miwu-upscale-";

    /// <summary>
    ///     A temp path next to <paramref name="destinationPath" />, for building a replacement that is
    ///     then moved onto the destination. On one filesystem that move is a rename, so a concurrent
    ///     reader sees either the old file or the new one. A temp under the system temp directory
    ///     usually sits on another mount, where the move becomes a copy that rewrites the destination in
    ///     place — a worker streaming pages from that chapter would read a half-written archive.
    /// </summary>
    public static string For(string destinationPath, string label)
    {
        string directory = Path.GetDirectoryName(destinationPath)!;
        string stem = Path.GetFileNameWithoutExtension(destinationPath);
        string extension = Path.GetExtension(destinationPath);
        // Bound the stem: a chapter filename can sit near the 255-byte limit, and appending the label
        // and a 32-hex GUID to the full name would push the temp path over it (PathTooLong /
        // ENAMETOOLONG). Uniqueness comes from the GUID, not the stem.
        const int maxStemLength = 40;
        string boundedStem = stem.Length <= maxStemLength ? stem : stem[..maxStemLength];
        return Path.Combine(directory, $".{boundedStem}.{label}.{Guid.NewGuid():N}{extension}.tmp");
    }

    /// <summary>
    ///     Reclaims temp replacements an interrupted run left behind — a hard kill between creating the
    ///     temp and moving it skips every delete-on-failure path. Only files older than
    ///     <paramref name="retention" /> go, so an in-progress replace keeps its temp.
    /// </summary>
    /// <remarks>
    ///     Root alias probe markers (<see cref="RootAliasProbePrefix" />) are not recovery data and are
    ///     reclaimed once stale. Durable safety artifacts (<see cref="DeleteQuarantinePrefix" />,
    ///     <see cref="StagedSafetyPrefix" />, <see cref="BackupSafetyPrefix" /> and any other
    ///     <see cref="SafetyTempPrefix" /> entry) are never swept; quarantined duplicates and preserved
    ///     artifacts are logged so an operator knows recovery bytes remain in the directory.
    /// </remarks>
    public static void DeleteStaleSiblings(
        string directory,
        ILogger logger,
        TimeSpan? retention = null
    )
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow - (retention ?? DefaultRetention);
        try
        {
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(path);
                if (name.StartsWith(SafetyTempPrefix, StringComparison.Ordinal))
                {
                    SweepSafetyArtifact(path, name, cutoff, logger);
                    continue;
                }

                if (!IsReplacementName(name))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                    {
                        File.Delete(path);
                        logger.LogInformation("Removed stale temp file {Path}.", path);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to remove stale temp file {Path}.", path);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to sweep stale temp files in {Directory}.", directory);
        }
    }

    /// <summary>
    ///     Reclaims stale root alias probe markers (<see cref="RootAliasProbePrefix" />) left directly
    ///     in a library root, for example after a crash between creating the probe and deleting it.
    ///     Only stale probe markers are deleted (with an Information log); fresh probes are preserved.
    ///     Durable safety artifacts (<see cref="DeleteQuarantinePrefix" />, <see cref="StagedSafetyPrefix" />,
    ///     <see cref="BackupSafetyPrefix" />) and normal files are never touched; quarantined and
    ///     preserved artifacts are surfaced with a warning so recovery bytes are not forgotten.
    /// </summary>
    public static void SweepStaleRootAliasProbes(
        string directory,
        ILogger logger,
        TimeSpan? retention = null
    )
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow - (retention ?? DefaultRetention);
        try
        {
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(path);
                if (IsRootAliasProbeName(name))
                {
                    SweepSafetyArtifact(path, name, cutoff, logger);
                    continue;
                }

                if (IsSafetyQuarantineName(name))
                {
                    logger.LogWarning(
                        "Quarantined duplicate/recovery file {Path} was left in place; inspect it and recover or remove it manually.",
                        path
                    );
                    continue;
                }

                if (IsStagedSafetyName(name) || IsBackupSafetyName(name))
                {
                    logger.LogWarning(
                        "Preserved safety artifact {Path}; it may belong to an in-progress or recoverable publish and was left in place.",
                        path
                    );
                }
                else if (IsMergeJournalName(name) || IsQuarantineSafetyName(name))
                {
                    logger.LogWarning(
                        "Preserved durable safety artifact {Path}; it is a merge journal or quarantined recovery record and was left in place.",
                        path
                    );
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "Failed to sweep stale root alias probe markers in {Directory}.",
                directory
            );
        }
    }

    private static void SweepSafetyArtifact(
        string path,
        string name,
        DateTime cutoff,
        ILogger logger
    )
    {
        if (IsUpscaleRunArtifactName(name))
        {
            // A run-owned transient upscale artifact: never recovery data, never swept here, and
            // not surfaced as a preserved safety artifact while the owning upscale may still run.
            // Crash-left artifacts of this kind are intentionally left untouched (not auto-reclaimed
            // and not surfaced): there is no safe active-run coordination yet, so sweeping or
            // reporting them could delete or alarm over bytes an in-flight run still owns.
            return;
        }

        if (IsRootAliasProbeName(name))
        {
            // A root probe marker records which root was probed; it holds no chapter bytes, so a
            // stale one can be reclaimed without losing recovery data.
            try
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    File.Delete(path);
                    logger.LogInformation("Removed stale root alias probe marker {Path}.", path);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to remove stale root alias probe marker {Path}.", path);
            }

            return;
        }

        if (IsSafetyQuarantineName(name))
        {
            logger.LogWarning(
                "Quarantined duplicate/recovery file {Path} was left in place; inspect it and recover or remove it manually.",
                path
            );
            return;
        }

        if (IsStagedSafetyName(name) || IsBackupSafetyName(name))
        {
            logger.LogWarning(
                "Preserved safety artifact {Path}; it may belong to an in-progress or recoverable publish and was left in place.",
                path
            );
            return;
        }

        if (IsMergeJournalName(name) || IsQuarantineSafetyName(name))
        {
            logger.LogWarning(
                "Preserved durable safety artifact {Path}; it is a merge journal or quarantined recovery record and was left in place.",
                path
            );
            return;
        }

        logger.LogWarning(
            "Preserved unrecognized safety artifact {Path}; it was left in place in case it holds recovery or in-progress data.",
            path
        );
    }

    /// <summary>True for root alias probe markers produced by the safety checks.</summary>
    public static bool IsRootAliasProbeName(string name) =>
        name.StartsWith(RootAliasProbePrefix, StringComparison.Ordinal)
        && name.EndsWith(".tmp", StringComparison.Ordinal);

    /// <summary>
    ///     True for quarantined duplicate/recovery files (<c>.miwu-delete-*</c>), which hold bytes that
    ///     must never be swept.
    /// </summary>
    public static bool IsSafetyQuarantineName(string name) =>
        name.StartsWith(DeleteQuarantinePrefix, StringComparison.Ordinal);

    /// <summary>True for staged publish archives (<c>.miwu-staged-*</c>).</summary>
    public static bool IsStagedSafetyName(string name) =>
        name.StartsWith(StagedSafetyPrefix, StringComparison.Ordinal);

    /// <summary>True for backup archives built before replacing a chapter (<c>.miwu-backup-*</c>).</summary>
    public static bool IsBackupSafetyName(string name) =>
        name.StartsWith(BackupSafetyPrefix, StringComparison.Ordinal);

    /// <summary>True for run-owned transient upscale staging/snapshot artifacts (<c>.miwu-upscale-*</c>).</summary>
    public static bool IsUpscaleRunArtifactName(string name) =>
        name.StartsWith(UpscaleRunArtifactPrefix, StringComparison.Ordinal);

    /// <summary>
    /// <summary>
    ///     True for durable merge/revert journals (<c>.miwu-merge-journal-&lt;operationId&gt;.json</c>).
    /// </summary>
    public static bool IsMergeJournalName(string name) =>
        name.StartsWith(MergeJournalPrefix, StringComparison.Ordinal)
        && name.EndsWith(".json", StringComparison.Ordinal);

    /// <summary>
    ///     True for quarantined duplicate/recovery bytes (<c>.miwu-delete-*</c> or
    ///     <c>.miwu-quarantine-*</c>), which must never be swept.
    /// </summary>
    public static bool IsQuarantineSafetyName(string name) =>
        IsSafetyQuarantineName(name)
        || name.StartsWith(QuarantineSafetyPrefix, StringComparison.Ordinal);

    /// <summary>
    ///     True when <paramref name="directory" /> contains any <c>.miwu-</c> safety artifact or a
    ///     legacy <see cref="IsLegacyPartialName" /> upscale staging file. Callers that delete "empty"
    ///     directories must treat such a directory as content-bearing and leave it alone; stale probe
    ///     files are reclaimed by <see cref="DeleteStaleSiblings" />, not here. Fails closed (returns
    ///     true) when the directory cannot be inspected.
    /// </summary>
    public static bool ContainsSafetyArtifact(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }

            foreach (string path in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(path);
                if (
                    name.StartsWith(SafetyTempPrefix, StringComparison.Ordinal)
                    || IsLegacyPartialName(name)
                )
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    ///     True for the legacy upscale staging names produced before PR #536:
    ///     <c>"{name}.part-{Guid:N}{extension}"</c> (for example
    ///     <c>Chapter 5.part-39118daa238c46e1a56fd368d89d1a76.cbz</c>). The stem before the last
    ///     <c>.part-</c> may be empty and may itself contain dots or spaces; it must be followed by
    ///     exactly 32 ASCII hex digits, a single <c>.</c> and an extension without further dots. A
    ///     file matching this shape is a stale or in-progress staging archive, never a chapter: it is
    ///     skipped by recognition and orphan scans and is never adopted or moved. A top-level library
    ///     integrity check may conservatively delete a legacy <c>.cbz</c> chapter staging file only
    ///     when the stem is non-empty, the staging file is a regular non-symlink file whose ZIP
    ///     container is corrupt, and its canonical <c>{stem}.cbz</c> sibling is a regular non-symlink
    ///     chapter archive with usable pages; every other legacy staging file is preserved and
    ///     surfaced as a warning.
    /// </summary>
    public static bool IsLegacyPartialName(string name)
    {
        const int hexLength = 32;
        int markerIndex = name.LastIndexOf(".part-", StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return false;
        }

        int hexStart = markerIndex + ".part-".Length;
        int extensionDotIndex = hexStart + hexLength;
        // Need the 32 hex digits, a '.', and at least one extension character.
        if (name.Length <= extensionDotIndex + 1)
        {
            return false;
        }

        for (int i = hexStart; i < extensionDotIndex; i++)
        {
            if (!char.IsAsciiHexDigit(name[i]))
            {
                return false;
            }
        }

        if (name[extensionDotIndex] != '.')
        {
            return false;
        }

        int extensionStart = extensionDotIndex + 1;
        return extensionStart < name.Length && name.IndexOf('.', extensionStart) < 0;
    }

    /// <summary>
    ///     For a legacy chapter staging file name
    ///     (<see cref="IsLegacyPartialName" /> with a <c>.cbz</c> extension, case-insensitive, and a
    ///     non-empty stem before the final <c>.part-</c>), derives the canonical sibling chapter
    ///     archive file name <c>"{stem}.cbz"</c> in the same directory. Returns false for every other
    ///     legacy staging name (including empty stems and non-<c>.cbz</c> extensions), which must
    ///     never be treated as chapter cleanup candidates.
    /// </summary>
    public static bool TryGetLegacyPartialCanonicalSiblingName(
        string name,
        out string canonicalName
    )
    {
        const string chapterExtension = ".cbz";
        canonicalName = string.Empty;
        if (string.IsNullOrEmpty(name) || !IsLegacyPartialName(name))
        {
            return false;
        }

        int markerIndex = name.LastIndexOf(".part-", StringComparison.Ordinal);
        if (markerIndex <= 0)
        {
            return false;
        }

        int extensionDotIndex = markerIndex + ".part-".Length + 32;
        string extension = name[extensionDotIndex..];
        if (!string.Equals(extension, chapterExtension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        canonicalName = string.Concat(name.AsSpan(0, markerIndex), chapterExtension);
        return true;
    }

    /// <summary>
    ///     True for the names <see cref="For" /> produces, so a sweep cannot touch unrelated files that
    ///     happen to sit in a library directory. Safety temp/probe files under
    ///     <see cref="SafetyTempPrefix" /> are never treated as replacements so their recovery bytes
    ///     survive the sweep.
    /// </summary>
    public static bool IsReplacementName(string name) =>
        name.StartsWith('.')
        && name.EndsWith(".tmp", StringComparison.Ordinal)
        && !name.StartsWith(SafetyTempPrefix, StringComparison.Ordinal);
}
