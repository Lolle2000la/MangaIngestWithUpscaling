using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.ChapterMerging;

/// <summary>
///     The archive roles a merge plan touches. One shared enumeration keeps the coordinator's
///     planning probe, the writer's exclusive-gate collection and the writer's preflight and
///     consumed-file loops from drifting into different views of "which files does this plan
///     read, gate or consume".
/// </summary>
internal enum ChapterMergeArchiveRole
{
    /// <summary>The merged archive the plan publishes in the normal library.</summary>
    Target,

    /// <summary>The upscaled counterpart of the target, resolved under the upscaled root.</summary>
    UpscaledTarget,

    /// <summary>
    ///     The old archive of the chapter row reused as the merged target row; a consumed source
    ///     deleted only after a committed database save.
    /// </summary>
    TargetRowSource,

    /// <summary>A member part's source archive in the normal library.</summary>
    MemberSource,

    /// <summary>A member part's source archive in the upscaled library.</summary>
    UpscaledMemberSource,

    /// <summary>Additional normal-library consumed file candidate.</summary>
    AdditionalConsumed,

    /// <summary>Additional upscaled-library consumed file candidate.</summary>
    AdditionalConsumedUpscaled,
}

/// <summary>
///     One role-tagged archive path from <see cref="ChapterMergeArchiveRoleResolver" />. An
///     unresolved role carries <see cref="Error" /> instead of a path so each caller keeps its own
///     skip (gate collection) or refuse (writer) semantics without re-deriving the path.
/// </summary>
internal sealed record ChapterMergeArchiveRolePath
{
    public required ChapterMergeArchiveRole Role { get; init; }
    public string? FullPath { get; init; }
    public string? RelativePath { get; init; }
    public string? Error { get; init; }
    public ChapterMergePlannedMember? Member { get; init; }

    public bool IsTarget =>
        Role is ChapterMergeArchiveRole.Target or ChapterMergeArchiveRole.UpscaledTarget;

    public bool IsUpscaled =>
        Role
            is ChapterMergeArchiveRole.UpscaledTarget
                or ChapterMergeArchiveRole.UpscaledMemberSource
                or ChapterMergeArchiveRole.AdditionalConsumedUpscaled;

    /// <summary>True when this member is an existing merged member (its source is the merged
    /// target itself and is never an independent read/write path).</summary>
    public bool IsExistingMergedMember => Member?.IsExistingMergedMember == true;
}

/// <summary>
///     Optional per-caller resolution behaviour for <see
/// cref="ChapterMergeArchiveRoleResolver.ResolveRolePaths" />.
/// </summary>
internal sealed record ChapterMergeArchiveRoleResolverOptions
{
    /// <summary>
    ///     Emit the upscaled target and upscaled member source roles. The planning probe enables
    ///     this only for plans that publish upscaled content; the gate collection enables it
    ///     whenever an upscaled root is configured.
    /// </summary>
    public bool IncludeUpscaledRoles { get; init; } = true;

    /// <summary>Pre-resolved target path (the write request's validated value) when available.</summary>
    public string? ExplicitTargetFullPath { get; init; }

    /// <summary>Pre-resolved upscaled target path when available.</summary>
    public string? ExplicitUpscaledTargetFullPath { get; init; }

    /// <summary>
    ///     Overrides the member relative path before resolving it under the normal root (the
    ///     planning probe prefers the freshly loaded chapter row's relative path).
    /// </summary>
    public Func<ChapterMergePlannedMember, string?>? MemberRelativePathOverride { get; init; }

    /// <summary>
    ///     Overrides the member explicit full path (the planning probe resolves ingest candidates
    ///     through the configured ingest roots instead of the member's recorded source path).
    /// </summary>
    public Func<ChapterMergePlannedMember, string?>? MemberFullPathOverride { get; init; }

    /// <summary>
    ///     Members the caller resolves itself or that must not be probed as normal member sources
    ///     (for example an ingest candidate that matched no ingest candidate record). Upscaled
    ///     member roles are still emitted for such members.
    /// </summary>
    public Func<ChapterMergePlannedMember, bool>? SkipMemberSource { get; init; }
}

