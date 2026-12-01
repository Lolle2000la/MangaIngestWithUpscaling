using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using Microsoft.ML.OnnxRuntime;

namespace MangaIngestWithUpscaling.Shared.Tests.Infrastructure;

/// <summary>
/// A CPU-reporting <see cref="IOnnxSessionFactory"/> for tests that call the tiler directly with a
/// session they built themselves. The tiler's Run path now requires a factory so it can take the
/// WebGPU execution gate; this one never attaches WebGPU, so the gate is a no-op and the test runs on
/// exactly the code path it did before.
/// <para>
/// It deliberately throws from the session-creation members: a test that started asking it for a
/// session would be misusing it, and a silently returned session would hide that.
/// </para>
/// </summary>
internal sealed class CpuSessionFactory : IOnnxSessionFactory
{
    public static readonly CpuSessionFactory Instance = new();

    public GpuBackend GetEffectiveBackend() => GpuBackend.CPU;

    public InferenceSession GetOrCreateSession(string modelPath) =>
        throw new InvalidOperationException(
            "The caller supplied its own session; CpuSessionFactory must not create one."
        );

    public InferenceSession CreateSession(string modelPath) =>
        throw new InvalidOperationException(
            "The caller supplied its own session; CpuSessionFactory must not create one."
        );

    public void InvalidateSession(string modelPath) { }

    public void InvalidateAllSessions() { }

    public void Dispose() { }
}
