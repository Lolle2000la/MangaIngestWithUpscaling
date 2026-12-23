using System.Globalization;
using System.Reflection;
using System.Text.Json;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.GPU;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MangaIngestWithUpscaling.Shared.Services.Inference;

/// <summary>
/// Measures how much device memory a real inference actually costs on the configured accelerator,
/// so tile-size estimation can use that instead of built-in coefficients.
/// </summary>
public interface IDeviceMemoryCalibrator
{
    /// <summary>
    /// Returns the calibration for the current device, running the benchmark once with a small
    /// representative model if no valid profile exists yet. Never throws: a failed benchmark falls
    /// back to the built-in coefficients (a cancelled <paramref name="cancellationToken"/> is not a
    /// benchmark failure and surfaces as <see cref="OperationCanceledException"/> instead). This is
    /// the device-wide default; prefer <see cref="GetOrCalibrateForModelAsync"/> where the model is
    /// known.
    /// </summary>
    Task<DeviceMemoryProfile?> GetOrCalibrateAsync(
        int deviceId,
        string modelsDirectory,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the calibration for the current device with a measurement for
    /// <paramref name="modelPath"/> filled in, running that model's benchmark once if it has none.
    /// Never throws: a failed benchmark leaves the device-wide default (or the built-ins) in place
    /// (a cancelled <paramref name="cancellationToken"/> surfaces as
    /// <see cref="OperationCanceledException"/> instead).
    /// <para>
    /// The per-pixel cost belongs to the model and the execution provider together, so this is the
    /// accurate entry point. Measured on an RX 9070 XT / WebGPU EP: fp16 ESRGAN 0.90x its analytic
    /// working set, fp32 ESRGAN 0.69x, fp32 FDAT_M 1.28x. A device-wide factor cannot represent
    /// that range, and using one under-estimated the fp32 transformer enough to spill into GTT.
    /// </para>
    /// </summary>
    Task<DeviceMemoryProfile?> GetOrCalibrateForModelAsync(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Whether this device has already been told that <paramref name="modelPath"/> is usable at
    /// <paramref name="scale"/>, from an earlier process. Null when nothing is remembered.
    /// <para>
    /// The probe behind that answer runs a 256 px inference, and ONNX Runtime's WebGPU buffer cache
    /// never gives the memory back: measured on an RX 9070 XT it left ~4.9 GB resident for the rest of
    /// the process, memory the automatic VRAM budget then has to plan around. Remembering the answer
    /// per device and model means only the first process on a device pays it.
    /// </para>
    /// </summary>
    bool? TryGetModelUsableVerdict(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale
    );

    /// <summary>Records the answer <see cref="TryGetModelUsableVerdict"/> reads back.</summary>
    void SetModelUsableVerdict(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale,
        bool usable
    );

    /// <summary>
    /// Records what one tile at a padded tensor shape really cost, measured by the engine while it ran
    /// a page at that shape, so the next plan for the shape uses the measurement instead of the
    /// calibration's extrapolation from two small benchmark tiles (see
    /// <see cref="DeviceMemoryProfile.ObservedTilePeakFor"/>). Never throws and never creates a
    /// measurement: a models directory that cannot be written, or a model that has no entry of its
    /// own, simply leaves the analytic estimate in place.
    /// </summary>
    void RecordObservedTilePeak(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale,
        int paddedWidth,
        int paddedHeight,
        long bytes
    );
}

/// <summary>
/// Runs a short inference benchmark on the GPU to derive the two numbers that cannot be read off
/// the model graph:
/// <list type="bullet">
/// <item><see cref="ModelMemoryProfile.ActivationScale"/> — how many times the analytically
/// derived activation working set the execution provider really needs (precision casts, layout
/// re-packing, non-shrinking arenas)</item>
/// <item><see cref="DeviceMemoryProfile.SessionReservationBytes"/> — how much device memory a live
/// session holds independently of tile size</item>
/// </list>
/// Two tile sizes give two measurements, and their difference isolates the per-pixel term:
/// <c>peak(n) = reservation + scale · analytic · n²</c>. The measurement is per model, because the
/// scale is a property of the model and the provider together rather than of the device.
/// </summary>
[RegisterSingleton]
public sealed class DeviceMemoryCalibrator(
    IOnnxSessionFactory sessionFactory,
    IOptions<UpscalerConfig> config,
    DeviceMemoryProfileStore store,
    ILogger<DeviceMemoryCalibrator> logger,
    IDeviceMemoryBenchmarkProcessRunner? benchmarkRunner = null,
    IDeviceMemorySampler? deviceMemorySampler = null
) : IDeviceMemoryCalibrator
{
    /// <summary>
    /// The child-process runner, or the no-op when the caller did not supply one. Optional so that a
    /// caller which only needs the profile reader — the tests, a host that measures in process — keeps
    /// working unchanged.
    /// </summary>
    private readonly IDeviceMemoryBenchmarkProcessRunner runner = benchmarkRunner
        ?? NoDeviceMemoryBenchmarkProcessRunner.Instance;

    /// <summary>
    /// Where the usage figures the benchmark differences come from, or the real sampler. Optional for
    /// the same reason as the runner: a caller that only reads profiles never samples anything.
    /// </summary>
    private readonly IDeviceMemorySampler sampler = deviceMemorySampler
        ?? DeviceMemorySampler.Instance;

    /// <summary>
    /// Bumped whenever the built-in coefficients or the measurement method change, so a profile
    /// stored by an older build is re-measured instead of trusted. v3 measured each benchmark tile
    /// on its own session (see <see cref="MeasurePoint"/>) and recorded the result per model. v4
    /// measures each tile twice and rejects a measurement whose repetitions disagree, so v3 profiles
    /// — including any fitted to a figure that changed accounting basis mid-point — are re-measured.
    /// </summary>
    public const int CalibrationVersion = 4;

    private static readonly Lock BenchmarkGate = new();
    private readonly SemaphoreSlim asyncGate = new(1, 1);

    /// <summary>
    /// Fingerprints the benchmark has already been attempted for and failed on, so it is not
    /// retried for every page. Without this, a models directory the profile cannot be written to
    /// (a read-only volume, a container running as an arbitrary uid) makes
    /// <see cref="GetOrCalibrateAsync"/> return null forever — and every page pays inferences plus a
    /// session teardown to reach it. Scoped to the process: a worker that skips a chapter because of
    /// it re-benchmarks on the next. Entries are keyed by device fingerprint, or by device
    /// fingerprint plus model for the per-model path.
    /// </summary>
    private readonly HashSet<string> _unsupported = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the forced recalibration has already been honoured in this process.
    /// <see cref="UpscalerConfig.RecalibrateDeviceMemory"/> means "on the next upscale", but
    /// configuration is only ever read — nothing writes <see cref="UpscalerConfig"/> back — so the
    /// flag cannot be cleared at the source. Remembering the one-shot here is what stops it from
    /// re-benchmarking on every page of every chapter.
    /// </summary>
    private bool _forcedRecalibrationDone;

    public async Task<DeviceMemoryProfile?> GetOrCalibrateAsync(
        int deviceId,
        string modelsDirectory,
        CancellationToken cancellationToken = default
    ) => await GetOrCalibrateCoreAsync(deviceId, modelsDirectory, null, 0, cancellationToken);

    public async Task<DeviceMemoryProfile?> GetOrCalibrateForModelAsync(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale,
        CancellationToken cancellationToken = default
    ) =>
        await GetOrCalibrateCoreAsync(
            deviceId,
            modelsDirectory,
            modelPath,
            scale,
            cancellationToken
        );

    private async Task<DeviceMemoryProfile?> GetOrCalibrateCoreAsync(
        int deviceId,
        string modelsDirectory,
        string? modelPath,
        int scale,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(modelsDirectory) || !Directory.Exists(modelsDirectory))
        {
            return null;
        }

        string fingerprint = BuildFingerprint(deviceId);
        if (fingerprint.Length == 0)
        {
            return null;
        }

        await asyncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool force = config.Value.RecalibrateDeviceMemory && !_forcedRecalibrationDone;

            // Loaded whether or not this is a forced run. Force re-measures the requested key; it must
            // not discard the rest of the profile, because the store replaces the whole device entry
            // on save — starting from an empty skeleton dropped every other model's measurement (and
            // the device default) for the rest of the process.
            DeviceMemoryProfile? cached = store.Load(modelsDirectory, fingerprint);

            // CPU mode has no per-tile footprint worth calibrating: the activation working set is
            // allocated in system RAM, not on a device with a budget we are trying to fill. The rule
            // is OnnxSessionFactory's, not "UseCPU": SelectedDeviceIndex <= 0 and PreferredGpuBackend
            // = CPU are the other two spellings, and checking only UseCPU ran the GPU benchmark — and
            // wrote a bogus profile — on a host that never creates a GPU session at all.
            if (OnnxSessionFactory.ShouldUseCpuProvider(config.Value))
            {
                return cached;
            }

            string? modelKey = modelPath is null
                ? null
                : DeviceMemoryProfile.ModelKey(modelPath, FileLength(modelPath));

            // Nothing to measure: the profile is cached and already carries the requested measurement
            // — the model's own entry when a model was named, the measured device-wide default for the
            // device-wide entry point. Returning the stored profile untouched is what keeps a cached
            // device from touching the GPU at all. Skipped on a forced run, which is asking for exactly
            // the measurement this check would short-circuit.
            //
            // The device-wide test is DeviceWideMeasured, not "the profile exists": the production path
            // (GetOrCalibrateForModelAsync) writes per-model entries and leaves the device-wide fields
            // at their CLR defaults, so a cached profile with a model key is not evidence that the
            // device-wide half was ever measured. Treating it as one left the device-wide default
            // unmeasured — contrary to GetOrCalibrateAsync's contract — and a later model without its
            // own entry then got no measurement at all instead of the device-wide fallback.
            bool alreadyMeasured = modelKey is null
                ? cached is not null && cached.DeviceWideMeasured
                : cached is not null && cached.Models.ContainsKey(modelKey);
            if (!force && alreadyMeasured)
            {
                return cached;
            }

            string attemptedKey = modelKey is null ? fingerprint : fingerprint + "|" + modelKey;

            // The benchmark already came back empty for this key in this process, so there is nothing
            // to learn by trying again: a models directory the profile cannot be written back to
            // would otherwise pay the benchmark on every page. A measurement that worked is
            // deliberately not in here.
            if (!force && _unsupported.Contains(attemptedKey))
            {
                return cached;
            }

            DeviceMemoryProfile profile = cached is null
                ? CreateProfileSkeleton(fingerprint, deviceId)
                // A copy: the store hands the same object to every caller, and this one is about to
                // write to it (see DeviceMemoryProfile.Clone).
                : cached.Clone();

            bool measured = false;
            try
            {
                measured = modelPath is null
                    ? MeasureDeviceDefault(deviceId, modelsDirectory, profile, cancellationToken)
                    : await MeasureModelAsync(
                        deviceId,
                        modelsDirectory,
                        profile,
                        modelPath,
                        scale,
                        cancellationToken
                    );

                // Once the forced benchmark has actually run, the forced calibration is spent:
                // whether it produced a profile or not, every later call takes the normal path.
                _forcedRecalibrationDone = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The benchmark ran and threw, so the calibration is still spent. The failure is
                // remembered unconditionally: a forced attempt has to be as sticky as a normal one,
                // otherwise the next page falls straight through to a second benchmark.
                _forcedRecalibrationDone = true;
                logger.LogWarning(
                    ex,
                    "Device memory benchmark failed; using built-in coefficients"
                );
            }

            if (!measured)
            {
                // Nothing usable came back — an implausible reading, a model that cannot be probed,
                // or no calibration model at all. Remember it so every page does not pay the
                // benchmark again. A measurement that worked is deliberately not recorded here,
                // which is what stops a models directory the profile cannot be written back to from
                // discarding a measurement that did work.
                _unsupported.Add(attemptedKey);
                return cached;
            }

            return profile;
        }
        finally
        {
            asyncGate.Release();
        }
    }

