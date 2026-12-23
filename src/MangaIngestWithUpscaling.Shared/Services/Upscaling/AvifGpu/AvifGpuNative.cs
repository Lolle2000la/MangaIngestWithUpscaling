using System.Reflection;
using System.Runtime.InteropServices;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.AvifGpu;

/// <summary>
/// The status codes the native <c>avifgpu</c> encoder returns, mirroring <c>enum avifgpu_status</c> in
/// <c>native/av1gpu/wrapper/avifgpu.h</c>. Every managed wrapper translates one of these into the CLR
/// exception the engine's recovery classes on: out-of-memory joins the halve-and-retry descent, a CUDA
/// fault is sticky (it disables the GPU path process-wide), non-finite output is a model fault, and an
/// unsupported/invalid encoder capability falls back to NetVips.
/// </summary>
public enum AvifGpuStatus
{
    Ok = 0,
    Invalid = -1,
    Unsupported = -2,
    OutOfMemory = -3,
    Cuda = -4,
    Encode = -5,
    NonFinite = -6,
}

/// <summary>
/// A failure reported by the native <c>avifgpu</c> encoder (a CUDA fault, an encode failure, an invalid
/// argument). It is deliberately <em>not</em> an <see cref="OnnxRuntimeException"/>, a
/// <see cref="NonFiniteModelOutputException"/> or a <see cref="ModelContractMismatchException"/>: the
/// engine's <c>IsModelFault</c> must not read it as the model's fault, because an encoder failure says
/// nothing about the model that produced the page and must not invalidate or demote the session.
/// </summary>
public sealed class AvifGpuNativeException : Exception
{
    public AvifGpuNativeException(AvifGpuStatus status, string message)
        : base(message) => Status = status;

    public AvifGpuNativeException(AvifGpuStatus status, string message, Exception inner)
        : base(message, inner) => Status = status;

    /// <summary>The native status this failure was reported with.</summary>
    public AvifGpuStatus Status { get; }
}

/// <summary>
/// The GPU AVIF path cannot be used on this device/page — the native library is absent, the probe or the
/// accumulator creation reports <see cref="AvifGpuStatus.Unsupported"/>, or an IO binding could not be
/// set up. It is a capability gap, not a fault of the model or of the page, so the engine falls the page
/// back to the CPU tiler and NetVips rather than failing it. Like <see cref="AvifGpuNativeException"/> it
/// is never a model fault.
/// </summary>
public sealed class AvifGpuUnavailableException : Exception
{
    public AvifGpuUnavailableException(string message)
        : base(message) { }

    public AvifGpuUnavailableException(string message, Exception inner)
        : base(message, inner) { }
}

/// <summary>
/// The element type of the model's output tensor, mapped to the native <c>output_dtype</c> field
/// (0 = float32, 1 = float16). The accumulator decodes the device tensor with this dtype.
/// </summary>
public enum AvifGpuOutputDtype
{
    Float32 = 0,
    Float16 = 1,
}

/// <summary>
/// The description handed to <c>avifgpu_acc_create</c>: the page's final pixel size, the upscale factor,
/// the uniform padded tensor every tile is inferred at, the output element type and the CUDA device.
/// Mirrors <c>struct avifgpu_acc_desc</c>.
/// </summary>
/// <param name="PageWidth">Final page width in pixels (<c>sourceWidth * scale</c>).</param>
/// <param name="PageHeight">Final page height in pixels (<c>sourceHeight * scale</c>).</param>
/// <param name="Scale">The upscale factor.</param>
/// <param name="TensorWidth">
/// The uniform padded input tensor width every tile is inferred at (the tiler's
/// <see cref="OnnxTiler.UniformTileTensorShape"/> width), unscaled.
/// </param>
/// <param name="TensorHeight">The uniform padded input tensor height, unscaled.</param>
/// <param name="OutputDtype">The model output element type.</param>
/// <param name="DeviceId">The CUDA device index (0-based).</param>
public readonly record struct AvifGpuAccDescriptor(
    int PageWidth,
    int PageHeight,
    int Scale,
    int TensorWidth,
    int TensorHeight,
    AvifGpuOutputDtype OutputDtype,
    int DeviceId
);

/// <summary>
/// What one <c>avifgpu_acc_finish_encode</c> call cost the device, surfaced for debug logging.
/// Mirrors <c>struct avifgpu_stats</c>.
/// </summary>
/// <param name="GpuMs">Milliseconds the av1gpu encode itself took.</param>
/// <param name="EntropyMs">Milliseconds the entropy coder took.</param>
/// <param name="DeviceBytes">Device bytes the encode touched.</param>
/// <param name="Blocks">Entropy blocks encoded.</param>
public readonly record struct AvifGpuStats(
    double GpuMs,
    double EntropyMs,
    ulong DeviceBytes,
    uint Blocks
);

/// <summary>The result of probing one device for the native encoder.</summary>
/// <param name="Available">True when <c>avifgpu_probe</c> reported OK for the device.</param>
/// <param name="Error">The probe's error text when it did not.</param>
internal readonly record struct AvifGpuProbeResult(bool Available, string? Error);

