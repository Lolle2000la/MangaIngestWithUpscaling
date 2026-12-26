namespace MangaIngestWithUpscaling.Shared.Services.Upscaling;

/// <summary>
///     One shipped upscaler model file: the numeric identity a per-page marker records so a chapter
///     can be traced back to the model that produced it without re-reading the models directory.
///     <para>
///     Every member carries an explicit constant and the numbering is frozen: the 32 fp16-package
///     variants take 1..32 in package/file order (MangaJaNai V1, IllustrationJaNai V1, V2standard,
///     V3denoise, V3detail), then their 32 fp32 counterparts (the names <see cref="ModelFileNames" />
///     resolves for the fp32 archives) take 33..64 with an <c>Fp32</c> name suffix. Never renumber
///     or insert — stored markers reference these numbers.
///     </para>
/// </summary>
public enum UpscaleModel
{
    /// <summary>No model identified (undefined numeric, unknown file, or absent).</summary>
    Unknown = 0,

    // MangaJaNai V1 (fp16 package), 2x.
    MangaJaNai2x1200pV1Esrgan70k = 1,
    MangaJaNai2x1300pV1Esrgan75k = 2,
    MangaJaNai2x1400pV1Esrgan70k = 3,
    MangaJaNai2x1500pV1Esrgan90k = 4,
    MangaJaNai2x1600pV1Esrgan90k = 5,
    MangaJaNai2x1920pV1Esrgan70k = 6,
    MangaJaNai2x2048pV1Esrgan95k = 7,

    // MangaJaNai V1 (fp16 package), 4x.
    MangaJaNai4x1200pV1Esrgan70k = 8,
    MangaJaNai4x1300pV1Esrgan75k = 9,
    MangaJaNai4x1400pV1Esrgan105k = 10,
    MangaJaNai4x1500pV1Esrgan105k = 11,
    MangaJaNai4x1600pV1Esrgan70k = 12,
    MangaJaNai4x1920pV1Esrgan105k = 13,
    MangaJaNai4x2048pV1Esrgan70k = 14,

    // IllustrationJaNai V1 (fp16 package).
    IllustrationJaNai2xV1Esrgan120k = 15,
    IllustrationJaNai4xV1Dat2190k = 16,
    IllustrationJaNai4xV1Esrgan135k = 17,

    // IllustrationJaNai V2standard (fp16 package).
    IllustrationJaNai2xV2standardFdatMUnshuffle40k = 18,
    IllustrationJaNai4xV2standardDat227k = 19,
    IllustrationJaNai4xV2standardFdatM52k = 20,
    IllustrationJaNai4xV2standardFdatXl18k = 21,

    // IllustrationJaNai V3denoise (fp16 package).
    IllustrationJaNai2xV3DenoiseFdatMUnshuffle30k = 22,
    IllustrationJaNai2xV3DenoiseSpanS30k = 23,
    IllustrationJaNai4xV3DenoiseDat227k = 24,
    IllustrationJaNai4xV3DenoiseFdatM47k = 25,
    IllustrationJaNai4xV3DenoiseFdatXl32k = 26,

    // IllustrationJaNai V3detail (fp16 package).
    IllustrationJaNai2xV3DetailFdatMUnshuffle40k = 27,
    IllustrationJaNai2xV3DetailSpanS40k = 28,
    IllustrationJaNai4xV3DetailDat228k = 29,
    IllustrationJaNai4xV3DetailFdatM40k = 30,
    IllustrationJaNai4xV3DetailFdatXl27k = 31,
    IllustrationJaNai4xV3DetailHatL28k = 32,

