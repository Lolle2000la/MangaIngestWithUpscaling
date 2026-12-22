namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

/// <summary>
///     The process-wide spool root lock: one exclusive <c>.page-spool.lock</c> file under the spool
///     parent, held only for short critical sections (listing attempts, renaming a directory). Every
///     store instance — in this process or on this host — serialises its structural decisions through
///     it, so two openers can never create competing attempts for the same task key.
/// </summary>
public sealed class PageSpoolRootLock : IDisposable
{
    public const string LockFileName = ".page-spool.lock";

    /// <summary>How long <see cref="Acquire"/> waits for a contended lock before giving up.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly FileStream _stream;

    private PageSpoolRootLock(FileStream stream) => _stream = stream;

    /// <summary>
    ///     Acquires the root lock, retrying every <see cref="RetryDelay"/> until
    ///     <paramref name="timeout"/> elapses. Throws <see cref="PageSpoolContentionException"/> when
    ///     another owner still holds it: contention means busy, never broken, so the caller must not
    ///     work around it.
    /// </summary>
    public static PageSpoolRootLock Acquire(string spoolParent, TimeSpan? timeout = null)
    {
        Directory.CreateDirectory(spoolParent);
        string path = Path.Combine(spoolParent, LockFileName);
        TimeSpan budget = timeout ?? DefaultTimeout;
        DateTime deadline = DateTime.UtcNow + budget;

        while (true)
        {
            try
            {
                return new PageSpoolRootLock(
                    new FileStream(
                        path,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None
                    )
                );
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw new PageSpoolContentionException(
                        $"Another owner holds the page-spool root lock '{path}' for over {budget.TotalSeconds:0} s."
                    );
                }

                Thread.Sleep(RetryDelay);
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>
///     The per-attempt lock: an <c>attempt.lock</c> file inside the attempt directory, held for the
///     whole life of an open attempt. A lock that cannot be acquired means another owner is actively
///     using the attempt — the caller must neither delete it, quarantine it, nor create a competing
///     attempt next to it.
/// </summary>
public sealed class PageSpoolAttemptLock : IDisposable
{
    public const string LockFileName = "attempt.lock";

    private readonly FileStream _stream;

    private PageSpoolAttemptLock(FileStream stream) => _stream = stream;

    /// <summary>
    ///     Tries to acquire the attempt lock without waiting. Returns <see langword="null"/> when
    ///     another owner holds it.
    /// </summary>
    public static PageSpoolAttemptLock? TryAcquire(string attemptDirectory)
    {
        try
        {
            FileStream stream = new(
                Path.Combine(attemptDirectory, LockFileName),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            );
            var acquired = new PageSpoolAttemptLock(stream);
            acquired.WriteOwner();
            return acquired;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Acquires the attempt lock, throwing <see cref="PageSpoolContentionException"/> when
    ///     another owner holds it.
    /// </summary>
    public static PageSpoolAttemptLock Acquire(string attemptDirectory) =>
        TryAcquire(attemptDirectory)
        ?? throw new PageSpoolContentionException(
            $"Attempt '{attemptDirectory}' is locked by another owner."
        );

    private void WriteOwner()
    {
        try
        {
            _stream.SetLength(0);
            using StreamWriter writer = new(_stream, leaveOpen: true);
            writer.WriteLine($"pid={Environment.ProcessId}");
            writer.WriteLine($"host={Environment.MachineName}");
            writer.WriteLine($"utc={DateTime.UtcNow:O}");
            writer.Flush();
            _stream.Flush(flushToDisk: true);
        }
        catch (IOException)
        {
            // The owner stamp is diagnostic only; failing to write it must not release the lock.
        }
    }

    public void Dispose() => _stream.Dispose();
}
