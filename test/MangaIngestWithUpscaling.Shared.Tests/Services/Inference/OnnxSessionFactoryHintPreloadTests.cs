using System.Reflection;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Inference;

public class OnnxSessionFactoryHintPreloadTests : IDisposable
{
    private readonly string _dir;

    public OnnxSessionFactoryHintPreloadTests() =>
        _dir = Path.Combine(Path.GetTempPath(), $"session_hints_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string ModelPath() => TinyOnnxModel.WriteIdentity(_dir);

    private static OnnxSessionFactory CreateFactory(bool preloadSessions = true, int capacity = 3)
    {
        var config = Options.Create(
            new UpscalerConfig
            {
                UseCPU = true,
                PreloadSessions = preloadSessions,
                MaxCachedSessions = capacity,
            }
        );
        var factory = new OnnxSessionFactory(config, NullLogger<OnnxSessionFactory>.Instance);
        factory.CapacityResolverOverride = _ => capacity;
        factory.PreloadBackendOverride = () => GpuBackend.CUDA;
        return factory;
    }

    private static void SetPrivateField<T>(OnnxSessionFactory factory, string name, T value) =>
        (
            typeof(OnnxSessionFactory).GetField(
                name,
                BindingFlags.Instance | BindingFlags.NonPublic
            )
            ?? throw new InvalidOperationException(
                $"OnnxSessionFactory.{name} was not found; the test probe needs updating."
            )
        ).SetValue(factory, value);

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
    [Trait("Category", "Unit")]
    public void SetUpscaleSessionHints_NormalizesCollapsesAndOrdersHints()
    {
        using var factory = CreateFactory(capacity: 3);
        string fullPath = Path.Combine(_dir, "model.onnx");
        string dottedPath = Path.Combine(_dir, "nested", "..", "model.onnx");

        factory.SetUpscaleSessionHints([
            new SessionUseHint("", "v-ignored", 0),
            new SessionUseHint("   ", "v-ignored", 1),
            new SessionUseHint(dottedPath, "v2", 4),
            new SessionUseHint(fullPath, "v1", 2),
            new SessionUseHint(fullPath, "v2", 1),
        ]);

        Assert.Equal<SessionUseHint>(
            new[] { new SessionUseHint(fullPath, "v2", 1), new SessionUseHint(fullPath, "v1", 2) },
            factory.GetUpscaleSessionHints()
        );
        Assert.Equal(0L, factory.UpscaleSessionHintEpoch);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AcquireSession_EvictsUnhintedIdleBeforeOlderHintedIdle()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: false, capacity: 2);

        InferenceSession sessionV1;
        InferenceSession sessionV2;
        using (SessionLease lease = factory.AcquireSession(modelPath, "v1"))
        {
            sessionV1 = lease.Session;
        }
        using (SessionLease lease = factory.AcquireSession(modelPath, "v2"))
        {
            sessionV2 = lease.Session;
        }

        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        using (SessionLease lease = factory.AcquireSession(modelPath, "v3")) { }

        Assert.True(
            await WaitUntilDisposedAsync(sessionV2, TestContext.Current.CancellationToken),
            "the unhinted idle session was not evicted before the older hinted one"
        );
        Assert.False(IsDisposed(sessionV1));

        using SessionLease v1Again = factory.AcquireSession(modelPath, "v1");
        Assert.Same(sessionV1, v1Again.Session);
        Assert.False(v1Again.Created);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AcquireSession_EvictsFarthestNextUseHintedIdleFirst()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: false, capacity: 2);

        InferenceSession sessionV1;
        InferenceSession sessionV2;
        using (SessionLease lease = factory.AcquireSession(modelPath, "v1"))
        {
            sessionV1 = lease.Session;
        }
        using (SessionLease lease = factory.AcquireSession(modelPath, "v2"))
        {
            sessionV2 = lease.Session;
        }

        factory.SetUpscaleSessionHints([
            new SessionUseHint(modelPath, "v1", 1),
            new SessionUseHint(modelPath, "v2", 5),
        ]);

