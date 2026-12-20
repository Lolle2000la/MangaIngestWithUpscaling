using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Helpers;

namespace MangaIngestWithUpscaling.Testing;

/// <summary>
///     Test-only seams owned by the main application. Every seam is backed by
///     <see cref="AsyncLocal{T}" /> so it flows through awaits into the work under test and stays
///     isolated between concurrently running tests; each defaults to null in production so reading a
///     seam allocates nothing and changes no production behaviour. Tests that install a seam must
///     restore its previous value in a <c>finally</c> block.
/// </summary>
internal static class InternalTestSeams
{
    private static readonly AsyncLocal<Action<string>?> BeforeDirectoryDeleteState = new();
    private static readonly AsyncLocal<ConcurrentBag<string>?> MutationProbeLogState = new();

    /// <summary>
    ///     Invoked immediately before a validated empty directory is deleted from disk. Null by
    ///     default.
    /// </summary>
    internal static Action<string>? BeforeDirectoryDelete
    {
        get => BeforeDirectoryDeleteState.Value;
        set => BeforeDirectoryDeleteState.Value = value;
    }

    /// <summary>
    ///     Records mutation-probe invocations by marker name so tests can count how often a root
    ///     alias probe ran. Null by default.
    /// </summary>
    internal static ConcurrentBag<string>? MutationProbeLog
    {
        get => MutationProbeLogState.Value;
        set => MutationProbeLogState.Value = value;
    }

    /// <summary>
    ///     Builds a complete but unversioned <see cref="OriginalArchiveIndex" /> snapshot (no captured
    ///     library mutation versions), which central mutation validation refuses. Tests that expect a
    ///     mutation to succeed must pass <c>libraryRoots</c> to
    ///     <see cref="OriginalArchiveIndex.FromEntries" /> or load through the library loader.
    /// </summary>
    internal static OriginalArchiveIndex CreateUnversionedOriginalArchiveIndex(
        IEnumerable<OriginalArchiveEntry> entries,
        bool isComplete = true,
        string? failureReason = null
    ) => OriginalArchiveIndex.FromEntries(entries, isComplete, failureReason);
}
