# Image filtering and filter matching

Image filters (`FilteredImage` rows) describe a page that is automatically removed from chapter
archives (original and, when present, upscaled). This document covers how a filter is created, how
pages are matched against it, what its stored metadata means, and how older filters are backfilled.

## Matching

A page matches a filter through three layers, shared by the full archive scan
(`ImageFilterService`) and the DB-only fast path (`ApplyImageFiltersTask`) via
`ImageFilterMatchPolicy` and `DenseImageMatchPolicy`:

1. **Exact content match (MD5).** The page's MD5 (`ContentHash`) equals the filter's
   `ContentHash`. This is unconditional and is always checked first.
2. **Perceptual fallback (pHash).** The two 64-bit pHashes are compared only when both are normal
   pHashes (popcount 32; the degenerate-hash guard rejects e.g. `0` and the blank-page hash
   `0xf1d1d0d02e280ed0`, popcount 27) and their Hamming distance is at most `2`. The threshold and
   guard live in `ImageFilterMatchPolicy`. Information-free (`Empty`) pages are additionally
   rejected from pHash auto-delete (a flat mid-grey page can produce a popcount-32 pHash that
   collides across unrelated blanks), so only exact MD5 may remove them. A filter created from an
   `Empty` image is likewise rejected from pHash matching: its class is read from the uncompressed
   descriptor header without inflating the payload. Corrupt or unreadable descriptor blobs do not
   newly disable a legacy hash; only a valid `Empty` header does.
3. **Dense luminance gate (new).** The page and filter are compared with content-normalized dense
   luminance descriptors and must pass the applicable branch below. Both paths use the same
   constants and `DenseImageMatchPolicy.TryMatchDense` / `PrepareUsableDenseFilters`.

Perceptual matching is additionally gated by the filter's `PerceptualHashProvenance`: a filter
whose hash is `ThumbnailDerived` is never matched perceptually. Legacy pre-provenance rows
(`LegacyUnknown`) remain eligible in the same d<=2 window for backwards compatibility and are
upgraded to `Original` by the verified-source backfill / Update All Filter Fingerprints action;
only `Original` guarantees the hash came from real decoded page bytes. `ThumbnailDerived` is
reserved for a hash known to be thumbnail-derived, is excluded from perceptual auto-delete, and
has no production writer today (it is produced only by tests/future code, kept so such a hash can
never silently auto-delete). Dense matching additionally requires
`PerceptualHashProvenance == Original`, a present/decodable dense descriptor and a non-`Empty`
filter class (see below). Exact MD5 matching still applies to every filter.

### Dense luminance descriptors

Both sides are preprocessed identically: decode (no EXIF auto-rotation, matching the study's PIL
pipeline) -> flatten alpha onto white -> convert to 3-band sRGB uchar -> aspect-ignoring
deterministic Lanczos-3 resize (`NetVips` `Resize(..., kernel: Enums.Kernel.Lanczos3)`, the
counterpart of PIL `Image.LANCZOS`) -> Rec.601 luminance `0.299R + 0.587G + 0.114B` stored as
bytes after rounding/clamping to 0..255. Metrics are computed in double; the sub-byte quantization
error is negligible against the gate margins. Grids are resampled directly from the decoded
full-res image (never box-averaged from another grid):

| Grid | Use |
| --- | --- |
| 512x512 luma | global NCC, 8x8 tiles of 64x64 for the tile NCC median, gradient-magnitude cosine |
| 256x256 luma | Otsu threshold, ink fraction, class, 32x32 collapse map (8x8 block means) |
| 16x16 luma | coarse fast-path screen only |
| 512x512 minority-ink bbox crop | near-black branch (full-res crop with 5% padding, resampled to 512) |

**Resampling calibration caveat:** libvips/NetVips switches to a bicubic interpolator when a
resize axis upscales (target 512 > source size), so upscaling a small image differs from the
PIL-Lanczos reference (measured on study page 723 `scale_0.5`: NCC 0.847 vs PIL 0.972);
downscale-only pairs agree to <= 7.2e-4. Every measured upscale-positive pair that the NetVips
dense gate rejects has pHash distance <= 2, so the OR rule at the pHash layer still matches them.
The residual risk is limited to a < 512 px filter image combined with pHash distance > 2 (not
observed in the measured data; page images under 512 px are ~0.13% of sampled library pages).