    /// <summary>
    /// A profile with the device identity filled in but no measurement yet.
    /// </summary>
    private static DeviceMemoryProfile CreateProfileSkeleton(string fingerprint, int deviceId) =>
        new()
        {
            Fingerprint = fingerprint,
            Provider = ExecutionProvider.Unknown,
            DeviceName = ResolveDeviceName(deviceId),
            TotalDeviceMemoryBytes = ResolveTotalDeviceMemory(deviceId),
            CalibratedAtUtc = DateTimeOffset.UtcNow,
        };

    /// <summary>
    /// Measures the device-wide default with a small representative model. Reachable only from
    /// <see cref="GetOrCalibrateAsync"/> (the device-wide entry point); the production path —
    /// <see cref="GetOrCalibrateForModelAsync"/>, which the engine uses — measures the named model
    /// alone and never calls this, so a profile written in production carries only per-model entries
    /// and leaves the device-wide fields at their CLR defaults. That is why
    /// <see cref="DeviceMemoryProfile.ScaleFor"/> / <see cref="DeviceMemoryProfile.ReservationFor"/>
    /// require <see cref="DeviceMemoryProfile.DeviceWideMeasured"/> before trusting the device-wide
    /// halves.
    /// </summary>
    private bool MeasureDeviceDefault(
        int deviceId,
        string modelsDirectory,
        DeviceMemoryProfile profile,
        CancellationToken cancellationToken
    )
    {
        string? modelPath = SelectCalibrationModel(modelsDirectory, ConfiguredBudget(deviceId));
        if (modelPath is null)
        {
            logger.LogDebug(
                "No model small enough to benchmark device memory with; using built-in coefficients"
            );
            return false;
        }

        int scale = OnnxUpscaleEngine.InferScaleFromModelName(Path.GetFileName(modelPath));
        long budget = ConfiguredBudget(deviceId);

        ModelMemoryProfile? measured = RunBenchmark(
            deviceId,
            modelPath,
            scale,
            budget,
            cancellationToken
        );
        if (measured is null)
        {
            return false;
        }

        profile.Provider = ToProvider(sessionFactory.GetEffectiveBackend());
        profile.ActivationScale = measured.ActivationScale;
        profile.SessionReservationBytes = measured.SessionReservationBytes;
        profile.DeviceWideMeasured = true;
        profile.CalibratedAtUtc = measured.CalibratedAtUtc;
        profile.CalibratedWithModel = Path.GetFileName(modelPath);
        profile.MeasuredTiles = measured.MeasuredTiles;
        profile.MeasuredPeakBytes = measured.MeasuredPeakBytes;
        store.Save(modelsDirectory, profile);

        logger.LogInformation(
            "Calibrated device memory profile for {Device} on {Provider}: activation scale {Scale:F2}x, session reservation {Reservation} MB (measured at {Small}px and {Large}px tiles with {Model})",
            profile.DeviceName,
            profile.Provider,
            profile.ActivationScale,
            profile.SessionReservationBytes / 1048576,
            measured.MeasuredTiles[0],
            measured.MeasuredTiles[1],
            profile.CalibratedWithModel
        );
        return true;
    }

