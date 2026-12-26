using MangaIngestWithUpscaling.Shared.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Configuration;

public class UpscalerConfigValidatorTests
{
    private static UpscalerConfig Bind(params (string Key, string? Value)[] settings)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value))
            .Build();
        return configuration.GetSection(UpscalerConfig.Position).Get<UpscalerConfig>()!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("4GiB")]
    [InlineData("1073741824")]
    [InlineData("0")]
    [InlineData("700MiB")]
    [InlineData("1.5 GiB")]
    public void AcceptsUnsetAndValidSizes(string? value) =>
        Assert.Empty(new UpscalerConfig { MemoryBudgetBytes = value }.FindInvalidSizeSettings());

    [Theory]
    [InlineData("4GiBX")]
    [InlineData("12 Gigabytes")]
    [InlineData("4 Gi")]
    [InlineData("GB")]
    [InlineData("-4GiB")]
    [InlineData("1.2.3 GiB")]
    public void RejectsUnparseableSizes(string value)
    {
        List<string> invalid = new UpscalerConfig { MemoryBudgetBytes = value }
            .FindInvalidSizeSettings()
            .ToList();

        Assert.Single(invalid);
        Assert.Contains(
            $"Upscaler:MemoryBudgetBytes = \"{value}\"",
            invalid[0],
            StringComparison.Ordinal
        );
        Assert.Contains("expected a byte count or a size", invalid[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateResult_FailsForAnUnparseableSize()
    {
        var validator = new UpscalerConfigValidator();
        ValidateOptionsResult result = validator.Validate(
            null,
            new UpscalerConfig { MemoryBudgetBytes = "4GiBX" }
        );

        Assert.True(result.Failed);
        Assert.Contains(
            "Upscaler:MemoryBudgetBytes",
            result.FailureMessage,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void CudaPreferNhwc_DefaultsToTrueAndBothValuesValidate()
    {
        // A bool needs no range validation, but the default is part of the contract: enabled by
        // default for the measured speed/VRAM win, and explicitly disabling it is valid.
        var validator = new UpscalerConfigValidator();

        Assert.True(new UpscalerConfig().CudaPreferNhwc);
        Assert.Equal(
            ValidateOptionsResult.Success,
            validator.Validate(null, new UpscalerConfig { CudaPreferNhwc = true })
        );
        Assert.Equal(
            ValidateOptionsResult.Success,
            validator.Validate(null, new UpscalerConfig { CudaPreferNhwc = false })
        );
    }

    [Fact]
    public void ValidateResult_SucceedsForValidAndUnsetSettings()
    {
        var validator = new UpscalerConfigValidator();

        Assert.Equal(
            ValidateOptionsResult.Success,
            validator.Validate(
                null,
                new UpscalerConfig { MemoryBudgetBytes = "4GiB", VramSafetyMarginBytes = "512MiB" }
            )
        );
        Assert.Equal(ValidateOptionsResult.Success, validator.Validate(null, new UpscalerConfig()));
    }

    [Fact]
    public void ReportsEveryInvalidSettingAtOnce()
    {
        List<string> invalid = new UpscalerConfig
        {
            MemoryBudgetBytes = "nope",
            VramSafetyMarginBytes = "512 Mi",
            VramExclusiveThresholdBytes = "1 GiBX",
            MaxSpoolBytesPerTask = "eight",
        }
            .FindInvalidSizeSettings()
            .ToList();

        Assert.Equal(4, invalid.Count);
        Assert.Contains(invalid, m => m.Contains("MemoryBudgetBytes", StringComparison.Ordinal));
        Assert.Contains(invalid, m =>
            m.Contains("VramSafetyMarginBytes", StringComparison.Ordinal)
        );
        Assert.Contains(invalid, m =>
            m.Contains("VramExclusiveThresholdBytes", StringComparison.Ordinal)
        );
        Assert.Contains(invalid, m => m.Contains("MaxSpoolBytesPerTask", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_IgnoresTheOtherSettings()
    {
        // This method reports size parsing plus the VRAM utilization fraction's range; it is not a
        // catch-all for unrelated misconfiguration, and a valid value must not fail startup.
        List<string> invalid = new UpscalerConfig
        {
            MemoryBudgetBytes = "4GiB",
            VramUtilizationFraction = 0.97, // in range, so it contributes nothing to the size errors
            SmartDownscaleFactor = 0.75,
        }
            .FindInvalidSizeSettings()
            .ToList();

        Assert.Empty(invalid);
    }

    [Fact]
    public async Task ValidateOnStart_FailsTheHostForAnInvalidSizeSetting()
    {
        // The real registration path: AddOptions().Bind().ValidateOnStart() plus the validator
        // must abort startup, not log and continue.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    [$"{UpscalerConfig.Position}:MemoryBudgetBytes"] = "12 Gigabytes",
                }
            )
            .Build();

        using IHost host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services
                    .AddOptions<UpscalerConfig>()
                    .Bind(configuration.GetSection(UpscalerConfig.Position))
                    .ValidateOnStart();
                services.AddSingleton<IValidateOptions<UpscalerConfig>, UpscalerConfigValidator>();
            })
            .Build();

        OptionsValidationException exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () =>
                host.StartAsync(TestContext.Current.CancellationToken)
        );
        Assert.Contains("Upscaler:MemoryBudgetBytes", exception.Message, StringComparison.Ordinal);
        Assert.Contains("12 Gigabytes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateOnStart_AllowsAValidConfiguration()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    [$"{UpscalerConfig.Position}:MemoryBudgetBytes"] = "12 GiB",
                    [$"{UpscalerConfig.Position}:VramExclusiveThresholdBytes"] = "1GiB",
                }
            )
            .Build();

        using IHost host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services
                    .AddOptions<UpscalerConfig>()
                    .Bind(configuration.GetSection(UpscalerConfig.Position))
                    .ValidateOnStart();
                services.AddSingleton<IValidateOptions<UpscalerConfig>, UpscalerConfigValidator>();
            })
            .Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        UpscalerConfig resolved = host
            .Services.GetRequiredService<IOptions<UpscalerConfig>>()
            .Value;

        Assert.Equal(12884901888L, resolved.ResolvedMemoryBudgetBytes);
        Assert.Equal(1073741824L, resolved.ResolvedVramExclusiveThresholdBytes);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ValidateOnStart_AllowsAnEntirelyUnsetConfiguration()
    {
        // "Unset" is the default deployment (Docker without overrides), so it must start.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        using IHost host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services
                    .AddOptions<UpscalerConfig>()
                    .Bind(configuration.GetSection(UpscalerConfig.Position))
                    .ValidateOnStart();
                services.AddSingleton<IValidateOptions<UpscalerConfig>, UpscalerConfigValidator>();
            })
            .Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        UpscalerConfig resolved = host
            .Services.GetRequiredService<IOptions<UpscalerConfig>>()
            .Value;

        Assert.Equal(0, resolved.ResolvedMemoryBudgetBytes);
        Assert.Null(resolved.ResolvedVramSafetyMarginBytes);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Validate_RejectsInvalidPreprocessingSettings()
    {
        // The preprocessing half has to be *wired into* Validate, not merely available: asserting on
        // FindInvalidPreprocessingSettings alone would stay green if the AddRange inside Validate were
        // dropped, and startup would then accept a value ImageResizeService rejects on the first image
        // of the first task instead of at boot.
        var config = new UpscalerConfig { SmartDownscaleFactor = 0.0 };

        Assert.False(new UpscalerConfigValidator().Validate(null, config).Succeeded);
    }

    [Fact]
    public void Validate_RejectsAnUnknownArchitectureName()
    {
        // The engine skips an unrecognised token, so without this check the setting would be silently
        // ignored rather than the boot failing — the same trade-off the size settings make.
        Assert.False(
            new UpscalerConfigValidator()
                .Validate(null, new UpscalerConfig { PreferredModelArchitectures = "FDAT_M,BOGUS" })
                .Succeeded
        );

        // Any accepted spelling passes, and unset means the built-in order.
        Assert.True(
            new UpscalerConfigValidator()
                .Validate(
                    null,
                    new UpscalerConfig { PreferredModelArchitectures = "fdat_xl, FdatM" }
                )
                .Succeeded
        );
        Assert.True(new UpscalerConfigValidator().Validate(null, new UpscalerConfig()).Succeeded);
    }

    [Fact]
    public void OptionsCreate_BypassesValidation()
    {
        // Many call sites construct a config directly; those must not be affected by validation.
        var config = new UpscalerConfig { MemoryBudgetBytes = "nonsense" };
        _ = Options.Create(config);

        // ...while the same value is rejected by the validator that runs at startup. Asserting only
        // that Options.Create did not throw would stay green if the validator were never registered.
        Assert.False(new UpscalerConfigValidator().Validate(null, config).Succeeded);
    }

    [Theory]
    [InlineData(1.5, 15.0, null)] // factor at or above 1
    [InlineData(0.0, 15.0, null)] // factor at or below 0
    [InlineData(0.75, 0.0, null)] // non-positive threshold
    [InlineData(0.75, -1.0, null)] // negative threshold
    [InlineData(0.75, 15.0, -1)] // negative maximum dimension
    public void RejectsInvalidPreprocessingSettings(double factor, double threshold, int? maxDim)
    {
        // EnableSmartDownscale defaults to true, and ImageResizeService rejects these per image. Without
        // a boot-time check the first chapter of the first task fails instead of the boot.
        var config = new UpscalerConfig
        {
            SmartDownscaleFactor = factor,
            SmartDownscaleThreshold = threshold,
            MaxDimensionBeforeUpscaling = maxDim,
        };

        Assert.NotEmpty(config.FindInvalidPreprocessingSettings());
    }

    [Theory]
    [InlineData(double.NaN, 15.0, null)]
    [InlineData(double.PositiveInfinity, 15.0, null)]
    [InlineData(double.NegativeInfinity, 15.0, null)]
    [InlineData(0.75, double.NaN, null)]
    [InlineData(0.75, double.PositiveInfinity, null)]
    public void RejectsNonFinitePreprocessingSettings(double factor, double threshold, int? maxDim)
    {
        // Every comparison against NaN is false, so the range checks alone let it through, and an
        // infinite threshold would classify every image as a cheap upscale.
        var config = new UpscalerConfig
        {
            SmartDownscaleFactor = factor,
            SmartDownscaleThreshold = threshold,
            MaxDimensionBeforeUpscaling = maxDim,
        };

        Assert.NotEmpty(config.FindInvalidPreprocessingSettings());
    }

    [Fact]
    public void RejectsAManualTileSizeTooSmallToBlend()
    {
        // TileSize > 0 bypasses PlanTileSplit, so it is the one tile size the planner's MinimumTileSize
        // floor never sees. The floor is a quality floor, not the blender's: RequireBlendRegion is
        // unreachable from TileSplit.For (the blender narrows each tile's overlap to what the previous
        // tile actually had), so what a tile this small really costs is padding-dominated work and the
        // loss of receptive-field context on screentones.
        Assert.NotEmpty(new UpscalerConfig { TileSize = 16 }.FindInvalidSizeSettings());
        Assert.NotEmpty(new UpscalerConfig { TileSize = 32 }.FindInvalidSizeSettings());
        Assert.Empty(new UpscalerConfig { TileSize = 64 }.FindInvalidSizeSettings());
        Assert.Empty(new UpscalerConfig { TileSize = 1024 }.FindInvalidSizeSettings());
        // 0 is automatic and -1 is "single pass"; neither reaches the blender.
        Assert.Empty(new UpscalerConfig { TileSize = 0 }.FindInvalidSizeSettings());
        Assert.Empty(new UpscalerConfig { TileSize = -1 }.FindInvalidSizeSettings());
    }

    [Fact]
    public void RejectsANonFiniteVramUtilizationFraction()
    {
        // The same reason on the VRAM side: NaN survives CalculateVramBudget's clamp instead of being
        // clamped into range, because the comparisons it is built from are all false for NaN.
        Assert.NotEmpty(
            new UpscalerConfig { VramUtilizationFraction = double.NaN }.FindInvalidSizeSettings()
        );
        Assert.NotEmpty(
            new UpscalerConfig
            {
                VramUtilizationFraction = double.PositiveInfinity,
            }.FindInvalidSizeSettings()
        );
        Assert.Empty(
            new UpscalerConfig { VramUtilizationFraction = 0.97 }.FindInvalidSizeSettings()
        );
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(-1.0)]
    [InlineData(1.0000001)]
    [InlineData(0.05)]
    [InlineData(0.0999)]
    public void RejectsAnOutOfRangeVramUtilizationFraction(double value)
    {
        // CalculateVramBudget silently clamps a positive fraction into [0.1, 1.0], so such a value
        // would be applied as something other than what was configured — 0.05 would spend 0.1 of free
        // VRAM. The validator fails the boot instead. Exactly 0.0 is the one value that legitimately
        // means "automatic" (not 0%), and it is accepted by the test below.
        List<string> invalid = new UpscalerConfig { VramUtilizationFraction = value }
            .FindInvalidSizeSettings()
            .ToList();

        Assert.Single(invalid);
        Assert.Contains(
            $"Upscaler:VramUtilizationFraction = {value}",
            invalid[0],
            StringComparison.Ordinal
        );
        Assert.Contains("between 0.1 and 1.0", invalid[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.1)]
    [InlineData(0.97)]
    [InlineData(1.0)]
    public void AcceptsVramUtilizationFractionsInRange(double value) =>
        Assert.Empty(
            new UpscalerConfig { VramUtilizationFraction = value }.FindInvalidSizeSettings()
        );

    [Fact]
    public void AcceptsValidPreprocessingSettings()
    {
        var config = new UpscalerConfig
        {
            SmartDownscaleFactor = 0.75,
            SmartDownscaleThreshold = 15.0,
            MaxDimensionBeforeUpscaling = 2048,
        };

        Assert.Empty(config.FindInvalidPreprocessingSettings());
    }

    [Fact]
    public void GrayscaleDetectionThreshold_DefaultsToTwelve()
    {
        // The value the legacy appstate2.json shipped, so an upgrade keeps its routing behaviour.
        Assert.Equal(12.0, new UpscalerConfig().GrayscaleDetectionThreshold);
    }

    [Theory]
    [InlineData(0.0)] // strict: any coloured pixel counts
    [InlineData(12.0)]
    [InlineData(24.0)] // the top of the legacy slider range
    public void AcceptsGrayscaleDetectionThresholdsInRange(double value) =>
        Assert.Empty(
            new UpscalerConfig
            {
                GrayscaleDetectionThreshold = value,
            }.FindInvalidPreprocessingSettings()
        );

    [Theory]
    [InlineData(-1.0)]
    [InlineData(24.5)]
    [InlineData(25.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void RejectsOutOfRangeGrayscaleDetectionThreshold(double value)
    {
        // The detector applies the configured value (its integer part per pixel, the value itself
        // in the final ratio), so an out-of-range one would route pages under a deadband no
        // operator asked for. Fail the boot like the other preprocessing ranges.
        List<string> invalid = new UpscalerConfig { GrayscaleDetectionThreshold = value }
            .FindInvalidPreprocessingSettings()
            .ToList();

        Assert.Single(invalid);
        Assert.Contains(
            "Upscaler:GrayscaleDetectionThreshold",
            invalid[0],
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void GrayscaleDetectionThreshold_AppliesEvenWhileSmartDownscaleIsOff()
    {
        // The detector runs whatever preprocessing runs, so its range check sits outside the
        // smart-downscale gate.
        var config = new UpscalerConfig
        {
            EnableSmartDownscale = false,
            GrayscaleDetectionThreshold = 25.0,
        };

        Assert.NotEmpty(config.FindInvalidPreprocessingSettings());
    }

    [Fact]
    public void IgnoresSmartDownscaleSettingsWhileTheFeatureIsDisabled()
    {
        // A nonsense value on a disabled feature is inert, matching ImageResizeService.Validate.
        var config = new UpscalerConfig
        {
            EnableSmartDownscale = false,
            SmartDownscaleFactor = 1.5,
            SmartDownscaleThreshold = 0,
        };

        Assert.Empty(config.FindInvalidPreprocessingSettings());
    }

    [Fact]
    public void RejectsAnOutOfRangeConversionQualityEvenWhileSmartDownscaleIsOff()
    {
        // libvips clamps or ignores an out-of-range q rather than erroring, so a typo'd quality
        // is silently applied as something other than what was configured. The rules apply
        // regardless of smart downscaling, so the check sits outside that feature's gate.
        var config = new UpscalerConfig
        {
            EnableSmartDownscale = false,
            ImageFormatConversionRules =
            [
                new ImageFormatConversionRule
                {
                    FromFormat = ".png",
                    ToFormat = ".webp",
                    Quality = 101,
                },
            ],
        };

        List<string> invalid = config.FindInvalidPreprocessingSettings().ToList();

        Assert.Single(invalid);
        Assert.Contains("Quality = 101", invalid[0], StringComparison.Ordinal);
        Assert.Contains("expected null or 1-100", invalid[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(100)]
    public void AcceptsConversionQualitiesInRange(int? quality) =>
        Assert.Empty(
            new UpscalerConfig
            {
                ImageFormatConversionRules =
                [
                    new ImageFormatConversionRule
                    {
                        FromFormat = ".png",
                        ToFormat = ".webp",
                        Quality = quality,
                    },
                ],
            }.FindInvalidPreprocessingSettings()
        );

    [Fact]
    public void RejectsAnUndefinedNumericBackend()
    {
        // A numeric value binds to an undefined enum member without an error, and the session
        // factory then disagrees with itself: the identity, the calibration fingerprint and the
        // logs say CPU while the Auto discovery attaches a GPU. Set by name or fail the boot.
        var config = new UpscalerConfig { PreferredGpuBackend = (GpuBackend)999 };

        List<string> invalid = config.FindInvalidGpuBackendSettings().ToList();

        Assert.Single(invalid);
        Assert.Contains("not a defined backend", invalid[0], StringComparison.Ordinal);
        Assert.Contains("by name", invalid[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(GpuBackend.Auto)]
    [InlineData(GpuBackend.CPU)]
    [InlineData(GpuBackend.WebGPU)]
    [InlineData(GpuBackend.CUDA)]
#pragma warning disable CS0618 // The obsolete aliases stay valid settings; they map forward.
    [InlineData(GpuBackend.ROCm)]
    [InlineData(GpuBackend.XPU)]
#pragma warning restore CS0618
    public void AcceptsEveryDefinedBackend(GpuBackend backend) =>
        Assert.Empty(
            new UpscalerConfig { PreferredGpuBackend = backend }.FindInvalidGpuBackendSettings()
        );

    [Theory]
    [InlineData(7)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void RejectsAnUndefinedAvifEncoder(int value)
    {
        // The same trade the GPU-backend check makes: a numeric value binds to an undefined enum
        // member without an error, and the encoder would then silently pick a branch no operator
        // asked for (an undefined AvifEncoder reads as neither NetVips nor a usable Av1Gpu).
        var config = new UpscalerConfig { AvifEncoder = (AvifEncoder)value };

        List<string> invalid = config.FindInvalidAvifEncoderSettings().ToList();

        Assert.Single(invalid);
        Assert.Contains("Upscaler:AvifEncoder", invalid[0], StringComparison.Ordinal);
        Assert.Contains("not a defined encoder", invalid[0], StringComparison.Ordinal);
        Assert.Contains("by name", invalid[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(-1)]
    public void RejectsAnUndefinedAvifChroma(int value)
    {
        var config = new UpscalerConfig { AvifGpuChroma = (AvifGpuChroma)value };

        List<string> invalid = config.FindInvalidAvifEncoderSettings().ToList();

        Assert.Single(invalid);
        Assert.Contains("Upscaler:AvifGpuChroma", invalid[0], StringComparison.Ordinal);
        Assert.Contains("not a defined chroma", invalid[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AvifEncoder.Auto)]
    [InlineData(AvifEncoder.NetVips)]
    [InlineData(AvifEncoder.Av1Gpu)]
    [InlineData(AvifGpuChroma.Auto)]
    [InlineData(AvifGpuChroma.Yuv420)]
    [InlineData(AvifGpuChroma.Yuv444)]
    public void AcceptsEveryDefinedAvifSetting(object value)
    {
        var config = value is AvifEncoder encoder
            ? new UpscalerConfig { AvifEncoder = encoder }
            : new UpscalerConfig { AvifGpuChroma = (AvifGpuChroma)value };

        Assert.Empty(config.FindInvalidAvifEncoderSettings());
    }

    [Fact]
    public void Validator_ReportsAnInvalidAvifEncoderWithTheOtherSettings()
    {
        // The validator aggregates every half, so an invalid encoder must not hide behind (or be
        // hidden by) the other settings — the boot reports them all at once.
        var validator = new UpscalerConfigValidator();
        var config = new UpscalerConfig
        {
            AvifEncoder = (AvifEncoder)99,
            SmartDownscaleFactor = 0.0,
        };

        ValidateOptionsResult result = validator.Validate(null, config);

        Assert.True(result.Failed);
        Assert.Contains("Upscaler:AvifEncoder", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains(
            "Upscaler:SmartDownscaleFactor",
            result.FailureMessage,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(9)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void RejectsAnOutOfRangeMaxCachedSessions(int value)
    {
        // The factory clamps an explicit value to 1 on non-CUDA backends and bounds it on CUDA,
        // so an out-of-range value would be applied as something other than what was configured —
        // the same trade-off the VRAM utilization fraction makes. Fail the boot instead.
        List<string> invalid = new UpscalerConfig { MaxCachedSessions = value }
            .FindInvalidSessionCacheSettings()
            .ToList();

        Assert.Single(invalid);
        Assert.Contains("Upscaler:MaxCachedSessions", invalid[0], StringComparison.Ordinal);
        Assert.Contains("expected 0 (automatic) or 1-8", invalid[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)] // automatic: 3 on CUDA, 1 elsewhere
    [InlineData(1)]
    [InlineData(8)]
    public void AcceptsMaxCachedSessionsInRange(int value) =>
        Assert.Empty(
            new UpscalerConfig { MaxCachedSessions = value }.FindInvalidSessionCacheSettings()
        );

    [Fact]
    public void ValidateResult_FailsForAnOutOfRangeMaxCachedSessions()
    {
        // The wiring half: the range check must be part of Validate's aggregation, not just a
        // helper nobody calls — an unset or in-range configuration must still pass.
        var validator = new UpscalerConfigValidator();

        ValidateOptionsResult result = validator.Validate(
            null,
            new UpscalerConfig { MaxCachedSessions = 9 }
        );

        Assert.True(result.Failed);
        Assert.Contains(
            "Upscaler:MaxCachedSessions",
            result.FailureMessage,
            StringComparison.Ordinal
        );
        Assert.Equal(
            ValidateOptionsResult.Success,
            validator.Validate(null, new UpscalerConfig { MaxCachedSessions = 0 })
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("16 GiB")]
    [InlineData("0")]
    [InlineData("512MiB")]
    [InlineData("1024")]
    [InlineData("1.5 GiB")]
    public void AcceptsUnsetAndValidSpoolSoftLimitSizes(string? value) =>
        Assert.Empty(new UpscalerConfig { SpoolSoftLimitBytes = value }.FindInvalidSizeSettings());

    [Theory]
    [InlineData("16 GiBX")]
    [InlineData("lots of room")]
    [InlineData("-1 GiB")]
    public void RejectsUnparseableSpoolSoftLimitSizes(string value)
    {
        List<string> invalid = new UpscalerConfig { SpoolSoftLimitBytes = value }
            .FindInvalidSizeSettings()
            .ToList();

        Assert.Single(invalid);
        Assert.Contains(
            $"Upscaler:SpoolSoftLimitBytes = \"{value}\"",
            invalid[0],
            StringComparison.Ordinal
        );
        Assert.Contains("expected a byte count or a size", invalid[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvedSpoolSoftLimitBytes_DefaultsParsesAndDisables()
    {
        // Unset falls back to the 16 GiB default; "0" means soft-limit cleanup is disabled;
        // an unparseable value (which the validator rejects at boot) also falls back rather than
        // silently meaning something else at the point of use.
        Assert.Equal(
            UpscalerConfig.DefaultSpoolSoftLimitBytes,
            new UpscalerConfig().ResolvedSpoolSoftLimitBytes
        );
        Assert.Equal(16L * 1024 * 1024 * 1024, UpscalerConfig.DefaultSpoolSoftLimitBytes);
        Assert.Equal(
            0,
            new UpscalerConfig { SpoolSoftLimitBytes = "0" }.ResolvedSpoolSoftLimitBytes
        );
        Assert.Equal(
            512L * 1024 * 1024,
            new UpscalerConfig { SpoolSoftLimitBytes = "512MiB" }.ResolvedSpoolSoftLimitBytes
        );
        Assert.Equal(
            UpscalerConfig.DefaultSpoolSoftLimitBytes,
            new UpscalerConfig { SpoolSoftLimitBytes = "garbage" }.ResolvedSpoolSoftLimitBytes
        );
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(256)]
    public void AcceptsPageLookaheadInRange(int value) =>
        Assert.Empty(new UpscalerConfig { PageLookahead = value }.FindInvalidPageSettings());

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(257)]
    [InlineData(int.MaxValue)]
    public void RejectsOutOfRangePageLookahead(int value)
    {
        List<string> invalid = new UpscalerConfig { PageLookahead = value }
            .FindInvalidPageSettings()
            .ToList();

        Assert.Single(invalid);
        Assert.Contains("Upscaler:PageLookahead", invalid[0], StringComparison.Ordinal);
        Assert.Contains("expected 1-256", invalid[0], StringComparison.Ordinal);
    }

    [Fact]
    public void PagePipelineDefaults()
    {
        var config = new UpscalerConfig();

        Assert.Equal(12, config.PageLookahead);
        Assert.True(config.PageGrouping);
        Assert.False(config.PreloadSessions);
        Assert.Equal("16 GiB", config.SpoolSoftLimitBytes);
    }

    [Fact]
    public void ValidateResult_FailsForAnOutOfRangePageLookahead()
    {
        var validator = new UpscalerConfigValidator();

        ValidateOptionsResult result = validator.Validate(
            null,
            new UpscalerConfig { PageLookahead = 0 }
        );

        Assert.True(result.Failed);
        Assert.Contains("Upscaler:PageLookahead", result.FailureMessage, StringComparison.Ordinal);
        Assert.Equal(
            ValidateOptionsResult.Success,
            validator.Validate(null, new UpscalerConfig { PageLookahead = 12 })
        );
    }
}
