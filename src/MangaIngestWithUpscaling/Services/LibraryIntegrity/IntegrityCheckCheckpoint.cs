namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

/// <summary>
///     Resumable checkpoint state for a library integrity check.
/// </summary>
public sealed record IntegrityCheckCheckpoint(
    int? LastCompletedChapterId = null,
    bool ChaptersPhaseCompleted = false
);
