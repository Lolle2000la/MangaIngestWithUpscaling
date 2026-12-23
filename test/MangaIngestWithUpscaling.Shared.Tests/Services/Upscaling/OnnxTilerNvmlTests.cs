using MangaIngestWithUpscaling.Shared.Services.GPU;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
/// The NVIDIA probe ordering inside <see cref="OnnxTiler" />: NVML answers first when the driver
/// is loaded, and <c>nvidia-smi</c> is spawned only when NVML could not be asked. The nvidia-smi
/// seam records every subprocess call, so "no subprocess when NVML works" is asserted, not assumed.
/// <para>
/// These tests exercise the NVIDIA branch directly (<c>TryGetNvidiaGpuMemory</c> /
/// <c>TryGetNvidiaProcessMemoryBytes</c>) rather than the public wrappers, because the wrappers
/// answer from Vulkan or DRM on hosts that have either — the ordering under test is the one that
/// runs when neither does.
/// </para>
/// </summary>
public class OnnxTilerNvmlTests : IDisposable
{
    private readonly List<string> _smiCalls = [];

    public void Dispose()
    {
        OnnxTiler.NvidiaSmiImplOverride.Value = null;
        NvmlMemoryProvider.BackendOverride.Value = null;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetNvidiaGpuMemory_PrefersNvmlAndNeverSpawnsNvidiaSmi()
    {
        // The nvidia-smi figure deliberately differs from the NVML one, so a fallback would be
        // visible in the result — and the recorder proves the subprocess never ran.
        RecordNvidiaSmi(_ => "16384, 2560");
        UseBackend(
            new FakeNvmlBackend(
                available: true,
                memory: new NvmlDeviceMemory(16L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024, 0)
            )
        );

        (long Total, long Used)? result = OnnxTiler.TryGetNvidiaGpuMemory(0);

        Assert.Equal((16L * 1024 * 1024 * 1024, 20L * 1024 * 1024 * 1024), result);
        Assert.Empty(_smiCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetNvidiaGpuMemory_FallsBackToNvidiaSmiWhenNvmlIsUnavailable()
    {
        // No NVML at all (the CI / non-NVIDIA shape): the old subprocess path must still answer,
        // in MiB, exactly as it did before NVML existed.
        RecordNvidiaSmi(_ => "16384, 2560");
        UseBackend(new FakeNvmlBackend(available: false));

        (long Total, long Used)? result = OnnxTiler.TryGetNvidiaGpuMemory(0);

        Assert.Equal((16384L * 1024 * 1024, 2560L * 1024 * 1024), result);
        Assert.Single(_smiCalls);
        Assert.Contains("--id=0", _smiCalls[0], StringComparison.Ordinal);
        Assert.Contains("memory.total,memory.used", _smiCalls[0], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetNvidiaGpuMemory_FallsBackToNvidiaSmiWhenNvmlQueryFails()
    {
        // NVML is there but refuses the query: the fallback must still run, because a false from
        // NVML means "no figure", not "zero".
        RecordNvidiaSmi(_ => "100, 20");
        UseBackend(new FakeNvmlBackend(available: true, deviceMemorySucceeds: false));

        (long Total, long Used)? result = OnnxTiler.TryGetNvidiaGpuMemory(0);

        Assert.Equal((100L * 1024 * 1024, 20L * 1024 * 1024), result);
        Assert.Single(_smiCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetNvidiaProcessMemoryBytes_AttributesThisProcessOnlyAndSkipsTheSubprocess()
    {
        // The measured table shape: this process holds two contexts (summed), another process holds
        // its own — not ours to count. NVML answers without spawning anything.
        int ourPid = Environment.ProcessId;
        RecordNvidiaSmi(_ => "2245, 259");
        UseBackend(
            new FakeNvmlBackend(
                available: true,
                processes:
                [
                    (2245, 259L * 1024 * 1024),
                    (ourPid, 1908L * 1024 * 1024),
                    (ourPid + 1, 128L * 1024 * 1024),
                    (ourPid, 6006L * 1024 * 1024),
                ]
            )
        );

        long? result = OnnxTiler.TryGetNvidiaProcessMemoryBytes(0);

        Assert.Equal(7914L * 1024 * 1024, result);
        Assert.Empty(_smiCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetNvidiaProcessMemoryBytes_AbsentProcessIsZeroNotUnknown()
    {
        // The baseline-zero rule the recording depends on, through NVML as well: a process with no
        // allocation is absent from the table, and the caller needs that 0 — reading it as unknown
        // would send the measurement back to the device-wide source.
        UseBackend(new FakeNvmlBackend(available: true, processes: [(2245, 259L * 1024 * 1024)]));

        Assert.Equal(0L, OnnxTiler.TryGetNvidiaProcessMemoryBytes(0));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetNvidiaProcessMemoryBytes_FallsBackToNvidiaSmiWhenNvmlIsUnavailable()
    {
        RecordNvidiaSmi(args =>
            args.Contains("query-compute-apps", StringComparison.Ordinal)
                ? $"2245, 259\n{Environment.ProcessId}, 1908\n"
                : null
        );
        UseBackend(new FakeNvmlBackend(available: false));

        long? result = OnnxTiler.TryGetNvidiaProcessMemoryBytes(0);

        Assert.Equal(1908L * 1024 * 1024, result);
        Assert.Single(_smiCalls);
        Assert.Contains(
            "--query-compute-apps=pid,used_memory",
            _smiCalls[0],
            StringComparison.Ordinal
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DeviceUsedMinusProcessBytes_IsTheExternalTenantsShare()
    {
        // The engine's external-tenant arithmetic, at the level the probes feed it: the device
        // figure carries every tenant, the per-process figure carries only ours, and their
        // difference is exactly what the budget is allowed to ignore.
        long ours = 6006L * 1024 * 1024;
        long external = 2440L * 1024 * 1024;
        UseBackend(
            new FakeNvmlBackend(
                available: true,
                memory: new NvmlDeviceMemory(
                    16L * 1024 * 1024 * 1024,
                    ours + external,
                    16L * 1024 * 1024 * 1024 - ours - external
                ),
                processes: [(Environment.ProcessId, ours), (2245, external)]
            )
        );

        (long Total, long Used)? device = OnnxTiler.TryGetNvidiaGpuMemory(0);
        long? own = OnnxTiler.TryGetNvidiaProcessMemoryBytes(0);

        Assert.Equal(ours + external, device?.Used);
        Assert.Equal(ours, own);
        Assert.Equal(external, device?.Used - own);
        Assert.Empty(_smiCalls);
    }

    private void RecordNvidiaSmi(Func<string, string?> result) =>
        OnnxTiler.NvidiaSmiImplOverride.Value = arguments =>
        {
            _smiCalls.Add(arguments);
            return result(arguments);
        };

    private void UseBackend(INvmlBackend backend) =>
        NvmlMemoryProvider.BackendOverride.Value = backend;

    private sealed class FakeNvmlBackend(
        bool available,
        NvmlDeviceMemory? memory = null,
        (int Pid, long UsedBytes)[]? processes = null,
        bool deviceMemorySucceeds = true,
        bool processMemorySucceeds = true
    ) : INvmlBackend
    {
        public bool IsAvailable => available;

        public bool TryGetDeviceMemory(int deviceId, out NvmlDeviceMemory mem)
        {
            mem = memory ?? default;
            return deviceMemorySucceeds;
        }

        public bool TryGetProcessMemory(int deviceId, out (int Pid, long UsedBytes)[] procs)
        {
            procs = processes ?? [];
            return processMemorySucceeds;
        }
    }
}
