using System.IO.Compression;
using System.Runtime.CompilerServices;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Data.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Scheduling;

/// <summary>
///     In-process transport adapter implementing <see cref="IPageWorkTransport" /> for session-based
///     dispatch, backed directly by <see cref="IPageSpoolStore" /> so a local GPU worker speaks the
///     same manifest / fetch / upload contract as a remote gRPC worker without going over the network.
///     <see cref="LocalChapterUpscaleExecutor" /> and <see cref="LocalChapterRepairExecutor" />
///     achieve durable page-level resume directly via <see cref="PageUpscaleSpoolContext" /> and
///     <see cref="PageSpoolStore" />.
/// </summary>
public sealed class InProcessPageWorkTransport(IPageSpoolStore spool) : IPageWorkTransport
{
    private const int ChunkSizeBytes = 64 * 1024;

    public Task<PageWorkManifest> GetManifestAsync(
        int taskId,
        string engineIdentity,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        PageStreamSession? session = spool.TryGetSession(taskId);
        if (session is null)
        {
            throw new InvalidOperationException(
                $"No active page-spool session found for task {taskId}."
            );
        }

        var descriptors = session
            .Attempt.Manifest.Pages.Select(p => new PageWorkDescriptor(
                p.Index,
                p.SourceName,
                p.OutputName
            ))
            .ToList();
        IReadOnlyCollection<int> completed = spool.GetCompletedPages(session);
        var manifest = new PageWorkManifest(
            TaskId: taskId,
            TaskIdentity: session.Identity,
            AttemptId: session.AttemptId,
            PipelineFingerprint: session.Attempt.Manifest.PipelineFingerprint,
            Pages: descriptors,
            CompletedPages: completed,
            Profile: null,
            Complete: spool.IsComplete(session),
            MaxPagePixels: 0,
            PreprocessingJson: string.Empty,
            DurableSpool: true
        );
        return Task.FromResult(manifest);
    }

    public async IAsyncEnumerable<PageWorkChunk> FetchPagesAsync(
        int taskId,
        string taskIdentity,
        IReadOnlyList<int> pageIndexes,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        PageStreamSession? session = spool.TryGetSession(taskId);
        if (
            session is null
            || !string.Equals(session.Identity, taskIdentity, StringComparison.Ordinal)
        )
        {
            yield break;
        }

        string? sourcePath = session.Attempt.Manifest.SourcePath;
        if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
        {
            yield break;
        }

        using ZipArchive archive = ZipFile.OpenRead(sourcePath);
        byte[] buffer = new byte[ChunkSizeBytes];

        foreach (int pageIndex in pageIndexes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PageSpoolPageDescriptor? descriptor = session.Attempt.Manifest.Pages.FirstOrDefault(p =>
                p.Index == pageIndex
            );
            if (descriptor is null)
            {
                continue;
            }

            ZipArchiveEntry? entry = archive.GetEntry(descriptor.SourceName);
            if (entry is null)
            {
                continue;
            }

            await using Stream stream = entry.Open();
            int chunkNumber = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (chunkNumber == 0)
                    {
                        yield return new PageWorkChunk(
                            taskId,
                            pageIndex,
                            chunkNumber,
                            ReadOnlyMemory<byte>.Empty,
                            IsLast: true,
                            taskIdentity
                        );
                    }

                    break;
                }

                byte[] copy = buffer.AsSpan(0, read).ToArray();
                bool isLast = read < buffer.Length;
                yield return new PageWorkChunk(
                    taskId,
                    pageIndex,
                    chunkNumber++,
                    copy,
                    isLast,
                    taskIdentity
                );
                if (isLast)
                {
                    break;
                }
            }
        }
    }

    public async Task<PageUploadOutcome> UploadPageAsync(
        int taskId,
        int pageIndex,
        string contentIdentity,
        string engineIdentity,
        string attemptId,
        ReadOnlyMemory<byte> encodedBytes,
        PageUpscaleMetadata? metadata,
        CancellationToken cancellationToken
    )
    {
        PageStreamSession? session = spool.TryGetSession(taskId);
        if (session is null)
        {
            return new PageUploadOutcome(false, Terminal: false, "Spool session no longer exists.");
        }

        if (
            !string.IsNullOrEmpty(attemptId)
            && !string.Equals(session.AttemptId, attemptId, StringComparison.Ordinal)
        )
        {
            return new PageUploadOutcome(false, Terminal: false, "Stale spool attempt id.");
        }

        if (!string.Equals(session.Identity, contentIdentity, StringComparison.Ordinal))
        {
            return new PageUploadOutcome(false, Terminal: false, "Content identity changed.");
        }

        string tempPath;
        await using (FileStream writer = spool.BeginPageWrite(session, pageIndex, out tempPath))
        {
            await writer.WriteAsync(encodedBytes, cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        CommitPageResult result = spool.TryCommitPage(
            session,
            expectedIdentity: contentIdentity,
            expectedEngineIdentity: engineIdentity,
            pageIndex: pageIndex,
            tempPath: tempPath,
            size: encodedBytes.Length,
            pageMetadata: metadata
        );

        return result == CommitPageResult.Committed
            ? new PageUploadOutcome(true, Terminal: false, "Committed")
            : new PageUploadOutcome(
                false,
                Terminal: result == CommitPageResult.OverBudget,
                result.ToString()
            );
    }

    public Task<PageUploadOutcome> UploadDetectionAsync(
        int taskId,
        int pageIndex,
        string taskIdentity,
        string engineIdentity,
        string attemptId,
        SplitDetectionResult result,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ = (pageIndex, engineIdentity, result);

        PageStreamSession? session = spool.TryGetSession(taskId);
        if (session is null)
        {
            return Task.FromResult(
                new PageUploadOutcome(false, Terminal: false, "Spool session no longer exists.")
            );
        }

        if (
            !string.IsNullOrEmpty(attemptId)
            && !string.Equals(session.AttemptId, attemptId, StringComparison.Ordinal)
        )
        {
            return Task.FromResult(
                new PageUploadOutcome(false, Terminal: false, "Stale spool attempt id.")
            );
        }

        if (!string.Equals(session.Identity, taskIdentity, StringComparison.Ordinal))
        {
            return Task.FromResult(
                new PageUploadOutcome(false, Terminal: false, "Content identity changed.")
            );
        }

        return Task.FromResult(new PageUploadOutcome(true, Terminal: false, "Accepted"));
    }
}
