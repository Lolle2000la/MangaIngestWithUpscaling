using System.Buffers.Binary;
using System.Runtime.InteropServices;
using MangaIngestWithUpscaling.Shared.Services.GPU;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.GPU;

/// <summary>
/// The NVML struct layouts and decode rules the provider is built on. Every assertion here is
/// pure — no <c>libnvidia-ml</c> needed — because a wrong offset or a mis-read sentinel is the
/// defect class these layouts exist to prevent, and it must be catchable on any host.
/// </summary>
public class NvmlMemoryProviderTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void NvmlMemoryV2_MatchesTheCLayout()
    {
        // nvmlMemory_v2_t on the 64-bit ABI: a u32 version padded to eight, then total, reserved,
        // free and used as unsigned long longs — 40 bytes.
        Assert.Equal(40, Marshal.SizeOf<NvmlMemoryV2>());
        Assert.Equal(0, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Version)).ToInt64());
        Assert.Equal(8, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Total)).ToInt64());
        Assert.Equal(16, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Reserved)).ToInt64());
        Assert.Equal(24, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Free)).ToInt64());
        Assert.Equal(32, Marshal.OffsetOf<NvmlMemoryV2>(nameof(NvmlMemoryV2.Used)).ToInt64());

        // The driver checks the version field against NVML_STRUCT_VERSION(Memory, 2) — the struct
        // size OR'd with (2 << 24) — and answers NVML_ERROR_FUNCTION_NOT_FOUND for anything else,
        // so a plain 2 is not enough.
        Assert.Equal(0x02000028u, NativeNvmlBackend.NvmlMemoryInfoV2Version);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NvmlMemoryV1_MatchesTheCLayout()
    {
        // nvmlMemory_t (v1) predates the reserved field: 24 bytes, total/free/used.
        Assert.Equal(24, Marshal.SizeOf<NvmlMemoryV1>());
        Assert.Equal(0, Marshal.OffsetOf<NvmlMemoryV1>(nameof(NvmlMemoryV1.Total)).ToInt64());
        Assert.Equal(8, Marshal.OffsetOf<NvmlMemoryV1>(nameof(NvmlMemoryV1.Free)).ToInt64());
        Assert.Equal(16, Marshal.OffsetOf<NvmlMemoryV1>(nameof(NvmlMemoryV1.Used)).ToInt64());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NvmlProcessInfoV3_MatchesTheCLayout()
    {
        // nvmlProcessInfo_v3_t: pid (4) + natural padding to the 8-byte alignment of
        // usedGpuMemory (8) + the two instance ids (4 + 4) = 24 bytes.
        Assert.Equal(24, Marshal.SizeOf<NvmlProcessInfoV3>());
        Assert.Equal(
            0,
            Marshal.OffsetOf<NvmlProcessInfoV3>(nameof(NvmlProcessInfoV3.Pid)).ToInt64()
        );
        Assert.Equal(
            8,
            Marshal.OffsetOf<NvmlProcessInfoV3>(nameof(NvmlProcessInfoV3.UsedGpuMemory)).ToInt64()
        );
        Assert.Equal(
            16,
            Marshal.OffsetOf<NvmlProcessInfoV3>(nameof(NvmlProcessInfoV3.GpuInstanceId)).ToInt64()
        );
        Assert.Equal(
            20,
            Marshal
                .OffsetOf<NvmlProcessInfoV3>(nameof(NvmlProcessInfoV3.ComputeInstanceId))
                .ToInt64()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NvmlProcessInfoV2_MatchesTheCLayout()
    {
        // nvmlProcessInfo_v2_t: pid (4) + padding + usedGpuMemory (8) = 16 bytes. The padding is
        // the trap: reading usedGpuMemory at offset 4 would pick up the pid's upper half.
        Assert.Equal(16, Marshal.SizeOf<NvmlProcessInfoV2>());
        Assert.Equal(
            0,
            Marshal.OffsetOf<NvmlProcessInfoV2>(nameof(NvmlProcessInfoV2.Pid)).ToInt64()
        );
        Assert.Equal(
            8,
            Marshal.OffsetOf<NvmlProcessInfoV2>(nameof(NvmlProcessInfoV2.UsedGpuMemory)).ToInt64()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DecodeProcessRow_ReadsPastThePidPadding()
    {
        // A raw v3 row as the driver's buffer would hold it: pid 662571, four pad bytes, then the
        // used figure. Decoding through the struct must land on the real field, not on the pad —
        // the exact mis-read a wrong sequential-layout assumption produces.
        byte[] bytes = new byte[Marshal.SizeOf<NvmlProcessInfoV3>()];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), 662571u);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), 1908UL * 1024 * 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 0u);

        IntPtr buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);

            NvmlProcessInfoV3 info = Marshal.PtrToStructure<NvmlProcessInfoV3>(buffer);

            Assert.Equal(662571u, info.Pid);
            Assert.Equal(1908UL * 1024 * 1024, info.UsedGpuMemory);
            Assert.Equal(0u, info.GpuInstanceId);
            Assert.Equal(0u, info.ComputeInstanceId);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProcessUsedBytes_MapsTheNotAvailableSentinelToZero()
    {
        // Drivers report NVML_VALUE_NOT_AVAILABLE (a ulong maximum) for a process row whose share
        // cannot be itemized. Counting it would charge the process 16 exabytes; dropping it to
        // zero matches the reading the nvidia-smi table gives for the same row.
        Assert.Equal(0L, NvmlMemoryProvider.ProcessUsedBytes(ulong.MaxValue));
        Assert.Equal(123L, NvmlMemoryProvider.ProcessUsedBytes(123L));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDecodeMemory_RejectsTheShapesThatMeanNoFigure()
    {
        // The not-available sentinel and a zero total both mean "no figure" — reporting either as
        // memory would hand the planner a budget computed from nothing.
        Assert.False(NvmlMemoryProvider.TryDecodeMemory(ulong.MaxValue, 0, 0, out _));
        Assert.False(NvmlMemoryProvider.TryDecodeMemory(0, 0, 0, out _));

        Assert.True(
            NvmlMemoryProvider.TryDecodeMemory(
                16UL * 1024 * 1024 * 1024,
                8UL * 1024 * 1024 * 1024,
                8UL * 1024 * 1024 * 1024,
                out NvmlDeviceMemory memory
            )
        );
        Assert.Equal(16L * 1024 * 1024 * 1024, memory.Total);
        Assert.Equal(8L * 1024 * 1024 * 1024, memory.Used);
        Assert.Equal(8L * 1024 * 1024 * 1024, memory.Free);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDecodeMemory_SaturatesInsteadOfWrapping()
    {
        // A figure past long.MaxValue must degrade to the largest positive byte count, not wrap
        // negative into a budget.
        Assert.True(
            NvmlMemoryProvider.TryDecodeMemory(
                ulong.MaxValue - 1,
                0,
                0,
                out NvmlDeviceMemory memory
            )
        );
        Assert.Equal(long.MaxValue, memory.Total);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Provider_ServesTheScriptedBackend()
    {
        (int Pid, long UsedBytes)[] processes =
        [
            (4242, 6006L * 1024 * 1024),
            (Environment.ProcessId, 1908L * 1024 * 1024),
            (Environment.ProcessId, 128L * 1024 * 1024),
        ];
        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
            available: true,
            memory: new NvmlDeviceMemory(
                16L * 1024 * 1024 * 1024,
                8L * 1024 * 1024 * 1024,
                8L * 1024 * 1024 * 1024
            ),
            processes: processes
        );

        try
        {
            Assert.True(NvmlMemoryProvider.IsAvailable);

            Assert.True(NvmlMemoryProvider.TryGetDeviceMemory(0, out NvmlDeviceMemory memory));
            Assert.Equal(16L * 1024 * 1024 * 1024, memory.Total);

            // Rows for the asked-about pid are summed — a process can hold several contexts — and
            // other processes' rows are not counted.
            Assert.True(
                NvmlMemoryProvider.TryGetProcessMemoryBytes(
                    0,
                    Environment.ProcessId,
                    out long bytes
                )
            );
            Assert.Equal(2036L * 1024 * 1024, bytes);
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Provider_UnavailableBackend_AnswersFalseForEverything()
    {
        // The unavailable shape — no driver, no devices — must read as "no figure" from every
        // entry point, never throw, so the caller falls back to nvidia-smi.
        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(available: false);

        try
        {
            Assert.False(NvmlMemoryProvider.IsAvailable);
            Assert.False(NvmlMemoryProvider.TryGetDeviceMemory(0, out _));
            Assert.False(NvmlMemoryProvider.TryGetProcessMemoryBytes(0, 1, out _));
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Provider_QueryFailureReadsAsNoFigure()
    {
        // A driver that is there but refuses a query must read as "no figure" for that query —
        // the signal to fall back — not as a zero figure, which would be a real (and wrong)
        // measurement.
        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
            available: true,
            deviceMemorySucceeds: false,
            processMemorySucceeds: false
        );

        try
        {
            Assert.True(NvmlMemoryProvider.IsAvailable);
            Assert.False(NvmlMemoryProvider.TryGetDeviceMemory(0, out _));
            Assert.False(NvmlMemoryProvider.TryGetProcessMemoryBytes(0, 1, out _));
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NativeBackend_OutOfRangeDeviceIndexIsNoFigure()
    {
        // Whatever this host's driver reports, an index outside the device count is never a
        // figure, and the availability check must not throw on a host without the library.
        Assert.False(NvmlMemoryProvider.TryGetDeviceMemory(-1, out _));
        Assert.False(NvmlMemoryProvider.TryGetDeviceMemory(int.MaxValue, out _));
        Assert.False(NvmlMemoryProvider.TryGetProcessMemoryBytes(-1, Environment.ProcessId, out _));

        // The native init result is cached, including its failure: two reads agree without the
        // provider retrying a dlopen that already failed.
        bool first = NvmlMemoryProvider.IsAvailable;
        Assert.Equal(first, NvmlMemoryProvider.IsAvailable);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetFreeBytes_ServesAValidReading()
    {
        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
            available: true,
            memory: new NvmlDeviceMemory(
                16L * 1024 * 1024 * 1024,
                8L * 1024 * 1024 * 1024,
                8L * 1024 * 1024 * 1024
            )
        );

        try
        {
            Assert.True(NvmlMemoryProvider.TryGetFreeBytes(0, out long freeBytes));
            Assert.Equal(8L * 1024 * 1024 * 1024, freeBytes);
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetFreeBytes_AcceptsAFullCardWithZeroFree()
    {
        // Zero free is a valid measurement (a full card) — the caller still needs to evict.
        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
            available: true,
            memory: new NvmlDeviceMemory(16L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024, 0)
        );

        try
        {
            Assert.True(NvmlMemoryProvider.TryGetFreeBytes(0, out long freeBytes));
            Assert.Equal(0L, freeBytes);
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetFreeBytes_AcceptsATwelveGiBCard()
    {
        // A 12 GiB (12288 MiB) card is an ordinary valid reading at every edge the provider
        // validates: free below total, free == total, tiny free and zero free. Only free above total
        // is rejected.
        const long TwelveGiB = 12L * 1024 * 1024 * 1024;
        try
        {
            NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
                available: true,
                memory: new NvmlDeviceMemory(
                    TwelveGiB,
                    TwelveGiB - 1536L * 1024 * 1024,
                    1536L * 1024 * 1024
                )
            );
            Assert.True(NvmlMemoryProvider.TryGetFreeBytes(0, out long freeBytes));
            Assert.Equal(1536L * 1024 * 1024, freeBytes);

            NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
                available: true,
                memory: new NvmlDeviceMemory(TwelveGiB, 0, TwelveGiB)
            );
            Assert.True(NvmlMemoryProvider.TryGetFreeBytes(0, out freeBytes));
            Assert.Equal(TwelveGiB, freeBytes);

            NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
                available: true,
                memory: new NvmlDeviceMemory(
                    TwelveGiB,
                    TwelveGiB - 64L * 1024 * 1024,
                    64L * 1024 * 1024
                )
            );
            Assert.True(NvmlMemoryProvider.TryGetFreeBytes(0, out freeBytes));
            Assert.Equal(64L * 1024 * 1024, freeBytes);

            NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
                available: true,
                memory: new NvmlDeviceMemory(TwelveGiB, TwelveGiB, 0)
            );
            Assert.True(NvmlMemoryProvider.TryGetFreeBytes(0, out freeBytes));
            Assert.Equal(0L, freeBytes);

            NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
                available: true,
                memory: new NvmlDeviceMemory(TwelveGiB, 0, TwelveGiB + 1)
            );
            Assert.False(NvmlMemoryProvider.TryGetFreeBytes(0, out freeBytes));
            Assert.Equal(0L, freeBytes);
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryGetFreeBytes_UnavailableOrFailedQueryAnswersFalse()
    {
        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(available: false);
        try
        {
            Assert.False(NvmlMemoryProvider.TryGetFreeBytes(0, out long freeBytes));
            Assert.Equal(0L, freeBytes);
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }

        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
            available: true,
            deviceMemorySucceeds: false
        );
        try
        {
            Assert.False(NvmlMemoryProvider.TryGetFreeBytes(0, out _));
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(long.MaxValue, 16L * 1024 * 1024 * 1024)]
    [InlineData(20L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024)]
    [InlineData(-1L, 16L * 1024 * 1024 * 1024)]
    [InlineData(4L * 1024 * 1024 * 1024, 0L)]
    public void TryGetFreeBytes_RejectsSentinelSaturatedAndInconsistentReadings(
        long free,
        long total
    )
    {
        // TryDecodeMemory only rejects a bad total; a raw NOT_AVAILABLE/saturated free and a free
        // above total are rejected here so they cannot read as an empty card (or as a sentinel).
        NvmlMemoryProvider.BackendOverride.Value = new FakeNvmlBackend(
            available: true,
            memory: new NvmlDeviceMemory(total, 0, free)
        );

        try
        {
            Assert.False(NvmlMemoryProvider.TryGetFreeBytes(0, out long freeBytes));
            Assert.Equal(0L, freeBytes);
        }
        finally
        {
            NvmlMemoryProvider.BackendOverride.Value = null;
        }
    }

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