    /// <summary>
    /// Measures <paramref name="modelPath"/> on this device and records it on the profile, preferring a
    /// child process for the benchmark itself.
    /// <para>
    /// The benchmark's sessions leave device memory the provider never returns (measured at 3012 MB for
    /// the fp16 ESRGAN), and a child process takes it with it when it exits. In this process that memory
    /// is resident while the first page runs, and the plan — which is sized from the budget minus the
    /// session reservation, not minus this — then spends the safety margin on it. The child writes to
    /// the same store, so the measurement is adopted from there.
    /// </para>
    /// <para>
    /// A child that cannot run or that comes back without a measurement falls through to measuring here:
    /// the calibration must not be lost over an optimisation, and a host that cannot spawn itself (an
    /// unusual deployment, a sandbox) behaves exactly as it did before.
    /// </para>
    /// </summary>
    private async Task<bool> MeasureModelAsync(
        int deviceId,
        string modelsDirectory,
        DeviceMemoryProfile profile,
        string modelPath,
        int scale,
        CancellationToken cancellationToken
    )
    {
        if (await runner.RunAsync(config.Value, modelPath, scale, deviceId, cancellationToken))
        {
            string modelKey = DeviceMemoryProfile.ModelKey(modelPath, FileLength(modelPath));
            DeviceMemoryProfile? written = store.Load(modelsDirectory, profile.Fingerprint);
            if (
                written is not null
                && written.Models.TryGetValue(modelKey, out ModelMemoryProfile? entry)
                && entry is not null
            )
            {
                profile.Provider = written.Provider;
                // The entry belongs to the store's object, so this caller's copy takes a copy of it as
                // well: everything a profile is handed to may write to it (see DeviceMemoryProfile.Clone).
                profile.Models[modelKey] = entry.Clone();
                logger.LogInformation(
                    "Calibrated {Model} on {Device} in a child process ({Provider}): activation scale {Scale:F2}x (measured at {Small}px and {Large}px tiles)",
                    Path.GetFileName(modelPath),
                    profile.DeviceName,
                    profile.Provider,
                    entry.ActivationScale,
                    entry.MeasuredTiles.Length > 0 ? entry.MeasuredTiles[0] : 0,
                    entry.MeasuredTiles.Length > 1 ? entry.MeasuredTiles[1] : 0
                );
                return true;
            }

            logger.LogWarning(
                "The device memory benchmark child process reported success but left no measurement for {Model}; measuring in this process instead",
                Path.GetFileName(modelPath)
            );
        }

        return MeasureModel(
            deviceId,
            modelsDirectory,
            profile,
            modelPath,
            scale,
            cancellationToken
        );
    }