    // The fp32 copies of the files above, in the same order (33..64).
    MangaJaNai2x1200pV1Esrgan70kFp32 = 33,
    MangaJaNai2x1300pV1Esrgan75kFp32 = 34,
    MangaJaNai2x1400pV1Esrgan70kFp32 = 35,
    MangaJaNai2x1500pV1Esrgan90kFp32 = 36,
    MangaJaNai2x1600pV1Esrgan90kFp32 = 37,
    MangaJaNai2x1920pV1Esrgan70kFp32 = 38,
    MangaJaNai2x2048pV1Esrgan95kFp32 = 39,
    MangaJaNai4x1200pV1Esrgan70kFp32 = 40,
    MangaJaNai4x1300pV1Esrgan75kFp32 = 41,
    MangaJaNai4x1400pV1Esrgan105kFp32 = 42,
    MangaJaNai4x1500pV1Esrgan105kFp32 = 43,
    MangaJaNai4x1600pV1Esrgan70kFp32 = 44,
    MangaJaNai4x1920pV1Esrgan105kFp32 = 45,
    MangaJaNai4x2048pV1Esrgan70kFp32 = 46,
    IllustrationJaNai2xV1Esrgan120kFp32 = 47,
    IllustrationJaNai4xV1Dat2190kFp32 = 48,
    IllustrationJaNai4xV1Esrgan135kFp32 = 49,
    IllustrationJaNai2xV2standardFdatMUnshuffle40kFp32 = 50,
    IllustrationJaNai4xV2standardDat227kFp32 = 51,
    IllustrationJaNai4xV2standardFdatM52kFp32 = 52,
    IllustrationJaNai4xV2standardFdatXl18kFp32 = 53,
    IllustrationJaNai2xV3DenoiseFdatMUnshuffle30kFp32 = 54,
    IllustrationJaNai2xV3DenoiseSpanS30kFp32 = 55,
    IllustrationJaNai4xV3DenoiseDat227kFp32 = 56,
    IllustrationJaNai4xV3DenoiseFdatM47kFp32 = 57,
    IllustrationJaNai4xV3DenoiseFdatXl32kFp32 = 58,
    IllustrationJaNai2xV3DetailFdatMUnshuffle40kFp32 = 59,
    IllustrationJaNai2xV3DetailSpanS40kFp32 = 60,
    IllustrationJaNai4xV3DetailDat228kFp32 = 61,
    IllustrationJaNai4xV3DetailFdatM40kFp32 = 62,
    IllustrationJaNai4xV3DetailFdatXl27kFp32 = 63,
    IllustrationJaNai4xV3DetailHatL28kFp32 = 64,
}

