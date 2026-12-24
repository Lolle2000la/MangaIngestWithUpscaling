using System.Collections.Concurrent;
using System.Reflection;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Inference;

/// <summary>
/// Covers <see cref="IOnnxSessionFactory.EvictIdleUpscaleSessions"/>: the synchronous, idle-only,
/// upscale-namespace-only LRU eviction API used to hand VRAM back to the GPU AVIF encoder.
/// </summary>
public class OnnxSessionFactoryEvictionTests : IDisposable
{
    private readonly string _dir;

    public OnnxSessionFactoryEvictionTests() =>
        _dir = Path.Combine(Path.GetTempPath(), $"session_eviction_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string ModelPath() => TinyOnnxModel.WriteNearestUpscaler(_dir, 2);

    private static OnnxSessionFactory CreateFactory(int capacity = 3)
    {
        var config = Options.Create(new UpscalerConfig { UseCPU = true, MaxCachedSessions = 8 });
        var factory = new OnnxSessionFactory(config, NullLogger<OnnxSessionFactory>.Instance);
        factory.CapacityResolverOverride = _ => capacity;
        return factory;
    }

    /// <summary>Acquires a variant and releases its lease immediately, leaving the entry idle.</summary>
    private static InferenceSession AcquireIdle(
        OnnxSessionFactory factory,
        string modelPath,
        string variant
    )
    {
        using SessionLease lease = factory.AcquireSession(modelPath, variant);
        return lease.Session;
    }

    private static string[] ResidentVariants(OnnxSessionFactory factory) =>
        [
            .. factory
                .GetResidentUpscaleSessionVariants()
                .Select(key => key.Variant)
                .OrderBy(variant => variant, StringComparer.Ordinal),
        ];

    /// <summary>
    /// Holds a lease for <paramref name="variant"/> on a dedicated thread and blocks until
    /// <paramref name="release"/> is set. Used because the caller may not hold a scope on the thread
    /// calling the synchronous eviction API.
    /// </summary>
    private static Task HoldLeaseOnAnotherThread(
        OnnxSessionFactory factory,
        string modelPath,
        string variant,
        ManualResetEventSlim ready,
        ManualResetEventSlim release
    ) =>
        Task.Factory.StartNew(
            () =>
            {
                using SessionLease lease = factory.AcquireSession(modelPath, variant);
                ready.Set();
                release.Wait(TimeSpan.FromSeconds(15));
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    private static async Task<bool> WaitUntilDisposedAsync(
        InferenceSession session,
        CancellationToken cancellationToken
    )
    {
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            if (IsDisposed(session))
            {
                return true;
            }

            await Task.Delay(10, cancellationToken);
        }

        return IsDisposed(session);
    }

    private static bool IsDisposed(InferenceSession session)
    {
        FieldInfo handle = typeof(InferenceSession).GetField(
            "_nativeHandle",
            BindingFlags.Instance | BindingFlags.NonPublic
        )
            ?? throw new InvalidOperationException(
                "InferenceSession._nativeHandle was not found; the disposal probe needs updating."
            );

        return (IntPtr)handle.GetValue(session)! == IntPtr.Zero;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_WithoutHints_EvictsOldestIdleFirstUpToMax()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");
        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");

        int evicted = factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0);

        Assert.Equal(1, evicted);
        // Checked immediately, with no wait: eviction disposes before returning.
        Assert.True(
            IsDisposed(sessionV1),
            "the least recently used idle upscale session was not evicted"
        );
        Assert.False(IsDisposed(sessionV2));
        Assert.False(IsDisposed(sessionV3));
        Assert.Equal(["v2", "v3"], ResidentVariants(factory));

        evicted = factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 0);

        Assert.Equal(2, evicted);
        Assert.True(IsDisposed(sessionV2));
        Assert.True(IsDisposed(sessionV3));
        Assert.Empty(ResidentVariants(factory));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_WithHints_EvictsFarthestHintedIdleFirstAndKeepsHints()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");
        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");

        factory.SetUpscaleSessionHints([
            new SessionUseHint(modelPath, "v1", 2),
            new SessionUseHint(modelPath, "v2", 5),
            new SessionUseHint(modelPath, "v3", 1),
        ]);
        long epochBefore = factory.UpscaleSessionHintEpoch;

        Assert.Equal(1, factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0));
        Assert.True(
            IsDisposed(sessionV2),
            "the farthest next-use hinted session was not evicted first"
        );
        Assert.False(IsDisposed(sessionV1));
        Assert.False(IsDisposed(sessionV3));

