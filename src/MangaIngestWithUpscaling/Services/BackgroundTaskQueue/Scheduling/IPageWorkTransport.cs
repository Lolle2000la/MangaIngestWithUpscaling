using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     Transport-agnostic abstraction over page-streamed ML work so a local GPU worker
///     (in-process) and a remote worker (gRPC) can execute the exact same page-streaming loop
///     against a job-scoped <c>PageStreamSpool</c>.
/// </summary>
public interface IPageWorkTransport
{
    Task<PageWorkManifest> GetManifestAsync(
        int taskId,
        string engineIdentity,
        CancellationToken cancellationToken
    );

    IAsyncEnumerable<PageWorkChunk> FetchPagesAsync(
        int taskId,
        string taskIdentity,
        IReadOnlyList<int> pageIndexes,
        CancellationToken cancellationToken
    );

    Task<PageUploadOutcome> UploadPageAsync(
        int taskId,
        int pageIndex,
        string contentIdentity,
        string engineIdentity,
        string attemptId,
        ReadOnlyMemory<byte> encodedBytes,
        PageUpscaleMetadata? metadata,
        CancellationToken cancellationToken
    );

    Task<PageUploadOutcome> UploadDetectionAsync(
        int taskId,
        int pageIndex,
        string taskIdentity,
        string engineIdentity,
        string attemptId,
        SplitDetectionResult result,
        CancellationToken cancellationToken
    );
}

public sealed record PageWorkDescriptor(int Index, string SourceName, string OutputName);

public sealed record PageWorkManifest(
    int TaskId,
    string TaskIdentity,
    string AttemptId,
    string PipelineFingerprint,
    IReadOnlyList<PageWorkDescriptor> Pages,
    IReadOnlyCollection<int> CompletedPages,
    UpscalerProfile? Profile,
    bool Complete,
    long MaxPagePixels,
    string PreprocessingJson,
    bool DurableSpool
);

public sealed record PageWorkChunk(
    int TaskId,
    int PageIndex,
    int ChunkNumber,
    ReadOnlyMemory<byte> Data,
    bool IsLast,
    string ContentIdentity
);

public sealed record PageUploadOutcome(bool Success, bool Terminal, string Message);