/// <summary>
///     Maps between <see cref="UpscaleModel" /> values and the tokens a marker or a job can carry:
///     the stored numeric, the enum member name and the shipped on-disk file name (with or without
///     the <c>.onnx</c> extension, with or without a directory). Every lookup is tolerant: an
///     unrecognized token resolves to <see cref="UpscaleModel.Unknown" /> instead of throwing.
/// </summary>
public static class UpscaleModelMapping
{
    /// <summary>
    ///     Every shipped model file with the enum it identifies, in frozen numeric order. The file
    ///     names are the on-disk names: the fp16 package names as shipped, the fp32 copies as
    ///     <see cref="ModelFileNames.Resolve" /> renames them.
    /// </summary>
    private static readonly (UpscaleModel Model, string FileName)[] ShippedFiles =
    [
        (UpscaleModel.MangaJaNai2x1200pV1Esrgan70k, "2x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"),
        (UpscaleModel.MangaJaNai2x1300pV1Esrgan75k, "2x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx"),
        (UpscaleModel.MangaJaNai2x1400pV1Esrgan70k, "2x_MangaJaNai_1400p_V1_ESRGAN_70k.onnx"),
        (UpscaleModel.MangaJaNai2x1500pV1Esrgan90k, "2x_MangaJaNai_1500p_V1_ESRGAN_90k.onnx"),
        (UpscaleModel.MangaJaNai2x1600pV1Esrgan90k, "2x_MangaJaNai_1600p_V1_ESRGAN_90k.onnx"),
        (UpscaleModel.MangaJaNai2x1920pV1Esrgan70k, "2x_MangaJaNai_1920p_V1_ESRGAN_70k.onnx"),
        (UpscaleModel.MangaJaNai2x2048pV1Esrgan95k, "2x_MangaJaNai_2048p_V1_ESRGAN_95k.onnx"),
        (UpscaleModel.MangaJaNai4x1200pV1Esrgan70k, "4x_MangaJaNai_1200p_V1_ESRGAN_70k.onnx"),
        (UpscaleModel.MangaJaNai4x1300pV1Esrgan75k, "4x_MangaJaNai_1300p_V1_ESRGAN_75k.onnx"),
        (UpscaleModel.MangaJaNai4x1400pV1Esrgan105k, "4x_MangaJaNai_1400p_V1_ESRGAN_105k.onnx"),
        (UpscaleModel.MangaJaNai4x1500pV1Esrgan105k, "4x_MangaJaNai_1500p_V1_ESRGAN_105k.onnx"),
        (UpscaleModel.MangaJaNai4x1600pV1Esrgan70k, "4x_MangaJaNai_1600p_V1_ESRGAN_70k.onnx"),
        (UpscaleModel.MangaJaNai4x1920pV1Esrgan105k, "4x_MangaJaNai_1920p_V1_ESRGAN_105k.onnx"),
        (UpscaleModel.MangaJaNai4x2048pV1Esrgan70k, "4x_MangaJaNai_2048p_V1_ESRGAN_70k.onnx"),
        (UpscaleModel.IllustrationJaNai2xV1Esrgan120k, "2x_IllustrationJaNai_V1_ESRGAN_120k.onnx"),
        (UpscaleModel.IllustrationJaNai4xV1Dat2190k, "4x_IllustrationJaNai_V1_DAT2_190k.onnx"),
        (UpscaleModel.IllustrationJaNai4xV1Esrgan135k, "4x_IllustrationJaNai_V1_ESRGAN_135k.onnx"),
        (
            UpscaleModel.IllustrationJaNai2xV2standardFdatMUnshuffle40k,
            "2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV2standardDat227k,
            "4x_IllustrationJaNai_V2standard_DAT2_27k.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV2standardFdatM52k,
            "4x_IllustrationJaNai_V2standard_FDAT_M_52k.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV2standardFdatXl18k,
            "4x_IllustrationJaNai_V2standard_FDAT_XL_18k.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DenoiseFdatMUnshuffle30k,
            "2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DenoiseSpanS30k,
            "2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DenoiseDat227k,
            "4x_IllustrationJaNai_V3denoise_DAT2_27k_bf16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DenoiseFdatM47k,
            "4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DenoiseFdatXl32k,
            "4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_bf16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DetailFdatMUnshuffle40k,
            "2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DetailSpanS40k,
            "2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailDat228k,
            "4x_IllustrationJaNai_V3detail_DAT2_28k_bf16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailFdatM40k,
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailFdatXl27k,
            "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_bf16.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailHatL28k,
            "4x_IllustrationJaNai_V3detail_HAT_L_28k_bf16.onnx"
        ),
        (
            UpscaleModel.MangaJaNai2x1200pV1Esrgan70kFp32,
            "2x_MangaJaNai_1200p_V1_ESRGAN_70k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai2x1300pV1Esrgan75kFp32,
            "2x_MangaJaNai_1300p_V1_ESRGAN_75k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai2x1400pV1Esrgan70kFp32,
            "2x_MangaJaNai_1400p_V1_ESRGAN_70k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai2x1500pV1Esrgan90kFp32,
            "2x_MangaJaNai_1500p_V1_ESRGAN_90k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai2x1600pV1Esrgan90kFp32,
            "2x_MangaJaNai_1600p_V1_ESRGAN_90k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai2x1920pV1Esrgan70kFp32,
            "2x_MangaJaNai_1920p_V1_ESRGAN_70k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai2x2048pV1Esrgan95kFp32,
            "2x_MangaJaNai_2048p_V1_ESRGAN_95k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai4x1200pV1Esrgan70kFp32,
            "4x_MangaJaNai_1200p_V1_ESRGAN_70k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai4x1300pV1Esrgan75kFp32,
            "4x_MangaJaNai_1300p_V1_ESRGAN_75k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai4x1400pV1Esrgan105kFp32,
            "4x_MangaJaNai_1400p_V1_ESRGAN_105k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai4x1500pV1Esrgan105kFp32,
            "4x_MangaJaNai_1500p_V1_ESRGAN_105k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai4x1600pV1Esrgan70kFp32,
            "4x_MangaJaNai_1600p_V1_ESRGAN_70k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai4x1920pV1Esrgan105kFp32,
            "4x_MangaJaNai_1920p_V1_ESRGAN_105k_fp32.onnx"
        ),
        (
            UpscaleModel.MangaJaNai4x2048pV1Esrgan70kFp32,
            "4x_MangaJaNai_2048p_V1_ESRGAN_70k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV1Esrgan120kFp32,
            "2x_IllustrationJaNai_V1_ESRGAN_120k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV1Dat2190kFp32,
            "4x_IllustrationJaNai_V1_DAT2_190k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV1Esrgan135kFp32,
            "4x_IllustrationJaNai_V1_ESRGAN_135k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV2standardFdatMUnshuffle40kFp32,
            "2x_IllustrationJaNai_V2standard_FDAT_M_unshuffle_40k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV2standardDat227kFp32,
            "4x_IllustrationJaNai_V2standard_DAT2_27k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV2standardFdatM52kFp32,
            "4x_IllustrationJaNai_V2standard_FDAT_M_52k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV2standardFdatXl18kFp32,
            "4x_IllustrationJaNai_V2standard_FDAT_XL_18k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DenoiseFdatMUnshuffle30kFp32,
            "2x_IllustrationJaNai_V3denoise_FDAT_M_unshuffle_30k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DenoiseSpanS30kFp32,
            "2x_IllustrationJaNai_V3denoise_SPAN_S_30k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DenoiseDat227kFp32,
            "4x_IllustrationJaNai_V3denoise_DAT2_27k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DenoiseFdatM47kFp32,
            "4x_IllustrationJaNai_V3denoise_FDAT_M_47k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DenoiseFdatXl32kFp32,
            "4x_IllustrationJaNai_V3denoise_FDAT_XL_32k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DetailFdatMUnshuffle40kFp32,
            "2x_IllustrationJaNai_V3detail_FDAT_M_unshuffle_40k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai2xV3DetailSpanS40kFp32,
            "2x_IllustrationJaNai_V3detail_SPAN_S_40k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailDat228kFp32,
            "4x_IllustrationJaNai_V3detail_DAT2_28k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailFdatM40kFp32,
            "4x_IllustrationJaNai_V3detail_FDAT_M_40k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailFdatXl27kFp32,
            "4x_IllustrationJaNai_V3detail_FDAT_XL_27k_fp32.onnx"
        ),
        (
            UpscaleModel.IllustrationJaNai4xV3DetailHatL28kFp32,
            "4x_IllustrationJaNai_V3detail_HAT_L_28k_fp32.onnx"
        ),
    ];

