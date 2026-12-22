using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageSpoolSweepTests
{
    [Fact]
    public void Sweep_StaleInterruptedAndAbandoned_CleanedRegardlessOfSoftLimit()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        DateTime old = DateTime.UtcNow.AddHours(-48);

        string staleInterrupted = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Interrupted,
            old
        );
        string staleAbandoned = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-2",
            PageSpoolState.Abandoned,
            old
        );
        string freshInterrupted = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-3",
            PageSpoolState.Interrupted,
            DateTime.UtcNow
        );

        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.Equal(2, result.DeletedCount);
        Assert.False(Directory.Exists(staleInterrupted));
        Assert.False(Directory.Exists(staleAbandoned));
        Assert.True(Directory.Exists(freshInterrupted));
        Assert.Equal(0, result.RemainingBytes);
    }

    [Fact]
    public void Sweep_UnlockedActiveCrashLeftover_CountsAsInterrupted()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");

        // A state file that still says Active but whose lock is free is a crash leftover.
        string crashed = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Active,
            DateTime.UtcNow.AddHours(-48)
        );
        string live = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-2",
            PageSpoolState.Active,
            DateTime.UtcNow
        );

        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.Equal(1, result.DeletedCount);
        Assert.False(Directory.Exists(crashed));
        Assert.True(Directory.Exists(live));
    }

    [Fact]
    public void Sweep_StalePublishedAndCommitted_ReclaimedFreshKeptAndLockedActiveProtected()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        DateTime old = DateTime.UtcNow.AddHours(-48);

        // Open the locked active attempt first: opening a fresh store runs its own lazy reconcile
        // sweep, which would otherwise reclaim the old Published/Committed attempts before this
        // test's explicit sweep observes them.
        PageSpoolAttempt active = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-active")
        );
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, active, 0, new byte[15])
        );
        AgeAttempt(active, old);

        string oldPublished = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Published,
            old,
            pageBytes: 30
        );
        string oldCommitted = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-2",
            PageSpoolState.Committed,
            old,
            pageBytes: 20
        );
        string freshPublished = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-3",
            PageSpoolState.Published,
            DateTime.UtcNow,
            pageBytes: 5
        );
        string freshCommitted = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-4",
            PageSpoolState.Committed,
            DateTime.UtcNow,
            pageBytes: 5
        );

        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.Equal(2, result.DeletedCount);
        Assert.Equal(50, result.DeletedBytes);
        Assert.False(Directory.Exists(oldPublished));
        Assert.False(Directory.Exists(oldCommitted));
        Assert.True(Directory.Exists(freshPublished));
        Assert.True(Directory.Exists(freshCommitted));
        Assert.True(Directory.Exists(active.Directory));
        Assert.Equal(15, result.ActiveBytes);
        Assert.Equal(25, result.RemainingBytes);
        Assert.Equal(25, env.Store.ApproxTotalBytes);
    }

    [Fact]
    public void Sweep_LruEviction_RenameFailureDoesNotStopLaterCandidates()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "100");
        DateTime old = DateTime.UtcNow.AddHours(-2);

        string blocked = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Committed,
            old,
            pageBytes: 60
        );
        string next = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-2",
            PageSpoolState.Committed,
            DateTime.UtcNow,
            pageBytes: 60
        );
        env.Store.RenameForDeletionBlockerForTests = directory =>
            string.Equals(directory, blocked, StringComparison.Ordinal);

        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(60, result.DeletedBytes);
        Assert.True(Directory.Exists(blocked));
        Assert.False(Directory.Exists(next));
        Assert.Equal(60, result.RemainingBytes);
        Assert.False(result.OverTarget);
    }

    [Fact]
    public void Sweep_LruEvictsOldestIdleDownToLowWater()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "100");
        DateTime old = DateTime.UtcNow.AddHours(-2);

        // Two idle attempts of 60 bytes each: 120 total over the 100 limit, so the oldest goes
        // until the total is at or below 80% (80 bytes).
        string oldest = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Committed,
            old,
            pageBytes: 60
        );
        string newest = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-2",
            PageSpoolState.Committed,
            DateTime.UtcNow,
            pageBytes: 60
        );

        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(60, result.DeletedBytes);
        Assert.Equal(60, result.RemainingBytes);
        Assert.False(Directory.Exists(oldest));
        Assert.True(Directory.Exists(newest));
        Assert.False(result.OverTarget);
        Assert.Equal(60, env.Store.ApproxTotalBytes);
    }

    [Fact]
    public void Sweep_ActiveLockedAttempt_IsProtectedAndOverTargetIsReported()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "10");
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, new byte[60])
        );

        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.True(result.OverTarget);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(60, result.ActiveBytes);
        Assert.Equal(60, result.RemainingBytes);
        Assert.True(Directory.Exists(attempt.Directory));

        // Admission stops while the spool is over the limit and everything left is active.
        Assert.Throws<PageSpoolCapacityException>(() =>
        {
            _ = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request(taskKey: "task-b"));
        });
    }

    [Fact]
    public void Sweep_DeletingLeftovers_OldReclaimedFreshKept()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");

        string taskDir = Path.Combine(env.SpoolDirectory, "task-a");
        Directory.CreateDirectory(taskDir);
        string oldLeftover = Path.Combine(taskDir, "deleting-1");
        string freshLeftover = Path.Combine(taskDir, "deleting-2");
        Directory.CreateDirectory(oldLeftover);
        Directory.CreateDirectory(freshLeftover);
        Directory.SetLastWriteTimeUtc(oldLeftover, DateTime.UtcNow.AddHours(-48));

        env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.False(Directory.Exists(oldLeftover));
        Assert.True(Directory.Exists(freshLeftover));
    }

    [Fact]
    public void Sweep_QuarantineDirectories_OldReclaimedFreshKeptAndActiveAttemptProtected()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        DateTime old = DateTime.UtcNow.AddHours(-48);
        string taskDir = Path.Combine(env.SpoolDirectory, "task-a");

        // A locked active attempt for the same task key must stay untouched and accounted. Open it
        // first: opening a fresh store performs its own lazy reconcile sweep.
        PageSpoolAttempt active = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-a")
        );
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, active, 0, new byte[40])
        );

        // An old quarantine and a fresh one, each holding committed-looking page bytes.
        string oldQuarantine = MakeQuarantine(taskDir, "quarantine-old", old, pageBytes: 30);
        string freshQuarantine = MakeQuarantine(
            taskDir,
            "quarantine-fresh",
            DateTime.UtcNow,
            pageBytes: 20
        );

        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(30, result.DeletedBytes);
        Assert.False(Directory.Exists(oldQuarantine));
        Assert.True(Directory.Exists(freshQuarantine));
        Assert.True(Directory.Exists(active.Directory));
        Assert.Equal(40, result.ActiveBytes);
        // Remaining bytes are the active attempt (40) plus the kept fresh quarantine (20).
        Assert.Equal(60, result.RemainingBytes);
        Assert.Equal(60, env.Store.ApproxTotalBytes);
    }

    [Fact]
    public void Sweep_EmptyTaskDirectories_AreReclaimed()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string stale = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Abandoned,
            DateTime.UtcNow.AddHours(-48)
        );
        string taskDir = Path.GetDirectoryName(stale)!;

        env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.False(Directory.Exists(taskDir));
    }

    [Fact]
    public void Sweep_ReconcilesApproxTotalBytesAfterCommits()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        SpoolTestEnvironment.Commit(env.Store, attempt, 0, new byte[40]);
        SpoolTestEnvironment.Commit(env.Store, attempt, 1, new byte[25]);
        Assert.Equal(65, env.Store.ApproxTotalBytes);

        // The attempt stays open (locked), so a sweep keeps its bytes accounted for.
        PageSpoolSweepResult result = env.Store.Sweep(TimeSpan.FromHours(24));
        Assert.Equal(65, result.RemainingBytes);
        Assert.Equal(65, env.Store.ApproxTotalBytes);
    }

    [Fact]
    public void Sweep_OrphanTempFiles_AreCleanedFromIdleAttempts()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string attemptDir = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Interrupted,
            DateTime.UtcNow
        );
        string orphan = Path.Combine(attemptDir, "pages", "page_00000000.cafe.tmp");
        File.WriteAllBytes(orphan, new byte[50]);

        env.Store.Sweep(TimeSpan.FromHours(24));

        Assert.False(File.Exists(orphan));
        Assert.True(Directory.Exists(attemptDir));
    }

    private static void AgeAttempt(PageSpoolAttempt attempt, DateTime touchedUtc)
    {
        File.SetLastWriteTimeUtc(attempt.StatePath, touchedUtc);
        if (File.Exists(attempt.JournalPath))
        {
            File.SetLastWriteTimeUtc(attempt.JournalPath, touchedUtc);
        }

        foreach (string file in Directory.EnumerateFiles(attempt.PagesDirectory))
        {
            File.SetLastWriteTimeUtc(file, touchedUtc);
        }

        Directory.SetLastWriteTimeUtc(attempt.PagesDirectory, touchedUtc);
        Directory.SetLastWriteTimeUtc(attempt.Directory, touchedUtc);
    }

    /// <summary>
    ///     Builds an attempt directory by hand (no lock held) with a backdated mtime, the way a
    ///     crash or an old run would leave it.
    /// </summary>
    /// <summary>
    ///     Builds a quarantined attempt directory by hand (state Quarantined, no lock held) with a
    ///     backdated timestamp, the way OpenOrAdopt leaves one aside.
    /// </summary>
    private static string MakeQuarantine(
        string taskDirectory,
        string name,
        DateTime touchedUtc,
        int pageBytes = 0
    )
    {
        string quarantineDir = Path.Combine(taskDirectory, name);
        string pagesDir = Path.Combine(quarantineDir, "pages");
        Directory.CreateDirectory(pagesDir);
        File.WriteAllText(
            Path.Combine(quarantineDir, "STATE"),
            PageSpoolState.Quarantined.ToString()
        );
        if (pageBytes > 0)
        {
            string page = Path.Combine(pagesDir, "page_00000000.bin");
            File.WriteAllBytes(page, new byte[pageBytes]);
            File.SetLastWriteTimeUtc(page, touchedUtc);
        }

        File.SetLastWriteTimeUtc(Path.Combine(quarantineDir, "STATE"), touchedUtc);
        Directory.SetLastWriteTimeUtc(pagesDir, touchedUtc);
        Directory.SetLastWriteTimeUtc(quarantineDir, touchedUtc);
        Directory.SetLastWriteTimeUtc(taskDirectory, touchedUtc);
        return quarantineDir;
    }

    private static string MakeAttempt(
        string spoolDirectory,
        string taskKey,
        string attemptName,
        PageSpoolState state,
        DateTime touchedUtc,
        int pageBytes = 0
    )
    {
        string taskDir = Path.Combine(spoolDirectory, taskKey);
        string attemptDir = Path.Combine(taskDir, attemptName);
        string pagesDir = Path.Combine(attemptDir, "pages");
        Directory.CreateDirectory(pagesDir);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), state.ToString());

        if (pageBytes > 0)
        {
            string page = Path.Combine(pagesDir, "page_00000000.bin");
            File.WriteAllBytes(page, new byte[pageBytes]);
            File.SetLastWriteTimeUtc(page, touchedUtc);
        }

        File.SetLastWriteTimeUtc(Path.Combine(attemptDir, "STATE"), touchedUtc);
        Directory.SetLastWriteTimeUtc(pagesDir, touchedUtc);
        Directory.SetLastWriteTimeUtc(attemptDir, touchedUtc);
        Directory.SetLastWriteTimeUtc(taskDir, touchedUtc);
        return attemptDir;
    }
}
