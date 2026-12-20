namespace MangaIngestWithUpscaling.Services.LibraryIntegrity;

internal sealed record ResolvedLibraryRoots(
    string ResolvedNotUpscaledRoot,
    string? ResolvedUpscaledRoot,
    bool NotUpscaledRootSameOrUnderUpscaledRoot,
    bool UpscaledRootSameOrUnderNotUpscaledRoot
);

internal sealed record RootFilenameCandidateSnapshot(
    IReadOnlyList<string> Paths,
    bool Complete,
    Exception? Error,
    long Sequence
);
