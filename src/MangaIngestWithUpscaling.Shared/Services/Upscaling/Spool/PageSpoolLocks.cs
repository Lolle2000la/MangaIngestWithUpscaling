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
    public static PageSpoolRootLock Acquire(string spoolParent, TimeSpan? timeout = null) =>
        Acquire(spoolParent, timeout, onContended: null);

    /// <summary>
    ///     Attempts the root lock once with no retry or sleep and returns <see langword="null"/> when
    ///     another owner holds it. Unlike <see cref="Acquire"/> this never blocks or throws on
    ///     contention; use it for a deterministic contention probe.
    /// </summary>
    public static PageSpoolRootLock? TryAcquire(string spoolParent)
    {
        try
        {
            Directory.CreateDirectory(spoolParent);
            return new PageSpoolRootLock(
                new FileStream(
                    Path.Combine(spoolParent, LockFileName),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None
                )
            );
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The retrying acquire, with an optional contention callback invoked on every failed attempt
    ///     before the retry delay (production passes <see langword="null"/>; a test uses it to observe
    ///     that a caller is genuinely waiting on a contended lock).
    /// </summary>
    internal static PageSpoolRootLock Acquire(
        string spoolParent,
        TimeSpan? timeout,
        Action? onContended
    )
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
                onContended?.Invoke();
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
///     attempt next to it. Ownership acquisition stamps the owner into the file; short candidacy
///     checks use <see cref="TryProbe"/> so they never write, truncate or fsync the lock.
/// </summary>
public sealed class PageSpoolAttemptLock : IDisposable
{
    public const string LockFileName = "attempt.lock";

    private readonly FileStream _stream;

    private PageSpoolAttemptLock(FileStream stream) => _stream = stream;

    /// <summary>
    ///     Tries to acquire the attempt lock without waiting. Returns <see langword="null"/> when
    ///     another owner holds it. Acquiring ownership stamps the diagnostic owner information into
    ///     <c>attempt.lock</c> (truncate, write, fsync); use <see cref="TryProbe"/> for a short
    ///     candidacy check that does not own the attempt.
    /// </summary>
    public static PageSpoolAttemptLock? TryAcquire(string attemptDirectory) =>
        TryOpen(attemptDirectory, writeOwner: true);

    /// <summary>
    ///     Probes the attempt lock for a short candidacy check without taking ownership or creating
    ///     the lock file: opens an existing <c>attempt.lock</c> exclusively
    ///     (<see cref="FileShare.None"/>, <see cref="FileMode.Open"/>) but never creates, truncates,
    ///     writes or fsyncs it. Returns <see langword="false"/> when another owner holds the lock
    ///     (<paramref name="probe"/> is <see langword="null"/>). Returns <see langword="true"/> when
    ///     the attempt is unlocked: <paramref name="probe"/> is non-null when an existing lock file was
    ///     opened (the caller must dispose it before renaming the attempt directory — Windows refuses
    ///     to rename a directory with an open file inside it) and <see langword="null"/> when no lock
    ///     file existed (nothing to dispose and nothing was created). Real ownership acquisition goes
    ///     through <see cref="TryAcquire"/>/<see cref="Acquire"/> and still creates and stamps the
    ///     owner file.
    /// </summary>
    public static bool TryProbe(string attemptDirectory, out PageSpoolAttemptLock? probe)
    {
        try
        {
            FileStream stream = new(
                Path.Combine(attemptDirectory, LockFileName),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None
            );
            probe = new PageSpoolAttemptLock(stream);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // No lock file means no owner: report unlocked without creating or touching the file.
            probe = null;
            return true;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or System.Security.SecurityException
            )
        {
            // An unreadable/denied lock file cannot be proven unlocked: treat it conservatively as
            // locked so a sweep or open never deletes, quarantines or competes with an attempt it
            // cannot inspect (and one inaccessible lock cannot abort the whole probe pass).
            probe = null;
            return false;
        }
    }

    private static PageSpoolAttemptLock? TryOpen(string attemptDirectory, bool writeOwner)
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
            if (writeOwner)
            {
                acquired.WriteOwner();
            }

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
