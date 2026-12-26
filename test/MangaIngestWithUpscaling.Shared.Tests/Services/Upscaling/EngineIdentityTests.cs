using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Analysis;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

[Collection("SplitDetectionLayout")]
public class EngineIdentityTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_IsStableForTheSameConfig()
    {
        UpscalerConfig config = Config();

        Assert.Equal(EngineIdentity.ForUpscaler(config), EngineIdentity.ForUpscaler(config));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_ChangesWithTheArchitecturePreferenceOrder()
    {
        // The order decides which weights run for a page, and it is worker-local configuration that
        // does not travel in the job request. Not hashing it let two workers with the same models
        // produce different pixels under one identity — which is exactly what the server would then
        // assemble a chapter from.
        UpscalerConfig baseline = Config();
        UpscalerConfig promoted = Config();
        promoted.PreferredModelArchitectures = "FDAT_XL,FDAT_M";

        Assert.NotEqual(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(promoted));

        // An equivalent spelling is the same engine: the resolved order is hashed, not the raw string.
        UpscalerConfig spelled = Config();
        spelled.PreferredModelArchitectures = "fdat_xl, FdatM";

        Assert.Equal(EngineIdentity.ForUpscaler(promoted), EngineIdentity.ForUpscaler(spelled));

        // And the default is the built-in order, so leaving it unset keeps an unchanged identity.
        UpscalerConfig explicitDefault = Config();
        explicitDefault.PreferredModelArchitectures = "FDAT_M,ESRGAN,SPAN,FDAT_XL,DAT2,HAT_L";

        Assert.Equal(
            EngineIdentity.ForUpscaler(baseline),
            EngineIdentity.ForUpscaler(explicitDefault)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_ChangesWithCudaPreferNhwc()
    {
        // The CUDA provider's NHWC preference is a real numerical change (measured PSNR ~47 dB
        // against prefer_nhwc=0) and lowers VRAM, so two workers differing in it must not share an
        // engine identity and mix pages of the same chapter.
        UpscalerConfig defaultNhwc = Config();
        UpscalerConfig disabled = Config();
        disabled.CudaPreferNhwc = false;

        Assert.NotEqual(
            EngineIdentity.ForUpscaler(defaultNhwc, GpuBackend.CUDA),
            EngineIdentity.ForUpscaler(disabled, GpuBackend.CUDA)
        );
        // The setting is part of the material even when the backend is unresolved, and each value is
        // stable for the same config.
        Assert.NotEqual(
            EngineIdentity.ForUpscaler(defaultNhwc),
            EngineIdentity.ForUpscaler(disabled)
        );
        Assert.Equal(
            EngineIdentity.ForUpscaler(disabled, GpuBackend.CUDA),
            EngineIdentity.ForUpscaler(disabled, GpuBackend.CUDA)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_ChangesWithTheAvifEncoderAndGpuChroma()
    {
        // The encoder path (NetVips on CPU vs the GPU av1gpu encoder) and the GPU chroma
        // subsampling both change the encoded AVIF bytes, and they are worker-local settings not
        // in the job request, so two workers differing in either must not share an identity.
        UpscalerConfig baseline = Config();
        UpscalerConfig explicitAuto = Config();
        explicitAuto.AvifEncoder = AvifEncoder.Auto;
        explicitAuto.AvifGpuChroma = AvifGpuChroma.Auto;
        Assert.Equal(
            EngineIdentity.ForUpscaler(baseline),
            EngineIdentity.ForUpscaler(explicitAuto)
        );
        Assert.Equal(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(baseline));

        UpscalerConfig netVips = Config();
        netVips.AvifEncoder = AvifEncoder.NetVips;
        UpscalerConfig av1Gpu = Config();
        av1Gpu.AvifEncoder = AvifEncoder.Av1Gpu;
        Assert.NotEqual(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(netVips));
        Assert.NotEqual(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(av1Gpu));
        Assert.NotEqual(EngineIdentity.ForUpscaler(netVips), EngineIdentity.ForUpscaler(av1Gpu));

        UpscalerConfig yuv420 = Config();
        yuv420.AvifGpuChroma = AvifGpuChroma.Yuv420;
        UpscalerConfig yuv444 = Config();
        yuv444.AvifGpuChroma = AvifGpuChroma.Yuv444;
        Assert.NotEqual(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(yuv420));
        Assert.NotEqual(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(yuv444));
        Assert.NotEqual(EngineIdentity.ForUpscaler(yuv420), EngineIdentity.ForUpscaler(yuv444));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_HashesTheTilePlanConfiguration()
    {
        // A manual TileSize decides the grid and overlapping tiles are half-sine blended, so two
        // workers with the same models but different tile plans blend different seams into the
        // same page — the same seam the architecture order is hashed for. The explicit
        // MemoryBudgetBytes is hashed for the same reason when it is set; the measured budget
        // deliberately is not (it varies between machines and moments, so hashing it would make
        // two identical workers discard each other's spool on every measurement), which is what
        // the stable "auto" token below pins.
        UpscalerConfig baseline = Config();
        UpscalerConfig manualTile = Config();
        manualTile.TileSize = 512;

        Assert.NotEqual(
            EngineIdentity.ForUpscaler(baseline),
            EngineIdentity.ForUpscaler(manualTile)
        );

        UpscalerConfig explicitBudget = Config();
        explicitBudget.MemoryBudgetBytes = "4GiB";

        Assert.NotEqual(
            EngineIdentity.ForUpscaler(baseline),
            EngineIdentity.ForUpscaler(explicitBudget)
        );

        // The resolved budget is hashed, not its spelling: two spellings of the same byte count
        // are the same engine, exactly like the equivalent architecture-order spelling.
        UpscalerConfig budgetSpelledDifferently = Config();
        budgetSpelledDifferently.MemoryBudgetBytes = "4096MiB";

        Assert.Equal(
            EngineIdentity.ForUpscaler(explicitBudget),
            EngineIdentity.ForUpscaler(budgetSpelledDifferently)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RuntimeVersion_FingerprintsTheDeployedNativeLibrary()
    {
        // The build's OnnxRuntimeFlavor swaps the native library while the managed assemblies'
        // versions stay, so the flavor is only distinguished by fingerprinting the deployed file
        // itself. The test deployment carries a real native library, so the third segment exists
        // and is not the "missing" placeholder; it is stable within a process, so an identity
        // computed twice agrees.
        string runtime = EngineIdentity.RuntimeVersion();

        Assert.Equal(3, runtime.Split('+').Length);
        Assert.DoesNotContain("missing", runtime, StringComparison.Ordinal);
        Assert.Equal(runtime, EngineIdentity.RuntimeVersion());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_IgnoresPreprocessingBecauseTheServerOwnsIt()
    {
        // The server owns preprocessing and folds the effective options into the content identity, so
        // the worker's engine identity must not vary with its local preprocessing config: otherwise a
        // server-side change would go unnoticed, and a differing local config would needlessly reject
        // a spool on a hand-off.
        UpscalerConfig baseline = Config();
        UpscalerConfig changed = Config();
        changed.EnableSmartDownscale = false;
        changed.MaxDimensionBeforeUpscaling = 1600;
        changed.ImageFormatConversionRules =
        [
            new ImageFormatConversionRule { FromFormat = ".png", ToFormat = ".webp" },
        ];

        Assert.Equal(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(changed));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_ChangesWhenAModelFileChanges()
    {
        string directory = Directory.CreateTempSubdirectory("engine_models").FullName;
        try
        {
            string model = Path.Combine(directory, "model.onnx");
            File.WriteAllBytes(model, new byte[] { 1, 2, 3 });
            UpscalerConfig config = Config();
            config.ModelsDirectory = directory;
            string before = EngineIdentity.ForUpscaler(config);

            File.WriteAllBytes(model, new byte[] { 1, 2, 3, 4, 5 });
            File.SetLastWriteTimeUtc(model, DateTime.UtcNow.AddSeconds(5));
            string after = EngineIdentity.ForUpscaler(config);

            Assert.NotEqual(before, after);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ForUpscaler_IgnoresTheCalibrationProfileAndDownloadMarkers()
    {
        // The models directory also carries state that has nothing to do with the weights: the
        // per-device calibration profile, written the first time a device is calibrated, and a
        // .verified_* marker per downloaded package. Neither may enter the identity, or two workers
        // with byte-identical models land on different identities and discard each other's spool.
        string directory = Directory.CreateTempSubdirectory("engine_models").FullName;
        try
        {
            UpscalerConfig config = Config();
            config.ModelsDirectory = directory;
            string before = EngineIdentity.ForUpscaler(config);

            File.WriteAllText(
                Path.Combine(directory, DeviceMemoryProfileStore.FileName),
                """{"activationScale": 1.5}"""
            );
            File.WriteAllText(
                Path.Combine(directory, $".verified_{new string('a', 64)}"),
                new string('a', 64)
            );
            string after = EngineIdentity.ForUpscaler(config);

            Assert.Equal(before, after);

            // The weights themselves still count, so the filter is not just hiding everything.
            File.WriteAllBytes(Path.Combine(directory, "model.onnx"), new byte[] { 1, 2, 3 });
            Assert.NotEqual(before, EngineIdentity.ForUpscaler(config));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_DistinguishesBackendsButNotDeviceIndex()
    {
        // The accelerator backend is part of the identity: a CUDA and a ROCm run can produce different
        // pixels (different kernels/precision), so they must never mix. The device index within a
        // backend is not hashed, so a same-backend hand-off keeps the spool.
        UpscalerConfig cuda = Config();
        UpscalerConfig cudaOtherDevice = Config();
        cudaOtherDevice.SelectedDeviceIndex = 3;
        UpscalerConfig webgpu = Config();
        webgpu.PreferredGpuBackend = GpuBackend.WebGPU;
        webgpu.SelectedDeviceIndex = 3;

        Assert.Equal(EngineIdentity.ForUpscaler(cuda), EngineIdentity.ForUpscaler(cudaOtherDevice));
        Assert.NotEqual(EngineIdentity.ForUpscaler(cuda), EngineIdentity.ForUpscaler(webgpu));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_DistinguishesCpuFromGpu()
    {
        // Device 0 is the CPU switch (the worker maps UseCPU to SelectedDeviceIndex = 0), so a CPU
        // run must not hash the same as a GPU run — otherwise CPU and GPU pages could mix.
        UpscalerConfig gpu = Config();
        gpu.SelectedDeviceIndex = 1;
        UpscalerConfig cpuViaIndex = Config();
        cpuViaIndex.SelectedDeviceIndex = 0;
        UpscalerConfig cpuViaFlag = Config();
        cpuViaFlag.SelectedDeviceIndex = 1;
        cpuViaFlag.UseCPU = true;

        Assert.NotEqual(EngineIdentity.ForUpscaler(gpu), EngineIdentity.ForUpscaler(cpuViaIndex));
        Assert.NotEqual(EngineIdentity.ForUpscaler(gpu), EngineIdentity.ForUpscaler(cpuViaFlag));
        // Both CPU spellings must agree.
        Assert.Equal(
            EngineIdentity.ForUpscaler(cpuViaIndex),
            EngineIdentity.ForUpscaler(cpuViaFlag)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_TreatsEveryNonPositiveDeviceIndexAsCpu()
    {
        // OnnxSessionFactory.ShouldUseCpuProvider and UpscalerConfig.ResolveUseFp16 both resolve
        // SelectedDeviceIndex <= 0 to CPU, so a negative index and 0 run the same way and must hash
        // the same. A bare `== 0` test made them differ, so two CPU workers discarded each other's
        // spool.
        UpscalerConfig zero = Config();
        zero.SelectedDeviceIndex = 0;
        UpscalerConfig negative = Config();
        negative.SelectedDeviceIndex = -1;
        UpscalerConfig flag = Config();
        flag.SelectedDeviceIndex = 1;
        flag.UseCPU = true;

        Assert.Equal(EngineIdentity.ForUpscaler(zero), EngineIdentity.ForUpscaler(negative));
        Assert.Equal(EngineIdentity.ForUpscaler(zero), EngineIdentity.ForUpscaler(flag));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_DistinguishesASameSizeFineTune()
    {
        // The fingerprint is relative path + size + a content prefix, so two models of the same size
        // but different bytes must not hash the same (a same-size fine-tune). A path+size-only
        // regression would pass this only if the prefix hash were dropped.
        string first = Directory.CreateTempSubdirectory("engine_models_a").FullName;
        string second = Directory.CreateTempSubdirectory("engine_models_b").FullName;
        try
        {
            byte[] a = new byte[256];
            byte[] b = new byte[256];
            a[0] = 1;
            b[0] = 2;
            File.WriteAllBytes(Path.Combine(first, "model.onnx"), a);
            File.WriteAllBytes(Path.Combine(second, "model.onnx"), b);

            UpscalerConfig firstConfig = Config();
            firstConfig.ModelsDirectory = first;
            UpscalerConfig secondConfig = Config();
            secondConfig.ModelsDirectory = second;

            Assert.NotEqual(
                EngineIdentity.ForUpscaler(firstConfig),
                EngineIdentity.ForUpscaler(secondConfig)
            );
        }
        finally
        {
            Directory.Delete(first, true);
            Directory.Delete(second, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_DistinguishesASameSizeFineTunePastTheFirstWindow()
    {
        // The sample covers the head, middle and tail, so a same-size file that diverges only past the
        // first 64 KiB window is still distinguished.
        string first = Directory.CreateTempSubdirectory("engine_models_head").FullName;
        string second = Directory.CreateTempSubdirectory("engine_models_tail").FullName;
        try
        {
            const int size = 512 * 1024;
            byte[] a = new byte[size];
            byte[] b = new byte[size];
            a[size - 1] = 1;
            b[size - 1] = 2;
            File.WriteAllBytes(Path.Combine(first, "model.onnx"), a);
            File.WriteAllBytes(Path.Combine(second, "model.onnx"), b);

            UpscalerConfig firstConfig = Config();
            firstConfig.ModelsDirectory = first;
            UpscalerConfig secondConfig = Config();
            secondConfig.ModelsDirectory = second;

            Assert.NotEqual(
                EngineIdentity.ForUpscaler(firstConfig),
                EngineIdentity.ForUpscaler(secondConfig)
            );
        }
        finally
        {
            Directory.Delete(first, true);
            Directory.Delete(second, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_DistinguishesASameSizeFineTuneInTheTailOfA64To128KiBFile()
    {
        // A file between one and two 64 KiB windows used to sample only the head and middle, so a
        // fine-tune differing solely in its tail hashed identically. The tail is now sampled whenever
        // the file is longer than one window.
        string first = Directory.CreateTempSubdirectory("engine_models_smalltail_a").FullName;
        string second = Directory.CreateTempSubdirectory("engine_models_smalltail_b").FullName;
        try
        {
            const int size = 96 * 1024;
            byte[] a = new byte[size];
            byte[] b = new byte[size];
            a[size - 1] = 1;
            b[size - 1] = 2;
            File.WriteAllBytes(Path.Combine(first, "model.onnx"), a);
            File.WriteAllBytes(Path.Combine(second, "model.onnx"), b);

            UpscalerConfig firstConfig = Config();
            firstConfig.ModelsDirectory = first;
            UpscalerConfig secondConfig = Config();
            secondConfig.ModelsDirectory = second;

            Assert.NotEqual(
                EngineIdentity.ForUpscaler(firstConfig),
                EngineIdentity.ForUpscaler(secondConfig)
            );
        }
        finally
        {
            Directory.Delete(first, true);
            Directory.Delete(second, true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_IgnoresAllPreprocessingKnobs()
    {
        // Preprocessing is server-owned (see ForUpscaler_IgnoresPreprocessingBecauseTheServerOwnsIt),
        // so no local preprocessing setting affects the engine identity.
        UpscalerConfig baseline = Config();
        UpscalerConfig changed = Config();
        changed.MaxDimensionBeforeUpscaling = 1600;
        changed.EnableSmartDownscale = true;
        changed.SmartDownscaleThreshold = 99.0;
        changed.SmartDownscaleFactor = 0.5;
        // The grayscale deadband is preprocessing too: the server folds it into the page
        // fingerprint (the content identity), never into the engine identity.
        changed.GrayscaleDetectionThreshold = 0;

        Assert.Equal(EngineIdentity.ForUpscaler(baseline), EngineIdentity.ForUpscaler(changed));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_HashesTheResolvedBackendNotTheAutoPreference()
    {
        // The preference defaults to Auto, so two default deployments on different hardware would
        // share an identity unless the resolved backend is hashed. The provider passes the value the
        // ONNX session factory actually resolved.
        UpscalerConfig config = Config();
        Assert.Equal(GpuBackend.Auto, config.PreferredGpuBackend);

        Assert.NotEqual(
            EngineIdentity.ForUpscaler(config, GpuBackend.CUDA),
            EngineIdentity.ForUpscaler(config, GpuBackend.WebGPU)
        );

        // Falls back to the preference when the environment is not prepared yet (tests, first start).
        Assert.Equal(
            EngineIdentity.ForUpscaler(config),
            EngineIdentity.ForUpscaler(config, GpuBackend.Auto)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_UsesTheResolvedBackendsFp16AnswerNotTheAutoPreference()
    {
        // Auto is only a preference, so the FP16 probe must answer for the backend actually in use,
        // exactly as the model set is chosen from that same resolved backend. The CPU and a
        // non-WebGPU accelerator have a fixed answer (false and true), so an identity that hashed the
        // Auto preference would use one probe answer for both and could not match both explicit
        // settings at once.
        UpscalerConfig autoPreference = Config();
        Assert.Equal(GpuBackend.Auto, autoPreference.PreferredGpuBackend);

        UpscalerConfig explicitFp16 = Config();
        explicitFp16.UseFp16 = true;
        UpscalerConfig explicitFp32 = Config();
        explicitFp32.UseFp16 = false;

        Assert.Equal(
            EngineIdentity.ForUpscaler(explicitFp32, GpuBackend.CPU),
            EngineIdentity.ForUpscaler(autoPreference, GpuBackend.CPU)
        );
        Assert.Equal(
            EngineIdentity.ForUpscaler(explicitFp16, GpuBackend.CUDA),
            EngineIdentity.ForUpscaler(autoPreference, GpuBackend.CUDA)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_ChangesWhenTheEngineVersionChanges()
    {
        // The engine code version is not part of the .NET assembly version, so it is hashed
        // explicitly. The parameter override asserts the effect without bumping the constant (which
        // would invalidate every chapter's spool).
        UpscalerConfig config = Config();

        Assert.Equal(
            EngineIdentity.ForUpscaler(config),
            EngineIdentity.ForUpscaler(config, engineVersion: EngineIdentity.CurrentEngineVersion)
        );
        Assert.NotEqual(
            EngineIdentity.ForUpscaler(config, engineVersion: EngineIdentity.CurrentEngineVersion),
            EngineIdentity.ForUpscaler(
                config,
                engineVersion: EngineIdentity.CurrentEngineVersion + 1
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForDetector_IsStableForTheSameFiles()
    {
        WithDetectorRoot(() =>
        {
            WriteDetectorFiles(model: "model");

            Assert.Equal(EngineIdentity.ForDetector(), EngineIdentity.ForDetector());
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForDetector_ChangesWhenTheModelContentChanges()
    {
        WithDetectorRoot(() =>
        {
            WriteDetectorFiles(model: "model");
            string before = EngineIdentity.ForDetector();

            // Same length, different bytes: the identity must hash the content, not just the size.
            WriteDetectorFiles(model: "modem");
            string after = EngineIdentity.ForDetector();

            Assert.NotEqual(before, after);
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForDetector_ChangesWithTheResolvedBackend()
    {
        // The detector runs on the resolved execution provider and its findings are peak positions in
        // that provider's output, so two workers that share the detector file but run it on different
        // backends can report different splits. The identity must separate them or the server blends
        // the findings into one chapter under a single engine identity.
        WithDetectorRoot(() =>
        {
            WriteDetectorFiles(model: "model");

            Assert.NotEqual(
                EngineIdentity.ForDetector(resolvedBackend: GpuBackend.CPU),
                EngineIdentity.ForDetector(resolvedBackend: GpuBackend.WebGPU)
            );

            // An unresolved backend is not a concrete one and must not collide with any of them.
            Assert.NotEqual(
                EngineIdentity.ForDetector(resolvedBackend: GpuBackend.CPU),
                EngineIdentity.ForDetector()
            );
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForDetector_ChangesWithCudaPreferNhwc()
    {
        // Detector sessions receive the CUDA provider's prefer_nhwc through the same session factory
        // as upscaler sessions, and the option changes decoded pixels and memory footprint. Two CUDA
        // workers differing only in it must not share a detector identity and blend their findings
        // into one chapter.
        WithDetectorRoot(() =>
        {
            WriteDetectorFiles(model: "model");

            Assert.NotEqual(
                EngineIdentity.ForDetector(cudaPreferNhwc: true),
                EngineIdentity.ForDetector(cudaPreferNhwc: false)
            );
            // Omitted follows the UpscalerConfig default, so a default deployment keeps its identity.
            Assert.Equal(
                EngineIdentity.ForDetector(),
                EngineIdentity.ForDetector(cudaPreferNhwc: true)
            );
            Assert.Equal(
                EngineIdentity.ForDetector(cudaPreferNhwc: false),
                EngineIdentity.ForDetector(cudaPreferNhwc: false)
            );
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForDetector_ChangesWithTheRuntimeVersion()
    {
        // The runtime turns the same detector graph into potentially different peaks, so it is folded
        // in like ForUpscaler's. RuntimeVersion() is stable within a process, so the override pins
        // that the component is actually hashed without needing a second deployment.
        WithDetectorRoot(() =>
        {
            WriteDetectorFiles(model: "model");

            Assert.NotEqual(
                EngineIdentity.ForDetector(runtimeVersion: "runtime-a"),
                EngineIdentity.ForDetector(runtimeVersion: "runtime-b")
            );
        });
    }

    private static void WithDetectorRoot(Action test)
    {
        string previousRoot = SplitDetectionLayout.Root;
        string root = Directory.CreateTempSubdirectory("engine_detector").FullName;
        try
        {
            SplitDetectionLayout.Root = root;
            test();
        }
        finally
        {
            SplitDetectionLayout.Root = previousRoot;
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteDetectorFiles(string model)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SplitDetectionLayout.OnnxModelPath)!);
        File.WriteAllText(SplitDetectionLayout.OnnxModelPath, model);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForUpscaler_TreatsPreferredGpuBackendCpuAsCpuLikeUseCpu()
    {
        // ShouldUseCpuProvider is the runtime's single decision, and it counts PreferredGpuBackend=CPU
        // as CPU along with UseCPU and SelectedDeviceIndex <= 0. The identity defers to it, so the two
        // spellings of "CPU" must hash the same — otherwise two workers with equivalent settings reject
        // each other's spool.
        UpscalerConfig byUseCpu = Config();
        byUseCpu.UseCPU = true;

        UpscalerConfig byBackend = Config();
        byBackend.PreferredGpuBackend = GpuBackend.CPU;

        Assert.Equal(
            EngineIdentity.ForUpscaler(byUseCpu, GpuBackend.CPU),
            EngineIdentity.ForUpscaler(byBackend, GpuBackend.CPU)
        );
    }

    private static UpscalerConfig Config() => new() { ModelsDirectory = "/nonexistent/models" };
}