    // Keyed by the file name without its extension so a marker may carry either spelling; the
    // lookup is case-insensitive because the on-disk name's casing is a property of the package,
    // not of the recorded token.
    private static readonly Dictionary<string, UpscaleModel> ByFileNameStem = new(
        StringComparer.OrdinalIgnoreCase
    );

    private static readonly Dictionary<UpscaleModel, string> FileNameByModel = new();

    static UpscaleModelMapping()
    {
        foreach ((UpscaleModel model, string fileName) in ShippedFiles)
        {
            ByFileNameStem[Path.GetFileNameWithoutExtension(fileName)] = model;
            FileNameByModel[model] = fileName;
        }
    }

    /// <summary>
    ///     The model a stored numeric identifies. Null, zero, an undefined number and any value
    ///     outside the enum all resolve to <see cref="UpscaleModel.Unknown" />; never throws.
    /// </summary>
    public static UpscaleModel FromNumeric(int? value) =>
        value is int numeric && numeric != 0 && Enum.IsDefined((UpscaleModel)numeric)
            ? (UpscaleModel)numeric
            : UpscaleModel.Unknown;

    /// <summary>
    ///     The model a file name or path identifies. The directory is stripped and the
    ///     <c>.onnx</c> extension is optional; a name that is not one of the shipped files
    ///     (a custom model) resolves to <see cref="UpscaleModel.Unknown" />.
    /// </summary>
    public static UpscaleModel FromFileNameOrUnknown(string? fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return UpscaleModel.Unknown;
        }

        string fileName = fileNameOrPath!.Replace('\\', '/');
        fileName = fileName[(fileName.LastIndexOf('/') + 1)..];
        if (fileName.Length == 0)
        {
            return UpscaleModel.Unknown;
        }

        return ByFileNameStem.TryGetValue(
            Path.GetFileNameWithoutExtension(fileName),
            out UpscaleModel model
        )
            ? model
            : UpscaleModel.Unknown;
    }

    /// <summary>
    ///     Parses a marker/job token: an integer string, an enum member name (case-insensitive) or
    ///     a shipped file name/path. Returns false and <see cref="UpscaleModel.Unknown" /> for
    ///     anything else; never throws.
    /// </summary>
    public static bool TryGetValue(string? token, out UpscaleModel model)
    {
        model = UpscaleModel.Unknown;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        string trimmed = token!.Trim();

        if (int.TryParse(trimmed, out int numeric))
        {
            model = FromNumeric(numeric);
            return model != UpscaleModel.Unknown;
        }

        if (
            Enum.TryParse(trimmed, ignoreCase: true, out UpscaleModel named)
            && Enum.IsDefined(named)
        )
        {
            model = named;
            return true;
        }

        model = FromFileNameOrUnknown(trimmed);
        return model != UpscaleModel.Unknown;
    }

    /// <summary>
    ///     The canonical on-disk file name (including <c>.onnx</c>) of a defined model, for DB-to-DTO
    ///     reconstruction and tests. Null for <see cref="UpscaleModel.Unknown" />.
    /// </summary>
    public static string? GetFileName(UpscaleModel model) =>
        model != UpscaleModel.Unknown && FileNameByModel.TryGetValue(model, out string? fileName)
            ? fileName
            : null;
}