    /// <summary>
    /// Measures <paramref name="modelPath"/> on this device and records it on the profile.
    /// </summary>
    private bool MeasureModel(
        int deviceId,
        string modelsDirectory,
        DeviceMemoryProfile profile,
        string modelPath,
        int scale,
        CancellationToken cancellationToken
    )
    {
        long budget = ConfiguredBudget(deviceId);
        ModelMemoryProfile? measured = RunBenchmark(
            deviceId,
            modelPath,
            scale,
            budget,
            cancellationToken
        );
        if (measured is null)
        {
            return false;
        }

        profile.Provider = ToProvider(sessionFactory.GetEffectiveBackend());
        string modelKey = DeviceMemoryProfile.ModelKey(modelPath, FileLength(modelPath));
        CarryObservedPeaksOver(measured, profile.Models.GetValueOrDefault(modelKey));
        profile.Models[modelKey] = measured;
        store.Save(modelsDirectory, profile);

        logger.LogInformation(
            "Calibrated {Model} on {Device} ({Provider}): activation scale {Scale:F2}x (measured at {Small}px and {Large}px tiles)",
            Path.GetFileName(modelPath),
            profile.DeviceName,
            profile.Provider,
            measured.ActivationScale,
            measured.MeasuredTiles[0],
            measured.MeasuredTiles[1]
        );
        return true;
    }

    /// <summary>
    /// Carries what the engine measured about a model's real operating shapes onto the entry a
    /// re-measurement just produced. The freshly measured entry replaces the stored one, so without
    /// this a forced recalibration (or a bump of <see cref="CalibrationVersion"/>) would throw away
    /// the footprints measured at the shapes pages actually ran — and the next plan for those shapes
    /// would fall back to the extrapolation the measurement existed to replace.
    /// </summary>
    internal static void CarryObservedPeaksOver(
        ModelMemoryProfile measured,
        ModelMemoryProfile? previous
    )
    {
        if (previous is not null && previous.ObservedTilePeaks.Count > 0)
        {
            measured.ObservedTilePeaks = previous.ObservedTilePeaks;
        }
    }

    /// <summary>
    /// Identity of the measured configuration. The execution provider comes from the session factory
    /// (the single place that resolves it, honouring <see cref="UpscalerConfig.PreferredGpuBackend"/>,
    /// <inheritdoc />
    public bool? TryGetModelUsableVerdict(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale
    )
    {
        Dictionary<string, Dictionary<string, bool>> verdicts = ReadVerdicts(modelsDirectory);
        if (!verdicts.TryGetValue(BuildFingerprint(deviceId), out var forDevice))
        {
            return null;
        }

        return forDevice.TryGetValue(VerdictKey(modelPath, scale), out bool usable) ? usable : null;
    }

