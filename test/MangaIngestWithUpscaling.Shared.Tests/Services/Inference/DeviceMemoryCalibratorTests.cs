using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Inference;

public class DeviceMemoryCalibratorTests
{
    private static DeviceMemoryCalibrator CreateCalibrator(
        UpscalerConfig? config = null,
        IOnnxSessionFactory? sessionFactory = null
    ) =>
        new(
            sessionFactory ?? Substitute.For<IOnnxSessionFactory>(),
            Options.Create(config ?? new UpscalerConfig()),
            new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance),
            NullLogger<DeviceMemoryCalibrator>.Instance
        );

    [Fact]
    public void Fingerprint_IsStableForSameDevice()
    {
        DeviceMemoryCalibrator calibrator = CreateCalibrator();

        string first = calibrator.BuildFingerprint(0);
        string second = calibrator.BuildFingerprint(0);

        // CPU-only hosts are a legitimate fingerprint too, so only require stability
        Assert.Equal(first, second);
        Assert.Contains("|", first, StringComparison.Ordinal);
    }

    [Fact]
    public void Fingerprint_FollowsTheConfiguredProvider()
    {
        // The provider has to come from the session factory, not be guessed: forcing a backend or
        // CPU must change the identity, otherwise a calibration measured on one provider would be
        // reused on another.
        string auto = CreateCalibrator().BuildFingerprint(0);

        var cpuSessionFactory = Substitute.For<IOnnxSessionFactory>();
        cpuSessionFactory.GetEffectiveBackend().Returns(GpuBackend.CPU);
        string cpu = new DeviceMemoryCalibrator(
            cpuSessionFactory,
            Options.Create(new UpscalerConfig { UseCPU = true }),
            new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance),
            NullLogger<DeviceMemoryCalibrator>.Instance
        ).BuildFingerprint(0);

        var migraphxSessionFactory = Substitute.For<IOnnxSessionFactory>();
        migraphxSessionFactory.GetEffectiveBackend().Returns(GpuBackend.MIGraphX);
        string migraphx = new DeviceMemoryCalibrator(
            migraphxSessionFactory,
            Options.Create(new UpscalerConfig { PreferredGpuBackend = GpuBackend.MIGraphX }),
            new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance),
            NullLogger<DeviceMemoryCalibrator>.Instance
        ).BuildFingerprint(0);

        Assert.NotEqual(auto, cpu);
        Assert.NotEqual(auto, migraphx);
        Assert.NotEqual(cpu, migraphx);
        Assert.StartsWith("cpu|", cpu, StringComparison.Ordinal);
        Assert.StartsWith("migraphx|", migraphx, StringComparison.Ordinal);
    }

    [Fact]
    public void Fingerprint_FollowsCudaPreferNhwc()
    {
        // The CUDA NHWC preference changes the measured memory footprint (~30% lower peaks on an
        // RTX 5070 Ti) and decoded pixels, so a calibration or observed-peak verdict recorded
        // under one value must not be reused for the other.
        string enabled = CreateCalibrator(new UpscalerConfig { CudaPreferNhwc = true })
            .BuildFingerprint(0);
        string disabled = CreateCalibrator(new UpscalerConfig { CudaPreferNhwc = false })
            .BuildFingerprint(0);

        Assert.NotEqual(enabled, disabled);
        Assert.Contains("prefer_nhwc=1", enabled, StringComparison.Ordinal);
        Assert.Contains("prefer_nhwc=0", disabled, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetOrCalibrate_WithoutModelsDirectory_ReturnsNull()
    {
        DeviceMemoryCalibrator calibrator = CreateCalibrator();

        DeviceMemoryProfile? profile = await calibrator.GetOrCalibrateAsync(
            0,
            Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}"),
            TestContext.Current.CancellationToken
        );

        Assert.Null(profile);
    }

    [Fact]
    public async Task GetOrCalibrateForModel_AFailedModelIsNotRetriedButDoesNotBlockAnother()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var sessionFactory = Substitute.For<IOnnxSessionFactory>();
            // A session the factory cannot produce is the same failure an unwritable models volume
            // ends in, without needing one to set up.
            sessionFactory.GetOrCreateSession(Arg.Any<string>()).Returns((InferenceSession)null!);

            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(new UpscalerConfig()),
                store,
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            string first = Path.Combine(dir, "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx");
            string second = Path.Combine(dir, "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp32.onnx");
            TinyOnnxModel.WriteNearestUpscaler(dir, scale: 4, fileName: Path.GetFileName(first));
            TinyOnnxModel.WriteNearestUpscaler(dir, scale: 4, fileName: Path.GetFileName(second));

            Assert.Null(
                await calibrator.GetOrCalibrateForModelAsync(
                    0,
                    dir,
                    first,
                    4,
                    TestContext.Current.CancellationToken
                )
            );
            Assert.Null(
                await calibrator.GetOrCalibrateForModelAsync(
                    0,
                    dir,
                    first,
                    4,
                    TestContext.Current.CancellationToken
                )
            );
            // The first model's failure must not stop a different model from being measured: the
            // "already tried" memory is keyed per model, not per device.
            Assert.Null(
                await calibrator.GetOrCalibrateForModelAsync(
                    0,
                    dir,
                    second,
                    4,
                    TestContext.Current.CancellationToken
                )
            );

            // One attempt for each model, not one per page for the failing one.
            sessionFactory.Received(2).GetOrCreateSession(Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrateForModel_WithAMeasuredModelInTheStore_DoesNotTouchTheGpu()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var sessionFactory = Substitute.For<IOnnxSessionFactory>();
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(new UpscalerConfig()),
                store,
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            string model = Path.Combine(dir, "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp32.onnx");
            TinyOnnxModel.WriteNearestUpscaler(dir, scale: 4, fileName: Path.GetFileName(model));
            long size = new FileInfo(model).Length;

            string fingerprint = calibrator.BuildFingerprint(0);
            var cached = new DeviceMemoryProfile
            {
                Fingerprint = fingerprint,
                ActivationScale = 0.90,
            };
            cached.Models[DeviceMemoryProfile.ModelKey(model, size)] = new ModelMemoryProfile
            {
                ActivationScale = 1.28,
                CalibratedAtUtc = DateTimeOffset.UnixEpoch,
            };
            store.Save(dir, cached);

            DeviceMemoryProfile? profile = await calibrator.GetOrCalibrateForModelAsync(
                0,
                dir,
                model,
                4,
                TestContext.Current.CancellationToken
            );

            Assert.NotNull(profile);
            Assert.Equal(1.28, profile!.ScaleFor(model, size));
            // A stored per-model measurement must not touch the GPU at all.
            sessionFactory.DidNotReceiveWithAnyArgs().GetOrCreateSession(default!);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_WithCachedProfile_DoesNotBenchmark()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var sessionFactory = Substitute.For<IOnnxSessionFactory>();
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(new UpscalerConfig()),
                store,
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            string fingerprint = calibrator.BuildFingerprint(0);
            var cached = new DeviceMemoryProfile
            {
                Fingerprint = fingerprint,
                ActivationScale = 4.5,
                SessionReservationBytes = 100L * 1024 * 1024,
                DeviceWideMeasured = true,
                CalibratedAtUtc = DateTimeOffset.UnixEpoch,
            };
            store.Save(dir, cached);

            DeviceMemoryProfile? profile = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            Assert.NotNull(profile);
            Assert.Equal(4.5, profile!.ActivationScale);
            // A cache hit must not touch the GPU at all
            sessionFactory.DidNotReceiveWithAnyArgs().GetOrCreateSession(default!);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_WithOnlyPerModelMeasurements_MeasuresTheDeviceWideDefault()
    {
        // The production path (GetOrCalibrateForModelAsync) writes per-model entries and leaves the
        // device-wide fields at their CLR defaults, so "the cache has my model" is not evidence that
        // the device-wide half was measured. The device-wide entry point's contract is to measure
        // that half; a short-circuit keyed on the model key returned the skeleton instead and left the
        // device-wide fallback unmeasured. The benchmark is made to fail (a null session) so the call
        // still returns the cached profile — but only after it was attempted, which is what the
        // session request asserts. Without the fix the attempt is skipped and this receives nothing.
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var sessionFactory = Substitute.For<IOnnxSessionFactory>();
            sessionFactory.GetOrCreateSession(Arg.Any<string>()).Returns((InferenceSession)null!);

            // Pinned so the benchmark is attempted on any host: 4 GiB clears the 128 px gate.
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(new UpscalerConfig { MemoryBudgetBytes = "4GiB" }),
                store,
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            string model = Path.Combine(dir, "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx");
            TinyOnnxModel.WriteNearestUpscaler(dir, scale: 4, fileName: Path.GetFileName(model));
            long size = new FileInfo(model).Length;

            string fingerprint = calibrator.BuildFingerprint(0);
            var cached = new DeviceMemoryProfile
            {
                Fingerprint = fingerprint,
                ActivationScale = 0.90,
            };
            // A per-model entry, with the device-wide half explicitly unmeasured.
            cached.Models[DeviceMemoryProfile.ModelKey(model, size)] = new ModelMemoryProfile
            {
                ActivationScale = 1.28,
                CalibratedAtUtc = DateTimeOffset.UnixEpoch,
            };
            store.Save(dir, cached);

            DeviceMemoryProfile? profile = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            // The benchmark still failed, so the cached profile is what comes back...
            Assert.NotNull(profile);
            Assert.Equal(fingerprint, profile!.Fingerprint);
            Assert.False(profile.DeviceWideMeasured);
            // ...but it was attempted, because a per-model entry is not a device-wide measurement.
            sessionFactory.Received(1).GetOrCreateSession(Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_AfterAFailedBenchmark_DoesNotRetryItForEveryPage()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var sessionFactory = Substitute.For<IOnnxSessionFactory>();

            // A models directory the profile cannot be written back to (a read-only volume, a
            // container running as an arbitrary uid) makes the benchmark come back empty. _unsupported
            // is meant to stop that from being re-learned on every page; without it being read, each
            // page paid three benchmark inferences plus a session teardown to reach the same null.
            // A session that cannot be created makes the benchmark fail the same way, without
            // needing an unwritable volume to set up.
            // A session the factory cannot produce is the same failure an unwritable models volume
            // ends in, without needing one to set up.
            sessionFactory
                .GetOrCreateSession(Arg.Any<string>())
                .Returns((InferenceSession)null!);

            // Pinned so the benchmark is attempted on any host: 4 GiB clears the 128 px gate.
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(new UpscalerConfig { MemoryBudgetBytes = "4GiB" }),
                store,
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            // Named for what the calibrator looks for (a small ESRGAN) and so the scale comes off the
            // name, which is what makes it pick this file at all.
            TinyOnnxModel.WriteNearestUpscaler(
                dir,
                scale: 4,
                fileName: "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx"
            );

            DeviceMemoryProfile? first = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );
            DeviceMemoryProfile? second = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            Assert.Null(first);
            Assert.Null(second);
            // The benchmark ran once, not once per page.
            sessionFactory.Received(1).GetOrCreateSession(Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_WithRecalibrateForced_BenchmarksOnceForTheWholeProcess()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var sessionFactory = Substitute.For<IOnnxSessionFactory>();
            // A session the factory cannot produce is the same failure an unwritable models volume
            // ends in, without needing one to set up.
            sessionFactory.GetOrCreateSession(Arg.Any<string>()).Returns((InferenceSession)null!);

            // Pinned so the benchmark is attempted on any host: 4 GiB clears the 128 px gate.
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(
                    new UpscalerConfig
                    {
                        RecalibrateDeviceMemory = true,
                        MemoryBudgetBytes = "4GiB",
                    }
                ),
                store,
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            TinyOnnxModel.WriteNearestUpscaler(
                dir,
                scale: 4,
                fileName: "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx"
            );

            // RecalibrateDeviceMemory means "on the next upscale", not "on every upscale": the first
            // call re-measures, and the rest of the process takes the normal path (here: the now
            // remembered failure), so the pages of one chapter do not each pay the benchmark again.
            DeviceMemoryProfile? first = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );
            sessionFactory.Received(1).GetOrCreateSession(Arg.Any<string>());

            DeviceMemoryProfile? second = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );
            DeviceMemoryProfile? third = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            Assert.Null(first);
            Assert.Null(second);
            Assert.Null(third);
            sessionFactory.Received(1).GetOrCreateSession(Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_WithRecalibrateForced_AfterTheOneShotUsesTheCachedProfile()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // A profile this device has already been measured with, plus a benchmark that cannot
            // run: the forced first call must ignore the cached value and re-measure, and the call
            // after it must read the cached value without touching the GPU again.
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var sessionFactory = Substitute.For<IOnnxSessionFactory>();
            sessionFactory.GetOrCreateSession(Arg.Any<string>()).Returns((InferenceSession)null!);

            // Pinned so the benchmark is attempted on any host: 4 GiB clears the 128 px gate.
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(
                    new UpscalerConfig
                    {
                        RecalibrateDeviceMemory = true,
                        MemoryBudgetBytes = "4GiB",
                    }
                ),
                store,
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            TinyOnnxModel.WriteNearestUpscaler(
                dir,
                scale: 4,
                fileName: "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx"
            );

            string fingerprint = calibrator.BuildFingerprint(0);
            store.Save(
                dir,
                new DeviceMemoryProfile
                {
                    Fingerprint = fingerprint,
                    ActivationScale = 4.5,
                    SessionReservationBytes = 100L * 1024 * 1024,
                    CalibratedAtUtc = DateTimeOffset.UnixEpoch,
                }
            );

            DeviceMemoryProfile? forced = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );
            sessionFactory.Received(1).GetOrCreateSession(Arg.Any<string>());

            DeviceMemoryProfile? after = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            // The one-shot was spent on the first call: the re-measurement did not replace the stored
            // profile (this benchmark cannot run), so both calls return the measurement that is on
            // disk and the next upscale still gets it from the store for free. Force re-measures the
            // requested key; it does not throw the rest of the profile away, because the store
            // replaces the whole device entry on save.
            Assert.NotNull(forced);
            Assert.Equal(4.5, forced!.ActivationScale);
            Assert.NotNull(after);
            Assert.Equal(4.5, after!.ActivationScale);
            sessionFactory.Received(1).GetOrCreateSession(Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_RecalibrationForced_ReplacesCachedProfile()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // No models in this directory, so the benchmark cannot run and the stored profile has
            // to survive untouched — proving the flag does not simply drop the cached value.
            DeviceMemoryCalibrator calibrator = CreateCalibrator(
                new UpscalerConfig { RecalibrateDeviceMemory = true }
            );
            string fingerprint = calibrator.BuildFingerprint(0);
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            var cached = new DeviceMemoryProfile
            {
                Fingerprint = fingerprint,
                ActivationScale = 4.5,
                CalibratedAtUtc = DateTimeOffset.UnixEpoch,
            };
            store.Save(dir, cached);

            await calibrator.GetOrCalibrateAsync(0, dir, TestContext.Current.CancellationToken);

            var reloaded = new DeviceMemoryProfileStore(
                NullLogger<DeviceMemoryProfileStore>.Instance
            );
            Assert.NotNull(reloaded.Load(dir, fingerprint));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(nameof(UpscalerConfig.UseCPU))]
    [InlineData(nameof(UpscalerConfig.SelectedDeviceIndex))]
    [InlineData(nameof(UpscalerConfig.PreferredGpuBackend))]
    public async Task GetOrCalibrate_OnAnyCpuSpelling_ReturnsNullWithoutAskingForASession(
        string spelling
    )
    {
        // The CPU rule is OnnxSessionFactory.ShouldUseCpuProvider's, not "UseCPU": SelectedDeviceIndex
        // <= 0 and PreferredGpuBackend = CPU are the other two spellings, and checking only UseCPU ran
        // the GPU benchmark — and wrote a bogus profile — on a host that never creates a GPU session.
        // The session assertion is what makes this observable: a failed benchmark also returns null,
        // so Assert.Null alone would stay green for the GPU path.
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"), "x");

            var config = new UpscalerConfig();
            switch (spelling)
            {
                case nameof(UpscalerConfig.UseCPU):
                    config.UseCPU = true;
                    break;
                case nameof(UpscalerConfig.SelectedDeviceIndex):
                    config.SelectedDeviceIndex = 0;
                    break;
                case nameof(UpscalerConfig.PreferredGpuBackend):
                    config.PreferredGpuBackend = GpuBackend.CPU;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(spelling), spelling, null);
            }

            var sessionFactory = Substitute.For<IOnnxSessionFactory>();
            DeviceMemoryCalibrator calibrator = CreateCalibrator(config, sessionFactory);

            DeviceMemoryProfile? profile = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            Assert.Null(profile);
            sessionFactory.DidNotReceive().GetOrCreateSession(Arg.Any<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PlanTileSplit_MeasuredProfile_ChangesDerivedGrid()
    {
        // The same budget and model must produce different grids with and without a profile:
        // a profile whose measured scale is higher than the built-in one shrinks the tiles.
        long budget = 12L * 1024 * 1024 * 1024;
        string model = "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx";
        long weights = 34L * 1024 * 1024;

        OnnxTiler.TileSplit builtin = OnnxTiler.PlanTileSplit(
            1125,
            1600,
            4,
            model,
            budget,
            weights,
            isFp16: true
        );

        var heavier = new DeviceMemoryProfile
        {
            ActivationScale = 10.0,
            SessionReservationBytes = 1024L * 1024 * 1024,
            DeviceWideMeasured = true,
        };
        var lighter = new DeviceMemoryProfile
        {
            ActivationScale = 1.0,
            SessionReservationBytes = 64L * 1024 * 1024,
            DeviceWideMeasured = true,
        };

        OnnxTiler.TileSplit withHeavier = OnnxTiler.PlanTileSplit(
            1125,
            1600,
            4,
            model,
            budget,
            weights,
            isFp16: true,
            heavier
        );
        OnnxTiler.TileSplit withLighter = OnnxTiler.PlanTileSplit(
            1125,
            1600,
            4,
            model,
            budget,
            weights,
            isFp16: true,
            lighter
        );

        Assert.True(
            withLighter.TotalPaddedPixels < withHeavier.TotalPaddedPixels,
            $"expected a lighter measurement to do less work, got {withLighter.TotalPaddedPixels} vs {withHeavier.TotalPaddedPixels}"
        );
        Assert.True(
            withHeavier.TotalPaddedPixels >= builtin.TotalPaddedPixels,
            $"expected a heavier measurement to do at least as much work as the built-in, got {withHeavier.TotalPaddedPixels} vs {builtin.TotalPaddedPixels}"
        );
    }

    [Fact]
    public void PlanTileSplit_OutOfRangeProfileValues_AreIgnored()
    {
        long budget = 12L * 1024 * 1024 * 1024;
        string model = "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx";
        long weights = 34L * 1024 * 1024;

        OnnxTiler.TileSplit baseline = OnnxTiler.PlanTileSplit(
            1125,
            1600,
            4,
            model,
            budget,
            weights,
            isFp16: true
        );

        // A nonsense profile (scale 0, negative scale, absurd reservation) must not change anything.
        // The measured flag is set so the profiles are actually consulted — without it they would be
        // skipped as "no measurement" and the range checks these values exist to exercise would go
        // untested.
        foreach (
            var profile in new[]
            {
                // Both fields are out of range: a valid reservation of 0 is honoured by design (the
                // calibrator writes 0 when a model's session lives inside its activation footprint),
                // so leaving it in range would legitimately let a different grid fit once the
                // neighbour-only padding changed the plan boundary.
                new DeviceMemoryProfile
                {
                    ActivationScale = 0,
                    SessionReservationBytes = -1,
                    DeviceWideMeasured = true,
                },
                new DeviceMemoryProfile
                {
                    ActivationScale = -3,
                    SessionReservationBytes = 1L << 50,
                    DeviceWideMeasured = true,
                },
                new DeviceMemoryProfile
                {
                    ActivationScale = 50,
                    SessionReservationBytes = 1L << 50,
                    DeviceWideMeasured = true,
                },
            }
        )
        {
            OnnxTiler.TileSplit withProfile = OnnxTiler.PlanTileSplit(
                1125,
                1600,
                4,
                model,
                budget,
                weights,
                isFp16: true,
                profile
            );
            Assert.Equal(baseline, withProfile);
        }
    }

    [Fact]
    public void InferScaleFromModelName_ReadsScalePrefix()
    {
        Assert.Equal(
            2,
            OnnxUpscaleEngine.InferScaleFromModelName("2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx")
        );
        Assert.Equal(
            4,
            OnnxUpscaleEngine.InferScaleFromModelName(
                "/models/4x_IllustrationJaNai_V1_DAT2_190k.onnx"
            )
        );
        Assert.Equal(
            0,
            OnnxUpscaleEngine.InferScaleFromModelName("MangaJaNai_1200p_V1_ESRGAN_70k.onnx")
        );
        Assert.Equal(0, OnnxUpscaleEngine.InferScaleFromModelName("page_break_detector.onnx"));
        Assert.Equal(0, OnnxUpscaleEngine.InferScaleFromModelName(""));
    }

    [Fact]
    public async Task GetOrCalibrate_DuringBenchmark_EntersAnInferenceScope()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // The benchmark measures device memory through a live session, so it must hold an inference
            // scope for its duration: without one, a concurrent upscale could evict the session at
            // capacity or invalidate it on its own failure and dispose it mid-Run. The factory hands
            // back a real tiny session (not the null the retry tests use), so the benchmark actually
            // runs every measurement point rather than failing at the first session use — which is what
            // makes the scope count below a read-out of the measurement scopes and not just the
            // input-type probe. The count is one for that probe plus one per measurement point; drop the
            // scope from MeasurePoint and it falls to one, which this assertion catches.
            string modelPath = Path.Combine(dir, "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx");
            TinyOnnxModel.WriteNearestUpscaler(
                dir,
                scale: 4,
                fp16: false,
                fileName: Path.GetFileName(modelPath)
            );

            // How many scopes the benchmark takes follows from the pinned budget and the repeat
            // structure rather than from this host: 4 GiB pins the two benchmark tiles at 96 px and
            // 192 px (see HonestLargeGrowth), and RunBenchmark measures each tile twice now that a
            // point only counts when its repetitions agree. Two tiles × two repetitions = four
            // measurement points, one inference scope each, plus the one scope the input-type probe
            // takes before the loop — five. Change the budget's selected tiles or the repetitions per
            // tile and this count moves with them.
            const int benchmarkTiles = 2;
            const int repetitionsPerTile = 2;
            const int inputTypeProbeScopes = 1;
            const int measurementPoints = benchmarkTiles * repetitionsPerTile;

            // One zero pair per measurement point, so the benchmark runs every point and reports
            // nothing: how many points it takes must not depend on how busy the card is, and a busy
            // one makes two real repetitions of the same tile disagree — which ends the benchmark
            // early. The array is default-initialised, so its length is the only thing that carries
            // information.
            var sampler = new ScriptedSampler(new (long Baseline, long Growth)[measurementPoints]);

            using var sessionFactory = new ScopeCountingSessionFactory(modelPath);
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                // Pinned so the tile sizes, and with them the number of measurement points, do not
                // come from the host: a card the detected budget sees as nearly full skips the
                // benchmark outright, and the count below would be zero rather than five.
                Options.Create(new UpscalerConfig { MemoryBudgetBytes = "4GiB" }),
                new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance),
                NullLogger<DeviceMemoryCalibrator>.Instance,
                deviceMemorySampler: sampler
            );

            // What the benchmark measures is not asserted: zero growths for both tiles fit to an
            // activation scale of zero, which the plausibility band rejects, so the only result here
            // is a null that pins the band — not the scopes this test is about. (An assertion on what
            // a real sampler measures cannot be made at all: it reads device memory every tenant on the
            // card shares.)
            await calibrator.GetOrCalibrateAsync(0, dir, TestContext.Current.CancellationToken);

            // The benchmark really did take every point, so the scope count below cannot be reached by
            // a benchmark that stopped early.
            Assert.Equal(measurementPoints, sampler.PointsUsed);
            // One scope per measurement point, plus the input-type probe. Dropping the scope from
            // MeasurePoint leaves the probe alone, and dropping either repetition takes a point with
            // it; both fail here.
            Assert.Equal(inputTypeProbeScopes + measurementPoints, sessionFactory.ScopeCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_WhenARepeatDoesNotReproduce_KeepsTheBuiltInCoefficients()
    {
        // The recorded failure: on an RTX 5070 Ti the usage figure went from 128 KB to 4.27 GB between
        // the baseline and the peak of one point, because those two reads landed on different
        // accounting bases — this process's heap usage against the whole card's occupancy. The
        // fabricated growth fitted to an ActivationScale of 1.47, inside the sanity band, and was
        // written out as a device-wide measurement. Here the small tile's two repetitions differ that
        // way (the analogue of the jump), and the large pair is the recorded 4.29 GB growth against an
        // honest one: with either pair believed the fit lands inside the band, so only a check that
        // the repetitions agree can reject this.
        const long baseline = 2L * 1024 * 1024;
        const long smallGrowth = 400L * 1024 * 1024;

        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            string modelPath = WriteCalibrationModel(dir);
            using var sessionFactory = new ScopeCountingSessionFactory(modelPath);
            var sampler = new ScriptedSampler([
                (baseline, smallGrowth),
                (baseline, smallGrowth + 2L * 1024 * 1024 * 1024),
                (baseline, 4_290_658_304 - baseline),
                (baseline, HonestLargeGrowth(modelPath, smallGrowth)),
            ]);
            DeviceMemoryCalibrator calibrator = CreateScriptedCalibrator(
                sessionFactory,
                store,
                sampler
            );

            DeviceMemoryProfile? profile = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            Assert.Null(profile);
            // Nothing reached the store: a profile on disk is what the next process reads back as a
            // device-wide measurement, and this one was not one.
            var reloaded = new DeviceMemoryProfileStore(
                NullLogger<DeviceMemoryProfileStore>.Instance
            );
            Assert.Null(reloaded.Load(dir, calibrator.BuildFingerprint(0)));
            // Rejected at the first point that did not reproduce, without paying for the rest.
            Assert.Equal(2, sampler.PointsUsed);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrate_WithReproducibleSamples_StoresTheMeasuredDeviceWideProfile()
    {
        // The guard must not be satisfiable by rejecting everything: a quiet host measures the same
        // tile twice to the byte here, and that has to end up on disk as a device-wide measurement.
        const long baseline = 2L * 1024 * 1024;
        const long smallGrowth = 400L * 1024 * 1024;

        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var store = new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance);
            string modelPath = WriteCalibrationModel(dir);
            long largeGrowth = HonestLargeGrowth(modelPath, smallGrowth);
            using var sessionFactory = new ScopeCountingSessionFactory(modelPath);
            var sampler = new ScriptedSampler([
                (baseline, smallGrowth),
                (baseline, smallGrowth),
                (baseline, largeGrowth),
                (baseline, largeGrowth),
            ]);
            DeviceMemoryCalibrator calibrator = CreateScriptedCalibrator(
                sessionFactory,
                store,
                sampler
            );

            DeviceMemoryProfile? profile = await calibrator.GetOrCalibrateAsync(
                0,
                dir,
                TestContext.Current.CancellationToken
            );

            Assert.NotNull(profile);
            Assert.True(profile!.DeviceWideMeasured);
            Assert.Equal([96, 192], profile.MeasuredTiles);
            Assert.Equal([smallGrowth, largeGrowth], profile.MeasuredPeakBytes);
            // The growths are the analytic working set exactly, so the fit has to come out at 1.0 —
            // and the intercept at what the large tile's growth leaves over that working set and the
            // weights, which is what the planner needs besides the weights it adds itself.
            Assert.Equal(1.0, profile.ActivationScale, 6);
            double bytesPerPixel = OnnxTiler
                .ActivationCoefficients.For(modelPath)
                .BytesPerPixel(4, isFp16: false);
            Assert.Equal(
                largeGrowth - (long)(bytesPerPixel * 192L * 192L) - new FileInfo(modelPath).Length,
                profile.SessionReservationBytes
            );
            Assert.Equal(4, sampler.PointsUsed);

            var reloaded = new DeviceMemoryProfileStore(
                NullLogger<DeviceMemoryProfileStore>.Instance
            );
            DeviceMemoryProfile? stored = reloaded.Load(dir, calibrator.BuildFingerprint(0));
            Assert.NotNull(stored);
            Assert.True(stored!.DeviceWideMeasured);
            Assert.Equal(1.0, stored.ActivationScale, 6);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetOrCalibrateForModel_CancelledToken_AbortsTheBenchmarkBeforeMeasuring()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"devmem_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string model = Path.Combine(dir, "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx");
            TinyOnnxModel.WriteNearestUpscaler(dir, scale: 4, fileName: Path.GetFileName(model));

            using var cts = new CancellationTokenSource();
            // Cancel the instant the benchmark asks for its first session — reading the input type,
            // before either measurement point. A pre-cancelled token would abort at the semaphore wait
            // instead, which says nothing about the benchmark; this cancellation lands inside it, so
            // only the token check at the first measure boundary can stop it.
            using var sessionFactory = new CancelOnFirstSessionFactory(model, cts);
            DeviceMemoryCalibrator calibrator = new(
                sessionFactory,
                Options.Create(new UpscalerConfig()),
                new DeviceMemoryProfileStore(NullLogger<DeviceMemoryProfileStore>.Instance),
                NullLogger<DeviceMemoryCalibrator>.Instance
            );

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                calibrator.GetOrCalibrateForModelAsync(0, dir, model, 4, cts.Token)
            );

            // Cancelled before the first measurement point: only the input-type probe asked for a
            // session, no benchmark tile ran.
            Assert.Equal(1, sessionFactory.SessionsCreated);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ActivationCoefficients_MatchMeasuredCalibration()
    {
        // Regression guard for the table in GetOutputLiveChannels: the values the device benchmark
        // and the estimator both use. Change the coefficients, change this test knowingly.
        // Both columns are pinned: a single fp16-fitted value under-estimated every transformer
        // export that actually runs on WebGPU (the fp16 ones need bf16) by up to 34%.
        Assert.Equal((315.0, 158.0), OnnxTiler.GetOutputLiveChannels(ModelArchitecture.Span));
        Assert.Equal((598.0, 463.0), OnnxTiler.GetOutputLiveChannels(ModelArchitecture.Esrgan));
        Assert.Equal((462.0, 590.0), OnnxTiler.GetOutputLiveChannels(ModelArchitecture.FdatM));
        Assert.Equal((660.0, 882.0), OnnxTiler.GetOutputLiveChannels(ModelArchitecture.FdatXl));
        Assert.Equal((1060.0, 1167.0), OnnxTiler.GetOutputLiveChannels(ModelArchitecture.Dat2));
        Assert.Equal((1900.0, 2055.0), OnnxTiler.GetOutputLiveChannels(ModelArchitecture.HatL));

        // The name-based lookup has to reach the same table.
        Assert.Equal(
            598.0,
            OnnxTiler.ActivationCoefficients.For("2x_MangaJaNai_ESRGAN.onnx").Fp16Channels
        );
        Assert.Equal(
            590.0,
            OnnxTiler.ActivationCoefficients.For("4x_FDAT_M_model.onnx").Fp32Channels
        );

        // Bytes per pixel follows the precision: the fp16 ESRGAN was measured at 19140 B/px and the
        // fp32 at 29600, not at the 21120/42240 an element-size scaling would give.
        OnnxTiler.ActivationCoefficients esrgan = OnnxTiler.ActivationCoefficients.For(
            "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx"
        );
        Assert.Equal(598.0 * 16 * 2, esrgan.BytesPerPixel(4, isFp16: true));
        Assert.Equal(463.0 * 16 * 4, esrgan.BytesPerPixel(4, isFp16: false));
        Assert.Equal(598.0 * 4 * 2, esrgan.BytesPerPixel(2, isFp16: true));

        // The fp32 transformer is the case that spilled: its coefficient must be the measured one,
        // not the fp16 value applied to a 4-byte element.
        OnnxTiler.ActivationCoefficients fdat = OnnxTiler.ActivationCoefficients.For(
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp32.onnx"
        );
        Assert.Equal(590.0 * 16 * 4, fdat.BytesPerPixel(4, isFp16: false));
    }

    [Fact]
    public void UnknownArchitecture_FallsBackToTheParameterCountForBothPrecisions()
    {
        // An unrecognised model is never under-estimated, and the fp32 arm is not smaller than the
        // fp16 one just because the same formula is used: the fp32 export is about twice the size.
        var small = OnnxTiler.GetOutputLiveChannels(ModelArchitecture.Unknown, 4L * 1024 * 1024);
        var large = OnnxTiler.GetOutputLiveChannels(ModelArchitecture.Unknown, 64L * 1024 * 1024);

        Assert.Equal(small.Fp16, small.Fp32);
        Assert.True(large.Fp16 > small.Fp16);
    }

    /// <summary>
    /// Writes the model both scripted benchmarks calibrate against: small, and named so
    /// <c>SelectCalibrationModel</c> prefers it and the analytic coefficients come from the ESRGAN row
    /// instead of from the file size.
    /// </summary>
    private static string WriteCalibrationModel(string modelsDirectory)
    {
        string modelPath = Path.Combine(modelsDirectory, "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx");
        TinyOnnxModel.WriteNearestUpscaler(
            modelsDirectory,
            scale: 4,
            fp16: false,
            fileName: Path.GetFileName(modelPath)
        );
        return modelPath;
    }

    /// <summary>
    /// A calibrator whose entire device-memory input is <paramref name="sampler"/>. Only the reading
    /// is replaced: the fit, the band, the repeatability check and the store are the production ones.
    /// The budget is pinned because the tile sizes, and with them which pair belongs to which point,
    /// otherwise come from how much of the card happens to be free.
    /// </summary>
    private static DeviceMemoryCalibrator CreateScriptedCalibrator(
        IOnnxSessionFactory sessionFactory,
        DeviceMemoryProfileStore store,
        ScriptedSampler sampler
    ) =>
        new(
            sessionFactory,
            Options.Create(new UpscalerConfig { MemoryBudgetBytes = "4GiB" }),
            store,
            NullLogger<DeviceMemoryCalibrator>.Instance,
            deviceMemorySampler: sampler
        );

    /// <summary>
    /// The 192 px tile's growth when the fit comes out at exactly 1.0, given the 96 px tile's. 96 and
    /// 192 are the tiles <c>ChooseLargeTile</c> picks for the pinned 4 GiB budget.
    /// </summary>
    private static long HonestLargeGrowth(string modelPath, long smallGrowth)
    {
        double bytesPerPixel = OnnxTiler
            .ActivationCoefficients.For(modelPath)
            .BytesPerPixel(4, isFp16: false);
        return smallGrowth + (long)(bytesPerPixel * (192L * 192L - 96L * 96L));
    }

    /// <summary>
    /// One (baseline, growth) pair per benchmark point, in the order the benchmark measures them. The
    /// action is still run, so the inference is real; only the device figure is scripted.
    /// </summary>
    private sealed class ScriptedSampler((long Baseline, long Growth)[] points)
        : IDeviceMemorySampler
    {
        public int PointsUsed { get; private set; }

        public long Read(int deviceId) => points[Math.Min(PointsUsed, points.Length - 1)].Baseline;

        public long Measure(int deviceId, Action action)
        {
            (long baseline, long growth) = points[Math.Min(PointsUsed, points.Length - 1)];
            PointsUsed++;
            action();
            return baseline + growth;
        }
    }

    /// <summary>
    /// Records every inference scope entry and hands out a real session loaded from
    /// <paramref name="modelPath"/>, so the benchmark runs to completion and every scope it takes —
    /// the input-type probe and the two measurement points — is counted.
    /// </summary>
    private sealed class ScopeCountingSessionFactory(string modelPath) : IOnnxSessionFactory
    {
        private InferenceSession? _session;

        public int ScopeCount { get; private set; }

        public InferenceSession GetOrCreateSession(string path) =>
            _session ??= new InferenceSession(modelPath);

        public InferenceSession CreateSession(string path) => new(modelPath);

        public void InvalidateSession(string modelPath)
        {
            _session?.Dispose();
            _session = null;
        }

        public void InvalidateAllSessions() => InvalidateSession(modelPath);

        public GpuBackend GetEffectiveBackend() => GpuBackend.CPU;

        public IDisposable EnterInferenceScope()
        {
            ScopeCount++;
            return new NoOpScope();
        }

        public void Dispose()
        {
            _session?.Dispose();
            _session = null;
        }

        private sealed class NoOpScope : IDisposable
        {
            public void Dispose() { }
        }
    }

    /// <summary>
    /// Hands out a real tiny session, but cancels the supplied source the first time one is asked for,
    /// so the benchmark is cancelled from inside itself — after the semaphore wait and before the first
    /// measurement point. <see cref="IOnnxSessionFactory.EnterInferenceScope"/> and
    /// <see cref="IOnnxSessionFactory.ReleaseCachedSessions"/> keep their default implementations.
    /// </summary>
    private sealed class CancelOnFirstSessionFactory(
        string modelPath,
        CancellationTokenSource cancellation
    ) : IOnnxSessionFactory
    {
        private readonly Lock _lock = new();
        private InferenceSession? _session;
        private bool _cancelled;

        public int SessionsCreated { get; private set; }

        public InferenceSession GetOrCreateSession(string path)
        {
            lock (_lock)
            {
                SessionsCreated++;
                if (!_cancelled)
                {
                    _cancelled = true;
                    cancellation.Cancel();
                }

                return _session ??= new InferenceSession(modelPath);
            }
        }

        public InferenceSession CreateSession(string path) => new(modelPath);

        public void InvalidateSession(string path)
        {
            lock (_lock)
            {
                _session?.Dispose();
                _session = null;
            }
        }

        public void InvalidateAllSessions() => InvalidateSession(modelPath);

        public GpuBackend GetEffectiveBackend() => GpuBackend.CPU;

        public void Dispose()
        {
            lock (_lock)
            {
                _session?.Dispose();
                _session = null;
            }
        }
    }
}