/// <summary>
///     Single shared implementation of "which archive paths does this merge plan touch, and under
///     which root do they resolve". The coordinator's full probe, the writer's exclusive write-path
///     collection and the writer's preflight/consumed loops all resolve member, target-row and
///     upscaled-member paths through these primitives so the allowlist rules (library root,
///     additional/ingest roots, upscaled root) live in one place.
/// </summary>
internal static class ChapterMergeArchiveRoleResolver
{
    /// <summary>
    ///     Resolves a source path under <paramref name="libraryRoot" /> plus optional additional
    ///     roots: an explicit full path must normalize and sit strictly inside an allowed root, a
    ///     relative path goes through the validated mutation resolution.
    /// </summary>
    internal static (string? FullPath, string? Error) ResolveRootedPath(
        string libraryRoot,
        string? relativePath,
        string? explicitFullPath,
        IReadOnlyCollection<string>? additionalRoots
    )
    {
        if (!string.IsNullOrWhiteSpace(explicitFullPath))
        {
            if (
                !PhysicalPathResolver.TryNormalizeFullPath(explicitFullPath, out string normalized)
                || !IsUnderAllowedRoots(normalized, libraryRoot, additionalRoots)
            )
            {
                return (null, "the source path is outside the library root");
            }

            return (normalized, null);
        }

        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            return ChapterArchivePath.TryResolveForMutation(
                libraryRoot,
                relativePath,
                out string resolved,
                out string error
            )
                ? (resolved, null)
                : (null, error);
        }

