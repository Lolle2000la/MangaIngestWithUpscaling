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

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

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

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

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

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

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

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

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

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(60, result.DeletedBytes);
        Assert.Equal(60, result.RemainingBytes);
        Assert.False(Directory.Exists(oldest));
        Assert.True(Directory.Exists(newest));
        Assert.False(result.OverTarget);
        Assert.Equal(60, env.Store.ApproxTotalBytes);
    }

    [Fact]
    public void Sweep_WithCustomThresholds_EvictsTerminalAttemptsBeforeResumableDownToTarget()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "100");
        DateTime older = DateTime.UtcNow.AddHours(-2);
        DateTime newer = DateTime.UtcNow.AddMinutes(-5);

        // Total is 95 bytes (below 100 soft limit, above 89 custom high-water trigger).
        // The newer Published attempt must be evicted before the older Interrupted attempt.
        string interrupted = MakeAttempt(
            env.SpoolDirectory,
            "task-interrupted",
            "attempt-1",
            PageSpoolState.Interrupted,
            older,
            pageBytes: 50
        );
        string published = MakeAttempt(
            env.SpoolDirectory,
            "task-published",
            "attempt-2",
            PageSpoolState.Published,
            newer,
            pageBytes: 45
        );

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            staleAttemptRetention: null,
            evictAboveBytes: 89,
            evictToBytes: 70,
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(45, result.DeletedBytes);
        Assert.Equal(50, result.RemainingBytes);
        Assert.False(Directory.Exists(published));
        Assert.True(Directory.Exists(interrupted));
        Assert.False(result.OverTarget);
    }

    [Fact]
    public void Sweep_PinnedTaskKey_DoesNotProtectPublishedOrAbandonedAttempt()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "100");
        env.Store.SetPinnedKeyPredicate(key =>
            string.Equals(
                key,
                PageSpoolStore.GetSanitizedTaskKey("chapter-42"),
                StringComparison.Ordinal
            )
        );

        string published = MakeAttempt(
            env.SpoolDirectory,
            "chapter-42",
            "attempt-pub",
            PageSpoolState.Published,
            DateTime.UtcNow.AddMinutes(-10),
            pageBytes: 60
        );
        string abandoned = MakeAttempt(
            env.SpoolDirectory,
            "chapter-42",
            "attempt-abn",
            PageSpoolState.Abandoned,
            DateTime.UtcNow.AddMinutes(-5),
            pageBytes: 60
        );

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

        Assert.True(result.DeletedCount >= 1);
        Assert.False(Directory.Exists(published));
        Assert.True(Directory.Exists(abandoned));
        Assert.False(result.OverTarget);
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

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

        Assert.True(result.OverTarget);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(60, result.ActiveBytes);
        Assert.Equal(60, result.RemainingBytes);
        Assert.True(Directory.Exists(attempt.Directory));

        // The soft limit is eviction-only: active attempts remain protected, OverTarget is reported,
        // and new scheduled attempts are still admitted rather than throwing.
        using PageSpoolAttempt admitted = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-b")
        );
        Assert.True(Directory.Exists(admitted.Directory));
    }

    [Fact]
    public void Sweep_TerminalRetention_ReclaimsPublishedBeforeGeneralRetention()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        DateTime twentyMinutesAgo = DateTime.UtcNow.AddMinutes(-20);

        string published = MakeAttempt(
            env.SpoolDirectory,
            "task-pub",
            "attempt-1",
            PageSpoolState.Published,
            twentyMinutesAgo,
            pageBytes: 20
        );
        string interrupted = MakeAttempt(
            env.SpoolDirectory,
            "task-int",
            "attempt-2",
            PageSpoolState.Interrupted,
            twentyMinutesAgo,
            pageBytes: 20
        );

        PageSpoolSweepResult result = env.Store.Sweep(
            retention: TimeSpan.FromHours(24),
            staleAttemptRetention: null,
            evictAboveBytes: null,
            evictToBytes: null,
            terminalRetention: TimeSpan.FromMinutes(15),
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(1, result.DeletedCount);
        Assert.False(Directory.Exists(published));
        Assert.True(Directory.Exists(interrupted));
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

        env.Store.Sweep(TimeSpan.FromHours(24), TestContext.Current.CancellationToken);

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

        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );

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

        env.Store.Sweep(TimeSpan.FromHours(24), TestContext.Current.CancellationToken);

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
        PageSpoolSweepResult result = env.Store.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );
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

        env.Store.Sweep(TimeSpan.FromHours(24), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(orphan));
        Assert.True(Directory.Exists(attemptDir));
    }

    [Fact]
    public void Sweep_LeavesAttemptLockBytesUntouchedAndTryAcquireStillWritesOwnerStamp()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string attemptDir = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Interrupted,
            DateTime.UtcNow
        );
        string lockPath = Path.Combine(attemptDir, "attempt.lock");
        byte[] sentinel = "sentinel-owner-stamp\n"u8.ToArray();
        File.WriteAllBytes(lockPath, sentinel);
        DateTime lockTouched = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(lockPath, lockTouched);

        env.Store.Sweep(TimeSpan.FromHours(24), TestContext.Current.CancellationToken);

        Assert.Equal(sentinel, File.ReadAllBytes(lockPath));
        Assert.Equal(lockTouched, File.GetLastWriteTimeUtc(lockPath));

        Assert.True(PageSpoolAttemptLock.TryProbe(attemptDir, out PageSpoolAttemptLock? probe));
        Assert.NotNull(probe);
        probe.Dispose();
        Assert.Equal(sentinel, File.ReadAllBytes(lockPath));

        PageSpoolAttemptLock? acquired = PageSpoolAttemptLock.TryAcquire(attemptDir);
        Assert.NotNull(acquired);
        acquired.Dispose();
        string stamped = File.ReadAllText(lockPath);
        Assert.Contains("pid=", stamped);
        Assert.NotEqual("sentinel-owner-stamp\n", stamped);
    }

    [Fact]
    public void Sweep_Phase2Pause_LetsAnAdoptAndCommitProceedAndRevalidationSkipsUpdatedAttempt()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request(taskKey: "task-a");
        PageSpoolAttempt seeded = env.Store.OpenOrAdopt(request);
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, seeded, 0, new byte[10])
        );
        env.Store.CloseAttempt(seeded, PageSpoolState.Interrupted);
        AgeAttempt(seeded, DateTime.UtcNow.AddHours(-48));

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        env.Store.AfterSweepInspectionForTests = () =>
        {
            entered.Set();
            Assert.True(
                release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
        };

        PageSpoolSweepResult? result = null;
        Exception? sweepError = null;
        var sweeper = new Thread(() =>
        {
            try
            {
                result = env.Store.Sweep(TimeSpan.FromHours(24));
            }
            catch (Exception ex)
            {
                sweepError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "sweep-phase2-pause",
        };

        PageSpoolAttempt? adopted = null;
        Exception? openError = null;
        using var openDone = new ManualResetEventSlim(false);
        var opener = new Thread(() =>
        {
            try
            {
                adopted = env.Store.OpenOrAdopt(request);
            }
            catch (Exception ex)
            {
                openError = ex;
            }
            finally
            {
                openDone.Set();
            }
        })
        {
            IsBackground = true,
            Name = "open-during-sweep",
        };

        bool openCompleted = false;
        PageSpoolCommitResult? commitResult = null;
        try
        {
            sweeper.Start();
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "Sweep did not reach the phase-2 pause."
            );

            opener.Start();
            openCompleted = openDone.Wait(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken
            );
            if (openCompleted && adopted is not null)
            {
                commitResult = SpoolTestEnvironment.Commit(env.Store, adopted, 1, new byte[25]);
                env.Store.CloseAttempt(adopted, PageSpoolState.Interrupted);
            }
        }
        finally
        {
            release.Set();
            Assert.True(sweeper.Join(TimeSpan.FromSeconds(10)));
            Assert.True(opener.Join(TimeSpan.FromSeconds(10)));
            env.Store.AfterSweepInspectionForTests = null;
        }

        Assert.True(openCompleted, "OpenOrAdopt blocked behind the paused sweep's root lock.");
        Assert.Null(openError);
        Assert.NotNull(adopted);
        Assert.True(adopted!.Adopted);
        Assert.Equal(PageSpoolCommitResult.Committed, commitResult);
        Assert.Null(sweepError);
        Assert.NotNull(result);

        // The attempt was adopted, updated and closed with fresh mtimes while the sweep was paused.
        // Its sentinels changed, so the sweep must not reclaim it based on the stale inspection that
        // saw it as an old Interrupted attempt.
        Assert.Equal(0, result!.DeletedCount);
        Assert.True(Directory.Exists(adopted.Directory));
        Assert.Equal("Interrupted", File.ReadAllText(seeded.StatePath).Trim());
        Assert.True(File.Exists(adopted.PagePath(1)));
    }

    [Fact]
    public void Sweep_ConcurrentCommitDuringPause_IsNotLostFromAccounting()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, new byte[40])
        );
        Assert.Equal(40, env.Store.ApproxTotalBytes);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        env.Store.AfterSweepInspectionForTests = () =>
        {
            entered.Set();
            Assert.True(
                release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
        };

        PageSpoolSweepResult? result = null;
        Exception? sweepError = null;
        var sweeper = new Thread(() =>
        {
            try
            {
                result = env.Store.Sweep(TimeSpan.FromHours(24));
            }
            catch (Exception ex)
            {
                sweepError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "sweep-paused-accounting",
        };

        try
        {
            sweeper.Start();
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "Sweep did not reach the phase-2 pause."
            );
            Assert.Equal(
                PageSpoolCommitResult.Committed,
                SpoolTestEnvironment.Commit(env.Store, attempt, 1, new byte[25])
            );
            Assert.Equal(65, env.Store.ApproxTotalBytes);
        }
        finally
        {
            release.Set();
            Assert.True(sweeper.Join(TimeSpan.FromSeconds(10)));
            env.Store.AfterSweepInspectionForTests = null;
        }

        Assert.Null(sweepError);
        Assert.NotNull(result);
        // The sweep's inspection snapshot saw only 40 bytes; the concurrent commit's 25 bytes must
        // survive the sweep's accounting reconciliation.
        Assert.Equal(65, env.Store.ApproxTotalBytes);
        Assert.Equal(40, result!.ActiveBytes);
        Assert.Equal(0, result.DeletedCount);
    }

    [Fact]
    public void Sweep_AndProbe_DoNotCreateMissingLockOrStampFreshQuarantineDirectory()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string attemptDir = MakeAttempt(
            env.SpoolDirectory,
            "task-a",
            "attempt-1",
            PageSpoolState.Interrupted,
            DateTime.UtcNow
        );
        string lockPath = Path.Combine(attemptDir, "attempt.lock");
        DateTime attemptMtime = Directory.GetLastWriteTimeUtc(attemptDir);
        Assert.False(File.Exists(lockPath));

        Assert.True(PageSpoolAttemptLock.TryProbe(attemptDir, out PageSpoolAttemptLock? probe));
        Assert.Null(probe);
        Assert.False(File.Exists(lockPath));

        string taskDir = Path.GetDirectoryName(attemptDir)!;
        string quarantineDir = MakeQuarantine(
            taskDir,
            "quarantine-fresh",
            DateTime.UtcNow,
            pageBytes: 1
        );
        string quarantineLock = Path.Combine(quarantineDir, "attempt.lock");
        DateTime quarantineMtime = Directory.GetLastWriteTimeUtc(quarantineDir);
        Assert.False(File.Exists(quarantineLock));

        env.Store.Sweep(TimeSpan.FromHours(24), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(lockPath));
        Assert.Equal(attemptMtime, Directory.GetLastWriteTimeUtc(attemptDir));
        Assert.False(File.Exists(quarantineLock));
        Assert.Equal(quarantineMtime, Directory.GetLastWriteTimeUtc(quarantineDir));
        Assert.True(Directory.Exists(quarantineDir));

        // Real ownership acquisition still creates and stamps the lock file.
        PageSpoolAttemptLock? acquired = PageSpoolAttemptLock.TryAcquire(attemptDir);
        Assert.NotNull(acquired);
        acquired.Dispose();
        Assert.True(File.Exists(lockPath));
        Assert.Contains("pid=", File.ReadAllText(lockPath));
    }

    [Fact]
    public void Sweep_BaselineCapturedUnderSnapshotLock_InjectedAccountingDeltaSurvives()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        PageSpoolAttempt initial = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-a")
        );
        Assert.Equal(0, env.Store.ApproxTotalBytes);

        bool injected = false;
        env.Store.AfterSweepBaselineForTests = () =>
        {
            // Simulates a commit on an attempt created after the snapshot but before any outside-lock
            // baseline read (a commit does not take the root lock).
            env.Store.InjectAccountingDeltaForTests(25);
            injected = true;
        };

        try
        {
            PageSpoolSweepResult result = env.Store.Sweep(
                TimeSpan.FromHours(24),
                TestContext.Current.CancellationToken
            );

            Assert.True(injected);
            // The snapshot saw only zero-byte task-a; the injected 25 bytes must survive. If the
            // baseline moved outside the snapshot lock it would include the injection in the
            // baseline version and the final reconcile would overwrite the total with 0.
            Assert.Equal(0, result.RemainingBytes);
            Assert.Equal(25, env.Store.ApproxTotalBytes);
            Assert.True(Directory.Exists(initial.Directory));
        }
        finally
        {
            env.Store.AfterSweepBaselineForTests = null;
        }
    }

    [Fact]
    public void Sweep_NewAttemptCommittedAfterSnapshot_IsNotOverwrittenByReconciliation()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        PageSpoolAttempt initial = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-a")
        );
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, initial, 0, new byte[10])
        );
        Assert.Equal(10, env.Store.ApproxTotalBytes);

        PageSpoolAttempt? late = null;
        PageSpoolCommitResult? lateCommit = null;
        env.Store.AfterSweepSnapshotForTests = () =>
        {
            late = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request(taskKey: "task-b"));
            lateCommit = SpoolTestEnvironment.Commit(env.Store, late, 0, new byte[25]);
        };

        try
        {
            PageSpoolSweepResult result = env.Store.Sweep(
                TimeSpan.FromHours(24),
                TestContext.Current.CancellationToken
            );

            Assert.NotNull(late);
            Assert.Equal(PageSpoolCommitResult.Committed, lateCommit);
            Assert.True(Directory.Exists(late!.Directory));
            Assert.Equal("Active", File.ReadAllText(late.StatePath).Trim());

            // The Phase 1 snapshot saw only task-a (10 bytes); task-b was created and committed
            // after the snapshot/baseline window. Its 25 bytes must survive reconciliation.
            Assert.Equal(10, result.RemainingBytes);
            Assert.Equal(35, env.Store.ApproxTotalBytes);
            env.Store.CloseAttempt(late, PageSpoolState.Interrupted);
        }
        finally
        {
            env.Store.AfterSweepSnapshotForTests = null;
        }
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
