using System.Runtime.InteropServices;

namespace MangaIngestWithUpscaling.Shared.Services.GPU;

/// <summary>
/// Device memory as NVML reports it: the same figures nvidia-smi's <c>memory.total</c> /
/// <c>memory.used</c> columns show, in bytes rather than MiB. <see cref="Used" /> is the
/// device-wide figure — every process holding memory on the card, this one included — which is
/// what keeps the external-tenant arithmetic in <c>OnnxTiler</c> unchanged.
/// </summary>
internal readonly record struct NvmlDeviceMemory(long Total, long Used, long Free);

/// <summary>
/// The slice of the NVML driver API this provider consumes, so the fallback ordering in
/// <c>OnnxTiler</c> can be exercised against scripted figures on a machine with no NVIDIA
/// device at all.
/// </summary>
internal interface INvmlBackend
{
    /// <summary>True once the driver initialized and reports at least one device.</summary>
    bool IsAvailable { get; }

    /// <summary>Device memory for <paramref name="deviceId"/>, in bytes.</summary>
    bool TryGetDeviceMemory(int deviceId, out NvmlDeviceMemory memory);

    /// <summary>
    /// Every process holding device memory on <paramref name="deviceId"/>. A row the driver
    /// reports <c>NVML_VALUE_NOT_AVAILABLE</c> for carries 0 here — the same "not found, so
    /// nothing charged" reading the nvidia-smi table parsing gives for a process with no
    /// allocation.
    /// </summary>
    bool TryGetProcessMemory(int deviceId, out (int Pid, long UsedBytes)[] processes);
}

/// <summary>
/// NVIDIA memory probes without the <c>nvidia-smi</c> subprocess: direct NVML calls through
/// <see cref="NativeLibrary.TryLoad" /> and <see cref="NativeLibrary.TryGetExport" />, so a
/// host without the NVIDIA driver simply reports unavailable instead of throwing or spawning a
/// process per probe.
/// <para>
/// The native init result — including a failure — is cached: a CPU-only or CI host pays for one
/// failed <c>dlopen</c> for the life of the process, not one per probe. Every entry point degrades
/// to <c>false</c>, which is the caller's signal to fall back to <c>nvidia-smi</c>.
/// </para>
/// </summary>
internal static class NvmlMemoryProvider
{
    /// <summary>
    /// The driver's "figure exists but is not attributable" sentinel. Drivers report it for
    /// <c>total</c> when the whole-device figure is unknown and for a process's
    /// <c>usedGpuMemory</c> when that process's share cannot be itemized.
    /// </summary>
    internal const ulong NvmlValueNotAvailable = ulong.MaxValue;

    /// <summary>
    /// Test seam: the backend the provider answers from. Null — the default — means the real NVML
    /// library. AsyncLocal so one test's scripted backend never leaks into another thread's probe.
    /// </summary>
    internal static AsyncLocal<INvmlBackend?> BackendOverride { get; } = new();

    /// <summary>
    /// True when the NVIDIA driver loaded, NVML initialized, and it reports at least one device.
    /// Never throws: every failure mode reads as unavailable and is cached.
    /// </summary>
    internal static bool IsAvailable => ResolveBackend() is { } backend && backend.IsAvailable;

    /// <summary>
    /// Device memory for <paramref name="deviceId"/> in bytes, or false when NVML is unavailable,
    /// the index is out of range, or the driver refused the query — the caller's signal to fall
    /// back to <c>nvidia-smi</c>.
    /// </summary>
    internal static bool TryGetDeviceMemory(int deviceId, out NvmlDeviceMemory memory)
    {
        memory = default;
        return (
            ResolveBackend() is { } backend
            && backend.IsAvailable
            && backend.TryGetDeviceMemory(deviceId, out memory)
        );
    }

    /// <summary>
    /// The free device memory <paramref name="deviceId"/> reports, when it is a usable figure.
    /// <see cref="TryDecodeMemory" /> validates total only: a raw <c>NVML_VALUE_NOT_AVAILABLE</c>
    /// sentinel or a saturated free value decodes to <see cref="long.MaxValue" />, and a free above
    /// total is inconsistent — all of those must be rejected rather than read as a huge free figure
    /// (which would skip eviction the caller needs). A valid free of 0 is accepted, so a full card
    /// can still evict.
    /// </summary>
    internal static bool TryGetFreeBytes(int deviceId, out long freeBytes)
    {
        freeBytes = 0;
        if (!TryGetDeviceMemory(deviceId, out NvmlDeviceMemory memory))
        {
            return false;
        }

        if (
            memory.Free < 0
            || memory.Free == long.MaxValue
            || memory.Total <= 0
            || memory.Free > memory.Total
        )
        {
            return false;
        }

        freeBytes = memory.Free;
        return true;
    }

