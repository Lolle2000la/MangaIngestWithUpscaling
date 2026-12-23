using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

/// <summary>
///     Shared scaffolding for the spool tests: a unique temp spool directory per test (so parallel
///     test collections never share a root or a lock), a store factory, and small helpers for
///     building open requests and committing page bytes.
/// </summary>
internal sealed class SpoolTestEnvironment : IDisposable
{
    private readonly List<string> _tempDirectories = [];

    public string Root { get; }

    public string SpoolDirectory { get; }

    public PageSpoolStore Store { get; private set; }

    public SpoolTestEnvironment(string? softLimitBytes = null)
    {
        Root = Directory.CreateTempSubdirectory("page_spool_test").FullName;
        SpoolDirectory = Path.Combine(Root, "spool");
        Store = NewStore(softLimitBytes);
    }

    public PageSpoolStore NewStore(string? softLimitBytes = null)
    {
        PageSpoolStore store = new(
            Options.Create(
                new UpscalerConfig
                {
                    SpoolDirectory = SpoolDirectory,
                    SpoolSoftLimitBytes = softLimitBytes
                        ?? UpscalerConfig.DefaultSpoolSoftLimitBytes.ToString(),
                }
            ),
            NullLogger<PageSpoolStore>.Instance
        );
        return store;
    }

    /// <summary>Replaces the default store with one carrying a different soft limit.</summary>
    public void ResetStore(string? softLimitBytes = null) => Store = NewStore(softLimitBytes);

    public string TrackTempDirectory(string name)
    {
        string directory = Path.Combine(Root, name);
        Directory.CreateDirectory(directory);
        _tempDirectories.Add(directory);
        return directory;
    }

    public static PageSpoolOpenRequest Request(
        string taskKey = "task-1",
        string identity = "identity",
        string engineIdentity = "engine",
        string pipelineFingerprint = "pipeline",
        string sourceFingerprint = "source",
        string? destinationIdentity = null,
        long maxTaskBytes = 1024 * 1024,
        params (string Source, string Output)[] pages
    )
    {
        if (pages.Length == 0)
        {
            pages = [("1.png", "1.png"), ("2.png", "2.png")];
        }

        return new PageSpoolOpenRequest(
            taskKey,
            1,
            identity,
            engineIdentity,
            pipelineFingerprint,
            sourceFingerprint,
            destinationIdentity,
            pages
                .Select(
                    (page, index) => new PageSpoolPageDescriptor(index, page.Source, page.Output)
                )
                .ToList(),
            maxTaskBytes
        );
    }

    /// <summary>
    ///     Writes <paramref name="content"/> through the store's temp-file protocol and commits it.
    /// </summary>
    public static PageSpoolCommitResult Commit(
        PageSpoolStore store,
        PageSpoolAttempt attempt,
        int pageIndex,
        byte[] content,
        long maxBytes = 0
    )
    {
        string tempPath;
        using (FileStream stream = store.BeginPageWrite(attempt, pageIndex, out tempPath))
        {
            stream.Write(content);
        }

        return store.CommitPage(attempt, pageIndex, tempPath, maxBytes);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A test host may still hold a lock file open; the OS reclaims temp on reboot.
        }

        foreach (string directory in _tempDirectories)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }
}