    /// <inheritdoc />
    public void SetModelUsableVerdict(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale,
        bool usable
    )
    {
        try
        {
            string path = VerdictPath(modelsDirectory);
            string fingerprint = BuildFingerprint(deviceId);
            Dictionary<string, Dictionary<string, bool>> verdicts = ReadVerdicts(modelsDirectory);

            if (!verdicts.TryGetValue(fingerprint, out var forDevice))
            {
                forDevice = new Dictionary<string, bool>(StringComparer.Ordinal);
                verdicts[fingerprint] = forDevice;
            }

            forDevice[VerdictKey(modelPath, scale)] = usable;

            string temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(verdicts, VerdictJson));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            // Not an error: the verdict is an optimisation, and the next process simply probes again.
            logger.LogDebug(
                ex,
                "Could not record the model probe verdict in {Directory}",
                modelsDirectory
            );
        }
    }

    /// <inheritdoc />
    public void RecordObservedTilePeak(
        int deviceId,
        string modelsDirectory,
        string modelPath,
        int scale,
        int paddedWidth,
        int paddedHeight,
        long bytes
    )
    {
        try
        {
            if (
                bytes <= 0
                || string.IsNullOrEmpty(modelsDirectory)
                || !Directory.Exists(modelsDirectory)
            )
            {
                return;
            }

            string fingerprint = BuildFingerprint(deviceId);
            if (fingerprint.Length == 0)
            {
                return;
            }

            DeviceMemoryProfile? loaded = store.Load(modelsDirectory, fingerprint);
            if (loaded is null)
            {
                return;
            }

            // A copy, for the same reason the calibration path takes one: this is about to write to the
            // profile, and the store's snapshot is what other pages are reading from while they plan
            // (see DeviceMemoryProfile.Clone).
            DeviceMemoryProfile profile = loaded.Clone();

            // Only ever into a measurement that already exists. Creating the model's entry here would
            // hand the planner a skeleton whose ActivationScale of 1.0 takes the place of the built-in
            // coefficient (DeviceMemoryProfile.ScaleFor returns any value inside the accepted range,
            // and 1.0 is one) for a model the calibrator never managed to measure. A model without an
            // entry keeps the analytic estimate, which is the correct fallback.
            string modelKey = DeviceMemoryProfile.ModelKey(modelPath, FileLength(modelPath));
            if (
                !profile.Models.TryGetValue(modelKey, out ModelMemoryProfile? entry)
                || entry is null
            )
            {
                return;
            }

            string shapeKey = DeviceMemoryProfile.ObservedShapeKey(
                scale,
                paddedWidth,
                paddedHeight
            );
            // Kept at its largest. The same shape re-measured in a later process starts from a
            // baseline taken after its session already existed (the probe creates it), so it comes out
            // a few tens of megabytes smaller — and a tile plan that moves between chapters for that
            // is the churn the shape gate and the budget discount exist to avoid.
            if (
                entry.ObservedTilePeaks.TryGetValue(shapeKey, out long previous)
                && previous >= bytes
            )
            {
                return;
            }

            entry.ObservedTilePeaks[shapeKey] = bytes;
            store.Save(modelsDirectory, profile);
        }
        catch (Exception ex)
        {
            // Not an error: the measurement is an optimisation for the next plan, and the analytic
            // estimate stays in place when it cannot be stored.
            logger.LogDebug(
                ex,
                "Could not record the observed tile footprint for {Model} in {Directory}",
                Path.GetFileName(modelPath),
                modelsDirectory
            );
        }
    }

    /// <summary>
    /// The file the probe verdicts live in, next to the device memory profile: one map of device
    /// fingerprint to <c>model|size|scale</c>, so a machine that swaps GPUs or runs two providers keeps
    /// every answer. The model's size is part of the key because a re-exported file can keep its name
    /// while its graph changes.
    /// </summary>
    internal const string VerdictFileName = "model-probe-verdicts.json";

    private static readonly JsonSerializerOptions VerdictJson = new() { WriteIndented = true };

    internal static string VerdictPath(string modelsDirectory) =>
        Path.Combine(modelsDirectory, VerdictFileName);

    private static string VerdictKey(string modelPath, int scale)
    {
        long size = 0;
        try
        {
            size = new FileInfo(modelPath).Length;
        }
        catch { }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Path.GetFileName(modelPath)}|{size}|{scale}"
        );
    }

    private static Dictionary<string, Dictionary<string, bool>> ReadVerdicts(string modelsDirectory)
    {
        try
        {
            string path = VerdictPath(modelsDirectory);
            if (!File.Exists(path))
            {
                return new Dictionary<string, Dictionary<string, bool>>(StringComparer.Ordinal);
            }

            return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, bool>>>(
                File.ReadAllText(path)
            ) ?? new Dictionary<string, Dictionary<string, bool>>(StringComparer.Ordinal);
        }
        catch (Exception)
        {
            // A corrupt or unreadable verdict file is not an error: the probe runs again.
            return new Dictionary<string, Dictionary<string, bool>>(StringComparer.Ordinal);
        }
    }

    /// <see cref="UpscalerConfig.UseCPU"/> and the device index), so a calibration is only ever
    /// reused for the provider that will actually run the model. The device is part of the key, so a
    /// second GPU, or the same GPU under CUDA instead of WebGPU, gets its own measurement.
    /// </summary>
    public string BuildFingerprint(int deviceId)
    {
        GpuBackend backend = sessionFactory.GetEffectiveBackend();
        string provider = backend.ToString().ToLowerInvariant();
        // The CUDA provider's NHWC preference changes the measured memory footprint (~30% lower
        // peaks on an RTX 5070 Ti) and the decoded pixels (PSNR ~47 dB), so a calibration or
        // observed-peak verdict recorded under one value must not be reused for the other.
        string cudaPreferNhwc = config.Value.CudaPreferNhwc ? "1" : "0";

        string deviceName = "unknown";
        long totalBytes = 0;
        try
        {
            if (
                VulkanMemoryProvider.IsAvailable
                && VulkanMemoryProvider.DeviceCount > deviceId
                && VulkanMemoryProvider.QueryDevice(deviceId) is VulkanGpuMemory vk
            )
            {
                deviceName = vk.DeviceName;
                totalBytes = vk.TotalVramBytes;
            }

            if (totalBytes == 0)
            {
                var (total, _, _) = OnnxTiler.GetGpuVramInfo(deviceId);
                totalBytes = total;
            }
        }
        catch
        {
            // A fingerprint with unknown device details still works, it just matches less often
        }

        string runtimeVersion = typeof(Microsoft.ML.OnnxRuntime.InferenceSession)
            .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            ?? "0";
        // Trim the source-hash suffix MSBuild appends to informational versions
        int plus = runtimeVersion.IndexOf('+', StringComparison.Ordinal);
        if (plus > 0)
        {
            runtimeVersion = runtimeVersion[..plus];
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{provider}|{deviceId}|{deviceName}|{totalBytes}|{runtimeVersion}|prefer_nhwc={cudaPreferNhwc}|v{CalibrationVersion}"
        );
    }

    /// <summary>
    /// Fits <c>peak(n) = reservation + scale · analytic · n²</c> for one model from two tile sizes,
    /// or null when the measurement is unusable.
    /// </summary>
    private ModelMemoryProfile? RunBenchmark(
        int deviceId,
        string modelPath,
        int scale,
        long budget,
        CancellationToken cancellationToken
    )
    {
        // The gate is static, so it serialises benchmarks against each other across the whole process:
        // a device-wide measurement and a per-model one, or two calibrators in one process, cannot
        // interleave their tiles. It does NOT exclude a concurrent real upscale — the engine never
        // takes this lock. What keeps such an upscale from evicting or invalidating the session
        // mid-measurement is the inference scope MeasurePoint holds and the session factory's scope
        // guarantees, not the gate.
        lock (BenchmarkGate)
        {
            long fileBytes = FileLength(modelPath);
            OnnxTiler.ActivationCoefficients analytic = OnnxTiler.ActivationCoefficients.For(
                modelPath,
                fileBytes
            );

            bool isFp16;
            try
            {
                isFp16 = IsFp16Model(modelPath);
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "Could not read the input type of {Model} to benchmark it",
                    Path.GetFileName(modelPath)
                );
                return null;
            }

            int large = ChooseLargeTile(scale, isFp16, analytic, budget);
            int small = Math.Max(96, (large / 3 / 64) * 64);
            if (small >= large)
            {
                return null;
            }

            // The caller's cancellation is honoured at the measure-point boundaries: a cancelled task
            // must not pay for another full benchmark inference. A native Run already under way cannot
            // be cancelled, so the token is checked before each point rather than during one.
            cancellationToken.ThrowIfCancellationRequested();
            long? measuredSmall = MeasureRepeated(
                deviceId,
                modelPath,
                small,
                scale,
                cancellationToken
            );
            cancellationToken.ThrowIfCancellationRequested();
            long? measuredLarge = measuredSmall is null
                ? null
                : MeasureRepeated(deviceId, modelPath, large, scale, cancellationToken);
            if (measuredSmall is not { } growthSmall || measuredLarge is not { } growthLarge)
            {
                return null;
            }

            double analyticBytesPerPixel = analytic.BytesPerPixel(scale, isFp16);
            double bytesPerPixel =
                (growthLarge - growthSmall) / (double)((long)large * large - (long)small * small);
            double activationScale =
                analyticBytesPerPixel > 0 ? bytesPerPixel / analyticBytesPerPixel : 1.0;

            // Sanity: a factor far outside the plausible range means the measurement was distorted
            // (another process on the device, driver eviction, ...). Keep built-ins.
            if (activationScale is < 0.2 or > 12.0)
            {
                logger.LogWarning(
                    "Device memory benchmark for {Model} produced an implausible result (activationScale={Scale:F2}); keeping built-in coefficients",
                    Path.GetFileName(modelPath),
                    activationScale
                );
                return null;
            }

            // The two measured growths include the model weights and the session's own arena; the
            // fit separates them. The reservation is what the planner needs *besides* the weights it
            // adds itself, so the weights come off here rather than being counted twice.
            long weights = OnnxTiler.EstimateModelBytes(modelPath, fileBytes);
            long reservation = Math.Max(
                0,
                growthLarge - (long)(bytesPerPixel * large * large) - weights
            );
            if (reservation > 8L * 1024 * 1024 * 1024)
            {
                reservation = 0;
            }

            return new ModelMemoryProfile
            {
                ActivationScale = activationScale,
                SessionReservationBytes = reservation,
                MeasuredTiles = [small, large],
                MeasuredPeakBytes = [growthSmall, growthLarge],
                CalibratedAtUtc = DateTimeOffset.UtcNow,
            };
        }
    }

    private bool IsFp16Model(string modelPath)
    {
        using (sessionFactory.EnterInferenceScope())
        {
            InferenceSession session = sessionFactory.GetOrCreateSession(modelPath);
            return session.InputMetadata.TryGetValue("input", out var meta)
                && meta.ElementType == typeof(Float16);
        }
    }

    /// <summary>
    /// How far apart two measurements of the same tile may be and still count as the same
    /// measurement.
    /// <para>
    /// The sampler polls once a millisecond and catches up for 20 ms after the inference returns, so
    /// a spike that rises and falls inside one poll interval can be caught in one repetition and
    /// missed in the next, and an execution provider's arenas settle a few tens of megabytes apart
    /// for an identical shape. The 128 MiB floor covers that at the small tile, where the relative
    /// term is negligible; 15% covers it at the large one. A figure that changed accounting basis
    /// does not come near either: the card-wide number includes at least the desktop's own
    /// allocations, so two repetitions differ by the hundreds of megabytes to gigabytes the
    /// affected host reported.
    /// </para>
    /// </summary>
    private const long RepeatNoiseFloorBytes = 128L * 1024 * 1024;

    private const double RepeatNoiseFraction = 0.15;

    private static long RepeatTolerance(long larger) =>
        Math.Max(RepeatNoiseFloorBytes, (long)(larger * RepeatNoiseFraction));

    /// <summary>
    /// Measures one tile size twice and returns their mean, or null when the two do not agree.
    /// <para>
    /// The fit differences two tile sizes, so a constant external occupancy — another tenant on the
    /// card, a compositor — cancels out of it. One that does not hold still does not cancel, and the
    /// two figures in a point come from separate reads of a shared device that can land on different
    /// accounting bases: this process's own heap usage versus the whole card's occupancy, a jump of
    /// 128 KB to 4.27 GB between two reads milliseconds apart on an RTX 5070 Ti. Repeats of one tile
    /// are structurally identical — same session, same shape, same reset before it — so a spread
    /// beyond sampling noise means the growth was differenced against a figure that is not this
    /// process's own. The band cannot catch that: what such a point fabricates is exactly the kind of
    /// value the band is calibrated for (the recorded failure fitted to a plausible 1.47).
    /// </para>
    /// </summary>
    private long? MeasureRepeated(
        int deviceId,
        string modelPath,
        int n,
        int scale,
        CancellationToken cancellationToken
    )
    {
        long first = MeasurePoint(deviceId, modelPath, n, scale);
        cancellationToken.ThrowIfCancellationRequested();
        long second = MeasurePoint(deviceId, modelPath, n, scale);

        long larger = Math.Max(first, second);
        long spread = Math.Abs(first - second);
        if (spread > RepeatTolerance(larger))
        {
            logger.LogWarning(
                "Device memory benchmark at {Tile}px did not reproduce: {First} MB then {Second} MB, {Spread} MB apart; keeping built-in coefficients",
                n,
                first / 1048576,
                second / 1048576,
                spread / 1048576
            );
            return null;
        }

        // The mean of two agreeing readings: the sampler's spread is one-sided (it reports a peak it
        // managed to observe), so neither repetition is the more truthful one.
        return (first + second) / 2;
    }

    /// <summary>
    /// Runs one inference on an n×n tile through the engine's real tiling path and returns the
    /// device-memory growth over the pre-session baseline.
    /// <para>
    /// Each point gets its own freshly created session. The WebGPU EP caches its buffers per tensor
    /// shape and exposes no way to release them, so two sizes measured in one session make the
    /// larger reading include the smaller one's cached buffers: on an RX 9070 XT that inflated the
    /// fitted slope from 19 140 to 21 465 B/px (+12%), and the tile plan with it. The cached session
    /// is released synchronously (not retired) so the next baseline is read with the previous
    /// session genuinely gone.
    /// </para>
    /// </summary>
    private long MeasurePoint(int deviceId, string modelPath, int n, int scale)
    {
        sessionFactory.ReleaseCachedSessions();
        GC.Collect();
        GC.WaitForPendingFinalizers();

        long baseline = sampler.Read(deviceId);

        long peak;
        try
        {
            using (sessionFactory.EnterInferenceScope())
            {
                InferenceSession session = sessionFactory.GetOrCreateSession(modelPath);
                peak = MeasureTile(session, deviceId, n, scale);
            }
        }
        finally
        {
            // A benchmark that threw left its freshly created session cached: nothing released it
            // on the throw path, so the one-shot bookkeeping around it saw its memory resident
            // and the next page's planning started from a polluted cache.
            sessionFactory.ReleaseCachedSessions();
        }

        return Math.Max(0, peak - baseline);
    }

    /// <summary>
    /// Runs one inference on an n×n tile through the engine's real tiling path and returns the peak
    /// device memory observed while it ran.
    /// </summary>
    private long MeasureTile(
        Microsoft.ML.OnnxRuntime.InferenceSession session,
        int deviceId,
        int n,
        int scale
    )
    {
        byte[] input = new byte[n * n * 3];
        Random.Shared.NextBytes(input);
        return sampler.Measure(deviceId, () =>
            OnnxTiler.UpscaleTile(input, n, n, scale, session, default, targetW: n, targetH: n)
        );
    }

    private static long FileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// The same budget the engine plans tiles against: the operator's override when one is set,
    /// otherwise the driver's number with the configured margin and exclusivity threshold. Benchmarking
    /// against the bare driver budget meant a deliberately small <c>MemoryBudgetBytes</c> was ignored
    /// while the benchmark chose its tile sizes, so it could measure — and then store — tiles the
    /// planner would never allow, on a device the operator had capped.
    /// </summary>
    private long ConfiguredBudget(int deviceId)
    {
        UpscalerConfig current = config.Value;
        return current.ResolvedMemoryBudgetBytes > 0
            ? current.ResolvedMemoryBudgetBytes
            : OnnxTiler.GetAvailableVramBudget(
                deviceId,
                current.VramUtilizationFraction,
                current.ResolvedVramSafetyMarginBytes,
                current.ResolvedVramExclusiveThresholdBytes
            );
    }

    /// <summary>
    /// Picks a model to calibrate with: a small ESRGAN is preferred because it is fast, it ships in
    /// every model set, and calibrating the cheapest family is the conservative choice.
    /// </summary>
    private static string? SelectCalibrationModel(string modelsDirectory, long budget)
    {
        List<string> candidates = Directory
            .GetFiles(modelsDirectory, "*.onnx")
            .Where(f =>
                !Path.GetFileName(f).Contains("page_break", StringComparison.OrdinalIgnoreCase)
            )
            .OrderBy(f => new FileInfo(f).Length)
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        string? model = candidates.FirstOrDefault(f =>
        {
            string name = Path.GetFileName(f);
            return name.Contains("ESRGAN", StringComparison.OrdinalIgnoreCase)
                && name.Contains("MangaJaNai", StringComparison.OrdinalIgnoreCase);
        }) ?? candidates[0];

        // A calibration model that does not even fit the largest benchmark tile tells us nothing.
        long fileBytes = new FileInfo(model).Length;
        int scale = OnnxUpscaleEngine.InferScaleFromModelName(Path.GetFileName(model));
        OnnxTiler.ActivationCoefficients analytic = OnnxTiler.ActivationCoefficients.For(
            model,
            fileBytes
        );
        int maxTile = (int)
            Math.Sqrt(Math.Max(1.0, budget * 0.25 / analytic.BytesPerPixel(scale, true)));
        return maxTile >= 128 ? model : null;
    }

    /// <summary>
    /// The larger of the two benchmark tile sizes: large enough that the per-pixel term dominates
    /// the measurement noise, small enough (a fraction of the budget) that the benchmark itself
    /// cannot exhaust the device. Pushed as high as that allows, because the linear model is
    /// extrapolated up to the real operating tiles.
    /// </summary>
    private static int ChooseLargeTile(
        int scale,
        bool isFp16,
        OnnxTiler.ActivationCoefficients analytic,
        long budget
    )
    {
        double allowance = Math.Max(64L * 1024 * 1024, budget * 0.3);
        int tile = (int)Math.Sqrt(allowance / analytic.BytesPerPixel(scale, isFp16));
        tile = (tile / 64) * 64;
        return Math.Clamp(tile, 128, 640);
    }

    private static ExecutionProvider ToProvider(GpuBackend backend) =>
        backend switch
        {
            GpuBackend.WebGPU => ExecutionProvider.WebGpu,
            GpuBackend.CUDA => ExecutionProvider.Cuda,
            GpuBackend.DirectML => ExecutionProvider.DirectML,
            GpuBackend.OpenVINO => ExecutionProvider.OpenVino,
            GpuBackend.MIGraphX => ExecutionProvider.MIGraphX,
            GpuBackend.CPU => ExecutionProvider.Cpu,
            _ => ExecutionProvider.Unknown,
        };

    private static string ResolveDeviceName(int deviceId)
    {
        try
        {
            if (
                VulkanMemoryProvider.IsAvailable
                && VulkanMemoryProvider.DeviceCount > deviceId
                && VulkanMemoryProvider.QueryDevice(deviceId) is VulkanGpuMemory vk
                && !string.IsNullOrWhiteSpace(vk.DeviceName)
            )
            {
                return vk.DeviceName;
            }
        }
        catch
        {
            // fall through to a generic name
        }

        return $"device-{deviceId}";
    }

    private static long ResolveTotalDeviceMemory(int deviceId)
    {
        try
        {
            if (
                VulkanMemoryProvider.IsAvailable
                && VulkanMemoryProvider.DeviceCount > deviceId
                && VulkanMemoryProvider.QueryDevice(deviceId) is VulkanGpuMemory vk
                && vk.TotalVramBytes > 0
            )
            {
                return vk.TotalVramBytes;
            }

            var (total, _, _) = OnnxTiler.GetGpuVramInfo(deviceId);
            return total;
        }
        catch
        {
            return 0;
        }
    }
}