    /// <summary>
    /// This process's own device memory in bytes, summed over every context row the driver lists
    /// for <paramref name="processId"/> — zero when the driver has no row for it (a process with
    /// no allocation is absent from the table, exactly as in the nvidia-smi output this replaces),
    /// and false when the query itself failed, which is the signal to fall back.
    /// </summary>
    internal static bool TryGetProcessMemoryBytes(int deviceId, int processId, out long bytes)
    {
        bytes = 0;
        if (ResolveBackend() is not { } backend || !backend.IsAvailable)
        {
            return false;
        }

        if (!backend.TryGetProcessMemory(deviceId, out (int Pid, long UsedBytes)[] processes))
        {
            return false;
        }

        long total = 0;
        foreach ((int pid, long used) in processes)
        {
            if (pid == processId)
            {
                total += used;
            }
        }

        bytes = total;
        return true;
    }

    private static INvmlBackend? ResolveBackend() =>
        BackendOverride.Value ?? NativeNvmlBackend.Instance;

    /// <summary>
    /// The bytes a process row charges, with the driver's not-available sentinel read as zero: a
    /// row that cannot be itemized contributes nothing, the same reading the nvidia-smi table
    /// gives for a process it lists without a figure.
    /// </summary>
    internal static long ProcessUsedBytes(ulong usedGpuMemory) =>
        usedGpuMemory == NvmlValueNotAvailable ? 0L : (long)usedGpuMemory;

    /// <summary>
    /// Decodes a memory triple, rejecting the shapes that mean "no figure": the whole-device
    /// total reported as <see cref="NvmlValueNotAvailable" /> or as zero. Both saturate at
    /// <see cref="long.MaxValue" /> rather than wrap, so a driver figure that somehow exceeds it
    /// degrades to the largest positive byte count instead of a negative budget.
    /// </summary>
    internal static bool TryDecodeMemory(
        ulong total,
        ulong free,
        ulong used,
        out NvmlDeviceMemory memory
    )
    {
        memory = default;
        if (total == NvmlValueNotAvailable || total == 0)
        {
            return false;
        }

        memory = new NvmlDeviceMemory(ToLong(total), ToLong(used), ToLong(free));
        return true;
    }

    private static long ToLong(ulong value) =>
        value > (ulong)long.MaxValue ? long.MaxValue : (long)value;
}

/// <summary>
/// The real NVML backend: <c>libnvidia-ml.so.1</c> loaded once, exports resolved once, init
/// result cached for the life of the process.
/// <para>
/// Version selection prefers the newest export the library carries and degrades one step per
/// query family on old drivers: <c>nvmlInit_v2</c> → <c>nvmlInit</c>,
/// <c>nvmlDeviceGetCount_v2</c> → <c>nvmlDeviceGetCount</c>,
/// <c>nvmlDeviceGetMemoryInfo_v2</c> → <c>nvmlDeviceGetMemoryInfo</c>,
/// <c>nvmlDeviceGetComputeRunningProcesses_v3</c> → <c>_v2</c> → <c>_v1</c> (the v1 and v2
/// process structs are layout-identical). A query whose export is missing, or whose call answers
/// <c>NVML_ERROR_NOT_SUPPORTED</c>, steps down to the next version rather than failing the probe.
/// </para>
/// </summary>
internal sealed class NativeNvmlBackend : INvmlBackend
{
    internal static readonly NativeNvmlBackend Instance = new();

    // NVML return codes (nvmlReturn_t).
    private const int NvmlSuccess = 0;
    private const int NvmlErrorNotSupported = 3;
    private const int NvmlErrorInsufficientSize = 7;

    // NVML_STRUCT_VERSION(Memory, 2): sizeof(nvmlMemory_v2_t) | (2 << 24). The struct's version
    // field must carry exactly this — a plain 2 is not enough — or the driver answers
    // nvmlDeviceGetMemoryInfo_v2 with NVML_ERROR_FUNCTION_NOT_FOUND (13) instead of filling it in.
    internal static readonly uint NvmlMemoryInfoV2Version = (uint)(
        Marshal.SizeOf<NvmlMemoryV2>() | (2 << 24)
    );

