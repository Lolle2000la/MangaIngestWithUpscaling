using System.IO.Compression;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Data.LibraryManagement;
using MangaIngestWithUpscaling.Shared.Services.Upscaling.Spool;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetVips;

namespace MangaIngestWithUpscaling.Shared.Services.Upscaling.LegacyColorRepair;

/// <summary>
///     One-time, conservative analysis of a legacy upscaled chapter against its source archive:
///     it finds the pages whose colour routing is suspect (a confidently grayscale source whose
///     upscaled page carries real chroma) and infers — or refuses to infer — the upscaler settings
///     that produced them, so a later repair run can re-execute the chapter with the right ones.
///     Archives are only ever opened read-only; nothing here modifies a library file.
/// </summary>
/// <remarks>
///     The legacy Python converter this repairs is not part of this repository — its checkout
///     (<c>/tmp/opencode/MangaJaNaiConverterGui</c>) is missing — so its exact pipeline can be
///     neither re-run nor inspected. What this analyzer claims is deliberately narrow: suspect
///     detection re-measures both sides of a pair with the shipped grayscale detector, and
///     settings inference re-derives geometry with the C# preprocessing math in
///     <see cref="ImageProcessing.ImageResizeService" /> only. Smart downscale and max dimension
///     are therefore C# feature candidates, not verified claims about what the legacy tool did;
///     nothing beyond the current deterministic math is asserted, and anything that does not
///     match a candidate uniquely is reported as unknown rather than guessed. Provisional model
///     hints are deliberately not trusted: the analyzer reads nothing but the marker root, the
///     chapter profile and the pixels themselves.
/// </remarks>
public sealed class LegacyColorRepairAnalyzer
{
    private readonly IUpscalerJsonHandlingService _markerReader;
    private readonly IOptions<UpscalerConfig> _config;
    private readonly ILogger<LegacyColorRepairAnalyzer> _logger;

    public LegacyColorRepairAnalyzer(
        IUpscalerJsonHandlingService markerReader,
        IOptions<UpscalerConfig> config,
        ILogger<LegacyColorRepairAnalyzer> logger
    )
    {
        _markerReader = markerReader;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    ///     Analyzes one legacy chapter pair: the source archive and the upscaled archive the
    ///     legacy run produced. The upscaled archive's <c>upscaler.json</c> marker decides the
    ///     route — unreadable markers fail the analysis, v2 markers (per-page metadata present)
    ///     mean there is nothing to repair, and legacy (pages-less) markers contribute their root
    ///     profile as inference hints. Pages are paired read-only and conservatively: any
    ///     structural ambiguity fails the pairing instead of guessing a pairing.
    /// </summary>
    /// <param name="sourceArchivePath">The chapter's source archive.</param>
    /// <param name="upscaledArchivePath">The legacy upscaled archive.</param>
    /// <param name="chapterProfile">
    ///     The chapter's upscaler profile, an optional quality source for the inference; null
    ///     when the chapter has none.
    /// </param>
    /// <param name="cancellationToken">Propagated through marker reads and FFT detection.</param>
    /// <returns>The chapter-level analysis result.</returns>
    /// <exception cref="InvalidDataException">The upscaled archive's marker could not be read.</exception>
    /// <exception cref="InvalidDataException">
    ///     An archive is corrupt: the zip layer's own exception is allowed to propagate.
    /// </exception>
    public async Task<LegacyColorRepairAnalysisResult> AnalyzeAsync(
        string sourceArchivePath,
        string upscaledArchivePath,
        UpscalerProfile? chapterProfile,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceArchivePath);
        ArgumentException.ThrowIfNullOrEmpty(upscaledArchivePath);

        UpscalerMarkerReadResult marker = await _markerReader
            .ReadUpscalerMarkerAsync(upscaledArchivePath, cancellationToken)
            .ConfigureAwait(false);

        UpscalerJsonDocumentDto? document = marker.Status switch
        {
            UpscalerMarkerReadStatus.Unreadable => throw new InvalidDataException(
                $"The upscaled archive's upscaler.json marker could not be read: {marker.ErrorMessage ?? "unknown error"}"
            ),
            UpscalerMarkerReadStatus.Found => marker.Document,
            _ => null,
        };

        if (document?.Pages is not null)
        {
            // A v2 marker already records per-page metadata; the one-time repair has nothing
            // to infer and the caller skips the chapter.
            _logger.LogInformation(
                "Upscaled archive {UpscaledArchivePath} already carries per-page metadata; skipping the legacy colour-repair analysis.",
                upscaledArchivePath
            );
            return new LegacyColorRepairAnalysisResult { AlreadyHasPageMetadata = true };
        }

        LegacyColorRepairMarkerRoot? markerRoot = document is null
            ? null
            : new LegacyColorRepairMarkerRoot(
                document.ScalingFactor,
                document.CompressionFormat,
                document.Quality
            );

        using ZipArchive sourceArchive = ZipFile.OpenRead(sourceArchivePath);
        using ZipArchive outputArchive = ZipFile.OpenRead(upscaledArchivePath);

        List<ZipArchiveEntry> sourcePages = CollectPageEntries(sourceArchive);
        List<ZipArchiveEntry> outputPages = CollectPageEntries(outputArchive);

        string? pairingFailure = ValidatePairing(sourcePages, outputPages);
        if (pairingFailure is not null)
        {
            _logger.LogWarning(
                "Legacy colour-repair pairing failed for {SourceArchivePath} / {UpscaledArchivePath}: {Reason}",
                sourceArchivePath,
                upscaledArchivePath,
                pairingFailure
            );
            return new LegacyColorRepairAnalysisResult
            {
                PairingFailed = true,
                PairingFailureReason = pairingFailure,
            };
        }

        UpscalerConfig config = _config.Value;
        var pages = new List<LegacyColorPageAnalysis>(sourcePages.Count);
        for (int index = 0; index < sourcePages.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pages.Add(
                AnalyzePage(
                    sourcePages[index],
                    outputPages[index],
                    index,
                    markerRoot,
                    chapterProfile,
                    config,
                    cancellationToken
                )
            );
        }

        return AggregateChapter(pages);
    }

