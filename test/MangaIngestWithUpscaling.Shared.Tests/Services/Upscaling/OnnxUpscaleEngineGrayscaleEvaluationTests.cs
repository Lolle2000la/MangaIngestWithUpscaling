using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using NetVips;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
///     The grayscale/colour evaluation the legacy colour-repair analysis routes on: the verdict,
///     the score behind it and the counted-pixel count, pinned across band shapes, bit depths,
///     alpha, the decision boundary and the real shipped encodings.
/// </summary>
public class OnnxUpscaleEngineGrayscaleEvaluationTests
{
    private static readonly string RealImageDirectory = Path.Combine(
        AppContext.BaseDirectory,
        "TestAssets",
        "RealImages"
    );

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_SingleBandImage_IsGrayscaleWithZeroScore()
    {
        using NetVips.Image image = CreateGrayImage(8, 8, bands: 1);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.True(evaluation.IsGrayscale);
        Assert.Equal(0.0, evaluation.Score);
        Assert.Equal(0, evaluation.CountedPixels);
        // The bool member must stay the verdict of the scoring member.
        Assert.Equal(evaluation.IsGrayscale, OnnxUpscaleEngine.IsGrayscale(image));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_TwoBandImage_IsNotGrayscale()
    {
        // Two bands (e.g. grey+alpha as raw bands) carry no three-channel signal to weigh:
        // the existing detector's Bands < 3 verdict, pinned.
        using NetVips.Image image = CreateGrayImage(8, 8, bands: 2);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.False(evaluation.IsGrayscale);
        Assert.Equal(0.0, evaluation.Score);
        Assert.Equal(0, evaluation.CountedPixels);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_GrayNoise_StaysGrayscaleWithZeroScore()
    {
        using NetVips.Image image = CreateGrayNoiseImage(64, 64, seed: 1);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.True(evaluation.IsGrayscale);
        Assert.Equal(0.0, evaluation.Score);
        Assert.Equal(64 * 64, evaluation.CountedPixels);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_ChannelNoiseInsideDeadband_StaysGrayscale()
    {
        // ±2 channel differences sit inside the default deadband (12): free, score stays zero.
        using NetVips.Image image = CreateDeadbandNoiseImage(64, 64);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.True(evaluation.IsGrayscale);
        Assert.Equal(0.0, evaluation.Score);
        Assert.Equal(64 * 64, evaluation.CountedPixels);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_ColorCheckerboard_IsNotGrayscale()
    {
        // Half red (200,0,0): 188+188+0 per red pixel over half the pixels → 376/6 ≈ 62.67.
        using NetVips.Image image = CreateColorCheckerboardImage(64, 64);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.False(evaluation.IsGrayscale);
        Assert.Equal(376.0 / 6.0, evaluation.Score, precision: 6);
        Assert.Equal(64 * 64, evaluation.CountedPixels);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_BlankPage_IsGrayscaleWithNoCountedPixels()
    {
        // The deliberate deviation: a page with nothing to weigh routes to grayscale.
        using NetVips.Image black = CreateSolidImage(16, 16, 0);
        using NetVips.Image white = CreateSolidImage(16, 16, 255);

        OnnxUpscaleEngine.GrayscaleEvaluation blackEvaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            black
        );
        OnnxUpscaleEngine.GrayscaleEvaluation whiteEvaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            white
        );

        Assert.True(blackEvaluation.IsGrayscale);
        Assert.Equal(0.0, blackEvaluation.Score);
        Assert.Equal(0, blackEvaluation.CountedPixels);
        Assert.True(whiteEvaluation.IsGrayscale);
        Assert.Equal(0, whiteEvaluation.CountedPixels);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_ScoreExactlyAtRatio_IsGrayscale()
    {
        // Half neutral pixels, half (v, v+15, v+15): 6 per coloured pixel over half the pixels
        // → score exactly 1.0, the ratio at the default threshold 12 → still grayscale.
        using NetVips.Image image = CreateBorderlineGrayImage(64, 64);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.Equal(1.0, evaluation.Score, precision: 9);
        Assert.True(evaluation.IsGrayscale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_LowerThreshold_FlipsBorderlinePageToColour()
    {
        // Same page at threshold 6: the deadband shrinks to 6, the score becomes 3.0 while the
        // ratio is 0.5 → colour.
        using NetVips.Image image = CreateBorderlineGrayImage(64, 64);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image,
            threshold: 6.0
        );

        Assert.Equal(3.0, evaluation.Score, precision: 9);
        Assert.False(evaluation.IsGrayscale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_RgbaStripsAlphaBeforeDetecting()
    {
        // Opaque-alpha colour content is still colour; opaque-alpha grey noise is still grey.
        using NetVips.Image color = CreateRgbaImage(32, 32, gray: false);
        using NetVips.Image gray = CreateRgbaImage(32, 32, gray: true);

        Assert.False(OnnxUpscaleEngine.EvaluateGrayscale(color).IsGrayscale);
        Assert.True(OnnxUpscaleEngine.EvaluateGrayscale(gray).IsGrayscale);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_SixteenBitSingleBand_IsGrayscale()
    {
        // A 16-bit single-band page takes the Bands == 1 branch regardless of interpretation.
        ushort[] pixels = new ushort[16 * 16];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (ushort)(1000 + i);
        }

        using NetVips.Image image = NetVips.Image.NewFromMemory(
            pixels,
            16,
            16,
            1,
            Enums.BandFormat.Ushort
        );
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.True(evaluation.IsGrayscale);
        Assert.Equal(0.0, evaluation.Score);
        Assert.Equal(0, evaluation.CountedPixels);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_SixteenBitGrayColor_StaysGrayscale()
    {
        // 16-bit three-band grey content (r == g == b scaled to ushort) rescales to equal 8-bit
        // channels: score zero.
        ushort[] pixels = new ushort[16 * 16 * 3];
        for (int i = 0; i < 16 * 16; i++)
        {
            ushort value = (ushort)((100 + i) * 257); // 8-bit value scaled to 16-bit
            pixels[i * 3] = value;
            pixels[i * 3 + 1] = value;
            pixels[i * 3 + 2] = value;
        }

        using NetVips.Image image = NetVips.Image.NewFromMemory(
            pixels,
            16,
            16,
            3,
            Enums.BandFormat.Ushort
        );
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        Assert.True(evaluation.IsGrayscale);
        Assert.Equal(0.0, evaluation.Score);
    }

    [Theory]
    [InlineData("real.png")]
    [InlineData("real-baseline.jpg")]
    [InlineData("real-progressive.jpg")]
    [InlineData("real.webp")]
    [InlineData("real.avif")]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_RealShippedEncodings_AgreeWithVerdictMember(string assetFileName)
    {
        string assetPath = Path.Combine(RealImageDirectory, assetFileName);
        // The AVIF asset needs a working AVIF decode path; skip rather than fail when the
        // environment lacks it.
        Assert.SkipWhen(!File.Exists(assetPath), $"missing real asset '{assetPath}'");

        byte[] content = File.ReadAllBytes(assetPath);
        using NetVips.Image image = NetVips.Image.NewFromBuffer(content);
        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            image
        );

        // Whatever the asset's content, the scoring member and the bool member must agree, and
        // the score/count must stay in their domains.
        Assert.Equal(evaluation.IsGrayscale, OnnxUpscaleEngine.IsGrayscale(image));
        Assert.True(double.IsFinite(evaluation.Score));
        Assert.InRange(evaluation.Score, 0.0, double.MaxValue);
        Assert.InRange(evaluation.CountedPixels, 0, image.Width * image.Height);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_PngRoundTrip_PreservesGrayVerdict()
    {
        using NetVips.Image source = CreateGrayNoiseImage(64, 64, seed: 7);
        byte[] png = source.PngsaveBuffer();
        using NetVips.Image decoded = NetVips.Image.NewFromBuffer(png);

        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            decoded
        );

        Assert.True(evaluation.IsGrayscale);
        Assert.Equal(0.0, evaluation.Score);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EvaluateGrayscale_JpegRoundTrip_PreservesColorVerdict()
    {
        using NetVips.Image source = CreateColorCheckerboardImage(64, 64);
        byte[] jpeg = source.JpegsaveBuffer(q: 95);
        using NetVips.Image decoded = NetVips.Image.NewFromBuffer(jpeg);

        OnnxUpscaleEngine.GrayscaleEvaluation evaluation = OnnxUpscaleEngine.EvaluateGrayscale(
            decoded
        );

        // JPEG's own chroma noise stays inside the deadband; the strong checkerboard colour
        // survives encoding.
        Assert.False(evaluation.IsGrayscale);
    }

    // -------------------------------------------------------------------------
    // Fixtures
    // -------------------------------------------------------------------------

    private static NetVips.Image CreateGrayImage(int width, int height, int bands)
    {
        byte[] pixels = new byte[width * height * bands];
        for (int i = 0; i < width * height; i++)
        {
            byte value = (byte)(1 + i % 200);
            for (int b = 0; b < bands; b++)
            {
                pixels[i * bands + b] = value;
            }
        }

        return NetVips.Image.NewFromMemory(pixels, width, height, bands, Enums.BandFormat.Uchar);
    }

    private static NetVips.Image CreateSolidImage(int width, int height, byte value)
    {
        byte[] pixels = new byte[width * height * 3];
        Array.Fill(pixels, value);
        return NetVips.Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
    }

    /// <summary>Three-band grey noise: r == g == b, values never pure black or pure white.</summary>
    private static NetVips.Image CreateGrayNoiseImage(int width, int height, int seed)
    {
        byte[] pixels = new byte[width * height * 3];
        int state = seed;
        for (int i = 0; i < width * height; i++)
        {
            // xorshift-style deterministic noise in 1..254.
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            byte value = (byte)(1 + Math.Abs(state) % 254);
            pixels[i * 3] = value;
            pixels[i * 3 + 1] = value;
            pixels[i * 3 + 2] = value;
        }

        return NetVips.Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
    }

    /// <summary>±2 channel offsets around a grey base: inside the default deadband.</summary>
    private static NetVips.Image CreateDeadbandNoiseImage(int width, int height)
    {
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                int baseValue = 10 + ((x * 7 + y * 13) % 220); // 10..229
                pixels[i] = (byte)baseValue;
                pixels[i + 1] = (byte)(baseValue + 2);
                pixels[i + 2] = (byte)(baseValue - 2);
            }
        }

        return NetVips.Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
    }

    /// <summary>Half red (200,0,0) checkerboard, half grey noise.</summary>
    private static NetVips.Image CreateColorCheckerboardImage(int width, int height)
    {
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                if ((x + y) % 2 == 0)
                {
                    pixels[i] = 200;
                    pixels[i + 1] = 0;
                    pixels[i + 2] = 0;
                }
                else
                {
                    byte value = (byte)(1 + ((x * 7 + y * 13) % 250));
                    pixels[i] = value;
                    pixels[i + 1] = value;
                    pixels[i + 2] = value;
                }
            }
        }

        return NetVips.Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
    }

    /// <summary>
    ///     Half grey, half (v, v+15, v+15): score exactly 1.0 at threshold 12 (the ratio), 3.0 at
    ///     threshold 6 (deadband 6).
    /// </summary>
    private static NetVips.Image CreateBorderlineGrayImage(int width, int height)
    {
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                int v = 1 + ((x * 7 + y * 13) % 126); // 1..126, so v+15 never overflows
                if ((x + y) % 2 == 0)
                {
                    pixels[i] = (byte)v;
                    pixels[i + 1] = (byte)(v + 15);
                    pixels[i + 2] = (byte)(v + 15);
                }
                else
                {
                    pixels[i] = (byte)v;
                    pixels[i + 1] = (byte)v;
                    pixels[i + 2] = (byte)v;
                }
            }
        }

        return NetVips.Image.NewFromMemory(pixels, width, height, 3, Enums.BandFormat.Uchar);
    }

    /// <summary>Opaque-alpha three-band image: grey noise or red/green checkerboard.</summary>
    private static NetVips.Image CreateRgbaImage(int width, int height, bool gray)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                if (gray)
                {
                    byte value = (byte)(1 + ((x * 7 + y * 13) % 200));
                    pixels[i] = value;
                    pixels[i + 1] = value;
                    pixels[i + 2] = value;
                }
                else
                {
                    pixels[i] = (byte)(x % 2 == 0 ? 200 : 20);
                    pixels[i + 1] = (byte)(y % 2 == 0 ? 20 : 200);
                    pixels[i + 2] = 0;
                }

                pixels[i + 3] = 255;
            }
        }

        return NetVips.Image.NewFromMemory(pixels, width, height, 4, Enums.BandFormat.Uchar);
    }
}