    private static readonly string[] LibraryNames =
    [
        "libnvidia-ml.so.1",
        "libnvidia-ml.so",
        "nvml.dll",
    ];

    private readonly Lock _initLock = new();
    private volatile bool _initAttempted;

    private bool _available;
    private int _deviceCount;
    private IntPtr _lib;

    private NvmlInitFn? _init;
    private NvmlShutdownFn? _shutdown;
    private NvmlDeviceGetCountFn? _getDeviceCount;
    private NvmlDeviceGetHandleByIndexFn? _getHandleByIndex;
    private NvmlDeviceGetMemoryInfoV2Fn? _getMemoryInfoV2;
    private NvmlDeviceGetMemoryInfoV1Fn? _getMemoryInfoV1;
    private NvmlGetComputeRunningProcessesFn? _getProcessesV3;
    private NvmlGetComputeRunningProcessesFn? _getProcessesV2;

    private NativeNvmlBackend() { }

    public bool IsAvailable
    {
        get
        {
            EnsureInitialized();
            return _available;
        }
    }

    public bool TryGetDeviceMemory(int deviceId, out NvmlDeviceMemory memory)
    {
        memory = default;
        if (!EnsureDevice(deviceId, out IntPtr device))
        {
            return false;
        }

        if (_getMemoryInfoV2 is not null)
        {
            var info = new NvmlMemoryV2 { Version = NvmlMemoryInfoV2Version };
            int rc = _getMemoryInfoV2(device, ref info);
            if (rc == NvmlSuccess)
            {
                return NvmlMemoryProvider.TryDecodeMemory(
                    info.Total,
                    info.Free,
                    info.Used,
                    out memory
                );
            }

            if (rc != NvmlErrorNotSupported)
            {
                return false;
            }
            // The export exists but the driver refuses v2: step down to the v1 struct.
        }

        if (_getMemoryInfoV1 is not null)
        {
            var info = new NvmlMemoryV1();
            int rc = _getMemoryInfoV1(device, ref info);
            if (rc == NvmlSuccess)
            {
                return NvmlMemoryProvider.TryDecodeMemory(
                    info.Total,
                    info.Free,
                    info.Used,
                    out memory
                );
            }
        }

        return false;
    }

    public bool TryGetProcessMemory(int deviceId, out (int Pid, long UsedBytes)[] processes)
    {
        processes = Array.Empty<(int Pid, long UsedBytes)>();
        if (!EnsureDevice(deviceId, out IntPtr device))
        {
            return false;
        }

        if (_getProcessesV3 is not null)
        {
            (bool success, int rc) = TryGetProcessListV3(
                device,
                out (int Pid, long UsedBytes)[] v3
            );
            if (success)
            {
                processes = v3;
                return true;
            }

            if (rc != NvmlErrorNotSupported)
            {
                return false;
            }
        }

        // The v1 symbol shares the v2 struct layout, so one delegate covers both.
        if (_getProcessesV2 is null)
        {
            return false;
        }

        (bool ok, _) = TryGetProcessListV2(device, out processes);
        return ok;
    }

    private void EnsureInitialized()
    {
        if (_initAttempted)
        {
            return;
        }

        lock (_initLock)
        {
            if (_initAttempted)
            {
                return;
            }

            try
            {
                Initialize();
            }
            catch
            {
                // A driver that throws inside the library is just another unavailable host.
                _available = false;
            }
            finally
            {
                // Published only once initialization has run to its end — success, graceful
                // degradation or failure — so the unsynchronized read above never observes a
                // half-initialized view, and a failure is cached rather than retried per probe.
                _initAttempted = true;
            }
        }
    }

