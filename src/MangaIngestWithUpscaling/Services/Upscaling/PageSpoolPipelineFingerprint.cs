using System.Text;
using MangaIngestWithUpscaling.Shared.Helpers;

namespace MangaIngestWithUpscaling.Services.Upscaling;

/// <summary>
///     Canonical, deterministic fingerprint of the pipeline a spool attempt serves: the content
///     identity, the engine identity and the full page descriptor list. The spool adopts an existing
///     on-disk attempt only when the pipeline fingerprint matches, so any difference — source,
///     profile, engine or page set — gets a fresh attempt instead of mixing two pipelines' bytes.
/// </summary>
public static class PageSpoolPipelineFingerprint
{
    /// <summary>
    ///     Computes the fingerprint. Every component is length-prefixed, so a value containing the
    ///     separator characters cannot impersonate a field boundary and two different descriptor
    ///     lists can never produce the same string.
    /// </summary>
    public static string Compute(
        string identity,
        string engineIdentity,
        IReadOnlyList<SpoolPageDescriptor> pages
    )
    {
        var material = new StringBuilder();
        material.Append("miwu-pipeline|1|");
        AppendLengthPrefixed(material, identity);
        AppendLengthPrefixed(material, engineIdentity);
        material.Append('|').Append(pages.Count);
        foreach (SpoolPageDescriptor page in pages)
        {
            material.Append('|');
            AppendLengthPrefixed(
                material,
                page.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)
            );
            AppendLengthPrefixed(material, page.SourceName);
            AppendLengthPrefixed(material, page.OutputName);
        }

        return ContentHash.ComputeSha256Hex(Encoding.UTF8.GetBytes(material.ToString()));
    }

    private static void AppendLengthPrefixed(StringBuilder builder, string value) =>
        builder.Append(value.Length).Append(':').Append(value);
}
