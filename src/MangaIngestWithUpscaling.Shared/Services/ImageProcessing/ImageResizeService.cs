using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Numerics;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Constants;
using MangaIngestWithUpscaling.Shared.Helpers;
using MangaIngestWithUpscaling.Shared.Services.FileSystem;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using MathNet.Numerics.IntegralTransforms;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using NetVips;

namespace MangaIngestWithUpscaling.Shared.Services.ImageProcessing;

[RegisterScoped]
public class ImageResizeService(
    ILogger<ImageResizeService> logger,
    IStringLocalizer<ImageResizeService> localizer
) : IImageResizeService
{
    private static readonly string[] SupportedImageExtensions =
        ImageConstants.SupportedImageExtensions.ToArray();

    /// <summary>
    /// Side length (px) of the square centre crop used for the Laplacian sharpness check and
    /// FFT cliff detection. 512 px balances accuracy against per-image CPU cost.
    /// </summary>
    private const int SmartDownscaleCropSize = 512;

    /// <summary>
    /// A greyscale tile whose mean pixel value (0–255) is above this threshold is considered
    /// "too white" (blank page, speech bubble, margin) and will be skipped when searching for
    /// a content-rich crop region.
    /// </summary>
    private const double CropMaxMean = 250.0;

    /// <summary>
    /// A greyscale tile whose pixel standard deviation is below this threshold lacks enough
    /// contrast to yield a meaningful FFT or Laplacian result and will also be skipped.
    /// </summary>
    private const double CropMinStdDev = 5.0;

    /// <summary>
    /// Name prefix of the temporary preprocessed whole-chapter archives
    /// <see cref="CreatePreprocessedTempCbzAsync"/> writes into the system temp directory.
    /// </summary>
    internal const string PreprocessedTempCbzPrefix = "preprocessed_";

    /// <summary>
    /// Name prefix of the scratch directories a preprocessing run extracts a chapter into.
    /// </summary>
    internal const string PreprocessScratchDirectoryPrefix = "manga_preprocess_";

    /// <summary>
    /// Cached to avoid a native libvips allocation per image. Intentionally not disposed:
    /// static fields have process lifetime and are not eligible for deterministic disposal.
    /// </summary>
    private static readonly Image LaplacianMask = Image.NewFromArray(
        new int[,]
        {
            { 0, 1, 0 },
            { 1, -4, 1 },
            { 0, 1, 0 },
        }
    );

    public Task<TempResizedCbz> CreateResizedTempCbzAsync(
        string inputCbzPath,
        int maxDimension,
        CancellationToken cancellationToken
    ) =>
        CreatePreprocessedTempCbzCoreAsync(
            inputCbzPath,
            new ImagePreprocessingOptions { MaxDimension = maxDimension },
            collectMetadata: false,
            cancellationToken
        );

    public Task<TempResizedCbz> CreatePreprocessedTempCbzAsync(
        string inputCbzPath,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken
    ) =>
        CreatePreprocessedTempCbzCoreAsync(
            inputCbzPath,
            options,
            collectMetadata: true,
            cancellationToken
        );

    private async Task<TempResizedCbz> CreatePreprocessedTempCbzCoreAsync(
        string inputCbzPath,
        ImagePreprocessingOptions options,
        bool collectMetadata,
        CancellationToken cancellationToken
    )
    {
        if (!File.Exists(inputCbzPath))
        {
            throw new FileNotFoundException(localizer["Error_InputCbzFileNotFound", inputCbzPath]);
        }

        Validate(options);

        string tempDir = Path.Combine(Path.GetTempPath(), $"manga_preprocess_{Guid.NewGuid()}");
        string tempCbzPath = Path.Combine(
            Path.GetTempPath(),
            $"preprocessed_{Guid.NewGuid()}_{Path.GetFileName(inputCbzPath)}"
        );

        try
        {
            // The extraction directory holds a whole chapter's private page bytes; create it owner-only
            // rather than letting Directory.CreateDirectory honour the process umask (typically
            // world-readable), which the post-hoc chmod would leave a window around.
            DirectoryPermissions.CreateDirectoryRestricted(tempDir, logger);

            logger.LogInformation(
                "Preprocessing images in {InputPath} (MaxDimension={MaxDimension}, ConversionRules={RuleCount}, SmartDownscale={SmartDownscale})",
                inputCbzPath,
                options.MaxDimension?.ToString() ?? "none",
                options.FormatConversionRules.Count,
                options.EnableSmartDownscale
            );

            ZipFile.ExtractToDirectory(inputCbzPath, tempDir);

            IReadOnlyDictionary<string, PreprocessedPageMetadata> metadata =
                await ProcessImagesInDirectory(tempDir, options, cancellationToken);

            ZipFile.CreateFromDirectory(tempDir, tempCbzPath);
            // The assembled archive also holds the chapter's private page bytes. There is no
            // create-with-mode overload for a file the zip writer owns, so it is tightened after.
            DirectoryPermissions.RestrictToCurrentUser(tempCbzPath, logger);

            logger.LogDebug("Created preprocessed temporary CBZ at {TempPath}", tempCbzPath);

            return new TempResizedCbz(tempCbzPath, this, collectMetadata ? metadata : null);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    public async Task<string> PreprocessImageInPlaceAsync(
        string imagePath,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken
    ) =>
        (await PreprocessImageInPlaceWithMetadataAsync(imagePath, options, cancellationToken)).Path;

    public async Task<PreprocessedImageResult> PreprocessImageInPlaceWithMetadataAsync(
        string imagePath,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken
    )
    {
        // Validate like the whole-CBZ path: the per-image pipeline swallows a per-image failure, so a
        // bad smart-downscale configuration would otherwise be silently ignored and the page upscaled
        // without the downscale the engine identity claims.
        Validate(options);

        // Reuse the directory pipeline (which owns the per-image logic) on a private copy, then
        // install the single result next to the original. The pipeline may rename the page when a
        // format conversion applies, so the resulting path is returned to the caller rather than
        // assumed to equal the input path.
        string tempDir = Path.Combine(
            Path.GetTempPath(),
            $"manga_preprocess_page_{Guid.NewGuid()}"
        );
        try
        {
            DirectoryPermissions.CreateDirectoryRestricted(tempDir, logger);
            string workingPath = Path.Combine(tempDir, Path.GetFileName(imagePath));
            File.Copy(imagePath, workingPath, overwrite: true);

            IReadOnlyDictionary<string, PreprocessedPageMetadata> metadata;
            try
            {
                metadata = await ProcessImagesInDirectory(
                    tempDir,
                    options,
                    cancellationToken,
                    throwOnError: true
                );
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!IsInfrastructureFailure(ex))
            {
                // Match the whole-CBZ path, which copies a page it cannot preprocess through: keep the
                // original so the page is still upscaled (the engine handles its own decode failure)
                // rather than failing the whole chapter over one bad page. The original is only
                // replaced on success, so a mid-write failure cannot truncate it either.
                logger.LogWarning(
                    ex,
                    "Preprocessing {ImagePath} failed; keeping the original.",
                    imagePath
                );
                return new PreprocessedImageResult(imagePath, null);
            }

            string[] results = Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories);
            if (results.Length == 1)
            {
                string installedPath = InstallResult(results[0], imagePath);
                PreprocessedPageMetadata? pageMetadata = metadata.Values.FirstOrDefault();
                if (pageMetadata is not null)
                {
                    // The installed name is the one the caller will see (conversion may have changed
                    // the extension or added a collision suffix), so key the metadata by that name.
                    pageMetadata = pageMetadata with
                    {
                        EntryName = PreprocessedPageMetadata.NormalizeEntryName(
                            Path.GetFileName(installedPath)
                        ),
                    };
                }

                return new PreprocessedImageResult(installedPath, pageMetadata);
            }

            if (results.Length == 0)
            {
                logger.LogWarning(
                    "Preprocessing {ImagePath} produced no output; keeping the original.",
                    imagePath
                );
                return new PreprocessedImageResult(imagePath, null);
            }

            throw new InvalidOperationException(
                $"Preprocessing {imagePath} produced {results.Length} files for one image."
            );
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    /// <summary>
    /// Moves the single result of the in-place pipeline next to <paramref name="originalPath"/>,
    /// removing the original, and returns the path the caller must use.
    /// <para>
    /// <see cref="ProcessImage"/> performs a format conversion by writing a new file with the
    /// converted extension and deleting its input, exactly as the whole-CBZ path does; the converted
    /// name is the one the whole-CBZ archive keeps. Overwriting the original path with the converted
    /// bytes instead would leave, say, JPEG bytes under a <c>.png</c> name, so the file's name and its
    /// content would disagree. When the extension did not change (a resize or a same-format
    /// re-encode) the original name already matches the content and is kept, which also absorbs the
    /// numeric suffix <see cref="ProcessImage"/> adds when a same-format conversion writes a sibling
    /// of the working copy.
    /// </para>
    /// </summary>
    private static string InstallResult(string resultPath, string originalPath)
    {
        string directory = Path.GetDirectoryName(originalPath)!;
        string resultExtension = Path.GetExtension(resultPath).ToLowerInvariant();
        string originalExtension = Path.GetExtension(originalPath).ToLowerInvariant();

        if (resultExtension == originalExtension)
        {
            File.Move(resultPath, originalPath, overwrite: true);
            return originalPath;
        }

        string targetPath = Path.Combine(directory, Path.GetFileName(resultPath));
        if (File.Exists(targetPath))
        {
            // A converted sibling already owns the name (e.g. a duplicate fetch inside one work
            // directory). Keep both by suffixing rather than silently dropping either page.
            string stem = Path.GetFileNameWithoutExtension(targetPath);
            int suffix = 1;
            do
            {
                targetPath = Path.Combine(directory, $"{stem}_{suffix}{resultExtension}");
                suffix++;
            } while (File.Exists(targetPath));
        }

        File.Move(resultPath, targetPath);
        File.Delete(originalPath);
        return targetPath;
    }

    public Task<long> GetMaxPixelCountFromCbzAsync(
        string cbzPath,
        CancellationToken cancellationToken
    )
    {
        return Task.Run(
            () =>
            {
                long maxPixels = 0;

                try
                {
                    using var zipArchive = ZipFile.OpenRead(cbzPath);
                    foreach (var entry in zipArchive.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                        if (!SupportedImageExtensions.Contains(ext))
                            continue;

                        try
                        {
                            using var stream = entry.Open();
                            using var image = Image.NewFromStream(stream);
                            long pixels = (long)image.Width * image.Height;
                            if (pixels > maxPixels)
                                maxPixels = pixels;
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(
                                ex,
                                "Failed to read dimensions of image {Entry} in {CbzPath}",
                                entry.Name,
                                cbzPath
                            );
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to open or enumerate CBZ archive {CbzPath}",
                        cbzPath
                    );

                    return 0L;
                }
                return maxPixels;
            },
            cancellationToken
        );
    }

    public void CleanupTempFile(string tempFilePath)
    {
        try
        {
            if (File.Exists(tempFilePath))
            {
                File.Delete(tempFilePath);
                logger.LogDebug("Cleaned up temporary file: {TempFilePath}", tempFilePath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to clean up temporary file: {TempFilePath}",
                tempFilePath
            );
        }
    }

    /// <summary>
    ///     Reclaims preprocessing scratch an interrupted or hard-killed run left in
    ///     <paramref name="tempRoot" />. Both halves of the family only clean up on a path a hard kill
    ///     reaches neither: the <c>preprocessed_{guid}_{chapter}.cbz</c> archive is deleted only by
    ///     <see cref="TempResizedCbz.Dispose" />, and the <c>manga_preprocess_*</c> extraction
    ///     directories only by the run's own <c>finally</c>. No other sweep (page spool, page-stream
    ///     directories, model-download scratch, replacement siblings) matches these prefixes, so a
    ///     whole chapter's archive and extracted pages would otherwise sit in temp for good. Only
    ///     entries older than <paramref name="retention" /> are removed, so a live preprocess keeps
    ///     its scratch.
    /// </summary>
    internal static void DeleteStalePreprocessScratch(
        string tempRoot,
        ILogger logger,
        TimeSpan retention
    )
    {
        if (!Directory.Exists(tempRoot))
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow - retention;
        try
        {
            foreach (
                string archive in Directory.EnumerateFiles(
                    tempRoot,
                    $"{PreprocessedTempCbzPrefix}*"
                )
            )
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(archive) < cutoff)
                    {
                        File.Delete(archive);
                        logger.LogInformation(
                            "Removed stale preprocessed archive {Path}.",
                            archive
                        );
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "Failed to remove stale preprocessed archive {Path}.",
                        archive
                    );
                }
            }

            foreach (
                string directory in Directory.EnumerateDirectories(
                    tempRoot,
                    $"{PreprocessScratchDirectoryPrefix}*"
                )
            )
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(directory) < cutoff)
                    {
                        Directory.Delete(directory, recursive: true);
                        logger.LogInformation(
                            "Removed stale preprocessing scratch directory {Directory}.",
                            directory
                        );
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "Failed to remove stale preprocessing scratch directory {Directory}.",
                        directory
                    );
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to sweep preprocessing scratch in {TempRoot}.", tempRoot);
        }
    }

    /// <summary>
    /// Validates the preprocessing options. Shared by the whole-CBZ and the in-place (streamed) paths
    /// so a bad smart-downscale configuration fails fast in both instead of being silently swallowed
    /// per image.
    /// </summary>
    private void Validate(ImagePreprocessingOptions options)
    {
        if (options.MaxDimension.HasValue && options.MaxDimension.Value < 0)
        {
            throw new ArgumentException(
                localizer["Error_MaxDimensionMustBePositive"],
                nameof(options)
            );
        }

        if (options.EnableSmartDownscale)
        {
            if (options.SmartDownscaleThreshold <= 0)
            {
                throw new ArgumentException(
                    localizer["Error_SmartDownscaleThresholdMustBePositive"],
                    nameof(options)
                );
            }

            if (options.SmartDownscaleFactor <= 0 || options.SmartDownscaleFactor >= 1)
            {
                throw new ArgumentException(
                    localizer["Error_SmartDownscaleFactorOutOfRange"],
                    nameof(options)
                );
            }
        }

        // The grayscale/colour detector's deadband is not part of smart downscale — a page needs
        // routing whatever preprocessing runs — so the check sits outside that gate, mirroring
        // UpscalerConfigPreprocessingValidation, which fails the boot on the same range.
        if (
            !double.IsFinite(options.GrayscaleDetectionThreshold)
            || options.GrayscaleDetectionThreshold
                is < UpscalerConfig.MinGrayscaleDetectionThreshold
                    or > UpscalerConfig.MaxGrayscaleDetectionThreshold
        )
        {
            throw new ArgumentException(
                localizer["Error_GrayscaleDetectionThresholdOutOfRange"],
                nameof(options)
            );
        }
    }

    private async Task<
        IReadOnlyDictionary<string, PreprocessedPageMetadata>
    > ProcessImagesInDirectory(
        string directory,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken,
        bool throwOnError = false
    )
    {
        var imageFiles = Directory
            .GetFiles(directory, "*", SearchOption.AllDirectories)
            .Where(f => SupportedImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .ToList();

        logger.LogDebug("Found {Count} image files to process", imageFiles.Count);

        var metadata = new ConcurrentDictionary<string, PreprocessedPageMetadata>(
            StringComparer.Ordinal
        );

        await Parallel.ForEachAsync(
            imageFiles,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Environment.ProcessorCount,
                CancellationToken = cancellationToken,
            },
            (imagePath, ct) =>
            {
                try
                {
                    PreprocessedPageMetadata pageMetadata = ProcessImage(
                        directory,
                        imagePath,
                        options,
                        ct
                    );
                    metadata[pageMetadata.EntryName] = pageMetadata;
                    return ValueTask.CompletedTask;
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException)
                        throw;
                    logger.LogWarning(ex, "Failed to process image: {ImagePath}", imagePath);
                    if (throwOnError)
                    {
                        // The in-place path moves the single result over the original; swallowing a
                        // mid-write failure would replace it with a truncated file.
                        throw;
                    }

                    return ValueTask.CompletedTask; // Continue processing other images even if one fails
                }
            }
        );

        return metadata;
    }

    public void VerifyReady()
    {
        // Exercise the native backend end-to-end with a tiny in-memory image: resize (transform) and
        // round-trip both a lossless (.png) and a lossy (.jpg) encode/decode. An in-memory
        // NewFromArray+Resize alone only proves the native library loaded; it never touches a codec, so
        // a libvips built without the PNG/JPEG loaders or encoders would pass and the worker would
        // silently produce un-preprocessed pages while advertising a healthy engine identity.
        using Image probe = Image.NewFromArray(
            new byte[,]
            {
                { 0, 1, 2, 3 },
                { 4, 5, 6, 7 },
                { 8, 9, 10, 11 },
                { 12, 13, 14, 15 },
            }
        );
        using Image resized = probe.Resize(0.5, kernel: Enums.Kernel.Linear);

        using Image png = Image.NewFromBuffer(resized.WriteToBuffer(".png"));
        if (png.Width <= 0)
            throw new InvalidOperationException("libvips PNG round-trip produced no pixels.");

        using Image jpg = Image.NewFromBuffer(resized.WriteToBuffer(".jpg"));
        if (jpg.Width <= 0)
            throw new InvalidOperationException("libvips JPEG round-trip produced no pixels.");
    }

    /// <summary>
    /// True when an image-processing failure is an infrastructure fault (libvips missing or the wrong
    /// architecture) rather than a page that cannot be decoded. Swallowing the former would let a
    /// broken worker silently produce un-preprocessed pages while advertising the same engine identity
    /// as a healthy one, so the per-page path surfaces it instead.
    /// <para>
    /// <see cref="NetVips.VipsException"/> is deliberately not classified here: a missing loader or
    /// encoder is indistinguishable from a genuinely corrupt page by exception type or message (both
    /// surface as <c>VipsForeignLoad</c>/<c>VipsForeignSave</c> failures), so broadening this would
    /// start failing chapters on a single bad page instead of keeping the original. Missing codecs are
    /// caught by <see cref="VerifyReady"/> at startup instead.
    /// </para>
    /// </summary>
    private static bool IsInfrastructureFailure(Exception ex) =>
        ExceptionChain.Contains(ex, current =>
            current
                is DllNotFoundException
                    or EntryPointNotFoundException
                    or BadImageFormatException
                    or TypeInitializationException
        );

    private PreprocessedPageMetadata ProcessImage(
        string directory,
        string imagePath,
        ImagePreprocessingOptions options,
        CancellationToken cancellationToken
    )
    {
        using var image = Image.NewFromFile(imagePath);

        // Raw decoded size before any resize: the per-page metadata must distinguish "unchanged"
        // from "resized down to this size", which the final Width/Height alone cannot.
        int originalWidth = image.Width;
        int originalHeight = image.Height;
        int? maxDimension = options.MaxDimension is > 0 ? options.MaxDimension : null;
        bool maxDimensionSelected = options.MaxDimension is > 0;

        var needsResize =
            options.MaxDimension.HasValue
            && options.MaxDimension.Value > 0
            && (
                image.Width > options.MaxDimension.Value
                || image.Height > options.MaxDimension.Value
            );

        var currentExtension = Path.GetExtension(imagePath).ToLowerInvariant();
        var conversionRule = options.FormatConversionRules.FirstOrDefault(r =>
            r.FromFormat.Equals(currentExtension, StringComparison.OrdinalIgnoreCase)
        );

        var needsFormatConversion = conversionRule != null;

        // Fast Laplacian check first; if suspicious, confirm with FFT cliff detection.
        bool needsSmartDownscale = false;
        double smartDownscaleFactor = options.SmartDownscaleFactor;
        if (options.EnableSmartDownscale)
        {
            double sharpness = ComputeLaplacianStdDev(image);
            logger.LogDebug(
                "Smart downscale check for {ImagePath}: Laplacian std-dev = {StdDev:F2} (threshold {Threshold})",
                imagePath,
                sharpness,
                options.SmartDownscaleThreshold
            );
            if (sharpness < options.SmartDownscaleThreshold)
            {
                // Secondary check (precise): FFT cliff detection to find the exact scale factor.
                double? fftFactor = ComputeFftDownscaleFactor(image, cancellationToken);

                if (fftFactor.HasValue)
                {
                    logger.LogInformation(
                        "Image {ImagePath} appears cheaply upscaled (sharpness {StdDev:F2} < {Threshold}); "
                            + "FFT cliff detected at {FftPercent:P0} of Nyquist – will downscale by {FftFactor:F3}",
                        imagePath,
                        sharpness,
                        options.SmartDownscaleThreshold,
                        fftFactor.Value,
                        fftFactor.Value
                    );
                    smartDownscaleFactor = fftFactor.Value;
                }
                else
                {
                    logger.LogInformation(
                        "Image {ImagePath} appears cheaply upscaled (sharpness {StdDev:F2} < {Threshold}); "
                            + "FFT found no clear cliff, falling back to configured factor {Factor}",
                        imagePath,
                        sharpness,
                        options.SmartDownscaleThreshold,
                        options.SmartDownscaleFactor
                    );
                }
                needsSmartDownscale = true;
            }
        }

        if (!needsResize && !needsFormatConversion && !needsSmartDownscale)
        {
            logger.LogDebug(
                "Image {ImagePath} ({Width}x{Height}) needs no preprocessing, skipping",
                imagePath,
                image.Width,
                image.Height
            );
            // Nothing renames the page, so the entry name before and after preprocessing is the
            // same; both fields carry it.
            string entryName = PreprocessedPageMetadata.NormalizeEntryName(
                Path.GetRelativePath(directory, imagePath)
            );
            return new PreprocessedPageMetadata(
                entryName,
                image.Width,
                image.Height,
                OnnxUpscaleEngine.IsGrayscale(image, options.GrayscaleDetectionThreshold),
                HasConfidence: true,
                OriginalWidth: originalWidth,
                OriginalHeight: originalHeight,
                MaxDimension: maxDimension,
                MaxDimensionSelected: maxDimensionSelected,
                MaxDimensionApplied: false,
                SmartDownscaleFactor: null,
                OriginalEntryName: entryName
            );
        }

        Image processedImage = image;

        // Apply both max-dimension and smart-downscale constraints in one resize pass so the
        // image is only resampled once (each generation loses quality). We take the more
        // restrictive (smaller) of the two scale factors.
        if (needsResize || needsSmartDownscale)
        {
            double scaleFactor = 1.0;

            if (needsResize)
            {
                var (newWidth, _) = CalculateNewDimensions(
                    image.Width,
                    image.Height,
                    options.MaxDimension!.Value
                );
                scaleFactor = (double)newWidth / image.Width;
            }

            if (needsSmartDownscale)
                scaleFactor = Math.Min(scaleFactor, smartDownscaleFactor);

            int targetWidth = (int)Math.Round(image.Width * scaleFactor);
            int targetHeight = (int)Math.Round(image.Height * scaleFactor);

            logger.LogDebug(
                "Resizing image {ImagePath} from {OriginalWidth}x{OriginalHeight} to {NewWidth}x{NewHeight} (scale {ScaleFactor:F3})",
                imagePath,
                image.Width,
                image.Height,
                targetWidth,
                targetHeight,
                scaleFactor
            );

            processedImage = image.Resize(scaleFactor, kernel: Enums.Kernel.Linear);
        }

        try
        {
            string finalPath;
            if (needsFormatConversion)
            {
                string targetExtension = conversionRule!.ToFormat.ToLowerInvariant();
                if (!targetExtension.StartsWith('.'))
                {
                    targetExtension = "." + targetExtension;
                }

                string outputDirectory = Path.GetDirectoryName(imagePath)!;
                string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(imagePath);
                string baseNewImagePath = Path.Combine(
                    outputDirectory,
                    fileNameWithoutExtension + targetExtension
                );
                string newImagePath = baseNewImagePath;
                int suffix = 1;
                while (File.Exists(newImagePath))
                {
                    newImagePath = Path.Combine(
                        outputDirectory,
                        $"{fileNameWithoutExtension}_{suffix}{targetExtension}"
                    );
                    suffix++;
                }

                logger.LogDebug(
                    "Converting image {ImagePath} from {FromFormat} to {ToFormat}",
                    imagePath,
                    currentExtension,
                    targetExtension
                );

                SaveImageWithFormat(
                    processedImage,
                    newImagePath,
                    targetExtension,
                    conversionRule.Quality
                );

                File.Delete(imagePath);
                finalPath = newImagePath;
            }
            else
            {
                // No format conversion: re-encode through the explicit-quality save path instead of
                // WriteToFile, which would let libvips pick the encoder defaults (jpegsave's Q≈75 for
                // a .jpg). A page that is only resized — or smart-downscaled — would otherwise lose
                // quality before it is even upscaled, unlike every other save in this pipeline and in
                // the engine, which all pass an explicit quality. The extension is unchanged, so the
                // format decisions (and the original file name) are preserved.
                SaveImageWithFormat(processedImage, imagePath, currentExtension, quality: null);
                finalPath = imagePath;
            }

            // Metadata is taken from the already-decoded (and possibly resized) image, so the
            // grouping scheduler never has to decode the page a second time. The final installed name
            // is used so a format conversion's new extension is what the archive entry will carry.
            // OriginalEntryName keeps the pre-conversion entry: a conversion renames the page, and
            // the caller pairs the result with the source entry through it.
            return new PreprocessedPageMetadata(
                PreprocessedPageMetadata.NormalizeEntryName(
                    Path.GetRelativePath(directory, finalPath)
                ),
                processedImage.Width,
                processedImage.Height,
                OnnxUpscaleEngine.IsGrayscale(processedImage, options.GrayscaleDetectionThreshold),
                HasConfidence: true,
                OriginalWidth: originalWidth,
                OriginalHeight: originalHeight,
                MaxDimension: maxDimension,
                MaxDimensionSelected: maxDimensionSelected,
                MaxDimensionApplied: needsResize,
                SmartDownscaleFactor: needsSmartDownscale ? smartDownscaleFactor : null,
                OriginalEntryName: PreprocessedPageMetadata.NormalizeEntryName(
                    Path.GetRelativePath(directory, imagePath)
                )
            );
        }
        finally
        {
            // The resized copy is a separate native Image; dispose it even when the save throws so a
            // failing encode or a full disk does not leak it as ProcessImagesInDirectory continues.
            if (processedImage != image)
            {
                processedImage.Dispose();
            }
        }
    }

    /// <summary>
    /// Selects a <see cref="SmartDownscaleCropSize"/>×<see cref="SmartDownscaleCropSize"/>
    /// region of <paramref name="image"/> that contains meaningful ink content (not a blank
    /// margin or speech-bubble background).
    /// <para>
    /// The search tries the centre first, then eight additional positions on a 3×3 grid. The
    /// first candidate whose greyscale mean is ≤ <see cref="CropMaxMean"/> <em>and</em> whose
    /// standard deviation is ≥ <see cref="CropMinStdDev"/> is returned. If no candidate
    /// qualifies the centre crop is returned as a safe fallback.
    /// </para>
    /// </summary>
    /// <returns>
    /// A <see cref="NetVips.Image"/> containing the selected crop that the caller must
    /// dispose. The returned tile may be smaller than
    /// <see cref="SmartDownscaleCropSize"/> near the image boundary.
    /// </returns>
    private static Image FindContentCrop(Image image)
    {
        int imgW = image.Width;
        int imgH = image.Height;
        int tileSize = SmartDownscaleCropSize;

        // Centre is always the first candidate; eight grid positions follow.
        // Grid divides the image into a 3×3 set of anchor points (¼, ½, ¾ in each axis).
        (int x, int y) centerCandidate = (
            Math.Max(0, (imgW - tileSize) / 2),
            Math.Max(0, (imgH - tileSize) / 2)
        );
        var candidates = new List<(int x, int y)>(9) { centerCandidate };
        var seenCandidates = new HashSet<(int x, int y)> { centerCandidate };
        foreach (int qy in new[] { 1, 2, 3 })
        {
            foreach (int qx in new[] { 1, 2, 3 })
            {
                int cx = Math.Max(0, Math.Min(imgW - tileSize, imgW * qx / 4 - tileSize / 2));
                int cy = Math.Max(0, Math.Min(imgH - tileSize, imgH * qy / 4 - tileSize / 2));
                if (seenCandidates.Add((cx, cy)))
                    candidates.Add((cx, cy));
            }
        }

        int tileW = Math.Min(tileSize, imgW);
        int tileH = Math.Min(tileSize, imgH);

        Image? fallback = null;
        foreach ((int x, int y) in candidates)
        {
            Image tile = image.ExtractArea(x, y, tileW, tileH);

            using Image tileFlat = tile.HasAlpha() ? tile.Flatten() : tile.Copy();
            using Image tileGrey = tileFlat.Colourspace(Enums.Interpretation.Bw);
            using Image tileUchar = tileGrey.Cast(Enums.BandFormat.Uchar);
            using Image tileStats = tileUchar.Stats();

            double mean = tileStats.Getpoint(4, 0)[0];
            double stdDev = tileStats.Getpoint(5, 0)[0];

            if (mean <= CropMaxMean && stdDev >= CropMinStdDev)
            {
                fallback?.Dispose();
                return tile;
            }

            // Keep the centre crop as the fallback in case nothing better is found.
            if (fallback == null && x == candidates[0].x && y == candidates[0].y)
                fallback = tile;
            else
                tile.Dispose();
        }

        // Nothing was content-rich enough; return the centre crop.
        return fallback ?? image.ExtractArea(candidates[0].x, candidates[0].y, tileW, tileH);
    }

    /// <summary>
    /// Estimates sharpness by computing the standard deviation of the Laplacian over a
    /// center crop of the image. A small Gaussian blur (σ = 0.5) is applied first so that
    /// screentone halftone dots do not inflate the score.
    /// Returns a value ≥ 0; lower means blurrier / more likely to be cheaply upscaled.
    /// </summary>
    private static double ComputeLaplacianStdDev(Image image)
    {
        using Image crop = FindContentCrop(image);

        // Flatten alpha before converting to greyscale so the alpha band does not skew
        // the sharpness score (same pattern as NetVipsPerceptualHash).
        using Image? flattened = crop.HasAlpha() ? crop.Flatten() : null;
        Image analysisSource = flattened ?? crop;
        using Image grey = analysisSource.Colourspace(Enums.Interpretation.Bw);

        // A mild Gaussian blur (σ ≈ 0.5) suppresses screentone halftone dots so they don't
        // inflate the sharpness score and trigger false negatives.
        using Image blurred = grey.Gaussblur(0.5);

        using Image laplacian = blurred.Conv(LaplacianMask, precision: Enums.Precision.Float);

        // Column 5 of Stats() is the per-band standard deviation; row 0 is band 0.
        using Image stats = laplacian.Stats();
        double stdDev = stats.Getpoint(5, 0)[0];
        return Math.Abs(stdDev);
    }

    /// <summary>
    /// Uses a forward 2-D FFT on a greyscale centre crop to find the "frequency cliff" that
    /// indicates a cheap (bicubic/bilinear) upscale. When an image has been upscaled, its power
    /// spectrum contains a dead zone above the original Nyquist frequency; native images taper
    /// off gradually all the way to the true Nyquist.
    /// <para>
    /// The FFT is performed entirely in managed code via Math.NET Numerics, so this method works
    /// with any libvips build (including the standard <c>NetVips.Native</c> NuGet packages which
    /// are compiled without FFTW).
    /// </para>
    /// <para>
    /// Returns the inferred scale factor s ∈ (0, 1) – i.e. the ratio of the original resolution
    /// to the current resolution – or <c>null</c> when no clear cliff is detected (native image
    /// or indeterminate). The caller should fall back to the configured
    /// <see cref="ImagePreprocessingOptions.SmartDownscaleFactor"/> in that case.
    /// </para>
    /// </summary>
    private static double? ComputeFftDownscaleFactor(
        Image image,
        CancellationToken cancellationToken
    )
    {
        using Image crop = FindContentCrop(image);

        // Flatten alpha before converting to greyscale so alpha does not produce an extra band
        // that would cause WriteToMemory to return w*h*2 bytes and overflow the Complex array.
        using Image? flattenedCrop = crop.HasAlpha() ? crop.Flatten() : null;
        Image fftSource = flattenedCrop ?? crop;
        using Image grey = fftSource.Colourspace(Enums.Interpretation.Bw);

        using Image uchar = grey.Cast(Enums.BandFormat.Uchar);
        byte[] pixels = uchar.WriteToMemory<byte>();
        int w = uchar.Width;
        int h = uchar.Height;

        if (pixels.Length != w * h)
            return null;

        int totalPixels = w * h;
        Complex[] data = ArrayPool<Complex>.Shared.Rent(totalPixels);
        // Exact-size allocations are required here: Fourier.Forward operates on the full
        // array length, so pooled buffers (which may be larger than requested) would
        // silently transform the wrong number of points.
        Complex[] rowBuf = new Complex[w];
        Complex[] colBuf = new Complex[h];

        try
        {
            for (int i = 0; i < pixels.Length; i++)
                data[i] = new Complex(pixels[i] / 255.0, 0.0);

            // 2-D FFT as two 1-D passes (Math.NET Numerics only provides 1-D; separable property
            // makes this equivalent). DC component lands at index [0,0] with FourierOptions.Default.
            for (int y = 0; y < h; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Copy(data, y * w, rowBuf, 0, w);
                Fourier.Forward(rowBuf, FourierOptions.Default);
                Array.Copy(rowBuf, 0, data, y * w, w);
            }

            for (int x = 0; x < w; x++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int y = 0; y < h; y++)
                    colBuf[y] = data[y * w + x];
                Fourier.Forward(colBuf, FourierOptions.Default);
                for (int y = 0; y < h; y++)
                    data[y * w + x] = colBuf[y];
            }

            // Build a radial power profile (mean magnitude at each integer radius from DC).
            // Pixels in the second half of each axis represent negative frequencies and are
            // mapped back to their positive-frequency equivalent via modular distance.
            int maxRadius = Math.Min(w, h) / 2;
            double[] radialSum = new double[maxRadius + 1];
            int[] radialCount = new int[maxRadius + 1];

            for (int y = 0; y < h; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int dy = y <= h / 2 ? y : h - y;
                for (int x = 0; x < w; x++)
                {
                    int dx = x <= w / 2 ? x : w - x;
                    int r = (int)Math.Round(Math.Sqrt((double)dx * dx + (double)dy * dy));
                    if (r <= maxRadius)
                    {
                        radialSum[r] += data[y * w + x].Magnitude;
                        radialCount[r]++;
                    }
                }
            }

            // Average magnitude per shell (skip r=0 which is the DC component).
            double[] profile = new double[maxRadius + 1];
            for (int r = 1; r <= maxRadius; r++)
                profile[r] = radialCount[r] > 0 ? radialSum[r] / radialCount[r] : 0.0;

            // The "noise floor" is the average energy in the outermost 10 % of the spectrum.
            int outerStart = (int)(maxRadius * 0.9);
            double noiseFloor = 0.0;
            int outerCount = 0;
            for (int r = outerStart; r <= maxRadius; r++)
            {
                noiseFloor += profile[r];
                outerCount++;
            }
            if (outerCount > 0)
                noiseFloor /= outerCount;

            // Cliff threshold: energy must be significantly above the noise floor.
            // We use 6× the noise floor, clamped to at least 1 % of the non-DC peak.
            double peakNonDC = 0.0;
            for (int r = 1; r <= maxRadius; r++)
                if (profile[r] > peakNonDC)
                    peakNonDC = profile[r];

            double cliffThreshold = Math.Max(noiseFloor * 6.0, peakNonDC * 0.01);

            int cliffRadius = -1;
            for (int r = maxRadius; r >= 1; r--)
            {
                if (profile[r] >= cliffThreshold)
                {
                    cliffRadius = r;
                    break;
                }
            }

            if (cliffRadius < 0)
                return null;

            double scaleFactor = (double)cliffRadius / maxRadius;

            // ≥ 0.9 Nyquist is treated as native (no clear upscale detected); skip downscale.
            if (scaleFactor >= 0.9)
                return null;

            // Clamp to the plausible range for cheap upscales (1.1× – 2×).
            // Values below 0.5 are more likely FFT noise than genuine 3× upscales.
            return Math.Clamp(scaleFactor, 0.5, 0.9);
        }
        finally
        {
            ArrayPool<Complex>.Shared.Return(data);
        }
    }

    private void SaveImageWithFormat(
        Image image,
        string outputPath,
        string targetExtension,
        int? quality
    )
    {
        switch (targetExtension)
        {
            case ".jpg":
            case ".jpeg":
            {
                // JPEG has no alpha band, and Jpegsave composites an RGBA image onto black. The
                // reference keeps the colour stored under a transparent pixel and discards the band
                // instead, so a transparent region keeps its stored colour rather than becoming a
                // black band. Every other target below carries alpha and keeps the band as-is.
                Image? opaque = DropAlpha(image);
                try
                {
                    (opaque ?? image).Jpegsave(outputPath, q: quality ?? 95);
                }
                finally
                {
                    opaque?.Dispose();
                }
                break;
            }

            case ".png":
                image.Pngsave(outputPath);
                break;

            case ".webp":
                image.Webpsave(outputPath, q: quality ?? 95);
                break;

            case ".avif":
                image.Heifsave(outputPath, q: quality ?? 95);
                break;

            case ".bmp":
            case ".tiff":
            case ".tif":
            default:
                image.WriteToFile(outputPath);
                break;
        }
    }

    /// <summary>
    /// Returns a copy of <paramref name="image"/> carrying only its colour bands, or <c>null</c> when
    /// there is no alpha to drop (letting the caller save <paramref name="image"/> directly). This is
    /// the same choice the upscaler (<see cref="OnnxUpscaleEngine"/>) and the detector
    /// (<c>SplitDetectionService</c>) make: a format that cannot store alpha keeps the colour stored
    /// under a transparent pixel, while libvips' <c>Flatten()</c> would composite that colour onto
    /// black and black-bake the output. A non-null result is a separate native image the caller owns.
    /// </summary>
    private static Image? DropAlpha(Image image) =>
        image.HasAlpha() ? image.ExtractBand(0, image.Bands - 1) : null;

    /// <summary>
    ///     Exposes the smart-downscale sharpness check (Laplacian standard deviation over the
    ///     content crop) for callers that need to predict preprocessing geometry without writing
    ///     files — the legacy colour-repair inference computes it once per source page and passes
    ///     it to <see cref="PredictPreprocessedDimensions" />. Identical math to what
    ///     <see cref="ProcessImage" /> runs.
    /// </summary>
    internal static double ComputeSharpness(NetVips.Image image) => ComputeLaplacianStdDev(image);

    /// <summary>
    ///     Exposes the FFT cliff detection for the same prediction-only callers: the scale factor
    ///     the smart-downscale check would infer for <paramref name="image" />, or null when no
    ///     clear cliff is found. Identical math to what <see cref="ProcessImage" /> runs.
    /// </summary>
    internal static double? ComputeFftFactor(
        NetVips.Image image,
        CancellationToken cancellationToken
    ) => ComputeFftDownscaleFactor(image, cancellationToken);

    /// <summary>
    ///     Predicts the dimensions <see cref="ProcessImage" /> would hand to the engine for
    ///     <paramref name="image" /> under <paramref name="options" />, without writing any file:
    ///     the same max-dimension needs-resize decision, the same scale-factor combination and the
    ///     same libvips <c>Resize(scaleFactor, kernel: Linear)</c> whose output dimensions are the
    ///     answer (libvips rounds the scaled size itself; the metadata reads Width/Height off the
    ///     resized image exactly the same way).
    ///     <para>
    ///     <paramref name="sharpness"/> and <paramref name="fftFactor"/> are the values the
    ///     smart-downscale check would compute for this image — a caller that evaluates several
    ///     option candidates computes them once and passes them in; a null
    ///     <paramref name="fftFactor"/> means "no cliff detected", so the configured factor
    ///     applies. Format-conversion rules change the file name, never the geometry, so they are
    ///     deliberately not considered here.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     The predicted width/height, whether the max-dimension resize applied, and the smart
    ///     downscale factor that applied (null when smart downscale did not trigger).
    /// </returns>
    internal static (
        int Width,
        int Height,
        bool MaxDimensionApplied,
        double? AppliedSmartDownscaleFactor
    ) PredictPreprocessedDimensions(
        NetVips.Image image,
        ImagePreprocessingOptions options,
        double sharpness,
        double? fftFactor
    )
    {
        bool needsResize =
            options.MaxDimension.HasValue
            && options.MaxDimension.Value > 0
            && (
                image.Width > options.MaxDimension.Value
                || image.Height > options.MaxDimension.Value
            );

        bool needsSmartDownscale = false;
        double smartDownscaleFactor = options.SmartDownscaleFactor;
        if (options.EnableSmartDownscale && sharpness < options.SmartDownscaleThreshold)
        {
            if (fftFactor.HasValue)
            {
                smartDownscaleFactor = fftFactor.Value;
            }

            needsSmartDownscale = true;
        }

        if (!needsResize && !needsSmartDownscale)
        {
            return (image.Width, image.Height, false, null);
        }

        double scaleFactor = 1.0;

        if (needsResize)
        {
            var (newWidth, _) = CalculateNewDimensions(
                image.Width,
                image.Height,
                options.MaxDimension!.Value
            );
            scaleFactor = (double)newWidth / image.Width;
        }

        if (needsSmartDownscale)
            scaleFactor = Math.Min(scaleFactor, smartDownscaleFactor);

        // The real resize is the source of truth for the output dimensions, exactly as in
        // ProcessImage; the image is lazy, so reading its dimensions does not decode pixels.
        using NetVips.Image resized = image.Resize(scaleFactor, kernel: Enums.Kernel.Linear);
        return (
            resized.Width,
            resized.Height,
            needsResize,
            needsSmartDownscale ? smartDownscaleFactor : null
        );
    }

    internal static (int Width, int Height) CalculateNewDimensions(
        int originalWidth,
        int originalHeight,
        int maxDimension
    )
    {
        if (originalWidth <= maxDimension && originalHeight <= maxDimension)
        {
            return (originalWidth, originalHeight);
        }

        double aspectRatio = (double)originalWidth / originalHeight;

        if (originalWidth > originalHeight)
        {
            int newWidth = maxDimension;
            int newHeight = (int)Math.Round(newWidth / aspectRatio);
            return (newWidth, newHeight);
        }
        else
        {
            int newHeight = maxDimension;
            int newWidth = (int)Math.Round(newHeight * aspectRatio);
            return (newWidth, newHeight);
        }
    }
}