Per-image class from the Otsu ink fraction `f = fraction(luma256 < threshold)` and minority ink
`m = min(f, 1 - f)` (threshold replicated exactly from the study's `otsu_threshold`, default 128):

- `Empty`: `m < 0.001` (blank / information-free). Never dense-matched; only exact MD5 may remove.
- `NearBlack`: `f > 0.5` (checked after `Empty`), e.g. the measured "ゼロクル" credit page at
  `f = 0.991`; mask is inverted to the minority light content.
- `LowInk`: `0.001 <= m < 0.0046` (unmeasured band; smallest real non-blank ink in the library is
  0.00462).
- `Ordinary`: `m >= 0.0046`.

Pair branch selection: if either side is `Empty` -> no dense match; else if either side is
`NearBlack` -> near-black rule; else if either side is `LowInk` -> low-ink rule; else ordinary rule.

| Branch | Gate (measured over 13.48M page pairs unless noted) |
| --- | --- |
| Ordinary | `ncc512 >= 0.92` AND `tileNccMedian >= 0.90` AND `gradCosine >= 0.90`. Genuine-negative maxima: 0.8724 / 0.8416 / 0.6184; positive floors: 0.9859 / 0.9830 / 0.9751; 0 false positives at the gate. |
| Tile median | Per 64x64 tile NCC; informative tiles are those whose **page-side** population std (ddof=0, 0..255 scale) is `> 5.0`; score is the median over informative tiles (even count averages the two middle); 0 if none. |
| Gradient cosine | Replicates `numpy.gradient(a)` (axis-0/axis-1 boundary first differences, central differences /2 in the interior) magnitude `sqrt(gx^2 + gy^2)` cosine over all 512^2 values. |
| NearBlack | Minority-ink bbox crop NCC `>= 0.95` OR 32x32 collapse-map NCC `>= 0.92`. Measured pair 0.9960 crop / 0.9945 collapse; black-vs-sparse negatives <= 0.097 / <= 0.758. |
| LowInk | Collapse32 NCC `>= 0.95` AND global NCC `>= 0.90` (conservative; band unmeasured on real pages). |

### Coarse fast-path screen vs authoritative scan

The DB-only fast path does **not** delete on dense matches. It streams the library's
`ChapterPages` in keyset batches of 2048 by `Id` (`AsNoTracking`), projecting only `Id`,
`ChapterId`, `CoarseDescriptor` and `ErrorKind` so the whole-library hash projection never carries
descriptor blobs. Rows with a null `CoarseDescriptor` stay in the stream so healthy rows missing one
(`ErrorKind is null`) can be counted in the same single pass and reported in one aggregate warning
after it; rows with a null descriptor are skipped without screening and `ErrorKind` rows are not
counted as missing. Non-null rows are screened in parallel per batch and merged deterministically in
ascending `Id` order. It proposes candidate pages:

- null/unsupported descriptor or either class `Empty` -> not a candidate;
- either class `LowInk` -> fails open as a candidate (0-5 pages in the measured sample);
- otherwise candidate iff NCC16 `>= 0.95` (zero measured false negatives among full-gate
  positives, min NCC16 0.9927; 0 false candidate pages against 30 filters / 5,192 pages; 11 of
  13.48M page pairs pass and are scan-verified). `NearBlack` pages use the same NCC16 rule, not a
  blanket fail-open (that would select 36% of chapters).

Any candidate chapter opens its original archive and the full scan is authoritative: it decides
with MD5 -> pHash -> dense gate whether an entry is removed. Deletion of `ChapterPages` rows after
the scan is mapped from the entries actually removed from the original archive
(`ImageFilterResult.RemovedImageNames`, a subset of the matched `FilteredImageNames` list) to
their page ids with multiplicity, in `PageIndex`/`Id` order so duplicate entry names delete only
as many rows as were removed. The mapping fails closed (deletes nothing) when `FilteredCount` is
0 or no removed names were reported; the coarse candidate list is never deleted on its own. When
a removed name still has unmatched occurrences, only legacy unnamed (`EntryName is null`) candidate
rows are mapped, up to the remaining count; named rows are never deleted for a matched-but-missing
name. A coarse-screen false positive therefore cannot delete an unrelated named page row. When a
library has no usable dense filter descriptor, the fast path performs no coarse query at all.

**LowInk fail-open cost:** either side being `LowInk` makes the coarse screen return candidate for
every non-`Empty` page. While a `LowInk` filter exists (or a `LowInk` page is encountered), the DB
fast path therefore opens/scans every chapter of the library, and the scan path's own coarse
pre-screen also lets those pairs through to the full dense gate. This is a deliberate conservative
trade-off for the unmeasured `0.001..0.0046` ink band: those pages are never silently dismissed by
the cheap screen.

### Dense descriptor storage and legacy data

- Filter side: `FilteredImage.DenseDescriptor` is a Deflate-compressed blob with a fixed-
  length uncompressed header `[magic "MIDD" 4 B][version 1 B][class 1 B][uncompressed length 4 B]
  [SHA-256 checksum 4 B]` (`DenseDescriptorCodec`, version 1). The class byte is in the header so
  callers can reject `Empty` filters without inflating the payload; `TryDecode` also verifies the
  payload class matches it. The uncompressed payload is `[class byte][coarse16 256 B][luma256
  65,536 B][luma512 262,144 B][luma512Crop 262,144 B]` (~590 KiB raw, compressed to avoid
  bloating UI queries). It is computed from the real original image bytes at creation
  (upscaled-CBZ creation resolves the original archive page first) and in the verified-source
  backfill (`PerceptualHashMigrationService`). Decoded descriptors and prepared statistics are
  cached by blob array reference (`ConditionalWeakTable`) so parallel chapter scans do not
  re-inflate the same blob; provenance and class checks are re-evaluated on every call, and failed
  decodes are not cached. A descriptor is usable for auto-delete only when it is present, decodes
  under the supported version, has a non-`Empty` class and the filter provenance is `Original`.
- Page side: `ChapterPage.CoarseDescriptor` is the raw 258-byte page descriptor
  `[version byte][class byte][16x16 luma]` (uncompressed), computed during indexing from one
  decode alongside the pHash (`IImageFilterService.CalculatePageFingerprint`) with only the 16 and
  256 resamples. The 512 grids are never stored per page; the scan computes a page's full
  descriptor in memory only when no MD5/pHash match occurred and at least one usable dense filter
  exists, and at most once per archive entry.
- **Legacy data:** existing `ChapterPages` rows (589,650 at the time of the study) keep
  `CoarseDescriptor = NULL` until re-indexed; the library integrity scan re-indexes healthy pages
  that are missing the coarse descriptor, and the fast path logs an aggregate count of pages
  missing it when dense filters are configured. Existing filters keep `DenseDescriptor = NULL`
  until recreated or backfilled from a verified original page; they remain eligible for MD5/pHash
  matching but not dense auto-delete. Blobs are never built from thumbnails.
- **One-time re-index cost (rollout note):** `IndexChapterIfMissingHashesAsync` treats a healthy
  row whose `CoarseDescriptor` is missing as incomplete, so after upgrading, the next library
  integrity scan re-indexes the whole library once (≈589,650 pages, roughly 3–6 CPU-hours plus
  I/O depending on hardware/storage). Until that scan completes, dense screening skips those pages
  (the aggregate warning above reports the count). Plan for this one-time cost so it is not a
  surprise during/after deployment.

## Hash provenance

`FilteredImage.PerceptualHashProvenance` records where the stored pHash came from:

| Value | Meaning |
| --- | --- |
| `LegacyUnknown = 0` | Historical unverified hash (could have come from the original page or from the lossy thumbnail). Kept eligible for perceptual matching at d<=2 for backwards compatibility, and upgraded to `Original` when a verified original page is found by the backfill / Update All Filter Fingerprints action. |
| `Original = 1` | Computed from the real decoded image bytes (the original page). The **only** provenance that guarantees the hash came from a verified page image; safe for perceptual auto-delete and required for dense matching. |
| `ThumbnailDerived = 2` | Reserved for a hash known to have been derived from the lossy 150 px JPEG thumbnail. A thumbnail shifts the pHash, so it **must not** be used for perceptual auto-delete (only exact MD5 matching remains). No production writer produces this value today (only tests/future code); it is kept so such a hash can never silently auto-delete a page. |

New filters created from real image bytes (uploaded file, original CBZ page, or resolved original
page) are always `Original`.

## Creating a filter from a CBZ, including upscaled archives

`ImageFilterService.CreateFilteredImageFromCbzAsync` takes the selected CBZ path and entry name.
When the CBZ path lies strictly under the library's `UpscaledLibraryPath`, the service maps the same
relative path into the library's `NotUpscaledLibraryPath` and, if that original CBZ and the
counterpart page exist, builds the filter from the **original** page instead:

- The counterpart entry is matched by exact (normalized) entry name first, then by filename stem
  ignoring the extension and case (original `002.jpg` for upscaled `002.avif`).
- The filter's bytes, `OriginalFileName`, extension-derived `MimeType`, `ContentHash` and
  `PerceptualHash` all come from the original entry, so exact MD5 matching works against original
  pages. The upscaler re-encodes pages and shifts the pHash, which is why hashing an upscaled page
  would only fuzzily match the original.
- If anything fails (no upscaled root configured, path not under it, missing original archive or
  page, read error) the supplied archive page is used unchanged.

**Limitation:** loose/uploaded upscaled files have no archive counterpart and are never resolved;
a filter added from an uploaded upscaled image will carry the upscaled page's hash.

## MIME type and description hygiene

`FilteredImage.MimeType` describes the **original** image only. Thumbnails are always encoded as
JPEG (`GenerateThumbnailBase64Async`), so every UI preview data URI is
`data:image/jpeg;base64,...` regardless of `MimeType`.

Creation validates the MIME field: a non-empty value that is not a plausible `image/...` MIME type
(for example a human note or text containing whitespace) is discarded, a warning is logged, and the
MIME type is inferred from the filename extension (or left `null` when unknown). Descriptions belong
in `Description`.

The `FixFilteredImageMetadataAndHashProvenance` migration repairs legacy rows where free-text notes
were stored in `MimeType`: it moves the note into `Description` (appending with ` — ` when a
description already exists) and then restores `MimeType` from `OriginalFileName`'s extension
(`jpg`/`jpeg`, `png`, `webp`, `bmp`, `tif`/`tiff`, `avif`, else `NULL`). A value counts as a
genuine MIME type only when its trimmed form starts with `image/` (case-insensitive), contains no
whitespace, has exactly one `/` and a non-empty subtype — matching
`ImageFilterService.IsPlausibleImageMimeType` — so note-like values such as
`image/scan from publisher`, `image/png/extra`, `image/` or `image/ png` are repaired as well.
The same migration adds `PerceptualHashProvenance`, defaulting existing rows to `LegacyUnknown`.

## Hash backfill (`UpdatePerceptualHashesTask` / `PerceptualHashMigrationService`)

The backfill considers filters whose hash is missing, whose provenance is not `Original`, or
whose `DenseDescriptor` is missing, and that have a `ContentHash`. For each, it looks up indexed
`ChapterPages` with the same content hash in the filter's library and opens the original CBZ to
read the candidate page. The page bytes are MD5-verified against the filter's `ContentHash` before
the perceptual hash and dense descriptor are recomputed; a database row alone is not trusted. On
verification the filter's hash and provenance become `Original` and its dense descriptor is
written from those same bytes.

When no verified original source exists, the filter is left unchanged: a missing hash stays `null`
(the embedded thumbnail is **never** hashed, since a lossy 150 px thumbnail produces a shifted,
unreliable pHash), a legacy hash remains usable, a `ThumbnailDerived` hash remains excluded, and a
missing `DenseDescriptor` stays `null` (no provisional thumbnail descriptor is ever written). This
service never writes `ThumbnailDerived`.

**Running the backfill:** the backfill is **not** automatic at startup and does not run on a
schedule. An operator runs it by clicking **Update All Filter Fingerprints**
(`Button_UpdateFilterFingerprints`) on a library's Filtered Images page, which enqueues a global
`UpdatePerceptualHashesTask` (deduplicated and locked by the task catalog). The task is not scoped
to that library: it updates the filters of **all** libraries. Until then, legacy filters keep their
legacy hash/eligibility but no dense descriptor.

**Known follow-ups (not changed here):** the filter-side dense descriptor blob is materialized by
`Include(FilteredImages)` and the decode cache is keyed by the materialized `byte[]` (a projection
or lazy blob with a stable cache key would reduce memory), and the descriptor factory still
allocates large grids (LOH churn) whose thresholds were measured against the current pipeline and
must not be shifted without re-measuring.

**Legacy upscaled-derived filters:** filters previously added from an upscaled CBZ or uploaded
upscaled page (the known legacy rows, e.g. #19/#20/#24) carry the upscaled page's `ContentHash`.
That hash cannot be looked up in the original `ChapterPages` table, because those rows store the
original page's MD5, not the upscaled page's. Such filters therefore remain legacy/provisional (no
dense descriptor, legacy pHash eligibility) after the backfill runs. To upgrade them, recreate the
filter via **Add Filter** from the upscaled CBZ (the service now resolves the matching original
archive page and computes the fingerprint from it) or from the clean original CBZ page.