    /// <summary>
    ///     The one archive page selection the pairing uses: the shared enumerator already skips
    ///     directory entries, unsafe names and unsupported extensions and returns natural name
    ///     order — the same page order the rest of the pipeline uses.
    /// </summary>
    private static List<ZipArchiveEntry> CollectPageEntries(ZipArchive archive) =>
        ArchivePageEnumerator.SelectOrderedImageEntries(archive);

    /// <summary>
    ///     The conservative pairing rules: the two archives must describe the same pages under
    ///     the same names in the same order, with one image format each and no nested entry
    ///     paths. Anything else fails the pairing — a guessed pairing would attribute the wrong
    ///     source page to an upscaled one.
    /// </summary>
    /// <returns>The failure reason code, or null when the archives pair safely.</returns>
    private static string? ValidatePairing(
        List<ZipArchiveEntry> sourcePages,
        List<ZipArchiveEntry> outputPages
    )
    {
        if (sourcePages.Any(HasNestedPath) || outputPages.Any(HasNestedPath))
        {
            return "nested entry paths";
        }

        if (DistinctExtensionGroups(sourcePages) > 1 || DistinctExtensionGroups(outputPages) > 1)
        {
            return "mixed image extensions";
        }

        if (HasDuplicateStems(sourcePages) || HasDuplicateStems(outputPages))
        {
            return "duplicate page names";
        }

        if (sourcePages.Count != outputPages.Count)
        {
            return $"page count mismatch (source has {sourcePages.Count}, upscaled has {outputPages.Count})";
        }

        for (int index = 0; index < sourcePages.Count; index++)
        {
            if (
                !string.Equals(
                    Stem(sourcePages[index]),
                    Stem(outputPages[index]),
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                return "page order mismatch";
            }
        }

        return null;
    }

    private static bool HasNestedPath(ZipArchiveEntry entry) =>
        entry.FullName.Contains('/') || entry.FullName.Contains('\\');

    private static int DistinctExtensionGroups(List<ZipArchiveEntry> entries)
    {
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in entries)
        {
            string extension = Path.GetExtension(entry.FullName).ToLowerInvariant();
            // .jpg and .jpeg are the same format under two spellings.
            groups.Add(extension is ".jpg" or ".jpeg" ? ".jpg" : extension);
        }

        return groups.Count;
    }