/// <summary>
/// The seam the production native backend and the test fakes both implement: probe a device for the
/// encoder and create an accumulator on it. Keeping it behind an interface (with an
/// <see cref="AsyncLocal{T}"/> override in <see cref="AvifGpuNative"/>) is what lets the unit tests
/// exercise the selection, the tiler loop and the engine's fallback matrix without the native library or
/// a GPU.
/// </summary>
internal interface IAvifGpuBackend
{
    /// <summary>
    /// Whether the native encoder can run on <paramref name="deviceId"/>. The production implementation
    /// caches the answer per device and never retries a failed load.
    /// </summary>
    AvifGpuProbeResult Probe(int deviceId);

    /// <summary>
    /// Creates a native accumulator. Throws the mapped exception (<see cref="OutOfMemoryException"/>,
    /// <see cref="AvifGpuUnavailableException"/> or <see cref="AvifGpuNativeException"/>) on failure.
    /// </summary>
    IAvifGpuAccumulator CreateAccumulator(AvifGpuAccDescriptor descriptor);
}

/// <summary>
/// Resolves the native backend the production path uses, with the test override on top. The override is
/// an <see cref="AsyncLocal{T}"/> so a test's fake reaches only its own logical call chain — including
/// the inference thread the tiler runs on, which captures the caller's execution context — and never
/// leaks into a test running beside it.
/// </summary>
internal static class AvifGpuNative
{
    private static readonly NativeAvifGpuBackend Production = new();

    /// <summary>
    /// The test override. Null (the default) means the production native backend runs.
    /// </summary>
    internal static AsyncLocal<IAvifGpuBackend?> BackendOverride { get; } = new();

    internal static IAvifGpuBackend ResolveBackend() => BackendOverride.Value ?? Production;

    /// <summary>
    /// Whether the GPU AVIF encoder is available on <paramref name="deviceId"/>. Never throws: an
    /// eligibility question must not be able to fail a page, so any backend fault reads as "unavailable"
    /// and the page takes the NetVips path.
    /// </summary>
    internal static bool IsDeviceSupported(int deviceId)
    {
        try
        {
            return ResolveBackend().Probe(deviceId).Available;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// The P/Invoke surface of <c>libavifgpu</c>, matching <c>native/av1gpu/wrapper/avifgpu.h</c>. The
/// resolver finds the library next to the app binaries (<see cref="AppContext.BaseDirectory"/>) as well
/// as on the default probe paths, and a missing library or entry point is cached by
/// <see cref="NativeAvifGpuBackend"/> so a CPU/WebGPU host never retries the load and never fails.
/// </summary>
internal static class AvifGpuPInvoke
{
    private const string LibraryName = "avifgpu";

    /// <summary>The error buffer length handed to every native call that reports one.</summary>
    internal const int ErrLen = 1024;

    static AvifGpuPInvoke()
    {
        // Registered once for the assembly. A failure here is not fatal: the first native call then
        // throws DllNotFoundException, which NativeAvifGpuBackend catches and caches as "unavailable".
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(AvifGpuPInvoke).Assembly, ResolveLibrary);
        }
        catch
        {
            // Never throw from static init; the probe path degrades to "unavailable".
        }
    }

    private static IntPtr ResolveLibrary(
        string libraryName,
        Assembly assembly,
        DllImportSearchPath? searchPath
    )
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        // The default probe already searches the app directory and the runtime paths; try it first so a
        // library on LD_LIBRARY_PATH or beside the binaries is found the usual way.
        if (NativeLibrary.TryLoad(LibraryName, assembly, searchPath, out IntPtr handle))
        {
            return handle;
        }

        // Then look explicitly next to the app binaries, which is where the CUDA images place it.
        string baseDir = AppContext.BaseDirectory;
        foreach (string fileName in new[] { "libavifgpu.so", "libavifgpu.dylib", "avifgpu.dll" })
        {
            string candidate = Path.Combine(baseDir, fileName);
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    [DllImport(LibraryName)]
    internal static extern int avifgpu_probe(int deviceId, IntPtr err, int errLen);

    [DllImport(LibraryName)]
    internal static extern int avifgpu_acc_create(
        in AvifGpuAccDescriptorNative desc,
        out IntPtr acc,
        IntPtr err,
        int errLen
    );

    [DllImport(LibraryName)]
    internal static extern IntPtr avifgpu_acc_output_buffer(IntPtr acc);

    [DllImport(LibraryName)]
    internal static extern int avifgpu_acc_add_tile(
        IntPtr acc,
        int tileOutW,
        int tileOutH,
        int tensorOutW,
        int tensorOutH,
        int padLeft,
        int padRight,
        int padTop,
        int padBottom,
        int isLastInRow,
        IntPtr err,
        int errLen
    );

    [DllImport(LibraryName)]
    internal static extern int avifgpu_acc_finish_encode(
        IntPtr acc,
        int quality,
        int mono,
        int yuv444,
        int palette,
        out IntPtr outAvif,
        out nuint outSize,
        ref AvifGpuStatsNative stats,
        IntPtr err,
        int errLen
    );

    [DllImport(LibraryName)]
    internal static extern int avifgpu_acc_download_rgb(
        IntPtr acc,
        IntPtr hostDst,
        nuint hostSize,
        IntPtr err,
        int errLen
    );

    [DllImport(LibraryName)]
    internal static extern void avifgpu_acc_destroy(IntPtr acc);

    [DllImport(LibraryName)]
    internal static extern void avifgpu_free(IntPtr ptr);

    [DllImport(LibraryName)]
    internal static extern IntPtr avifgpu_last_error();

    /// <summary>The ABI version this build was written against (<c>AVIFGPU_ABI_VERSION</c>).</summary>
    internal const int AbiVersion = 1;

    [DllImport(LibraryName)]
    internal static extern int avifgpu_api_version();
}

/// <summary>The native <c>struct avifgpu_acc_desc</c>, layout-matched field for field.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct AvifGpuAccDescriptorNative(
    int PageWidth,
    int PageHeight,
    int Scale,
    int TensorWidth,
    int TensorHeight,
    int OutputDtype,
    int DeviceId
);

/// <summary>The native <c>struct avifgpu_stats</c>, layout-matched field for field.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct AvifGpuStatsNative
{
    public double GpuMs;
    public double EntropyMs;
    public ulong DeviceBytes;
    public uint Blocks;
}

/// <summary>
/// The production backend: P/Invoke into <c>libavifgpu</c>, with the per-device probe answer and any
/// load/entry-point failure cached so the dlopen is attempted at most once per device for the process.
/// </summary>
internal sealed class NativeAvifGpuBackend : IAvifGpuBackend
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, AvifGpuProbeResult> _probeCache = new();

