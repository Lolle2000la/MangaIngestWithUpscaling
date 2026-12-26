using MangaIngestWithUpscaling.Shared.Services.Upscaling;

namespace MangaIngestWithUpscaling.Shared.Tests.Services.Upscaling;

/// <summary>
///     Pins <see cref="UpscaleModel" /> against the shipped model packages: every file the
///     download path expects (resolved through <see cref="ModelFileNames" />, exactly like
///     <c>MangaJaNaiUpscaler.ExpectedModelFiles</c>) maps to a distinct defined enum member, the
///     enum's explicit numbers are frozen, and every lookup entry point is tolerant of unknown
///     tokens.
/// </summary>
public class UpscaleModelMappingTests
{
    /// <summary>
    ///     The on-disk names every shipped package extracts to, in package/file order: first the
    ///     32 fp16 variants, then the 32 fp32 counterparts (the names
    ///     <see cref="ModelFileNames.Resolve" /> produces for the fp32 archives).
    /// </summary>
    private static IReadOnlyList<string> ExpectedModelFileNames()
    {
        var names = new List<string>();
        foreach (
            MangaJaNaiUpscaler.ModelPackage package in Enumerable.Concat(
                MangaJaNaiUpscaler.Fp16ModelPackages,
                MangaJaNaiUpscaler.Fp32ModelPackages
            )
        )
        {
            foreach (string archiveFileName in package.ExpectedFileHashes.Keys)
            {
                names.Add(ModelFileNames.Resolve(archiveFileName, package.PrecisionSuffix));
            }
        }

        return names;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EveryShippedModelFile_MapsToADistinctDefinedModel()
    {
        IReadOnlyList<string> fileNames = ExpectedModelFileNames();

        // The packages must still ship 32 fp16 + 32 fp32 files, all with distinct on-disk names.
        Assert.Equal(64, fileNames.Count);
        Assert.Equal(64, fileNames.Distinct(StringComparer.Ordinal).Count());

        var mapped = new List<UpscaleModel>();
        foreach (string fileName in fileNames)
        {
            UpscaleModel model = UpscaleModelMapping.FromFileNameOrUnknown(fileName);
            Assert.NotEqual(UpscaleModel.Unknown, model);
            mapped.Add(model);
        }

        // Every file maps to a different model, and together they cover exactly the defined enum.
        Assert.Equal(64, mapped.Distinct().Count());
        Assert.Equal(
            Enum.GetValues<UpscaleModel>().Where(model => model != UpscaleModel.Unknown).Order(),
            mapped.Order()
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Fp32Copies_CarryTheFp32Marker_AndFp16CopiesKeepTheirShippedNames()
    {
        IReadOnlyList<string> fileNames = ExpectedModelFileNames();
        IReadOnlyList<string> fp16Names = fileNames.Take(32).ToList();
        IReadOnlyList<string> fp32Names = fileNames.Skip(32).ToList();

        Assert.All(fp32Names, name => Assert.True(ModelFileNames.IsFp32(name), name));
        Assert.All(fp16Names, name => Assert.False(ModelFileNames.IsFp32(name), name));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetFileName_RoundTripsEveryDefinedModel()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (UpscaleModel model in Enum.GetValues<UpscaleModel>())
        {
            if (model == UpscaleModel.Unknown)
            {
                continue;
            }

            string? fileName = UpscaleModelMapping.GetFileName(model);
            Assert.NotNull(fileName);
            Assert.EndsWith(".onnx", fileName!, StringComparison.Ordinal);
            Assert.True(seen.Add(fileName!), $"{fileName} is assigned to more than one model");
            Assert.Equal(model, UpscaleModelMapping.FromFileNameOrUnknown(fileName));
        }

        Assert.Equal(64, seen.Count);
        Assert.Null(UpscaleModelMapping.GetFileName(UpscaleModel.Unknown));
    }

    [Theory]
    [InlineData(
        "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
        UpscaleModel.MangaJaNai2x1200pV1Esrgan70k
    )]
    [InlineData("2x_MangaJaNai_1200p_V1_ESRGAN_70k", UpscaleModel.MangaJaNai2x1200pV1Esrgan70k)]
    [InlineData(
        "/models/2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
        UpscaleModel.MangaJaNai2x1200pV1Esrgan70k
    )]
    [InlineData(
        @"C:\models\nested\4x_IllustrationJaNai_V3detail_HAT_L_28k_fp32.onnx",
        UpscaleModel.IllustrationJaNai4xV3DetailHatL28kFp32
    )]
    [InlineData(
        "2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp16.onnx",
        UpscaleModel.IllustrationJaNai2xV3DenoiseSpanS30k
    )]
    [InlineData(
        "4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_bf16.onnx",
        UpscaleModel.IllustrationJaNai4xV3DenoiseFdatXl32k
    )]
    [Trait("Category", "Unit")]
    public void FromFileNameOrUnknown_MapsShippedNamesWithOrWithoutPathAndExtension(
        string fileNameOrPath,
        UpscaleModel expected
    )
    {
        Assert.Equal(expected, UpscaleModelMapping.FromFileNameOrUnknown(fileNameOrPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("custom_model.onnx")]
    [InlineData("page_break_detector.onnx")]
    [InlineData("2x_MangaJaNai_1200p_V1_ESRGAN_70k_v2.onnx")]
    [InlineData("/models/")]
    [Trait("Category", "Unit")]
    public void FromFileNameOrUnknown_CustomOrEmpty_IsUnknown(string? fileNameOrPath)
    {
        Assert.Equal(
            UpscaleModel.Unknown,
            UpscaleModelMapping.FromFileNameOrUnknown(fileNameOrPath)
        );
    }

    [Theory]
    [InlineData(null, UpscaleModel.Unknown)]
    [InlineData(0, UpscaleModel.Unknown)]
    [InlineData(1, UpscaleModel.MangaJaNai2x1200pV1Esrgan70k)]
    [InlineData(32, UpscaleModel.IllustrationJaNai4xV3DetailHatL28k)]
    [InlineData(33, UpscaleModel.MangaJaNai2x1200pV1Esrgan70kFp32)]
    [InlineData(64, UpscaleModel.IllustrationJaNai4xV3DetailHatL28kFp32)]
    [InlineData(65, UpscaleModel.Unknown)]
    [InlineData(-1, UpscaleModel.Unknown)]
    [InlineData(int.MaxValue, UpscaleModel.Unknown)]
    [Trait("Category", "Unit")]
    public void FromNumeric_UndefinedValues_AreUnknownWithoutThrowing(
        int? value,
        UpscaleModel expected
    )
    {
        Assert.Equal(expected, UpscaleModelMapping.FromNumeric(value));
    }

    [Theory]
    [InlineData("1", true, UpscaleModel.MangaJaNai2x1200pV1Esrgan70k)]
    [InlineData("64", true, UpscaleModel.IllustrationJaNai4xV3DetailHatL28kFp32)]
    [InlineData("0", false, UpscaleModel.Unknown)]
    [InlineData("99", false, UpscaleModel.Unknown)]
    [InlineData("-1", false, UpscaleModel.Unknown)]
    [InlineData("MangaJaNai2x1200pV1Esrgan70k", true, UpscaleModel.MangaJaNai2x1200pV1Esrgan70k)]
    [InlineData(
        "illustrationjanai2xv3denoisespans30kfp32",
        true,
        UpscaleModel.IllustrationJaNai2xV3DenoiseSpanS30kFp32
    )]
    [InlineData(
        "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx",
        true,
        UpscaleModel.MangaJaNai2x1200pV1Esrgan70k
    )]
    [InlineData(
        "/some/dir/4x_IllustrationJaNai_V3detail_HAT_L_28k_fp32.onnx",
        true,
        UpscaleModel.IllustrationJaNai4xV3DetailHatL28kFp32
    )]
    [InlineData("not-a-model", false, UpscaleModel.Unknown)]
    [InlineData("", false, UpscaleModel.Unknown)]
    [InlineData(null, false, UpscaleModel.Unknown)]
    [Trait("Category", "Unit")]
    public void TryGetValue_AcceptsNumbersNamesAndFileNames(
        string? token,
        bool expectedSuccess,
        UpscaleModel expected
    )
    {
        bool success = UpscaleModelMapping.TryGetValue(token, out UpscaleModel model);
        Assert.Equal(expectedSuccess, success);
        Assert.Equal(expected, model);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void UpscaleModel_ExplicitNumbers_AreFrozen()
    {
        // The stored markers reference these numbers, so the whole table is pinned: name -> value.
        var expected = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Unknown"] = 0,
            ["MangaJaNai2x1200pV1Esrgan70k"] = 1,
            ["MangaJaNai2x1300pV1Esrgan75k"] = 2,
            ["MangaJaNai2x1400pV1Esrgan70k"] = 3,
            ["MangaJaNai2x1500pV1Esrgan90k"] = 4,
            ["MangaJaNai2x1600pV1Esrgan90k"] = 5,
            ["MangaJaNai2x1920pV1Esrgan70k"] = 6,
            ["MangaJaNai2x2048pV1Esrgan95k"] = 7,
            ["MangaJaNai4x1200pV1Esrgan70k"] = 8,
            ["MangaJaNai4x1300pV1Esrgan75k"] = 9,
            ["MangaJaNai4x1400pV1Esrgan105k"] = 10,
            ["MangaJaNai4x1500pV1Esrgan105k"] = 11,
            ["MangaJaNai4x1600pV1Esrgan70k"] = 12,
            ["MangaJaNai4x1920pV1Esrgan105k"] = 13,
            ["MangaJaNai4x2048pV1Esrgan70k"] = 14,
            ["IllustrationJaNai2xV1Esrgan120k"] = 15,
            ["IllustrationJaNai4xV1Dat2190k"] = 16,
            ["IllustrationJaNai4xV1Esrgan135k"] = 17,
            ["IllustrationJaNai2xV2standardFdatMUnshuffle40k"] = 18,
            ["IllustrationJaNai4xV2standardDat227k"] = 19,
            ["IllustrationJaNai4xV2standardFdatM52k"] = 20,
            ["IllustrationJaNai4xV2standardFdatXl18k"] = 21,
            ["IllustrationJaNai2xV3DenoiseFdatMUnshuffle30k"] = 22,
            ["IllustrationJaNai2xV3DenoiseSpanS30k"] = 23,
            ["IllustrationJaNai4xV3DenoiseDat227k"] = 24,
            ["IllustrationJaNai4xV3DenoiseFdatM47k"] = 25,
            ["IllustrationJaNai4xV3DenoiseFdatXl32k"] = 26,
            ["IllustrationJaNai2xV3DetailFdatMUnshuffle40k"] = 27,
            ["IllustrationJaNai2xV3DetailSpanS40k"] = 28,
            ["IllustrationJaNai4xV3DetailDat228k"] = 29,
            ["IllustrationJaNai4xV3DetailFdatM40k"] = 30,
            ["IllustrationJaNai4xV3DetailFdatXl27k"] = 31,
            ["IllustrationJaNai4xV3DetailHatL28k"] = 32,
            ["MangaJaNai2x1200pV1Esrgan70kFp32"] = 33,
            ["MangaJaNai2x1300pV1Esrgan75kFp32"] = 34,
            ["MangaJaNai2x1400pV1Esrgan70kFp32"] = 35,
            ["MangaJaNai2x1500pV1Esrgan90kFp32"] = 36,
            ["MangaJaNai2x1600pV1Esrgan90kFp32"] = 37,
            ["MangaJaNai2x1920pV1Esrgan70kFp32"] = 38,
            ["MangaJaNai2x2048pV1Esrgan95kFp32"] = 39,
            ["MangaJaNai4x1200pV1Esrgan70kFp32"] = 40,
            ["MangaJaNai4x1300pV1Esrgan75kFp32"] = 41,
            ["MangaJaNai4x1400pV1Esrgan105kFp32"] = 42,
            ["MangaJaNai4x1500pV1Esrgan105kFp32"] = 43,
            ["MangaJaNai4x1600pV1Esrgan70kFp32"] = 44,
            ["MangaJaNai4x1920pV1Esrgan105kFp32"] = 45,
            ["MangaJaNai4x2048pV1Esrgan70kFp32"] = 46,
            ["IllustrationJaNai2xV1Esrgan120kFp32"] = 47,
            ["IllustrationJaNai4xV1Dat2190kFp32"] = 48,
            ["IllustrationJaNai4xV1Esrgan135kFp32"] = 49,
            ["IllustrationJaNai2xV2standardFdatMUnshuffle40kFp32"] = 50,
            ["IllustrationJaNai4xV2standardDat227kFp32"] = 51,
            ["IllustrationJaNai4xV2standardFdatM52kFp32"] = 52,
            ["IllustrationJaNai4xV2standardFdatXl18kFp32"] = 53,
            ["IllustrationJaNai2xV3DenoiseFdatMUnshuffle30kFp32"] = 54,
            ["IllustrationJaNai2xV3DenoiseSpanS30kFp32"] = 55,
            ["IllustrationJaNai4xV3DenoiseDat227kFp32"] = 56,
            ["IllustrationJaNai4xV3DenoiseFdatM47kFp32"] = 57,
            ["IllustrationJaNai4xV3DenoiseFdatXl32kFp32"] = 58,
            ["IllustrationJaNai2xV3DetailFdatMUnshuffle40kFp32"] = 59,
            ["IllustrationJaNai2xV3DetailSpanS40kFp32"] = 60,
            ["IllustrationJaNai4xV3DetailDat228kFp32"] = 61,
            ["IllustrationJaNai4xV3DetailFdatM40kFp32"] = 62,
            ["IllustrationJaNai4xV3DetailFdatXl27kFp32"] = 63,
            ["IllustrationJaNai4xV3DetailHatL28kFp32"] = 64,
        };

        UpscaleModel[] values = Enum.GetValues<UpscaleModel>();
        Assert.Equal(expected.Count, values.Length);
        Assert.Equal(values.Length, values.Select(value => (int)value).Distinct().Count());

        foreach (KeyValuePair<string, int> pair in expected)
        {
            Assert.True(
                Enum.TryParse<UpscaleModel>(pair.Key, out UpscaleModel parsed),
                $"enum member '{pair.Key}' is missing"
            );
            Assert.Equal(pair.Value, (int)parsed);
        }

        Assert.Equal(0, (int)UpscaleModel.Unknown);
    }
}