    private void Initialize()
    {
        foreach (string name in LibraryNames)
        {
            if (NativeLibrary.TryLoad(name, out _lib))
            {
                break;
            }

            _lib = IntPtr.Zero;
        }

        if (_lib == IntPtr.Zero)
        {
            return;
        }

        _init = TryGetDelegate<NvmlInitFn>("nvmlInit_v2") ?? TryGetDelegate<NvmlInitFn>("nvmlInit");
        if (_init is null || _init() != NvmlSuccess)
        {
            // Without a successful init nothing else in the library may be called.
            _init = null;
            return;
        }

        _shutdown = TryGetDelegate<NvmlShutdownFn>("nvmlShutdown");

        _getDeviceCount = TryGetDelegate<NvmlDeviceGetCountFn>("nvmlDeviceGetCount_v2")
            ?? TryGetDelegate<NvmlDeviceGetCountFn>("nvmlDeviceGetCount");
        if (_getDeviceCount is null)
        {
            return;
        }

        uint count = 0;
        if (_getDeviceCount(out count) != NvmlSuccess || count == 0)
        {
            // A driver that loads but enumerates no GPU is not a source for this device.
            return;
        }

        _deviceCount = (int)count;

        _getHandleByIndex = TryGetDelegate<NvmlDeviceGetHandleByIndexFn>(
            "nvmlDeviceGetHandleByIndex_v2"
        ) ?? TryGetDelegate<NvmlDeviceGetHandleByIndexFn>("nvmlDeviceGetHandleByIndex");
        if (_getHandleByIndex is null)
        {
            return;
        }

        _getMemoryInfoV2 = TryGetDelegate<NvmlDeviceGetMemoryInfoV2Fn>(
            "nvmlDeviceGetMemoryInfo_v2"
        );
        _getMemoryInfoV1 = TryGetDelegate<NvmlDeviceGetMemoryInfoV1Fn>("nvmlDeviceGetMemoryInfo");

        _getProcessesV3 = TryGetDelegate<NvmlGetComputeRunningProcessesFn>(
            "nvmlDeviceGetComputeRunningProcesses_v3"
        );
        _getProcessesV2 = TryGetDelegate<NvmlGetComputeRunningProcessesFn>(
            "nvmlDeviceGetComputeRunningProcesses_v2"
        )
            ?? TryGetDelegate<NvmlGetComputeRunningProcessesFn>(
                "nvmlDeviceGetComputeRunningProcesses"
            );

        _available = true;

        try
        {
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => Shutdown();
        }
        catch
        {
            // Best effort: the process is going away either way.
        }
    }

    /// <summary>
    /// The device handle for <paramref name="deviceId" />, or false when the index is out of
    /// range or the driver refused it. The index space is the one the caller already uses for
    /// <c>nvidia-smi --id</c>: nvidia-smi enumerates GPUs in NVML index order, so the two agree.
    /// </summary>
    private bool EnsureDevice(int deviceId, out IntPtr device)
    {
        device = IntPtr.Zero;
        if (!IsAvailable || deviceId < 0 || deviceId >= _deviceCount || _getHandleByIndex is null)
        {
            return false;
        }

        return (
            _getHandleByIndex((uint)deviceId, out device) == NvmlSuccess && device != IntPtr.Zero
        );
    }

    private (bool Success, int Rc) TryGetProcessListV3(
        IntPtr device,
        out (int Pid, long UsedBytes)[] processes
    )
    {
        return FetchProcessList(
            _getProcessesV3!,
            device,
            Marshal.SizeOf<NvmlProcessInfoV3>(),
            buffer =>
            {
                NvmlProcessInfoV3 info = Marshal.PtrToStructure<NvmlProcessInfoV3>(buffer);
                return ((int)info.Pid, NvmlMemoryProvider.ProcessUsedBytes(info.UsedGpuMemory));
            },
            out processes
        );
    }

    private (bool Success, int Rc) TryGetProcessListV2(
        IntPtr device,
        out (int Pid, long UsedBytes)[] processes
    )
    {
        return FetchProcessList(
            _getProcessesV2!,
            device,
            Marshal.SizeOf<NvmlProcessInfoV2>(),
            buffer =>
            {
                NvmlProcessInfoV2 info = Marshal.PtrToStructure<NvmlProcessInfoV2>(buffer);
                return ((int)info.Pid, NvmlMemoryProvider.ProcessUsedBytes(info.UsedGpuMemory));
            },
            out processes
        );
    }

    /// <summary>
    /// Compute-process rows a single query can hold. A card with more concurrent compute
    /// processes than this is not a host this runs on, and the <c>INSUFFICIENT_SIZE</c> retry
    /// below covers the rest anyway.
    /// </summary>
    private const int ProcessListCapacity = 512;

