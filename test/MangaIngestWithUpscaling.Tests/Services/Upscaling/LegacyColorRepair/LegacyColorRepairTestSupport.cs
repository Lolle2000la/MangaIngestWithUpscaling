using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using NetVips;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling.LegacyColorRepair;

/// <summary>
/// Shared fixtures for the legacy colour-routing repair orchestration tests: a chapter pair
/// seeded against real temporary library roots, real decodable CBZ archives (the NetVips image
/// generators are copied from the shared analyzer tests — <c>ChapterUpscaleTestSupport.ImageBytes</c>
/// produces undecodable fake bytes and cannot feed the real analyzer), legacy marker DTOs and a
/// recording <see cref="ITaskQueue" />.
/// </summary>
internal static class LegacyColorRepairTestSupport
{
    /// <summary>A seeded library/manga/chapter triple plus its resolved source/upscaled paths.</summary>
    internal sealed record SeededChapterPair(
        Library Library,
        Manga Manga,
        Chapter Chapter,
        string SourcePath,
        string UpscaledPath
    )
    {
        /// <summary>The pair fingerprint of the two archive files as they exist right now.</summary>
        internal string CurrentPairFingerprint =>
            LegacyColorRepairFingerprint.Compute(SourcePath, UpscaledPath)
            ?? throw new InvalidOperationException(
                $"The seeded chapter pair has no fingerprint: {SourcePath} / {UpscaledPath}"
            );
    }

    /// <summary>
    /// Seeds a library/manga/chapter triple under <paramref name="root" /> with both library
    /// roots created. The chapter is upscaled by default; the archives are NOT written — the
    /// caller writes them through <see cref="WritePair" /> (or leaves them missing on purpose).
    /// </summary>
    internal static async Task<SeededChapterPair> SeedChapterPairAsync(
        ApplicationDbContext context,
        string root,
        string tag,
        bool isUpscaled = true
    )
    {
        string libraryRoot = Path.Combine(root, $"library-{tag}");
        string notUpscaledRoot = Path.Combine(libraryRoot, "original");
        string upscaledRoot = Path.Combine(libraryRoot, "upscaled");
        Directory.CreateDirectory(notUpscaledRoot);
        Directory.CreateDirectory(upscaledRoot);

        string unique = Guid.NewGuid().ToString("N");
        Library library = new()
        {
            Name = $"Library {unique}",
            NotUpscaledLibraryPath = notUpscaledRoot,
            UpscaledLibraryPath = upscaledRoot,
        };
        Manga manga = new() { PrimaryTitle = $"Manga {unique}", Library = library };
        string fileName = $"{tag}.cbz";
        string relativePath = $"Series/{fileName}";
        Chapter chapter = new()
        {
            FileName = fileName,
            RelativePath = relativePath,
            Manga = manga,
            IsUpscaled = isUpscaled,
        };
        context.Chapters.Add(chapter);
        await context.SaveChangesAsync();

        string sourcePath = Path.Combine(notUpscaledRoot, relativePath);
        string upscaledPath = Path.Combine(upscaledRoot, relativePath);
        // The chapter's relative path lives under a series subdirectory: create it up front so
        // every writer (zip or raw bytes) can drop the archives without mkdir ceremony.
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(upscaledPath)!);

        return new SeededChapterPair(library, manga, chapter, sourcePath, upscaledPath);
    }

    /// <summary>
    /// Writes the chapter's source and upscaled CBZ archives (real zip files with the given
    /// entries) at the pair's resolved paths.
    /// </summary>
    internal static void WritePair(
        SeededChapterPair pair,
        params (string EntryName, byte[] Content)[] sourceEntries
    ) => WritePair(pair, sourceEntries, sourceEntries);

    /// <summary>
    /// Writes the chapter's source and upscaled CBZ archives with distinct entries.
    /// </summary>
    internal static void WritePair(
        SeededChapterPair pair,
        (string EntryName, byte[] Content)[] sourceEntries,
        (string EntryName, byte[] Content)[] upscaledEntries
    )
    {
        WriteCbz(pair.SourcePath, sourceEntries);
        WriteCbz(pair.UpscaledPath, upscaledEntries);
    }

    /// <summary>Writes a raw-bytes file at both archive paths (a corrupt pair the analyzer must reject).</summary>
    internal static void WriteGarbagePair(SeededChapterPair pair)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(pair.SourcePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(pair.UpscaledPath)!);
        File.WriteAllBytes(pair.SourcePath, "this is not a zip file"u8);
        File.WriteAllBytes(pair.UpscaledPath, "neither is this one"u8);
    }

    internal static void WriteCbz(string path, params (string EntryName, byte[] Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            using Stream stream = archive.CreateEntry(name).Open();
            stream.Write(content, 0, content.Length);
        }
    }

    /// <summary>A valid legacy marker root (strict five fields) without a <c>pages</c> property.</summary>
    internal static UpscalerJsonDocumentDto LegacyMarker(
        int scale,
        CompressionFormat format,
        int quality
    ) =>
        new()
        {
            Name = "legacy",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = scale,
            CompressionFormat = format,
            Quality = quality,
            Pages = null,
        };

    /// <summary>Greyscale sharp image (alternating columns) as PNG: confidently grayscale.</summary>
    internal static byte[] CreateGraySharpPng(int width, int height)
    {
        using NetVips.Image image = CreateSharpImage(width, height);
        return image.PngsaveBuffer();
    }

    internal static byte[] CreateColorCheckerboardPng(int width, int height)
    {
        using NetVips.Image image = CreateColorCheckerboardImage(width, height);
        return image.PngsaveBuffer();
    }

    internal static byte[] CreateColorJpeg(int width, int height)
    {
        using NetVips.Image image = CreateColorCheckerboardImage(width, height);
        return image.JpegsaveBuffer(q: 95);
    }

    private static NetVips.Image CreateSharpImage(int width, int height)
    {
        byte[] pixels = new byte[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i % width % 2 == 0 ? 255 : 0);
        }

        return NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            1,
            NetVips.Enums.BandFormat.Uchar
        );
    }

    private static NetVips.Image CreateColorCheckerboardImage(int width, int height)
    {
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                if ((x + y) % 2 == 0)
                {
                    pixels[i] = 200;
                    pixels[i + 1] = 0;
                    pixels[i + 2] = 0;
                }
                else
                {
                    byte value = (byte)(1 + ((x * 7 + y * 13) % 250));
                    pixels[i] = value;
                    pixels[i + 1] = value;
                    pixels[i + 2] = value;
                }
            }
        }

        return NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
    }
}

