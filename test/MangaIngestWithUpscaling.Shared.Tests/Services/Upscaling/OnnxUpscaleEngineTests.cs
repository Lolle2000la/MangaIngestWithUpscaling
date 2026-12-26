using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.ImageProcessing;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using NetVips;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

public class OnnxUpscaleEngineTests : IDisposable
{
    private readonly string _tempDir;

    public OnnxUpscaleEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"onnx_engine_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void SelectModel_DirectoryNotFound_ThrowsDirectoryNotFoundException()
    {
        string nonExistent = Path.Combine(_tempDir, "does_not_exist");
        Assert.Throws<DirectoryNotFoundException>(() =>
            OnnxUpscaleEngine.SelectModel(nonExistent, isGrayscale: true, height: 1200, scale: 2)
        );
    }

    [Fact]
    public void SelectModel_NoOnnxFiles_ThrowsFileNotFoundException()
    {
        Assert.Throws<FileNotFoundException>(() =>
            OnnxUpscaleEngine.SelectModel(_tempDir, isGrayscale: true, height: 1200, scale: 2)
        );
    }

    [Theory]
    [InlineData(1000, "2x_MangaJaNai_1200p_v1.onnx")]
    [InlineData(1250, "2x_MangaJaNai_1200p_v1.onnx")]
    [InlineData(1300, "2x_MangaJaNai_1300p_v1.onnx")]
    [InlineData(1400, "2x_MangaJaNai_1400p_v1.onnx")]
    [InlineData(1500, "2x_MangaJaNai_1500p_v1.onnx")]
    [InlineData(1600, "2x_MangaJaNai_1600p_v1.onnx")]
    [InlineData(1920, "2x_MangaJaNai_1920p_v1.onnx")]
    [InlineData(2200, "2x_MangaJaNai_2048p_v1.onnx")]
    public void SelectModel_Grayscale_SelectsTargetResolution(int height, string expectedFile)
    {
        string[] modelFiles =
        [
            "2x_MangaJaNai_1200p_v1.onnx",
            "2x_MangaJaNai_1300p_v1.onnx",
            "2x_MangaJaNai_1400p_v1.onnx",
            "2x_MangaJaNai_1500p_v1.onnx",
            "2x_MangaJaNai_1600p_v1.onnx",
            "2x_MangaJaNai_1920p_v1.onnx",
            "2x_MangaJaNai_2048p_v1.onnx",
            "2x_IllustrationJaNai_V3detail_v1.onnx",
        ];

        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        string selected = OnnxUpscaleEngine.SelectModel(
            _tempDir,
            isGrayscale: true,
            height: height,
            scale: 2
        );
        Assert.Equal(Path.Combine(_tempDir, expectedFile), selected);
    }

    [Fact]
    public void SelectModel_Color_PrefersDetailOverDenoiseAndStandard()
    {
        string[] modelFiles =
        [
            "2x_IllustrationJaNai_V1_v1.onnx",
            "2x_IllustrationJaNai_V2standard_v1.onnx",
            "2x_IllustrationJaNai_V3denoise_v1.onnx",
            "2x_IllustrationJaNai_V3detail_v1.onnx",
            "2x_MangaJaNai_1200p_v1.onnx",
        ];

        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        string selected = OnnxUpscaleEngine.SelectModel(
            _tempDir,
            isGrayscale: false,
            height: 1200,
            scale: 2
        );
        Assert.Equal(Path.Combine(_tempDir, "2x_IllustrationJaNai_V3detail_v1.onnx"), selected);
    }

    [Fact]
    public void SelectModel_Color_PrefersFdatMOverDat2Bf16()
    {
        string[] modelFiles =
        [
            "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
            "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx",
        ];

        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        string selected = OnnxUpscaleEngine.SelectModel(
            _tempDir,
            isGrayscale: false,
            height: 1200,
            scale: 4
        );
        Assert.Equal(
            Path.Combine(_tempDir, "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx"),
            selected
        );
    }

    [Fact]
    public void SelectModel_Grayscale_FallbackToGenericMangaJaNai()
    {
        File.WriteAllText(Path.Combine(_tempDir, "2x_MangaJaNai_generic.onnx"), "dummy");
        File.WriteAllText(Path.Combine(_tempDir, "2x_IllustrationJaNai_V1.onnx"), "dummy");

        string selected = OnnxUpscaleEngine.SelectModel(
            _tempDir,
            isGrayscale: true,
            height: 1200,
            scale: 2
        );
        Assert.Equal(Path.Combine(_tempDir, "2x_MangaJaNai_generic.onnx"), selected);
    }

    [Theory]
    [InlineData("4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx")]
    [InlineData("4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx")]
    [InlineData("4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx")]
    public void SelectModelCandidates_OrdersTheFp16CopyBeforeTheFp32One(string fp16Name)
    {
        // Both precisions are installed where WebGPU is the provider, because it cannot run the
        // transformer architectures in fp16. The smaller file has to come first, so an accelerator
        // that can run it never pays for the fp32 copy, and a device that cannot still has one.
        string fp32Name = ModelFileNames.Resolve(fp16Name, ModelFileNames.Fp32Suffix);
        File.WriteAllText(Path.Combine(_tempDir, fp16Name), "dummy");
        File.WriteAllText(Path.Combine(_tempDir, fp32Name), "dummy");

        IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: false,
            height: 1600,
            scale: 4
        );

