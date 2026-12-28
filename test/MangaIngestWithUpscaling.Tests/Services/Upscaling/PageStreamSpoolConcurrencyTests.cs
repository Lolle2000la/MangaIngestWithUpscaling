using System.Collections.Concurrent;
using MangaIngestWithUpscaling.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Tests.Services.Upscaling;

/// <summary>
/// Concurrency coverage for <see cref="PageStreamSpool"/>. <see cref="PageStreamSpoolTests"/> pins the
/// semantics by interleaving calls sequentially; here the same operations are driven from dedicated
/// threads, because the spool's invariants (a bounded budget, atomic per-page writes, one identity per
/// chapter, one-shot assembly, no session lost to a concurrent finalize) are only meaningful when
/// operations actually overlap.
/// </summary>
public class PageStreamSpoolConcurrencyTests : IDisposable
{
    private const string Identity = "identity";
    private const string Engine = "engine";
    private const string IdentityA = "identity-a";
    private const string IdentityB = "identity-b";

    /// <summary>
    /// Retention for the sweep tests. Deliberately long: the sweep reclaims attempts older than the
    /// window, and the sessions driven concurrently here must not expire mid-test.
    /// </summary>
    private static readonly TimeSpan SweepRetention = TimeSpan.FromHours(1);

    private static readonly int Workers = Math.Clamp(Environment.ProcessorCount * 2, 4, 16);

    /// <summary>
    /// The spool's task key is deterministic (<c>server-{taskId}</c>), so every test gets its own
    /// spool parent: a shared default parent would let one test adopt — or collide on the lock of —
    /// another test's attempt for the same task id.
    /// </summary>
    private readonly string _spoolDirectory = Directory
        .CreateTempSubdirectory("page_stream_spool_concurrency")
        .FullName;

    private readonly PageStreamSpool _spool;

    public PageStreamSpoolConcurrencyTests()
    {
        _spool = new PageStreamSpool(
            Substitute.For<ILogger<PageStreamSpool>>(),
            Options.Create(new UpscalerConfig { SpoolDirectory = _spoolDirectory })
        );
    }

