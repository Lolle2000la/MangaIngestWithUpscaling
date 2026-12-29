using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks.WorkflowSteps;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Services.MetadataHandling;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.EntityFrameworkCore;
// The generated proto message and the shared DTO it maps to share a name; qualify both sides so
// neither is ever resolved by accident.
using ProtoPageUpscaleMetadata = MangaIngestWithUpscaling.Api.Upscaling.PageUpscaleMetadata;
using SharedCompressionFormat = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.CompressionFormat;
using SharedPageUpscaleMetadata = MangaIngestWithUpscaling.Shared.Services.Upscaling.PageUpscaleMetadata;
using SharedScaleFactor = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.ScaleFactor;
using SharedUpscalerMethod = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerMethod;
using SharedUpscalerProfile = MangaIngestWithUpscaling.Shared.Data.LibraryManagement.UpscalerProfile;

namespace MangaIngestWithUpscaling.Api.Upscaling;

/// <summary>
/// Page-streaming half of the distribution service: a worker fetches a chapter's source pages and
/// uploads each upscaled page as it finishes, and the server spools them and assembles the final
/// CBZ once every page is present.
/// </summary>
public partial class UpscalingDistributionService
{
    /// <summary>
    /// Upper bound on a single uploaded page, so a malformed or hostile upload cannot fill the spool.
    /// Shared with the whole-CBZ path via <see cref="ArchiveSizeLimits.MaxEntryBytes"/>.
    /// </summary>
    private const long MaxPageBytes = ArchiveSizeLimits.MaxEntryBytes;

    /// <summary>Upper bound on a detection result payload, so the lifted gRPC body cap cannot be abused.</summary>
    private const int MaxDetectionResultBytes = 16 * 1024 * 1024;

    public override async Task<PageManifestResponse> GetPageManifest(
        PageManifestRequest request,
        ServerCallContext context
    )
    {
        var resolution = new PageContextResolution();
        PageContext? pageContext = await ResolvePageContextAsync(
            request.TaskId,
            context.CancellationToken,
            resolution
        );
        if (pageContext is null)
        {
            // A terminal task is a genuine not-found; a non-terminal one whose source is momentarily
            // unavailable is a restart, so a flaky mount resumes instead of failing the chapter.
            context.Status = PageContextFailureStatus(resolution);
            return new PageManifestResponse { TaskId = request.TaskId };
        }

        if (string.IsNullOrEmpty(request.EngineIdentity))
        {
            // An empty engine identity would be recorded as "" and silently void the engine-mixing
            // guard, so reject it.
            context.Status = new Status(StatusCode.InvalidArgument, "engine_identity is required");
            return new PageManifestResponse { TaskId = request.TaskId };
        }

        PageStreamSession? openedSession = await TryOpenPageSessionAsync(
            pageContext,
            request.EngineIdentity,
            context
        );
        if (openedSession is null)
        {
            // Contention, capacity or a shutting-down spool: retryable, and the active attempts
            // were left untouched. Unavailable tells the worker to retry the chapter.
            return new PageManifestResponse { TaskId = pageContext.Task.Id };
        }

        PageStreamSession session = openedSession;

        // Every page was already spooled by a previous run (e.g. assembly failed transiently):
        // finish the chapter instead of asking the worker to produce it again. The finalizer owns the
        // complete check, the one-shot claim and the restart/transient/terminal classification.
        PageStreamFinalizeOutcome finalize = await _pageStreamFinalizer.FinalizeAsync(
            session,
            pageContext.Identity,
            async () =>
            {
                if (pageContext.Kind == PageContextKind.Detect)
                {
                    await FinalizeDetectionAsync(pageContext, session);
                }
                else
                {
                    await AssembleUpscaledChapterAsync(
                        pageContext,
                        session,
                        context.CancellationToken
                    );
                }
            },
            DropPageSpool,
            MarkTaskFailedQuietlyAsync,
            PageStreamFinalizeTexts.ManifestFinalize
        );

        switch (finalize.Status)
        {
            case PageStreamFinalizeStatus.NotComplete:
                return await BuildManifestAsync(pageContext, session);

            case PageStreamFinalizeStatus.IdentityRaced:
                // An identity reset raced the finalize; tell the worker to restart rather than claim
                // the chapter is done when it was never assembled. Re-create a fresh session so the
                // manifest is internally consistent: building it from the stale session would pair the
                // new descriptors with the old session's identity and completed set.
                PageStreamSession? racedSession = await TryOpenPageSessionAsync(
                    pageContext,
                    request.EngineIdentity,
                    context
                );
                if (racedSession is null)
                {
                    return new PageManifestResponse { TaskId = pageContext.Task.Id };
                }

                return await BuildManifestAsync(pageContext, racedSession);

            case PageStreamFinalizeStatus.Finalized:
                // The session was finalized between the manifest lookup and here while its identity
                // still matched. Reporting complete would tell the worker the discarded chapter is
                // done; re-create a fresh session so it re-streams.
                PageStreamSession? freshSession = await TryOpenPageSessionAsync(
                    pageContext,
                    request.EngineIdentity,
                    context
                );
                if (freshSession is null)
                {
                    return new PageManifestResponse { TaskId = pageContext.Task.Id };
                }

                return await BuildManifestAsync(pageContext, freshSession);

            case PageStreamFinalizeStatus.AlreadyAssembling:
                // Another request is already finalizing; report complete without redoing the work.
                return new PageManifestResponse
                {
                    TaskId = pageContext.Task.Id,
                    TaskIdentity = pageContext.Identity,
                    TaskType = ToProtoTaskType(pageContext.Kind),
                    Complete = true,
                };

            case PageStreamFinalizeStatus.Restart:
                // Recoverable: tell the worker to stream the chapter again instead of failing it. A
                // reset means the finalizer already removed the old session, so re-create a fresh one
                // for the manifest; otherwise it kept the session and dropped the missing pages.
                PageStreamSession restartSession = session;
                if (finalize.ResetSpool)
                {
                    PageStreamSession? resetSession = await TryOpenPageSessionAsync(
                        pageContext,
                        request.EngineIdentity,
                        context
                    );
                    if (resetSession is null)
                    {
                        return new PageManifestResponse { TaskId = pageContext.Task.Id };
                    }

                    restartSession = resetSession;
                }

                return await BuildManifestAsync(pageContext, restartSession);

            case PageStreamFinalizeStatus.TransientFailure:
                // Unavailable rather than Internal: the worker classifies a permanent status as a
                // terminal failure and would drop the spool this branch exists to preserve.
                context.Status = new Status(
                    StatusCode.Unavailable,
                    "Finalizing the chapter failed transiently; retry"
                );
                return new PageManifestResponse
                {
                    TaskId = pageContext.Task.Id,
                    TaskIdentity = pageContext.Identity,
                    TaskType = ToProtoTaskType(pageContext.Kind),
                };

            case PageStreamFinalizeStatus.TerminalFailure:
                // Do not report success: the worker would return cleanly and the task would linger in
                // Processing. The finalizer already marked the task failed; tell the worker.
                context.Status = new Status(
                    StatusCode.Internal,
                    "Finalizing the already-complete chapter failed; the task was marked failed"
                );
                return new PageManifestResponse
                {
                    TaskId = pageContext.Task.Id,
                    TaskIdentity = pageContext.Identity,
                    TaskType = ToProtoTaskType(pageContext.Kind),
                };

            case PageStreamFinalizeStatus.FinalizedSuccessfully:
                return new PageManifestResponse
                {
                    TaskId = pageContext.Task.Id,
                    TaskIdentity = pageContext.Identity,
                    TaskType = ToProtoTaskType(pageContext.Kind),
                    Complete = true,
                };

            // Case the success value explicitly and fail loudly on anything unhandled: a future
            // failure status added to the enum must not silently report the chapter as complete.
            default:
                throw new InvalidOperationException(
                    $"Unhandled page-stream finalize status {finalize.Status} for task {pageContext.Task.Id}."
                );
        }
    }

