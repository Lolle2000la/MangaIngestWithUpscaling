using System.IO.Compression;
using System.Security.Cryptography;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetVips;
using NSubstitute;
using Xunit;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
///     The one-time legacy colour-routing repair analysis: conservative pairing, the per-page
///     grayscale verdicts around the decision boundary, the settings inference (marker authority,
///     unique-scale, max-dimension, provenance, ambiguity) and the chapter-level roll-up. Every
///     fixture is a real decodable image so the analyzer runs its actual decode path.
/// </summary>
public class LegacyColorRepairAnalyzerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly IUpscalerJsonHandlingService _markerReader;
    private readonly UpscalerConfig _config;
    private readonly LegacyColorRepairAnalyzer _analyzer;

    public LegacyColorRepairAnalyzerTests()
    {
        _tempDir = Directory.CreateTempSubdirectory("legacy_color_repair").FullName;
        _markerReader = Substitute.For<IUpscalerJsonHandlingService>();
        SetMarker(new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.NotFound, null));
        _config = new UpscalerConfig();
        _analyzer = new LegacyColorRepairAnalyzer(
            _markerReader,
            Options.Create(_config),
            NullLogger<LegacyColorRepairAnalyzer>.Instance
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Verdicts
    // -------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_ColorSource_IsCleanWithoutDecodingTheOutput()
    {
        string source = CreateCbz("source.cbz", ("001.png", CreateColorCheckerboardPng(64, 64)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(64, 64)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, page.Outcome);
        Assert.False(page.SourceIsGrayscale);
        // A colour source resolves without the output side ever being decoded.
        Assert.Null(page.OutputIsGrayscale);
        Assert.Null(page.OutputGrayscaleScore);
        Assert.Equal("001.png", page.SourceEntryName);
        Assert.Equal("001.jpg", page.OutputEntryName);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_GraySourceGrayOutput_IsClean()
    {
        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(64, 64, seed: 3)));
        string output = CreateCbz("output.cbz", ("001.png", CreateGrayNoisePng(64, 64, seed: 4)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, page.Outcome);
        Assert.True(page.SourceIsGrayscale);
        Assert.True(page.OutputIsGrayscale);
        Assert.Null(result.ChapterSettings);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_GraySourceNearTheBoundary_IsUnknown()
    {
        // Score exactly at the ratio (1.0) sits inside the margin (0.25) below it: not a verdict.
        string source = CreateCbz("source.cbz", ("001.png", CreateBorderlineGrayPng(64, 64)));
        string output = CreateCbz("output.cbz", ("001.png", CreateColorCheckerboardPng(64, 64)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.Unknown, page.Outcome);
        Assert.Equal(LegacyColorRepairDetailCodes.SourceGrayscaleBorderline, page.Detail);
        Assert.Null(page.OutputIsGrayscale);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_ZeroThresholdZeroScoreSource_IsNotBorderline()
    {
        // A zero score is a confident grayscale verdict (no pixel carried divergence past the
        // deadband, or the page exited early), never a borderline measurement: at a threshold of
        // zero the boundary sits at zero itself, so a zero-score grayscale page is not borderline
        // and proceeds to the output check.
        _config.GrayscaleDetectionThreshold = 0;

        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(64, 64, seed: 6)));
        string output = CreateCbz("output.cbz", ("001.png", CreateGrayNoisePng(64, 64, seed: 7)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, page.Outcome);
        Assert.True(page.SourceIsGrayscale);
        Assert.True(page.OutputIsGrayscale);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_WeakOutputChroma_IsUnknown()
    {
        // One coloured pixel in five at +20: score 16/15 ≈ 1.067 — colour, but inside the
        // boundary margin (ratio + 0.25 = 1.25).
        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(64, 64, seed: 5)));
        string output = CreateCbz("output.cbz", ("001.png", CreateWeakChromaPng(64, 64)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.Unknown, page.Outcome);
        Assert.Equal(LegacyColorRepairDetailCodes.OutputChromaBorderline, page.Detail);
        Assert.False(page.OutputIsGrayscale);
        Assert.NotNull(page.OutputGrayscaleScore);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_WeakChromaSource_InsideMargin_IsUnknown()
    {
        // One coloured pixel in five at +20: score 16/15 ≈ 1.067 — colour, but inside the
        // boundary margin (ratio + 0.25 = 1.25): no trustworthy verdict on either side.
        string source = CreateCbz("source.cbz", ("001.png", CreateWeakChromaPng(64, 64)));
        string output = CreateCbz("output.cbz", ("001.png", CreateColorCheckerboardPng(64, 64)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.Unknown, page.Outcome);
        Assert.Equal(LegacyColorRepairDetailCodes.SourceGrayscaleBorderline, page.Detail);
        Assert.False(page.SourceIsGrayscale);
        // The source side decides the verdict: the output is never decoded.
        Assert.Null(page.OutputIsGrayscale);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_StrongChromaSource_BeyondMargin_IsClean()
    {
        // One coloured pixel in four at +20: score 16/12 ≈ 1.333 — colour beyond the boundary
        // margin (ratio + 0.25 = 1.25): routes correctly by definition.
        string source = CreateCbz("source.cbz", ("001.png", CreateBeyondMarginChromaPng(64, 64)));
        string output = CreateCbz("output.cbz", ("001.png", CreateColorCheckerboardPng(64, 64)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, page.Outcome);
        Assert.False(page.SourceIsGrayscale);
        Assert.Null(page.OutputIsGrayscale);
    }

    // -------------------------------------------------------------------------
    // Settings inference
    // -------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_MarkerScaleIsAuthoritative_InfersUniqueSettings()
    {
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));

        // Source 200x100 grayscale-sharp; the legacy output is exactly 2x with no preprocessing.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 100)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(400, 200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.NotNull(page.InferredSettings);
        Assert.Equal(ScaleFactor.TwoX, page.InferredSettings!.ScaleFactor);
        Assert.Equal(CompressionFormat.Jpg, page.InferredSettings.CompressionFormat);
        Assert.Equal(90, page.InferredSettings.Quality);
        Assert.Equal(
            LegacyColorRepairQualityProvenance.MarkerRoot,
            page.InferredSettings.QualityProvenance
        );
        Assert.Null(page.InferredSettings.MaxDimension);
        Assert.False(page.InferredSettings.EnableSmartDownscale);
        Assert.Equal(
            _config.GrayscaleDetectionThreshold,
            page.InferredSettings.GrayscaleDetectionThreshold
        );
        Assert.Same(page.InferredSettings, Assert.Single(result.SuspectPages).InferredSettings);
        Assert.Equal(page.InferredSettings, result.ChapterSettings);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_MarkerScaleOne_InfersUniqueSettings()
    {
        SetMarkerFound(LegacyMarker(scale: 1, format: CompressionFormat.Jpg, quality: 90));

        // Source 200x100 grayscale-sharp; the legacy output is the source size at 1x. A
        // max-dimension candidate one pixel off the source (199) predicts within the match
        // tolerance of the unconstrained prediction — the unconstrained setting already
        // explains the geometry, so the inference stays unique instead of ambiguous.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 100)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(200, 100)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(ScaleFactor.OneX, page.InferredSettings!.ScaleFactor);
        Assert.Equal(CompressionFormat.Jpg, page.InferredSettings.CompressionFormat);
        Assert.Equal(90, page.InferredSettings.Quality);
        Assert.Null(page.InferredSettings.MaxDimension);
        Assert.False(page.InferredSettings.EnableSmartDownscale);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_WithoutMarker_InfersTheUniqueIntegerScale()
    {
        // 800x800 grayscale-sharp upscaled to exactly 4x with no preprocessing: only scale 4
        // explains the geometry (no larger scale exists whose max-dimension candidate could
        // reproduce it).
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(800, 800)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(3200, 3200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(ScaleFactor.FourX, page.InferredSettings!.ScaleFactor);
        // No marker, no profile: the format default for JPEG.
        Assert.Equal(95, page.InferredSettings.Quality);
        Assert.Equal(
            LegacyColorRepairQualityProvenance.FormatDefault,
            page.InferredSettings.QualityProvenance
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_WithoutMarker_OnlyScaleOneExplainsTheGeometry()
    {
        // Source 200x71 upscaled to 200x70: only scale 1 explains the geometry — every larger
        // scale's max-dimension candidate band lands more than a pixel off on some axis, and
        // the 1x max-dimension candidate (199) is a pixel-neighbour of the unconstrained
        // prediction, so it does not manufacture a second explanation.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 71)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(200, 70)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(ScaleFactor.OneX, page.InferredSettings!.ScaleFactor);
        Assert.Null(page.InferredSettings.MaxDimension);
        // No marker, no profile: the format default for JPEG.
        Assert.Equal(95, page.InferredSettings.Quality);
        Assert.Equal(
            LegacyColorRepairQualityProvenance.FormatDefault,
            page.InferredSettings.QualityProvenance
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_WithoutMarker_AmbiguousGeometry_StaysUnknown()
    {
        // Source 200x100, output 200x100, no marker: 1x with no preprocessing, 2x capped at
        // 100 and 4x capped at 50 each explain the geometry within tolerance, and none of the
        // constrained explanations is a pixel-neighbour of its own unconstrained prediction —
        // genuine ambiguity the analyzer must not resolve by guessing.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 100)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(200, 100)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsUnknown, page.Outcome);
        Assert.Equal(LegacyColorRepairDetailCodes.MultipleSettingsCandidates, page.Detail);
        Assert.Null(page.InferredSettings);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_MarkerMaxDimension_InfersTheConstraint()
    {
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));

        // Source 200x200; the legacy run capped the longest side at 100 and upscaled 2x, landing
        // back on 200x200. Scale 2 is pinned by the marker, and only M=100 fits within 1px.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 200)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(200, 200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(100, page.InferredSettings!.MaxDimension);
        Assert.Equal(ScaleFactor.TwoX, page.InferredSettings.ScaleFactor);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_ConstrainedNeighbourOfAMissingUnconstrainedPrediction_IsKept()
    {
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));

        // Source 2001x1000, marker scale 2, output 4000x2000: the unconstrained 2x prediction
        // (2001x1000 → 4002x2000) misses the output by 2px, so it explains nothing. The
        // constrained candidate M=2000 (2000x1000 → 4000x2000) lands within 1px of the
        // unconstrained prediction, but the neighbour-drop rule only applies while the
        // unconstrained prediction matches the output — here the constrained candidate is the
        // geometry's only explanation and must survive (M=1999 predicts 1999x999 → 3998x1998,
        // 2px off; M=2001 is no candidate: the source does not exceed it). Dropping the
        // neighbour regardless would report NoSettingsCandidate instead.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(2001, 1000)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(4000, 2000)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(ScaleFactor.TwoX, page.InferredSettings!.ScaleFactor);
        Assert.Equal(2000, page.InferredSettings.MaxDimension);
        Assert.Equal(CompressionFormat.Jpg, page.InferredSettings.CompressionFormat);
        Assert.Equal(90, page.InferredSettings.Quality);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_MarkerFormatConflict_IsUnknown()
    {
        SetMarkerFound(LegacyMarker(scale: 1, format: CompressionFormat.Png, quality: 80));

        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(64, 64)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(64, 64)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsUnknown, page.Outcome);
        Assert.Equal(LegacyColorRepairDetailCodes.MarkerFormatConflict, page.Detail);
        Assert.Null(page.InferredSettings);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_InvalidMarkerScale_IsUnknown()
    {
        SetMarkerFound(LegacyMarker(scale: 7, format: CompressionFormat.Jpg, quality: 90));

        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(64, 64)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(64, 64)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsUnknown, page.Outcome);
        Assert.Equal(LegacyColorRepairDetailCodes.MarkerScaleInvalid, page.Detail);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_ChapterProfileSuppliesQuality_WhenFormatsMatch()
    {
        var profile = new UpscalerProfile
        {
            Name = "chapter",
            ScalingFactor = ScaleFactor.FourX,
            CompressionFormat = CompressionFormat.Jpg,
            Quality = 85,
        };

        // No marker: the 4x geometry is the unique explanation, and the chapter profile's
        // JPEG quality is the provenance.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(800, 800)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(3200, 3200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            profile,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(85, page.InferredSettings!.Quality);
        Assert.Equal(
            LegacyColorRepairQualityProvenance.ChapterProfile,
            page.InferredSettings.QualityProvenance
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_ChapterProfileFormatMismatch_FallsBackToFormatDefault()
    {
        var profile = new UpscalerProfile
        {
            Name = "chapter",
            ScalingFactor = ScaleFactor.FourX,
            CompressionFormat = CompressionFormat.Webp, // output pages are JPEG
            Quality = 85,
        };

        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(800, 800)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(3200, 3200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            profile,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(95, page.InferredSettings!.Quality);
        Assert.Equal(
            LegacyColorRepairQualityProvenance.FormatDefault,
            page.InferredSettings.QualityProvenance
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_FormatConversion_DerivesFormatFromTheOutputExtension()
    {
        // The legacy run converted JPEG sources to WebP output; the marker agrees on WebP.
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Webp, quality: 88));

        string source = CreateCbz("source.cbz", ("001.jpg", CreateGraySharpJpeg(200, 100)));
        string output = CreateCbz("output.cbz", ("001.webp", CreateColorWebp(400, 200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(CompressionFormat.Webp, page.InferredSettings!.CompressionFormat);
        Assert.Equal(88, page.InferredSettings.Quality);
        Assert.Equal(
            LegacyColorRepairQualityProvenance.MarkerRoot,
            page.InferredSettings.QualityProvenance
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_JpegSpelledOutput_InfersJpgFormat()
    {
        // The legacy run wrote .jpeg pages; the inferred setting must report the Jpg format
        // (the spelling a re-run writes back as .jpg) rather than an unknown one.
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));

        string source = CreateCbz("source.cbz", ("001.jpeg", CreateGraySharpJpeg(200, 100)));
        string output = CreateCbz("output.cbz", ("001.jpeg", CreateColorJpeg(400, 200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Equal(ScaleFactor.TwoX, page.InferredSettings!.ScaleFactor);
        Assert.Equal(CompressionFormat.Jpg, page.InferredSettings.CompressionFormat);
        Assert.Equal(90, page.InferredSettings.Quality);
        Assert.Equal(
            LegacyColorRepairQualityProvenance.MarkerRoot,
            page.InferredSettings.QualityProvenance
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_OnePixelGeometryMismatch_StillInfers()
    {
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));

        // The output is 1px off the no-preprocessing prediction: inside the tolerance.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 100)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(401, 200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsInferred, page.Outcome);
        Assert.Null(page.InferredSettings!.MaxDimension);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_TwoPixelGeometryMismatch_IsUnknown()
    {
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));

        // The output is 2px off every candidate's prediction: nothing matches.
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 100)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(402, 200)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsUnknown, page.Outcome);
        Assert.Equal(LegacyColorRepairDetailCodes.NoSettingsCandidate, page.Detail);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_MixedInferredSettings_DowngradesEveryInferredPage()
    {
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));

        // Page 0 needs no preprocessing (200x200 → 400x400 at 2x); page 1 was capped at 100
        // before the 2x upscale (200x200 → 200x200). Each page infers uniquely, but the two
        // settings differ, so no chapter-level repair can be derived.
        string source = CreateCbz(
            "source.cbz",
            ("001.png", CreateGraySharpPng(200, 200)),
            ("002.png", CreateGraySharpPng(200, 200))
        );
        string output = CreateCbz(
            "output.cbz",
            ("001.jpg", CreateColorJpeg(400, 400)),
            ("002.jpg", CreateColorJpeg(200, 200))
        );

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(2, result.Pages.Count);
        Assert.All(result.Pages, page =>
        {
            Assert.Equal(LegacyColorRepairPageOutcome.SuspectSettingsUnknown, page.Outcome);
            Assert.Equal(LegacyColorRepairDetailCodes.MixedInferredSettings, page.Detail);
        });
        Assert.Null(result.ChapterSettings);
        Assert.Equal(2, result.SuspectPages.Count);
    }

    // -------------------------------------------------------------------------
    // Marker routing
    // -------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnalyzeAsync_V2MarkerWithPages_SkipsTheAnalysis()
    {
        var document = LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90);
        document.Pages = [];
        SetMarker(new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.Found, document));

        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(16, 16, seed: 1)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(16, 16)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.AlreadyHasPageMetadata);
        Assert.Empty(result.Pages);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnalyzeAsync_UnreadableMarker_Throws()
    {
        SetMarker(
            new UpscalerMarkerReadResult(
                UpscalerMarkerReadStatus.Unreadable,
                null,
                "malformed upscaler.json"
            )
        );

        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(16, 16, seed: 1)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(16, 16)));

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            _analyzer.AnalyzeAsync(source, output, null, TestContext.Current.CancellationToken)
        );
        Assert.Contains("malformed upscaler.json", exception.Message);
    }

    // -------------------------------------------------------------------------
    // Pairing
    // -------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_PageCountMismatch_FailsPairing()
    {
        string source = CreateCbz(
            "source.cbz",
            ("001.png", CreateGrayNoisePng(16, 16, seed: 1)),
            ("002.png", CreateGrayNoisePng(16, 16, seed: 2))
        );
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(16, 16)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.PairingFailed);
        Assert.Contains("page count mismatch", result.PairingFailureReason);
        Assert.Empty(result.Pages);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_DuplicateStems_FailPairing()
    {
        string source = CreateCbz(
            "source.cbz",
            ("001.png", CreateGrayNoisePng(16, 16, seed: 1)),
            ("001.PNG", CreateGrayNoisePng(16, 16, seed: 2))
        );
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(16, 16)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.PairingFailed);
        Assert.Equal("duplicate page names", result.PairingFailureReason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_NestedEntryPaths_FailPairing()
    {
        string source = CreateCbz(
            "source.cbz",
            ("pages/001.png", CreateGrayNoisePng(16, 16, seed: 1))
        );
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(16, 16)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.PairingFailed);
        Assert.Equal("nested entry paths", result.PairingFailureReason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_MixedImageExtensions_FailPairing()
    {
        string source = CreateCbz(
            "source.cbz",
            ("001.png", CreateGrayNoisePng(16, 16, seed: 1)),
            ("002.jpg", CreateGraySharpJpeg(16, 16))
        );
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(16, 16)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.PairingFailed);
        Assert.Equal("mixed image extensions", result.PairingFailureReason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_JpegAndJpegSpellingPairFine()
    {
        string source = CreateCbz(
            "source.cbz",
            ("001.jpg", CreateGraySharpJpeg(32, 32)),
            ("002.jpeg", CreateGraySharpJpeg(32, 32))
        );
        string output = CreateCbz(
            "output.cbz",
            ("001.jpg", CreateGrayNoiseJpeg(32, 32, seed: 1)),
            ("002.jpeg", CreateGrayNoiseJpeg(32, 32, seed: 2))
        );

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.False(result.PairingFailed);
        Assert.Equal(2, result.Pages.Count);
        Assert.All(result.Pages, page =>
            Assert.Equal(LegacyColorRepairPageOutcome.Clean, page.Outcome)
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_PageOrderMismatch_FailsPairing()
    {
        string source = CreateCbz(
            "source.cbz",
            ("001.png", CreateGrayNoisePng(16, 16, seed: 1)),
            ("002.png", CreateGrayNoisePng(16, 16, seed: 2)),
            ("010.png", CreateGrayNoisePng(16, 16, seed: 3))
        );
        string output = CreateCbz(
            "output.cbz",
            ("001.jpg", CreateColorJpeg(16, 16)),
            ("002.jpg", CreateColorJpeg(16, 16)),
            ("009.jpg", CreateColorJpeg(16, 16))
        );

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.True(result.PairingFailed);
        Assert.Equal("page order mismatch", result.PairingFailureReason);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_StemCaseDifference_StillPairs()
    {
        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(16, 16, seed: 1)));
        string output = CreateCbz("output.cbz", ("001.JPG", CreateGrayNoiseJpeg(16, 16, seed: 2)));

        LegacyColorRepairAnalysisResult result = await _analyzer.AnalyzeAsync(
            source,
            output,
            chapterProfile: null,
            TestContext.Current.CancellationToken
        );

        Assert.False(result.PairingFailed);
        LegacyColorPageAnalysis page = Assert.Single(result.Pages);
        Assert.Equal("001.JPG", page.OutputEntryName);
        Assert.Equal(LegacyColorRepairPageOutcome.Clean, page.Outcome);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_CorruptArchive_ThrowsInvalidData()
    {
        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(16, 16, seed: 1)));
        string corruptOutput = Path.Combine(_tempDir, "corrupt.cbz");
        File.WriteAllBytes(corruptOutput, "this is not a zip archive"u8.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _analyzer.AnalyzeAsync(
                source,
                corruptOutput,
                null,
                TestContext.Current.CancellationToken
            )
        );
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task AnalyzeAsync_NeverModifiesTheArchives()
    {
        SetMarkerFound(LegacyMarker(scale: 2, format: CompressionFormat.Jpg, quality: 90));
        string source = CreateCbz("source.cbz", ("001.png", CreateGraySharpPng(200, 100)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(400, 200)));

        string sourceHash = Sha256(source);
        string outputHash = Sha256(output);

        await _analyzer.AnalyzeAsync(source, output, null, TestContext.Current.CancellationToken);

        Assert.Equal(sourceHash, Sha256(source));
        Assert.Equal(outputHash, Sha256(output));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnalyzeAsync_CancelledToken_PropagatesCancellation()
    {
        string source = CreateCbz("source.cbz", ("001.png", CreateGrayNoisePng(16, 16, seed: 1)));
        string output = CreateCbz("output.cbz", ("001.jpg", CreateColorJpeg(16, 16)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _analyzer.AnalyzeAsync(source, output, null, new CancellationToken(canceled: true))
        );
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void SetMarker(UpscalerMarkerReadResult result) =>
        _markerReader
            .ReadUpscalerMarkerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(result);

    private void SetMarkerFound(UpscalerJsonDocumentDto document) =>
        SetMarker(new UpscalerMarkerReadResult(UpscalerMarkerReadStatus.Found, document));

    private static UpscalerJsonDocumentDto LegacyMarker(
        int scale,
        CompressionFormat format,
        int quality
    ) =>
        new()
        {
            Name = "legacy",
            UpscalerMethod = UpscalerMethod.MangaJaNai,
            ScalingFactor = scale,
            CompressionFormat = format,
            Quality = quality,
            Pages = null,
        };

    private string CreateCbz(string name, params (string EntryName, byte[] Content)[] entries)
    {
        string path = Path.Combine(_tempDir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string entryName, byte[] content) in entries)
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName);
            using Stream stream = entry.Open();
            stream.Write(content);
        }

        return path;
    }

    private static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>Greyscale sharp image (alternating columns) as PNG: confidently grayscale, never smart-downscaled.</summary>
    private static byte[] CreateGraySharpPng(int width, int height)
    {
        using NetVips.Image image = CreateSharpImage(width, height);
        return image.PngsaveBuffer();
    }

    private static byte[] CreateGraySharpJpeg(int width, int height)
    {
        using NetVips.Image image = CreateSharpImage(width, height);
        return image.JpegsaveBuffer(q: 95);
    }

    private static byte[] CreateGrayNoisePng(int width, int height, int seed)
    {
        using NetVips.Image image = CreateGrayNoiseImage(width, height, seed);
        return image.PngsaveBuffer();
    }

    private static byte[] CreateGrayNoiseJpeg(int width, int height, int seed)
    {
        using NetVips.Image image = CreateGrayNoiseImage(width, height, seed);
        return image.JpegsaveBuffer(q: 95);
    }

    private static byte[] CreateColorCheckerboardPng(int width, int height)
    {
        using NetVips.Image image = CreateColorCheckerboardImage(width, height);
        return image.PngsaveBuffer();
    }

    private static byte[] CreateColorJpeg(int width, int height)
    {
        using NetVips.Image image = CreateColorCheckerboardImage(width, height);
        return image.JpegsaveBuffer(q: 95);
    }

    private static byte[] CreateColorWebp(int width, int height)
    {
        using NetVips.Image image = CreateColorCheckerboardImage(width, height);
        return image.WebpsaveBuffer(q: 90);
    }

    private static byte[] CreateWeakChromaPng(int width, int height)
    {
        // One pixel in five carries (v, v+20, v+20): 16 per coloured pixel over a fifth of the
        // page → score 16/15 ≈ 1.067, colour but inside the boundary margin.
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                int v = 1 + ((x * 7 + y * 13) % 126);
                if ((x + y) % 5 == 0)
                {
                    pixels[i] = (byte)v;
                    pixels[i + 1] = (byte)(v + 20);
                    pixels[i + 2] = (byte)(v + 20);
                }
                else
                {
                    pixels[i] = (byte)v;
                    pixels[i + 1] = (byte)v;
                    pixels[i + 2] = (byte)v;
                }
            }
        }

        using NetVips.Image image = NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
        return image.PngsaveBuffer();
    }

    private static byte[] CreateBeyondMarginChromaPng(int width, int height)
    {
        // One pixel in four carries (v, v+20, v+20): 16 per coloured pixel over a quarter of
        // the page → score 16/12 ≈ 1.333, colour beyond the boundary margin (ratio + 0.25).
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                int v = 1 + ((x * 7 + y * 13) % 126);
                if ((x + y) % 4 == 0)
                {
                    pixels[i] = (byte)v;
                    pixels[i + 1] = (byte)(v + 20);
                    pixels[i + 2] = (byte)(v + 20);
                }
                else
                {
                    pixels[i] = (byte)v;
                    pixels[i + 1] = (byte)v;
                    pixels[i + 2] = (byte)v;
                }
            }
        }

        using NetVips.Image image = NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
        return image.PngsaveBuffer();
    }

    private static byte[] CreateBorderlineGrayPng(int width, int height)
    {
        // Half neutral, half (v, v+15, v+15): score exactly 1.0 — inside the source margin.
        byte[] pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 3;
                int v = 1 + ((x * 7 + y * 13) % 126);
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

        using NetVips.Image image = NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
        return image.PngsaveBuffer();
    }

    private static NetVips.Image CreateSharpImage(int width, int height)
    {
        byte[] pixels = new byte[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i % width % 2 == 0 ? 255 : 0);
        }

        return NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            1,
            NetVips.Enums.BandFormat.Uchar
        );
    }

    private static NetVips.Image CreateGrayNoiseImage(int width, int height, int seed)
    {
        byte[] pixels = new byte[width * height * 3];
        int state = seed;
        for (int i = 0; i < width * height; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            byte value = (byte)(1 + Math.Abs(state) % 254);
            pixels[i * 3] = value;
            pixels[i * 3 + 1] = value;
            pixels[i * 3 + 2] = value;
        }

        return NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
    }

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

        return NetVips.Image.NewFromMemory(
            pixels,
            width,
            height,
            3,
            NetVips.Enums.BandFormat.Uchar
        );
    }
}