    private static bool HasDuplicateStems(List<ZipArchiveEntry> entries)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return entries.Any(entry => !stems.Add(Stem(entry)));
    }

    private static string Stem(ZipArchiveEntry entry) =>
        Path.GetFileNameWithoutExtension(entry.FullName);

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>
    ///     The per-page verdict. Scores inside the margin of the detector's own decision
    ///     boundary are not trustworthy verdicts in either direction, so a source score within
    ///     the margin is recorded as unknown rather than a verdict on either side of the
    ///     boundary: a grayscale source just below it (a zero score is a confident verdict,
    ///     never a borderline measurement) or a colour source just above it. A confidently
    ///     colour source routes correctly by definition (the output is not even decoded); a
    ///     confidently grayscale source whose output carries real chroma is suspect and goes to
    ///     settings inference.
    /// </summary>
    private LegacyColorPageAnalysis AnalyzePage(
        ZipArchiveEntry sourceEntry,
        ZipArchiveEntry outputEntry,
        int pageIndex,
        LegacyColorRepairMarkerRoot? markerRoot,
        UpscalerProfile? chapterProfile,
        UpscalerConfig config,
        CancellationToken cancellationToken
    )
    {
        double threshold = config.GrayscaleDetectionThreshold;
        double ratio = threshold / 12.0;
        // The margin around the boundary the detector itself uses: scores this close to it are
        // not trustworthy verdicts in either direction.
        double margin = Math.Max(0.25, ratio * 0.25);

        byte[] sourceBytes = ReadEntryBytes(sourceEntry);
        using Image source = Image.NewFromBuffer(sourceBytes, access: Enums.Access.Random);
        OnnxUpscaleEngine.GrayscaleEvaluation sourceEvaluation =
            OnnxUpscaleEngine.EvaluateGrayscale(source, threshold);

        // The combined borderline rule, one check per side of the decision boundary: a grayscale
        // source is borderline when its score sits within the margin below the boundary, and a
        // colour source when its score sits within the margin above it. The zero-score guard on
        // the grayscale side matters: a zero score is a confident verdict — an early-exit page,
        // no countable pixel, or no pixel past the deadband — not a borderline measurement, and
        // at a threshold of zero the boundary sits at zero itself.
        bool sourceBorderline = sourceEvaluation.IsGrayscale
            ? sourceEvaluation.Score > 0 && sourceEvaluation.Score > ratio - margin
            : sourceEvaluation.Score <= ratio + margin;

        if (sourceBorderline)
        {
            return BuildPage(
                pageIndex,
                sourceEntry,
                outputEntry,
                sourceEvaluation,
                outputEvaluation: null,
                LegacyColorRepairPageOutcome.Unknown,
                LegacyColorRepairDetailCodes.SourceGrayscaleBorderline
            );
        }

        if (!sourceEvaluation.IsGrayscale)
        {
            // A confidently colour source routes correctly by definition.
            return BuildPage(
                pageIndex,
                sourceEntry,
                outputEntry,
                sourceEvaluation,
                outputEvaluation: null,
                LegacyColorRepairPageOutcome.Clean
            );
        }

        byte[] outputBytes = ReadEntryBytes(outputEntry);
        using Image output = Image.NewFromBuffer(outputBytes, access: Enums.Access.Random);
        OnnxUpscaleEngine.GrayscaleEvaluation outputEvaluation =
            OnnxUpscaleEngine.EvaluateGrayscale(output, threshold);

        if (outputEvaluation.IsGrayscale)
        {
            return BuildPage(
                pageIndex,
                sourceEntry,
                outputEntry,
                sourceEvaluation,
                outputEvaluation,
                LegacyColorRepairPageOutcome.Clean
            );
        }

        if (outputEvaluation.Score <= ratio + margin)
        {
            return BuildPage(
                pageIndex,
                sourceEntry,
                outputEntry,
                sourceEvaluation,
                outputEvaluation,
                LegacyColorRepairPageOutcome.Unknown,
                LegacyColorRepairDetailCodes.OutputChromaBorderline
            );
        }

        return InferSuspectSettings(
            pageIndex,
            sourceEntry,
            outputEntry,
            source,
            output,
            sourceEvaluation,
            outputEvaluation,
            markerRoot,
            chapterProfile,
            config,
            cancellationToken
        );
    }

    /// <summary>
    ///     The settings inference for one suspect page, gated on the facts that must hold before
    ///     any geometry candidate makes sense: a known output format, and a marker root that —
    ///     when present — does not contradict the observed pages.
    /// </summary>
    private LegacyColorPageAnalysis InferSuspectSettings(
        int pageIndex,
        ZipArchiveEntry sourceEntry,
        ZipArchiveEntry outputEntry,
        Image source,
        Image output,
        OnnxUpscaleEngine.GrayscaleEvaluation sourceEvaluation,
        OnnxUpscaleEngine.GrayscaleEvaluation outputEvaluation,
        LegacyColorRepairMarkerRoot? markerRoot,
        UpscalerProfile? chapterProfile,
        UpscalerConfig config,
        CancellationToken cancellationToken
    )
    {
        CompressionFormat? outputFormat = FormatFromExtension(
            Path.GetExtension(outputEntry.FullName)
        );
        if (outputFormat is null)
        {
            return BuildPage(
                pageIndex,
                sourceEntry,
                outputEntry,
                sourceEvaluation,
                outputEvaluation,
                LegacyColorRepairPageOutcome.SuspectSettingsUnknown,
                LegacyColorRepairDetailCodes.OutputFormatUnknown
            );
        }

        if (markerRoot is not null)
        {
            if (markerRoot.Scale is < 1 or > 4)
            {
                return BuildPage(
                    pageIndex,
                    sourceEntry,
                    outputEntry,
                    sourceEvaluation,
                    outputEvaluation,
                    LegacyColorRepairPageOutcome.SuspectSettingsUnknown,
                    LegacyColorRepairDetailCodes.MarkerScaleInvalid
                );
            }

            if (markerRoot.CompressionFormat != outputFormat)
            {
                return BuildPage(
                    pageIndex,
                    sourceEntry,
                    outputEntry,
                    sourceEvaluation,
                    outputEvaluation,
                    LegacyColorRepairPageOutcome.SuspectSettingsUnknown,
                    LegacyColorRepairDetailCodes.MarkerFormatConflict
                );
            }
        }

        // The marker root's scale is authoritative when the marker is a valid legacy one; without
        // a marker every integer scale is a candidate and the geometry has to single one out.
        int[] scaleCandidates = markerRoot is null ? [1, 2, 3, 4] : [markerRoot.Scale];

        var inference = LegacyColorRepairSettingsInference.InferSettings(
            source,
            output,
            outputFormat.Value,
            scaleCandidates,
            markerRoot,
            chapterProfile,
            config,
            cancellationToken
        );

        return inference.Settings is LegacyColorRepairSettings settings
            ? BuildPage(
                pageIndex,
                sourceEntry,
                outputEntry,
                sourceEvaluation,
                outputEvaluation,
                LegacyColorRepairPageOutcome.SuspectSettingsInferred,
                settings: settings
            )
            : BuildPage(
                pageIndex,
                sourceEntry,
                outputEntry,
                sourceEvaluation,
                outputEvaluation,
                LegacyColorRepairPageOutcome.SuspectSettingsUnknown,
                inference.Detail
            );
    }

    private static CompressionFormat? FormatFromExtension(string extension) =>
        extension.ToLowerInvariant() switch
        {
            ".png" => CompressionFormat.Png,
            ".jpg" or ".jpeg" => CompressionFormat.Jpg,
            ".webp" => CompressionFormat.Webp,
            ".avif" => CompressionFormat.Avif,
            _ => null,
        };

    private static LegacyColorPageAnalysis BuildPage(
        int pageIndex,
        ZipArchiveEntry sourceEntry,
        ZipArchiveEntry outputEntry,
        OnnxUpscaleEngine.GrayscaleEvaluation sourceEvaluation,
        OnnxUpscaleEngine.GrayscaleEvaluation? outputEvaluation,
        LegacyColorRepairPageOutcome outcome,
        string? detail = null,
        LegacyColorRepairSettings? settings = null
    ) =>
        new()
        {
            PageIndex = pageIndex,
            SourceEntryName = sourceEntry.FullName,
            OutputEntryName = outputEntry.FullName,
            Outcome = outcome,
            SourceIsGrayscale = sourceEvaluation.IsGrayscale,
            SourceGrayscaleScore = sourceEvaluation.Score,
            OutputIsGrayscale = outputEvaluation?.IsGrayscale,
            OutputGrayscaleScore = outputEvaluation?.Score,
            InferredSettings = settings,
            Detail = detail,
        };

    /// <summary>
    ///     The chapter-level roll-up: suspect pages that inferred settings must agree on one
    ///     value to become a chapter-level repair. Pages that inferred different settings are
    ///     all downgraded to unknown — picking a winner per page would apply the wrong settings
    ///     to the pages that disagree.
    /// </summary>
    private LegacyColorRepairAnalysisResult AggregateChapter(List<LegacyColorPageAnalysis> pages)
    {
        List<LegacyColorRepairSettings> distinctInferred =
        [
            .. pages
                .Where(page => page.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred)
                .Select(page => page.InferredSettings!)
                .Distinct(),
        ];

        if (distinctInferred.Count > 1)
        {
            _logger.LogWarning(
                "Suspect pages inferred {Count} distinct setting sets; downgrading them all to unknown.",
                distinctInferred.Count
            );
            pages =
            [
                .. pages.Select(page =>
                    page.Outcome == LegacyColorRepairPageOutcome.SuspectSettingsInferred
                        ? page with
                        {
                            Outcome = LegacyColorRepairPageOutcome.SuspectSettingsUnknown,
                            Detail = LegacyColorRepairDetailCodes.MixedInferredSettings,
                        }
                        : page
                ),
            ];

            return new LegacyColorRepairAnalysisResult { Pages = pages, ChapterSettings = null };
        }

        return new LegacyColorRepairAnalysisResult
        {
            Pages = pages,
            ChapterSettings = distinctInferred.Count == 1 ? distinctInferred[0] : null,
        };
    }
}