        using (SessionLease lease = factory.AcquireSession(modelPath, "v3")) { }

        Assert.True(
            await WaitUntilDisposedAsync(sessionV2, TestContext.Current.CancellationToken),
            "the idle session with the farthest next use was not evicted first"
        );
        Assert.False(IsDisposed(sessionV1));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AcquireSession_EvictsLeastRecentlyUsedOnHintedDistanceTie()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: false, capacity: 2);

        InferenceSession sessionV1;
        InferenceSession sessionV2;
        using (SessionLease lease = factory.AcquireSession(modelPath, "v1"))
        {
            sessionV1 = lease.Session;
        }
        using (SessionLease lease = factory.AcquireSession(modelPath, "v2"))
        {
            sessionV2 = lease.Session;
        }

        factory.SetUpscaleSessionHints([
            new SessionUseHint(modelPath, "v1", 2),
            new SessionUseHint(modelPath, "v2", 2),
        ]);

        using (SessionLease lease = factory.AcquireSession(modelPath, "v3")) { }

        Assert.True(
            await WaitUntilDisposedAsync(sessionV1, TestContext.Current.CancellationToken),
            "the LRU tie-break did not evict the older hinted session"
        );
        Assert.False(IsDisposed(sessionV2));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ClearUpscaleSessionHints_ResumesPureLruEvictionAndBumpsEpoch()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: false, capacity: 2);

        InferenceSession sessionV1;
        InferenceSession sessionV2;
        using (SessionLease lease = factory.AcquireSession(modelPath, "v1"))
        {
            sessionV1 = lease.Session;
        }
        using (SessionLease lease = factory.AcquireSession(modelPath, "v2"))
        {
            sessionV2 = lease.Session;
        }

        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
        Assert.Equal(0L, factory.UpscaleSessionHintEpoch);

        factory.ClearUpscaleSessionHints();

        Assert.Equal(1L, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());

        using (SessionLease lease = factory.AcquireSession(modelPath, "v3")) { }

        Assert.True(
            await WaitUntilDisposedAsync(sessionV1, TestContext.Current.CancellationToken),
            "pure LRU did not resume after the hints were cleared"
        );
        Assert.False(IsDisposed(sessionV2));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Invalidations_ClearHintsAndBumpEpoch()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: false, capacity: 3);
        long epoch = factory.UpscaleSessionHintEpoch;

        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 1)]);
        Assert.Equal(epoch, factory.UpscaleSessionHintEpoch);

        factory.InvalidateSession(modelPath);
        Assert.Equal(++epoch, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());

        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 1)]);
        factory.InvalidateAllSessions();
        Assert.Equal(++epoch, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());

        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 1)]);
        factory.ReleaseCachedSessions();
        Assert.Equal(++epoch, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DemoteBackend_ClearsHintsAndBumpsEpoch()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: false, capacity: 3);
        SetPrivateField(factory, "_resolvedBackend", GpuBackend.CUDA);
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 1)]);
        long epoch = factory.UpscaleSessionHintEpoch;

        GpuBackend next = factory.DemoteBackend(GpuBackend.CUDA);

        Assert.Equal(GpuBackend.CPU, next);
        Assert.Equal(epoch + 1, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Dispose_ClearsHintsBumpsEpochAndRejectsPreload()
    {
        string modelPath = ModelPath();
        var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
        long epoch = factory.UpscaleSessionHintEpoch;
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            return factory.CreateSession(path);
        };

        factory.Dispose();

        Assert.Equal(epoch + 1, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());
        Assert.False(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );
        Assert.Equal(0, creations);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void AcquireSession_CapacityChange_ClearsHintsAndBumpsEpoch()
    {
        string modelPath = ModelPath();
        var config = Options.Create(new UpscalerConfig { UseCPU = true, MaxCachedSessions = 3 });
        using var factory = new OnnxSessionFactory(config, NullLogger<OnnxSessionFactory>.Instance);
        int capacity = 2;
        factory.CapacityResolverOverride = _ => capacity;

        // The first observation records the capacity without treating it as a change.
        using (SessionLease lease = factory.AcquireSession(modelPath, "v1")) { }
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v2", 0)]);
        long epoch = factory.UpscaleSessionHintEpoch;

        capacity = 3;
        using (SessionLease lease = factory.AcquireSession(modelPath, "v2")) { }

        Assert.Equal(epoch + 1, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());
        Assert.Contains(
            (Path.GetFullPath(modelPath), "v1"),
            factory.GetResidentUpscaleSessionVariants()
        );
        Assert.Contains(
            (Path.GetFullPath(modelPath), "v2"),
            factory.GetResidentUpscaleSessionVariants()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryPreloadUpscaleSession_WhenDisabledByDefault_ReturnsFalse()
    {
        string modelPath = ModelPath();
        var config = Options.Create(new UpscalerConfig { UseCPU = true, MaxCachedSessions = 3 });
        using var factory = new OnnxSessionFactory(config, NullLogger<OnnxSessionFactory>.Instance);
        factory.CapacityResolverOverride = _ => 3;
        factory.PreloadBackendOverride = () => GpuBackend.CUDA;
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            return factory.CreateSession(path);
        };
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        bool preloaded = factory.TryPreloadUpscaleSession(
            modelPath,
            "v1",
            TestContext.Current.CancellationToken
        );

        Assert.False(preloaded);
        Assert.Equal(0, creations);
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Theory]
    [InlineData(GpuBackend.CPU)]
    [InlineData(GpuBackend.WebGPU)]
    [InlineData(GpuBackend.DirectML)]
    [Trait("Category", "Unit")]
    public void TryPreloadUpscaleSession_WhenBackendIsNotCuda_ReturnsFalse(GpuBackend backend)
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.PreloadBackendOverride = () => backend;
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            return factory.CreateSession(path);
        };
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        Assert.False(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );
        Assert.Equal(0, creations);
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryPreloadUpscaleSession_OnCpuHostWithoutSeam_ReturnsFalse()
    {
        string modelPath = ModelPath();
        var config = Options.Create(
            new UpscalerConfig
            {
                UseCPU = true,
                PreloadSessions = true,
                MaxCachedSessions = 3,
            }
        );
        using var factory = new OnnxSessionFactory(config, NullLogger<OnnxSessionFactory>.Instance);
        factory.CapacityResolverOverride = _ => 3;
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            return factory.CreateSession(path);
        };
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        Assert.False(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );
        Assert.Equal(0, creations);
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryPreloadUpscaleSession_WhenCapacityIsOne_ReturnsFalse()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 1);
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            return factory.CreateSession(path);
        };
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        Assert.False(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );
        Assert.Equal(0, creations);
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TryPreloadUpscaleSession_WhenEnabled_CreatesAndInsertsIdleSession()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        Assert.True(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );

        string fullPath = Path.GetFullPath(modelPath);
        Assert.Equivalent(new[] { (fullPath, "v1") }, factory.GetResidentUpscaleSessionVariants());

        // Already resident: a second preload reports "nothing built" rather than duplicating.
        Assert.False(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );
        Assert.Single(factory.GetResidentUpscaleSessionVariants());

        // The idle entry is the same session a foreground acquisition receives without building.
        using SessionLease lease = factory.AcquireSession(modelPath, "v1");
        Assert.False(lease.Created);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TryPreloadUpscaleSession_WithoutHints_BuildsExplicitKey()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);

        Assert.True(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );
        Assert.Equivalent(
            new[] { (Path.GetFullPath(modelPath), "v1") },
            factory.GetResidentUpscaleSessionVariants()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryPreloadUpscaleSession_CancelledBeforeCreate_ReturnsFalseWithoutBuilding()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            return factory.CreateSession(path);
        };
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.False(factory.TryPreloadUpscaleSession(modelPath, "v1", cts.Token));
        Assert.Equal(0, creations);
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryPreloadUpscaleSession_WhenCreationThrows_ReturnsFalseWithoutThrowing()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.PreloadSessionCreatorOverride = _ => throw new InvalidOperationException("boom");
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);

        Assert.False(
            factory.TryPreloadUpscaleSession(modelPath, "v1", TestContext.Current.CancellationToken)
        );
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TryPreloadUpscaleSession_WhenCacheFullOfHintedIdleSessions_SkipsWithoutEvicting()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 2);

        InferenceSession sessionV1;
        InferenceSession sessionV2;
        using (SessionLease lease = factory.AcquireSession(modelPath, "v1"))
        {
            sessionV1 = lease.Session;
        }
        using (SessionLease lease = factory.AcquireSession(modelPath, "v2"))
        {
            sessionV2 = lease.Session;
        }

        factory.SetUpscaleSessionHints([
            new SessionUseHint(modelPath, "v1", 0),
            new SessionUseHint(modelPath, "v2", 1),
            new SessionUseHint(modelPath, "v3", 2),
        ]);
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            return factory.CreateSession(path);
        };

        Assert.False(
            factory.TryPreloadUpscaleSession(modelPath, "v3", TestContext.Current.CancellationToken)
        );
        Assert.Equal(0, creations);
        Assert.False(IsDisposed(sessionV1));
        Assert.False(IsDisposed(sessionV2));
        Assert.Equivalent(
            new[] { (Path.GetFullPath(modelPath), "v1"), (Path.GetFullPath(modelPath), "v2") },
            factory.GetResidentUpscaleSessionVariants()
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryPreloadUpscaleSession_FullCache_EvictsOnlyUnhintedIdleAndNeverLeased()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 2);

        SessionLease leased = factory.AcquireSession(modelPath, "v1");
        SessionLease idleLease = factory.AcquireSession(modelPath, "v2");
        InferenceSession sessionV1 = leased.Session;
        InferenceSession sessionV2 = idleLease.Session;
        idleLease.Dispose();
        try
        {
            factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v3", 0)]);

            Assert.True(
                factory.TryPreloadUpscaleSession(
                    modelPath,
                    "v3",
                    TestContext.Current.CancellationToken
                )
            );

            Assert.False(IsDisposed(sessionV1));
            Assert.Contains(
                (Path.GetFullPath(modelPath), "v3"),
                factory.GetResidentUpscaleSessionVariants()
            );
            Assert.DoesNotContain(
                (Path.GetFullPath(modelPath), "v2"),
                factory.GetResidentUpscaleSessionVariants()
            );
        }
        finally
        {
            leased.Dispose();
        }

        Assert.True(
            await WaitUntilDisposedAsync(sessionV2, TestContext.Current.CancellationToken),
            "the unhinted idle entry was not evicted to make room for the preload"
        );
        Assert.False(IsDisposed(sessionV1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryPreloadUpscaleSession_WhenHintRemovedBySetDuringCreate_DiscardsBuiltSession()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
        long epoch = factory.UpscaleSessionHintEpoch;

        (bool result, InferenceSession created) = await RunPreloadBlockedDuringCreateAsync(
            factory,
            modelPath,
            () => factory.SetUpscaleSessionHints(Array.Empty<SessionUseHint>())
        );

        Assert.False(result);
        Assert.True(IsDisposed(created), "the no-longer-hinted preload session was not disposed");
        Assert.Equal(epoch, factory.UpscaleSessionHintEpoch);
        Assert.Empty(factory.GetUpscaleSessionHints());
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryPreloadUpscaleSession_WhenHintsRefreshedKeepingKey_StillInserts()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
        long epoch = factory.UpscaleSessionHintEpoch;

        (bool result, InferenceSession created) = await RunPreloadBlockedDuringCreateAsync(
            factory,
            modelPath,
            () => factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 5)])
        );

        Assert.True(result);
        Assert.False(IsDisposed(created));
        Assert.Equal(epoch, factory.UpscaleSessionHintEpoch);
        Assert.Equal<SessionUseHint>(
            new[] { new SessionUseHint(Path.GetFullPath(modelPath), "v1", 5) },
            factory.GetUpscaleSessionHints()
        );

        using SessionLease lease = factory.AcquireSession(modelPath, "v1");
        Assert.Same(created, lease.Session);
        Assert.False(lease.Created);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryPreloadUpscaleSession_WhenInvalidatedDuringCreate_DiscardsAndDisposesBuiltSession()
    {
        string modelPath = ModelPath();
        List<(string Name, Action<OnnxSessionFactory> Invalidate)> invalidations =
        [
            ("ClearUpscaleSessionHints", factory => factory.ClearUpscaleSessionHints()),
            ("InvalidateSession", factory => factory.InvalidateSession(modelPath)),
            ("InvalidateAllSessions", factory => factory.InvalidateAllSessions()),
            ("ReleaseCachedSessions", factory => factory.ReleaseCachedSessions()),
        ];

        foreach ((string name, Action<OnnxSessionFactory> invalidate) in invalidations)
        {
            using var factory = CreateFactory(preloadSessions: true, capacity: 3);
            factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
            long epoch = factory.UpscaleSessionHintEpoch;

            (bool result, InferenceSession created) = await RunPreloadBlockedDuringCreateAsync(
                factory,
                modelPath,
                () => invalidate(factory)
            );

            Assert.False(result, $"{name} did not discard the in-flight preload");
            Assert.True(
                IsDisposed(created),
                $"{name} did not dispose the discarded preload session"
            );
            Assert.Equal(epoch + 1, factory.UpscaleSessionHintEpoch);
            Assert.Empty(factory.GetResidentUpscaleSessionVariants());
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryPreloadUpscaleSession_CancelledDuringCreate_DiscardsAndDisposesBuiltSession()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        InferenceSession? created = null;
        factory.PreloadSessionCreatorOverride = path =>
        {
            InferenceSession session = factory.CreateSession(path);
            created = session;
            entered.Set();
            release.Wait(TestContext.Current.CancellationToken);
            return session;
        };

        Task<bool> preload = Task.Run(
            () => factory.TryPreloadUpscaleSession(modelPath, "v1", cts.Token),
            TestContext.Current.CancellationToken
        );
        try
        {
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
            cts.Cancel();
        }
        finally
        {
            release.Set();
        }

        bool result = await preload.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );

        Assert.False(result);
        InferenceSession built = created
            ?? throw new InvalidOperationException("the preload creator did not produce a session");
        Assert.True(IsDisposed(built), "the cancelled preload session was not disposed");
        Assert.Empty(factory.GetResidentUpscaleSessionVariants());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryPreloadUpscaleSession_WhileAnotherIsInProgress_ReturnsFalse()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.SetUpscaleSessionHints([
            new SessionUseHint(modelPath, "v1", 0),
            new SessionUseHint(modelPath, "v2", 1),
        ]);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        int creations = 0;
        factory.PreloadSessionCreatorOverride = path =>
        {
            creations++;
            entered.Set();
            release.Wait(TestContext.Current.CancellationToken);
            return factory.CreateSession(path);
        };

        Task<bool> first = Task.Run(
            () =>
                factory.TryPreloadUpscaleSession(
                    modelPath,
                    "v1",
                    TestContext.Current.CancellationToken
                ),
            TestContext.Current.CancellationToken
        );
        try
        {
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );

            Assert.False(
                factory.TryPreloadUpscaleSession(
                    modelPath,
                    "v2",
                    TestContext.Current.CancellationToken
                ),
                "a second concurrent preload should be rejected while one is in progress"
            );
            Assert.Equal(1, creations);
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, creations);
        Assert.Contains(
            (Path.GetFullPath(modelPath), "v1"),
            factory.GetResidentUpscaleSessionVariants()
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TryPreloadUpscaleSession_DuringForegroundAcquire_DoesNotBlockAndKeepsOneEntry()
    {
        string modelPath = ModelPath();
        using var factory = CreateFactory(preloadSessions: true, capacity: 3);
        factory.SetUpscaleSessionHints([new SessionUseHint(modelPath, "v1", 0)]);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var acquiredGate = new ManualResetEventSlim(false);
        using var releaseAcquired = new ManualResetEventSlim(false);
        InferenceSession? preloadBuilt = null;
        factory.PreloadSessionCreatorOverride = path =>
        {
            InferenceSession session = factory.CreateSession(path);
            preloadBuilt = session;
            entered.Set();
            release.Wait(TestContext.Current.CancellationToken);
            return session;
        };

        Task<bool> preload = Task.Run(
            () =>
                factory.TryPreloadUpscaleSession(
                    modelPath,
                    "v1",
                    TestContext.Current.CancellationToken
                ),
            TestContext.Current.CancellationToken
        );

        // SessionLease's inference scope is thread-affine (ReaderWriterLockSlim), so acquiring
        // and disposing the lease must happen on the same thread. Start the foreground acquire only
        // after the preload is blocked inside its creator: if the foreground won scheduling it would
        // build and cache the key first, the preload would correctly see the key resident and return
        // false without entering the override, and `entered` would never be set.
        InferenceSession? acquiredSession = null;
        bool acquiredCreated = false;
        Task? foreground = null;
        try
        {
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );

            foreground = Task.Run(
                () =>
                {
                    using SessionLease lease = factory.AcquireSession(modelPath, "v1");
                    acquiredSession = lease.Session;
                    acquiredCreated = lease.Created;
                    acquiredGate.Set();
                    releaseAcquired.Wait(TestContext.Current.CancellationToken);
                },
                TestContext.Current.CancellationToken
            );

            // The foreground acquire must finish while the preload is still blocked in its
            // build: if preload held the cache lock across CreateSession, this would time out.
            Assert.True(
                acquiredGate.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
            );
            Assert.True(acquiredCreated);

            release.Set();
            bool preloaded = await preload.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken
            );
            Assert.False(
                preloaded,
                "the preload inserted although a foreground acquire already cached the key"
            );
            InferenceSession built = preloadBuilt
                ?? throw new InvalidOperationException(
                    "the preload creator did not produce a session"
                );
            Assert.True(IsDisposed(built), "the duplicate preloaded session was not disposed");
            Assert.Single(factory.GetResidentUpscaleSessionVariants());
            Assert.Equal(
                (Path.GetFullPath(modelPath), "v1"),
                factory.GetResidentUpscaleSessionVariants()[0]
            );
            Assert.False(
                IsDisposed(
                    acquiredSession
                        ?? throw new InvalidOperationException(
                            "the foreground acquire did not return a session"
                        )
                )
            );
        }
        finally
        {
            release.Set();
            releaseAcquired.Set();
            if (foreground is not null)
            {
                await foreground.WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TestContext.Current.CancellationToken
                );
            }

            await preload.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken
            );
        }
    }

    private static async Task<(
        bool Result,
        InferenceSession Created
    )> RunPreloadBlockedDuringCreateAsync(
        OnnxSessionFactory factory,
        string modelPath,
        Action duringCreate
    )
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        InferenceSession? created = null;
        factory.PreloadSessionCreatorOverride = path =>
        {
            InferenceSession session = factory.CreateSession(path);
            created = session;
            entered.Set();
            release.Wait(TestContext.Current.CancellationToken);
            return session;
        };

        Task<bool> preload = Task.Run(
            () =>
                factory.TryPreloadUpscaleSession(
                    modelPath,
                    "v1",
                    TestContext.Current.CancellationToken
                ),
            TestContext.Current.CancellationToken
        );
        try
        {
            Assert.True(
                entered.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken),
                "the preload did not reach CreateSession"
            );
            duringCreate();
        }
        finally
        {
            release.Set();
        }

        bool result = await preload.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
        InferenceSession built = created
            ?? throw new InvalidOperationException("the preload creator did not produce a session");
        return (result, built);
    }
}