/// <summary>
/// The two device-memory figures one benchmark point is differenced from: the usage before the tile
/// ran, and the peak while it did.
/// <para>
/// A seam rather than a detail of this file, because the figure belongs to the whole card: every
/// tenant on it, and the accounting basis the figure is read on, can move it between two reads. A
/// test that cannot script that sequence cannot exercise the check that exists to reject it, and the
/// check is the difference between storing a measurement and storing a fabrication.
/// </para>
/// </summary>
public interface IDeviceMemorySampler
{
    /// <summary>Device memory in use now, in bytes.</summary>
    long Read(int deviceId);

    /// <summary>Peak device memory in use while <paramref name="action"/> ran, in bytes.</summary>
    long Measure(int deviceId, Action action);
}

/// <summary>
/// Samples device memory on a background thread while an action runs and reports the peak. The
/// sampling interval is coarse enough that the device probe behind each reading stays a small
/// fraction of the measurement it feeds, and fine enough to catch the allocation peak of a
/// benchmark point that runs for hundreds of milliseconds.
/// </summary>
internal sealed class DeviceMemorySampler : IDeviceMemorySampler
{
    public static readonly DeviceMemorySampler Instance = new();

    /// <summary>
    /// How long the sampling loop waits between readings. The previous ~1 ms interval made the
    /// probe — an <c>nvidia-smi</c> subprocess, 1.3–1.7 s per call on the measured host — the
    /// dominant cost of the measurement it was feeding. A 20 ms grid still resolves the peak of a
    /// benchmark point that runs for hundreds of milliseconds, and the NVML-backed probe it now
    /// triggers is cheap enough that the grid is about catching peaks, not about saving calls.
    /// </summary>
    internal const int SamplingIntervalMs = 20;