/// <summary>
/// An <see cref="ITaskQueue" /> that records enqueued tasks instead of running them: the
/// orchestration under test only ever enqueues, and the tests assert on the exact task type,
/// count and payload. Thread-safe because the concurrency test enqueues from two runs at once.
/// </summary>
internal sealed class RecordingTaskQueue : ITaskQueue
{
    private readonly object _gate = new();
    private readonly List<BaseTask> _enqueued = [];

    /// <summary>A snapshot of the tasks enqueued so far, in enqueue order.</summary>
    internal IReadOnlyList<BaseTask> Enqueued
    {
        get
        {
            lock (_gate)
            {
                return [.. _enqueued];
            }
        }
    }

    /// <inheritdoc />
    public Task EnqueueAsync<T>(T taskData)
        where T : BaseTask
    {
        lock (_gate)
        {
            _enqueued.Add(taskData);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RetryAsync(PersistedTask task) =>
        throw new NotSupportedException("The orchestration tests never retry a persisted task.");

    /// <inheritdoc />
    public Task ReorderTaskAsync(PersistedTask task, int newOrder) =>
        throw new NotSupportedException("The orchestration tests never reorder a task.");

    /// <inheritdoc />
    public Task RemoveTaskAsync(PersistedTask task) =>
        throw new NotSupportedException("The orchestration tests never remove a task.");

    /// <inheritdoc />
    public Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks) =>
        throw new NotSupportedException("The orchestration tests never remove tasks.");

    /// <inheritdoc />
    public Task ReplayPendingOrFailed(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The orchestration tests never replay the queue.");

    /// <inheritdoc />
    public IReadOnlyList<PersistedTask> GetStandardSnapshot() => [];

    /// <inheritdoc />
    public IReadOnlyList<PersistedTask> GetUpscaleSnapshot() => [];

    /// <inheritdoc />
    public Task MoveToFrontAsync(
        PersistedTask task,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException("The orchestration tests never move a task.");
}

/// <summary>
/// An <see cref="ITaskQueue" /> whose first enqueue throws (and runs an optional hook first —
/// the orchestration's failed-enqueue revert must survive a caller token that dies underneath
/// it) and records every later enqueue: the reconciliation's claim revert hands the chapter
/// back, so a subsequent pass can succeed. Thread-safe like <see cref="RecordingTaskQueue" />.
/// </summary>
internal sealed class FailFirstEnqueueTaskQueue : ITaskQueue
{
    private readonly object _gate = new();
    private readonly List<BaseTask> _enqueued = [];
    private int _enqueueAttempts;

    /// <summary>Runs before the first enqueue throws.</summary>
    internal Action? OnFirstEnqueue { get; set; }

    /// <summary>A snapshot of the tasks enqueued so far, in enqueue order.</summary>
    internal IReadOnlyList<BaseTask> Enqueued
    {
        get
        {
            lock (_gate)
            {
                return [.. _enqueued];
            }
        }
    }

    /// <inheritdoc />
    public Task EnqueueAsync<T>(T taskData)
        where T : BaseTask
    {
        lock (_gate)
        {
            if (++_enqueueAttempts == 1)
            {
                OnFirstEnqueue?.Invoke();
                throw new IOException("The queue is shutting down.");
            }

            _enqueued.Add(taskData);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RetryAsync(PersistedTask task) =>
        throw new NotSupportedException("The orchestration tests never retry a persisted task.");

    /// <inheritdoc />
    public Task ReorderTaskAsync(PersistedTask task, int newOrder) =>
        throw new NotSupportedException("The orchestration tests never reorder a task.");

    /// <inheritdoc />
    public Task RemoveTaskAsync(PersistedTask task) =>
        throw new NotSupportedException("The orchestration tests never remove a task.");

    /// <inheritdoc />
    public Task RemoveTasksAsync(IEnumerable<PersistedTask> tasks) =>
        throw new NotSupportedException("The orchestration tests never remove tasks.");

    /// <inheritdoc />
    public Task ReplayPendingOrFailed(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The orchestration tests never replay the queue.");

    /// <inheritdoc />
    public IReadOnlyList<PersistedTask> GetStandardSnapshot() => [];

    /// <inheritdoc />
    public IReadOnlyList<PersistedTask> GetUpscaleSnapshot() => [];

    /// <inheritdoc />
    public Task MoveToFrontAsync(
        PersistedTask task,
        CancellationToken cancellationToken = default
    ) => throw new NotSupportedException("The orchestration tests never move a task.");
}
