namespace MangaIngestWithUpscaling.Services.ChapterManagement;

/// <summary>File identity of one chapter captured for deletion recovery after the rows are gone.</summary>
public sealed record MangaDeletionRecoveryChapter(
    int ChapterId,
    string RelativePath,
    string FileName,
    bool IsUpscaled
);

/// <summary>
///     Persisted in the DeleteMangaTask payload; used only when the manga/chapter rows are
///     already gone and recovery must finish the deletion from the captured file identities.
/// </summary>
public sealed record MangaDeletionRecoverySnapshot(
    int LibraryId,
    List<MangaDeletionRecoveryChapter> Chapters
);