    private readonly Func<int, long> _read;
    private readonly Action<int> _sleep;

    internal DeviceMemorySampler()
        : this(
            static deviceId =>
            {
                // VRAM + GTT. A card that spills keeps part of the footprint in shared memory, and the engine's
                // own recovery watches GTT growth for exactly that reason. Measuring VRAM alone would read a
                // too-small footprint on a spilling card, fit bytes-per-pixel below the truth from it, and let
                // the planner pick a larger tile than the device can really hold. On a card that does not spill
                // GTT stays near zero, so the sum changes nothing there.
                var (vram, gtt) = OnnxTiler.GetGpuMemoryUsage(deviceId);
                return vram + gtt;
            },
            Thread.Sleep
        ) { }

    /// <summary>
    /// Test seam: replaces the device reader and the loop's sleep so the sampling interval can be
    /// pinned without a device and without real-time waits.
    /// </summary>
    internal DeviceMemorySampler(Func<int, long> read, Action<int> sleep)
    {
        _read = read;
        _sleep = sleep;
    }

    public long Read(int deviceId) => _read(deviceId);

    public long Measure(int deviceId, Action action)
    {
        long before = Read(deviceId);
        using var cts = new CancellationTokenSource();
        long peak = before;
        Task sampler = Task.Run(
            () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    long value = Read(deviceId);
                    if (value > Volatile.Read(ref peak))
                    {
                        Volatile.Write(ref peak, value);
                    }
                    _sleep(SamplingIntervalMs);
                }
            },
            cts.Token
        );

        try
        {
            action();
            // Peak readings lag the actual allocation, so let the sampler catch up before reading
            _sleep(SamplingIntervalMs);
        }
        finally
        {
            cts.Cancel();
            try
            {
                sampler.Wait(TimeSpan.FromMilliseconds(100));
            }
            catch
            {
                // best effort
            }
        }

        return Math.Max(Volatile.Read(ref peak), Read(deviceId));
    }
}
