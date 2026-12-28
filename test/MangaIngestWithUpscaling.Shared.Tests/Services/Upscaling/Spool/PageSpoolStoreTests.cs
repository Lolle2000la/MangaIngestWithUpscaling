using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling.Spool;

public class PageSpoolStoreTests
{
    [Fact]
    public void Open_CreatesAttemptWithManifestStateAndLock()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(attempt.Adopted);
        Assert.Equal(PageSpoolState.Active, attempt.State);
        Assert.True(File.Exists(Path.Combine(attempt.Directory, "manifest.json")));
        Assert.Equal("Active", File.ReadAllText(Path.Combine(attempt.Directory, "STATE")));
        Assert.True(Directory.Exists(attempt.PagesDirectory));
        Assert.Equal(1, env.Store.OpenAttemptCount);

        // The attempt is locked for its whole life: a second acquisition fails.
        Assert.Null(PageSpoolAttemptLock.TryAcquire(attempt.Directory));
    }

    [Fact]
    public void OpenOrAdopt_SameStoreTwice_ReturnsTheSameAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        PageSpoolAttempt first = env.Store.OpenOrAdopt(request);
        PageSpoolAttempt second = env.Store.OpenOrAdopt(request);

        Assert.Same(first, second);
        Assert.Equal(1, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void OpenOrAdopt_SecondStoreInstance_ContendsOnTheLockedAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();
        env.Store.OpenOrAdopt(request);

        PageSpoolStore other = env.NewStore();
        Assert.Throws<PageSpoolContentionException>(() =>
        {
            _ = other.OpenOrAdopt(request);
        });
    }

    [Fact]
    public void OpenOrAdopt_LockedAttemptOfAnotherOwner_ThrowsContentionNotCompeting()
    {
        using var env = new SpoolTestEnvironment();

        // Build the attempt directory by hand, exactly as a crashed-but-still-locked owner left it,
        // and hold the lock from this test.
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-123");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");
        using FileStream holder = new(
            Path.Combine(attemptDir, "attempt.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );

        Assert.Throws<PageSpoolContentionException>(() =>
        {
            _ = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        });

        // The contender was not deleted, quarantined or worked around.
        Assert.True(Directory.Exists(attemptDir));
        Assert.Single(Directory.GetDirectories(taskDir));
    }

    [Fact]
    public void OpenOrAdopt_LockedAttemptThatBecameTerminalBeforeProbe_SkipsInsteadOfContention()
    {
        using var env = new SpoolTestEnvironment();

        // Build the attempt directory by hand, exactly as a crashed-but-still-locked owner left it,
        // and hold the lock from this test.
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-123");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");
        using FileStream holder = new(
            Path.Combine(attemptDir, "attempt.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );

        // Exercises the single post-re-probe STATE read branch of the scan: the hook turns the
        // STATE terminal (Published) before the first probe while the test still holds the lock,
        // so both the initial probe and the re-probe fail, and the one STATE read the still-locked
        // path performs then observes the terminal state and skips the candidate instead of
        // surfacing retryable contention for an attempt that is already dead to adoption.
        bool terminalBeforeProbe = false;
        env.Store.BeforeAttemptProbeForTests = directory =>
        {
            if (string.Equals(directory, attemptDir, StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Published");
                terminalBeforeProbe = true;
            }
        };

        PageSpoolAttempt opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.True(terminalBeforeProbe);
        Assert.False(opened.Adopted);
        Assert.NotEqual(attemptDir, opened.Directory);
        Assert.Equal(PageSpoolState.Active, opened.State);
        // The locked terminal attempt was skipped, not adopted, quarantined or deleted.
        Assert.True(Directory.Exists(attemptDir));
        Assert.Equal("Published", File.ReadAllText(Path.Combine(attemptDir, "STATE")).Trim());
        Assert.Equal("Active", File.ReadAllText(Path.Combine(opened.Directory, "STATE")).Trim());
    }

    [Fact]
    public void OpenOrAdopt_AttemptSealedBetweenStateReadAndProbe_CreatesFreshAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();
        PageSpoolAttempt sealedAttempt = env.Store.OpenOrAdopt(request);

        // Close the attempt in the exact window between the scan's STATE read (which saw Active)
        // and its probe acquiring the attempt lock: Close writes Published before releasing the
        // lock, so the probe now succeeds on an attempt that was just sealed.
        PageSpoolStore challenger = env.NewStore();
        bool closedInWindow = false;
        challenger.BeforeAttemptProbeForTests = directory =>
        {
            if (string.Equals(directory, sealedAttempt.Directory, StringComparison.Ordinal))
            {
                env.Store.CloseAttempt(sealedAttempt, PageSpoolState.Published);
                closedInWindow = true;
            }
        };

        PageSpoolAttempt opened = challenger.OpenOrAdopt(request);

        Assert.True(closedInWindow);
        Assert.False(opened.Adopted);
        Assert.NotEqual(sealedAttempt.Directory, opened.Directory);
        Assert.Equal(PageSpoolState.Active, opened.State);
        Assert.Equal(
            "Published",
            File.ReadAllText(Path.Combine(sealedAttempt.Directory, "STATE")).Trim()
        );
        Assert.Equal("Active", File.ReadAllText(Path.Combine(opened.Directory, "STATE")).Trim());
    }

    [Fact]
    public void OpenOrAdopt_AttemptBecomesTerminalAfterCandidateProbe_SkipsAndCreatesFreshAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        // An unlocked Active attempt a crashed owner left behind: the scan probes it as a candidate.
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        // Seal it after the probe released the lock, in the window before adoption acquires it.
        bool terminalInAdoptWindow = false;
        env.Store.BeforeAdoptAttemptLockForTests = directory =>
        {
            if (string.Equals(directory, attemptDir, StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Published");
                terminalInAdoptWindow = true;
            }
        };

        PageSpoolAttempt opened = env.Store.OpenOrAdopt(request);

        Assert.True(terminalInAdoptWindow);
        Assert.False(opened.Adopted);
        Assert.NotEqual(attemptDir, opened.Directory);
        Assert.Equal(PageSpoolState.Active, opened.State);
        Assert.Equal("Published", File.ReadAllText(Path.Combine(attemptDir, "STATE")).Trim());
        Assert.Equal("Active", File.ReadAllText(Path.Combine(opened.Directory, "STATE")).Trim());
    }

    [Fact]
    public void OpenOrAdopt_LockedTerminalAttemptWhenAdoptAcquiresLock_SkipsInsteadOfContention()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        // An unlocked Active attempt a crashed owner left behind: the scan probes it as a candidate.
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        // In the window before adoption acquires the lock, another owner closes the attempt: it
        // holds the lock while writing the terminal STATE, then releases it. Adoption's lock
        // acquisition therefore fails on an attempt whose STATE is already terminal — a close in
        // progress, not contention to surface — so the candidate is skipped and a fresh attempt
        // is created instead of raising PageSpoolContentionException.
        FileStream? holder = null;
        bool terminalAndLockedInAdoptWindow = false;
        env.Store.BeforeAdoptAttemptLockForTests = directory =>
        {
            if (string.Equals(directory, attemptDir, StringComparison.Ordinal))
            {
                holder = new FileStream(
                    Path.Combine(attemptDir, "attempt.lock"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None
                );
                File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Published");
                terminalAndLockedInAdoptWindow = true;
            }
        };

        try
        {
            PageSpoolAttempt opened = env.Store.OpenOrAdopt(request);

            Assert.True(terminalAndLockedInAdoptWindow);
            Assert.False(opened.Adopted);
            Assert.NotEqual(attemptDir, opened.Directory);
            Assert.Equal(PageSpoolState.Active, opened.State);
            // The skipped candidate keeps its terminal STATE and directory.
            Assert.True(Directory.Exists(attemptDir));
            Assert.Equal("Published", File.ReadAllText(Path.Combine(attemptDir, "STATE")).Trim());
            Assert.Equal(
                "Active",
                File.ReadAllText(Path.Combine(opened.Directory, "STATE")).Trim()
            );
        }
        finally
        {
            holder?.Dispose();
        }
    }

    [Fact]
    public void OpenOrAdopt_CandidateVanishesBeforeAdoptLock_CreatesFreshAttemptInsteadOfContention()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        // An unlocked Active attempt a crashed owner left behind: the scan probes it as a candidate.
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        // Delete it after the probe released the lock, in the window before adoption acquires it.
        bool vanished = false;
        env.Store.BeforeAdoptAttemptLockForTests = directory =>
        {
            if (string.Equals(directory, attemptDir, StringComparison.Ordinal))
            {
                Directory.Delete(attemptDir, recursive: true);
                vanished = true;
            }
        };

        PageSpoolAttempt opened = env.Store.OpenOrAdopt(request);

        Assert.True(vanished);
        Assert.False(opened.Adopted);
        Assert.NotEqual(attemptDir, opened.Directory);
        Assert.Equal(PageSpoolState.Active, opened.State);
        Assert.False(Directory.Exists(attemptDir));
        Assert.Equal("Active", File.ReadAllText(Path.Combine(opened.Directory, "STATE")).Trim());
    }

    [Fact]
    public void ShutdownGracefully_PreservesDirectoryInterruptsStateAndLetsANewStoreAdopt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        string directory = attempt.Directory;

        env.Store.ShutdownGracefully();

        Assert.True(env.Store.IsShutDown);
        Assert.Equal(0, env.Store.OpenAttemptCount);
        Assert.True(Directory.Exists(directory));
        Assert.Equal("Interrupted", File.ReadAllText(Path.Combine(directory, "STATE")));
        Assert.Throws<PageSpoolException>(() =>
        {
            _ = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        });

        // A later store instance re-adopts the completed pages.
        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.True(adopted.Adopted);
        Assert.Equal(PageSpoolState.Active, adopted.State);
        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(3, adopted.TotalBytes);
        Assert.Equal(3, adopted.PageSizes[0]);
    }

    [Fact]
    public void CloseAttempt_STATEWriteUnauthorizedAccess_StillReleasesLockDetachesAndCloses()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        attempt.BeforeStateWriteForTests = () =>
        {
            throw new UnauthorizedAccessException("injected");
        };

        // The STATE write is best effort: its failure must not abort the close, the lock release
        // or the detach, and CloseAttempt must not surface it.
        env.Store.CloseAttempt(attempt, PageSpoolState.Published);

        Assert.True(attempt.Closed);
        Assert.Equal(PageSpoolState.Published, attempt.State);
        Assert.Equal(0, env.Store.OpenAttemptCount);

        // The lock was released even though the STATE write failed.
        PageSpoolAttemptLock? released = PageSpoolAttemptLock.TryAcquire(attempt.Directory);
        Assert.NotNull(released);
        released.Dispose();

        // A second close is idempotent and must not throw either.
        env.Store.CloseAttempt(attempt, PageSpoolState.Published);
        Assert.Equal(0, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void CloseAttempt_AttemptLockDisposeThrows_StillDetachesAndLeavesClosed()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        attempt.AttemptLock!.AfterDisposeForTests = () =>
        {
            throw new UnauthorizedAccessException("dispose failed");
        };

        // The dispose exception escapes after the OS lock was already released and the handle was
        // already closed and detached; the store must not swallow it, but the cleanup still ran.
        Assert.Throws<UnauthorizedAccessException>(() =>
            env.Store.CloseAttempt(attempt, PageSpoolState.Abandoned)
        );

        Assert.True(attempt.Closed);
        Assert.Null(attempt.AttemptLock);
        Assert.Equal(0, env.Store.OpenAttemptCount);
        Assert.Equal("Abandoned", File.ReadAllText(attempt.StatePath).Trim());

        // The release dispose hook ran after the stream dispose, so the OS lock is free.
        PageSpoolAttemptLock? released = PageSpoolAttemptLock.TryAcquire(attempt.Directory);
        Assert.NotNull(released);
        released.Dispose();
    }

    [Fact]
    public void ShutdownGracefully_ContinuesPastThrowingCloseAndClearsOpenSet()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt first = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-1")
        );
        PageSpoolAttempt second = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-2")
        );
        first.AttemptLock!.AfterDisposeForTests = () =>
        {
            throw new UnauthorizedAccessException("dispose failed");
        };

        // One throwing close must not abort the shutdown: the second attempt still gets closed
        // and the open set is cleared regardless.
        env.Store.ShutdownGracefully();

        Assert.True(env.Store.IsShutDown);
        Assert.Equal(0, env.Store.OpenAttemptCount);
        Assert.True(first.Closed);
        Assert.True(second.Closed);
        Assert.Equal("Interrupted", File.ReadAllText(first.StatePath).Trim());
        Assert.Equal("Interrupted", File.ReadAllText(second.StatePath).Trim());

        // Both locks were released despite the throwing dispose.
        PageSpoolAttemptLock? firstReleased = PageSpoolAttemptLock.TryAcquire(first.Directory);
        Assert.NotNull(firstReleased);
        firstReleased.Dispose();
        PageSpoolAttemptLock? secondReleased = PageSpoolAttemptLock.TryAcquire(second.Directory);
        Assert.NotNull(secondReleased);
        secondReleased.Dispose();
    }

    [Fact]
    public void Adoption_ReusesOnlyJournalTrustedPages()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [10])
        );
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // A page file with no journal record (a crash between the move and the append) is not
        // trusted by adoption: the page must be re-committed, not silently reused.
        string unjournaled = attempt.PagePath(1);
        File.WriteAllBytes(unjournaled, [99]);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal([0], adopted.Completed.ToArray());
        Assert.Equal(1, adopted.TotalBytes);

        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(later, adopted, 1, [99])
        );
        Assert.Equal([0, 1], adopted.Completed.OrderBy(i => i).ToArray());
    }

    [Fact]
    public void OpenOrAdopt_IdentityChanged_CreatesNewAttemptAndAbandonsTheOld()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt first = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(identity: "old")
        );
        env.Store.CloseAttempt(first, PageSpoolState.Committed);

        PageSpoolAttempt second = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(identity: "new")
        );

        Assert.NotEqual(first.Directory, second.Directory);
        Assert.False(second.Adopted);
        Assert.Equal("Abandoned", File.ReadAllText(Path.Combine(first.Directory, "STATE")));
        Assert.Equal(1, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void OpenOrAdopt_HeldMismatchCloseThrows_StillDetachesHeldAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-1", identity: "old")
        );
        attempt.AttemptLock!.AfterDisposeForTests = () =>
            throw new UnauthorizedAccessException("dispose failed");

        // The mismatched held attempt is abandoned during the open's held scan; its lock
        // dispose throws after the STATE write already succeeded and the handle is already
        // closed. The exception must propagate, but the detach must have run regardless:
        // the held set must not keep the dead handle.
        Assert.Throws<UnauthorizedAccessException>(() =>
            env.Store.OpenOrAdopt(SpoolTestEnvironment.Request(taskKey: "task-1", identity: "new"))
        );

        Assert.True(attempt.Closed);
        Assert.Equal(0, env.Store.OpenAttemptCount);
        Assert.Equal("Abandoned", File.ReadAllText(attempt.StatePath).Trim());

        // The throwing dispose hook ran after the stream dispose, so the OS lock is free.
        PageSpoolAttemptLock? released = PageSpoolAttemptLock.TryAcquire(attempt.Directory);
        Assert.NotNull(released);
        released.Dispose();
    }

    [Fact]
    public void OpenOrAdopt_HeldAttemptReusedOverSoftLimit()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "1");
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        Assert.True(env.Store.ApproxTotalBytes > 1);

        // Held-attempt reuse short-circuits before the reconcile and the capacity check: the
        // over-limit spool whose only attempt is active must still serve a repeat open of the
        // attempt this store already holds, instead of refusing it.
        PageSpoolAttempt reused = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Same(attempt, reused);
        Assert.Equal(1, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void OpenOrAdopt_DescriptorMismatch_CreatesNewAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt first = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(pages: [("1.png", "1.png")])
        );
        env.Store.CloseAttempt(first, PageSpoolState.Committed);

        PageSpoolAttempt second = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(pages: [("1.png", "1.png"), ("2.png", "2.png")])
        );

        Assert.NotEqual(first.Directory, second.Directory);
        Assert.Equal("Abandoned", File.ReadAllText(Path.Combine(first.Directory, "STATE")));
    }

    [Fact]
    public void OpenOrAdopt_NewerSchemaManifest_QuarantinesAndStartsFresh()
    {
        using var env = new SpoolTestEnvironment();
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: PageSpoolManifest.CurrentSchemaVersion + 1);
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(attempt.Adopted);
        Assert.True(Directory.Exists(attemptDir) is false);
        string quarantineDir = Assert.Single(Directory.GetDirectories(taskDir, "quarantine-*"));
        Assert.Equal(
            PageSpoolState.Quarantined.ToString(),
            File.ReadAllText(Path.Combine(quarantineDir, "STATE")).Trim()
        );
        Assert.Equal(1, env.Store.OpenAttemptCount);
    }

    [Fact]
    public void OpenOrAdopt_CorruptManifest_Quarantines()
    {
        using var env = new SpoolTestEnvironment();
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        File.WriteAllText(Path.Combine(attemptDir, "manifest.json"), "{ not json");
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(attempt.Adopted);
        Assert.Single(Directory.GetDirectories(taskDir, "quarantine-*"));
    }

    [Fact]
    public void OpenOrAdopt_TerminalAttemptsWithCorruptOrNewerManifest_SkippedWithoutParseOrQuarantine()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");

        string abandoned = SeedAttempt(
            taskDir,
            "attempt-000000000000000001",
            "Abandoned",
            DateTime.UtcNow
        );
        File.WriteAllText(Path.Combine(abandoned, "manifest.json"), "{ not json");
        string published = SeedAttempt(
            taskDir,
            "attempt-000000000000000002",
            "Published",
            DateTime.UtcNow
        );
        WriteManifest(published, PageSpoolManifest.CurrentSchemaVersion + 1);
        string quarantined = SeedAttempt(
            taskDir,
            "attempt-000000000000000003",
            "Quarantined",
            DateTime.UtcNow
        );
        File.WriteAllText(Path.Combine(quarantined, "manifest.json"), "{ not json");

        var manifestReads = new List<string>();
        env.Store.BeforeManifestReadForTests = manifestReads.Add;

        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(attempt.Adopted);
        Assert.Empty(manifestReads);
        Assert.Empty(Directory.GetDirectories(taskDir, "quarantine-*"));
        Assert.Equal("Abandoned", File.ReadAllText(Path.Combine(abandoned, "STATE")));
        Assert.Equal("Published", File.ReadAllText(Path.Combine(published, "STATE")));
        Assert.Equal("Quarantined", File.ReadAllText(Path.Combine(quarantined, "STATE")));
        Assert.NotEqual(abandoned, attempt.Directory);
    }

    [Fact]
    public void OpenOrAdopt_CorruptManifestBecomesTerminalBeforeQuarantine_LeavesTerminalStateUntouched()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        File.WriteAllText(Path.Combine(attemptDir, "manifest.json"), "{ not json");
        File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Active");

        bool sealedInWindow = false;
        env.Store.BeforeManifestReadForTests = directory =>
        {
            if (string.Equals(directory, attemptDir, StringComparison.Ordinal))
            {
                File.WriteAllText(Path.Combine(attemptDir, "STATE"), "Published");
                sealedInWindow = true;
            }
        };

        PageSpoolAttempt opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.True(sealedInWindow);
        Assert.False(opened.Adopted);
        Assert.NotEqual(attemptDir, opened.Directory);
        Assert.True(Directory.Exists(attemptDir));
        Assert.Equal("Published", File.ReadAllText(Path.Combine(attemptDir, "STATE")).Trim());
        Assert.Empty(Directory.GetDirectories(taskDir, "quarantine-*"));
    }

    [Fact]
    public void OpenOrAdopt_ManyTerminalAttemptsWithCorruptManifests_SkipsManifestParseAndPrunesExcess()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        for (int i = 0; i < 100; i++)
        {
            string state = (i % 3) switch
            {
                0 => "Abandoned",
                1 => "Published",
                _ => "Quarantined",
            };
            string attemptDir = SeedAttempt(
                taskDir,
                $"attempt-{1000 + i:D18}",
                state,
                DateTime.UtcNow
            );
            File.WriteAllText(Path.Combine(attemptDir, "manifest.json"), "{ not json");
        }

        var manifestReads = new List<string>();
        env.Store.BeforeManifestReadForTests = manifestReads.Add;

        PageSpoolAttempt opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(opened.Adopted);
        Assert.Empty(manifestReads);
        Assert.Empty(Directory.GetDirectories(taskDir, "quarantine-*"));
        Assert.Equal(
            100 - PageSpoolStore.MaxPrunedTerminalAttemptsPerOpen + 1,
            Directory.GetDirectories(taskDir, "attempt-*").Length
        );
    }

    [Fact]
    public void PruneTerminalAttempts_KeepsNewestAndNeverTouchesNonTerminalOrLocked()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        DateTime old = DateTime.UtcNow.AddHours(-2);

        var terminals = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            string state = (i % 3) switch
            {
                0 => "Abandoned",
                1 => "Published",
                _ => "Quarantined",
            };
            terminals.Add(SeedAttempt(taskDir, $"attempt-{10 + i:D18}", state, old, pageBytes: 5));
        }

        string lockedTerminal = SeedAttempt(
            taskDir,
            "attempt-000000000000000001",
            "Abandoned",
            old
        );
        string interrupted = SeedAttempt(taskDir, "attempt-000000000000000002", "Interrupted", old);
        string committed = SeedAttempt(taskDir, "attempt-000000000000000003", "Committed", old);
        string active = SeedAttempt(taskDir, "attempt-000000000000000004", "Active", old);
        string missingState = SeedAttempt(taskDir, "attempt-000000000000000005", null, old);
        string unreadableState = SeedAttempt(
            taskDir,
            "attempt-000000000000000006",
            "not-a-state",
            old
        );

        var renamed = new List<string>();
        var candidates = env.Store.PreparePruneCandidates(taskDir);
        // Even if non-terminal attempts are passed as candidates they must be revalidated and
        // skipped untouched.
        candidates.Add(
            new PageSpoolStore.PruneCandidate(
                committed,
                50,
                PageSpoolStore.CaptureSentinels(committed)
            )
        );
        candidates.Add(
            new PageSpoolStore.PruneCandidate(active, 50, PageSpoolStore.CaptureSentinels(active))
        );
        using (
            FileStream holder = new(
                Path.Combine(lockedTerminal, "attempt.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            using (
                PageSpoolRootLock.Acquire(
                    env.SpoolDirectory,
                    timeout: null,
                    TestContext.Current.CancellationToken
                )
            )
            {
                env.Store.PruneTerminalAttempts(candidates, renamed);
            }
        }

        Assert.Equal(4, renamed.Count);
        for (int i = 0; i < 4; i++)
        {
            Assert.False(Directory.Exists(terminals[i]), terminals[i]);
        }

        for (int i = 4; i < 12; i++)
        {
            Assert.True(Directory.Exists(terminals[i]), terminals[i]);
        }

        Assert.True(Directory.Exists(lockedTerminal));
        Assert.True(Directory.Exists(interrupted));
        Assert.True(Directory.Exists(committed));
        Assert.True(Directory.Exists(active));
        Assert.True(Directory.Exists(missingState));
        Assert.True(Directory.Exists(unreadableState));
        Assert.Equal("Interrupted", File.ReadAllText(Path.Combine(interrupted, "STATE")));
        Assert.Equal("Committed", File.ReadAllText(Path.Combine(committed, "STATE")));
        Assert.Equal("Active", File.ReadAllText(Path.Combine(active, "STATE")));
        Assert.Equal("not-a-state", File.ReadAllText(Path.Combine(unreadableState, "STATE")));
    }

    [Fact]
    public void OpenOrAdopt_FreshCreation_PrunesExcessTerminalAttemptsAndKeepsProtectedAndBlockedIntact()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");

        var terminals = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            terminals.Add(
                SeedAttempt(
                    taskDir,
                    $"attempt-{100 + i:D18}",
                    "Abandoned",
                    DateTime.UtcNow,
                    pageBytes: 7
                )
            );
        }

        string lockedTerminal = SeedAttempt(
            taskDir,
            "attempt-000000000000000001",
            "Published",
            DateTime.UtcNow
        );
        string sibling = Path.Combine(taskDir, "quarantine-sibling");
        Directory.CreateDirectory(sibling);
        string otherTaskAttempt = SeedAttempt(
            Path.Combine(env.SpoolDirectory, "k-other-task"),
            "attempt-000000000000000001",
            "Abandoned",
            DateTime.UtcNow
        );

        string blocked = terminals[0];
        env.Store.RenameForDeletionBlockerForTests = directory =>
            string.Equals(directory, blocked, StringComparison.Ordinal);

        using (
            FileStream holder = new(
                Path.Combine(lockedTerminal, "attempt.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

            Assert.False(attempt.Adopted);
            // The four oldest terminal attempts are selected for pruning; the blocked one stays
            // intact, the other three are deleted, and the fresh attempt still gets created.
            Assert.True(Directory.Exists(blocked));
            Assert.Equal("Abandoned", File.ReadAllText(Path.Combine(blocked, "STATE")));
            for (int i = 1; i < 4; i++)
            {
                Assert.False(Directory.Exists(terminals[i]), terminals[i]);
            }

            for (int i = 4; i < 12; i++)
            {
                Assert.True(Directory.Exists(terminals[i]), terminals[i]);
            }

            Assert.True(Directory.Exists(lockedTerminal));
            Assert.True(Directory.Exists(sibling));
            Assert.True(Directory.Exists(otherTaskAttempt));
            Assert.Equal(1, env.Store.OpenAttemptCount);
            // The pre-open reconcile accounted all 12 seeded attempts at 7 bytes each (84); the
            // three successfully pruned attempts had their bytes subtracted atomically with rename.
            Assert.Equal(63, env.Store.ApproxTotalBytes);
        }

        // A crash/blocked recursive delete leaves a `deleting-*` directory for a later sweep.
        string crashLeftover = Path.Combine(taskDir, "deleting-crash-leftover");
        Directory.CreateDirectory(crashLeftover);
        Directory.SetLastWriteTimeUtc(crashLeftover, DateTime.UtcNow.AddHours(-48));

        env.Store.RenameForDeletionBlockerForTests = null;
        env.Store.Sweep(TimeSpan.FromHours(24), TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(crashLeftover));
        Assert.True(Directory.Exists(blocked));
        Assert.True(Directory.Exists(otherTaskAttempt));
    }

    [Fact]
    public void OpenOrAdopt_RepeatedIdentityChurn_KeepsAttemptCountBounded()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");

        for (int i = 0; i < 20; i++)
        {
            PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
                SpoolTestEnvironment.Request(identity: $"identity-{i}")
            );
            env.Store.CloseAttempt(attempt, PageSpoolState.Committed);
        }

        // The prune plan is selected by the pre-scan before the previous open's attempt is marked
        // Abandoned during the locked scan, so one recently abandoned attempt lags by one open; the
        // steady bound is retained (8) + 1 lagging abandoned + the newly closed current attempt.
        Assert.Equal(
            PageSpoolStore.RetainedTerminalAttemptsPerTask + 2,
            Directory.GetDirectories(taskDir, "attempt-*").Length
        );
    }

    [Fact]
    public void PruneTerminalAttempts_MixedNumericAndNonNumericNames_IsDeterministicTotalOrder()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string[] names =
        [
            "attempt-100",
            "attempt-99",
            "attempt-50x",
            "attempt-2",
            "attempt-3",
            "attempt-4",
            "attempt-5",
            "attempt-6",
            "attempt-7",
            "attempt-8",
        ];
        foreach (string name in names)
        {
            SeedAttempt(taskDir, name, "Abandoned", DateTime.UtcNow);
        }

        var candidates = env.Store.PreparePruneCandidates(taskDir);
        Assert.Equal(2, candidates.Count);
        var renamed = new List<string>();
        using (
            PageSpoolRootLock.Acquire(
                env.SpoolDirectory,
                timeout: null,
                TestContext.Current.CancellationToken
            )
        )
        {
            env.Store.PruneTerminalAttempts(candidates, renamed);
        }

        // Numeric names sort ahead of non-numeric ones and descending; the oldest two are pruned.
        Assert.Equal(2, renamed.Count);
        Assert.False(Directory.Exists(Path.Combine(taskDir, "attempt-2")));
        Assert.False(Directory.Exists(Path.Combine(taskDir, "attempt-50x")));
        foreach (string kept in new[] { "100", "99", "8", "7", "6", "5", "4", "3" })
        {
            Assert.True(Directory.Exists(Path.Combine(taskDir, $"attempt-{kept}")), kept);
        }
    }

    [Fact]
    public void PruneTerminalAttempts_SkipsNonAttemptCandidateNames()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string quarantineSibling = SeedAttempt(
            taskDir,
            "quarantine-sibling",
            "Abandoned",
            DateTime.UtcNow,
            pageBytes: 9
        );
        string plainSibling = SeedAttempt(
            taskDir,
            "sibling-dir",
            "Published",
            DateTime.UtcNow,
            pageBytes: 7
        );
        var candidates = new List<PageSpoolStore.PruneCandidate>
        {
            new(quarantineSibling, 9, PageSpoolStore.CaptureSentinels(quarantineSibling)),
            new(plainSibling, 7, PageSpoolStore.CaptureSentinels(plainSibling)),
        };

        var renamed = new List<string>();
        using (
            PageSpoolRootLock.Acquire(
                env.SpoolDirectory,
                timeout: null,
                TestContext.Current.CancellationToken
            )
        )
        {
            env.Store.PruneTerminalAttempts(candidates, renamed);
        }

        Assert.Empty(renamed);
        Assert.True(Directory.Exists(quarantineSibling));
        Assert.Equal("Abandoned", File.ReadAllText(Path.Combine(quarantineSibling, "STATE")));
        Assert.True(File.Exists(Path.Combine(quarantineSibling, "pages", "page_00000000.bin")));
        Assert.True(Directory.Exists(plainSibling));
        Assert.Equal("Published", File.ReadAllText(Path.Combine(plainSibling, "STATE")));
    }

    [Fact]
    public void OpenOrAdopt_LargeTerminalBacklog_InspectsBytesOutsideRootLockAndPrunesBoundedBatch()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        const int seededCount = 40;
        const int pageBytes = 5;
        var seeded = new List<string>();
        for (int i = 0; i < seededCount; i++)
        {
            seeded.Add(
                SeedAttempt(
                    taskDir,
                    $"attempt-{1000 + i:D18}",
                    "Abandoned",
                    DateTime.UtcNow,
                    pageBytes: pageBytes
                )
            );
        }

        long reconciledBeforePrune = seededCount * pageBytes;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        env.Store.BeforePruneByteInspectionForTests = () =>
        {
            entered.Set();
            Assert.True(
                release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
        };

        PageSpoolAttempt? opened = null;
        Exception? openError = null;
        var opener = new Thread(() =>
        {
            try
            {
                opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
            }
            catch (Exception ex)
            {
                openError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "open-large-backlog",
        };

        try
        {
            opener.Start();
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "Prune byte-inspection pause seam was not reached."
            );

            // Page-byte enumeration happens outside the root lock: the lock is free and no rename
            // or accounting adjustment has happened yet.
            using (
                PageSpoolRootLock.Acquire(
                    env.SpoolDirectory,
                    TimeSpan.FromSeconds(1),
                    TestContext.Current.CancellationToken
                )
            )
            {
                Assert.Equal(reconciledBeforePrune, env.Store.ApproxTotalBytes);
                Assert.Empty(Directory.GetDirectories(taskDir, "deleting-*"));
            }
        }
        finally
        {
            release.Set();
            Assert.True(opener.Join(TimeSpan.FromSeconds(10)));
            env.Store.BeforePruneByteInspectionForTests = null;
        }

        Assert.Null(openError);
        Assert.NotNull(opened);
        Assert.False(opened!.Adopted);

        int pruned = PageSpoolStore.MaxPrunedTerminalAttemptsPerOpen;
        Assert.Equal(reconciledBeforePrune - pruned * pageBytes, env.Store.ApproxTotalBytes);
        for (int i = 0; i < pruned; i++)
        {
            Assert.False(Directory.Exists(seeded[i]), seeded[i]);
        }

        for (int i = pruned; i < seededCount; i++)
        {
            Assert.True(Directory.Exists(seeded[i]), seeded[i]);
        }

        Assert.Equal(
            seededCount - pruned + 1,
            Directory.GetDirectories(taskDir, "attempt-*").Length
        );
    }

    [Fact]
    public void OpenOrAdopt_PruneAccountingAtomicWithRename_ConcurrentSweepDoesNotDoubleSubtract()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        var seeded = new List<string>();
        for (int i = 0; i < 10; i++)
        {
            seeded.Add(
                SeedAttempt(
                    taskDir,
                    $"attempt-{3000 + i:D18}",
                    "Abandoned",
                    DateTime.UtcNow,
                    pageBytes: 5
                )
            );
        }

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        env.Store.BeforePruneCleanupForTests = () =>
        {
            entered.Set();
            Assert.True(
                release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
        };

        PageSpoolAttempt? opened = null;
        Exception? openError = null;
        var opener = new Thread(() =>
        {
            try
            {
                opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
            }
            catch (Exception ex)
            {
                openError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "open-prune-sweep-race",
        };

        try
        {
            opener.Start();
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "Prune cleanup pause seam was not reached."
            );

            // The rename and its byte subtraction already happened atomically under the root lock.
            Assert.Equal(40, env.Store.ApproxTotalBytes);
            Assert.Equal(2, Directory.GetDirectories(taskDir, "deleting-*").Length);

            // A sweep reconciling while the renamed directories are still awaiting recursive delete
            // must not count them (already subtracted) nor let the later delete subtract them again.
            PageSpoolSweepResult sweep = env.Store.Sweep(
                TimeSpan.FromHours(24),
                TestContext.Current.CancellationToken
            );
            Assert.Equal(40, sweep.RemainingBytes);
            Assert.Equal(40, env.Store.ApproxTotalBytes);
        }
        finally
        {
            release.Set();
            Assert.True(opener.Join(TimeSpan.FromSeconds(10)));
            env.Store.BeforePruneCleanupForTests = null;
        }

        Assert.Null(openError);
        Assert.NotNull(opened);
        Assert.False(opened!.Adopted);
        Assert.Equal(40, env.Store.ApproxTotalBytes);
        Assert.Empty(Directory.GetDirectories(taskDir, "deleting-*"));
        Assert.Equal(9, Directory.GetDirectories(taskDir, "attempt-*").Length);
    }

    [Fact]
    public void OpenOrAdopt_PruneSubtractionIsAppliedUnderRootLock()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        for (int i = 0; i < 10; i++)
        {
            SeedAttempt(
                taskDir,
                $"attempt-{5000 + i:D18}",
                "Abandoned",
                DateTime.UtcNow,
                pageBytes: 5
            );
        }

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        long observedBytes = -1;
        env.Store.AfterPruneAccountingForTests = () =>
        {
            // Captured at the seam that runs between PruneTerminalAttempts and CreateNewAttempt,
            // still inside the root-lock section.
            observedBytes = env.Store.ApproxTotalBytes;
            entered.Set();
            Assert.True(
                release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
        };

        PageSpoolAttempt? opened = null;
        Exception? openError = null;
        var opener = new Thread(() =>
        {
            try
            {
                opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
            }
            catch (Exception ex)
            {
                openError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "open-prune-accounting",
        };

        try
        {
            opener.Start();
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "Prune accounting seam was not reached."
            );

            // The seam runs while the root lock is still held, so another owner cannot enter the
            // locked section; and the prune's byte subtraction has already happened (the reconciled
            // 50 bytes minus the two pruned 5-byte attempts), not deferred until after the lock is
            // released. Moving the subtraction outside the lock fails both assertions.
            // A one-shot probe proves the lock is held without any timed negative wait.
            Assert.Null(PageSpoolRootLock.TryAcquire(env.SpoolDirectory));
            Assert.Equal(40, observedBytes);
        }
        finally
        {
            release.Set();
            Assert.True(opener.Join(TimeSpan.FromSeconds(10)));
            env.Store.AfterPruneAccountingForTests = null;
        }

        Assert.Null(openError);
        Assert.NotNull(opened);
        Assert.False(opened!.Adopted);
        Assert.Equal(40, env.Store.ApproxTotalBytes);
        Assert.Empty(Directory.GetDirectories(taskDir, "deleting-*"));
    }

    [Fact]
    public void OpenOrAdopt_PruneClampsAccountingWhenAnotherStoreCountedTheBytes()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        PageSpoolAttempt anchor = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "anchor")
        );
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        for (int i = 0; i < 10; i++)
        {
            SeedAttempt(
                taskDir,
                $"attempt-{4000 + i:D18}",
                "Abandoned",
                DateTime.UtcNow,
                pageBytes: 5
            );
        }

        // Another store reconciles and counts all 50 bytes.
        PageSpoolStore other = env.NewStore("0");
        PageSpoolSweepResult otherSweep = other.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(50, otherSweep.RemainingBytes);
        Assert.Equal(50, other.ApproxTotalBytes);

        // This store never counted those attempts (its reconciled baseline was 0): pruning must
        // clamp at zero instead of going negative.
        PageSpoolAttempt opened = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "task-1")
        );
        Assert.False(opened.Adopted);
        Assert.Equal(0, env.Store.ApproxTotalBytes);
        Assert.Equal(9, Directory.GetDirectories(taskDir, "attempt-*").Length);

        // The other store's next reconcile sees the remaining 8 attempts (40 bytes).
        PageSpoolSweepResult after = other.Sweep(
            TimeSpan.FromHours(24),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(40, after.RemainingBytes);
        Assert.Equal(40, other.ApproxTotalBytes);
        Assert.True(Directory.Exists(anchor.Directory));
    }

    [Fact]
    public void OpenOrAdopt_QuarantineAndPrune_DoNotCreateMissingAttemptLock()
    {
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");

        // Quarantine path: a non-terminal attempt with a corrupt manifest and no lock file.
        string corrupt = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(corrupt, "pages"));
        File.WriteAllText(Path.Combine(corrupt, "manifest.json"), "{ not json");
        File.WriteAllText(Path.Combine(corrupt, "STATE"), "Active");

        PageSpoolAttempt opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.False(opened.Adopted);
        Assert.False(Directory.Exists(corrupt));
        string quarantineDir = Assert.Single(Directory.GetDirectories(taskDir, "quarantine-*"));
        Assert.False(File.Exists(Path.Combine(quarantineDir, "attempt.lock")));

        // Prune path: terminal attempts with no lock file must not gain one from the probe.
        var terminals = new List<string>();
        for (int i = 0; i < 10; i++)
        {
            string attemptDir = SeedAttempt(
                taskDir,
                $"attempt-{2000 + i:D18}",
                "Abandoned",
                DateTime.UtcNow
            );
            Assert.False(File.Exists(Path.Combine(attemptDir, "attempt.lock")));
            terminals.Add(attemptDir);
        }

        var candidates = env.Store.PreparePruneCandidates(taskDir);
        Assert.Equal(2, candidates.Count);
        var renamed = new List<string>();
        using (
            PageSpoolRootLock.Acquire(
                env.SpoolDirectory,
                timeout: null,
                TestContext.Current.CancellationToken
            )
        )
        {
            env.Store.PruneTerminalAttempts(candidates, renamed);
        }

        Assert.Equal(2, renamed.Count);
        foreach (string target in renamed)
        {
            Assert.False(File.Exists(Path.Combine(target, "attempt.lock")));
        }

        foreach (string kept in terminals.Skip(renamed.Count))
        {
            Assert.False(File.Exists(Path.Combine(kept, "attempt.lock")));
        }
    }

    [Fact]
    public void ReadState_UnreadableFile_TreatedAsActive()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file mode is required.");
            return;
        }

        Assert.SkipWhen(
            Environment.UserName == "root",
            "root can read mode-000 files regardless of permissions."
        );
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = Path.Combine(taskDir, "attempt-1");
        Directory.CreateDirectory(Path.Combine(attemptDir, "pages"));
        WriteManifest(attemptDir, schemaVersion: 1);
        string statePath = Path.Combine(attemptDir, "STATE");
        File.WriteAllText(statePath, "Published");
        File.SetUnixFileMode(statePath, UnixFileMode.None);

        try
        {
            PageSpoolAttempt opened = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

            // If the unreadable STATE were not treated conservatively as Active, the attempt would
            // have been skipped as terminal and a fresh attempt created instead of adopting it.
            Assert.True(opened.Adopted);
            Assert.Equal(attemptDir, opened.Directory);
            Assert.Equal("Active", File.ReadAllText(statePath).Trim());
        }
        finally
        {
            if (File.Exists(statePath))
            {
                File.SetUnixFileMode(statePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Fact]
    public void TryProbe_InaccessibleLockFile_TreatedAsLockedAndSweepProtectsAttempt()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file mode is required.");
            return;
        }

        Assert.SkipWhen(
            Environment.UserName == "root",
            "root can read mode-000 files regardless of permissions."
        );
        using var env = new SpoolTestEnvironment(softLimitBytes: "0");
        string taskDir = Path.Combine(env.SpoolDirectory, "k-task-1");
        string attemptDir = SeedAttempt(
            taskDir,
            "attempt-1",
            "Interrupted",
            DateTime.UtcNow.AddHours(-48),
            pageBytes: 7
        );
        string lockPath = Path.Combine(attemptDir, PageSpoolAttemptLock.LockFileName);
        File.WriteAllText(lockPath, string.Empty);
        File.SetUnixFileMode(lockPath, UnixFileMode.None);

        try
        {
            // An inaccessible lock cannot be proven unlocked: probing must report it as locked
            // instead of letting UnauthorizedAccessException abort the caller.
            Assert.False(
                PageSpoolAttemptLock.TryProbe(attemptDir, out PageSpoolAttemptLock? probe)
            );
            Assert.Null(probe);

            // The sweep must likewise treat it conservatively as protected/active and complete;
            // the stale attempt is not reclaimed and its bytes count as active.
            PageSpoolSweepResult result = env.Store.Sweep(
                TimeSpan.FromHours(24),
                TestContext.Current.CancellationToken
            );
            Assert.True(Directory.Exists(attemptDir));
            Assert.Equal(0, result.DeletedCount);
            Assert.Equal(7, result.ActiveBytes);
            Assert.Equal(7, result.RemainingBytes);
        }
        finally
        {
            if (File.Exists(lockPath))
            {
                File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Fact]
    public void OpenOrAdopt_UnsafeTaskKey_IsHashedIntoOnePathComponent()
    {
        using var env = new SpoolTestEnvironment();

        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(taskKey: "../../evil")
        );

        string taskDir = Path.GetDirectoryName(attempt.Directory)!;
        string taskName = Path.GetFileName(taskDir);
        Assert.Equal(66, taskName.Length);
        Assert.Matches("^h-[0-9a-f]{64}$", taskName);
        Assert.Equal(
            Path.GetFullPath(env.SpoolDirectory),
            Path.GetFullPath(Path.GetDirectoryName(taskDir)!)
        );
    }

    [Theory]
    [InlineData(".hidden")]
    [InlineData("deleting-old")]
    [InlineData("quarantine-old")]
    [InlineData("attempt-old")]
    public void SanitizeTaskKey_NeverProducesAReservedPrefix(string taskKey)
    {
        string sanitized = PageSpoolStore.SanitizeTaskKey(taskKey);

        Assert.StartsWith("k-", sanitized, StringComparison.Ordinal);
        Assert.False(sanitized.StartsWith('.'), sanitized);
        Assert.False(sanitized.StartsWith("deleting-", StringComparison.Ordinal));
        Assert.False(sanitized.StartsWith("quarantine-", StringComparison.Ordinal));
        Assert.False(sanitized.StartsWith("attempt-", StringComparison.Ordinal));
    }

    [Fact]
    public void SanitizeTaskKey_HashedFallbackCannotCollideWithALiteralKey()
    {
        string literalKey = "h-" + new string('a', 64);
        string sanitizedLiteral = PageSpoolStore.SanitizeTaskKey(literalKey);
        string sanitizedUnsafe = PageSpoolStore.SanitizeTaskKey("../../" + literalKey);

        Assert.Equal("k-" + literalKey, sanitizedLiteral);
        Assert.StartsWith("h-", sanitizedUnsafe, StringComparison.Ordinal);
        Assert.NotEqual(sanitizedLiteral, sanitizedUnsafe);
        Assert.Equal(sanitizedUnsafe, PageSpoolStore.SanitizeTaskKey("../../" + literalKey));
    }

    [Fact]
    public void CommitPage_OverBudget_LeavesTempAndRejects()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(maxTaskBytes: 100)
        );

        string tempPath;
        using (FileStream stream = env.Store.BeginPageWrite(attempt, 0, out tempPath))
        {
            stream.Write(new byte[150]);
        }

        Assert.Equal(
            PageSpoolCommitResult.OverBudget,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 0)
        );
        Assert.True(File.Exists(tempPath));
        Assert.Empty(attempt.Completed);

        // A caller-supplied smaller budget rejects too.
        Assert.Equal(
            PageSpoolCommitResult.OverBudget,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 10)
        );

        File.Delete(tempPath);
    }

    [Fact]
    public void CommitPage_ClosedAttempt_ReturnsAttemptClosed()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        Assert.Equal(
            PageSpoolCommitResult.AttemptClosed,
            env.Store.CommitPage(attempt, 0, "/nonexistent", 0)
        );
        Assert.Throws<PageSpoolException>(() =>
        {
            _ = env.Store.BeginPageWrite(attempt, 0, out _);
        });
    }

    [Fact]
    public void CommitPage_DuplicateIdenticalBytesThenReplacement()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );
        Assert.Equal(3, attempt.TotalBytes);

        // Changed bytes replace the page; the journal keeps the last record per index.
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [4, 5])
        );
        Assert.Equal(2, attempt.TotalBytes);

        string[] lines = File.ReadAllLines(attempt.JournalPath);
        Assert.Equal(2, lines.Length);
        PageSpoolJournal last = JsonSerializer.Deserialize(
            lines[^1],
            PageSpoolJsonContext.Default.PageSpoolJournal
        )!;
        Assert.Equal(2, last.Length);
    }

    [Fact]
    public void CommitPage_DuplicateIdenticalBytes_DeletesTempAndKeepsOneJournalRecord()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1, 2, 3])
        );

        string tempPath = WriteTemp(env.Store, attempt, 0, [1, 2, 3]);
        Assert.True(File.Exists(tempPath));

        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 0)
        );

        Assert.False(File.Exists(tempPath));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Equal(3, attempt.TotalBytes);
    }

    [Fact]
    public void CommitPage_UnjournaledIdenticalPage_RepairsOnceAndDeletesTemp()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        // A crash between the move into place and the journal append leaves the page file on disk
        // with no journal record naming it.
        File.WriteAllBytes(attempt.PagePath(0), [5, 6, 7]);

        string tempPath = WriteTemp(env.Store, attempt, 0, [5, 6, 7]);
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            env.Store.CommitPage(attempt, 0, tempPath, maxBytes: 0)
        );

        Assert.False(File.Exists(tempPath));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Equal(3, attempt.TotalBytes);
        Assert.Single(File.ReadAllLines(attempt.JournalPath));

        // A later identical commit is a duplicate: no second journal record and no temp left.
        string duplicateTemp = WriteTemp(env.Store, attempt, 0, [5, 6, 7]);
        Assert.Equal(
            PageSpoolCommitResult.Duplicate,
            env.Store.CommitPage(attempt, 0, duplicateTemp, maxBytes: 0)
        );
        Assert.False(File.Exists(duplicateTemp));
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
        Assert.Equal(3, attempt.TotalBytes);
    }

    [Fact]
    public void Recovery_UnjournaledPageCommit_LeavesNoOrphanTempAndJournalsOnce()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            SpoolTestEnvironment.Commit(env.Store, attempt, 0, [1])
        );
        env.Store.CloseAttempt(attempt, PageSpoolState.Committed);

        // The crashed writer had moved page 1 into place but died before journalling it.
        File.WriteAllBytes(attempt.PagePath(1), [2, 3]);

        PageSpoolStore later = env.NewStore();
        PageSpoolAttempt adopted = later.OpenOrAdopt(SpoolTestEnvironment.Request());
        Assert.Equal([0], adopted.Completed.ToArray());

        string tempPath = WriteTemp(later, adopted, 1, [2, 3]);
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            later.CommitPage(adopted, 1, tempPath, maxBytes: 0)
        );

        Assert.False(File.Exists(tempPath));
        Assert.Empty(Directory.EnumerateFiles(adopted.PagesDirectory, "*.tmp*"));
        Assert.Equal([0, 1], adopted.Completed.OrderBy(i => i).ToArray());
        Assert.Equal(2, File.ReadAllLines(adopted.JournalPath).Length);
        Assert.Equal(new byte[] { 2, 3 }, File.ReadAllBytes(adopted.PagePath(1)));
    }

    [Fact]
    public void CommitPage_ConcurrentCommits_SerializeIntoOneJournal()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(
                pages: Enumerable.Range(0, 8).Select(i => ($"{i}.png", $"{i}.png")).ToArray()
            )
        );

        Parallel.For(0, 8, i =>
            Assert.Equal(
                PageSpoolCommitResult.Committed,
                SpoolTestEnvironment.Commit(
                    env.Store,
                    attempt,
                    i,
                    Enumerable.Repeat((byte)i, i + 1).ToArray()
                )
            )
        );

        Assert.Equal(8, attempt.Completed.Count);
        Assert.Equal(36, attempt.TotalBytes); // 1+2+...+8
        Assert.Equal(8, File.ReadAllLines(attempt.JournalPath).Length);
        Assert.Equal(36, env.Store.ApproxTotalBytes);
    }

    [Fact]
    public async Task ImportPageAsync_CommitsAndHonoursDeleteSource()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, [7, 7], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: true,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Committed, result);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(attempt.PagePath(0)));
        Assert.Equal([0], attempt.Completed.ToArray());
    }

    [Fact]
    public async Task ImportPageAsync_OverBudget_KeepsSourceAndDropsTemp()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(maxTaskBytes: 10)
        );
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, new byte[50], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: true,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.OverBudget, result);
        Assert.True(File.Exists(source));
        Assert.Equal(50, new FileInfo(source).Length);
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPageAsync_DuplicateIdenticalBytes_DeletesTempAndHonoursDeleteSource(
        bool deleteSource
    )
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        string first = Path.Combine(env.Root, "first-page.bin");
        await File.WriteAllBytesAsync(first, [7, 7], TestContext.Current.CancellationToken);
        Assert.Equal(
            PageSpoolCommitResult.Committed,
            await env.Store.ImportPageAsync(
                attempt,
                0,
                first,
                deleteSource,
                maxBytes: 0,
                TestContext.Current.CancellationToken
            )
        );

        string second = Path.Combine(env.Root, "second-page.bin");
        await File.WriteAllBytesAsync(second, [7, 7], TestContext.Current.CancellationToken);
        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            second,
            deleteSource,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Duplicate, result);
        Assert.Equal(!deleteSource, File.Exists(second));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPageAsync_UnjournaledIdenticalPage_RepairsAndDeletesTemp(
        bool deleteSource
    )
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        File.WriteAllBytes(attempt.PagePath(0), [4, 4]);

        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, [4, 4], TestContext.Current.CancellationToken);
        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Committed, result);
        Assert.Equal(!deleteSource, File.Exists(source));
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
        Assert.Equal([0], attempt.Completed.ToArray());
        Assert.Single(File.ReadAllLines(attempt.JournalPath));
        Assert.Equal(2, attempt.TotalBytes);
    }

    [Fact]
    public async Task ImportPageAsync_OverBudgetWithDeleteSourceFalse_KeepsSourceAndDropsTemp()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(
            SpoolTestEnvironment.Request(maxTaskBytes: 10)
        );
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, new byte[50], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: false,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.OverBudget, result);
        Assert.True(File.Exists(source));
        Assert.Equal(50, new FileInfo(source).Length);
        Assert.Empty(Directory.EnumerateFiles(attempt.PagesDirectory, "*.tmp*"));
    }

    [Fact]
    public async Task ImportPageAsync_KeepsSourceWhenDeleteSourceFalse()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());
        string source = Path.Combine(env.Root, "external-page.bin");
        await File.WriteAllBytesAsync(source, [1], TestContext.Current.CancellationToken);

        PageSpoolCommitResult result = await env.Store.ImportPageAsync(
            attempt,
            0,
            source,
            deleteSource: false,
            maxBytes: 0,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(PageSpoolCommitResult.Committed, result);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void MarkState_WritesStateButKeepsTheLock()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolAttempt attempt = env.Store.OpenOrAdopt(SpoolTestEnvironment.Request());

        env.Store.MarkState(attempt, PageSpoolState.Interrupted);

        Assert.Equal(PageSpoolState.Interrupted, attempt.State);
        Assert.Equal("Interrupted", File.ReadAllText(Path.Combine(attempt.Directory, "STATE")));
        Assert.Null(PageSpoolAttemptLock.TryAcquire(attempt.Directory));

        // Close still works afterwards and is idempotent.
        env.Store.CloseAttempt(attempt, PageSpoolState.Interrupted);
        env.Store.CloseAttempt(attempt, PageSpoolState.Interrupted);
        Assert.NotNull(PageSpoolAttemptLock.TryAcquire(attempt.Directory));
        PageSpoolAttemptLock.TryAcquire(attempt.Directory)?.Dispose();
    }

    [Fact]
    public async Task ConcurrentOpensOnTheSameStore_SerializeOntoOneAttempt()
    {
        using var env = new SpoolTestEnvironment();
        PageSpoolOpenRequest request = SpoolTestEnvironment.Request();

        Task<PageSpoolAttempt?> TryOpen()
        {
            return Task.Run(() =>
            {
                try
                {
                    return env.Store.OpenOrAdopt(request);
                }
                catch (PageSpoolContentionException)
                {
                    return null;
                }
            });
        }

        PageSpoolAttempt?[] results = await Task.WhenAll(TryOpen(), TryOpen());

        // What must never happen is two live attempts for one task key on one store: every opener
        // either serialized onto the winning attempt or was told it is busy.
        Assert.Contains(results, attempt => attempt is not null);
        Assert.Equal(1, env.Store.OpenAttemptCount);
        Assert.Single(
            results
                .Where(attempt => attempt is not null)
                .Select(attempt => attempt!.Directory)
                .Distinct()
        );
    }

    private static string SeedAttempt(
        string taskDir,
        string name,
        string? state,
        DateTime touchedUtc,
        int pageBytes = 0
    )
    {
        string attemptDir = Path.Combine(taskDir, name);
        string pagesDir = Path.Combine(attemptDir, "pages");
        Directory.CreateDirectory(pagesDir);
        if (state is not null)
        {
            File.WriteAllText(Path.Combine(attemptDir, "STATE"), state);
            File.SetLastWriteTimeUtc(Path.Combine(attemptDir, "STATE"), touchedUtc);
        }

        if (pageBytes > 0)
        {
            string page = Path.Combine(pagesDir, "page_00000000.bin");
            File.WriteAllBytes(page, new byte[pageBytes]);
            File.SetLastWriteTimeUtc(page, touchedUtc);
        }

        Directory.SetLastWriteTimeUtc(pagesDir, touchedUtc);
        Directory.SetLastWriteTimeUtc(attemptDir, touchedUtc);
        return attemptDir;
    }

    private static string WriteTemp(
        PageSpoolStore store,
        PageSpoolAttempt attempt,
        int pageIndex,
        byte[] content
    )
    {
        using FileStream stream = store.BeginPageWrite(attempt, pageIndex, out string tempPath);
        stream.Write(content);
        return tempPath;
    }

    private static void WriteManifest(string attemptDir, int schemaVersion)
    {
        var manifest = new PageSpoolManifest
        {
            SchemaVersion = schemaVersion,
            TaskKey = "task-1",
            TaskId = 1,
            AttemptId = Path.GetFileName(attemptDir),
            CreatedUtc = DateTime.UtcNow,
            Identity = "identity",
            EngineIdentity = "engine",
            PipelineFingerprint = "pipeline",
            SourceFingerprint = "source",
            Pages =
            [
                new PageSpoolPageDescriptor(0, "1.png", "1.png"),
                new PageSpoolPageDescriptor(1, "2.png", "2.png"),
            ],
        };
        File.WriteAllText(
            Path.Combine(attemptDir, "manifest.json"),
            JsonSerializer.Serialize(manifest, PageSpoolJsonContext.Default.PageSpoolManifest)
        );
    }
}