    /// <summary>
    /// Opens or adopts the task's spool attempt for the resolved page context. A contended attempt
    /// (locked by another owner), an over-limit spool or a shutting-down store is retryable, so it is
    /// logged and answered as gRPC <see cref="StatusCode.Unavailable" />; the active attempts are
    /// never deleted or replaced, and the task is not marked failed.
    /// </summary>
    private async Task<PageStreamSession?> TryOpenPageSessionAsync(
        PageContext pageContext,
        string engineIdentity,
        ServerCallContext context
    )
    {
        // Detection has no upscaled output destination; the upscale and repair paths assemble into
        // the chapter's upscaled archive, so that path is part of the attempt's destination identity.
        string? destinationIdentity =
            pageContext.Kind == PageContextKind.Detect
                ? null
                : pageContext.Chapter.UpscaledFullPath;
        try
        {
            return await pageStreamSpool.GetOrCreateSessionAsync(
                pageContext.Task.Id,
                pageContext.Identity,
                engineIdentity,
                pageContext.Pages,
                pageContext.SourcePath,
                destinationIdentity,
                context.CancellationToken
            );
        }
        catch (PageSpoolException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not open the page spool for task {TaskId}; asking the worker to retry.",
                pageContext.Task.Id
            );
            context.Status = new Status(
                StatusCode.Unavailable,
                ex is PageSpoolContentionException or PageSpoolCapacityException
                    ? "The page spool is temporarily unavailable; retry the chapter"
                    : "The page spool could not be opened; retry the chapter"
            );
            return null;
        }
    }

    /// <summary>
    /// Builds the (non-complete) manifest the worker streams against.
    /// </summary>
    private async Task<PageManifestResponse> BuildManifestAsync(
        PageContext pageContext,
        PageStreamSession session
    )
    {
        string pipelineFingerprint = session.Attempt.Manifest.PipelineFingerprint;
        if (string.IsNullOrEmpty(pipelineFingerprint))
        {
            pipelineFingerprint = PageSpoolPipelineFingerprint.Compute(
                session.Identity,
                session.EngineIdentity,
                pageContext.Pages
            );
        }

        var response = new PageManifestResponse
        {
            TaskId = pageContext.Task.Id,
            // Use the session's identity, not the freshly resolved one: when an identity change races an
            // in-progress assembly, GetOrCreateSession keeps the old session (so the completed set
            // below is the old identity's), and reporting the new identity with that set would make the
            // worker stream a full pass the commit will reject.
            TaskIdentity = session.Identity,
            TaskType = ToProtoTaskType(pageContext.Kind),
            UpscalerProfile = pageContext.Profile is null
                ? null
                : ToProtoProfile(pageContext.Profile),
            MaxPagePixels = await GetOrComputeMaxPagePixelsAsync(pageContext),
            // The server owns the preprocessing settings; send them so the streamed chapter is
            // preprocessed with the operator's intent rather than the worker's own config.
            PreprocessingJson = JsonSerializer.Serialize(
                ImagePreprocessingOptions.FromConfigAndProfile(
                    _upscalerConfig,
                    pageContext.Profile
                ),
                SharedJsonContext.Default.ImagePreprocessingOptions
            ),
            // The worker echoes the attempt id back on uploads so a page produced against a
            // superseded attempt is rejected instead of being committed into the current one.
            AttemptId = session.AttemptId,
            DurableSpool = true,
            PipelineFingerprint = pipelineFingerprint,
            // Capability-gated spool metrics: the committed bytes reflect the attempt's adopted
            // pages too, so a resumed manifest reports what a retry already holds against the
            // per-task budget. Both fields are set on every manifest of this server.
            SpoolCommittedBytes = pageStreamSpool.GetTotalBytes(session),
            SpoolMaxTaskBytes = pageStreamSpool.EffectiveMaxTaskBytes,
        };
        response.Pages.AddRange(
            pageContext.Pages.Select(p => new PageDescriptor
            {
                Index = p.Index,
                SourceName = p.SourceName,
                OutputName = p.OutputName,
            })
        );
        response.CompletedPages.AddRange(pageStreamSpool.GetCompletedPages(session));
        return response;
    }

    public override async Task GetPages(
        GetPagesRequest request,
        IServerStreamWriter<PageChunk> responseStream,
        ServerCallContext context
    )
    {
        var resolution = new PageContextResolution();
        PageContext? pageContext = await ResolvePageContextAsync(
            request.TaskId,
            context.CancellationToken,
            resolution
        );
        if (pageContext is null)
        {
            context.Status = PageContextFailureStatus(resolution);
            return;
        }

        if (!string.Equals(pageContext.Identity, request.TaskIdentity, StringComparison.Ordinal))
        {
            context.Status = new Status(
                StatusCode.FailedPrecondition,
                "The chapter or profile changed; request a new manifest"
            );
            return;
        }

        Dictionary<int, SpoolPageDescriptor> byIndex = pageContext.Pages.ToDictionary(p => p.Index);
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(pageContext.SourcePath);
            // A malformed archive can contain duplicate entry names; keep the first of each instead of
            // throwing, so one bad entry cannot fail the whole stream.
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                entries.TryAdd(entry.FullName, entry);
            }

            // Bound the request: the receive cap allows millions of ints, and duplicates would otherwise
            // force repeated re-reads.
            int requestedPageCount = pageContext.Pages.Count;
            if (request.PageIndexes.Count > requestedPageCount)
            {
                context.Status = new Status(
                    StatusCode.InvalidArgument,
                    "Too many page indexes requested"
                );
                return;
            }

            bool loggedMissing = false;
            // One max-sized buffer reused across the requested pages, sliced to the adaptive chunk
            // size so there is zero reallocation and zero risk of overflowing the buffer.
            var chunkSizer = new AdaptiveChunkSizer();
            byte[] buffer = new byte[AdaptiveChunkSizer.MaxChunkBytes];
            foreach (int pageIndex in request.PageIndexes.Distinct())
            {
                // Stop early when the client has gone away instead of streaming the rest of the archive.
                if (context.CancellationToken.IsCancellationRequested)
                {
                    context.Status = new Status(
                        StatusCode.Cancelled,
                        "The client cancelled the page fetch."
                    );
                    return;
                }

                if (
                    pageIndex < 0
                    || pageIndex >= requestedPageCount
                    || !byIndex.TryGetValue(pageIndex, out SpoolPageDescriptor? page)
                )
                {
                    context.Status = new Status(
                        StatusCode.InvalidArgument,
                        $"Page index {pageIndex} is not part of task {request.TaskId}'s manifest."
                    );
                    return;
                }

                if (!entries.TryGetValue(page.SourceName, out ZipArchiveEntry? entry))
                {
                    // The manifest promised this entry but the archive no longer has it (a changed or
                    // partially-written source). Returning OK with the page silently skipped would make
                    // the worker classify "the requested page never arrived" as permanent and drop every
                    // already-spooled page; an Unavailable restart preserves the spool and re-resolves
                    // the source, matching how an unreadable archive is treated below.
                    if (!loggedMissing)
                    {
                        _logger.LogWarning(
                            "Requested page {PageIndex} of task {TaskId} is not present in the source archive; asking the worker to restart.",
                            pageIndex,
                            request.TaskId
                        );
                        loggedMissing = true;
                    }
                    context.Status = new Status(
                        StatusCode.Unavailable,
                        "A requested page is missing from the source archive; restart the chapter."
                    );
                    return;
                }

                await using Stream input = entry.Open();
                int chunkNumber = 0;
                int bytesRead;
                long pageBytes = 0;
                while (
                    (
                        bytesRead = await input.ReadAsync(
                            buffer.AsMemory(0, chunkSizer.CurrentChunkBytes),
                            context.CancellationToken
                        )
                    ) > 0
                )
                {
                    pageBytes += bytesRead;
                    if (pageBytes > MaxPageBytes)
                    {
                        // A decompression bomb: the upload direction is already capped by MaxPageBytes,
                        // so the fetch direction must be too. Fail deterministically rather than
                        // streaming unbounded bytes from one source entry.
                        context.Status = new Status(
                            StatusCode.DataLoss,
                            $"Page {pageIndex} of task {request.TaskId} exceeds the maximum page size."
                        );
                        return;
                    }

                    var sw = Stopwatch.StartNew();
                    await responseStream.WriteAsync(
                        new PageChunk
                        {
                            TaskId = request.TaskId,
                            PageIndex = pageIndex,
                            ChunkNumber = chunkNumber++,
                            Chunk = ByteString.CopyFrom(buffer, 0, bytesRead),
                            ContentIdentity = pageContext.Identity,
                        }
                    );
                    sw.Stop();
                    chunkSizer.RecordTransfer(bytesRead, sw.Elapsed);
                }

                // Empty terminating chunk so the worker knows the page ended.
                await responseStream.WriteAsync(
                    new PageChunk
                    {
                        TaskId = request.TaskId,
                        PageIndex = pageIndex,
                        ChunkNumber = chunkNumber,
                        Chunk = ByteString.Empty,
                        IsLast = true,
                        ContentIdentity = pageContext.Identity,
                    }
                );
            }

            context.Status = new Status(StatusCode.OK, "Pages sent");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            // A source archive that cannot be read must not surface as gRPC Unknown (which the worker
            // treats as transient and retries until the soft-failure cap). A corrupt archive is
            // deterministic, so fail it promptly; a locked/unavailable file is a restart.
            _logger.LogWarning(
                ex,
                "Failed to read the source archive for task {TaskId}.",
                request.TaskId
            );
            context.Status =
                ex is InvalidDataException
                    ? new Status(StatusCode.DataLoss, "The source archive is corrupt.")
                    : new Status(
                        StatusCode.Unavailable,
                        "The source archive could not be read; retry the chapter."
                    );
        }
    }

    public override async Task<UploadPageResponse> UploadPage(
        IAsyncStreamReader<UploadPageChunk> requestStream,
        ServerCallContext context
    )
    {
        int taskId = 0;
        int pageIndex = 0;
        string identity = string.Empty;
        string engineIdentity = string.Empty;
        string attemptId = string.Empty;
        // Per-page execution metadata reported by the worker on the final chunk; null when the
        // worker is legacy or reported nothing, in which case the commit carries a degraded record.
        SharedPageUpscaleMetadata? pageMetadata = null;
        PageContext? pageContext = null;
        // The descriptor for the uploaded page, resolved once on the first chunk: the archive's
        // truth for its source/output entry names, used to complete metadata the worker could not
        // carry (an old worker reports none at all; a new one may omit fields it never captured).
        SpoolPageDescriptor? pageDescriptor = null;
        PageStreamSession session = null!;
        string? tempPath = null;
        FileStream? pageFile = null;
        long written = 0;
        // In-flight reservations belong to this session instance: an identity reset replaces the
        // session (with its own accounting), so releasing this upload's reservation only affects
        // the session it reserved on and never the replacement.
        long reservedBytes = 0;
        bool sawChunk = false;
        bool sawLast = false;
        bool committed = false;
        // The next ChunkNumber the stream must carry, starting at 0. The worker numbers a page's
        // chunks strictly in sequence and lets the terminating IsLast chunk continue the sequence
        // (see PageStreamClient's upload loop), so this is the upload-direction mirror of the
        // per-page guard the worker applies to the fetch direction.
        int nextChunkNumber = 0;

        try
        {
            try
            {
                while (await requestStream.MoveNext(context.CancellationToken))
                {
                    UploadPageChunk chunk = requestStream.Current;
                    if (
                        sawChunk
                        && (
                            chunk.TaskId != taskId
                            || chunk.PageIndex != pageIndex
                            || !string.Equals(
                                chunk.ContentIdentity,
                                identity,
                                StringComparison.Ordinal
                            )
                            || !string.Equals(
                                chunk.EngineIdentity,
                                engineIdentity,
                                StringComparison.Ordinal
                            )
                            || !string.Equals(chunk.AttemptId, attemptId, StringComparison.Ordinal)
                        )
                    )
                    {
                        return new UploadPageResponse
                        {
                            Success = false,
                            Message =
                                "The page stream changed task, page, content, engine or attempt mid-upload.",
                            TaskId = taskId,
                            PageIndex = pageIndex,
                            Terminal = PageStreamRejections.ToWireTerminal(
                                PageStreamDisposition.Terminal
                            ),
                        };
                    }

                    // A chunk after the terminator means the page is already whole; appending its
                    // bytes would commit a corrupt page. Deterministic, so fail rather than restart.
                    if (sawLast)
                    {
                        return new UploadPageResponse
                        {
                            Success = false,
                            Message =
                                $"Page {chunk.PageIndex} of task {chunk.TaskId} received a chunk after the final chunk.",
                            TaskId = taskId,
                            PageIndex = pageIndex,
                            Terminal = PageStreamRejections.ToWireTerminal(
                                PageStreamDisposition.Terminal
                            ),
                        };
                    }

                    // A skipped or repeated number would assemble the page from bytes that are not
                    // the prefix the engine produced, so reject it instead of committing a silently
                    // wrong page.
                    if (chunk.ChunkNumber != nextChunkNumber)
                    {
                        return new UploadPageResponse
                        {
                            Success = false,
                            Message =
                                $"Chunk {chunk.ChunkNumber} of page {chunk.PageIndex} of task {chunk.TaskId} is out of sequence (expected {nextChunkNumber}); the page cannot be assembled from a non-contiguous stream.",
                            TaskId = taskId,
                            PageIndex = pageIndex,
                            Terminal = PageStreamRejections.ToWireTerminal(
                                PageStreamDisposition.Terminal
                            ),
                        };
                    }

                    nextChunkNumber++;

                    if (!sawChunk)
                    {
                        sawChunk = true;
                        taskId = chunk.TaskId;
                        pageIndex = chunk.PageIndex;
                        identity = chunk.ContentIdentity;
                        engineIdentity = chunk.EngineIdentity;
                        attemptId = chunk.AttemptId;

                        var uploadResolution = new PageContextResolution();
                        pageContext = await ResolvePageContextAsync(
                            taskId,
                            context.CancellationToken,
                            uploadResolution
                        );
                        if (pageContext is null)
                        {
                            (string message, PageStreamDisposition disposition) =
                                PageContextFailure(uploadResolution);
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message = message,
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(disposition),
                            };
                        }

                        if (pageContext.Kind == PageContextKind.Detect)
                        {
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message = "This task is not a page-streamed upscale task.",
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(
                                    PageStreamDisposition.Terminal
                                ),
                            };
                        }

                        if (
                            !string.Equals(pageContext.Identity, identity, StringComparison.Ordinal)
                        )
                        {
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message = "The chapter or profile changed; restart the chapter",
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(
                                    PageStreamDisposition.Retry
                                ),
                            };
                        }

                        if (pageIndex < 0 || pageIndex >= pageContext.Pages.Count)
                        {
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message =
                                    $"Page index {pageIndex} is out of range for task {taskId}",
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(
                                    PageStreamDisposition.Terminal
                                ),
                            };
                        }

                        pageDescriptor = FindPageDescriptor(pageContext, pageIndex);

                        PageStreamSession? existing = pageStreamSpool.TryGetSession(taskId);
                        if (existing is null)
                        {
                            // The manifest for this chapter was answered by another replica (or was
                            // never made). Spooling here would never finalize, so reject it loudly and
                            // non-terminally instead of silently looping forever.
                            _logger.LogWarning(
                                "Rejecting an upload for task {TaskId}: no page spool on this server instance. Page streaming requires all of a chapter's RPCs to reach one replica.",
                                taskId
                            );
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message =
                                    "No page spool for this task on this server instance; the chapter must be pinned to one replica",
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(
                                    PageStreamDisposition.Retry
                                ),
                            };
                        }

                        session = existing;
                        // A non-empty attempt id must name the attempt this server currently holds:
                        // the worker's page was produced against a superseded attempt (chapter reset
                        // or re-manifested), so reject it non-terminally instead of redirecting it
                        // into the new attempt. An empty id is a legacy worker and is accepted.
                        if (
                            !string.IsNullOrEmpty(attemptId)
                            && !string.Equals(
                                attemptId,
                                session.AttemptId,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message = "The page spool attempt changed; request a new manifest",
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(
                                    PageStreamDisposition.Retry
                                ),
                            };
                        }

                        // Stream straight to the spool file rather than buffering the whole page in
                        // memory: the gRPC body cap is lifted for uploads, so a large or hostile page
                        // must not drive unbounded allocation.
                        try
                        {
                            pageFile = pageStreamSpool.BeginPageWrite(
                                session,
                                pageIndex,
                                out tempPath
                            );
                        }
                        catch (PageStreamRestartException ex)
                        {
                            // The session was finalized between TryGetSession and here; restart rather
                            // than surface an opaque gRPC Unknown.
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message = ex.Message,
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(
                                    PageStreamDisposition.Retry
                                ),
                            };
                        }
                    }

                    if (!chunk.Chunk.IsEmpty)
                    {
                        long length = chunk.Chunk.Length;
                        if (written + length > MaxPageBytes)
                        {
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message =
                                    $"Page {pageIndex} of task {taskId} exceeds the maximum page size.",
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(
                                    PageStreamDisposition.Terminal
                                ),
                            };
                        }

                        // Reserve against the per-task budget before writing, so concurrent uploads
                        // cannot each fill temp before any committed-byte check runs.
                        ReserveInFlightResult reservation = pageStreamSpool.TryReserveInFlight(
                            session,
                            pageIndex,
                            length,
                            out _
                        );
                        if (reservation != ReserveInFlightResult.Reserved)
                        {
                            // OverBudget is deterministic: the committed total plus this page already
                            // exceeds the per-task cap even with zero in-flight reservations, so
                            // retrying can never succeed. TransientlyFull reflects only peers'
                            // in-flight reservations, which will commit or release; restart so a page
                            // that would fit is not dropped along with the whole spool.
                            PageStreamDisposition disposition =
                                reservation == ReserveInFlightResult.OverBudget
                                    ? PageStreamDisposition.Terminal
                                    : PageStreamDisposition.Retry;
                            return new UploadPageResponse
                            {
                                Success = false,
                                Message =
                                    reservation == ReserveInFlightResult.OverBudget
                                        ? $"Task {taskId} exceeds the maximum spooled size."
                                        : "The spool budget is temporarily exhausted; restart the chapter.",
                                TaskId = taskId,
                                PageIndex = pageIndex,
                                Terminal = PageStreamRejections.ToWireTerminal(disposition),
                            };
                        }

                        reservedBytes += length;
                        written += length;
                        await pageFile!.WriteAsync(chunk.Chunk.Memory, context.CancellationToken);
                    }

                    if (chunk.IsLast)
                    {
                        sawLast = true;
                        // Capability-gated per-page metadata: only the final chunk carries it, and
                        // only a worker that negotiated the capability sends it. Map it tolerantly —
                        // the worker is a peer, not a trusted source. A message field has no
                        // generated Has* property; presence is the null check itself.
                        if (chunk.PageUpscaleMetadata is { } wirePageMetadata)
                        {
                            pageMetadata = MapPageUpscaleMetadata(
                                wirePageMetadata,
                                pageIndex,
                                pageDescriptor
                            );
                        }
                    }
                }
            }
            finally
            {
                // Drain any remaining chunks before returning: the client is still writing the page
                // and may otherwise fault on a write before it can read our (often non-terminal)
                // response, which it would misclassify as a permanent failure and delete the spool.
                await DrainRequestStreamAsync(requestStream, context.CancellationToken);
            }

            if (!sawChunk || taskId == 0)
            {
                return new UploadPageResponse
                {
                    Success = false,
                    Message = "No page data received",
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
                };
            }

            // A gracefully-closed but incomplete stream would otherwise be committed as a whole
            // page; require the explicit terminator the worker sends after the last data chunk.
            if (!sawLast)
            {
                return new UploadPageResponse
                {
                    Success = false,
                    Message = "The page upload ended before the final chunk.",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
                };
            }

            if (written == 0)
            {
                return new UploadPageResponse
                {
                    Success = false,
                    Message = "The page upload contained no data.",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
                };
            }

            try
            {
                await pageFile!.DisposeAsync();
                pageFile = null;
                // Journal the page's execution metadata with the page. A worker that reported none
                // (legacy, or nothing captured) still gets a degraded record — page index, worker
                // side and this instant — so every committed page has one to assemble from.
                CommitPageResult commitResult = pageStreamSpool.TryCommitPage(
                    session,
                    pageContext!.Identity,
                    engineIdentity,
                    pageIndex,
                    tempPath!,
                    written,
                    pageMetadata
                        ?? new SharedPageUpscaleMetadata
                        {
                            PageIndex = pageIndex,
                            ExecutionSide = UpscaleExecutionSide.Worker,
                            UpscaledAtUtc = DateTime.UtcNow,
                            // An old worker reports no metadata at all: the descriptor still names
                            // the page's entries, so the degraded record carries them while its
                            // encoding snapshot stays unknown.
                            SourceEntryName = NormalizeEntryNameOrNull(pageDescriptor?.SourceName),
                            OutputEntryName = NormalizeEntryNameOrNull(pageDescriptor?.OutputName),
                        }
                );
                if (commitResult == CommitPageResult.OverBudget)
                {
                    return new UploadPageResponse
                    {
                        Success = false,
                        Message = $"Task {taskId} exceeds the maximum spooled size.",
                        TaskId = taskId,
                        PageIndex = pageIndex,
                        Terminal = PageStreamRejections.ToWireTerminal(
                            PageStreamDisposition.Terminal
                        ),
                    };
                }

                if (commitResult != CommitPageResult.Committed)
                {
                    // The chapter, profile or engine changed while this page was in flight; drop it
                    // and let the worker restart against the new identity.
                    return new UploadPageResponse
                    {
                        Success = false,
                        Message =
                            commitResult == CommitPageResult.EngineMismatch
                                ? "The upscaling engine changed; restart the chapter"
                                : "The chapter or profile changed; restart the chapter",
                        TaskId = taskId,
                        PageIndex = pageIndex,
                        Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                    };
                }

                committed = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to store page {PageIndex} for task {TaskId}",
                    pageIndex,
                    taskId
                );
                // A local storage failure (a full disk, a flaky mount) is transient: restart the
                // chapter so the already-upscaled pages are preserved. The soft-failure cap bounds a
                // persistent failure, so it cannot spin forever. A non-I/O failure is a bug and stays
                // terminal.
                PageStreamDisposition disposition = PageStreamFinalizer.IsTransientStorageFailure(
                    ex
                )
                    ? PageStreamDisposition.Retry
                    : PageStreamDisposition.Terminal;
                return new UploadPageResponse
                {
                    Success = false,
                    Message = ex.Message,
                    TaskId = taskId,
                    PageIndex = pageIndex,
                    Terminal = PageStreamRejections.ToWireTerminal(disposition),
                };
            }
        }
        finally
        {
            if (pageFile is not null)
            {
                await pageFile.DisposeAsync();
            }

            // Release the bytes this upload reserved on this session; the committed page is
            // counted in TotalBytes. A replacement session has its own separate accounting.
            if (reservedBytes > 0)
            {
                pageStreamSpool.ReleaseInFlight(session, 0, reservedBytes);
            }

            if (!committed && tempPath is not null)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(
                        ex,
                        "Failed to delete incomplete page temp file {Temp}.",
                        tempPath
                    );
                }
            }
        }

        bool asyncFinalizeRequested = context.RequestHeaders.Any(h =>
            string.Equals(h.Key, "x-async-finalize", StringComparison.OrdinalIgnoreCase)
            && string.Equals(h.Value, "1", StringComparison.Ordinal)
        );
        if (
            scopeFactory is not null
            && asyncFinalizeRequested
            && pageStreamSpool.IsComplete(session)
        )
        {
            if (!pageStreamSpool.TryBeginAssembly(session, pageContext!.Identity))
            {
                if (
                    !string.Equals(session.Identity, pageContext.Identity, StringComparison.Ordinal)
                )
                {
                    return new UploadPageResponse
                    {
                        Success = false,
                        Message = "The chapter or profile changed; restart the chapter",
                        TaskId = taskId,
                        PageIndex = pageIndex,
                        Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                    };
                }

                if (pageStreamSpool.IsFinalized(session))
                {
                    return new UploadPageResponse
                    {
                        Success = false,
                        Message = "The chapter was finalized while uploading; restart the chapter",
                        TaskId = taskId,
                        PageIndex = pageIndex,
                        Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                    };
                }

                return new UploadPageResponse
                {
                    Success = true,
                    Message = "Another worker is assembling the chapter",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                };
            }

            // Capture only immutable/singleton state; never capture `this`, `dbContext`, or `context`.
            IServiceScopeFactory factory = scopeFactory;
            IPageSpoolStore spool = pageStreamSpool;
            PageStreamSession assemblySession = session;
            PageContext assemblyContext = pageContext;
            int assemblyTaskId = taskId;
            CancellationToken appStopping = hostLifetime?.ApplicationStopping
                ?? CancellationToken.None;

            // Free the remote worker's GPU slot immediately now that all pages are spooled and
            // server-side assembly is taking over; the task lease and entity locks stay held until
            // assembly finishes.
            taskScheduler.ReleaseWorkerSlot(assemblyTaskId);

            _ = Task.Run(async () =>
            {
                using IServiceScope scope = factory.CreateScope();
                var scopedService = ActivatorUtilities.CreateInstance<UpscalingDistributionService>(
                    scope.ServiceProvider
                );
                var scopedTaskProcessor =
                    scope.ServiceProvider.GetRequiredService<DistributedUpscaleTaskProcessor>();
                var scopedScheduler =
                    scope.ServiceProvider.GetRequiredService<UnifiedTaskScheduler>();
                var scopedLogger = scope.ServiceProvider.GetRequiredService<
                    ILogger<UpscalingDistributionService>
                >();

                using var leaseCts = CancellationTokenSource.CreateLinkedTokenSource(appStopping);
                Task leaseTask = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
                    try
                    {
                        while (await timer.WaitForNextTickAsync(leaseCts.Token))
                        {
                            scopedTaskProcessor.KeepAlive(assemblyTaskId);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Normal shutdown when assembly completes or host stops.
                    }
                });

                try
                {
                    await scopedService.AssembleUpscaledChapterAsync(
                        assemblyContext,
                        assemblySession,
                        appStopping
                    );
                    scopedService.DropPageSpool(assemblySession, PageSpoolState.Published);
                }
                catch (PageStreamRestartException ex)
                {
                    scopedLogger.LogWarning(
                        ex,
                        "Async assembly restart requested for task {TaskId}.",
                        assemblyTaskId
                    );
                    if (ex.ResetSpool)
                    {
                        scopedService.DropPageSpool(assemblySession, PageSpoolState.Abandoned);
                    }
                    else
                    {
                        spool.ForgetMissingPages(assemblySession);
                    }

                    bool released = await scopedScheduler.ReleaseTaskForPauseAsync(
                        assemblyTaskId,
                        $"Assembly restart requested: {ex.Message}",
                        CancellationToken.None
                    );
                    if (!released)
                    {
                        scopedLogger.LogDebug(
                            "Task {TaskId} was not released for pause after assembly restart.",
                            assemblyTaskId
                        );
                    }
                }
                catch (Exception ex)
                    when (appStopping.IsCancellationRequested
                        || ex is OperationCanceledException
                        || PageStreamFinalizer.IsTransientStorageFailure(ex)
                    )
                {
                    scopedLogger.LogWarning(
                        ex,
                        "Async assembly interrupted for task {TaskId}; preserving spool and returning to pending.",
                        assemblyTaskId
                    );
                    bool released = await scopedScheduler.ReleaseTaskForPauseAsync(
                        assemblyTaskId,
                        "Assembly interrupted; retrying",
                        CancellationToken.None
                    );
                    if (!released)
                    {
                        scopedLogger.LogDebug(
                            "Task {TaskId} was not released for pause after interrupted assembly.",
                            assemblyTaskId
                        );
                    }
                }
                catch (Exception ex)
                {
                    scopedLogger.LogError(
                        ex,
                        "Async assembly failed terminally for task {TaskId}.",
                        assemblyTaskId
                    );
                    await scopedService.MarkTaskFailedQuietlyAsync(
                        assemblyTaskId,
                        PageStreamFinalizeTexts.UpscaleAssembly.TerminalTaskFailurePrefix
                            + ex.Message
                    );
                    scopedService.DropPageSpool(assemblySession, PageSpoolState.Abandoned);
                }
                finally
                {
                    await leaseCts.CancelAsync();
                    try
                    {
                        await leaseTask;
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on lease timer cancellation.
                    }
                    spool.EndAssembly(assemblySession);
                }
            });

            return new UploadPageResponse
            {
                Success = true,
                Message = "Page stored; chapter assembly started",
                TaskId = taskId,
                PageIndex = pageIndex,
            };
        }

        PageStreamFinalizeOutcome finalize = await _pageStreamFinalizer.FinalizeAsync(
            session,
            pageContext!.Identity,
            () => AssembleUpscaledChapterAsync(pageContext!, session, context.CancellationToken),
            DropPageSpool,
            MarkTaskFailedQuietlyAsync,
            PageStreamFinalizeTexts.UpscaleAssembly
        );

        switch (finalize.Status)
        {
            case PageStreamFinalizeStatus.NotComplete:
                return new UploadPageResponse
                {
                    Success = true,
                    Message = "Page stored",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                };

            case PageStreamFinalizeStatus.IdentityRaced:
                return new UploadPageResponse
                {
                    Success = false,
                    Message = "The chapter or profile changed; restart the chapter",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                };

            case PageStreamFinalizeStatus.Finalized:
                // The spool was finalized/removed while this upload was in flight. Reporting success
                // would tell the worker the chapter is assembled when it was discarded; restart.
                return new UploadPageResponse
                {
                    Success = false,
                    Message = "The chapter was finalized while uploading; restart the chapter",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                };

            case PageStreamFinalizeStatus.AlreadyAssembling:
                // Another worker is already assembling the completed chapter.
                return new UploadPageResponse
                {
                    Success = true,
                    Message = "Another worker is assembling the chapter",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                };

            case PageStreamFinalizeStatus.Restart:
            case PageStreamFinalizeStatus.TransientFailure:
                // Recoverable: tell the worker to restart rather than failing it terminally, so the
                // already-upscaled pages are preserved.
                return new UploadPageResponse
                {
                    Success = false,
                    Message = finalize.Message!,
                    TaskId = taskId,
                    PageIndex = pageIndex,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                };

            case PageStreamFinalizeStatus.TerminalFailure:
                // The finalizer already marked the task failed; the worker must not requeue it.
                return new UploadPageResponse
                {
                    Success = false,
                    Message = finalize.Message!,
                    TaskId = taskId,
                    PageIndex = pageIndex,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
                };

            case PageStreamFinalizeStatus.FinalizedSuccessfully:
                return new UploadPageResponse
                {
                    Success = true,
                    Message = "Chapter upscaled",
                    TaskId = taskId,
                    PageIndex = pageIndex,
                };

            // Case the success value explicitly and fail loudly on anything unhandled: a future
            // failure status added to the enum must not silently report the chapter as complete.
            default:
                throw new InvalidOperationException(
                    $"Unhandled page-stream finalize status {finalize.Status} for task {taskId}."
                );
        }
    }

    /// <summary>
    ///     Maps a worker-supplied per-page metadata record onto the shared DTO. Tolerant by design:
    ///     the worker is a peer, not a trusted source, so every field is sanitized rather than
    ///     validated — an undefined model number, a non-positive dimension, an out-of-range format
    ///     number or a non-finite factor degrades to "unknown" instead of failing the upload. The
    ///     page index comes from the chunk itself (the record's own index is advisory) and the side
    ///     is always the worker: a page-streamed page is by definition produced by the worker,
    ///     whatever the record claims. A missing or out-of-range timestamp falls back to now, so
    ///     every committed page carries one. Entry names the worker did not report (or reported
    ///     empty) are completed from the page descriptor when one is known; the encoding snapshot
    ///     is never invented — an absent optional stays null.
    /// </summary>
    private static SharedPageUpscaleMetadata MapPageUpscaleMetadata(
        ProtoPageUpscaleMetadata proto,
        int pageIndex,
        SpoolPageDescriptor? descriptor = null
    )
    {
        return new SharedPageUpscaleMetadata
        {
            PageIndex = pageIndex,
            Model = UpscaleModelMapping.FromNumeric(proto.Model),
            ModelFileName = NormalizeModelFileName(proto.ModelFileName),
            UpscalerVersion = string.IsNullOrEmpty(proto.UpscalerVersion)
                ? null
                : proto.UpscalerVersion,
            ExecutionSide = UpscaleExecutionSide.Worker,
            UpscaledAtUtc = SanitizeUpscaledAtUtc(proto),
            OriginalWidth = PositiveOrNull(proto.OriginalWidth),
            OriginalHeight = PositiveOrNull(proto.OriginalHeight),
            PreprocessedWidth = PositiveOrNull(proto.PreprocessedWidth),
            PreprocessedHeight = PositiveOrNull(proto.PreprocessedHeight),
            UpscaledWidth = PositiveOrNull(proto.UpscaledWidth),
            UpscaledHeight = PositiveOrNull(proto.UpscaledHeight),
            ScaleFactor = ScaleFactorFromProto(proto.ScaleFactor),
            MaxDimension = PositiveOrNull(proto.MaxDimension),
            MaxDimensionSelected = proto.HasMaxDimensionSelected
                ? proto.MaxDimensionSelected
                : null,
            MaxDimensionApplied = proto.HasMaxDimensionApplied ? proto.MaxDimensionApplied : null,
            SmartDownscaleFactor =
                proto.HasSmartDownscaleFactor
                && !double.IsNaN(proto.SmartDownscaleFactor)
                && !double.IsInfinity(proto.SmartDownscaleFactor)
                    ? proto.SmartDownscaleFactor
                    : null,
            IsGrayscale = proto.HasIsGrayscale ? proto.IsGrayscale : null,
            // The shared CompressionFormat numbering has no Unknown member: 0 (Avif) is a defined
            // value, so presence is carried by the proto optional and only the 0..3 range validates.
            CompressionFormat =
                proto.HasCompressionFormat && proto.CompressionFormat is >= 0 and <= 3
                    ? (SharedCompressionFormat)proto.CompressionFormat
                    : null,
            Quality = proto.HasQuality && proto.Quality >= 0 ? proto.Quality : null,
            SourceEntryName = NormalizeEntryNameOrNull(proto.SourceEntryName)
                ?? NormalizeEntryNameOrNull(descriptor?.SourceName),
            OutputEntryName = NormalizeEntryNameOrNull(proto.OutputEntryName)
                ?? NormalizeEntryNameOrNull(descriptor?.OutputName),
        };
    }

    /// <summary>A non-positive dimension reads as "unknown" rather than a zero/negative size.</summary>
    private static int? PositiveOrNull(int value) => value > 0 ? value : null;

    /// <summary>
    ///     The worker-reported instant as a UTC DateTime. The worker is a peer, not a trusted
    ///     source, and <see cref="DateTimeOffset.FromUnixTimeMilliseconds" /> throws
    ///     <see cref="ArgumentOutOfRangeException" /> for values outside the DateTime offset
    ///     range, so an out-of-range report degrades to "now" instead of failing the upload.
    /// </summary>
    private static DateTime SanitizeUpscaledAtUtc(ProtoPageUpscaleMetadata proto) =>
        SanitizeUpscaledAtUtc(proto.HasUpscaledAtUnixMs, proto.UpscaledAtUnixMs);

    /// <summary>
    ///     The timestamp sanitization on its own raw values, so the extreme/out-of-range behavior
    ///     is unit-testable without a proto message: a missing report — or one whose value
    ///     <see cref="DateTimeOffset.FromUnixTimeMilliseconds" /> rejects as out of range — falls
    ///     back to <see cref="DateTime.UtcNow" />; every accepted value maps to its exact UTC
    ///     instant. Never throws.
    /// </summary>
    internal static DateTime SanitizeUpscaledAtUtc(bool hasUpscaledAtUnixMs, long upscaledAtUnixMs)
    {
        if (!hasUpscaledAtUnixMs)
        {
            return DateTime.UtcNow;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(upscaledAtUnixMs).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTime.UtcNow;
        }
    }

    /// <summary>
    ///     Maps the proto scale factor onto the shared enum. Only the defined 1x-4x members carry
    ///     meaning; anything else (including the unspecified zero) reads as
    ///     <see cref="SharedScaleFactor.Unknown" />.
    /// </summary>
    private static SharedScaleFactor ScaleFactorFromProto(ScaleFactor proto) =>
        (int)proto is >= 1 and <= 4 ? (SharedScaleFactor)(int)proto : SharedScaleFactor.Unknown;

    /// <summary>
    ///     Reduces a model file name or path to its base name (the form the marker and DB rows
    ///     record), or null when empty. Both separators are handled because the worker may run on
    ///     either platform.
    /// </summary>
    private static string? NormalizeModelFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string normalized = fileName!.Replace('\\', '/');
        normalized = normalized[(normalized.LastIndexOf('/') + 1)..];
        return normalized.Length == 0 ? null : normalized;
    }

    /// <summary>
    ///     Normalizes a relative archive entry name to the canonical form (forward slashes, no
    ///     leading <c>./</c> or <c>/</c>), or null when empty. Directories are kept: the name is an
    ///     archive entry name, not a base name.
    /// </summary>
    private static string? NormalizeEntryNameOrNull(string? entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return null;
        }

        string normalized = PreprocessedPageMetadata.NormalizeEntryName(entryName);
        return normalized.Length == 0 ? null : normalized;
    }

    /// <summary>
    ///     Finds the descriptor for a page index within the context's pages. The builders assign
    ///     indexes sequentially, so the positional fast path is the common case; the scan keeps a
    ///     context built differently from looking the wrong page up.
    /// </summary>
    private static SpoolPageDescriptor? FindPageDescriptor(PageContext? pageContext, int pageIndex)
    {
        List<SpoolPageDescriptor>? pages = pageContext?.Pages;
        if (pages is null)
        {
            return null;
        }

        if (pageIndex >= 0 && pageIndex < pages.Count && pages[pageIndex].Index == pageIndex)
        {
            return pages[pageIndex];
        }

        return pages.FirstOrDefault(page => page.Index == pageIndex);
    }

    /// <summary>
    /// Reads and discards the rest of a rejected client-streaming upload. A client-streaming handler
    /// that returns before the client half-closes can make the client's remaining writes fault, so
    /// the client never reads the (non-terminal) response and misclassifies it as a hard failure.
    /// Draining lets the client finish and read the response. Bounded and best-effort.
    /// </summary>
    private static async Task DrainRequestStreamAsync(
        IAsyncStreamReader<UploadPageChunk> requestStream,
        CancellationToken cancellationToken
    )
    {
        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drainCts.CancelAfter(TimeSpan.FromSeconds(30));
        long drained = 0;
        try
        {
            while (await requestStream.MoveNext(drainCts.Token))
            {
                // Read to end-of-stream (not just the terminator) so the client has half-closed
                // before we return, then discard the chunk.
                drained += requestStream.Current.Chunk.Length;
                if (drained > MaxPageBytes)
                {
                    // A rejected upload is not trusted to stay small; stop rather than read forever.
                    break;
                }
            }
        }
        catch (Exception)
        {
            // The client aborted, timed out, or the stream is already closed; nothing left to drain.
        }
    }

    /// <summary>
    /// Seals one specific session (compare-and-remove) under the terminal <paramref name="state" />
    /// and removes its cached context. The attempt directory is deliberately kept on disk for the
    /// spool sweep (or for adoption); sealing is cheap, so it runs inline. Used on the finalize paths
    /// so a concurrent manifest that already replaced the task's session is not sealed by mistake.
    /// </summary>
    private void DropPageSpool(PageStreamSession session, PageSpoolState state)
    {
        if (!pageStreamSpool.SealSession(session, state))
        {
            // A concurrent manifest already replaced this session; its fresh cache entry must stay.
            return;
        }

        pageContextCache.Remove(session.TaskId);

        if (state is PageSpoolState.Published or PageSpoolState.Abandoned)
        {
            string directory = session.Directory;
            _ = Task.Run(() => pageStreamSpool.DeleteDirectory(directory));
        }
    }

    public override async Task<UploadDetectionResultResponse> UploadPageDetection(
        UploadPageDetectionRequest request,
        ServerCallContext context
    )
    {
        var resolution = new PageContextResolution();
        PageContext? pageContext = await ResolvePageContextAsync(
            request.TaskId,
            context.CancellationToken,
            resolution
        );
        if (pageContext is null)
        {
            (string message, PageStreamDisposition disposition) = PageContextFailure(resolution);
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message = message,
                Terminal = PageStreamRejections.ToWireTerminal(disposition),
            };
        }

        if (pageContext.Kind != PageContextKind.Detect)
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message = "Task is not a page-streamed detection task",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
            };
        }

        if (!string.Equals(pageContext.Identity, request.TaskIdentity, StringComparison.Ordinal))
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message = "The chapter changed; request a new manifest",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
            };
        }

        PageStreamSession? session = pageStreamSpool.TryGetSession(request.TaskId);
        if (session is null)
        {
            _logger.LogWarning(
                "Rejecting a detection result for task {TaskId}: no page spool on this server instance. Page streaming requires all of a chapter's RPCs to reach one replica.",
                request.TaskId
            );
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    "No page spool for this task on this server instance; the chapter must be pinned to one replica",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
            };
        }

        // A non-empty attempt id must name the attempt this server currently holds; an empty id is
        // a legacy worker and is accepted. A stale attempt is retryable (request a new manifest).
        if (
            !string.IsNullOrEmpty(request.AttemptId)
            && !string.Equals(request.AttemptId, session.AttemptId, StringComparison.Ordinal)
        )
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message = "The page spool attempt changed; request a new manifest",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
            };
        }

        if (request.PageIndex < 0 || request.PageIndex >= pageContext.Pages.Count)
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    $"Page index {request.PageIndex} is out of range for task {request.TaskId}",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
            };
        }

        // Size-check before allocating the byte array, matching the legacy path.
        if (Encoding.UTF8.GetByteCount(request.ResultJson) > MaxDetectionResultBytes)
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    $"The detection result for page {request.PageIndex} of task {request.TaskId} is too large.",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
            };
        }

        byte[] resultBytes = Encoding.UTF8.GetBytes(request.ResultJson);

        SplitDetectionResult? detectionResult;
        try
        {
            detectionResult = JsonSerializer.Deserialize(
                request.ResultJson,
                SharedJsonContext.Default.SplitDetectionResult
            );
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(
                ex,
                "Rejected malformed detection JSON for page {PageIndex} of task {TaskId}.",
                request.PageIndex,
                request.TaskId
            );
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    $"The detection result for page {request.PageIndex} of task {request.TaskId} is not valid JSON.",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
            };
        }

        if (detectionResult is null)
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    $"The detection result for page {request.PageIndex} of task {request.TaskId} is not valid.",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
            };
        }

        // The stored finding is keyed by the image's stem, so a result that names a different image
        // would be misattributed.
        string expectedStem = Path.GetFileNameWithoutExtension(
            pageContext.Pages[request.PageIndex].SourceName
        );
        if (string.IsNullOrEmpty(detectionResult.ImagePath))
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    $"The detection result for page {request.PageIndex} of task {request.TaskId} names a different image.",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
            };
        }

        if (
            !string.Equals(
                Path.GetFileNameWithoutExtension(detectionResult.ImagePath),
                expectedStem,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    $"The detection result for page {request.PageIndex} of task {request.TaskId} names a different image.",
                Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
            };
        }

        // Mirror the upscale path's budget reservation: several detection uploads in flight could
        // otherwise each write a full result before any committed-byte check runs.
        ReserveInFlightResult reservation = pageStreamSpool.TryReserveInFlight(
            session,
            request.PageIndex,
            resultBytes.Length,
            out _
        );
        if (reservation != ReserveInFlightResult.Reserved)
        {
            // OverBudget is deterministic; TransientlyFull only reflects peers' in-flight
            // reservations, which will commit or release, so restart rather than fail the task.
            PageStreamDisposition disposition =
                reservation == ReserveInFlightResult.OverBudget
                    ? PageStreamDisposition.Terminal
                    : PageStreamDisposition.Retry;
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message =
                    reservation == ReserveInFlightResult.OverBudget
                        ? $"Task {request.TaskId} exceeds the maximum spooled size."
                        : "The spool budget is temporarily exhausted; restart the chapter.",
                Terminal = PageStreamRejections.ToWireTerminal(disposition),
            };
        }

        CommitPageResult commitResult;
        string resultTemp = string.Empty;
        try
        {
            FileStream resultFile;
            try
            {
                resultFile = pageStreamSpool.BeginPageWrite(
                    session,
                    request.PageIndex,
                    out resultTemp
                );
            }
            catch (PageStreamRestartException ex)
            {
                // The session was finalized between TryGetSession and here; restart rather than
                // surface an opaque gRPC Unknown.
                return new UploadDetectionResultResponse
                {
                    Success = false,
                    Message = ex.Message,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                };
            }

            try
            {
                await using (resultFile)
                {
                    await resultFile.WriteAsync(resultBytes, context.CancellationToken);
                }
            }
            catch
            {
                DeleteTempQuietly(resultTemp);
                throw;
            }

            try
            {
                commitResult = pageStreamSpool.TryCommitPage(
                    session,
                    pageContext.Identity,
                    request.EngineIdentity,
                    request.PageIndex,
                    resultTemp,
                    resultBytes.Length
                );
            }
            catch
            {
                DeleteTempQuietly(resultTemp);
                throw;
            }
        }
        finally
        {
            pageStreamSpool.ReleaseInFlight(session, 0, resultBytes.Length);
        }

        if (commitResult != CommitPageResult.Committed)
        {
            DeleteTempQuietly(resultTemp);

            // Over-budget is deterministic; an identity/engine change should restart.
            PageStreamDisposition disposition =
                commitResult == CommitPageResult.OverBudget
                    ? PageStreamDisposition.Terminal
                    : PageStreamDisposition.Retry;
            return new UploadDetectionResultResponse
            {
                Success = false,
                Message = commitResult switch
                {
                    CommitPageResult.OverBudget =>
                        $"Task {request.TaskId} exceeds the maximum spooled size.",
                    CommitPageResult.EngineMismatch =>
                        "The detector changed; request a new manifest",
                    _ => "The chapter changed; request a new manifest",
                },
                Terminal = PageStreamRejections.ToWireTerminal(disposition),
            };
        }

        PageStreamFinalizeOutcome finalize = await _pageStreamFinalizer.FinalizeAsync(
            session,
            pageContext.Identity,
            () => FinalizeDetectionAsync(pageContext, session),
            DropPageSpool,
            MarkTaskFailedQuietlyAsync,
            PageStreamFinalizeTexts.DetectionFinalize
        );

        switch (finalize.Status)
        {
            case PageStreamFinalizeStatus.NotComplete:
                return new UploadDetectionResultResponse
                {
                    Success = true,
                    Message = "Result stored",
                };

            case PageStreamFinalizeStatus.IdentityRaced:
                return new UploadDetectionResultResponse
                {
                    Success = false,
                    Message = "The chapter or profile changed; restart the chapter",
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                };

            case PageStreamFinalizeStatus.Finalized:
                // The spool was finalized/removed while this upload was in flight. Reporting success
                // would tell the worker the discarded chapter is done; restart instead.
                return new UploadDetectionResultResponse
                {
                    Success = false,
                    Message = "The chapter was finalized while uploading; restart the chapter",
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                };

            case PageStreamFinalizeStatus.AlreadyAssembling:
                return new UploadDetectionResultResponse
                {
                    Success = true,
                    Message = "Detection results are already being finalized",
                };

            case PageStreamFinalizeStatus.Restart:
            case PageStreamFinalizeStatus.TransientFailure:
                // Recoverable (source changed, a spooled result is missing, a reset, or a storage
                // failure): restart rather than failing terminally.
                return new UploadDetectionResultResponse
                {
                    Success = false,
                    Message = finalize.Message!,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Retry),
                };

            case PageStreamFinalizeStatus.TerminalFailure:
                // The finalizer already marked the task failed; the worker must not requeue it.
                return new UploadDetectionResultResponse
                {
                    Success = false,
                    Message = finalize.Message!,
                    Terminal = PageStreamRejections.ToWireTerminal(PageStreamDisposition.Terminal),
                };

            case PageStreamFinalizeStatus.FinalizedSuccessfully:
                return new UploadDetectionResultResponse
                {
                    Success = true,
                    Message = "Detection results processed",
                };

            // Case the success value explicitly and fail loudly on anything unhandled: a future
            // failure status added to the enum must not silently report the chapter as complete.
            default:
                throw new InvalidOperationException(
                    $"Unhandled page-stream finalize status {finalize.Status}."
                );
        }
    }

    /// <summary>
    /// Reads the spooled per-page detection results and finalizes the chapter's findings. Used both
    /// when the last page arrives and when an already-complete stream is retried.
    /// </summary>
    private async Task FinalizeDetectionAsync(PageContext pageContext, PageStreamSession session)
    {
        // Read the spooled results under the session gate: a concurrent manifest with a changed
        // identity resets (and deletes) the session directory under the gate, so reading outside it
        // could turn a recoverable restart into an IOException. The files are small JSON. Re-validate
        // the identity under the gate too, so a reset between TryBeginAssembly and here cannot
        // attribute the new identity's results to the old detector version.
        var jsonByPage = new List<string>(pageContext.Pages.Count);
        lock (session.Gate)
        {
            if (
                session.Finalized
                || !string.Equals(session.Identity, pageContext.Identity, StringComparison.Ordinal)
            )
            {
                throw new PageStreamRestartException(
                    $"The spool for task {pageContext.Task.Id} was reset while finalizing; restart the chapter.",
                    resetSpool: true
                );
            }

            foreach (SpoolPageDescriptor page in pageContext.Pages)
            {
                string path = session.PagePath(page.Index);
                if (!File.Exists(path))
                {
                    throw new PageStreamRestartException(
                        $"Spooled detection result {page.Index} for task {pageContext.Task.Id} is missing."
                    );
                }

                jsonByPage.Add(File.ReadAllText(path));
            }
        }

        var results = new List<SplitDetectionResult>(jsonByPage.Count);
        for (int i = 0; i < jsonByPage.Count; i++)
        {
            SplitDetectionResult? result = JsonSerializer.Deserialize(
                jsonByPage[i],
                SharedJsonContext.Default.SplitDetectionResult
            );
            if (result is null)
            {
                throw new InvalidOperationException(
                    $"Spooled detection result {pageContext.Pages[i].Index} for task {pageContext.Task.Id} is invalid."
                );
            }

            results.Add(result);
        }

        await splitProcessingService.ProcessDetectionResultsAsync(
            pageContext.Chapter.Id,
            results,
            pageContext.DetectorVersion,
            CancellationToken.None
        );
        await taskProcessor.TaskCompleted(pageContext.Task.Id);
    }

    private async Task AssembleUpscaledChapterAsync(
        PageContext pageContext,
        PageStreamSession session,
        CancellationToken cancellationToken
    )
    {
        if (pageContext.Kind == PageContextKind.Repair)
        {
            await AssembleRepairedChapterAsync(pageContext, session, cancellationToken);
            return;
        }

        // A rename, merge or library move can commit while the preflight waits for the mutation
        // gate. The preflight reloads the chapter graph on each attempt and recomputes the source
        // fallback, destination, root/identity checks and destination protection from those rows.
        Chapter chapter = pageContext.Chapter;
        OriginalArchivePreflightEvaluation<AssemblyPreflightResult> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                dbContext,
                token =>
                    OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                        dbContext,
                        chapter,
                        token
                    ),
                _logger,
                EvaluateAssemblyPreflightAsync,
                cancellationToken,
                indexCache: _originalArchiveIndexCache
            );

        if (!evaluation.Succeeded || evaluation.Index is null)
        {
            string refusalReason = evaluation.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            if (refusalReason == LibraryMutationStamp.StaleLibraryMutationReason)
            {
                string transientMessage =
                    $"Deferring assembly of upscaled output for task {pageContext.Task.Id}: {refusalReason}. The spool is kept for retry.";
                _logger.LogWarning(transientMessage);
                throw new IOException(transientMessage);
            }

            string message =
                $"Refusing to assemble upscaled output for task {pageContext.Task.Id}: destination {chapter.UpscaledFullPath ?? "(none)"} was refused by the original archive protection: {refusalReason}. The original archives were preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        AssemblyPreflightResult assemblyPreflight = evaluation.Value;
        OriginalArchiveIndex protectedOriginals = evaluation.Index;
        Library? library = assemblyPreflight.Library;
        string? destination = assemblyPreflight.Destination;
        string sourcePath = assemblyPreflight.SourcePath;
        if (
            destination is null
            || library is null
            || string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
        )
        {
            string message =
                $"Refusing to assemble upscaled output for task {pageContext.Task.Id}: the chapter has no configured upscaled library root. The original archive was preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        if (assemblyPreflight.RootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            // A library whose upscaled root equals its not-upscaled root (or resolves there through
            // symlinks or a bind mount) would have the worker assemble over the only original
            // archive. A configured root that is missing/unreadable is likewise unavailable; treat
            // every non-Proceed decision as a refusal before any equality check, metadata rewrite,
            // assembly or recovery scheduling.
            string message =
                $"Refusing to assemble upscaled output for task {pageContext.Task.Id}: {assemblyPreflight.RootDecision.Reason}. The original archive was preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        if (assemblyPreflight.PathIdentity != PathIdentity.Different)
        {
            // Even with distinct library roots, a file-level symlink or unverifiable path could make
            // the source and destination the same physical archive. Refuse before any equality
            // check, metadata rewrite or assembly; preserve the original bytes and fail the task
            // without scheduling recovery.
            string message =
                $"Refusing to assemble upscaled output for task {pageContext.Task.Id}: source {sourcePath} and destination {destination} resolve to the same physical file or their identity could not be verified as distinct. The original archive was preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        if (assemblyPreflight.DestinationProtection.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to assemble upscaled output for task {pageContext.Task.Id}: destination {destination} was refused by the original archive protection: {assemblyPreflight.DestinationProtection.Reason}. The original archives were preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        // Orphan-free publish invariant (distributed publish): validate the fresh chapter row and
        // active deletion markers before any assembly/publish of this run's output. A deletion
        // commits its marker before acquiring the library gate, so a marker seen here wins the
        // race: discard this run's artifacts (temp/spool handled by the finalizer and the finally
        // below) without publishing and without integrity recovery for a deleted chapter.
        ChapterPublishGuardResult assemblyGuard =
            await ChapterPublishGuard.TryValidateChapterPublishAsync(
                dbContext,
                _deletionMarkers,
                chapter.Id,
                chapter.MangaId,
                chapter.RelativePath,
                chapter.FileName,
                cancellationToken
            );
        if (
            assemblyGuard.Outcome
            is ChapterPublishValidationOutcome.ChapterMissing
                or ChapterPublishValidationOutcome.MangaMissing
                or ChapterPublishValidationOutcome.DeletionMarked
        )
        {
            _logger.LogWarning(
                "Discarding the upscaled output for task {TaskId}: chapter {ChapterId} was deleted or is marked for deletion while its pages were streamed ({Outcome}: {Reason}). No file was published into the library.",
                pageContext.Task.Id,
                chapter.Id,
                assemblyGuard.Outcome,
                assemblyGuard.Reason
            );
            // The chapter was intentionally deleted/marked, so this run's output is discarded
            // rather than published. The task still has to leave the queue: complete it here so it
            // does not linger as in-progress (the finalizer treats a normal return as success and
            // does not mark the task itself).
            await taskProcessor.TaskCompleted(pageContext.Task.Id);
            return;
        }

        if (assemblyGuard.Outcome == ChapterPublishValidationOutcome.ChapterChanged)
        {
            string? resolvedDestination = TryResolveChangedPublishDestination(
                assemblyGuard.FreshChapter,
                library
            );
            if (resolvedDestination is null)
            {
                // The row moved somewhere the captured library cannot describe: fail safely without
                // writing the old path; a retry re-runs the preflight against the fresh row.
                string message =
                    $"Refusing to assemble upscaled output for task {pageContext.Task.Id}: the chapter row changed while its pages were streamed and the fresh row cannot be resolved against the captured library ({assemblyGuard.Reason}). No file was published.";
                _logger.LogWarning(message);
                await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
                return;
            }

            destination = resolvedDestination;
            _logger.LogInformation(
                "Chapter {ChapterId} changed while its pages were streamed for task {TaskId}; re-resolving the publish destination from the fresh row to '{Destination}'.",
                chapter.Id,
                pageContext.Task.Id,
                destination
            );
        }

        async Task<AssemblyPreflightResult> EvaluateAssemblyPreflightAsync(
            OriginalArchiveIndex index,
            Library refreshedLibrary,
            CancellationToken token
        )
        {
            token.ThrowIfCancellationRequested();
            Library? currentLibrary = chapter.Manga?.Library ?? refreshedLibrary;
            string? currentDestination = chapter.UpscaledFullPath;
            // The original archive was moved by a rename after the manifest was resolved; it holds
            // the same pages, so assemble from its new path instead of failing/restarting.
            string currentSourcePath = pageContext.SourcePath;
            if (!File.Exists(currentSourcePath) && File.Exists(chapter.NotUpscaledFullPath))
            {
                currentSourcePath = chapter.NotUpscaledFullPath;
            }

            ArchiveDecision rootDecision = new(
                ArchiveMutationDecision.Refuse,
                "the chapter has no configured upscaled library root"
            );
            PathIdentity identity = PathIdentity.Unknown;
            ArchiveDecision destinationDecision = rootDecision;
            if (
                currentLibrary is not null
                && !string.IsNullOrWhiteSpace(currentLibrary.UpscaledLibraryPath)
                && currentDestination is not null
            )
            {
                rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    currentLibrary.NotUpscaledLibraryPath,
                    currentLibrary.UpscaledLibraryPath,
                    _logger,
                    token
                );
                if (rootDecision.Action == ArchiveMutationDecision.Proceed)
                {
                    identity = ArchiveFileSafety.ClassifyPathIdentity(
                        currentSourcePath,
                        currentDestination
                    );
                    if (identity == PathIdentity.Different)
                    {
                        destinationDecision = index.Evaluate(
                            currentDestination,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            _logger
                        );
                    }
                    else
                    {
                        destinationDecision = new ArchiveDecision(
                            ArchiveMutationDecision.Refuse,
                            "source and destination paths are not verified as physically distinct"
                        );
                    }
                }
                else
                {
                    destinationDecision = new ArchiveDecision(
                        ArchiveMutationDecision.Refuse,
                        rootDecision.Reason
                    );
                }
            }

            return new AssemblyPreflightResult(
                currentLibrary,
                currentDestination,
                currentSourcePath,
                rootDecision,
                identity,
                destinationDecision
            );
        }

        IReadOnlyCollection<string> ownedSeriesTitles =
            await MangaOwnership.LoadOwnedSeriesTitlesAsync(
                dbContext,
                chapter,
                _logger,
                CancellationToken.None
            );

        bool intentionalReupscale =
            pageContext.Task.Data is UpscalePagesTask upscalePagesTask
            && upscalePagesTask.UpdateIfProfileNew;
        string expectedSeries = chapter.Manga?.PrimaryTitle ?? string.Empty;

        async Task<ArchivePublishTargetDecision> ClassifyExistingTargetAsync(
            string existingTarget,
            CancellationToken cancellationToken
        )
        {
            Library targetLibrary = chapter.Manga?.Library ?? library;
            OriginalArchiveIndex freshOriginals =
                LibraryMutationValidation.TryValidateVersionedSnapshotForExactRootReuse(
                    protectedOriginals,
                    LibraryMutationValidation.ConfiguredRoots(targetLibrary),
                    knownBatch: null,
                    out _
                )
                    ? protectedOriginals
                    : await LoadOriginalsForLibraryAsync(targetLibrary, cancellationToken);
            (bool verified, string? failureReason) =
                await UpscaledChapterFileHelper.TryVerifyAdoptableTargetAsync(
                    fileSystem,
                    metadataHandling,
                    _logger,
                    chapter,
                    sourcePath,
                    existingTarget,
                    expectedSeries,
                    ownedSeriesTitles,
                    cancellationToken,
                    freshOriginals,
                    sourcePath
                );
            if (!verified)
            {
                string reason = failureReason
                    ?? "the existing target could not be verified as this chapter's upscaled archive";
                _logger.LogWarning(
                    "Existing destination {DestinationPath} for task {TaskId} could not be strictly verified as this chapter's upscaled archive: {Reason}. Preserving it and staging the new output for integrity recovery.",
                    existingTarget,
                    pageContext.Task.Id,
                    reason
                );
                return ArchivePublishTargetDecision.PreserveAndStage(reason);
            }

            if (intentionalReupscale)
            {
                return ArchivePublishTargetDecision.ReplaceVerifiedPrevious(
                    "the existing destination was verified as this chapter's previous upscaled archive and an intentional profile update was requested"
                );
            }

            return ArchivePublishTargetDecision.AdoptExisting(
                "the existing destination was verified as this chapter's upscaled archive"
            );
        }

        string? destinationDirectory = Path.GetDirectoryName(destination);
        bool createdDestinationDirectory = false;
        LibraryMutationBatch? stagingBatch = null;
        LibraryMutationBatch? publishBatch = null;
        AtomicFileReplacement? replacement = null;
        try
        {
            string[] stagingRoots = BuildLibraryRoots(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            );
            if (stagingRoots.Length > 0)
            {
                stagingBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                    stagingRoots,
                    CancellationToken.None
                );
            }

            bool stagingTargetStrictlyUnderUpscaledRoot =
                !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                && ArchiveFileSafety.IsStrictlyUnderDirectory(
                    destination,
                    library.UpscaledLibraryPath
                );
            LibraryMutationScope stagingScope = stagingTargetStrictlyUnderUpscaledRoot
                ? LibraryMutationScope.NonOriginalOnly
                : LibraryMutationScope.OriginalArchivePaths;

            if (destinationDirectory is not null && !Directory.Exists(destinationDirectory))
            {
                stagingBatch?.MarkMutationStarting(stagingScope);
                fileSystem.CreateDirectory(destinationDirectory);
                createdDestinationDirectory = true;
            }

            // Build the CBZ in the destination directory so the final move is a same-filesystem
            // rename (atomic on Unix); deleting the old CBZ before a cross-volume move could lose
            // it if the move failed. AtomicFileReplacement also sweeps what an interrupted run left
            // behind: the spool sweeps only its own roots, so an orphan would otherwise sit in the
            // library for good. The temp archive is written under the upscaled library root, so the
            // library gate is held and the mutation marked before it is created.
            string tempCbz = Path.Combine(
                destinationDirectory ?? Path.GetTempPath(),
                $".upscaled_{pageContext.Task.Id}_{Guid.NewGuid():N}.tmp"
            );
            stagingBatch?.MarkMutationStarting(stagingScope);
            replacement = AtomicFileReplacement.BeginWithTempPath(destination, tempCbz, _logger);

            pageStreamSpool.Assemble(
                session,
                pageContext.Identity,
                sourcePath,
                pageContext.Pages,
                replacement.TempPath
            );
            // Collect the per-page execution metadata for the full marker write: every page is
            // committed by the time assembly runs, and the marker is the archive's source of truth
            // for the rows persisted after publish. A page the worker reported no metadata for
            // gets a degraded record (index, worker side, now); complete pages become strict
            // schema 2 while incomplete pages follow the writer's legacy schema-1 policy. A
            // record from an old journal or an old worker may lack the entry names; the descriptor
            // is the archive's truth for them, so the names are completed there (the encoding
            // snapshot stays unknown when it was never recorded).
            IReadOnlyDictionary<int, SharedPageUpscaleMetadata> spooledPageMetadata =
                pageStreamSpool.GetPageMetadata(session);
            List<SharedPageUpscaleMetadata> pageMetadataList = pageContext
                .Pages.Select(descriptor =>
                    spooledPageMetadata.TryGetValue(
                        descriptor.Index,
                        out SharedPageUpscaleMetadata? stored
                    )
                        ? stored with
                        {
                            PageIndex = descriptor.Index,
                            ExecutionSide = UpscaleExecutionSide.Worker,
                            SourceEntryName = stored.SourceEntryName
                                ?? NormalizeEntryNameOrNull(descriptor.SourceName),
                            OutputEntryName = stored.OutputEntryName
                                ?? NormalizeEntryNameOrNull(descriptor.OutputName),
                        }
                        : new SharedPageUpscaleMetadata
                        {
                            PageIndex = descriptor.Index,
                            ExecutionSide = UpscaleExecutionSide.Worker,
                            UpscaledAtUtc = DateTime.UtcNow,
                            SourceEntryName = NormalizeEntryNameOrNull(descriptor.SourceName),
                            OutputEntryName = NormalizeEntryNameOrNull(descriptor.OutputName),
                        }
                )
                .ToList();
            await upscalerJsonHandlingService.WriteUpscalerJsonToStagingFileAsync(
                replacement.TempPath,
                pageContext.Profile!,
                pageMetadataList,
                CancellationToken.None
            );
            fileSystem.ApplyPermissions(replacement.TempPath);

            if (stagingBatch is not null)
            {
                await stagingBatch.DisposeAsync();
                stagingBatch = null;
            }

            // Hold the library gate continuously from the pre-publish guard through the publish
            // boundary: a deletion that commits between the guard and the publish would otherwise
            // orphan this run's output for an intentionally deleted chapter. The gate is
            // non-reentrant, so this batch is released right after the publish (reconciliation and
            // the mark batch re-acquire the same roots) and again in the finally for exception paths.
            publishBatch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                BuildLibraryRoots(library.NotUpscaledLibraryPath, library.UpscaledLibraryPath),
                CancellationToken.None
            );

            // Second orphan-free check immediately before handing the built archive to the publish
            // boundary: a deletion that committed during assembly still wins — discard this run's
            // temp artifact (the finally disposes the replacement) and let the finalizer drop the
            // spool, without publishing anything into the library.
            ChapterPublishGuardResult prePublishGuard =
                await ChapterPublishGuard.TryValidateChapterPublishAsync(
                    dbContext,
                    _deletionMarkers,
                    chapter.Id,
                    chapter.MangaId,
                    chapter.RelativePath,
                    chapter.FileName,
                    CancellationToken.None
                );
            if (
                prePublishGuard.Outcome
                is ChapterPublishValidationOutcome.ChapterMissing
                    or ChapterPublishValidationOutcome.MangaMissing
                    or ChapterPublishValidationOutcome.DeletionMarked
            )
            {
                _logger.LogWarning(
                    "Discarding the assembled upscaled output for task {TaskId}: chapter {ChapterId} was deleted or is marked for deletion during assembly ({Outcome}: {Reason}). No file was published into the library.",
                    pageContext.Task.Id,
                    chapter.Id,
                    prePublishGuard.Outcome,
                    prePublishGuard.Reason
                );
                // Complete the task before discarding: a deletion that committed during assembly
                // wins, the temp artifact is dropped by the finally and the spool by the finalizer,
                // but the task row must still leave the queue instead of lingering in-progress.
                await taskProcessor.TaskCompleted(pageContext.Task.Id);
                return;
            }

            if (prePublishGuard.Outcome == ChapterPublishValidationOutcome.ChapterChanged)
            {
                string? resolvedDestination = TryResolveChangedPublishDestination(
                    prePublishGuard.FreshChapter,
                    library
                );
                if (resolvedDestination is null)
                {
                    // Fail safely like the assembly-stage guard: the built temp archive is
                    // discarded (finally) and nothing is published; the task is failed rather than
                    // writing a stale or foreign path.
                    string message =
                        $"Refusing to publish upscaled output for task {pageContext.Task.Id}: the chapter row changed during assembly and the fresh row cannot be resolved against the captured library ({prePublishGuard.Reason}). No file was published.";
                    _logger.LogWarning(message);
                    await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
                    return;
                }

                destination = resolvedDestination;
            }

            // Pre-existence signal for the mark-conflict cleanup below: only a destination this
            // run created (no pre-existing/ambiguous target) may be deleted when the chapter row
            // turns out deleted/changed after publishing. Never delete pre-existing data.
            bool destinationExistedBeforePublish = File.Exists(destination);

            // The publish boundary acquires the alias-aware exclusive gate for the staged output and
            // destination, re-evaluates original-archive protection under the lock, publishes to a
            // missing destination exclusively, and routes every existing destination through the
            // strict classifier below. It never overwrites an existing destination automatically:
            // verified targets may be adopted (or replaced with a durable backup for an intentional
            // profile update) while unverified targets are preserved and the new output is staged
            // durably.
            bool publishTargetStrictlyUnderUpscaledRoot =
                !string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
                && ArchiveFileSafety.IsStrictlyUnderDirectory(
                    destination,
                    library.UpscaledLibraryPath
                );
            var publishRequest = new ArchivePublishRequest(
                replacement.TempPath,
                destination,
                library.UpscaledLibraryPath!,
                protectedOriginals!,
                chapter.Id,
                ClassifyExistingTargetAsync,
                FreshOriginalsLoader: token => LoadOriginalsForLibraryAsync(library, token),
                MutationScope: publishTargetStrictlyUnderUpscaledRoot
                    ? LibraryMutationScope.NonOriginalOnly
                    : LibraryMutationScope.OriginalArchivePaths
            );
            UpscaledFileReconciliationResult publishResult =
                await ArchiveMutationBoundary.PublishStagedArchiveAsync(
                    publishRequest,
                    fileSystem,
                    _logger,
                    CancellationToken.None,
                    heldLibraryBatch: publishBatch
                );

            // Release the held publish gate now that the boundary has committed (or refused) the
            // publish: reconciliation and the mark batch below re-acquire the same roots and the
            // library gate is non-reentrant, so holding it across them would deadlock. The finally
            // disposes the batch only when an exception skipped this point.
            await publishBatch.DisposeAsync();
            publishBatch = null;

            if (!publishResult.IsSatisfied)
            {
                if (publishResult.Status == UpscaledReconciliationStatus.Refused)
                {
                    if (!string.IsNullOrWhiteSpace(publishResult.RecoveryPath))
                    {
                        // The boundary preserved the built archive but could not move it into place
                        // (for example a storage failure at the destination). Surface it as a transient
                        // storage error so the finalizer keeps the spool and the worker retries instead of
                        // terminally failing the chapter.
                        _logger.LogWarning(
                            "Publishing upscaled output for task {TaskId} hit a storage failure: {Reason} The spool is kept for retry.",
                            pageContext.Task.Id,
                            publishResult.Reason
                        );
                        throw new IOException(
                            publishResult.Reason
                                ?? $"publishing upscaled output for task {pageContext.Task.Id} failed"
                        );
                    }

                    string message =
                        $"Refusing to publish upscaled output for task {pageContext.Task.Id}: {publishResult.Reason} All existing files were preserved.";
                    _logger.LogError(message);
                    await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
                    return;
                }

                // A NeedsRecovery result may only complete with recovery when a durable
                // `.miwu-staged-*`/`.miwu-backup-*` artifact actually exists and is not the caller's
                // transient build temp (which AtomicFileReplacement.Dispose would delete). Anything else
                // is a storage failure: throw so the finalizer keeps the spool and retries without
                // marking the task completed.
                if (
                    !IsDurableRecoveryArtifact(
                        fileSystem,
                        publishResult.RecoveryPath,
                        replacement.TempPath
                    )
                )
                {
                    _logger.LogWarning(
                        "Publishing upscaled output for task {TaskId} returned NeedsRecovery without a durable staged/backup artifact (reported recovery path: '{RecoveryPath}'): {Reason} The spool is kept for retry.",
                        pageContext.Task.Id,
                        publishResult.RecoveryPath ?? "(none)",
                        publishResult.Reason
                    );
                    throw new IOException(
                        publishResult.Reason
                            ?? $"publishing upscaled output for task {pageContext.Task.Id} failed without a durable recovery artifact"
                    );
                }

                _logger.LogWarning(
                    "Publishing upscaled output for task {TaskId} preserved a durable recovery artifact at '{RecoveryPath}': {Reason}",
                    pageContext.Task.Id,
                    publishResult.RecoveryPath,
                    publishResult.Reason
                );
            }

            UpscaledFileReconciliationResult? reconciliation = null;
            ChapterMarkUpscaledOutcome? markConflictOutcome = null;
            if (publishResult.IsSatisfied)
            {
                string committedPath = publishResult.FinalPath ?? destination;
                // A rename may commit after the assembly destination was resolved, or while this publish
                // is finishing. Reconcile the committed/adopted archive with the chapter's current row
                // path/series instead of assuming it landed at the final canonical location.
                try
                {
                    reconciliation =
                        await UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync(
                            fileSystem,
                            metadataHandling,
                            _logger,
                            chapter,
                            committedPath,
                            token =>
                                OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                                    dbContext,
                                    chapter,
                                    token
                                ),
                            CancellationToken.None,
                            ownedSeriesTitles,
                            protectedOriginals!,
                            token =>
                                LoadOriginalsForLibraryAsync(
                                    chapter.Manga?.Library ?? library,
                                    token
                                )
                        );
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Reconciling committed upscaled output for task {TaskId} failed unexpectedly; preserving all files and leaving the chapter without marking it upscaled for integrity recovery.",
                        pageContext.Task.Id
                    );
                    reconciliation = null;
                }

                if (reconciliation is { IsSatisfied: true })
                {
                    Library? markLibrary = chapter.Manga?.Library ?? library;
                    await using LibraryMutationBatch markBatch =
                        await LibraryArchiveMutationGate.AcquireBatchAsync(
                            LibraryGraphMutationVersioning.ConfiguredRoots(markLibrary),
                            CancellationToken.None
                        );
                    ChapterMarkUpscaledOutcome markOutcome =
                        await ChapterRowWriteGuard.TryMarkUpscaledAsync(
                            dbContext,
                            chapter,
                            pageContext.Profile!.Id,
                            CancellationToken.None
                        );
                    if (markOutcome == ChapterMarkUpscaledOutcome.Updated)
                    {
                        markBatch.MarkNonOriginalMutationStarting();
                        markBatch.PublishMutationVersion();
                        // The output is published, reconciled and the row marked: the per-page rows
                        // can now be persisted. Nothing is written on a failed publish/mark — those
                        // paths leave the chapter unmarked for integrity recovery instead.
                        await PersistStreamedChapterPageMetadataAsync(
                            chapter,
                            publishResult,
                            committedPath,
                            pageMetadataList
                        );
                        await taskProcessor.TaskCompleted(pageContext.Task.Id);
                        _ = chapterChangedNotifier.Notify(chapter, true);
                        return;
                    }

                    markConflictOutcome = markOutcome;

                    // If this run created the destination file itself (it did not exist before the
                    // publish and the boundary committed to exactly this path) and the row was
                    // deleted/changed concurrently: remove only that file under the still-held
                    // mark batch and discard this run's output instead of preserving files for an
                    // intentionally deleted chapter or scheduling integrity recovery for it.
                    // Pre-existing/ambiguous destinations always fall through to preserve + recovery.
                    string committedDestination = publishResult.FinalPath ?? destination;
                    bool destinationCreatedThisRun =
                        !destinationExistedBeforePublish
                        && string.Equals(
                            committedDestination,
                            destination,
                            StringComparison.Ordinal
                        );
                    if (
                        destinationCreatedThisRun
                        && !string.IsNullOrWhiteSpace(markLibrary.UpscaledLibraryPath)
                    )
                    {
                        try
                        {
                            OriginalArchiveIndex markOriginals = await LoadOriginalsForLibraryAsync(
                                markLibrary,
                                CancellationToken.None
                            );
                            ArchiveDecision deleteDecision =
                                await ArchiveMutationBoundary.DeleteFileWithHeldLibraryGateAsync(
                                    markBatch,
                                    committedDestination,
                                    markLibrary.UpscaledLibraryPath!,
                                    _logger,
                                    markOriginals,
                                    chapter.Id,
                                    operationTargetsOwnOriginal: false,
                                    deleteFile: null,
                                    CancellationToken.None,
                                    invalidateProtectedOriginals: false
                                );
                            if (deleteDecision.Action == ArchiveMutationDecision.Proceed)
                            {
                                _logger.LogWarning(
                                    "Chapter {ChapterId} was {Outcome} concurrently after the upscaled output for task {TaskId} was published; deleted this run's created destination '{Destination}' under the held gate. No integrity recovery was scheduled for the intentionally deleted chapter.",
                                    chapter.Id,
                                    markOutcome == ChapterMarkUpscaledOutcome.Deleted
                                        ? "deleted"
                                        : "changed",
                                    pageContext.Task.Id,
                                    committedDestination
                                );
                                await taskProcessor.TaskCompleted(pageContext.Task.Id);
                                return;
                            }

                            _logger.LogWarning(
                                "Chapter {ChapterId} was {Outcome} concurrently after the upscaled output for task {TaskId} was published, but this run's created destination '{Destination}' could not be deleted: {Reason}. It was preserved and integrity recovery will be scheduled.",
                                chapter.Id,
                                markOutcome == ChapterMarkUpscaledOutcome.Deleted
                                    ? "deleted"
                                    : "changed",
                                pageContext.Task.Id,
                                committedDestination,
                                deleteDecision.Reason
                                    ?? "the delete boundary refused without a reason"
                            );
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(
                                ex,
                                "Chapter {ChapterId} was {Outcome} concurrently after the upscaled output for task {TaskId} was published, but deleting this run's created destination '{Destination}' failed. It was preserved and integrity recovery will be scheduled.",
                                chapter.Id,
                                markOutcome == ChapterMarkUpscaledOutcome.Deleted
                                    ? "deleted"
                                    : "changed",
                                pageContext.Task.Id,
                                committedDestination
                            );
                        }
                    }

                    _logger.LogWarning(
                        "Could not mark chapter {ChapterId} upscaled for task {TaskId}: its row was {Outcome} concurrently after reconciliation. All files were preserved, the chapter was not overwritten, and integrity recovery was scheduled.",
                        chapter.Id,
                        pageContext.Task.Id,
                        markOutcome == ChapterMarkUpscaledOutcome.Deleted ? "deleted" : "changed"
                    );
                }
            }

            // Never falsely mark the chapter upscaled on a conflict/unreconciled/staged-only result. Keep
            // the database flags as they actually are, preserve every file, and hand it to integrity
            // recovery before completing the task without claiming success.
            string nonSuccessReason =
                markConflictOutcome is { } conflictOutcome
                    ? $"the chapter row was {(conflictOutcome == ChapterMarkUpscaledOutcome.Deleted ? "deleted" : "changed")} concurrently while marking the upscaled output"
                : publishResult.IsSatisfied
                    ? reconciliation?.Reason ?? "the reconciliation helper returned no result"
                : publishResult.Reason ?? "the publish boundary did not complete the publish";

            Library? recoveryLibrary = chapter.Manga?.Library ?? library;
            try
            {
                Library? reloadedLibrary =
                    await OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                        dbContext,
                        chapter,
                        CancellationToken.None
                    );
                if (reloadedLibrary is null)
                {
                    _logger.LogWarning(
                        "Chapter {ChapterId} or its manga/library row no longer exists after reconciliation did not complete for task {TaskId}; scheduling integrity recovery with the captured library.",
                        chapter.Id,
                        pageContext.Task.Id
                    );
                }
                else
                {
                    recoveryLibrary = reloadedLibrary;
                }
            }
            catch (Exception reloadEx)
            {
                _logger.LogWarning(
                    reloadEx,
                    "Could not reload chapter {ChapterId} after reconciliation did not complete for task {TaskId}; scheduling integrity recovery with the current tracked library.",
                    chapter.Id,
                    pageContext.Task.Id
                );
            }

            _logger.LogWarning(
                "Upscaled chapter output for task {TaskId} could not be published/reconciled: {Reason} All files were preserved and the chapter was left for integrity recovery.",
                pageContext.Task.Id,
                nonSuccessReason
            );
            await taskProcessor.EnqueueIntegrityRecoveryAsync(recoveryLibrary);
            await taskProcessor.TaskCompleted(pageContext.Task.Id);
            _ = chapterChangedNotifier.Notify(chapter, true);
        }
        finally
        {
            replacement?.Dispose();
            if (stagingBatch is not null)
            {
                await stagingBatch.DisposeAsync();
            }

            if (publishBatch is not null)
            {
                await publishBatch.DisposeAsync();
            }

            if (createdDestinationDirectory && !string.IsNullOrEmpty(destinationDirectory))
            {
                await CleanupCreatedDestinationDirectoryAsync(
                    library,
                    destinationDirectory,
                    _logger
                );
            }
        }
    }

    /// <summary>
    ///     Re-resolves the publish destination from a changed chapter row (rename/merge). Returns
    ///     the fresh destination only when the fresh row still belongs to the same upscaled library
    ///     root as the captured library; a null result means the caller must fail safely instead of
    ///     writing a stale or foreign path.
    /// </summary>
    private static string? TryResolveChangedPublishDestination(
        ChapterPublishGuardSnapshot? fresh,
        Library library
    )
    {
        if (
            fresh is null
            || string.IsNullOrWhiteSpace(fresh.UpscaledLibraryPath)
            || string.IsNullOrWhiteSpace(library.UpscaledLibraryPath)
            || !string.Equals(
                fresh.UpscaledLibraryPath,
                library.UpscaledLibraryPath,
                StringComparison.Ordinal
            )
        )
        {
            return null;
        }

        return Path.Combine(fresh.UpscaledLibraryPath, fresh.RelativePath);
    }

    /// <summary>
    ///     Persists the chapter's per-page rows after its upscaled output was published and the row
    ///     marked. A publish that adopted an existing destination kept that archive's own marker, so
    ///     the rows are synced from the marker on disk; a published staged archive carries the marker
    ///     just written, so the rows are written from the collected metadata directly (the archive
    ///     path also upserts the sync state in the same step). Failures are logged and swallowed:
    ///     the archive and its marker are the source of truth, and the rows are a projection the
    ///     marker sync can rebuild.
    /// </summary>
    private async Task PersistStreamedChapterPageMetadataAsync(
        Chapter chapter,
        UpscaledFileReconciliationResult publishResult,
        string committedPath,
        IReadOnlyList<SharedPageUpscaleMetadata> pages
    )
    {
        try
        {
            if (publishResult.Status == UpscaledReconciliationStatus.AlreadySatisfied)
            {
                ChapterUpscaleSyncResult sync = await chapterUpscaleSyncService.SyncChapterAsync(
                    chapter.Id,
                    committedPath,
                    CancellationToken.None
                );
                _logger.LogDebug(
                    "Synced per-page upscale metadata for chapter {ChapterId} from the adopted archive's marker: {Outcome} ({PagesWritten} page(s) written).",
                    chapter.Id,
                    sync.Outcome,
                    sync.PagesWritten
                );
            }
            else
            {
                await chapterUpscaleMetadataService.ReplaceChapterPageMetadataAsync(
                    chapter.Id,
                    pages,
                    committedPath,
                    CancellationToken.None
                );
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to persist per-page upscale metadata for chapter {ChapterId} after publishing its upscaled output at '{Path}'; the archive and its marker remain the source of truth.",
                chapter.Id,
                committedPath
            );
        }
    }

    /// <summary>
    /// Removes a destination directory created by this run only while it is still empty. A directory
    /// under a configured library root is removed under a held, marked library mutation batch (with
    /// the emptiness re-checked under the gate) so the deletion is serialized with other library
    /// writers and publishes a mutation version only when something is actually removed. Cleanup
    /// failures are logged rather than thrown so they cannot mask the original error/cancellation.
    /// </summary>
    internal static async Task CleanupCreatedDestinationDirectoryAsync(
        Library library,
        string? destinationDirectory,
        ILogger logger
    )
    {
        if (string.IsNullOrEmpty(destinationDirectory))
        {
            return;
        }

        try
        {
            string[] roots = BuildLibraryRoots(
                library.NotUpscaledLibraryPath,
                library.UpscaledLibraryPath
            );
            if (!EmptyDirectoryCleanup.IsDeletableEmptyDirectory(destinationDirectory, roots))
            {
                return;
            }

            if (!IsStrictlyUnderAnyRoot(destinationDirectory, roots))
            {
                // Outside every configured library root: scratch directory, removed only when empty.
                EmptyDirectoryCleanup.DeleteIfEmpty(destinationDirectory, logger, roots);
                return;
            }

            LibraryMutationBatch? batch = null;
            try
            {
                batch = await LibraryArchiveMutationGate.AcquireBatchAsync(
                    roots,
                    CancellationToken.None
                );
                if (!EmptyDirectoryCleanup.IsDeletableEmptyDirectory(destinationDirectory, roots))
                {
                    return;
                }

                EmptyDirectoryCleanup.DeleteIfEmpty(
                    destinationDirectory,
                    logger,
                    roots,
                    batch.MarkMutationStarting
                );
            }
            finally
            {
                if (batch is not null)
                {
                    await batch.DisposeAsync();
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not clean up created destination directory {Directory} under the library mutation gate; leaving it in place.",
                destinationDirectory
            );
        }
    }

    private static bool IsStrictlyUnderAnyRoot(string? path, string[] roots)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (string root in roots)
        {
            if (
                !string.IsNullOrWhiteSpace(root)
                && ArchiveFileSafety.IsStrictlyUnderDirectory(path, root)
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Carries the non-obvious part of a page-context resolution: whether the task itself was missing
    /// or terminal (a genuine not-found) as opposed to the chapter's source being transiently
    /// unavailable (a restart).
    /// </summary>
    private sealed class PageContextResolution
    {
        public bool TaskTerminal { get; set; }

        /// <summary>The task's source archive is corrupt (a deterministic, terminal failure).</summary>
        public bool Corrupt { get; set; }
    }

    /// <summary>gRPC status for a failed page-context resolution.</summary>
    private static Status PageContextFailureStatus(PageContextResolution resolution)
    {
        PageStreamDisposition disposition = PageStreamRejections.ForResolution(
            resolution.TaskTerminal,
            resolution.Corrupt
        );
        if (disposition == PageStreamDisposition.Retry)
        {
            return new Status(
                StatusCode.Unavailable,
                "The chapter's source is not currently available; retry the chapter"
            );
        }

        // Terminal: a corrupt archive is deterministic data loss; a gone/terminal task is not-found.
        return resolution.Corrupt
            ? new Status(StatusCode.DataLoss, "The chapter's source archive is corrupt.")
            : new Status(StatusCode.NotFound, "Task, chapter or profile not found");
    }

    /// <summary>Message and disposition for an upload response to a failed resolution.</summary>
    private static (string Message, PageStreamDisposition Disposition) PageContextFailure(
        PageContextResolution resolution
    )
    {
        PageStreamDisposition disposition = PageStreamRejections.ForResolution(
            resolution.TaskTerminal,
            resolution.Corrupt
        );
        string message =
            disposition == PageStreamDisposition.Retry
                ? "The chapter's source is not currently available; restart the chapter"
            : resolution.Corrupt ? "The chapter's source archive is corrupt."
            : "Task, chapter or profile not found";
        return (message, disposition);
    }

    private async Task<PageContext?> ResolvePageContextAsync(
        int taskId,
        CancellationToken ct,
        PageContextResolution resolution
    )
    {
        PersistedTask? task = await dbContext
            .PersistedTasks.Include(t => t.Job)
            .FirstOrDefaultAsync(t => t.Id == taskId, ct);
        if (
            task is null
            || task.Status
                is PersistedTaskStatus.Canceled
                    or PersistedTaskStatus.Completed
                    or PersistedTaskStatus.Failed
        )
        {
            // The task itself is gone or terminal: a genuine not-found, not a transient source blip.
            resolution.TaskTerminal = true;
            pageContextCache.Remove(taskId);
            return null;
        }

        try
        {
            if (task.Data is UpscalePagesTask { IsRepair: false } upscalePagesTask)
            {
                int chapterId = upscalePagesTask.ChapterId;
                int profileId = upscalePagesTask.UpscalerProfileId;
                Chapter? chapter = await LoadChapterAsync(chapterId, ct);
                if (chapter?.UpscaledFullPath is null)
                {
                    return null;
                }

                SharedUpscalerProfile? profile = await LoadProfileAsync(profileId, ct);
                if (profile is null)
                {
                    return null;
                }

                string sourcePath = chapter.NotUpscaledFullPath;
                if (!File.Exists(sourcePath))
                {
                    return null;
                }

                string identity = PageManifestBuilder.ComputeIdentity(
                    sourcePath,
                    profile,
                    ImagePreprocessingOptions.FromConfigAndProfile(_upscalerConfig, profile)
                );
                if (!TryGetCachedPages(task.Id, identity, out List<SpoolPageDescriptor> pages))
                {
                    pages = PageManifestBuilder.BuildPageDescriptors(sourcePath, profile);
                    if (pages.Count == 0)
                    {
                        return null;
                    }

                    pageContextCache.Set(
                        task.Id,
                        new PageContextCache.Entry(identity, pages, Array.Empty<string>())
                    );
                }

                return new PageContext(
                    task,
                    chapter,
                    profile,
                    pages,
                    identity,
                    sourcePath,
                    Kind: PageContextKind.Upscale
                );
            }

            if (task.Data is UpscalePagesTask { IsRepair: true } repairPagesTask)
            {
                int chapterId = repairPagesTask.ChapterId;
                int profileId = repairPagesTask.UpscalerProfileId;
                Chapter? chapter = await LoadChapterAsync(chapterId, ct);
                if (chapter?.UpscaledFullPath is null || !File.Exists(chapter.UpscaledFullPath))
                {
                    return null;
                }

                // Prefer the task's profile, which is also what the delegation response hands the worker
                // as its engine profile, so the page descriptors/identity and the produced output agree.
                // The chapter's profile is only a fallback if the task's profile was removed.
                SharedUpscalerProfile? profile = await LoadProfileAsync(profileId, ct)
                    ?? chapter.UpscalerProfile;
                if (profile is null)
                {
                    return null;
                }

                string sourcePath = chapter.NotUpscaledFullPath;
                if (!File.Exists(sourcePath))
                {
                    return null;
                }

                // The repair identity covers both files' size/mtime, the profile and the missing set, so
                // re-deriving it from the cached missing set is enough to decide whether the cached
                // context is still valid without re-running the (expensive) archive diff.
                if (
                    pageContextCache.TryGet(task.Id, out PageContextCache.Entry cached)
                    && cached.MissingPages.Count > 0
                    && string.Equals(
                        PageManifestBuilder.ComputeRepairIdentity(
                            sourcePath,
                            chapter.UpscaledFullPath,
                            profile,
                            cached.MissingPages,
                            ImagePreprocessingOptions.FromConfigAndProfile(_upscalerConfig, profile)
                        ),
                        cached.Identity,
                        StringComparison.Ordinal
                    )
                )
                {
                    return new PageContext(
                        task,
                        chapter,
                        profile,
                        cached.Pages.ToList(),
                        cached.Identity,
                        sourcePath,
                        Kind: PageContextKind.Repair
                    );
                }

                var differences = await metadataHandling.AnalyzePageDifferencesAsync(
                    sourcePath,
                    chapter.UpscaledFullPath
                );
                if (differences.Corrupt)
                {
                    // AnalyzePageDifferencesAsync reports a malformed archive as an empty result; the
                    // repair path must classify it as terminal (the handlers map Corrupt to DataLoss)
                    // rather than as a transient restart the worker retries to the soft-failure cap.
                    _logger.LogWarning(
                        "A source archive for repair task {TaskId} is corrupt.",
                        taskId
                    );
                    resolution.Corrupt = true;
                    return null;
                }

                if (differences.ReadFailed)
                {
                    // A transient read failure is not "no differences": restart (return null without
                    // Corrupt) rather than completing the repair as successful.
                    _logger.LogWarning(
                        "Could not read a source archive for repair task {TaskId}; restarting.",
                        taskId
                    );
                    return null;
                }

                if (differences.MissingPages.Count == 0)
                {
                    pageContextCache.Remove(task.Id);
                    return null;
                }

                List<SpoolPageDescriptor> pages = PageManifestBuilder.BuildRepairPageDescriptors(
                    sourcePath,
                    differences.MissingPages,
                    profile
                );
                if (pages.Count == 0)
                {
                    return null;
                }

                string repairIdentity = PageManifestBuilder.ComputeRepairIdentity(
                    sourcePath,
                    chapter.UpscaledFullPath,
                    profile,
                    differences.MissingPages,
                    ImagePreprocessingOptions.FromConfigAndProfile(_upscalerConfig, profile)
                );
                pageContextCache.Set(
                    task.Id,
                    new PageContextCache.Entry(
                        repairIdentity,
                        pages,
                        differences.MissingPages.ToList()
                    )
                );

                return new PageContext(
                    task,
                    chapter,
                    profile,
                    pages,
                    repairIdentity,
                    sourcePath,
                    Kind: PageContextKind.Repair
                );
            }

            if (task.Data is DetectSplitCandidatesTask detectTask)
            {
                Chapter? chapter = await LoadChapterAsync(detectTask.ChapterId, ct);
                if (chapter is null)
                {
                    return null;
                }

                string sourcePath = chapter.NotUpscaledFullPath;
                if (!File.Exists(sourcePath))
                {
                    return null;
                }

                string identity = PageManifestBuilder.ComputeDetectionIdentity(
                    sourcePath,
                    detectTask.DetectorVersion
                );
                if (!TryGetCachedPages(task.Id, identity, out List<SpoolPageDescriptor> pages))
                {
                    pages = PageManifestBuilder.BuildDetectionPageDescriptors(sourcePath);
                    if (pages.Count == 0)
                    {
                        return null;
                    }

                    pageContextCache.Set(
                        task.Id,
                        new PageContextCache.Entry(identity, pages, Array.Empty<string>())
                    );
                }

                return new PageContext(
                    task,
                    chapter,
                    Profile: null,
                    pages,
                    identity,
                    sourcePath,
                    Kind: PageContextKind.Detect,
                    DetectorVersion: detectTask.DetectorVersion
                );
            }

            return null;
        }
        catch (InvalidDataException ex)
        {
            // A corrupt source archive is deterministic. Surface it as terminal (the handlers map
            // Corrupt to DataLoss) instead of letting it become gRPC Unknown, which the worker treats
            // as transient and retries until the soft-failure cap.
            _logger.LogWarning(ex, "The source archive for task {TaskId} is corrupt.", taskId);
            resolution.Corrupt = true;
            return null;
        }
        catch (IOException ex)
        {
            // A truncated or locked archive that is not a structural corruption: treat it as transient
            // (Unavailable) rather than letting it surface as gRPC Unknown.
            _logger.LogWarning(ex, "Failed to read the source archive for task {TaskId}.", taskId);
            return null;
        }
    }

    /// <summary>Deletes a temp file, ignoring and logging any failure to do so.</summary>
    private void DeleteTempQuietly(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to delete a page temp file {Temp}.", tempPath);
        }
    }

    /// <summary>
    /// Largest page in the source archive for the worker's inactivity timeout, cached with the page
    /// context so a resume does not re-decode the whole archive on every manifest.
    /// </summary>
    private async Task<long> GetOrComputeMaxPagePixelsAsync(PageContext pageContext)
    {
        if (
            pageContextCache.TryGet(pageContext.Task.Id, out PageContextCache.Entry entry)
            && string.Equals(entry.Identity, pageContext.Identity, StringComparison.Ordinal)
        )
        {
            if (entry.MaxPagePixels > 0)
            {
                return entry.MaxPagePixels;
            }

            long computed = await ComputeMaxPagePixelsAsync(pageContext.SourcePath);
            entry.MaxPagePixels = computed;
            return computed;
        }

        return await ComputeMaxPagePixelsAsync(pageContext.SourcePath);
    }

    /// <summary>Largest page in the source archive, for the worker's inactivity timeout; 0 if unknown.</summary>
    private async Task<long> ComputeMaxPagePixelsAsync(string sourcePath)
    {
        try
        {
            return await imageResizeService.GetMaxPixelCountFromCbzAsync(
                sourcePath,
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not compute the max page size for {Source}.", sourcePath);
            return 0;
        }
    }

    private sealed record AssemblyPreflightResult(
        Library? Library,
        string? Destination,
        string SourcePath,
        ArchiveDecision RootDecision,
        PathIdentity PathIdentity,
        ArchiveDecision DestinationProtection
    );

    private sealed record RepairAssemblyPreflightResult(
        Library? Library,
        ArchiveDecision RootDecision,
        ArchiveDecision DestinationProtection
    );

    /// <summary>Marks a task failed, swallowing and logging any failure to do so.</summary>
    private async Task MarkTaskFailedQuietlyAsync(int taskId, string errorMessage)
    {
        try
        {
            await taskProcessor.TaskFailed(taskId, errorMessage);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to mark task {TaskId} as failed.", taskId);
        }
    }

    private bool TryGetCachedPages(int taskId, string identity, out List<SpoolPageDescriptor> pages)
    {
        if (
            pageContextCache.TryGet(taskId, out PageContextCache.Entry cached)
            && string.Equals(cached.Identity, identity, StringComparison.Ordinal)
        )
        {
            pages = cached.Pages.ToList();
            return true;
        }

        pages = null!;
        return false;
    }

    /// <summary>
    /// Finishes a page-streamed repair: builds a CBZ from the spooled missing pages and hands it to
    /// the repair service, which merges it into the existing upscaled chapter (and removes extra
    /// pages).
    /// </summary>
    private async Task AssembleRepairedChapterAsync(
        PageContext pageContext,
        PageStreamSession session,
        CancellationToken cancellationToken
    )
    {
        string? destination = null;
        if (
            pageContext.Task.Data is UpscalePagesTask { IsRepair: true }
            && !string.IsNullOrWhiteSpace(pageContext.Task.Job?.StagingKey)
        )
        {
            DurableRepairManifest? manifest = await jobStagingStore.TryReadRepairManifestAsync(
                pageContext.Task.Job.StagingKey,
                cancellationToken
            );
            destination = manifest?.UpscaledMissingCbz;
        }

        if (string.IsNullOrEmpty(destination))
        {
            // The repair was prepared by the replica that answered the manifest; a finalize landing
            // elsewhere (or after a requeue cleaned the repair files) has no state. Reset the spool so
            // the manifest re-creates it and the worker actually re-streams: a plain restart would
            // leave the completed set intact, so the manifest would report every page complete and the
            // worker would do nothing. The requeue then re-dispatches the task, which re-prepares the
            // repair state via PrepareRepairTaskForRemote.
            throw new PageStreamRestartException(
                $"No prepared repair state for task {pageContext.Task.Id}.",
                resetSpool: true
            );
        }

        Chapter chapter = pageContext.Chapter;

        // A rename, merge or library move can commit while the preflight waits for the mutation
        // gate. The preflight reloads the chapter graph on each attempt and recomputes the root
        // and destination protection decisions from the refreshed library rows.
        OriginalArchivePreflightEvaluation<RepairAssemblyPreflightResult> evaluation =
            await OriginalArchiveProtectionPreflight.EvaluateAsync(
                dbContext,
                token =>
                    OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync(
                        dbContext,
                        chapter,
                        token
                    ),
                _logger,
                EvaluateRepairAssemblyPreflightAsync,
                cancellationToken,
                indexCache: _originalArchiveIndexCache
            );

        if (!evaluation.Succeeded || evaluation.Index is null)
        {
            string refusalReason = evaluation.RefusalReason
                ?? OriginalArchiveProtectionPreflight.SessionUnavailableRefusalReason;
            if (refusalReason == LibraryMutationStamp.StaleLibraryMutationReason)
            {
                string transientMessage =
                    $"Deferring assembly of repaired output for task {pageContext.Task.Id}: {refusalReason}. The spool is kept for retry.";
                _logger.LogWarning(transientMessage);
                throw new IOException(transientMessage);
            }

            string message =
                $"Refusing to assemble repaired output for task {pageContext.Task.Id}: destination {destination} was refused by the original archive protection: {refusalReason}. All files were preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        RepairAssemblyPreflightResult repairPreflight = evaluation.Value;
        if (repairPreflight.RootDecision.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to assemble repaired output for task {pageContext.Task.Id}: {repairPreflight.RootDecision.Reason}. All files were preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        if (repairPreflight.DestinationProtection.Action != ArchiveMutationDecision.Proceed)
        {
            string message =
                $"Refusing to assemble repaired output for task {pageContext.Task.Id}: destination {destination} was refused by the original archive protection: {repairPreflight.DestinationProtection.Reason}. All files were preserved.";
            _logger.LogError(message);
            await MarkTaskFailedQuietlyAsync(pageContext.Task.Id, message);
            return;
        }

        async Task<RepairAssemblyPreflightResult> EvaluateRepairAssemblyPreflightAsync(
            OriginalArchiveIndex index,
            Library refreshedLibrary,
            CancellationToken token
        )
        {
            token.ThrowIfCancellationRequested();
            Library? currentLibrary = chapter.Manga?.Library ?? refreshedLibrary;
            ArchiveDecision rootDecision = new(
                ArchiveMutationDecision.Refuse,
                "the chapter has no library"
            );
            ArchiveDecision destinationDecision = rootDecision;
            if (currentLibrary is not null)
            {
                rootDecision = await ArchiveFileSafety.EvaluateLibraryRootAliasesAsync(
                    currentLibrary.NotUpscaledLibraryPath,
                    currentLibrary.UpscaledLibraryPath,
                    _logger,
                    token
                );
                destinationDecision =
                    rootDecision.Action == ArchiveMutationDecision.Proceed
                        ? index.Evaluate(
                            destination,
                            chapter.Id,
                            operationTargetsOwnOriginal: false,
                            _logger
                        )
                        : new ArchiveDecision(ArchiveMutationDecision.Refuse, rootDecision.Reason);
            }

            return new RepairAssemblyPreflightResult(
                currentLibrary,
                rootDecision,
                destinationDecision
            );
        }

        string? destinationDirectory = Path.GetDirectoryName(destination);
        if (destinationDirectory is not null)
        {
            fileSystem.CreateDirectory(destinationDirectory);
        }

        // Mirror the full-assembly path: build the repair CBZ beside its destination and rename it
        // into place, so a concurrent reader/merger never sees a missing or half-written archive.
        string tempCbz = Path.Combine(
            destinationDirectory ?? Path.GetTempPath(),
            $".repair_{pageContext.Task.Id}_{Guid.NewGuid():N}.tmp"
        );
        using AtomicFileReplacement replacement = AtomicFileReplacement.BeginWithTempPath(
            destination,
            tempCbz,
            _logger
        );

        // Repair descriptors are built from the missing-page list, whose order for mixed-width
        // stems is ordinal ("10" before "2"), while the strict schema-2 reader validates marker
        // pages against the archive's natural entry order. Write both the work-archive entries and
        // the marker pages in that same natural order, reindexing 0..n-1 for the marker while still
        // reading each page's spooled metadata by its original descriptor index.
        List<SpoolPageDescriptor> repairPages = pageContext
            .Pages.OrderBy(page => page.OutputName, NaturalEntryNameComparer.Instance)
            .ToList();
        pageStreamSpool.AssemblePagesOnly(
            session,
            pageContext.Identity,
            repairPages,
            replacement.TempPath
        );

        // The repair work archive carries the same per-page marker write a published chapter gets
        // (strict schema 2 for complete pages, otherwise the writer's legacy schema-1 policy), so
        // the repair merge (a later slice) can read the pages' execution metadata from it. No
        // chapter rows are written here — the merge owns the chapter's rows — and a page the worker
        // reported no metadata for gets the same degraded record the full assembly uses, including
        // the descriptor-completed entry names (the encoding snapshot stays unknown when it was
        // never recorded).
        IReadOnlyDictionary<int, SharedPageUpscaleMetadata> spooledPageMetadata =
            pageStreamSpool.GetPageMetadata(session);
        List<SharedPageUpscaleMetadata> repairPageMetadata = repairPages
            .Select(
                (descriptor, pageIndex) =>
                    spooledPageMetadata.TryGetValue(
                        descriptor.Index,
                        out SharedPageUpscaleMetadata? stored
                    )
                        ? stored with
                        {
                            PageIndex = pageIndex,
                            ExecutionSide = UpscaleExecutionSide.Worker,
                            SourceEntryName = stored.SourceEntryName
                                ?? NormalizeEntryNameOrNull(descriptor.SourceName),
                            OutputEntryName = stored.OutputEntryName
                                ?? NormalizeEntryNameOrNull(descriptor.OutputName),
                        }
                        : new SharedPageUpscaleMetadata
                        {
                            PageIndex = pageIndex,
                            ExecutionSide = UpscaleExecutionSide.Worker,
                            UpscaledAtUtc = DateTime.UtcNow,
                            SourceEntryName = NormalizeEntryNameOrNull(descriptor.SourceName),
                            OutputEntryName = NormalizeEntryNameOrNull(descriptor.OutputName),
                        }
            )
            .ToList();
        await upscalerJsonHandlingService.WriteUpscalerJsonToStagingFileAsync(
            replacement.TempPath,
            pageContext.Profile!,
            repairPageMetadata,
            CancellationToken.None
        );

        // The repair work CBZ is committed under the alias-aware chapter gate with a permit, and
        // never overwrites an existing differing temp: a same-path retry may keep a byte-identical
        // archive, but anything else refuses and preserves the existing file instead of clobbering
        // another attempt's output.
        IDisposable gate = await ChapterArchiveWriteGate.AcquireExclusiveAsync(
            [destination],
            CancellationToken.None
        );
        IDisposable permit;
        try
        {
            permit = ArchiveMutationPermit.CreateScope([destination]);
        }
        catch
        {
            gate.Dispose();
            throw;
        }

        using (ArchiveMutationLease lease = new(gate, permit))
        {
            if (File.Exists(destination) || fileSystem.FileExists(destination))
            {
                if (!ArchiveFileSafety.FilesAreByteIdentical(replacement.TempPath, destination))
                {
                    string message =
                        $"Refusing to overwrite the existing differing repair work archive '{destination}' for task {pageContext.Task.Id}; the existing archive was preserved.";
                    _logger.LogError(message);
                    throw new IOException(message);
                }

                _logger.LogInformation(
                    "Repair work archive {Destination} for task {TaskId} already exists with identical bytes; keeping it.",
                    destination,
                    pageContext.Task.Id
                );
            }
            else
            {
                replacement.CommitExclusive(fileSystem);
                if (
                    !File.Exists(destination)
                    || File.Exists(replacement.TempPath)
                    || fileSystem.FileExists(replacement.TempPath)
                )
                {
                    throw new IOException(
                        $"Committing the repair work archive to '{destination}' for task {pageContext.Task.Id} could not be verified."
                    );
                }
            }
        }

        // Runs HandleRepairTaskCompletion, which merges the missing pages into the existing
        // upscaled CBZ and marks the task complete.
        await taskProcessor.TaskCompleted(pageContext.Task.Id);
    }

    /// <summary>
    /// True only when <paramref name="recoveryPath" /> names an existing durable
    /// <c>.miwu-staged-*</c>/<c>.miwu-backup-*</c> artifact that is distinct from the caller's
    /// transient build temp. The transient temp is owned by <see cref="AtomicFileReplacement" /> and
    /// would be deleted on dispose, so it must never be treated as a durable recovery artifact.
    /// </summary>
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

    private static bool IsDurableRecoveryArtifact(
        IFileSystem fileSystem,
        string? recoveryPath,
        string transientTempPath
    )
    {
        if (string.IsNullOrWhiteSpace(recoveryPath) || string.IsNullOrWhiteSpace(transientTempPath))
        {
            return false;
        }

        try
        {
            string fullRecovery = Path.GetFullPath(recoveryPath);
            string fullTemp = Path.GetFullPath(transientTempPath);
            if (string.Equals(fullRecovery, fullTemp, StringComparison.Ordinal))
            {
                return false;
            }

            string name = Path.GetFileName(fullRecovery);
            if (
                !TempSiblingPath.IsStagedSafetyName(name)
                && !TempSiblingPath.IsBackupSafetyName(name)
            )
            {
                return false;
            }

            return fileSystem.FileExists(fullRecovery) || File.Exists(fullRecovery);
        }
        catch
        {
            return false;
        }
    }

    private async Task<Chapter?> LoadChapterAsync(int chapterId, CancellationToken ct) =>
        await dbContext
            .Chapters.Include(c => c.Manga)
                .ThenInclude(m => m.Library)
            .Include(c => c.UpscalerProfile)
            .FirstOrDefaultAsync(c => c.Id == chapterId, ct);

    private async Task<SharedUpscalerProfile?> LoadProfileAsync(
        int profileId,
        CancellationToken ct
    ) =>
        await dbContext
            .UpscalerProfiles.IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == profileId, ct);

    private static TaskType ToProtoTaskType(PageContextKind kind) =>
        kind == PageContextKind.Detect ? TaskType.SplitDetection : TaskType.Upscale;

    internal static UpscalerProfile ToProtoProfile(SharedUpscalerProfile profile) =>
        new()
        {
            Name = profile.Name,
            UpscalerMethod = profile.UpscalerMethod switch
            {
                SharedUpscalerMethod.MangaJaNai => UpscalerMethod.MangaJaNai,
                _ => UpscalerMethod.Unspecified,
            },
            CompressionFormat = profile.CompressionFormat switch
            {
                SharedCompressionFormat.Avif => CompressionFormat.Avif,
                SharedCompressionFormat.Jpg => CompressionFormat.Jpg,
                SharedCompressionFormat.Png => CompressionFormat.Png,
                SharedCompressionFormat.Webp => CompressionFormat.Webp,
                _ => CompressionFormat.Unspecified,
            },
            Quality = profile.Quality,
            ScalingFactor = profile.ScalingFactor switch
            {
                SharedScaleFactor.OneX => ScaleFactor.OneX,
                SharedScaleFactor.TwoX => ScaleFactor.TwoX,
                SharedScaleFactor.ThreeX => ScaleFactor.ThreeX,
                SharedScaleFactor.FourX => ScaleFactor.FourX,
                _ => ScaleFactor.Unspecified,
            },
        };

    private enum PageContextKind
    {
        Upscale,
        Repair,
        Detect,
    }

    private sealed record PageContext(
        PersistedTask Task,
        Chapter Chapter,
        SharedUpscalerProfile? Profile,
        List<SpoolPageDescriptor> Pages,
        string Identity,
        string SourcePath,
        PageContextKind Kind,
        int DetectorVersion = 0
    );
}