    public AvifGpuProbeResult Probe(int deviceId)
    {
        lock (_gate)
        {
            if (_probeCache.TryGetValue(deviceId, out AvifGpuProbeResult cached))
            {
                return cached;
            }
        }

        AvifGpuProbeResult result = ProbeUncached(deviceId);

        lock (_gate)
        {
            _probeCache[deviceId] = result;
        }
        return result;
    }

    private static AvifGpuProbeResult ProbeUncached(int deviceId)
    {
        IntPtr err = Marshal.AllocHGlobal(AvifGpuPInvoke.ErrLen);
        try
        {
            // The header asks callers to compare the ABI version at load time: a library built
            // against a different revision may lay the descriptor or stats structs out differently,
            // and a mismatch must read as "unavailable", never as a probe.
            int apiVersion;
            try
            {
                apiVersion = AvifGpuPInvoke.avifgpu_api_version();
            }
            catch (EntryPointNotFoundException)
            {
                return new AvifGpuProbeResult(
                    false,
                    "the avifgpu native library does not expose the ABI version entry point"
                );
            }

            if (apiVersion != AvifGpuPInvoke.AbiVersion)
            {
                return new AvifGpuProbeResult(
                    false,
                    $"the avifgpu native library reports ABI version {apiVersion}; this build expects {AvifGpuPInvoke.AbiVersion}"
                );
            }

            int status = AvifGpuPInvoke.avifgpu_probe(deviceId, err, AvifGpuPInvoke.ErrLen);
            return status == (int)AvifGpuStatus.Ok
                ? new AvifGpuProbeResult(true, null)
                : new AvifGpuProbeResult(false, ReadError(err));
        }
        catch (DllNotFoundException ex)
        {
            return new AvifGpuProbeResult(
                false,
                $"the avifgpu native library is not present ({ex.Message})"
            );
        }
        catch (EntryPointNotFoundException ex)
        {
            return new AvifGpuProbeResult(
                false,
                $"the avifgpu native library is missing an entry point ({ex.Message})"
            );
        }
        catch (Exception ex)
        {
            return new AvifGpuProbeResult(false, $"avifgpu_probe failed: {ex.Message}");
        }
        finally
        {
            Marshal.FreeHGlobal(err);
        }
    }

    public IAvifGpuAccumulator CreateAccumulator(AvifGpuAccDescriptor descriptor) =>
        new AvifGpuAccumulator(descriptor);

    /// <summary>
    /// Reads the null-terminated error text a native call wrote into <paramref name="err"/>, falling back
    /// to <c>avifgpu_last_error</c> and then to a status-only description when the buffer is empty.
    /// </summary>
    internal static string ReadError(IntPtr err)
    {
        string text = Marshal.PtrToStringUTF8(err, AvifGpuPInvoke.ErrLen) ?? string.Empty;
        if (text.Length == 0)
        {
            try
            {
                text = Marshal.PtrToStringUTF8(AvifGpuPInvoke.avifgpu_last_error()) ?? string.Empty;
            }
            catch
            {
                // The last-error pointer is only valid when the library loaded; an empty string is fine.
            }
        }
        return text;
    }
}