        Assert.True(
            candidates.ToList().IndexOf(Path.Combine(_tempDir, fp16Name))
                < candidates.ToList().IndexOf(Path.Combine(_tempDir, fp32Name)),
            "the fp16 copy should be preferred over the fp32 one"
        );
    }

    [Theory]
    [InlineData("4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx")]
    [InlineData("4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx")]
    [InlineData("4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx")]
    public void SelectModelCandidates_OrdersTheFp32CopyFirstWhenFp16IsOff(string fp16Name)
    {
        // UseFp16 = false has to reach inference, not just the download step: the engine runs whichever
        // file it picks here, and EngineIdentity records the same precision. Preferring the fp16 copy
        // anyway would run fp16 while the identity said fp32 — contradicting the operator's setting and
        // letting two workers that agree on the identity disagree on the pixels.
        string fp32Name = ModelFileNames.Resolve(fp16Name, ModelFileNames.Fp32Suffix);
        File.WriteAllText(Path.Combine(_tempDir, fp16Name), "dummy");
        File.WriteAllText(Path.Combine(_tempDir, fp32Name), "dummy");

        IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: false,
            height: 1600,
            scale: 4,
            architecturePreference: null,
            useFp16: false
        );

        Assert.True(
            candidates.ToList().IndexOf(Path.Combine(_tempDir, fp32Name))
                < candidates.ToList().IndexOf(Path.Combine(_tempDir, fp16Name)),
            "the fp32 copy should be preferred when fp16 is switched off"
        );
    }

    [Theory]
    [InlineData("4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx")]
    [InlineData("4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx")]
    public void SelectModelCandidates_GrayscaleOrdersTheFp32CopyFirstWhenFp16IsOff(string fp16Name)
    {
        // The grayscale branch of the ladder used to add its matches in raw ordinal order, where
        // the fp16 file name sorts first, so a grayscale page ran the fp16 copy while the colour
        // path and EngineIdentity recorded fp32 — the exact bypass the colour branch's ranking
        // exists to prevent. Every rung of the grayscale ladder orders by the requested precision,
        // and the IllustrationJaNai row covers the grayscale fallback rung as well.
        string fp32Name = ModelFileNames.Resolve(fp16Name, ModelFileNames.Fp32Suffix);
        File.WriteAllText(Path.Combine(_tempDir, fp16Name), "dummy");
        File.WriteAllText(Path.Combine(_tempDir, fp32Name), "dummy");

        IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: true,
            height: 1600,
            scale: 4,
            architecturePreference: null,
            useFp16: false
        );

        Assert.True(
            candidates.ToList().IndexOf(Path.Combine(_tempDir, fp32Name))
                < candidates.ToList().IndexOf(Path.Combine(_tempDir, fp16Name)),
            "the fp32 copy should be preferred when fp16 is switched off, on grayscale pages too"
        );
    }

    [Fact]
    public void SelectModelCandidates_Grayscale_HonorsTheArchitecturePreference()
    {
        // A grayscale page has no version ladder, so the architecture order is the only ordering the
        // preference can apply — but it still has to apply it, the way the colour path and
        // EngineIdentity do. Before the fix the grayscale branch ordered only by ArchRank, so with
        // both copies present the file-name order picked ESRGAN regardless of the setting.
        File.WriteAllText(
            Path.Combine(_tempDir, "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx"),
            "dummy"
        );
        File.WriteAllText(
            Path.Combine(_tempDir, "4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx"),
            "dummy"
        );

        IReadOnlyList<string> byDefault = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: true,
            height: 1600,
            scale: 4
        );
        Assert.Equal(
            "4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx",
            Path.GetFileName(byDefault[0])
        );

        IReadOnlyList<string> promotedEsrgan = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: true,
            height: 1600,
            scale: 4,
            ModelArchitecturePreference.Resolve("ESRGAN")
        );
        Assert.Equal(
            "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx",
            Path.GetFileName(promotedEsrgan[0])
        );
    }

    [Fact]
    public void SelectModel_ReturnsTheExpectedTopPreferenceForEachImageKind()
    {
        // SelectModel is defined as SelectModelCandidates(...)[0], so comparing the two (the old
        // body) re-ran the same deterministic function twice and could never fail. Pin the actual
        // winner for a directory whose naming rules give a known answer instead, so a change to the
        // resolution ladder or the architecture ordering has to break one of these.
        string[] modelFiles =
        [
            "4x_MangaJaNai_1600p_v1.onnx",
            "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx",
            "4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx",
            "4x_IllustrationJaNai_V3denoise_DAT2_27k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
            "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx",
        ];
        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        // Height 1600 lands in the 1600p bucket and a grayscale page prefers MangaJaNai, so the
        // 1600p MangaJaNai model wins over every IllustrationJaNai one.
        Assert.Equal(
            Path.Combine(_tempDir, "4x_MangaJaNai_1600p_v1.onnx"),
            OnnxUpscaleEngine.SelectModel(_tempDir, isGrayscale: true, height: 1600, scale: 4)
        );

        // Colour prefers V3detail and, within it, FDAT_M over the other architectures, so the
        // fp16 FDAT_M copy is the top preference.
        Assert.Equal(
            Path.Combine(_tempDir, "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx"),
            OnnxUpscaleEngine.SelectModel(_tempDir, isGrayscale: false, height: 1600, scale: 4)
        );
    }

    [Fact]
    public void SelectModelCandidates_Color_KeepsAV1ModelAfterTheTransformerOnes()
    {
        // Regression: every 4x IllustrationJaNai transformer model returns NaN on WebGPU, so the
        // only model that survives on that provider is the V1 ESRGAN. It has to be reachable
        // after all of them are rejected, which it is only because the versions are ordered.
        string[] modelFiles =
        [
            "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx",
            "4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx",
            "4x_IllustrationJaNai_V3denoise_DAT2_27k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
            "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx",
        ];
        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: false,
            height: 1600,
            scale: 4
        );

        string v1 = Assert.Single(candidates, c =>
            Path.GetFileName(c).Contains("V1_ESRGAN", StringComparison.OrdinalIgnoreCase)
        );
        int v1Rank = candidates.ToList().IndexOf(v1);
        foreach (string transformer in modelFiles.Where(f => !f.Contains("V1_ESRGAN")))
        {
            int rank = candidates.ToList().IndexOf(Path.Combine(_tempDir, transformer));
            Assert.True(
                rank >= 0 && rank < v1Rank,
                $"{transformer} should be preferred over {v1} but ranked {rank} vs {v1Rank}"
            );
        }
    }

    [Fact]
    public void SelectModelCandidates_PromotedArchitecture_IsPreferredWithinEachVersion()
    {
        // The architecture order is configurable, and FDAT_XL is the candidate most worth promoting:
        // at its default rank it sits behind FDAT_M, ESRGAN and SPAN, so it is only reached when all
        // three are missing. Promoted, it has to win inside a version — the version order stays the
        // outer one, so V3detail's FDAT_M still beats V3denoise's FDAT_XL.
        string[] modelFiles =
        [
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
            "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_fp16.onnx",
            "4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp16.onnx",
            "4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_fp16.onnx",
        ];
        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        IReadOnlyList<string> byDefault = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: false,
            height: 1600,
            scale: 4
        );
        Assert.Equal(
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
            Path.GetFileName(byDefault[0])
        );

        IReadOnlyList<string> promoted = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: false,
            height: 1600,
            scale: 4,
            ModelArchitecturePreference.Resolve("FDAT_XL")
        );
        Assert.Equal(
            "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_fp16.onnx",
            Path.GetFileName(promoted[0])
        );

        int detailFdatM = promoted
            .ToList()
            .IndexOf(Path.Combine(_tempDir, "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx"));
        int denoiseFdatXl = promoted
            .ToList()
            .IndexOf(
                Path.Combine(_tempDir, "4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_fp16.onnx")
            );
        Assert.True(
            detailFdatM >= 0 && detailFdatM < denoiseFdatXl,
            "the version order is the outer one, so V3detail's FDAT_M must precede V3denoise's FDAT_XL"
        );
        Assert.Equal(4, promoted.Count);
    }

    [Fact]
    public void SelectModelCandidates_PartialPreference_StillOffersEveryModel()
    {
        // A partial list re-ranks instead of filtering: an architecture the setting does not name
        // keeps its built-in position after the named ones, so naming one architecture cannot
        // silently drop every other model.
        string[] modelFiles =
        [
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx",
            "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx",
            "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx",
        ];
        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: false,
            height: 1600,
            scale: 4,
            ModelArchitecturePreference.Resolve("DAT2")
        );

        Assert.Equal(
            "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx",
            Path.GetFileName(candidates[0])
        );
        Assert.Equal(3, candidates.Count);
    }

    [Fact]
    public void SelectModelCandidates_IncludesEveryModelInTheDirectory()
    {
        // The fallback must never run out of candidates: if the last model also fails, the page
        // has to fail loudly rather than silently go black.
        string[] modelFiles =
        [
            "4x_MangaJaNai_1600p_v1.onnx",
            "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx",
            "unrelated_model.onnx",
        ];
        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale: false,
            height: 1600,
            scale: 4
        );

        foreach (string file in modelFiles)
        {
            Assert.Contains(Path.Combine(_tempDir, file), candidates);
        }
    }

    [Fact]
    public void IsGrayscale_SingleBand_ReturnsTrue()
    {
        using var img = Image.Black(10, 10, bands: 1);
        Assert.True(OnnxUpscaleEngine.IsGrayscale(img));
    }

    [Fact]
    public void IsGrayscale_RgbEqualChannels_ReturnsTrue()
    {
        // 3 bands with uniform gray 128
        using var r = Image.Black(10, 10).Linear([1], [128]);
        using var g = Image.Black(10, 10).Linear([1], [128]);
        using var b = Image.Black(10, 10).Linear([1], [128]);
        using var rgb = r.Bandjoin(g).Bandjoin(b);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(rgb));
    }

    [Fact]
    public void IsGrayscale_RgbColoredChannels_ReturnsFalse()
    {
        using var r = Image.Black(10, 10).Linear([1], [255]);
        using var g = Image.Black(10, 10).Linear([1], [0]);
        using var b = Image.Black(10, 10).Linear([1], [0]);
        using var rgb = r.Bandjoin(g).Bandjoin(b);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(rgb));
    }

    [Fact]
    public void IsGrayscale_RgbJpegChromaNoise_ReturnsTrue()
    {
        // 100x100 image mostly 128 gray, but with minor channel divergence simulating JPEG compression noise (max diff = 5, mean diff < 0.1)
        byte[] rBytes = new byte[100 * 100];
        byte[] gBytes = new byte[100 * 100];
        byte[] bBytes = new byte[100 * 100];
        Array.Fill(rBytes, (byte)128);
        Array.Fill(gBytes, (byte)128);
        Array.Fill(bBytes, (byte)128);
        // Introduce small noise in a single pixel
        rBytes[0] = 133; // diff = 5

        using var r = Image.NewFromMemory(rBytes, 100, 100, 1, NetVips.Enums.BandFormat.Uchar);
        using var g = Image.NewFromMemory(gBytes, 100, 100, 1, NetVips.Enums.BandFormat.Uchar);
        using var b = Image.NewFromMemory(bBytes, 100, 100, 1, NetVips.Enums.BandFormat.Uchar);
        using var rgb = r.Bandjoin(g).Bandjoin(b);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(rgb));
    }

    [Fact]
    public void IsGrayscale_GrayPageWithSmallColorSplash_ReturnsTrue()
    {
        // Regression: the old max-diff heuristic rejected any page holding a saturated pixel
        // whose channel difference exceeded 25, so a grayscale page with a small colour splash
        // or logo was misrouted to the colour IllustrationJaNai model. The legacy area-averaged
        // rule weighs the splash against the whole page instead: 25 splash pixels out of 10000
        // leave the ratio far below the threshold.
        using var page = GrayPageWithRedSplash();

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_UniformChannelDiffAtThreshold_ReturnsTrue()
    {
        // |r-g| = |r-b| = 12 with the default deadband of 12: every saturating difference is 0,
        // so the ratio is 0 no matter how large the page is.
        using var page = UniformColorPage(140, 128, 128);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_StrongColorPage_ReturnsFalse()
    {
        // Solid (200, 100, 100): each pixel contributes 88 + 88 + 0 past the deadband, so the
        // ratio is 176/3 ~ 58.7, far above the 12/12 = 1 limit.
        using var page = UniformColorPage(200, 100, 100);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Theory]
    [InlineData(5, 12.0, true)] // diff 5 within the deadband: free
    [InlineData(5, 4.0, false)] // diff 5 past the deadband: 2 per pixel, ratio 2/3 > 4/12
    [InlineData(13, 12.0, true)] // diff 13 past the deadband, but ratio 2/3 <= 12/12
    public void IsGrayscale_ThresholdDeadband_FollowsTheLegacyFormula(
        int diff,
        double threshold,
        bool expected
    )
    {
        using var page = UniformColorPage((byte)(128 + diff), 128, 128);

        Assert.Equal(expected, OnnxUpscaleEngine.IsGrayscale(page, threshold));
    }

    [Fact]
    public void IsGrayscale_ThresholdZeroRejectsASingleColourSplash()
    {
        // threshold 0 is strict: the 5x5 splash contributes 255 + 255 + 0 = 510 per pixel, so
        // the ratio is 12750/30000 = 0.425 > 0 and the page is not grayscale.
        using var page = GrayPageWithRedSplash();

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page, 0));
    }

    [Fact]
    public void IsGrayscale_PureBlackAndWhitePages_ReturnTrue()
    {
        // Deliberate deviation from the Python original, which returned False when no pixel was
        // countable (a division-by-zero guard rather than a decision): blank pages carry no
        // colour to route on, and the grayscale model is the right home for them.
        using var black = UniformColorPage(0, 0, 0);
        using var white = UniformColorPage(255, 255, 255);
        using var mixed = HalfBlackHalfWhitePage();

        Assert.True(OnnxUpscaleEngine.IsGrayscale(black));
        Assert.True(OnnxUpscaleEngine.IsGrayscale(white));
        Assert.True(OnnxUpscaleEngine.IsGrayscale(mixed));
    }

    [Fact]
    public void IsGrayscale_SplashPageRoutesToTheGrayscaleModel()
    {
        // The regression at the routing seam it actually caused: the splash page classifies
        // grayscale, and the candidate ladder for a grayscale page starts with MangaJaNai — the
        // old max-diff heuristic sent this very page to the colour IllustrationJaNai model.
        string[] modelFiles =
        [
            "2x_MangaJaNai_1200p_v1.onnx",
            "2x_IllustrationJaNai_V3detail_v1.onnx",
        ];
        foreach (var file in modelFiles)
        {
            File.WriteAllText(Path.Combine(_tempDir, file), "dummy");
        }

        using var page = GrayPageWithRedSplash();
        bool isGrayscale = OnnxUpscaleEngine.IsGrayscale(page);
        Assert.True(isGrayscale);

        IReadOnlyList<string> candidates = OnnxUpscaleEngine.SelectModelCandidates(
            _tempDir,
            isGrayscale,
            height: 1200,
            scale: 2
        );

        Assert.Equal(Path.Combine(_tempDir, "2x_MangaJaNai_1200p_v1.onnx"), candidates[0]);
    }

    [Fact]
    public void IsGrayscale_FourBandUntaggedPage_ClassifiesLikeItsThreeBandEquivalent()
    {
        // A 4-band NewFromMemory image is Multiband with no alpha (verified against the bundled
        // libvips), so it reaches the normalisation branch that cuts the page to its first three
        // colour bands. The gray and the splash live in those bands; the filler band must not
        // sway the verdict, and the classification must match the 3-band page's.
        using var threeBand = GrayPageWithRedSplash();
        using var fourBand = GrayPageWithRedSplash(bandCount: 4);

        bool three = OnnxUpscaleEngine.IsGrayscale(threeBand);
        bool four = OnnxUpscaleEngine.IsGrayscale(fourBand);

        Assert.True(three);
        Assert.Equal(three, four);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void IsGrayscale_BandsPastTheThreeColourBands_AreCutNotMisread(int bandCount)
    {
        // Regression: the normalisation cut the page to its colour bands with ExtractBand(0, 2) —
        // whose second argument is the number of bands to take, not an end index — so the buffer
        // held two bands while the pixel loop stepped by three and read across pair boundaries.
        // Uniform (200, 200, 100) is a colour page: the third band differs by 100. Dropping that
        // band left the old code reading bands 0-1 as uniform gray and calling the page grayscale.
        using var page = MultibandPage(10, bandCount, 200, 200, 100);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_SixteenBitColourPage_IsNotSaturatedAway()
    {
        // 60000/30000/30000 is a salmon page. A bare Cast to Uchar saturates every channel to
        // 255, all pixels are skipped as pure white, counted == 0, and the page is routed to
        // the grayscale model; colourspace rescales it to 234/117/117, whose divergence (210
        // per pixel past the deadband) is far beyond the 12/12 = 1 limit.
        using var page = Rgb16Page(10, 60000, 30000, 30000);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_SixteenBitUniformGrayPage_IsGrayscale()
    {
        // 32768/32768/32768 is genuine mid-grey: colourspace rescales it to 128/128/128, uniform
        // across the page, so the ratio stays 0. Sanity check, not a discriminator: under the
        // saturating Cast every pixel collapses to pure white, is skipped, and the counted == 0
        // rule still returns true — the discriminating counterpart is
        // IsGrayscale_SixteenBitColourPage_IsNotSaturatedAway.
        using var page = Rgb16Page(10, 32768, 32768, 32768);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_SplashInALaterStrip_StillGrayscale()
    {
        // Sanity check, not a discriminator: the splash is 25 saturated pixels in 360000, so the
        // whole-page ratio stays far below the limit even with the splash counted — and a
        // first-strip-only detector passes too, because the first strip is uniform gray here.
        // What this pins is that a small later splash does not flip the verdict and that the
        // second strip's rows are read without inventing divergence out of the grey rows. The
        // first-strip-only failure mode is caught by
        // IsGrayscale_SaturatedColourEntirelyAfterTheFirstStrip_IsColour, where the colour
        // dominates the whole-page ratio.
        using var page = GrayPageWithRedSplash(size: 600, splashTop: 550);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_ColourBandAcrossTheStripBoundary_IsColour()
    {
        // The inverse: a colour band straddling the 512-row strip boundary (rows 500-519), so the
        // whole-page ratio (~3.1) counts its rows across both strips. Note what this does not
        // catch: the band bleeds into the first strip, whose 12 coloured rows alone push the
        // first-strip-only ratio to ~2.2, past the limit — a first-strip-only detector still
        // returns false here (that failure mode is caught by
        // IsGrayscale_SaturatedColourEntirelyAfterTheFirstStrip_IsColour). What the straddle pins
        // is that the boundary rows are measured at all: a tiling that skipped the boundary
        // window — neither strip carrying its half of the band — would see uniform gray.
        const int width = 100;
        const int height = 600;
        byte[] rgb = new byte[width * height * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = 128;
            rgb[i + 1] = 128;
            rgb[i + 2] = 128;
        }

        for (int y = 500; y < 520; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 3;
                rgb[offset] = 200;
                rgb[offset + 1] = 50;
                rgb[offset + 2] = 50;
            }
        }

        using var page = Image.NewFromMemory(rgb, width, height, 3, NetVips.Enums.BandFormat.Uchar);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_SaturatedColourEntirelyAfterTheFirstStrip_IsColour()
    {
        // 600 rows: rows 0-511 are uniform gray 128 — the detector's first 512-row strip in its
        // entirety — and rows 512-599 are saturated pure red. A detector that only ever weighed
        // the first strip (or any prefix ending at the boundary) sees gray only and calls the
        // page grayscale; the whole-page ratio is (88 rows x 486) / (3 x 600 rows) ~ 23.8, far
        // past the 12/12 = 1 limit. Unlike the boundary-straddling test above, nothing in the
        // first strip hints at the colour, so only a whole-page measurement passes.
        const int width = 8;
        const int height = 600;
        byte[] rgb = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 3;
                rgb[offset] = y < 512 ? (byte)128 : (byte)255;
                rgb[offset + 1] = y < 512 ? (byte)128 : (byte)0;
                rgb[offset + 2] = y < 512 ? (byte)128 : (byte)0;
            }
        }

        using var page = Image.NewFromMemory(rgb, width, height, 3, NetVips.Enums.BandFormat.Uchar);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));

        // The same page truncated to its first 512 rows is grayscale: the red rows are what flip
        // the verdict, not the page height or the strip machinery itself.
        using var firstStrip = page.Crop(0, 0, width, 512);
        Assert.True(OnnxUpscaleEngine.IsGrayscale(firstStrip));
    }

    [Fact]
    public void IsGrayscale_GrayPageWithAlpha_IsGrayscale()
    {
        // A 4-band Srgb page with alpha — the shape a real RGBA PNG loads as. The detector drops
        // the alpha band (keeping the colour stored under it) and measures the RGB.
        using var srgb = UniformColorPage(128, 128, 128);
        using var page = srgb.AddAlpha();
        Assert.Equal(4, page.Bands);
        Assert.True(page.HasAlpha());

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_GrayPageWithRedSplashAndAlpha_IsGrayscale()
    {
        // The splash page under alpha: 25 saturated pixels out of 10000 still leave the ratio
        // far below the limit once the alpha band is dropped.
        using var page = GrayPageWithRedSplash().AddAlpha();
        Assert.True(page.HasAlpha());

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_StrongColourPageWithAlpha_IsColour()
    {
        // Dropping the alpha band must not wash the colour out: the page stored under it is
        // saturated, and the verdict matches the same page without alpha.
        using var srgb = UniformColorPage(200, 100, 100);
        using var page = srgb.AddAlpha();
        Assert.True(page.HasAlpha());

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_ScrgbGrayPage_IsGrayscale()
    {
        // Linear-light (Scrgb) float page: colourspace back to sRGB restores the genuine 8-bit
        // values (128/128/128 round-trips exactly), so the page measures as gray. Sanity check,
        // not a discriminator: under the truncating Cast every channel collapses to 0, every pixel
        // is skipped as pure black, and the counted == 0 rule still returns true — the
        // discriminating counterpart is IsGrayscale_ScrgbColourPage_IsColour.
        using var srgb = UniformColorPage(128, 128, 128);
        using var page = srgb.Colourspace(NetVips.Enums.Interpretation.Scrgb);
        Assert.Equal(3, page.Bands);
        Assert.Equal(NetVips.Enums.BandFormat.Float, page.Format);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_ScrgbColourPage_IsColour()
    {
        // The scrgb round trip is exact, so (200, 100, 100) is still (200, 100, 100) when the
        // detector measures it. Under the truncating Cast every channel would collapse to 0,
        // every pixel would be skipped as pure black, and the page would count as colourless.
        using var srgb = UniformColorPage(200, 100, 100);
        using var page = srgb.Colourspace(NetVips.Enums.Interpretation.Scrgb);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_CmykGrayPage_IsGrayscale()
    {
        // A dark subtle tint (50, 45, 45) is gray within the deadband: in sRGB every channel pair
        // differs by at most 5. The CMYK round trip is where this discriminates: it returns about
        // (49, 47, 46) — still gray — but a detector that skipped the Colourspace conversion and
        // measured the raw CMYK bands would see them amplified relative to sRGB, about
        // (37, 25, 111), a ratio of ~45 far past the limit. Plain gray 128 cannot discriminate
        // that way: its raw CMYK first three bands (4, 0, 3) sit inside the deadband too.
        using var srgb = UniformColorPage(50, 45, 45);
        using var page = srgb.Colourspace(NetVips.Enums.Interpretation.Cmyk);
        Assert.Equal(4, page.Bands);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_CmykColourPage_IsColour()
    {
        // (200, 100, 100) survives the CMYK round trip as about (199, 99, 99): still far past
        // the limit, so the page is colour. Not a discriminator for the Colourspace branch on its
        // own: the raw CMYK first three bands (0, 163, 125) measure as colour too (ratio ~97), so
        // the verdict holds under either path — it pins the colour side of the pair.
        using var srgb = UniformColorPage(200, 100, 100);
        using var page = srgb.Colourspace(NetVips.Enums.Interpretation.Cmyk);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_LabGrayPage_IsGrayscale()
    {
        // Lab is 3-band float; the round trip restores 128/128/128 exactly, so the page measures
        // as gray.
        using var srgb = UniformColorPage(128, 128, 128);
        using var page = srgb.Colourspace(NetVips.Enums.Interpretation.Lab);
        Assert.Equal(3, page.Bands);
        Assert.Equal(NetVips.Enums.BandFormat.Float, page.Format);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_LabColourPage_IsColour()
    {
        // The Lab round trip is exact for (200, 100, 100), so the page is still colour.
        using var srgb = UniformColorPage(200, 100, 100);
        using var page = srgb.Colourspace(NetVips.Enums.Interpretation.Lab);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_UntaggedSixteenBitGrayPage_IsGrayscale()
    {
        // A 4-band Ushort NewFromMemory page is untagged (Multiband) with no alpha: its samples
        // are raw 16-bit values, the shape the model-input path also puts through Colourspace
        // (it only skips 3-band Srgb). The colourspace rescales 32768 to 128: uniform gray,
        // ratio 0. Sanity check, not a discriminator: under the saturating Cast every sample
        // above 255 collapses to 255, every pixel is skipped as pure white, and the counted == 0
        // rule still returns true — the discriminating counterpart is
        // IsGrayscale_UntaggedSixteenBitColourPage_IsColour.
        using var page = MultibandUshortPage(10, 32768, 32768, 32768);

        Assert.True(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_UntaggedSixteenBitColourPage_IsColour()
    {
        // The discriminator for the untagged-16-bit branch: 60000/30000/30000 rescales to
        // 234/117/117, whose divergence (210 per pixel past the deadband) is far beyond the
        // 12/12 = 1 limit. Without the branch the saturating Cast collapses every channel above
        // 255 to 255, the page reads as uniform white, nothing is counted, and it would be
        // called gray.
        using var page = MultibandUshortPage(10, 60000, 30000, 30000);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Fact]
    public void IsGrayscale_PastelLowChromaColourPage_ReturnsFalse()
    {
        // (200, 190, 180) is a low-chroma pastel, but the red-blue difference of 20 exceeds
        // the default deadband of 12 and contributes 8 per pixel: the ratio is 8/3 ~ 2.67,
        // past the 12/12 = 1 limit, so the page is colour.
        using var page = UniformColorPage(200, 190, 180);

        Assert.False(OnnxUpscaleEngine.IsGrayscale(page));
    }

    [Theory]
    [InlineData(138, true)] // diff 9, deadband 8: two pairs contribute 1 each, ratio 2/3 == 8/12
    [InlineData(139, false)] // diff 10: two pairs contribute 2 each, ratio 4/3 > 8/12
    public void IsGrayscale_RatioLimitIsInclusive(int red, bool expected)
    {
        // Pins the <= in diffSum / (3 * counted) <= threshold / 12: at threshold 8 the limit
        // is exactly 2/3, and a uniform (red, 129, 129) page lands right on it when the red
        // difference is 9.
        using var page = UniformColorPage((byte)red, 129, 129);

        Assert.Equal(expected, OnnxUpscaleEngine.IsGrayscale(page, threshold: 8));
    }

    [Fact]
    public void ReuseOrPlanTileSplit_KeepsThePlanAcrossABudgetWobble()
    {
        // The measured case: consecutive 1125x1600 pages of one model, the second planned against a
        // budget a hair lower. Without stickiness that flip changes the grid, which changes the padded
        // tensor shape, which releases and rebuilds the cached session — for a sub-1% budget move.
        const string model = "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx";
        var engine = new OnnxUpscaleEngine(
            Substitute.For<IOnnxSessionFactory>(),
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        long budget = 8407L * 1024 * 1024;
        OnnxTiler.TileSplit first = engine.ReuseOrPlanTileSplit(
            model,
            1125,
            1600,
            4,
            budget,
            0,
            isFp16: true,
            profile: null
        );

        // A budget one byte below the plan's own predicted peak: the planner cannot keep that plan, so
        // this is exactly the flip the log showed — asserted rather than assumed, because a premise
        // that quietly stops holding would make this test pass for the wrong reason.
        long knifeEdge = OnnxTiler.PredictTilePeakBytes(first, 4, model, 0, true, null) - 1;
        Assert.NotEqual(
            first,
            OnnxTiler.PlanTileSplit(1125, 1600, 4, model, knifeEdge, 0, true, null)
        );

        Assert.Equal(
            first,
            engine.ReuseOrPlanTileSplit(
                model,
                1125,
                1600,
                4,
                knifeEdge,
                0,
                isFp16: true,
                profile: null
            )
        );
    }

    [Fact]
    public void ReuseOrPlanTileSplit_ReplansWhenTheBudgetReallyShrinks()
    {
        // The tolerance is 5%. A budget that halves is not a wobble, and the memory-pressure descent is
        // a backstop rather than a substitute for planning against it.
        const string model = "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx";
        var engine = new OnnxUpscaleEngine(
            Substitute.For<IOnnxSessionFactory>(),
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        engine.ReuseOrPlanTileSplit(model, 1125, 1600, 4, 8407L * 1024 * 1024, 0, true, null);

        Assert.Equal(
            OnnxTiler.PlanTileSplit(1125, 1600, 4, model, 2000L * 1024 * 1024, 0, true, null),
            engine.ReuseOrPlanTileSplit(
                model,
                1125,
                1600,
                4,
                2000L * 1024 * 1024,
                0,
                isFp16: true,
                profile: null
            )
        );
    }

    [Fact]
    public void ReuseOrPlanTileSplit_ReplansForAnotherPageSizeOrModel()
    {
        // The stickiness is per model and per page size: a landscape page or the next candidate model
        // gets its own plan rather than inheriting one that was chosen for a different geometry.
        const string model = "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx";
        const string otherModel = "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx";
        var engine = new OnnxUpscaleEngine(
            Substitute.For<IOnnxSessionFactory>(),
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        long budget = 8407L * 1024 * 1024;
        engine.ReuseOrPlanTileSplit(model, 1125, 1600, 4, budget, 0, true, null);

        Assert.Equal(
            OnnxTiler.PlanTileSplit(1347, 960, 4, model, budget, 0, true, null),
            engine.ReuseOrPlanTileSplit(model, 1347, 960, 4, budget, 0, isFp16: true, profile: null)
        );
        Assert.Equal(
            OnnxTiler.PlanTileSplit(1125, 1600, 4, otherModel, budget, 0, true, null),
            engine.ReuseOrPlanTileSplit(
                otherModel,
                1125,
                1600,
                4,
                budget,
                0,
                isFp16: true,
                profile: null
            )
        );
    }

    [Fact]
    public void ReuseOrPlanTileSplit_ReplansWhenTheShapeWasMeasuredToCostMoreThanThePlanAssumed()
    {
        // The comparison has to use the *current* prediction rather than the figure the plan was chosen
        // with. A shape's measured footprint arrives after the first page that ran it, and the log
        // showed the sticky line reporting the analytic 3356 MB while the page itself reported the
        // 4386 MB that shape had since been measured at. Here the measurement puts the plan over the
        // budget, so it has to be re-planned instead of kept on the stale figure.
        const string model = "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx";
        var engine = new OnnxUpscaleEngine(
            Substitute.For<IOnnxSessionFactory>(),
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        long budget = 8407L * 1024 * 1024;
        OnnxTiler.TileSplit first = engine.ReuseOrPlanTileSplit(
            model,
            1125,
            1600,
            4,
            budget,
            0,
            isFp16: true,
            profile: null
        );

        // A measurement 20% above the budget: inside the band the planner accepts as plausible, well
        // outside the 5% the sticky plan tolerates. The analytic figure the plan was chosen with fits
        // the budget by construction, so without the fresh prediction this would be kept.
        (int paddedWidth, int paddedHeight) = OnnxTiler.UniformTileTensorShape(first);
        var profile = new DeviceMemoryProfile();
        profile.Models[DeviceMemoryProfile.ModelKey(model, 0)] = new ModelMemoryProfile
        {
            ObservedTilePeaks = new Dictionary<string, long>
            {
                [DeviceMemoryProfile.ObservedShapeKey(4, paddedWidth, paddedHeight)] =
                    budget * 6 / 5,
            },
        };

        Assert.NotEqual(
            first,
            engine.ReuseOrPlanTileSplit(
                model,
                1125,
                1600,
                4,
                budget,
                0,
                isFp16: true,
                profile: profile
            )
        );
    }

    [Fact]
    public async Task UpscaleFileAsync_MissingInputFile_ThrowsFileNotFoundException()
    {
        var sessionFactory = Substitute.For<IOnnxSessionFactory>();
        var config = Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir });
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            engine.UpscaleFileAsync(
                Path.Combine(_tempDir, "missing.png"),
                Path.Combine(_tempDir, "out.png"),
                scale: 2,
                CompressionFormat.Webp,
                quality: 80,
                CancellationToken.None
            )
        );
    }

    [Fact]
    public async Task UpscaleCbzAsync_MissingInputFile_ThrowsFileNotFoundException()
    {
        var sessionFactory = Substitute.For<IOnnxSessionFactory>();
        var config = Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir });
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            engine.UpscaleCbzAsync(
                Path.Combine(_tempDir, "missing.cbz"),
                Path.Combine(_tempDir, "out.cbz"),
                scale: 2,
                CompressionFormat.Webp,
                quality: 80,
                progress: null,
                CancellationToken.None
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileAsync_UpscalesImageSuccessfully()
    {
        // The full path from a file on disk to an upscaled file on disk: vips decode, RGB flatten,
        // the tiler and the encoder — the layers above the ones OnnxTilerTests covers individually.
        // Both inputs used to come from the gitignored test_data/ directory, which is why this test
        // never ran on a clean checkout. A generated model and a generated image exercise the same
        // path, so the seam between the tiler and the image codecs stays covered.
        const int width = 64;
        const int height = 90;
        const int scale = 2;
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, width, height);

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        string outputPath = Path.Combine(_tempDir, "upscaled.webp");
        await engine.UpscaleFileAsync(
            inputPath,
            outputPath,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None
        );

        Assert.True(File.Exists(outputPath));
        using var outImg = Image.NewFromFile(outputPath);
        Assert.Equal(width * scale, outImg.Width);
        Assert.Equal(height * scale, outImg.Height);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileStagedAsync_TheThresholdOverride_ChoosesTheModelTheThresholdSelects()
    {
        // The streamed-chapter path hands the engine the threshold the server resolved for the
        // chapter. A page of (13, 12, 11) is grayscale under the default 12 — every channel
        // difference sits inside the deadband — and colour under 0, where the same differences
        // weigh 4/3 past the limit. The override must therefore decide which of two
        // differently-named models the page runs on: ignoring it (the pre-override behaviour)
        // would run both pages on the grayscale model.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(
            _tempDir,
            scale,
            fileName: "2x_MangaJaNai_1200p_v1.onnx"
        );
        TinyOnnxModel.WriteNearestUpscaler(
            _tempDir,
            scale,
            fileName: "2x_IllustrationJaNai_V1_v1.onnx"
        );

        string inputPath = Path.Combine(_tempDir, "input.png");
        using (var page = UniformColorPage(13, 12, 11, size: 90))
        {
            // PNG, not JPEG: the verdict turns on exact byte values, and JPEG would smear them.
            page.WriteToFile(inputPath);
        }

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        // 90 rows keep the page in the 1200p bucket the grayscale ladder names first.
        Task defaultWrite = await engine.UpscaleFileStagedAsync(
            inputPath,
            Path.Combine(_tempDir, "default.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None
        );
        await defaultWrite;

        Assert.Equal(
            "2x_MangaJaNai_1200p_v1.onnx",
            Path.GetFileName(engine.LastObservedUpscaleSession?.ModelPath)
        );

        Task overrideWrite = await engine.UpscaleFileStagedAsync(
            inputPath,
            Path.Combine(_tempDir, "override.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None,
            grayscaleDetectionThreshold: 0
        );
        await overrideWrite;

        Assert.Equal(
            "2x_IllustrationJaNai_V1_v1.onnx",
            Path.GetFileName(engine.LastObservedUpscaleSession?.ModelPath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileStagedAsync_NullThresholdOverride_UsesTheEngineConfiguredThreshold()
    {
        // The staged path resolves the override against the engine's own configuration:
        // grayscaleDetectionThreshold ?? config. A null override must therefore fall through to
        // the configured threshold, not to the detector's default of 12. With the config at 0,
        // the (13, 12, 11) page is colour — its channel differences weigh 4/3 past the 0 limit —
        // and must run the colour model; a hard-coded fallback would route it to the grayscale
        // model instead.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(
            _tempDir,
            scale,
            fileName: "2x_MangaJaNai_1200p_v1.onnx"
        );
        TinyOnnxModel.WriteNearestUpscaler(
            _tempDir,
            scale,
            fileName: "2x_IllustrationJaNai_V1_v1.onnx"
        );

        string inputPath = Path.Combine(_tempDir, "input.png");
        using (var page = UniformColorPage(13, 12, 11, size: 90))
        {
            // PNG, not JPEG: the verdict turns on exact byte values, and JPEG would smear them.
            page.WriteToFile(inputPath);
        }

        var config = Options.Create(
            new UpscalerConfig
            {
                ModelsDirectory = _tempDir,
                UseCPU = true,
                GrayscaleDetectionThreshold = 0,
            }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        // No override argument: the null default must resolve through the engine configuration.
        Task write = await engine.UpscaleFileStagedAsync(
            inputPath,
            Path.Combine(_tempDir, "configured.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None
        );
        await write;

        Assert.Equal(
            "2x_IllustrationJaNai_V1_v1.onnx",
            Path.GetFileName(engine.LastObservedUpscaleSession?.ModelPath)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileStagedWithMetadataAsync_CapturesResolvedModelAndRunFacts()
    {
        // The metadata must describe the run that actually happened: the model file the ladder
        // resolved to (here a shipped name, so the enum maps too), the decoded dimensions, the
        // scale, the routing decision and the engine version — not a guess made before inference.
        const int width = 64;
        const int height = 90;
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(
            _tempDir,
            scale,
            fileName: "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"
        );
        // 64x90 solid colour: clearly colour under any threshold, and non-square so the
        // width/height assertions cannot pass by swapping the two. (CreateTestJpeg's noise is
        // three copies of one plane — R=G=B — which the detector correctly calls grayscale.)
        string inputPath = WriteSolidColorPng(_tempDir, width, height);

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        string outputPath = Path.Combine(_tempDir, "upscaled.webp");
        DateTime before = DateTime.UtcNow;
        StagedUpscaleResult staged = await engine.UpscaleFileStagedWithMetadataAsync(
            inputPath,
            outputPath,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None
        );
        await staged.Write;
        DateTime after = DateTime.UtcNow;

        // The engine's staged path always captures metadata; a null here would be a contract break.
        PageUpscaleMetadata metadata = staged.Metadata!;
        Assert.Equal("2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx", metadata.ModelFileName);
        Assert.Equal(UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, metadata.Model);
        Assert.Equal(EngineIdentity.BuildVersion(), metadata.UpscalerVersion);
        // The engine runs on both sides of a distributed upscale and cannot know which; the
        // persister stamps the side.
        Assert.Equal(UpscaleExecutionSide.Unknown, metadata.ExecutionSide);
        Assert.NotNull(metadata.UpscaledAtUtc);
        Assert.Equal(DateTimeKind.Utc, metadata.UpscaledAtUtc!.Value.Kind);
        Assert.InRange(metadata.UpscaledAtUtc.Value, before, after);
        Assert.Equal(width, metadata.OriginalWidth);
        Assert.Equal(height, metadata.OriginalHeight);
        // No preprocessing was supplied: the preprocessed dimensions are the decoded ones.
        Assert.Equal(width, metadata.PreprocessedWidth);
        Assert.Equal(height, metadata.PreprocessedHeight);
        Assert.Equal(width * scale, metadata.UpscaledWidth);
        Assert.Equal(height * scale, metadata.UpscaledHeight);
        Assert.Equal(ScaleFactor.TwoX, metadata.ScaleFactor);
        Assert.Null(metadata.MaxDimension);
        Assert.Null(metadata.MaxDimensionSelected);
        Assert.Null(metadata.MaxDimensionApplied);
        Assert.Null(metadata.SmartDownscaleFactor);
        Assert.False(metadata.IsGrayscale);
        // A standalone page has no chapter position; the streamed caller stamps its manifest index.
        Assert.Equal(0, metadata.PageIndex);
        // The encoding snapshot is the run's own: the format/quality arguments this call encoded
        // with. A standalone page has no archive context, so the entry names stay null — only the
        // whole-CBZ path and the streamed worker fill them.
        Assert.Equal(CompressionFormat.Webp, metadata.CompressionFormat);
        Assert.Equal(80, metadata.Quality);
        Assert.Null(metadata.SourceEntryName);
        Assert.Null(metadata.OutputEntryName);

        Assert.True(File.Exists(outputPath));
        using var outImg = Image.NewFromFile(outputPath);
        Assert.Equal(width * scale, outImg.Width);
        Assert.Equal(height * scale, outImg.Height);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileStagedWithMetadataAsync_CustomModelFile_RecordsFileNameAndUnknownModel()
    {
        // A custom model file is not one of the shipped names: the enum must stay Unknown, but the
        // file name is always recorded so the run remains traceable to the file that produced it.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, 40, 40);

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        StagedUpscaleResult staged = await engine.UpscaleFileStagedWithMetadataAsync(
            inputPath,
            Path.Combine(_tempDir, "upscaled.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None
        );
        await staged.Write;

        Assert.Equal(UpscaleModel.Unknown, staged.Metadata.Model);
        Assert.Equal("tiny-upscaler.onnx", staged.Metadata.ModelFileName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileStagedWithMetadataAsync_ThresholdOverride_RecordsTheModelThatActuallyRan()
    {
        // The threshold override decides which rung of the ladder runs the page; the metadata must
        // report that outcome (including the fallback to the second candidate), not the first
        // candidate the selection would have tried.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(
            _tempDir,
            scale,
            fileName: "2x_MangaJaNai_1200p_v1.onnx"
        );
        TinyOnnxModel.WriteNearestUpscaler(
            _tempDir,
            scale,
            fileName: "2x_IllustrationJaNai_V1_v1.onnx"
        );

        string inputPath = Path.Combine(_tempDir, "input.png");
        using (var page = UniformColorPage(13, 12, 11, size: 90))
        {
            page.WriteToFile(inputPath);
        }

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        // (13, 12, 11) sits inside the default 12 deadband: grayscale, so the grayscale ladder's
        // MangaJaNai model runs first.
        StagedUpscaleResult grayscaleRun = await engine.UpscaleFileStagedWithMetadataAsync(
            inputPath,
            Path.Combine(_tempDir, "grayscale.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None
        );
        await grayscaleRun.Write;
        Assert.Equal("2x_MangaJaNai_1200p_v1.onnx", grayscaleRun.Metadata.ModelFileName);
        Assert.True(grayscaleRun.Metadata.IsGrayscale);

        // Under a 0 threshold the same page is colour: the ladder falls through to the
        // IllustrationJaNai model, and the metadata must follow the page to it.
        StagedUpscaleResult colourRun = await engine.UpscaleFileStagedWithMetadataAsync(
            inputPath,
            Path.Combine(_tempDir, "colour.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None,
            grayscaleDetectionThreshold: 0
        );
        await colourRun.Write;
        Assert.Equal("2x_IllustrationJaNai_V1_v1.onnx", colourRun.Metadata.ModelFileName);
        Assert.False(colourRun.Metadata.IsGrayscale);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileStagedWithMetadataAsync_CopiesPreprocessingFieldsAndKeepsDecodedDimsAsFallback()
    {
        // Preprocessing resized the page 200x300 down to 100x150 and the engine decoded the
        // resized file: the metadata copies preprocessing's original and preprocessed dimensions
        // and its max-dimension/smart-downscale decisions, while the upscaled dimensions come from
        // what the engine actually decoded and scaled.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, 100, 150);
        PreprocessedPageMetadata preprocessing = new(
            EntryName: "page.jpg",
            Width: 100,
            Height: 150,
            IsGrayscale: null,
            HasConfidence: true,
            OriginalWidth: 200,
            OriginalHeight: 300,
            MaxDimension: 1000,
            MaxDimensionSelected: true,
            MaxDimensionApplied: false,
            SmartDownscaleFactor: 0.5
        );

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        StagedUpscaleResult staged = await engine.UpscaleFileStagedWithMetadataAsync(
            inputPath,
            Path.Combine(_tempDir, "upscaled.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None,
            preprocessing: preprocessing
        );
        await staged.Write;

        PageUpscaleMetadata metadata = staged.Metadata!;
        Assert.Equal(200, metadata.OriginalWidth);
        Assert.Equal(300, metadata.OriginalHeight);
        Assert.Equal(100, metadata.PreprocessedWidth);
        Assert.Equal(150, metadata.PreprocessedHeight);
        // The engine decoded the 100x150 file and scaled it: 200x300 out.
        Assert.Equal(200, metadata.UpscaledWidth);
        Assert.Equal(300, metadata.UpscaledHeight);
        Assert.Equal(1000, metadata.MaxDimension);
        Assert.Equal(true, metadata.MaxDimensionSelected);
        Assert.Equal(false, metadata.MaxDimensionApplied);
        Assert.Equal(0.5, metadata.SmartDownscaleFactor);
        Assert.Equal(ScaleFactor.TwoX, metadata.ScaleFactor);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileStagedWithMetadataAsync_ConsecutivePages_EachCarriesItsOwnMetadata()
    {
        // Two pages on one engine instance, each with different preprocessing: the second page's
        // metadata must describe the second page only. A shared or mutated metadata object would
        // leak the first page's decisions into the second.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, 100, 150);
        PreprocessedPageMetadata first = new(
            EntryName: "page.jpg",
            Width: 100,
            Height: 150,
            IsGrayscale: null,
            OriginalWidth: 200,
            OriginalHeight: 300,
            MaxDimension: 1000,
            MaxDimensionSelected: true,
            MaxDimensionApplied: false,
            SmartDownscaleFactor: 0.5
        );
        PreprocessedPageMetadata second = new(
            EntryName: "page.jpg",
            Width: 100,
            Height: 150,
            IsGrayscale: null,
            OriginalWidth: 100,
            OriginalHeight: 150,
            MaxDimension: 2000,
            MaxDimensionSelected: false,
            MaxDimensionApplied: true,
            SmartDownscaleFactor: null
        );

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        StagedUpscaleResult firstRun = await engine.UpscaleFileStagedWithMetadataAsync(
            inputPath,
            Path.Combine(_tempDir, "first.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None,
            preprocessing: first
        );
        await firstRun.Write;
        StagedUpscaleResult secondRun = await engine.UpscaleFileStagedWithMetadataAsync(
            inputPath,
            Path.Combine(_tempDir, "second.webp"),
            scale,
            CompressionFormat.Webp,
            quality: 80,
            CancellationToken.None,
            preprocessing: second
        );
        await secondRun.Write;

        Assert.Equal(200, firstRun.Metadata.OriginalWidth);
        Assert.Equal(1000, firstRun.Metadata.MaxDimension);
        Assert.Equal(true, firstRun.Metadata.MaxDimensionSelected);
        Assert.Equal(false, firstRun.Metadata.MaxDimensionApplied);
        Assert.Equal(0.5, firstRun.Metadata.SmartDownscaleFactor);

        // The second page ran without a resize and without smart downscale: none of the first
        // page's decisions may survive into it.
        Assert.Equal(100, secondRun.Metadata.OriginalWidth);
        Assert.Equal(150, secondRun.Metadata.OriginalHeight);
        Assert.Equal(2000, secondRun.Metadata.MaxDimension);
        Assert.Equal(false, secondRun.Metadata.MaxDimensionSelected);
        Assert.Equal(true, secondRun.Metadata.MaxDimensionApplied);
        Assert.Null(secondRun.Metadata.SmartDownscaleFactor);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileAsync_RunsEveryPageOnOneInferenceThreadOfItsOwn()
    {
        // ONNX Runtime's CUDA provider allocates a per-thread context the first time a thread runs a
        // session (~74 MB on an RTX 5070 Ti), and the page used to run on whichever pool thread
        // Task.Run picked — so a chapter paid that again for every thread it touched, measured as
        // 7712 -> 8738 MB over 24 pages. The engine now pins the tiler (and the model probe) to the
        // executor's thread; this pins that the pinning happens at the engine's own seam.
        const int width = 64;
        const int height = 90;
        const int scale = 2;
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, width, height);

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        var runs = new List<(int ThreadId, string? ThreadName)>();
        OnnxTiler.RunImplOverride.Value = (session, input) =>
        {
            lock (runs)
            {
                runs.Add((Environment.CurrentManagedThreadId, Thread.CurrentThread.Name));
            }

            return session.Run([input]);
        };

        try
        {
            for (int page = 0; page < 3; page++)
            {
                await engine.UpscaleFileAsync(
                    inputPath,
                    Path.Combine(_tempDir, $"thread-{page}.webp"),
                    scale,
                    CompressionFormat.Webp,
                    quality: 80,
                    CancellationToken.None
                );
            }
        }
        finally
        {
            OnnxTiler.RunImplOverride.Value = null!;
        }

        // The probe runs on the first page and every page runs its tile; all of it must land on the
        // executor's thread, including the probe, whose context the pages then reuse.
        Assert.True(runs.Count >= 3, $"expected at least one run per page, saw {runs.Count}");
        Assert.Single(runs.Select(run => run.ThreadId).Distinct());
        Assert.All(runs, run => Assert.Equal("onnx-inference", run.ThreadName));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileAsync_RetriesOnTheNextProviderWhenTheWholeLadderFails()
    {
        // A provider can attach cleanly, pass the 256 px probe, and still fail on a real page — a
        // kernel it does not implement for the operating shape, for instance. Every candidate then
        // fails structurally, and without this the chapter is permanently stuck: the verdicts are
        // stored per device fingerprint, so a later process lands on the same provider and the same
        // verdicts. The engine abandons the provider once and retries the page on the next one.
        const int width = 64;
        const int height = 90;
        const int scale = 2;
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, width, height);

        GpuBackend backend = GpuBackend.CUDA;
        int demotions = 0;
        using var session = new InferenceSession(modelPath);
        var factory = Substitute.For<IOnnxSessionFactory>();
        factory.GetEffectiveBackend().Returns(_ => backend);
        factory.GetOrCreateSession(Arg.Any<string>()).Returns(session);
        // The capacity-one metadata probe leases the default-namespace session; NSubstitute does
        // not run the interface's default AcquireSession implementation, so answer the lease.
        factory
            .AcquireSession(Arg.Any<string>(), Arg.Any<string?>())
            .Returns(_ => new SessionLease(session, created: false, release: null));
        factory
            .DemoteBackend(GpuBackend.CUDA)
            .Returns(_ =>
            {
                demotions++;
                backend = GpuBackend.WebGPU;
                return GpuBackend.WebGPU;
            });

        var engine = new OnnxUpscaleEngine(
            factory,
            Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }),
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        OnnxTiler.RunImplOverride.Value = (runSession, input) =>
        {
            if (backend == GpuBackend.CUDA)
            {
                throw new ModelContractMismatchException(
                    "the provider does not implement this graph at this shape"
                );
            }

            return runSession.Run([input]);
        };

        string outputPath = Path.Combine(_tempDir, "demoted.webp");
        try
        {
            await engine.UpscaleFileAsync(
                inputPath,
                outputPath,
                scale,
                CompressionFormat.Webp,
                quality: 80,
                TestContext.Current.CancellationToken
            );
        }
        finally
        {
            OnnxTiler.RunImplOverride.Value = null!;
        }

        Assert.True(
            File.Exists(outputPath),
            "the page must complete on the provider it fell back to"
        );
        Assert.Equal(1, demotions);
        Assert.Equal(GpuBackend.WebGPU, backend);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileAsync_SuccessfulRunReplacesDestinationAndLeavesNoStagingFile()
    {
        // The encode is staged next to the destination and moved on completion, so the success path
        // leaves neither the old destination nor the staging file. Note this only covers the happy
        // path: the move itself removes the staged file, so it cannot observe the finally-block
        // cleanup. That cleanup is guarded separately by
        // UpscaleFileAsync_WhenTheFinalMoveFails_DeletesTheStagingFileAndLeavesTheDestinationUntouched.
        const int width = 64;
        const int height = 90;
        const int scale = 2;
        string modelPath = TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, width, height);
        string outputPath = Path.Combine(_tempDir, "upscaled.webp");

        // A previous, complete output that the new one must replace.
        File.WriteAllText(outputPath, "previous-output");

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await engine.UpscaleFileAsync(
            inputPath,
            outputPath,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            TestContext.Current.CancellationToken
        );

        using var outImg = Image.NewFromFile(outputPath);
        Assert.Equal(width * scale, outImg.Width);
        Assert.Equal(height * scale, outImg.Height);

        // Nothing of the staging shape may survive a completed chapter.
        Assert.DoesNotContain(Directory.EnumerateFiles(_tempDir), p =>
            p.EndsWith(".tmp", StringComparison.Ordinal)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleFileAsync_WhenTheFinalMoveFails_DeletesTheStagingFileAndLeavesTheDestinationUntouched()
    {
        // The success path moves the staged file onto the destination, so the move itself removes
        // the staging file and the finally-block File.Delete never has anything to do — removing
        // that delete would leave the success-path test green. To exercise the cleanup, the final
        // move has to fail *after* the encoder has written the staged file. Pointing the destination
        // at an existing non-empty directory does that, because File.Move cannot replace a
        // directory; the staging file must then be gone and the destination untouched.
        const int width = 64;
        const int height = 90;
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string inputPath = CreateTestJpeg(_tempDir, width, height);

        string destination = Path.Combine(_tempDir, "upscaled-destination");
        Directory.CreateDirectory(destination);
        string sentinel = Path.Combine(destination, "previous-output.txt");
        File.WriteAllText(sentinel, "previous-output");

        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        using var sessionFactory = new OnnxSessionFactory(
            config,
            NullLogger<OnnxSessionFactory>.Instance
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        Exception? failure = await Record.ExceptionAsync(() =>
            engine.UpscaleFileAsync(
                inputPath,
                destination,
                scale,
                CompressionFormat.Webp,
                quality: 80,
                TestContext.Current.CancellationToken
            )
        );

        // A failure anywhere before the write stage (candidate selection, inference) surfaces as
        // InvalidOperationException/FileNotFoundException, so requiring an IO/permission error pins
        // the failure to File.Move and proves the staged file had been written by then. The exact
        // type is platform-dependent: rename(2) reports EISDIR for a file onto a directory.
        Assert.True(
            failure is IOException or UnauthorizedAccessException,
            "expected the final move onto a directory to fail, got: "
                + $"{failure?.GetType().Name ?? "no exception"}: {failure?.Message}"
        );

        // Only the finally-block File.Delete can remove this; the failed move left it behind.
        Assert.DoesNotContain(Directory.EnumerateFiles(_tempDir), p =>
            p.EndsWith(".tmp", StringComparison.Ordinal)
        );
        Assert.True(Directory.Exists(destination));
        Assert.Equal("previous-output", File.ReadAllText(sentinel));
    }

    [Theory]
    [InlineData("Chapter 5.cbz")]
    [InlineData("upscaled.webp")]
    public void PartialPath_WhenGivenAChapterOrPageDestination_ReturnsASweepableSiblingName(
        string fileName
    )
    {
        // Both staging sites (the whole CBZ and a single page) go through this helper, and the
        // dot-prefixed ".tmp" shape is the only one TempSiblingPath.IsReplacementName reclaims.
        string destination = Path.Combine(_tempDir, "Volume 1", fileName);

        string staging = OnnxUpscaleEngine.PartialPath(destination);

        string name = Path.GetFileName(staging);
        // Same directory, so the publish stays a same-volume rename and is atomic.
        Assert.Equal(Path.GetDirectoryName(destination), Path.GetDirectoryName(staging));
        Assert.StartsWith(".", name, StringComparison.Ordinal);
        Assert.EndsWith(".tmp", name, StringComparison.Ordinal);
        // Deriving from the destination keeps a leftover identifiable while it exists.
        Assert.Contains(
            Path.GetFileNameWithoutExtension(destination),
            name,
            StringComparison.Ordinal
        );
        // Never a name the ingest scanner reads as a chapter, which matches on ".cbz".
        Assert.False(name.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PartialPath_WhenCalledTwice_ReturnsDistinctNames()
    {
        // Two chapters published into the same directory, or a retry of the same one, must not share
        // a staging file: the second writer would otherwise truncate a file the first still moves.
        string destination = Path.Combine(_tempDir, "Chapter 5.cbz");

        string first = OnnxUpscaleEngine.PartialPath(destination);
        string second = OnnxUpscaleEngine.PartialPath(destination);

        Assert.NotEqual(first, second);
        Assert.EndsWith(".tmp", second, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_SameStemInputs_KeepsBothPages()
    {
        // 001.jpg and 001.png both map to 001.webp. A zip allows duplicate entry names and a
        // name-keyed reader keeps only one of them, so the second page must be disambiguated
        // rather than silently overwritten.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string input = CreateImageCbz(
            _tempDir,
            "same-stem.cbz",
            ("001.jpg", 64, 90),
            ("001.png", 48, 60)
        );
        string output = Path.Combine(_tempDir, "same-stem-out.cbz");

        using OnnxSessionFactory sessionFactory = CreateCpuSessionFactory(_tempDir);
        OnnxUpscaleEngine engine = CreateEngine(sessionFactory, _tempDir);
        await engine.UpscaleCbzAsync(
            input,
            output,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            progress: null,
            CancellationToken.None
        );

        using ZipArchive archive = ZipFile.OpenRead(output);
        List<ZipArchiveEntry> pages = archive.Entries.Where(e => e.Name.Length > 0).ToList();
        Assert.Equal(2, pages.Count);
        Assert.Equal(2, pages.Select(e => e.FullName).Distinct(StringComparer.Ordinal).Count());

        // Both source contents survived: the two pages keep their distinct aspect ratios.
        List<(int Width, int Height)> sizes = pages.Select(ReadEntrySize).ToList();
        Assert.Contains((64 * scale, 90 * scale), sizes);
        Assert.Contains((48 * scale, 60 * scale), sizes);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_OrdersPagesNaturally()
    {
        // Ordinal order would give 1, 10, 2; page sequence is content-critical, so it must be
        // 1, 2, 10.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string input = CreateImageCbz(
            _tempDir,
            "order.cbz",
            ("1.png", 20, 30),
            ("2.png", 20, 30),
            ("10.png", 20, 30)
        );
        string output = Path.Combine(_tempDir, "order-out.cbz");

        using OnnxSessionFactory sessionFactory = CreateCpuSessionFactory(_tempDir);
        OnnxUpscaleEngine engine = CreateEngine(sessionFactory, _tempDir);
        await engine.UpscaleCbzAsync(
            input,
            output,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            progress: null,
            CancellationToken.None
        );

        using ZipArchive archive = ZipFile.OpenRead(output);
        List<string> names = archive
            .Entries.Where(e => e.Name.Length > 0)
            .Select(e => e.FullName)
            .ToList();
        Assert.Equal(["1.webp", "2.webp", "10.webp"], names);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_UnloadableCandidate_IsSkippedNotFatal()
    {
        // Candidate selection appends every .onnx as a last resort, so one corrupt file can be
        // probed. Its probe failure must skip it, not abort the page, when a working candidate
        // follows. "aaa_" sorts it ahead of the generated model so it is the one probed first.
        const int scale = 2;
        File.WriteAllBytes(
            Path.Combine(_tempDir, "aaa_corrupt.onnx"),
            System.Text.Encoding.UTF8.GetBytes("this is not an onnx model")
        );
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string input = CreateImageCbz(_tempDir, "bad-model.cbz", ("1.png", 32, 40));
        string output = Path.Combine(_tempDir, "bad-model-out.cbz");

        using OnnxSessionFactory sessionFactory = CreateCpuSessionFactory(_tempDir);
        OnnxUpscaleEngine engine = CreateEngine(sessionFactory, _tempDir);
        await engine.UpscaleCbzAsync(
            input,
            output,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            progress: null,
            CancellationToken.None
        );

        Assert.True(File.Exists(output));
        using ZipArchive archive = ZipFile.OpenRead(output);
        ZipArchiveEntry page = Assert.Single(archive.Entries, e => e.Name.Length > 0);
        Assert.Equal((32 * scale, 40 * scale), ReadEntrySize(page));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpscaleCbzAsync_ArchiveOfOnlyUnsafeEntries_ProducesAnEmptyArchive()
    {
        // An entry name that could escape the archive must never reach the output. With no safe page
        // there is nothing to upscale, so this exercises the guard without needing a model.
        string input = CreateImageCbz(_tempDir, "unsafe-only.cbz", ("../evil.png", 8, 8));
        string output = Path.Combine(_tempDir, "unsafe-only-out.cbz");

        var sessionFactory = Substitute.For<IOnnxSessionFactory>();
        var config = Options.Create(new UpscalerConfig { ModelsDirectory = _tempDir });
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await engine.UpscaleCbzAsync(
            input,
            output,
            scale: 2,
            CompressionFormat.Webp,
            quality: 80,
            progress: null,
            CancellationToken.None
        );

        Assert.True(File.Exists(output));
        using ZipArchive archive = ZipFile.OpenRead(output);
        Assert.Empty(archive.Entries);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpscaleCbzAsync_FailedChapter_ReleasesTheDeviceBeforeItPropagates()
    {
        // The release used to sit on the success path only, so a chapter that failed — a decode error,
        // or a grid the tiler could not run — kept its session, and every buffer the provider had
        // grown for it, alive into its own retry; the next chapter then planned its budget against
        // memory the process did not own. The streamed path releases in a finally for the same reason.
        // A garbage image entry makes the failure deterministic, with no model and no device.
        string input = Path.Combine(_tempDir, "corrupt-page.cbz");
        using (ZipArchive archive = ZipFile.Open(input, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("1.png");
            using Stream stream = entry.Open();
            stream.Write("this is not a png"u8);
        }
        string output = Path.Combine(_tempDir, "corrupt-page-out.cbz");

        var sessionFactory = Substitute.For<IOnnxSessionFactory>();
        sessionFactory.GetEffectiveBackend().Returns(GpuBackend.CPU);
        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = _tempDir, UseCPU = true }
        );
        var engine = new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );

        await Assert.ThrowsAnyAsync<Exception>(() =>
            engine.UpscaleCbzAsync(
                input,
                output,
                scale: 2,
                CompressionFormat.Webp,
                quality: 80,
                progress: null,
                CancellationToken.None
            )
        );

        Assert.False(File.Exists(output), "a failed chapter must not publish an archive");
        sessionFactory.Received(1).ReleaseCachedSessions();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_DropsEntriesThatCouldEscapeTheArchive()
    {
        // "../evil.*" and an absolute path would be preserved verbatim by
        // Path.ChangeExtension/CreateEntry, and a reader extracting the result could be made to write
        // outside its target. Only the safe page and the safe non-image entry may survive.
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string input = CreateImageCbz(
            _tempDir,
            "unsafe.cbz",
            ("../evil.png", 20, 30),
            ("/absolute.png", 20, 30),
            ("ok/001.png", 20, 30)
        );
        using (ZipArchive update = ZipFile.Open(input, ZipArchiveMode.Update))
        {
            WriteTextEntry(update, "../evil.xml", "<evil/>");
            WriteTextEntry(update, "ComicInfo.xml", "<ComicInfo/>");
        }

        string output = Path.Combine(_tempDir, "unsafe-out.cbz");
        using OnnxSessionFactory sessionFactory = CreateCpuSessionFactory(_tempDir);
        OnnxUpscaleEngine engine = CreateEngine(sessionFactory, _tempDir);
        await engine.UpscaleCbzAsync(
            input,
            output,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            progress: null,
            CancellationToken.None
        );

        using ZipArchive archive = ZipFile.OpenRead(output);
        List<string> names = archive.Entries.Select(e => e.FullName).ToList();
        Assert.Equal(2, names.Count);
        Assert.Contains("ok/001.webp", names);
        Assert.Contains("ComicInfo.xml", names);
        Assert.DoesNotContain(names, n => n.Contains("..", StringComparison.Ordinal));
        Assert.DoesNotContain(names, n => Path.IsPathRooted(n));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpscaleCbzAsync_PreservesAPageNameWithAWindowsIllegalCharacter()
    {
        // The source image is extracted to a temp file named by its page index, not by the entry
        // name, so a name Windows cannot create ("a:b.jpg") neither fails on Windows nor changes the
        // output name (which the archive can hold on any OS).
        const int scale = 2;
        TinyOnnxModel.WriteNearestUpscaler(_tempDir, scale);
        string input = CreateImageCbz(_tempDir, "colon.cbz", ("a:b.png", 20, 30));
        string output = Path.Combine(_tempDir, "colon-out.cbz");

        using OnnxSessionFactory sessionFactory = CreateCpuSessionFactory(_tempDir);
        OnnxUpscaleEngine engine = CreateEngine(sessionFactory, _tempDir);
        await engine.UpscaleCbzAsync(
            input,
            output,
            scale,
            CompressionFormat.Webp,
            quality: 80,
            progress: null,
            CancellationToken.None
        );

        using ZipArchive archive = ZipFile.OpenRead(output);
        ZipArchiveEntry page = Assert.Single(archive.Entries, e => e.Name.Length > 0);
        Assert.Equal("a:b.webp", page.FullName);
        Assert.Equal((20 * scale, 30 * scale), ReadEntrySize(page));
    }

    private static void WriteTextEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using Stream stream = entry.Open();
        using var writer = new StreamWriter(stream);
        writer.Write(content);
    }

    /// <summary>
    /// Builds a CPU engine against a real <see cref="OnnxSessionFactory"/> so the whole path —
    /// decode, probe, inference, encode — runs, as it does in production.
    /// </summary>
    private static OnnxUpscaleEngine CreateEngine(
        OnnxSessionFactory sessionFactory,
        string modelsDirectory
    )
    {
        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = modelsDirectory, UseCPU = true }
        );
        return new OnnxUpscaleEngine(
            sessionFactory,
            config,
            Substitute.For<IDeviceMemoryCalibrator>(),
            NullLogger<OnnxUpscaleEngine>.Instance
        );
    }

    private static OnnxSessionFactory CreateCpuSessionFactory(string modelsDirectory)
    {
        var config = Options.Create(
            new UpscalerConfig { ModelsDirectory = modelsDirectory, UseCPU = true }
        );
        return new OnnxSessionFactory(config, NullLogger<OnnxSessionFactory>.Instance);
    }

    /// <summary>
    /// Writes a CBZ whose entries are fresh noisy images of the requested size. The source files
    /// live in a subdirectory so they cannot be mistaken for models by candidate selection.
    /// </summary>
    private static string CreateImageCbz(
        string directory,
        string fileName,
        params (string EntryName, int Width, int Height)[] pages
    )
    {
        string sourceDir = Path.Combine(directory, $"cbz_src_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sourceDir);
        string path = Path.Combine(directory, fileName);
        using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string entryName, int width, int height) in pages)
        {
            using var noise = Image
                .Gaussnoise(width, height, mean: 128, sigma: 40)
                .Cast(Enums.BandFormat.Uchar);
            using var rgb = noise.Bandjoin(noise).Bandjoin(noise);
            string source = Path.Combine(
                sourceDir,
                $"{Guid.NewGuid():N}{Path.GetExtension(entryName)}"
            );
            rgb.WriteToFile(source);
            archive.CreateEntryFromFile(source, entryName, CompressionLevel.Optimal);
        }

        return path;
    }

    private static (int Width, int Height) ReadEntrySize(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        using var image = Image.NewFromBuffer(buffer.ToArray());
        return (image.Width, image.Height);
    }

    /// <summary>
    /// Writes a non-uniform JPEG so the decoded bytes are not all identical: a constant image would
    /// pass a scaling bug that produced a constant image.
    /// </summary>
    private static string CreateTestJpeg(string directory, int width, int height)
    {
        using var noise = Image
            .Gaussnoise(width, height, mean: 128, sigma: 40)
            .Cast(Enums.BandFormat.Uchar);
        using var rgb = noise.Bandjoin(noise).Bandjoin(noise);
        string path = Path.Combine(directory, "input.jpg");
        rgb.WriteToFile(path);
        return path;
    }

    /// <summary>
    /// A width×height page of one distinct solid colour (200, 100, 100): colour under any
    /// detection threshold, with exact byte values PNG preserves. Non-square dimensions keep
    /// width/height assertions from passing by swapping the two.
    /// </summary>
    private static string WriteSolidColorPng(string directory, int width, int height)
    {
        byte[] rgb = new byte[width * height * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = 200;
            rgb[i + 1] = 100;
            rgb[i + 2] = 100;
        }

        using Image image = Image.NewFromMemory(
            rgb,
            width,
            height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
        string path = Path.Combine(directory, "input-colour.png");
        image.WriteToFile(path);
        return path;
    }

    /// <summary>
    /// A <paramref name="size"/>×<paramref name="size"/> page of gray 128 carrying a 5×5
    /// saturated red splash at <paramref name="splashTop"/> — the shape of page that the old
    /// max-diff heuristic misrouted to the colour model. With <paramref name="bandCount"/> above
    /// 3 the page is an untagged (Multiband) image whose extra bands are arbitrary filler:
    /// NewFromMemory gives it no alpha and no colour interpretation, which is the shape that
    /// reaches the detector's >3-band normalisation branch.
    /// </summary>
    private static Image GrayPageWithRedSplash(
        int size = 100,
        int splashSize = 5,
        int bandCount = 3,
        int splashTop = 10
    )
    {
        byte[] rgb = new byte[size * size * bandCount];
        for (int i = 0; i < rgb.Length; i += bandCount)
        {
            for (int band = 0; band < bandCount; band++)
            {
                rgb[i + band] = band < 3 ? (byte)128 : (byte)64;
            }
        }

        for (int y = splashTop; y < splashTop + splashSize; y++)
        {
            for (int x = 10; x < 10 + splashSize; x++)
            {
                int offset = (y * size + x) * bandCount;
                rgb[offset] = 255;
                rgb[offset + 1] = 0;
                rgb[offset + 2] = 0;
            }
        }

        return Image.NewFromMemory(rgb, size, size, bandCount, NetVips.Enums.BandFormat.Uchar);
    }

    /// <summary>
    /// A page of one uniform 16-bit RGB colour, built the way a real 16-bit file loads: written
    /// as a 16-bit PNG and read back, so libvips tags it Rgb16/Ushort. That is the shape a bare
    /// Cast to Uchar saturates — every channel above 255 collapses to 255.
    /// </summary>
    private static Image Rgb16Page(int size, ushort red, ushort green, ushort blue)
    {
        ushort[] pixels = new ushort[size * size * 3];
        for (int i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = red;
            pixels[i + 1] = green;
            pixels[i + 2] = blue;
        }

        using Image raw = Image.NewFromMemory(
            pixels,
            size,
            size,
            3,
            NetVips.Enums.BandFormat.Ushort
        );
        byte[] png = raw.WriteToBuffer(".png");
        return Image.NewFromBuffer(png);
    }

    /// <summary>
    /// An untagged (Multiband) page of four interleaved 16-bit samples — the shape NewFromMemory
    /// gives 4+ bands, with no alpha and no colour interpretation. The first three bands carry the
    /// given colour and the filler band carries <paramref name="filler"/>.
    /// </summary>
    private static Image MultibandUshortPage(
        int size,
        ushort r,
        ushort g,
        ushort b,
        ushort filler = 16384
    )
    {
        ushort[] samples = new ushort[size * size * 4];
        for (int i = 0; i < samples.Length; i += 4)
        {
            samples[i] = r;
            samples[i + 1] = g;
            samples[i + 2] = b;
            samples[i + 3] = filler;
        }

        return Image.NewFromMemory(samples, size, size, 4, NetVips.Enums.BandFormat.Ushort);
    }

    /// <summary>
    /// An untagged (Multiband) page of <paramref name="bandCount"/> interleaved Uchar bands whose
    /// first three bands carry the given colour and whose extra bands carry
    /// <paramref name="filler"/>.
    /// </summary>
    private static Image MultibandPage(
        int size,
        int bandCount,
        byte r,
        byte g,
        byte b,
        byte filler = 64
    )
    {
        byte[] colour = [r, g, b];
        byte[] rgb = new byte[size * size * bandCount];
        for (int i = 0; i < rgb.Length; i += bandCount)
        {
            for (int band = 0; band < bandCount; band++)
            {
                rgb[i + band] = band < 3 ? colour[band] : filler;
            }
        }

        return Image.NewFromMemory(rgb, size, size, bandCount, NetVips.Enums.BandFormat.Uchar);
    }

    /// <summary>
    /// A page whose every pixel carries the same colour, so the detector's ratio reduces to the
    /// per-pixel term sum divided by 3.
    /// </summary>
    private static Image UniformColorPage(byte r, byte g, byte b, int size = 10)
    {
        byte[] rgb = new byte[size * size * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = r;
            rgb[i + 1] = g;
            rgb[i + 2] = b;
        }

        return Image.NewFromMemory(rgb, size, size, 3, NetVips.Enums.BandFormat.Uchar);
    }

    /// <summary>
    /// A page half pure black and half pure white: every pixel is skipped, so nothing is counted.
    /// </summary>
    private static Image HalfBlackHalfWhitePage(int size = 100)
    {
        byte[] rgb = new byte[size * size * 3];
        for (int y = 0; y < size; y++)
        {
            byte value = (byte)(y < size / 2 ? 0 : 255);
            for (int x = 0; x < size; x++)
            {
                int offset = (y * size + x) * 3;
                rgb[offset] = value;
                rgb[offset + 1] = value;
                rgb[offset + 2] = value;
            }
        }

        return Image.NewFromMemory(rgb, size, size, 3, NetVips.Enums.BandFormat.Uchar);
    }
}
