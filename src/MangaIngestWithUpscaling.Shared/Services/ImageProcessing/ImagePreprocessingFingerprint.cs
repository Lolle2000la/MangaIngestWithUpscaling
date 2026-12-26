using System.Globalization;
using System.Text;
using MangaIngestWithUpscaling.Shared.Configuration;

namespace MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

/// <summary>
/// The stable fingerprint of the effective preprocessing options. The server owns these options and
/// sends them to the worker, so they belong in the server-computed content identity: a change to
/// them must discard the spool (otherwise pages preprocessed differently could be assembled into one
/// chapter). The worker's engine identity deliberately excludes them.
/// <para>
/// Both the streamed path (<c>PageManifestBuilder</c>) and the local whole-CBZ path
/// (<c>OnnxUpscaleEngine</c>) use this one implementation so the two identities cannot drift. The
/// material string is persisted inside content identities: do not reorder or reformat it casually,
/// or every chapter will be treated as changed.
/// </para>
/// </summary>
public static class ImagePreprocessingFingerprint
{
    public static string Compute(ImagePreprocessingOptions options)
    {
        var material = new StringBuilder();
        material
            .Append(
                options.MaxDimension is null or 0
                    ? "-"
                    : options.MaxDimension.Value.ToString(CultureInfo.InvariantCulture)
            )
            .Append('|')
            .Append(options.EnableSmartDownscale)
            .Append('|');
        if (options.EnableSmartDownscale)
        {
            material
                .Append(options.SmartDownscaleThreshold.ToString("R", CultureInfo.InvariantCulture))
                .Append('|')
                .Append(options.SmartDownscaleFactor.ToString("R", CultureInfo.InvariantCulture))
                .Append('|');
        }

        foreach (ImageFormatConversionRule rule in options.FormatConversionRules ?? [])
        {
            material
                .Append(rule.FromFormat)
                .Append('>')
                .Append(rule.ToFormat)
                .Append('@')
                .Append(rule.Quality?.ToString(CultureInfo.InvariantCulture) ?? "-")
                .Append(',');
        }

        // Appended last so the persisted material's existing shape (dimension | smart downscale |
        // rules) stays a prefix of it: the grayscale threshold changes which model a page is
        // routed to, so it belongs in the identity, but a reader of an older stored fingerprint
        // must see the change as one added segment rather than a reshuffle.
        material
            .Append("|grayscale=")
            .Append(
                options.GrayscaleDetectionThreshold.ToString("R", CultureInfo.InvariantCulture)
            );

        return material.ToString();
    }
}