    /// <summary>
    /// Runs a process-list query into a capacity-sized buffer; an undersized array answers
    /// <c>NVML_ERROR_INSUFFICIENT_SIZE</c> with the count it needed, which drives one retry at
    /// the exact size. A capacity-sized first call is deliberate: a zero-capacity probe answers
    /// differently across driver versions, and a wrong "no processes" reading would under-count
    /// this process's own footprint — the dangerous direction for the budget.
    /// </summary>
    private static (bool Success, int Rc) FetchProcessList(
        NvmlGetComputeRunningProcessesFn query,
        IntPtr device,
        int stride,
        Func<IntPtr, (int Pid, long UsedBytes)> decode,
        out (int Pid, long UsedBytes)[] processes
    )
    {
        processes = Array.Empty<(int Pid, long UsedBytes)>();

        int capacity = ProcessListCapacity;
        IntPtr buffer = Marshal.AllocHGlobal(capacity * stride);
        try
        {
            uint count = (uint)capacity;
            int rc = query(device, ref count, buffer);
            if (rc == NvmlErrorInsufficientSize && count > (uint)capacity)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                capacity = (int)count;
                buffer = Marshal.AllocHGlobal(capacity * stride);
                count = (uint)capacity;
                rc = query(device, ref count, buffer);
            }

            if (rc != NvmlSuccess)
            {
                return (false, rc);
            }

            var rows = new (int Pid, long UsedBytes)[count];
            for (uint i = 0; i < count; i++)
            {
                rows[i] = decode(IntPtr.Add(buffer, (int)i * stride));
            }

            processes = rows;
            return (true, rc);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static void Shutdown()
    {
        try
        {
            Instance._shutdown?.Invoke();
        }
        catch
        {
            // Best effort at process exit.
        }
    }

    private T? TryGetDelegate<T>(string name)
        where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(_lib, name, out IntPtr proc))
        {
            return null;
        }

        return Marshal.GetDelegateForFunctionPointer<T>(proc);
    }
}

/// <summary>
/// <c>nvmlMemory_v2_t</c>: 40 bytes on the 64-bit ABI — a <c>unsigned int version</c> padded to
/// eight, then four <c>unsigned long long</c> fields. The driver populates the struct only when
/// <see cref="Version"/> carries <c>NVML_STRUCT_VERSION(Memory, 2)</c> — the struct size OR'd
/// with <c>2 &lt;&lt; 24</c>; any other value is refused with
/// <c>NVML_ERROR_FUNCTION_NOT_FOUND</c> instead of being filled in.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlMemoryV2
{
    public uint Version;
    public ulong Total;
    public ulong Reserved;
    public ulong Free;
    public ulong Used;
}

/// <summary>
/// <c>nvmlMemory_t</c> (v1): 24 bytes on the 64-bit ABI. The v2 struct inserted a <c>reserved</c>
/// field after <c>total</c>, so the two cannot share a layout — hence the separate delegates.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlMemoryV1
{
    public ulong Total;
    public ulong Free;
    public ulong Used;
}

/// <summary>
/// <c>nvmlProcessInfo_v3_t</c>: 24 bytes on the 64-bit ABI. C lays the <c>unsigned int pid</c> at
/// offset 0 and pads it to the 8-byte alignment of <c>usedGpuMemory</c>, which lands at offset 8;
/// the two instance ids follow at 16 and 20. <see cref="LayoutKind.Sequential" /> reproduces
/// exactly that packing on the CLR.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlProcessInfoV3
{
    public uint Pid;
    public ulong UsedGpuMemory;
    public uint GpuInstanceId;
    public uint ComputeInstanceId;
}

/// <summary>
/// <c>nvmlProcessInfo_v2_t</c> (and the deprecated v1, which is layout-identical): 16 bytes on
/// the 64-bit ABI — <c>pid</c> at 0, four bytes of padding, <c>usedGpuMemory</c> at 8.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlProcessInfoV2
{
    public uint Pid;
    public ulong UsedGpuMemory;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlInitFn();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlShutdownFn();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlDeviceGetCountFn(out uint count);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlDeviceGetHandleByIndexFn(uint index, out IntPtr device);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlDeviceGetMemoryInfoV2Fn(IntPtr device, ref NvmlMemoryV2 info);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlDeviceGetMemoryInfoV1Fn(IntPtr device, ref NvmlMemoryV1 info);

/// <summary>
/// The v3, v2 and v1 compute-process queries share this signature — the struct version changes
/// only the element layout, which the caller supplies as a stride and a decoder.
/// </summary>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int NvmlGetComputeRunningProcessesFn(IntPtr device, ref uint count, IntPtr infos);
