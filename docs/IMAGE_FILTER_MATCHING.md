# Image filtering and filter matching

Image filters (`FilteredImage` rows) describe a page that is automatically removed from chapter
archives (original and, when present, upscaled). This document covers how a filter is created, how
pages are matched against it, what its stored metadata means, and how older filters are backfilled.

## Matching

A page matches a filter through two layers, shared by the full archive scan
(`ImageFilterService`) and the DB-only fast path (`ApplyImageFiltersTask`) via
`ImageFilterMatchPolicy`:

1. **Exact content match (MD5).** The page's MD5 (`ContentHash`) equals the filter's
   `ContentHash`. This is unconditional and is always checked first.
2. **Perceptual fallback (pHash).** The two 64-bit pHashes are compared only when both are normal
   pHashes (popcount 32; the degenerate-hash guard rejects e.g. `0` and the blank-page hash
   `0xf1d1d0d02e280ed0`, popcount 27) and their Hamming distance is at most `2`. The threshold and
   guard live in `ImageFilterMatchPolicy`.

Perceptual matching is additionally gated by the filter's `PerceptualHashProvenance`: a filter
whose hash is `ThumbnailDerived` is never matched perceptually. Exact MD5 matching still applies to
every filter.

## Hash provenance

`FilteredImage.PerceptualHashProvenance` records where the stored pHash came from:

| Value | Meaning |
| --- | --- |
| `LegacyUnknown = 0` | Pre-provenance hash. Kept eligible for perceptual matching for backwards compatibility, and upgraded when the original page is verified. |
| `Original = 1` | Computed from the real decoded image bytes (the original page). Safe for perceptual auto-delete. |
| `ThumbnailDerived = 2` | Computed from the lossy 150 px JPEG thumbnail. A thumbnail shifts the pHash, so it **must not** be used for perceptual auto-delete (only exact MD5 matching remains). |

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
(`jpg`/`jpeg`, `png`, `webp`, `bmp`, `tif`/`tiff`, `avif`, else `NULL`). Genuine `image/%` values
are left untouched. The same migration adds `PerceptualHashProvenance`, defaulting existing rows to
`LegacyUnknown`.

## Hash backfill (`UpdatePerceptualHashesTask` / `PerceptualHashMigrationService`)

The backfill considers filters whose hash is missing or whose provenance is not `Original` and
that have a `ContentHash`. For each, it looks up indexed `ChapterPages` with the same content hash
in the filter's library and opens the original CBZ to read the candidate page. The page bytes are
MD5-verified against the filter's `ContentHash` before the perceptual hash is recomputed; a
database row alone is not trusted. On verification the filter's hash and provenance become
`Original`.

When no verified original source exists, the filter is left unchanged: a missing hash stays `null`
(the embedded thumbnail is **never** hashed, since a lossy 150 px thumbnail produces a shifted,
unreliable pHash), a legacy hash remains usable, and a `ThumbnailDerived` hash remains excluded.
This service never writes `ThumbnailDerived`.
