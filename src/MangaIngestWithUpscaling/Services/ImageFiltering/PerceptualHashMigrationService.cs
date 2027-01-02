using System.IO.Compression;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Data.LibraryManagement;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Shared.Helpers;
using Microsoft.EntityFrameworkCore;

namespace MangaIngestWithUpscaling.Services.ImageFiltering;

/// <summary>
/// Outcome of <see cref="PerceptualHashMigrationService.UpdateExistingFilteredImagesAsync" />.
/// </summary>
/// <param name="Candidates">
/// Filters that lacked a verified original-source perceptual hash or dense descriptor.
/// </param>
/// <param name="Updated">
/// Filters whose hash/dense descriptor was recomputed from a verified original page.
/// </param>
/// <param name="Unresolved">
/// Filters for which no verified original page could be found; their hash/provenance/dense
/// descriptor was left unchanged.
/// </param>
public sealed record PerceptualHashBackfillResult(int Candidates, int Updated, int Unresolved);

/// <summary>
/// Backfills <see cref="FilteredImage.PerceptualHash" /> and
/// <see cref="FilteredImage.DenseDescriptor" /> from a verified original page.
/// </summary>
/// <remarks>
/// <para>
/// Hashes are never reconstructed from <see cref="FilteredImage.ThumbnailBase64" />. The stored
/// thumbnail is a lossy 150 px JPEG, and hashing it shifts the pHash (measured live: two filters
/// with the same page content differed by Hamming distance 4 when one hash came from a thumbnail).
/// A thumbnail-derived hash is therefore not equivalent to a real one and must not be used for
/// perceptual auto-delete (see <see cref="PerceptualHashProvenance" />).
/// </para>
/// <para>
/// Provenance guarantee: only <see cref="PerceptualHashProvenance.Original" /> means the hash is
/// known to come from verified original page bytes. <see cref="PerceptualHashProvenance.LegacyUnknown" />
/// rows are historical unverified hashes (they may have come from the original or the thumbnail);
/// they stay eligible for perceptual matching at distance &lt;= 2 until this service (the Update
/// All Filter Fingerprints action) finds a verified original page and upgrades them to
/// <see cref="PerceptualHashProvenance.Original" />. <see cref="PerceptualHashProvenance.ThumbnailDerived" />
/// is reserved for hashes known to be thumbnail-derived, is excluded from perceptual auto-delete,
/// and has no production writer today.
/// </para>
/// <para>
/// Instead, each candidate's <see cref="FilteredImage.ContentHash" /> is looked up in
/// <c>ChapterPages</c> for the same library; the original CBZ is opened and the page bytes are read
/// and MD5-verified against the filter's content hash before the perceptual hash is recomputed.
/// The database row alone is not trusted: only bytes whose hash matches the filter are used to
/// establish <see cref="PerceptualHashProvenance.Original" />.
/// </para>
/// </remarks>
[RegisterScoped]
public class PerceptualHashMigrationService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IImageFilterService _imageFilterService;
    private readonly ILogger<PerceptualHashMigrationService> _logger;

    public PerceptualHashMigrationService(
        ApplicationDbContext dbContext,
        IImageFilterService imageFilterService,
        ILogger<PerceptualHashMigrationService> logger
    )
    {
        _dbContext = dbContext;
        _imageFilterService = imageFilterService;
        _logger = logger;
    }

    /// <summary>
    /// Upgrades filtered images whose perceptual hash is missing or not backed by a verified
    /// original page, or that lack a dense descriptor (null,
    /// <see cref="PerceptualHashProvenance.LegacyUnknown" /> or
    /// <see cref="PerceptualHashProvenance.ThumbnailDerived" /> provenance or missing
    /// <see cref="FilteredImage.DenseDescriptor" />) by rehashing the verified original
    /// page bytes.
    /// </summary>
    /// <remarks>
    /// Filters without a verified source keep their existing hash, dense descriptor and provenance
    /// untouched (a missing hash stays null; a legacy hash stays usable; a thumbnail-derived hash
    /// stays excluded; a legacy filter keeps <see cref="FilteredImage.DenseDescriptor" /> null and
    /// therefore stays out of dense auto-delete). This service never writes a thumbnail-derived
    /// hash or a provisional dense descriptor.
    /// </remarks>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="reportProgress">
    /// Optional progress callback invoked with <c>(processed, total)</c> as candidates are
    /// processed; the background task forwards this to its task progress.
    /// </param>
    public async Task<PerceptualHashBackfillResult> UpdateExistingFilteredImagesAsync(
        CancellationToken cancellationToken = default,
        Action<int, int>? reportProgress = null
    )
    {
        var candidates = await _dbContext
            .FilteredImages.Where(f =>
                (
                    !f.PerceptualHash.HasValue
                    || f.PerceptualHashProvenance != PerceptualHashProvenance.Original
                    || f.DenseDescriptor == null
                ) && !string.IsNullOrEmpty(f.ContentHash)
            )
            .ToListAsync(cancellationToken);

        _logger.LogInformation(
            "Found {Count} filtered images without a verified original-source perceptual hash or dense descriptor",
            candidates.Count
        );

        reportProgress?.Invoke(0, candidates.Count);

        int updated = 0;
        int unresolved = 0;
        for (int index = 0; index < candidates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FilteredImage filteredImage = candidates[index];
            try
            {
                byte[]? verifiedOriginalBytes = await FindVerifiedOriginalPageBytesAsync(
                    filteredImage,
                    cancellationToken
                );
                if (verifiedOriginalBytes is null)
                {
                    unresolved++;
                    _logger.LogDebug(
                        "No verified original page found for filter {FileName} (content hash {ContentHash}); leaving its hash provenance as {Provenance}.",
                        filteredImage.OriginalFileName,
                        filteredImage.ContentHash,
                        filteredImage.PerceptualHashProvenance
                    );
                }
                else
                {
                    ApplyVerifiedOriginalFingerprints(filteredImage, verifiedOriginalBytes);
                    updated++;
                    _logger.LogDebug(
                        "Recomputed perceptual hash for {FileName} from its verified original page: {PerceptualHash}",
                        filteredImage.OriginalFileName,
                        filteredImage.PerceptualHash
                    );
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                unresolved++;
                _logger.LogWarning(
                    ex,
                    "Failed to recompute the perceptual hash for {FileName}",
                    filteredImage.OriginalFileName
                );
            }

            reportProgress?.Invoke(index + 1, candidates.Count);
        }

        if (updated > 0)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Updated {UpdatedCount} filtered images with original-source perceptual hashes; {UnresolvedCount} remained unresolved",
                updated,
                unresolved
            );
        }
        else if (candidates.Count > 0)
        {
            _logger.LogInformation(
                "No filtered image could be upgraded from a verified original page; {UnresolvedCount} remained unresolved",
                unresolved
            );
        }

        return new PerceptualHashBackfillResult(candidates.Count, updated, unresolved);
    }

    /// <summary>
    ///     Computes the fingerprints that require the real decoded original page bytes and marks
    ///     their source as verified. Callers must have verified <paramref name="verifiedOriginalBytes" />
    ///     against the filter's content hash. The perceptual hash and the dense luminance descriptor
    ///     are computed from these same bytes here so they share one provenance. Both are computed
    ///     into locals first: if either throws, the filter keeps its previous hash, descriptor and
    ///     provenance untouched (no partial upgrade).
    /// </summary>
    private void ApplyVerifiedOriginalFingerprints(
        FilteredImage filter,
        byte[] verifiedOriginalBytes
    )
    {
        ulong perceptualHash = _imageFilterService.CalculatePerceptualHash(verifiedOriginalBytes);
        byte[] denseDescriptor = DenseDescriptorCodec.Encode(
            DenseImageDescriptorFactory.CreateFromImageBytes(verifiedOriginalBytes)
        );
        filter.PerceptualHash = perceptualHash;
        filter.DenseDescriptor = denseDescriptor;
        filter.PerceptualHashProvenance = PerceptualHashProvenance.Original;
    }

    /// <summary>
    ///     Looks up indexed chapter pages with the same content hash in the filter's library and
    ///     returns the bytes of the first page whose original CBZ entry re-hashes to the filter's
    ///     content hash. Returns null when no such verified page exists.
    /// </summary>
    private async Task<byte[]?> FindVerifiedOriginalPageBytesAsync(
        FilteredImage filter,
        CancellationToken cancellationToken
    )
    {
        string contentHash = filter.ContentHash!;

        var candidatePages = await _dbContext
            .ChapterPages.AsNoTracking()
            .Where(p =>
                p.ContentHash == contentHash
                && p.ErrorKind == null
                && p.Chapter.Manga.LibraryId == filter.LibraryId
                && p.EntryName != null
            )
            .Select(p => new
            {
                p.EntryName,
                p.Chapter.RelativePath,
                NotUpscaledLibraryPath = p.Chapter.Manga.Library.NotUpscaledLibraryPath,
            })
            .ToListAsync(cancellationToken);

        foreach (var page in candidatePages)
        {
            if (
                string.IsNullOrWhiteSpace(page.EntryName)
                || string.IsNullOrWhiteSpace(page.RelativePath)
                || string.IsNullOrWhiteSpace(page.NotUpscaledLibraryPath)
            )
            {
                continue;
            }

            if (
                !PhysicalPathResolver.TryNormalizeFullPath(
                    page.NotUpscaledLibraryPath,
                    out string normalizedRoot
                )
            )
            {
                continue;
            }

            string originalCbzPath;
            try
            {
                originalCbzPath = Path.GetFullPath(Path.Combine(normalizedRoot, page.RelativePath));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(
                    ex,
                    "Could not build the original CBZ path for filter {FileName} from {Root} and {RelativePath}.",
                    filter.OriginalFileName,
                    page.NotUpscaledLibraryPath,
                    page.RelativePath
                );
                continue;
            }

            if (
                !ArchiveFileSafety.IsStrictlyUnderNormalizedDirectory(
                    originalCbzPath,
                    normalizedRoot
                ) || !File.Exists(originalCbzPath)
            )
            {
                continue;
            }

            try
            {
                using ZipArchive archive = ZipFile.OpenRead(originalCbzPath);
                ZipArchiveEntry? entry = FilterArchiveEntries.FindPageEntry(
                    archive,
                    page.EntryName,
                    _logger
                );
                if (entry is null)
                {
                    continue;
                }

                byte[] entryBytes = await FilterArchiveEntries.ReadEntryBytesAsync(
                    entry,
                    cancellationToken
                );
                string computedContentHash = _imageFilterService.CalculateContentHash(entryBytes);
                if (
                    !string.Equals(
                        computedContentHash,
                        contentHash,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    // Never trust a database row alone: the bytes on disk must still hash to what
                    // the filter recorded.
                    _logger.LogDebug(
                        "Skipping candidate page {EntryName} in {OriginalCbz} for filter {FileName}: content hash {ComputedHash} does not match {StoredHash}.",
                        entry.FullName,
                        originalCbzPath,
                        filter.OriginalFileName,
                        computedContentHash,
                        contentHash
                    );
                    continue;
                }

                return entryBytes;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    ex,
                    "Could not read candidate page {EntryName} from {OriginalCbz} for filter {FileName}.",
                    page.EntryName,
                    originalCbzPath,
                    filter.OriginalFileName
                );
            }
        }

        return null;
    }
}