    public void Dispose()
    {
        _spool.ShutdownGracefully();
        try
        {
            if (Directory.Exists(_spoolDirectory))
            {
                Directory.Delete(_spoolDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the per-test temp directory.
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentManifestsWithOneIdentity_ShareOneLiveSession()
    {
        const int taskId = 200;
        var observed = new ConcurrentBag<PageStreamSession>();

        RunConcurrently(Workers, _ =>
        {
            for (int i = 0; i < 50; i++)
            {
                observed.Add(_spool.GetOrCreateSession(taskId, Identity, Engine, 4));
            }
        });

        // An unchanged identity must reuse the session rather than spawn competing spools for one task.
        PageStreamSession session = observed.First();
        Assert.All(observed, other => Assert.Same(session, other));
        Assert.Same(session, _spool.TryGetSession(taskId));
        Assert.False(_spool.IsFinalized(session));

        // Present but unusable would still break the caller: the session must accept a page.
        using (FileStream page = _spool.BeginPageWrite(session, 0, out _))
        {
            page.WriteByte(1);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentDistinctPageWrites_CommitEveryPageAndLeaveNoTempFiles()
    {
        const int taskId = 201;
        const int pageCount = 64;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, pageCount);
        byte[][] payloads = Enumerable
            .Range(0, pageCount)
            .Select(i => Enumerable.Repeat((byte)(i % 251 + 1), 4 + (i % 7)).ToArray())
            .ToArray();
        var results = new ConcurrentQueue<CommitPageResult>();

        RunConcurrently(Workers, worker =>
        {
            for (int index = worker; index < pageCount; index += Workers)
            {
                results.Enqueue(WritePage(session, Identity, Engine, index, payloads[index]));
            }
        });

        Assert.All(results, result => Assert.Equal(CommitPageResult.Committed, result));
        Assert.True(_spool.IsComplete(session));
        Assert.Equal(
            Enumerable.Range(0, pageCount).ToArray(),
            _spool.GetCompletedPages(session).OrderBy(i => i).ToArray()
        );
        for (int index = 0; index < pageCount; index++)
        {
            Assert.Equal(payloads[index], File.ReadAllBytes(session.PagePath(index)));
        }

        Assert.Equal(payloads.Sum(p => (long)p.Length), _spool.GetTotalBytes(session));
        // Every temp file was renamed into place: the pages directory holds pages and nothing else.
        Assert.Equal(
            Enumerable.Range(0, pageCount).Select(i => PageFileName(i)).Order().ToArray(),
            Directory
                .GetFiles(session.Attempt.PagesDirectory)
                .Select(Path.GetFileName)
                .Order()
                .ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentDuplicateUploads_NeverTearThePageFile()
    {
        const int taskId = 202;
        // Same length, different content: an interleaved write would show up as bytes from two writers.
        const int writers = 8;
        const int payloadLength = 4096;
        byte[][] payloads = Enumerable
            .Range(0, writers)
            .Select(w =>
                Enumerable.Range(0, payloadLength).Select(k => (byte)(w * 37 + k % 251)).ToArray()
            )
            .ToArray();
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
        var results = new ConcurrentQueue<CommitPageResult>();

        RunConcurrently(writers, worker =>
        {
            for (int i = 0; i < 25; i++)
            {
                results.Enqueue(WritePage(session, Identity, Engine, 0, payloads[worker]));
            }
        });

        Assert.All(results, result => Assert.Equal(CommitPageResult.Committed, result));
        Assert.Equal(new[] { 0 }, _spool.GetCompletedPages(session).ToArray());

        // Re-uploads replace each other; whichever won, the page is exactly one writer's payload.
        byte[] committed = File.ReadAllBytes(session.PagePath(0));
        Assert.Contains(payloads, payload => payload.SequenceEqual(committed));
        // The replaced bytes are not double-counted against the budget.
        Assert.Equal(committed.Length, _spool.GetTotalBytes(session));
        Assert.Equal(
            new[] { PageFileName(0) },
            Directory.GetFiles(session.Attempt.PagesDirectory).Select(Path.GetFileName).ToArray()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentCommits_RespectTheSpoolBudget()
    {
        const int taskId = 203;
        const int pages = 8;
        const int pageBytes = 24;
        // The store measures the temp file's real bytes, so the budget is sized to hold a known
        // number of small pages rather than the default 8 GiB.
        const int budgetSlots = 2; // 2 * 24 <= 64 < 3 * 24
        var spool = new PageStreamSpool(
            Substitute.For<ILogger<PageStreamSpool>>(),
            Options.Create(
                new UpscalerConfig
                {
                    SpoolDirectory = _spoolDirectory,
                    MaxSpoolBytesPerTask = "64B",
                }
            )
        );
        PageStreamSession session = spool.GetOrCreateSession(taskId, Identity, Engine, pages);
        var results = new ConcurrentQueue<CommitPageResult>();

        RunConcurrently(pages, worker =>
        {
            FileStream output = spool.BeginPageWrite(session, worker, out string temp);
            using (output)
            {
                output.Write(new byte[pageBytes]);
            }

            CommitPageResult result = spool.TryCommitPage(session, Identity, Engine, worker, temp);
            if (result != CommitPageResult.Committed)
            {
                TryDeleteTemp(temp);
            }

            results.Enqueue(result);
        });

        // The budget is enforced under the gate, so the concurrent uploads cannot jointly exceed it:
        // exactly as many pages as fit are accepted and the rest are refused, in any completion order.
        Assert.Equal(budgetSlots, results.Count(result => result == CommitPageResult.Committed));
        Assert.Equal(
            pages - budgetSlots,
            results.Count(result => result == CommitPageResult.OverBudget)
        );
        Assert.Equal(pageBytes * budgetSlots, spool.GetTotalBytes(session));
        Assert.True(spool.GetTotalBytes(session) <= 64);
        Assert.Equal(
            ReadUnderGate(session, s => s.PageSizes.Values.Sum()),
            spool.GetTotalBytes(session)
        );
        Assert.All(spool.GetCompletedPages(session), index =>
            Assert.True(File.Exists(session.PagePath(index)))
        );
        Assert.False(spool.IsComplete(session));
        Assert.Empty(Directory.GetFiles(session.Attempt.PagesDirectory, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentReservations_RespectTheBudgetAndLeaveNothingInFlight()
    {
        const int taskId = 204;
        const int pages = 16;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, pages);

        RunConcurrently(Workers, worker =>
        {
            for (int index = worker; index < pages; index += Workers)
            {
                byte[] payload = Enumerable.Repeat((byte)(index + 1), index + 1).ToArray();
                Assert.Equal(
                    ReserveInFlightResult.Reserved,
                    _spool.TryReserveInFlight(session, index, payload.Length, out long generation)
                );
                Assert.Equal(
                    CommitPageResult.Committed,
                    WritePage(session, Identity, Engine, index, payload)
                );
                _spool.ReleaseInFlight(session, generation, payload.Length);
            }
        });

        Assert.True(_spool.IsComplete(session));
        // Every reservation was released: a leak here would refuse legitimate uploads later on.
        Assert.Equal(0, ReadUnderGate(session, s => s.InFlightBytes));
        Assert.Equal(
            Enumerable.Range(0, pages).Sum(i => (long)(i + 1)),
            _spool.GetTotalBytes(session)
        );

        // Contended reservations of an uncommitted page: a refused reservation must not be accounted.
        const int contendedTaskId = 205;
        long half = PageStreamSpool.MaxTaskBytes / 2;
        PageStreamSession contended = _spool.GetOrCreateSession(
            contendedTaskId,
            Identity,
            Engine,
            1
        );
        var granted = new ConcurrentQueue<long>();

        RunConcurrently(4, _ =>
        {
            if (
                _spool.TryReserveInFlight(contended, 0, half, out long generation)
                == ReserveInFlightResult.Reserved
            )
            {
                granted.Enqueue(generation);
            }
        });

        Assert.Equal(2, granted.Count);
        Assert.Equal(2 * half, ReadUnderGate(contended, s => s.InFlightBytes));

        foreach (long generation in granted)
        {
            _spool.ReleaseInFlight(contended, generation, half);
        }

        Assert.Equal(0, ReadUnderGate(contended, s => s.InFlightBytes));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentIdentityChurn_NeverMixesPagesFromDifferentIdentities()
    {
        const int taskId = 206;
        const int pageCount = 8;
        const int churners = 8;
        string[] identities = { IdentityA, IdentityB };
        var violations = new ConcurrentBag<string>();
        var observedSessions = new ConcurrentBag<PageStreamSession>();
        int activeChurners = churners;
        // The checker thread can be scheduled before the first churner has created the session, so only
        // a session that existed and then went away is a violation. The counter makes that ordering
        // happen every run rather than only when the scheduler feels like it.
        bool sawSession = false;
        int checkerLaps = 0;

        // One extra thread inspects the session throughout the churn: every page it sees recorded as
        // completed must carry bytes produced under the identity the session currently holds.
        RunConcurrently(churners + 1, worker =>
        {
            if (worker == churners)
            {
                // Take the first look before any churner creates the session — the ordering CI hit —
                // so "not created yet" is exercised on every run.
                Inspect();
                Interlocked.Increment(ref checkerLaps);

                while (Volatile.Read(ref activeChurners) > 0)
                {
                    Inspect();
                    Thread.Yield();
                }

                Inspect();
                return;
            }

            // Wait for that first look so the ordering above is guaranteed rather than likely.
            while (Volatile.Read(ref checkerLaps) == 0)
            {
                Thread.Yield();
            }

            try
            {
                // 100 iterations per churner is 800 identity changes — plenty to replace the session
                // many times and exercise the race. It used to be lowered to 25 because OpenOrAdopt
                // scanned every abandoned attempt under the exclusive root lock (O(n^2) per open,
                // ~9 s and occasional 10 s lock timeouts under load); fresh creation now prunes
                // terminal attempts to a small retained cap, so the scan stays bounded and the
                // 100-iteration run measures ~2.1 s isolated here.
                for (int iteration = 0; iteration < 100; iteration++)
                {
                    // Alternating per iteration, so the identity keeps changing under the writers.
                    string identity = identities[(worker + iteration) % identities.Length];
                    PageStreamSession session = _spool.GetOrCreateSession(
                        taskId,
                        identity,
                        Engine,
                        pageCount
                    );
                    int index = (worker * 7 + iteration) % pageCount;
                    byte[] payload = new byte[16];
                    payload[0] = MarkerFor(identity);
                    payload[1] = (byte)(worker + 1);

                    // The real upload path commits under the identity it resolved from the manifest; a
                    // reset in between must drop the page, never mix it into the new identity.
                    try
                    {
                        CommitPageResult result = WritePage(
                            session,
                            identity,
                            Engine,
                            index,
                            payload
                        );
                        if (
                            result
                            is not (CommitPageResult.Committed or CommitPageResult.IdentityMismatch)
                        )
                        {
                            violations.Add($"unexpected commit result {result}");
                        }
                    }
                    catch (PageStreamRestartException ex)
                    {
                        // The attempt was superseded between the manifest and the write: the worker
                        // restarts the chapter against the new manifest instead of mixing pages.
                        if (!ex.ResetSpool)
                        {
                            violations.Add("a superseded session reported a restart without reset");
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeChurners);
            }

            void Inspect()
            {
                PageStreamSession? current = _spool.TryGetSession(taskId);
                if (current is null)
                {
                    // Not created yet (the checker can win the race to start), or the spool was
                    // replaced between the read and here. Only a session that existed and then
                    // vanished is a violation, and its absence is asserted after the churn.
                    if (sawSession)
                    {
                        violations.Add("the session disappeared during identity churn");
                    }

                    return;
                }

                sawSession = true;
                observedSessions.Add(current);

                lock (current.Gate)
                {
                    byte expected = MarkerFor(current.Identity);
                    foreach (int index in current.Completed)
                    {
                        string path = current.PagePath(index);
                        byte[] bytes;
                        try
                        {
                            bytes = File.ReadAllBytes(path);
                        }
                        catch (Exception ex)
                            when (ex
                                    is FileNotFoundException
                                        or DirectoryNotFoundException
                                        or IOException
                            )
                        {
                            // A replaced session's attempt can be closed and pruned by a concurrent
                            // identity change while the checker sampled the session: the old
                            // session's attempt is closed (setting Attempt.Closed under its commit
                            // gate) by the new open before the old session is marked Finalized, and
                            // another opener or sweep can then remove the abandoned directory. The
                            // read itself can also race that removal. Re-check the terminal state
                            // synchronised (Finalized under the session gate already held, Closed
                            // under the attempt commit gate) and accept a missing page only for a
                            // finalized/closed session — a live session must never lose a page.
                            bool closed;
                            lock (current.Attempt.CommitGate)
                            {
                                closed = current.Attempt.Closed;
                            }

                            if (!current.Finalized && !closed)
                            {
                                violations.Add(
                                    $"page {index} is recorded as completed but has no file (identity {current.Identity})"
                                );
                            }

                            continue;
                        }

                        if (bytes.Length == 0 || bytes[0] != expected)
                        {
                            violations.Add(
                                $"page {index} holds identity {bytes.ElementAtOrDefault(0)} bytes while the session is {current.Identity}"
                            );
                        }
                    }
                }
            }
        });

        Assert.True(violations.IsEmpty, string.Join(Environment.NewLine, violations.Take(20)));

        PageStreamSession final = _spool.GetOrCreateSession(taskId, IdentityA, Engine, pageCount);
        Assert.False(_spool.IsFinalized(final));
        Assert.Same(final, _spool.TryGetSession(taskId));
        // The churn must actually have replaced the session instance, or the mixed-identity check
        // was vacuous.
        Assert.True(
            observedSessions.Distinct(ReferenceEqualityComparer.Instance).Count() > 1,
            "The identity churn never replaced the session instance."
        );

        // The spool is still intact and usable under the final identity.
        RunConcurrently(pageCount, worker =>
        {
            Assert.Equal(
                CommitPageResult.Committed,
                WritePage(final, IdentityA, Engine, worker, new byte[] { MarkerFor(IdentityA) })
            );
        });

        Assert.True(_spool.IsComplete(final));
        for (int index = 0; index < pageCount; index++)
        {
            Assert.Equal(MarkerFor(IdentityA), File.ReadAllBytes(final.PagePath(index))[0]);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentManifestsAndRemovals_NeverSurfaceAnUnusableSession()
    {
        const int taskId = 207;
        const int pageCount = 4;
        const int uploaders = 6;
        const int removers = 3;
        var violations = new ConcurrentBag<string>();

        RunConcurrently(uploaders + removers, worker =>
        {
            if (worker >= uploaders)
            {
                for (int i = 0; i < 50; i++)
                {
                    _spool.Remove(taskId);
                }

                return;
            }

            for (int iteration = 0; iteration < 50; iteration++)
            {
                PageStreamSession session;
                try
                {
                    session = _spool.GetOrCreateSession(taskId, Identity, Engine, pageCount);
                }
                catch (PageSpoolContentionException ex)
                {
                    // The task gate serializes Remove/Open on one instance: a same-instance manifest
                    // racing a removal must never surface retryable contention.
                    violations.Add(
                        $"same-instance manifest hit contention during removal churn: {ex.Message}"
                    );
                    continue;
                }

                int index = iteration % pageCount;
                byte[] payload = new byte[] { (byte)(iteration + 1) };

                FileStream output;
                string temp;
                try
                {
                    output = _spool.BeginPageWrite(session, index, out temp);
                }
                catch (PageStreamRestartException ex)
                {
                    // The session was finalized between the manifest and the write. That has to be the
                    // restart signal — never a raw DirectoryNotFound/FileNotFound from a deleted spool.
                    if (!ex.ResetSpool)
                    {
                        violations.Add(
                            "a finalized session reported a restart without a spool reset"
                        );
                    }

                    continue;
                }

                using (output)
                {
                    output.Write(payload);
                }

                CommitPageResult result = _spool.TryCommitPage(
                    session,
                    Identity,
                    Engine,
                    index,
                    temp,
                    payload.Length
                );
                if (result != CommitPageResult.Committed)
                {
                    TryDeleteTemp(temp);
                }

                // A page racing a concurrent remove is dropped, not accounted and not fatal.
                if (result is not (CommitPageResult.Committed or CommitPageResult.IdentityMismatch))
                {
                    violations.Add($"unexpected commit result {result} during removal churn");
                }
            }
        });

        Assert.True(violations.IsEmpty, string.Join(Environment.NewLine, violations.Take(20)));

        // Once the churn stops, the task must get a usable spool again rather than a tombstone.
        _spool.Remove(taskId);
        PageStreamSession fresh = _spool.GetOrCreateSession(taskId, Identity, Engine, pageCount);
        Assert.False(_spool.IsFinalized(fresh));
        Assert.Same(fresh, _spool.TryGetSession(taskId));
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(fresh, Identity, Engine, 0, new byte[] { 5, 6 })
        );
        Assert.True(File.Exists(fresh.PagePath(0)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentAssemblyAndSeal_ManifestNeverWrapsTheSealedAttempt()
    {
        const int taskId = 212;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
        Assert.True(_spool.TryBeginAssembly(session, Identity));

        using var sealFinished = new ManualResetEventSlim(false);
        using var manifestFinished = new ManualResetEventSlim(false);
        bool? sealResult = null;
        Exception? sealError = null;
        PageStreamSession? manifested = null;
        Exception? manifestError = null;

        var sealer = new Thread(() =>
        {
            try
            {
                sealResult = _spool.SealSession(session, PageSpoolState.Published);
            }
            catch (Exception ex)
            {
                sealError = ex;
            }
            finally
            {
                sealFinished.Set();
            }
        })
        {
            IsBackground = true,
            Name = "spool-seal-waiter",
        };

        var manifester = new Thread(() =>
        {
            try
            {
                manifested = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            }
            catch (Exception ex)
            {
                manifestError = ex;
            }
            finally
            {
                manifestFinished.Set();
            }
        })
        {
            IsBackground = true,
            Name = "spool-manifest-waiter",
        };

        // Deterministic contention seams: the sealer signals when its session-gate probe fails and
        // it waits outside the task monitor; the manifest signals when it parks on the sealer's
        // pending-finalizer completion signal instead of racing for the gate.
        using var sealerGateContended = new ManualResetEventSlim(false);
        using var manifestPendingFinalizeWait = new ManualResetEventSlim(false);
        _spool.SessionGateContendedForTests = id =>
        {
            if (id == taskId)
            {
                sealerGateContended.Set();
            }
        };
        _spool.PendingFinalizeWaitForTests = id =>
        {
            if (id == taskId)
            {
                manifestPendingFinalizeWait.Set();
            }
        };

        bool sealerStarted = false;
        bool manifesterStarted = false;
        try
        {
            // Hold the gate the way an in-flight assembly does; the sealer must wait outside the
            // task monitor before it removes the current session, and a concurrent manifest must
            // park behind the pending finalizer rather than observe a missing session and wrap the
            // still-open attempt.
            using (session.Gate.EnterScope())
            {
                sealer.Start();
                sealerStarted = true;
                Assert.True(
                    sealerGateContended.Wait(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    ),
                    "SealSession did not wait on the session gate."
                );
                Assert.False(sealFinished.IsSet);
                Assert.Same(session, _spool.TryGetSession(taskId));

                manifester.Start();
                manifesterStarted = true;
                Assert.True(
                    manifestPendingFinalizeWait.Wait(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    ),
                    "The manifest did not park behind the pending finalizer."
                );
                Assert.True(manifester.IsAlive);
                Assert.False(manifestFinished.IsSet);
            }
        }
        finally
        {
            _spool.SessionGateContendedForTests = null;
            _spool.PendingFinalizeWaitForTests = null;
            if (sealerStarted && sealer.IsAlive)
            {
                Assert.True(sealer.Join(TimeSpan.FromSeconds(10)));
            }

            if (manifesterStarted && manifester.IsAlive)
            {
                Assert.True(manifester.Join(TimeSpan.FromSeconds(10)));
            }
        }

        Assert.Null(sealError);
        Assert.True(sealResult);
        // The task gate serializes the manifest behind the seal: by the time the manifest takes the
        // gate the sealed session is gone and its attempt closed (Published, lock released), so it
        // deterministically opens a fresh attempt — no retryable contention, never the sealed one.
        Assert.Null(manifestError);
        Assert.NotNull(manifested);
        Assert.NotSame(session, manifested);
        Assert.False(_spool.IsFinalized(manifested!));
        Assert.NotEqual(session.Directory, manifested!.Directory);
        // The fresh session wraps a live attempt, not the sealed/closed one.
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(manifested, Identity, Engine, 0, new byte[] { 1, 2, 3 })
        );
        Assert.True(File.Exists(manifested.PagePath(0)));
        // The sealed attempt is still recorded Published on disk and left for the sweep.
        Assert.Equal("Published", File.ReadAllText(session.Attempt.StatePath).Trim());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SealSession_RacingManifest_NeverWrapsTheAttemptBeingClosed()
    {
        const int taskId = 214;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);

        using var removed = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        _spool.AfterSessionRemovedForTests = () =>
        {
            removed.Set();
            release.Wait();
        };

        // The manifest's lease no longer stops behind the paused finalizer, so it reaches
        // EnterTaskMonitor and the contention seam fires before it parks on the task monitor
        // the finalizer holds through the post-removal window.
        using var manifestContended = new ManualResetEventSlim(false);
        _spool.TaskLifecycleContendedForTests = id =>
        {
            if (id == taskId)
            {
                manifestContended.Set();
            }
        };

        bool? sealResult = null;
        Exception? sealError = null;
        var sealer = new Thread(() =>
        {
            try
            {
                sealResult = _spool.SealSession(session, PageSpoolState.Published);
            }
            catch (Exception ex)
            {
                sealError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-seal-removed-hook",
        };

        using var manifestEntered = new ManualResetEventSlim(false);
        PageStreamSession? manifested = null;
        Exception? manifestError = null;
        var manifester = new Thread(() =>
        {
            try
            {
                manifestEntered.Set();
                manifested = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            }
            catch (Exception ex)
            {
                manifestError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-manifest-removed-hook",
        };

        bool sealerStarted = false;
        bool manifesterStarted = false;
        try
        {
            sealer.Start();
            sealerStarted = true;
            Assert.True(
                removed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "SealSession did not reach the post-removal window."
            );

            // The finalize closes the attempt (terminal STATE on disk, lock released) BEFORE the
            // session becomes unobservable: in this paused window the session is already gone, but
            // the terminal STATE must already be observable. This deterministically fails the old
            // ordering, which wrote the STATE only after this hook.
            Assert.Null(_spool.TryGetSession(taskId));
            Assert.Equal("Published", File.ReadAllText(session.Attempt.StatePath).Trim());
            Assert.True(Directory.Exists(session.Directory));

            // A manifest starting in this window blocks on the task lifecycle the finalizer still
            // holds: it can neither wrap the attempt being closed nor race its terminal STATE.
            manifester.Start();
            manifesterStarted = true;
            Assert.True(
                manifestEntered.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "The manifester did not start."
            );
            // Deterministic blocking observation: the contention seam fires when the manifest's
            // non-blocking task-monitor probe fails, proving it is parked behind the paused
            // finalizer — not merely "has not finished within some fixed timeout".
            Assert.True(
                manifestContended.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "The manifest did not block on the task gate behind the finalize."
            );
            Assert.True(manifester.IsAlive);
        }
        finally
        {
            _spool.TaskLifecycleContendedForTests = null;
            _spool.AfterSessionRemovedForTests = null;
            release.Set();
            if (sealerStarted && sealer.IsAlive)
            {
                Assert.True(sealer.Join(TimeSpan.FromSeconds(10)));
            }

            if (manifesterStarted && manifester.IsAlive)
            {
                Assert.True(manifester.Join(TimeSpan.FromSeconds(10)));
            }
        }

        Assert.Null(sealError);
        Assert.True(sealResult);
        // With the task gate the manifest waits out the finalize and then opens fresh: no contention,
        // never the same or sealed session, and a usable attempt.
        Assert.Null(manifestError);
        Assert.NotNull(manifested);
        Assert.NotSame(session, manifested);
        Assert.False(_spool.IsFinalized(manifested!));
        Assert.NotEqual(session.Directory, manifested!.Directory);
        Assert.True(session.Finalized);
        Assert.Equal("Published", File.ReadAllText(session.Attempt.StatePath).Trim());
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(manifested, Identity, Engine, 0, new byte[] { 1, 2, 3 })
        );
        Assert.True(File.Exists(manifested.PagePath(0)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SealSession_ConcurrentFinalizer_WaitsForCloseUnderTheGate()
    {
        // The first finalizer's CloseAttempt runs under the task and session gates, so a second
        // finalizer that waits on the gate observes the closed attempt and its terminal STATE.
        // This holds the first finalizer inside CloseAttempt and proves the second cannot return
        // until the close (STATE write + lock release) is complete.
        const int taskId = 216;
        string directory = Path.Combine(_spoolDirectory, "close-under-gate");
        Directory.CreateDirectory(directory);
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = directory });
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);
        try
        {
            PageStreamSession session = spool.GetOrCreateSession(
                taskId,
                Identity,
                Engine,
                pageCount: 1
            );

            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            spool.CloseAttemptForTests = (attempt, state) =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                store.CloseAttempt(attempt, state);
            };

            // The second finalizer's lease no longer stops behind the first finalizer's monitor,
            // so it reaches EnterTaskMonitor and the contention seam fires before it parks on the
            // task monitor the first finalizer holds through the paused close.
            using var secondContended = new ManualResetEventSlim(false);
            spool.TaskLifecycleContendedForTests = id =>
            {
                if (id == taskId)
                {
                    secondContended.Set();
                }
            };

            bool? firstResult = null;
            Exception? firstError = null;
            var first = new Thread(() =>
            {
                try
                {
                    firstResult = spool.SealSession(session, PageSpoolState.Published);
                }
                catch (Exception ex)
                {
                    firstError = ex;
                }
            })
            {
                IsBackground = true,
                Name = "spool-seal-close-under-gate-first",
            };

            bool? secondResult = null;
            Exception? secondError = null;
            string? stateSeenBySecond = null;
            var second = new Thread(() =>
            {
                try
                {
                    secondResult = spool.SealSession(session, PageSpoolState.Published);
                    stateSeenBySecond = File.ReadAllText(session.Attempt.StatePath).Trim();
                }
                catch (Exception ex)
                {
                    secondError = ex;
                }
            })
            {
                IsBackground = true,
                Name = "spool-seal-close-under-gate-second",
            };

            bool firstStarted = false;
            bool secondStarted = false;
            try
            {
                first.Start();
                firstStarted = true;
                Assert.True(
                    entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                    "SealSession did not reach CloseAttemptForTests."
                );

                second.Start();
                secondStarted = true;
                // Deterministic blocking observation: the contention seam fires when the second
                // finalizer's non-blocking task-monitor probe fails, proving it is parked behind
                // the first finalizer — not merely "has not finished within some fixed timeout".
                Assert.True(
                    secondContended.Wait(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    ),
                    "The concurrent finalizer did not block behind the first finalizer."
                );
                Assert.True(second.IsAlive);

                release.Set();
                Assert.True(
                    first.Join(TimeSpan.FromSeconds(10)),
                    "The first finalizer did not return after CloseAttempt was released."
                );
                Assert.True(
                    second.Join(TimeSpan.FromSeconds(10)),
                    "The second finalizer did not return after the gate was released."
                );
            }
            finally
            {
                spool.TaskLifecycleContendedForTests = null;
                spool.CloseAttemptForTests = null;
                release.Set();
                if (firstStarted && first.IsAlive)
                {
                    first.Join(TimeSpan.FromSeconds(10));
                }

                if (secondStarted && second.IsAlive)
                {
                    second.Join(TimeSpan.FromSeconds(10));
                }
            }

            Assert.Null(firstError);
            Assert.Null(secondError);
            Assert.True(firstResult);
            Assert.False(secondResult);
            Assert.Equal("Published", stateSeenBySecond);
            Assert.Equal("Published", File.ReadAllText(session.Attempt.StatePath).Trim());
        }
        finally
        {
            spool.TaskLifecycleContendedForTests = null;
            spool.CloseAttemptForTests = null;
            spool.ShutdownGracefully();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_ClosesAttemptBeforeTheSessionBecomesUnobservable()
    {
        const int taskId = 215;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
        session.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromHours(48);

        using var removed = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        _spool.AfterSessionRemovedForTests = () =>
        {
            removed.Set();
            release.Wait();
        };

        Exception? sweepError = null;
        var sweeper = new Thread(() =>
        {
            try
            {
                _spool.SweepStale(SweepRetention);
            }
            catch (Exception ex)
            {
                sweepError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-sweep-removed-hook",
        };

        bool sweeperStarted = false;
        try
        {
            sweeper.Start();
            sweeperStarted = true;
            Assert.True(
                removed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "SweepStale did not reach the post-removal window."
            );

            // Once the session is absent from the map, the attempt must already be closed and marked
            // Interrupted, not still Active with its close pending off the gate.
            Assert.Null(_spool.TryGetSession(taskId));
            Assert.True(session.Finalized);
            Assert.Equal("Interrupted", File.ReadAllText(session.Attempt.StatePath).Trim());
        }
        finally
        {
            _spool.AfterSessionRemovedForTests = null;
            release.Set();
            if (sweeperStarted && sweeper.IsAlive)
            {
                Assert.True(sweeper.Join(TimeSpan.FromSeconds(10)));
            }
        }

        Assert.Null(sweepError);
        Assert.True(session.Finalized);
        Assert.True(Directory.Exists(session.Directory));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SealAndDetach_ForAReplacedSession_DoNotCloseTheNewOwnersAttempt()
    {
        const int taskId = 213;
        PageStreamSession old = _spool.GetOrCreateSession(taskId, IdentityA, Engine, 1);
        PageStreamSession current = _spool.GetOrCreateSession(taskId, IdentityB, Engine, 1);
        Assert.NotSame(old, current);

        Assert.False(_spool.SealSession(old, PageSpoolState.Abandoned));
        Assert.Null(_spool.Detach(old));

        Assert.Same(current, _spool.TryGetSession(taskId));
        Assert.False(_spool.IsFinalized(current));
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(current, IdentityB, Engine, 0, new byte[] { 1, 2, 3 })
        );
        Assert.True(File.Exists(current.PagePath(0)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentAssemblyClaims_HaveExactlyOneWinner()
    {
        const int taskId = 208;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
        int winners = 0;

        RunConcurrently(16, _ =>
        {
            if (_spool.TryBeginAssembly(session, Identity))
            {
                Interlocked.Increment(ref winners);
            }
        });

        Assert.Equal(1, winners);
        // The claim stays exclusive until the finalizer releases it.
        Assert.False(_spool.TryBeginAssembly(session, Identity));
        _spool.EndAssembly(session);
        Assert.True(_spool.TryBeginAssembly(session, Identity));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_ConcurrentWithActivity_KeepsLiveSessionsAndDropsIdleOnes()
    {
        const int liveTaskId = 209;
        const int recentTaskId = 210;
        const int idleTaskId = 211;

        PageStreamSession live = _spool.GetOrCreateSession(liveTaskId, Identity, Engine, 4);
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(live, Identity, Engine, 0, new byte[] { 1 })
        );

        // Older than the idle-reclaim threshold in spirit, but inside the retention window: a boundary
        // case that a correct sweep must keep.
        PageStreamSession recent = _spool.GetOrCreateSession(recentTaskId, Identity, Engine, 1);
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(recent, Identity, Engine, 0, new byte[] { 2 })
        );
        recent.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(30);

        PageStreamSession idle = _spool.GetOrCreateSession(idleTaskId, Identity, Engine, 1);
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(idle, Identity, Engine, 0, new byte[] { 3 })
        );
        idle.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromHours(48);

        RunConcurrently(4, worker =>
        {
            if (worker == 0)
            {
                for (int i = 0; i < 50; i++)
                {
                    _spool.SweepStale(SweepRetention);
                    Thread.Yield();
                }

                return;
            }

            for (int i = 0; i < 200; i++)
            {
                PageStreamSession session = _spool.GetOrCreateSession(
                    liveTaskId,
                    Identity,
                    Engine,
                    4
                );
                Assert.Equal(
                    CommitPageResult.Committed,
                    WritePage(session, Identity, Engine, 1, new byte[] { 4 })
                );
                Thread.Yield();
            }
        });

        // A session kept fresh by concurrent activity must survive the sweeps...
        Assert.Same(live, _spool.TryGetSession(liveTaskId));
        Assert.False(_spool.IsFinalized(live));
        Assert.True(Directory.Exists(live.Directory));
        Assert.Same(recent, _spool.TryGetSession(recentTaskId));
        Assert.False(recent.Finalized);

        // ...while one that has been idle past the retention window is interrupted, not deleted:
        // the attempt stays on disk marked Interrupted for the store's own TTL/LRU sweep.
        Assert.Null(_spool.TryGetSession(idleTaskId));
        Assert.True(idle.Finalized);
        Assert.True(Directory.Exists(idle.Directory));
        Assert.Equal("Interrupted", File.ReadAllText(idle.Attempt.StatePath).Trim());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Remove_ReclaimsTheDetachedAttemptUnderTheRootLock()
    {
        const int taskId = 217;
        // An explicit store so the test can observe the delete genuinely waiting on the spool root
        // lock (the RootLockContendedForTests seam) instead of a timed negative check.
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = _spoolDirectory });
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);
        try
        {
            PageStreamSession session = spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            string attemptDirectory = session.Directory;
            string taskDirectory = Path.GetDirectoryName(attemptDirectory)!;

            // Hold the root lock for the whole test: the delete must wait on it until released.
            using PageSpoolRootLock rootLock = PageSpoolRootLock.Acquire(
                spool.SpoolParent,
                timeout: null,
                TestContext.Current.CancellationToken
            );
            using var contended = new ManualResetEventSlim(false);
            store.RootLockContendedForTests = contended.Set;
            using var removeFinished = new ManualResetEventSlim(false);
            Exception? removeError = null;
            var remover = new Thread(() =>
            {
                try
                {
                    spool.Remove(taskId);
                }
                catch (Exception ex)
                {
                    removeError = ex;
                }
                finally
                {
                    removeFinished.Set();
                }
            })
            {
                IsBackground = true,
                Name = "spool-remove-root-lock",
            };

            bool started = false;
            try
            {
                remover.Start();
                started = true;
                Assert.True(
                    contended.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                    "Remove did not wait on the contended spool root lock."
                );

                // While the root lock is held the delete must not rename or delete anything: the
                // attempt directory is intact (no deleting-* sibling), the session is already
                // finalized, and its attempt already carries its terminal STATE (written by the
                // detach before the delete reached the lock).
                Assert.True(Directory.Exists(attemptDirectory));
                Assert.Empty(Directory.GetDirectories(taskDirectory, "deleting-*"));
                Assert.True(session.Finalized);
                Assert.Equal(
                    "Abandoned",
                    File.ReadAllText(Path.Combine(attemptDirectory, "STATE")).Trim()
                );
                Assert.False(removeFinished.IsSet);
            }
            finally
            {
                store.RootLockContendedForTests = null;
                rootLock.Dispose();
                if (started && remover.IsAlive)
                {
                    Assert.True(remover.Join(TimeSpan.FromSeconds(10)));
                }
            }

            Assert.True(removeFinished.IsSet);
            Assert.Null(removeError);
            Assert.False(Directory.Exists(attemptDirectory));
            Assert.Empty(Directory.GetDirectories(taskDirectory, "deleting-*"));
        }
        finally
        {
            spool.ShutdownGracefully();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConcurrentManifestDuringRemove_WaitsAndReturnsFreshSession()
    {
        // Remove finalizes (closing the attempt with its terminal STATE) before the session becomes
        // unobservable. A manifest arriving in that paused post-removal window blocks on the task
        // gate the remover holds, then deterministically opens a fresh attempt: no contention, and
        // the terminal STATE is already on disk the moment the session is gone.
        const int taskId = 218;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);

        using var removed = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        _spool.AfterSessionRemovedForTests = () =>
        {
            removed.Set();
            release.Wait();
        };

        // The manifest's lease no longer stops behind the paused remover, so it reaches
        // EnterTaskMonitor and the contention seam fires before it parks on the task monitor
        // the remover holds through the post-removal window.
        using var manifestContended = new ManualResetEventSlim(false);
        _spool.TaskLifecycleContendedForTests = id =>
        {
            if (id == taskId)
            {
                manifestContended.Set();
            }
        };

        Exception? removeError = null;
        var remover = new Thread(() =>
        {
            try
            {
                _spool.Remove(taskId);
            }
            catch (Exception ex)
            {
                removeError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-remove-paused-hook",
        };

        using var manifestEntered = new ManualResetEventSlim(false);
        PageStreamSession? manifested = null;
        Exception? manifestError = null;
        var manifester = new Thread(() =>
        {
            try
            {
                manifestEntered.Set();
                manifested = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            }
            catch (Exception ex)
            {
                manifestError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-manifest-during-remove",
        };

        bool removerStarted = false;
        bool manifesterStarted = false;
        try
        {
            remover.Start();
            removerStarted = true;
            Assert.True(
                removed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "Remove did not reach the post-removal window."
            );

            // In the paused window the session is already unobservable, but its attempt already
            // carries the terminal STATE (Remove detaches as Abandoned before the window) and the
            // directory is still in place for the delete that follows.
            Assert.Null(_spool.TryGetSession(taskId));
            Assert.Equal("Abandoned", File.ReadAllText(session.Attempt.StatePath).Trim());
            Assert.True(Directory.Exists(session.Directory));

            // The manifest blocks on the task gate the remover holds: it waits instead of wrapping
            // the attempt about to be reclaimed.
            manifester.Start();
            manifesterStarted = true;
            Assert.True(
                manifestEntered.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "The manifester did not start."
            );
            // Deterministic blocking observation: the contention seam fires when the manifest's
            // non-blocking task-monitor probe fails, proving it is parked behind the paused
            // remover — not merely "has not finished within some fixed timeout".
            Assert.True(
                manifestContended.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "The manifest did not block on the task gate behind the remove."
            );
            Assert.True(manifester.IsAlive);
        }
        finally
        {
            _spool.TaskLifecycleContendedForTests = null;
            _spool.AfterSessionRemovedForTests = null;
            release.Set();
            if (removerStarted && remover.IsAlive)
            {
                Assert.True(remover.Join(TimeSpan.FromSeconds(10)));
            }

            if (manifesterStarted && manifester.IsAlive)
            {
                Assert.True(manifester.Join(TimeSpan.FromSeconds(10)));
            }
        }

        Assert.Null(removeError);
        Assert.Null(manifestError);
        Assert.NotNull(manifested);
        Assert.NotSame(session, manifested);
        Assert.False(_spool.IsFinalized(manifested!));
        Assert.NotEqual(session.Directory, manifested!.Directory);
        Assert.True(session.Finalized);
        // The fresh session is fully usable.
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(manifested, Identity, Engine, 0, new byte[] { 4, 5 })
        );
        Assert.True(File.Exists(manifested.PagePath(0)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CollidingTaskIds_UnrelatedTaskLifecycleIsNotBlocked()
    {
        // These two task ids hashed to the same stripe under the old fixed-256 task gates
        // (1 % 256 == 257 % 256). The per-task lifecycle entries must not serialize unrelated
        // tasks: a task-A finalizer paused mid-close must not hold up a task-B open/seal.
        const int taskA = 1;
        const int taskB = 257;
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = _spoolDirectory });
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);
        try
        {
            PageStreamSession sessionA = spool.GetOrCreateSession(taskA, Identity, Engine, 1);

            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            spool.CloseAttemptForTests = (attempt, state) =>
            {
                if (ReferenceEquals(attempt, sessionA.Attempt))
                {
                    entered.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                }

                store.CloseAttempt(attempt, state);
            };

            bool? sealAResult = null;
            Exception? sealAError = null;
            var sealerA = new Thread(() =>
            {
                try
                {
                    sealAResult = spool.SealSession(sessionA, PageSpoolState.Published);
                }
                catch (Exception ex)
                {
                    sealAError = ex;
                }
            })
            {
                IsBackground = true,
                Name = "spool-colliding-seal-a",
            };

            PageStreamSession? sessionB = null;
            bool? sealBResult = null;
            Exception? unrelatedError = null;
            using var unrelatedFinished = new ManualResetEventSlim(false);
            Thread? unrelated = null;
            bool sealerStarted = false;
            bool unrelatedStarted = false;
            try
            {
                sealerA.Start();
                sealerStarted = true;
                Assert.True(
                    entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                    "SealSession did not reach CloseAttemptForTests."
                );

                // Task B's whole lifecycle must run to completion while task A's finalizer is
                // paused mid-close: a shared lifecycle entry would block this until A released.
                unrelated = new Thread(() =>
                {
                    try
                    {
                        sessionB = spool.GetOrCreateSession(taskB, Identity, Engine, 1);
                        sealBResult = spool.SealSession(sessionB, PageSpoolState.Published);
                    }
                    catch (Exception ex)
                    {
                        unrelatedError = ex;
                    }
                    finally
                    {
                        unrelatedFinished.Set();
                    }
                })
                {
                    IsBackground = true,
                    Name = "spool-colliding-unrelated-b",
                };

                unrelated.Start();
                unrelatedStarted = true;
                Assert.True(
                    unrelatedFinished.Wait(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    ),
                    "Task B's lifecycle was blocked by task A's paused close."
                );

                release.Set();
                Assert.True(
                    sealerA.Join(TimeSpan.FromSeconds(10)),
                    "Task A's finalizer did not return after the close was released."
                );
                Assert.True(unrelated.Join(TimeSpan.FromSeconds(10)));
            }
            finally
            {
                release.Set();
                if (sealerStarted && sealerA.IsAlive)
                {
                    sealerA.Join(TimeSpan.FromSeconds(10));
                }

                if (unrelatedStarted && unrelated?.IsAlive == true)
                {
                    unrelated.Join(TimeSpan.FromSeconds(10));
                }
            }

            Assert.Null(sealAError);
            Assert.True(sealAResult);
            Assert.Null(unrelatedError);
            Assert.True(sealBResult);
            Assert.NotNull(sessionB);
            Assert.Equal("Published", File.ReadAllText(sessionA.Attempt.StatePath).Trim());
            Assert.Equal("Published", File.ReadAllText(sessionB!.Attempt.StatePath).Trim());
        }
        finally
        {
            spool.CloseAttemptForTests = null;
            spool.ShutdownGracefully();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_SameTaskManifestWaitsBehindSweepAndOpensFreshUsableSession()
    {
        // Finding 6: a same-task manifest arriving while a sweep is paused must serialize behind
        // the sweep's lifecycle monitor instead of proceeding (or wrapping the attempt being
        // closed), and must then open a fresh usable session beside the interrupted one.
        const int taskId = 305;
        PageStreamSession session = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
        session.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromHours(48);

        using var removed = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        _spool.AfterSessionRemovedForTests = () =>
        {
            removed.Set();
            release.Wait();
        };

        // The manifest's lease no longer stops behind the paused sweep, so it reaches
        // EnterTaskMonitor and the contention seam fires before it parks on the task monitor
        // the sweep holds through the post-removal window.
        using var manifestContended = new ManualResetEventSlim(false);
        _spool.TaskLifecycleContendedForTests = id =>
        {
            if (id == taskId)
            {
                manifestContended.Set();
            }
        };

        Exception? sweepError = null;
        var sweeper = new Thread(() =>
        {
            try
            {
                _spool.SweepStale(SweepRetention);
            }
            catch (Exception ex)
            {
                sweepError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-sweep-paused-removed",
        };

        PageStreamSession? manifested = null;
        Exception? manifestError = null;
        var manifester = new Thread(() =>
        {
            try
            {
                manifested = _spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            }
            catch (Exception ex)
            {
                manifestError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-manifest-behind-sweep",
        };

        bool sweeperStarted = false;
        bool manifesterStarted = false;
        try
        {
            sweeper.Start();
            sweeperStarted = true;
            Assert.True(
                removed.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "SweepStale did not reach the post-removal window."
            );

            // While the sweep is paused the session is already gone, finalized and marked
            // Interrupted on disk; the directory stays for the store's own reclaim.
            Assert.Null(_spool.TryGetSession(taskId));
            Assert.True(session.Finalized);
            Assert.Equal("Interrupted", File.ReadAllText(session.Attempt.StatePath).Trim());
            Assert.True(Directory.Exists(session.Directory));

            manifester.Start();
            manifesterStarted = true;
            // Deterministic blocking observation: the contention seam fires when the manifest's
            // non-blocking task-monitor probe fails, proving it is parked behind the paused
            // sweep — not merely "has not finished within some fixed timeout".
            Assert.True(
                manifestContended.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "The manifest did not block behind the sweep's task lifecycle."
            );
            Assert.True(manifester.IsAlive);
        }
        finally
        {
            _spool.TaskLifecycleContendedForTests = null;
            _spool.AfterSessionRemovedForTests = null;
            release.Set();
            if (sweeperStarted && sweeper.IsAlive)
            {
                Assert.True(sweeper.Join(TimeSpan.FromSeconds(10)));
            }

            if (manifesterStarted && manifester.IsAlive)
            {
                Assert.True(manifester.Join(TimeSpan.FromSeconds(10)));
            }
        }

        Assert.Null(sweepError);
        Assert.Null(manifestError);
        Assert.NotNull(manifested);
        Assert.NotSame(session, manifested);
        Assert.Same(manifested, _spool.TryGetSession(taskId));
        Assert.False(_spool.IsFinalized(manifested!));
        // Interrupted is not a terminal adoption state (only Abandoned/Published/Quarantined are):
        // the matching manifest resumes the same attempt directory inside the retention window,
        // in a fresh session instance wrapping a freshly opened handle on it.
        Assert.Equal(session.Directory, manifested!.Directory);
        Assert.True(session.Finalized);
        Assert.True(Directory.Exists(session.Directory));
        // The fresh session is fully usable.
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(manifested, Identity, Engine, 0, new byte[] { 7, 8 })
        );
        Assert.True(File.Exists(manifested.PagePath(0)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetOrCreateSession_ReusesActiveSessionWhenSpoolOverSoftLimitDespiteFailedNewIdentityOpen()
    {
        // The soft limit is 1 byte and the session holds a committed 3-byte page, so the spool
        // is over the limit with its only attempt active. A repeat manifest with the SAME
        // identity must reuse the live session without running the reconcile/capacity check at
        // all (the held short-circuit); a manifest with a DIFFERENT identity cannot reuse, and
        // the capacity check must then refuse the fresh open because the sweep cannot reclaim
        // the active attempt.
        const int taskId = 306;
        string directory = Path.Combine(_spoolDirectory, "soft-limit");
        Directory.CreateDirectory(directory);
        var config = Options.Create(
            new UpscalerConfig { SpoolDirectory = directory, SpoolSoftLimitBytes = "1" }
        );
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);
        try
        {
            PageStreamSession session = spool.GetOrCreateSession(taskId, IdentityA, Engine, 1);

            // Push the spool over its 1-byte soft limit: one committed 3-byte page.
            string temp;
            using (FileStream output = spool.BeginPageWrite(session, 0, out temp))
            {
                output.Write([1, 2, 3]);
            }

            Assert.Equal(
                CommitPageResult.Committed,
                spool.TryCommitPage(session, IdentityA, Engine, 0, temp, 3)
            );
            Assert.True(store.ApproxTotalBytes > 1);

            // Same identity: the held session is reused as-is — no reconcile, no capacity
            // check, same instance, still current.
            PageStreamSession reused = spool.GetOrCreateSession(taskId, IdentityA, Engine, 1);
            Assert.Same(session, reused);
            Assert.False(spool.IsFinalized(reused));
            Assert.Same(session, spool.TryGetSession(taskId));

            // Different identity: the old attempt is still active and the sweep cannot reclaim
            // it, so the fresh open is refused by the capacity check.
            Assert.Throws<PageSpoolCapacityException>(() =>
                spool.GetOrCreateSession(taskId, IdentityB, Engine, 1)
            );

            // The refused open left the live session untouched: still current, not finalized,
            // its attempt still open, and no second attempt was ever created.
            Assert.Same(session, spool.TryGetSession(taskId));
            Assert.False(spool.IsFinalized(session));
            Assert.False(session.Attempt.Closed);
            Assert.Equal(1, store.OpenAttemptCount);

            // The same-identity manifest still reuses the session after the refused open.
            Assert.Same(session, spool.GetOrCreateSession(taskId, IdentityA, Engine, 1));
        }
        finally
        {
            spool.ShutdownGracefully();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OpenSession_ExistingSessionLease_HoldsSessionGateAcrossStoreOpen()
    {
        // The existing-session mismatch path holds the old session's gate across the store's
        // open as the attempt ownership lease: a concurrent seal of the old session must wait
        // on that gate instead of closing the attempt mid-open. If the lease were dropped
        // before OpenOrAdopt, the seal would succeed while the open is paused and the
        // contention seam would never fire.
        const int taskId = 307;
        PageStreamSession old = _spool.GetOrCreateSession(taskId, IdentityA, Engine, 1);

        using var storeOpened = new ManualResetEventSlim(false);
        using var releaseOpen = new ManualResetEventSlim(false);
        using var gateContended = new ManualResetEventSlim(false);
        _spool.AfterStoreOpenForTests = () =>
        {
            storeOpened.Set();
            Assert.True(releaseOpen.Wait(TimeSpan.FromSeconds(10)));
        };
        _spool.SessionGateContendedForTests = id =>
        {
            if (id == taskId)
            {
                gateContended.Set();
            }
        };

        PageStreamSession? opened = null;
        Exception? openError = null;
        var opener = new Thread(() =>
        {
            try
            {
                opened = _spool.GetOrCreateSession(taskId, IdentityB, Engine, 1);
            }
            catch (Exception ex)
            {
                openError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-open-lease-holder",
        };

        bool? sealResult = null;
        Exception? sealError = null;
        var sealer = new Thread(() =>
        {
            try
            {
                sealResult = _spool.SealSession(old, PageSpoolState.Published);
            }
            catch (Exception ex)
            {
                sealError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-seal-vs-open-lease",
        };

        bool openerStarted = false;
        bool sealerStarted = false;
        try
        {
            opener.Start();
            openerStarted = true;
            Assert.True(
                storeOpened.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "The open did not reach the post-store-open window."
            );

            // The open is paused after the store open while still holding the old session's
            // gate (the attempt ownership lease). The seal's non-blocking gate probe must fail
            // and it must wait outside the task monitor; the old session is still current.
            sealer.Start();
            sealerStarted = true;
            Assert.True(
                gateContended.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "SealSession did not contend on the session gate held by the open."
            );
            Assert.True(sealer.IsAlive);
            Assert.Same(old, _spool.TryGetSession(taskId));

            releaseOpen.Set();
            Assert.True(
                opener.Join(TimeSpan.FromSeconds(10)),
                "The open did not finish after the store window was released."
            );
            Assert.True(
                sealer.Join(TimeSpan.FromSeconds(10)),
                "The seal did not finish after the open released the session gate."
            );
        }
        finally
        {
            _spool.AfterStoreOpenForTests = null;
            _spool.SessionGateContendedForTests = null;
            releaseOpen.Set();
            if (openerStarted && opener.IsAlive)
            {
                opener.Join(TimeSpan.FromSeconds(10));
            }

            if (sealerStarted && sealer.IsAlive)
            {
                sealer.Join(TimeSpan.FromSeconds(10));
            }
        }

        Assert.Null(openError);
        Assert.Null(sealError);
        Assert.NotNull(opened);
        Assert.Equal(IdentityB, opened!.Identity);
        Assert.Same(opened, _spool.TryGetSession(taskId));
        Assert.False(_spool.IsFinalized(opened));
        Assert.Equal(
            CommitPageResult.Committed,
            WritePage(opened, IdentityB, Engine, 0, new byte[] { 4, 5 })
        );
        Assert.True(File.Exists(opened.PagePath(0)));

        // The seal waited out the open: by the time it took the gate the replacement session
        // was already in place, so its compare-and-remove failed and it never touched the
        // replacement's attempt. The old session was finalized by the replacement, and its
        // mismatched attempt was abandoned by the store's open (directory left for the sweep).
        Assert.False(sealResult);
        Assert.True(old.Finalized);
        Assert.Equal("Abandoned", File.ReadAllText(old.Attempt.StatePath).Trim());
        Assert.True(Directory.Exists(old.Directory));
        Assert.False(opened.Attempt.Closed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ShutdownGracefully_WaitsForInFlightOpenAndInterruptsItsSession()
    {
        // Finding 3: a shutdown parked behind an in-flight open must not race the session install;
        // once the open completes, the shutdown finalizes the session it installed (Interrupted)
        // and closes its attempt before clearing the store.
        const int taskId = 300;
        string directory = Directory
            .CreateTempSubdirectory("page_stream_spool_shutdown_vs_open")
            .FullName;
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = directory });
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);

        using var storeReturned = new ManualResetEventSlim(false);
        using var releaseOpen = new ManualResetEventSlim(false);
        using var shutdownContended = new ManualResetEventSlim(false);
        spool.AfterStoreOpenForTests = () =>
        {
            storeReturned.Set();
            Assert.True(releaseOpen.Wait(TimeSpan.FromSeconds(10)));
        };
        spool.ShutdownContendedForTests = shutdownContended.Set;

        PageStreamSession? opened = null;
        Exception? openError = null;
        var opener = new Thread(() =>
        {
            try
            {
                opened = spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            }
            catch (Exception ex)
            {
                openError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-open-paused-after-store",
        };

        Exception? shutdownError = null;
        var shutdown = new Thread(() =>
        {
            try
            {
                spool.ShutdownGracefully();
            }
            catch (Exception ex)
            {
                shutdownError = ex;
            }
        })
        {
            IsBackground = true,
            Name = "spool-shutdown-vs-open",
        };

        bool openerStarted = false;
        bool shutdownStarted = false;
        try
        {
            opener.Start();
            openerStarted = true;
            Assert.True(
                storeReturned.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "The open did not reach the post-store-open window."
            );

            // The open holds the lifecycle read lock with its attempt in the store but no session
            // installed yet; the shutdown must wait for it instead of racing the install.
            shutdown.Start();
            shutdownStarted = true;
            Assert.True(
                shutdownContended.Wait(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                ),
                "Shutdown did not contend on the lifecycle lock held by the open."
            );

            Assert.False(store.IsShutDown);
            Assert.Null(spool.TryGetSession(taskId));
            Assert.True(shutdown.IsAlive);

            releaseOpen.Set();
            Assert.True(
                opener.Join(TimeSpan.FromSeconds(10)),
                "The open did not complete after the store window was released."
            );
            Assert.True(
                shutdown.Join(TimeSpan.FromSeconds(10)),
                "The shutdown did not complete after the open released the lifecycle lock."
            );

            Assert.Null(openError);
            Assert.Null(shutdownError);
            Assert.NotNull(opened);
            // The shutdown finalized the session the open installed while it was paused:
            // Interrupted on disk, removed from the map, attempt closed and its lock released.
            Assert.True(opened.Finalized);
            Assert.Null(spool.TryGetSession(taskId));
            Assert.Equal("Interrupted", File.ReadAllText(opened.Attempt.StatePath).Trim());
            Assert.True(Directory.Exists(opened.Directory));
            Assert.True(store.IsShutDown);
            Assert.Equal(0, store.OpenAttemptCount);

            using (
                PageSpoolAttemptLock? released = PageSpoolAttemptLock.TryAcquire(opened.Directory)
            )
            {
                Assert.NotNull(released);
            }

            // After the shutdown the spool refuses new sessions.
            Assert.Throws<PageSpoolException>(() =>
                spool.GetOrCreateSession(taskId, Identity, Engine, 1)
            );
        }
        finally
        {
            spool.AfterStoreOpenForTests = null;
            spool.ShutdownContendedForTests = null;
            releaseOpen.Set();
            if (openerStarted && opener.IsAlive)
            {
                opener.Join(TimeSpan.FromSeconds(10));
            }

            if (shutdownStarted && shutdown.IsAlive)
            {
                shutdown.Join(TimeSpan.FromSeconds(10));
            }

            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of the test temp directory.
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SealSession_ThrowingClose_StillDetachesRemovesAndRunsRemovalHook()
    {
        // Finding 2 at the spool layer: an attempt close whose lock dispose throws must propagate,
        // but the detach, the session removal and the post-removal hook must still run.
        const int taskId = 301;
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = _spoolDirectory });
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);
        PageSpoolAttemptLock? attemptLock = null;
        try
        {
            PageStreamSession session = spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            attemptLock = session.Attempt.AttemptLock;
            Assert.NotNull(attemptLock);

            // The close writes the STATE, then the lock dispose throws after the OS lock is already
            // released: the exception must propagate out of SealSession.
            attemptLock.AfterDisposeForTests = () =>
                throw new UnauthorizedAccessException("injected");

            using var removed = new ManualResetEventSlim(false);
            spool.AfterSessionRemovedForTests = removed.Set;

            Assert.Throws<UnauthorizedAccessException>(() =>
                spool.SealSession(session, PageSpoolState.Published)
            );

            Assert.True(removed.IsSet);
            Assert.True(session.Finalized);
            Assert.Null(spool.TryGetSession(taskId));
            Assert.Equal(0, store.OpenAttemptCount);
            Assert.Equal("Published", File.ReadAllText(session.Attempt.StatePath).Trim());

            // The hook ran after the stream dispose, so the attempt lock is genuinely free.
            using (
                PageSpoolAttemptLock? reacquired = PageSpoolAttemptLock.TryAcquire(
                    session.Directory
                )
            )
            {
                Assert.NotNull(reacquired);
            }
        }
        finally
        {
            spool.AfterSessionRemovedForTests = null;
            // The attempt is closed and its lock reference cleared; the captured handle is the
            // only place the seam is still reachable, and clearing it keeps it from leaking.
            attemptLock?.AfterDisposeForTests = null;
            spool.ShutdownGracefully();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SweepStale_ContinuesPastAThrowingClose()
    {
        // Finding 2 sweep resilience: one session's close throwing must not abort the sweep of the
        // remaining sessions — every idle session is still interrupted, removed and unlocked.
        const int firstTaskId = 302;
        const int secondTaskId = 303;
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = _spoolDirectory });
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);
        try
        {
            PageStreamSession first = spool.GetOrCreateSession(firstTaskId, Identity, Engine, 1);
            PageStreamSession second = spool.GetOrCreateSession(secondTaskId, Identity, Engine, 1);
            first.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromHours(48);
            second.LastTouchedUtc = DateTime.UtcNow - TimeSpan.FromHours(48);

            // The close always runs; the first attempt's close additionally throws after closing.
            spool.CloseAttemptForTests = (attempt, state) =>
            {
                store.CloseAttempt(attempt, state);
                if (ReferenceEquals(attempt, first.Attempt))
                {
                    throw new UnauthorizedAccessException("injected");
                }
            };

            // Must not throw: one throwing close must not abort the rest of the sweep.
            spool.SweepStale(SweepRetention);

            Assert.Null(spool.TryGetSession(firstTaskId));
            Assert.Null(spool.TryGetSession(secondTaskId));
            Assert.True(first.Finalized);
            Assert.True(second.Finalized);
            Assert.Equal("Interrupted", File.ReadAllText(first.Attempt.StatePath).Trim());
            Assert.Equal("Interrupted", File.ReadAllText(second.Attempt.StatePath).Trim());
            Assert.True(Directory.Exists(first.Directory));
            Assert.True(Directory.Exists(second.Directory));
            Assert.Equal(0, store.OpenAttemptCount);

            using (
                PageSpoolAttemptLock? firstLock = PageSpoolAttemptLock.TryAcquire(first.Directory)
            )
            {
                Assert.NotNull(firstLock);
            }

            using (
                PageSpoolAttemptLock? secondLock = PageSpoolAttemptLock.TryAcquire(second.Directory)
            )
            {
                Assert.NotNull(secondLock);
            }
        }
        finally
        {
            spool.CloseAttemptForTests = null;
            spool.ShutdownGracefully();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SealSession_STATEWriteUnauthorized_StillClosesRemovesAndReleasesLock()
    {
        // The STATE write is best effort: a throwing hook proves the seal survives a failed STATE
        // write — the lock is still released, the attempt closed and the session still removed.
        const int taskId = 304;
        var config = Options.Create(new UpscalerConfig { SpoolDirectory = _spoolDirectory });
        var store = new PageSpoolStore(config, Substitute.For<ILogger<PageSpoolStore>>());
        var spool = new PageStreamSpool(Substitute.For<ILogger<PageStreamSpool>>(), config, store);
        try
        {
            PageStreamSession session = spool.GetOrCreateSession(taskId, Identity, Engine, 1);
            session.Attempt.BeforeStateWriteForTests = () =>
                throw new UnauthorizedAccessException("injected");

            Assert.True(spool.SealSession(session, PageSpoolState.Published));
            Assert.True(session.Finalized);
            Assert.Null(spool.TryGetSession(taskId));
            Assert.Equal(0, store.OpenAttemptCount);
            Assert.True(session.Attempt.Closed);

            using (
                PageSpoolAttemptLock? reacquired = PageSpoolAttemptLock.TryAcquire(
                    session.Directory
                )
            )
            {
                Assert.NotNull(reacquired);
            }

            // The STATE file is best effort and may still hold the pre-seal state; assert the
            // cleanup, not the exact STATE content.
        }
        finally
        {
            spool.ShutdownGracefully();
        }
    }

    /// <summary>
    /// Writes and commits one page the way the server's upload handler does: stream to a temp file,
    /// then commit under the identity resolved from the manifest, cleaning up on rejection.
    /// </summary>
    private CommitPageResult WritePage(
        PageStreamSession session,
        string expectedIdentity,
        string expectedEngineIdentity,
        int pageIndex,
        byte[] payload
    )
    {
        string temp;
        using (FileStream output = _spool.BeginPageWrite(session, pageIndex, out temp))
        {
            output.Write(payload);
        }

        CommitPageResult result = _spool.TryCommitPage(
            session,
            expectedIdentity,
            expectedEngineIdentity,
            pageIndex,
            temp,
            payload.Length
        );
        if (result != CommitPageResult.Committed)
        {
            TryDeleteTemp(temp);
        }

        return result;
    }

    /// <summary>
    /// Best-effort temp cleanup, mirroring the server's own: an identity reset can delete the session
    /// directory — and the temp file inside it — before the commit is rejected.
    /// </summary>
    private static void TryDeleteTemp(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (IOException)
        {
            // The session directory was already reclaimed; there is nothing left to clean up.
        }
    }

    /// <summary>
    /// Runs <paramref name="workerCount"/> bodies on dedicated threads released together, so the
    /// operations genuinely overlap. A thread-pool start gate would serialize on a starved pool
    /// (the pool grows only after it notices blocked work), which would weaken every assertion here.
    /// </summary>
    private static void RunConcurrently(int workerCount, Action<int> body)
    {
        using var start = new ManualResetEventSlim(false);
        var failures = new ConcurrentQueue<Exception>();
        var threads = new Thread[workerCount];

        for (int i = 0; i < workerCount; i++)
        {
            int worker = i;
            threads[i] = new Thread(() =>
            {
                try
                {
                    start.Wait();
                    body(worker);
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            })
            {
                IsBackground = true,
                Name = $"spool-concurrency-{worker}",
            };
            threads[i].Start();
        }

        start.Set();

        foreach (Thread thread in threads)
        {
            Assert.True(
                thread.Join(TimeSpan.FromMinutes(1)),
                "A spool concurrency worker did not finish."
            );
        }

        if (!failures.IsEmpty)
        {
            throw new AggregateException(failures);
        }
    }

    /// <summary>
    /// Reads mutable session state the way the spool itself does — under the session gate — instead of
    /// racing a writer that is mid-update.
    /// </summary>
    private static T ReadUnderGate<T>(PageStreamSession session, Func<PageStreamSession, T> read)
    {
        lock (session.Gate)
        {
            return read(session);
        }
    }

    private static string PageFileName(int pageIndex) => $"page_{pageIndex:D8}.bin";

    /// <summary>Payload marker that identifies the engine that produced a page.</summary>
    private static byte MarkerFor(string identity) => identity == IdentityA ? (byte)1 : (byte)2;
}