        return (null, "the source path is missing");
    }

    /// <summary>
    ///     Resolves one member's upscaled-library source archive under the upscaled root.
    /// </summary>
    internal static (string? FullPath, string? Error) ResolveUpscaledMemberSourcePath(
        ChapterMergePlannedMember member,
        string upscaledRoot
    )
    {
        if (string.IsNullOrWhiteSpace(member.RelativePath))
        {
            return (null, "the source path is missing");
        }

        return ChapterArchivePath.TryResolveForMutation(
            upscaledRoot,
            member.RelativePath,
            out string resolved,
            out string error
        )
            ? (resolved, null)
            : (null, error);
    }

    /// <summary>
    ///     Enumerates every role-tagged archive path <paramref name="plan" /> touches, in the
    ///     order the writer gates them: target, upscaled target, per-member normal then upscaled
    ///     sources, target-row source, additional consumed candidates. Candidate paths are emitted
    ///     unresolved so each caller applies its own root allowlist (skip in the gate, refuse in
    ///     the writer).
    /// </summary>
    internal static IReadOnlyList<ChapterMergeArchiveRolePath> ResolveRolePaths(
        ChapterMergePlan plan,
        string libraryRoot,
        string? upscaledRoot,
        IReadOnlyCollection<ChapterMergeConsumedFileCandidate>? additionalConsumedFiles,
        IReadOnlyCollection<ChapterMergeConsumedFileCandidate>? additionalConsumedUpscaledFiles,
        IReadOnlyCollection<string>? additionalRoots,
        ChapterMergeArchiveRoleResolverOptions? options
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        options ??= new ChapterMergeArchiveRoleResolverOptions();
        var rolePaths = new List<ChapterMergeArchiveRolePath>();

        if (options.ExplicitTargetFullPath is not null)
        {
            rolePaths.Add(
                new ChapterMergeArchiveRolePath
                {
                    Role = ChapterMergeArchiveRole.Target,
                    FullPath = options.ExplicitTargetFullPath,
                    RelativePath = plan.TargetRelativePath,
                }
            );
        }
        else if (!string.IsNullOrWhiteSpace(plan.TargetRelativePath))
        {
            (string? targetFullPath, string? targetError) = ResolveRootedPath(
                libraryRoot,
                plan.TargetRelativePath,
                null,
                additionalRoots
            );
            rolePaths.Add(
                new ChapterMergeArchiveRolePath
                {
                    Role = ChapterMergeArchiveRole.Target,
                    FullPath = targetFullPath,
                    RelativePath = plan.TargetRelativePath,
                    Error = targetError,
                }
            );
        }

        bool includeUpscaled = options.IncludeUpscaledRoles;
        if (includeUpscaled)
        {
            if (options.ExplicitUpscaledTargetFullPath is not null)
            {
                rolePaths.Add(
                    new ChapterMergeArchiveRolePath
                    {
                        Role = ChapterMergeArchiveRole.UpscaledTarget,
                        FullPath = options.ExplicitUpscaledTargetFullPath,
                    }
                );
            }
            else if (
                !string.IsNullOrWhiteSpace(upscaledRoot)
                && !string.IsNullOrWhiteSpace(plan.TargetRelativePath)
            )
            {
                bool resolved = ChapterArchivePath.TryResolveForMutation(
                    upscaledRoot,
                    plan.TargetRelativePath,
                    out string upscaledTargetFullPath,
                    out _
                );
                rolePaths.Add(
                    new ChapterMergeArchiveRolePath
                    {
                        Role = ChapterMergeArchiveRole.UpscaledTarget,
                        FullPath = resolved ? upscaledTargetFullPath : null,
                        Error = resolved ? null : "the upscaled target path is unresolvable",
                    }
                );
            }
        }

        foreach (ChapterMergePlannedMember member in plan.Members.Concat(plan.NewMembers))
        {
            if (member.IsExistingMergedMember)
            {
                continue;
            }

            if (options.SkipMemberSource?.Invoke(member) != true)
            {
                // A provided full-path override fully replaces the member's recorded source path
                // (a null result means "resolve the relative path instead"); without an override
                // the recorded source path keeps its natural precedence.
                string? effectiveFullPath = options.MemberFullPathOverride is not null
                    ? options.MemberFullPathOverride(member)
                    : member.SourceFullPath;
                (string? memberSource, string? memberError) = ResolveRootedPath(
                    libraryRoot,
                    options.MemberRelativePathOverride?.Invoke(member) ?? member.RelativePath,
                    effectiveFullPath,
                    additionalRoots
                );
                rolePaths.Add(
                    new ChapterMergeArchiveRolePath
                    {
                        Role = ChapterMergeArchiveRole.MemberSource,
                        FullPath = memberSource,
                        RelativePath = member.RelativePath,
                        Error = memberError,
                        Member = member,
                    }
                );
            }

            if (
                includeUpscaled
                && !string.IsNullOrWhiteSpace(upscaledRoot)
                && !string.IsNullOrWhiteSpace(member.RelativePath)
            )
            {
                (string? upscaledSource, string? upscaledError) = ResolveUpscaledMemberSourcePath(
                    member,
                    upscaledRoot
                );
                rolePaths.Add(
                    new ChapterMergeArchiveRolePath
                    {
                        Role = ChapterMergeArchiveRole.UpscaledMemberSource,
                        FullPath = upscaledSource,
                        RelativePath = member.RelativePath,
                        Error = upscaledError,
                        Member = member,
                    }
                );
            }
        }

        if (
            !string.IsNullOrWhiteSpace(plan.TargetRowSourceFullPath)
            || !string.IsNullOrWhiteSpace(plan.TargetRowSourceRelativePath)
        )
        {
            (string? targetRowSource, string? targetRowError) = ResolveRootedPath(
                libraryRoot,
                plan.TargetRowSourceRelativePath,
                plan.TargetRowSourceFullPath,
                additionalRoots
            );
            rolePaths.Add(
                new ChapterMergeArchiveRolePath
                {
                    Role = ChapterMergeArchiveRole.TargetRowSource,
                    FullPath = targetRowSource,
                    RelativePath = plan.TargetRowSourceRelativePath,
                    Error = targetRowError,
                }
            );
        }

        if (additionalConsumedFiles is not null)
        {
            foreach (ChapterMergeConsumedFileCandidate candidate in additionalConsumedFiles)
            {
                rolePaths.Add(
                    new ChapterMergeArchiveRolePath
                    {
                        Role = ChapterMergeArchiveRole.AdditionalConsumed,
                        FullPath = candidate.FullPath,
                        RelativePath = candidate.RelativePath,
                    }
                );
            }
        }

        if (additionalConsumedUpscaledFiles is not null)
        {
            foreach (ChapterMergeConsumedFileCandidate candidate in additionalConsumedUpscaledFiles)
            {
                rolePaths.Add(
                    new ChapterMergeArchiveRolePath
                    {
                        Role = ChapterMergeArchiveRole.AdditionalConsumedUpscaled,
                        FullPath = candidate.FullPath,
                        RelativePath = candidate.RelativePath,
                    }
                );
            }
        }

        return rolePaths;
    }

    private static bool IsUnderAllowedRoots(
        string normalizedPath,
        string libraryRoot,
        IReadOnlyCollection<string>? additionalRoots
    )
    {
        if (ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, libraryRoot))
        {
            return true;
        }

        if (additionalRoots is not null)
        {
            foreach (string additionalRoot in additionalRoots)
            {
                if (ArchiveFileSafety.IsStrictlyUnderDirectory(normalizedPath, additionalRoot))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