        Assert.Equal(1, factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0));
        Assert.True(IsDisposed(sessionV1), "the next farthest hinted session was not evicted");
        Assert.False(IsDisposed(sessionV3));

        // Hints are advisory and untouched by eviction; the epoch does not move.
        Assert.Equal(epochBefore, factory.UpscaleSessionHintEpoch);
        Assert.Equal(3, factory.GetUpscaleSessionHints().Count);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_EvictsUnhintedBeforeOlderHintedButHintedIsEvictable()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 2);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");

        // v1 is older, but hinted as the next use; v2 is newer and unhinted.
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        Assert.Equal(1, factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0));
        Assert.True(
            IsDisposed(sessionV2),
            "the unhinted idle session was not evicted before the older hinted one"
        );
        Assert.False(IsDisposed(sessionV1));

        // Under memory pressure a hinted idle entry is still evictable.
        Assert.Equal(1, factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0));
        Assert.True(
            IsDisposed(sessionV1),
            "the hinted idle session was not evictable under memory pressure"
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_StopsAtKeepAtLeastFloor()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");
        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");

        int evicted = factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 2);

        Assert.Equal(1, evicted);
        Assert.True(IsDisposed(sessionV1));
        Assert.False(IsDisposed(sessionV2));
        Assert.False(IsDisposed(sessionV3));
        Assert.Equal(["v2", "v3"], ResidentVariants(factory));

        // Already at the floor: nothing is evicted.
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 2));
        Assert.False(IsDisposed(sessionV2));
        Assert.False(IsDisposed(sessionV3));

        // A negative floor is clamped to zero.
        Assert.Equal(2, factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: -10));
        Assert.True(IsDisposed(sessionV2));
        Assert.True(IsDisposed(sessionV3));
        Assert.Empty(ResidentVariants(factory));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_ProtectsResidentKeyAndCountsItTowardKeepAtLeast()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");
        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");

        int evicted = factory.EvictIdleUpscaleSessions(
            maxToEvict: 5,
            keepAtLeast: 0,
            protectModelPath: modelPath,
            protectVariant: "v1"
        );

        Assert.Equal(2, evicted);
        Assert.False(IsDisposed(sessionV1));
        Assert.True(IsDisposed(sessionV2));
        Assert.True(IsDisposed(sessionV3));
        Assert.Equal(["v1"], ResidentVariants(factory));

        // The protected resident entry counts toward the floor: the next call evicts nothing.
        Assert.Equal(
            0,
            factory.EvictIdleUpscaleSessions(
                maxToEvict: 5,
                keepAtLeast: 0,
                protectModelPath: modelPath,
                protectVariant: "v1"
            )
        );
        Assert.False(IsDisposed(sessionV1));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_ProtectPathIsNormalizedToFullPath()
    {
        string modelPath = ModelPath();
        string dottedPath = Path.Combine(_dir, "nested", "..", "tiny-upscaler.onnx");
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");
        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");

        int evicted = factory.EvictIdleUpscaleSessions(
            maxToEvict: 5,
            keepAtLeast: 0,
            protectModelPath: dottedPath,
            protectVariant: "v1"
        );

        Assert.Equal(2, evicted);
        Assert.False(
            IsDisposed(sessionV1),
            "the dotted protect path did not normalize to the resident full-path key"
        );
        Assert.True(IsDisposed(sessionV2));
        Assert.True(IsDisposed(sessionV3));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvictIdleUpscaleSessions_SkipsLeasedEntries()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");
        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");

        using var leaseReady = new ManualResetEventSlim(false);
        using var releaseLease = new ManualResetEventSlim(false);
        Task leaseTask = HoldLeaseOnAnotherThread(
            factory,
            modelPath,
            "v1",
            leaseReady,
            releaseLease
        );
        Assert.True(
            leaseReady.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );

        // The leased v1 is skipped and the two idle entries are selected under _lock; the write
        // lock then waits out the other thread's lease scope before disposing, which is the
        // documented contract for "other threads' scopes are waited out".
        Task<int> evictTask = Task.Factory.StartNew(
            () => factory.EvictIdleUpscaleSessions(maxToEvict: 2, keepAtLeast: 0),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        Assert.True(
            SpinWait.SpinUntil(
                () => factory.GetResidentUpscaleSessionVariants().Count == 1,
                TimeSpan.FromSeconds(10)
            ),
            "eviction did not remove the two idle entries"
        );
        Assert.False(evictTask.IsCompleted);
        Assert.False(IsDisposed(sessionV2));

        releaseLease.Set();
        Assert.Equal(
            2,
            await evictTask.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken
            )
        );
        await leaseTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(IsDisposed(sessionV2));
        Assert.True(IsDisposed(sessionV3));
        Assert.False(IsDisposed(sessionV1), "the leased entry was evicted");
        Assert.Equal(["v1"], ResidentVariants(factory));

        // The leased session stayed usable: re-acquiring v1 reuses the same resident instance.
        using (SessionLease again = factory.AcquireSession(modelPath, "v1"))
        {
            Assert.Same(sessionV1, again.Session);
            Assert.False(again.Created);
        }

        // With only a leased candidate left, the eviction selects nothing under _lock, returns 0
        // synchronously, and never blocks on the other thread's scope.
        using var leaseReady2 = new ManualResetEventSlim(false);
        using var releaseLease2 = new ManualResetEventSlim(false);
        Task leaseTask2 = HoldLeaseOnAnotherThread(
            factory,
            modelPath,
            "v1",
            leaseReady2,
            releaseLease2
        );
        try
        {
            Assert.True(
                leaseReady2.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
            Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 0));
            Assert.False(IsDisposed(sessionV1));
            Assert.Equal(["v1"], ResidentVariants(factory));
        }
        finally
        {
            releaseLease2.Set();
        }
        await leaseTask2.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_NeverTouchesTheDefaultNamespace()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession detectorSession = factory.GetOrCreateSession(modelPath);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");

        int evicted = factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 0);

        Assert.Equal(2, evicted);
        Assert.True(IsDisposed(sessionV1));
        Assert.True(IsDisposed(sessionV2));
        Assert.False(
            IsDisposed(detectorSession),
            "the default namespace's session was evicted by the upscale eviction API"
        );
        Assert.Same(detectorSession, factory.GetOrCreateSession(modelPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvictIdleUpscaleSessions_WaitsOutAnotherThreadsScopeAndDisposesSynchronously()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");

        using var scopeEntered = new ManualResetEventSlim(false);
        using var releaseScope = new ManualResetEventSlim(false);
        Task scopeTask = Task.Factory.StartNew(
            () =>
            {
                using (factory.EnterInferenceScope())
                {
                    scopeEntered.Set();
                    releaseScope.Wait(TimeSpan.FromSeconds(15));
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        Assert.True(
            scopeEntered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );

        Task<int> evictTask = Task.Factory.StartNew(
            () => factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        Assert.True(
            SpinWait.SpinUntil(
                () => factory.GetResidentUpscaleSessionVariants().Count == 1,
                TimeSpan.FromSeconds(10)
            ),
            "eviction did not remove the idle entry before waiting for the scope"
        );
        Assert.False(evictTask.IsCompleted);
        Assert.False(
            IsDisposed(sessionV1),
            "the evicted session was disposed while another thread's scope was still held"
        );

        releaseScope.Set();
        Assert.Equal(
            1,
            await evictTask.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken
            )
        );
        await scopeTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // No polling or background drain: already disposed when the call returned.
        Assert.True(IsDisposed(sessionV1));
        Assert.False(IsDisposed(sessionV2));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_ThrowsWhenCallerHoldsScopeAndLeavesCacheIntact()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");

        using (factory.EnterInferenceScope())
        {
            Assert.Throws<InvalidOperationException>(() =>
                factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 0)
            );
            Assert.False(IsDisposed(sessionV1));
            Assert.False(IsDisposed(sessionV2));
            Assert.Equal(["v1", "v2"], ResidentVariants(factory));
        }

        // Without a scope the same call succeeds.
        Assert.Equal(2, factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 0));
        Assert.True(IsDisposed(sessionV1));
        Assert.True(IsDisposed(sessionV2));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void EvictIdleUpscaleSessions_EdgeCases_ReturnZeroWithoutCrashing()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);

        // No upscale entries at all (and non-positive limits).
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 0));
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: 0, keepAtLeast: 0));
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: -3, keepAtLeast: 0));

        InferenceSession detectorSession = factory.GetOrCreateSession(modelPath);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");

        // Zero/negative max never evicts.
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: 0, keepAtLeast: 0));
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: -1, keepAtLeast: 0));

        // keepAtLeast >= entries count never evicts.
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 2));
        Assert.Equal(0, factory.EvictIdleUpscaleSessions(maxToEvict: 5, keepAtLeast: 99));
        Assert.False(IsDisposed(sessionV1));
        Assert.False(IsDisposed(sessionV2));

        // Blank, null and invalid protect paths protect nothing and do not crash. The invalid path
        // contains a NUL; Path.GetFullPath rejects it.
        Assert.Equal(
            1,
            factory.EvictIdleUpscaleSessions(
                maxToEvict: 1,
                keepAtLeast: 0,
                protectModelPath: "",
                protectVariant: "v1"
            )
        );
        Assert.True(IsDisposed(sessionV1));
        Assert.Equal(
            1,
            factory.EvictIdleUpscaleSessions(
                maxToEvict: 1,
                keepAtLeast: 0,
                protectModelPath: "   ",
                protectVariant: "v2"
            )
        );
        Assert.True(IsDisposed(sessionV2));

        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");
        Assert.Equal(
            1,
            factory.EvictIdleUpscaleSessions(
                maxToEvict: 1,
                keepAtLeast: 0,
                protectModelPath: "bad\0path",
                protectVariant: "v3"
            )
        );
        Assert.True(IsDisposed(sessionV3));

        Assert.False(IsDisposed(detectorSession));
        Assert.Same(detectorSession, factory.GetOrCreateSession(modelPath));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PreservedBehavior_CapacityEvictionAndReleaseCachedSessionsStillWork()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession detectorSession = factory.GetOrCreateSession(modelPath);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
        InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");
        InferenceSession sessionV3 = AcquireIdle(factory, modelPath, "v3");

        // The 4th variant at capacity 3 evicts the least recently used idle entry (v1) through the
        // existing capacity path, which retires it for the background drain.
        using (SessionLease v4 = factory.AcquireSession(modelPath, "v4"))
        {
            Assert.True(v4.Created);
        }

        Assert.True(
            await WaitUntilDisposedAsync(sessionV1, TestContext.Current.CancellationToken),
            "capacity-based eviction no longer evicts the least recently used idle entry"
        );
        Assert.False(IsDisposed(sessionV2));
        Assert.False(IsDisposed(sessionV3));
        Assert.Equal(["v2", "v3", "v4"], ResidentVariants(factory));

        // ReleaseCachedSessions still flushes both namespaces synchronously.
        factory.ReleaseCachedSessions();

        Assert.True(
            IsDisposed(detectorSession),
            "the default namespace survived the synchronous flush"
        );
        Assert.True(IsDisposed(sessionV2), "an upscale session survived the synchronous flush");
        Assert.True(IsDisposed(sessionV3), "an upscale session survived the synchronous flush");
        Assert.Empty(ResidentVariants(factory));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EvictIdleUpscaleSessions_WhileAnotherEvictionHoldsGateForOwnScope_ThrowsInsteadOfBlocking()
    {
        string modelPath = ModelPath();
        OnnxSessionFactory factory = CreateFactory(capacity: 3);
        bool deadlocked = false;
        try
        {
            InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");
            InferenceSession sessionV2 = AcquireIdle(factory, modelPath, "v2");

            // A dedicated thread holds the read scope and then calls the synchronous eviction API
            // itself — a scope is thread-affine, so the call must run on the scope-holding thread.
            using var scopeHeld = new ManualResetEventSlim(false);
            using var callEvict = new ManualResetEventSlim(false);
            using var scopedCallDone = new ManualResetEventSlim(false);
            Exception? scopedException = null;
            int scopedResult = -1;

            Thread scopeThread = new(() =>
            {
                try
                {
                    using (factory.EnterInferenceScope())
                    {
                        scopeHeld.Set();
                        callEvict.Wait(TimeSpan.FromSeconds(15));
                        try
                        {
                            scopedResult = factory.EvictIdleUpscaleSessions(
                                maxToEvict: 1,
                                keepAtLeast: 0
                            );
                        }
                        catch (Exception ex)
                        {
                            scopedException = ex;
                        }
                    }
                }
                finally
                {
                    scopedCallDone.Set();
                }
            })
            {
                IsBackground = true,
            };
            scopeThread.Start();
            Assert.True(
                scopeHeld.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );

            // The background eviction takes the disposal gate, removes its candidate under _lock,
            // then blocks in EnterWriteLock waiting for the scope-holding thread.
            Task<int> backgroundEvict = Task.Factory.StartNew(
                () => factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
            try
            {
                Assert.True(
                    SpinWait.SpinUntil(
                        () => factory.GetResidentUpscaleSessionVariants().Count == 1,
                        TimeSpan.FromSeconds(10)
                    ),
                    "background eviction did not remove its candidate before waiting for the scope"
                );
                Assert.False(
                    backgroundEvict.IsCompleted,
                    "background eviction should be waiting for the scope"
                );

                callEvict.Set();
                if (
                    !scopedCallDone.Wait(
                        TimeSpan.FromSeconds(5),
                        TestContext.Current.CancellationToken
                    )
                )
                {
                    deadlocked = true;
                    throw new InvalidOperationException(
                        "EvictIdleUpscaleSessions blocked on the disposal gate while the calling thread held an inference scope; expected a prompt InvalidOperationException."
                    );
                }

                Assert.IsType<InvalidOperationException>(scopedException);
                Assert.Contains("holding an inference scope", scopedException!.Message);
                Assert.Equal(-1, scopedResult);

                Assert.Equal(
                    1,
                    await backgroundEvict.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    )
                );
            }
            finally
            {
                callEvict.Set();
                try
                {
                    await backgroundEvict.WaitAsync(
                        TimeSpan.FromSeconds(10),
                        TestContext.Current.CancellationToken
                    );
                }
                catch { }
                scopeThread.Join(TimeSpan.FromSeconds(5));
            }

            Assert.True(IsDisposed(sessionV1));
            Assert.False(IsDisposed(sessionV2));
            Assert.Equal(["v2"], ResidentVariants(factory));
        }
        finally
        {
            // If the ordering regressed, the two background threads are deadlocked on each other's
            // lock; disposing the factory would wait on them too, so leave it to process teardown
            // rather than hanging the suite after the test has already failed.
            if (!deadlocked)
            {
                factory.Dispose();
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void ReleaseCachedSessions_UnderScope_ThrowsLockRecursionExceptionWithoutTouchingCache()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 3);
        InferenceSession sessionV1 = AcquireIdle(factory, modelPath, "v1");

        using (factory.EnterInferenceScope())
        {
            Assert.Throws<LockRecursionException>(() => factory.ReleaseCachedSessions());
            Assert.False(IsDisposed(sessionV1));
            Assert.Equal(["v1"], ResidentVariants(factory));
        }

        factory.ReleaseCachedSessions();
        Assert.True(IsDisposed(sessionV1));
        Assert.Empty(ResidentVariants(factory));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReleaseCachedSessionsAndEvictIdleUpscaleSessions_ConcurrentOperationsCompleteWithoutErrors()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(capacity: 4);
        string[] variants = ["v0", "v1", "v2", "v3"];
        foreach (string variant in variants)
        {
            AcquireIdle(factory, modelPath, variant);
        }

        var observed = new ConcurrentDictionary<InferenceSession, byte>();
        Task releaseTask = Task.Run(
            () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    factory.ReleaseCachedSessions();
                    Thread.Yield();
                }
            },
            TestContext.Current.CancellationToken
        );
        Task evictTask = Task.Run(
            () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    _ = factory.EvictIdleUpscaleSessions(maxToEvict: 1, keepAtLeast: 0);
                    Thread.Yield();
                }
            },
            TestContext.Current.CancellationToken
        );
        Task acquireTask = Task.Run(
            () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    using SessionLease lease = factory.AcquireSession(
                        modelPath,
                        variants[i % variants.Length]
                    );
                    observed[lease.Session] = 0;
                    Thread.Yield();
                }
            },
            TestContext.Current.CancellationToken
        );

        await Task.WhenAll(releaseTask, evictTask, acquireTask)
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        factory.ReleaseCachedSessions();
        Assert.Empty(ResidentVariants(factory));
        Assert.All(observed.Keys, session =>
            Assert.True(
                IsDisposed(session),
                "a session observed during the concurrent operations remained undisposed after the final flush"
            )
        );
    }
}
