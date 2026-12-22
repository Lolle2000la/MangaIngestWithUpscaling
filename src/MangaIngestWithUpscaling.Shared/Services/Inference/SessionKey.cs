using MangaIngestWithUpscaling.Shared.Configuration;

namespace MangaIngestWithUpscaling.Shared.Services.Inference;

/// <summary>
/// Builds the variant string the upscale session cache keys a session by, next to the model's
/// full path. Two pages may only share a cached session when everything that decides the
/// session's execution-provider buffers and arenas matches: the backend it runs on, the input
/// dtype the model was built for, the padded tile tensor shape it is inferred at, and the scale
/// the output geometry is composed for. Anything differing here is a distinct cache entry.
/// <para>
/// The model path is deliberately not part of the variant: the cache keys entries by
/// (model full path, variant), and <c>InvalidateSession(modelPath)</c> retires every entry of a
/// model across variants and namespaces — embedding the path in the variant string would make
/// that unfindable and would double the path in every log line.
/// </para>
/// </summary>
public static class SessionKey
{
    /// <summary>
    /// The variant for an upscale session of <paramref name="modelPath"/> running fp16/fp32 on
    /// <paramref name="backend"/> at the padded tensor shape <paramref name="tensorWidth"/> x
    /// <paramref name="tensorHeight"/> composed for <paramref name="scale"/>.
    /// </summary>
    public static string ForUpscale(
        GpuBackend backend,
        bool isFp16,
        int tensorWidth,
        int tensorHeight,
        int scale
    ) =>
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{backend}|{(isFp16 ? "fp16" : "fp32")}|{tensorWidth}x{tensorHeight}|{scale}x"
        );
}
