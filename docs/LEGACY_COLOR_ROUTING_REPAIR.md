# Legacy Color-Route Repair

Chapters upscaled by the legacy (external, Python) converter can carry a color-route
misrendering: the converter's per-page grayscale decision was wrong, so a page that is
grayscale in the source was upscaled and encoded as color (or the reverse). This document
describes the one-time, conservative repair fallback for exactly that defect: a read-only
analysis of the source/upscaled pair, a deterministic re-derivation of the settings the
legacy run applied, and a forced re-upscale of the suspect pages with those settings.

The legacy converter is not part of this repository and its checkout is unavailable, so its
exact pipeline can be neither re-run nor inspected. Everything this repair claims is
provable from the archives themselves; anything it cannot prove is recorded as unknown and
left untouched. Related documents: [Per-Page Upscale Metadata](PER_PAGE_UPSCALE_METADATA.md)
(the row/marker machinery the repair is stacked on) and the
[Database Migration Guide](DATABASE_MIGRATION.md).

## Scope and eligibility

The scheduler (`LegacyColorRepairScheduler`) decides from the database alone — it never
opens or decodes an archive, it only stats the pair for the fingerprint. A chapter is
enqueued only when all of the following hold:

- The chapter is `IsUpscaled` and both the source and upscaled archives exist (a missing
  file yields no fingerprint and no scheduling).
- The chapter's `ChapterUpscaleSyncStates` row leaves the color routing uncaptured:
  - **No row, `Unknown`, `LegacyMarker` or `NoMarker`** — eligible: the sync never recorded
    per-page color routing.
  - **`Synced` but no per-page detail** (no `ChapterPageUpscales` rows at all, or every row
    lacks any of `IsGrayscale`/`Model`/`CompressionFormat`/`OriginalWidth`/`Quality`) —
    eligible: the sync wrote nothing usable.
  - **`Synced` with per-page detail** (a v2 marker was synced) — **skipped**: the color
    routing is already captured and there is nothing to infer.
  - **`Unreadable`** — skipped: the marker backfill owns that chapter, not this repair.
- No active task owns the chapter: any chapter-scoped `Pending`/`Processing` task (upscale,
  repair, or another routing repair) or a `MergeMangaTask` moving the chapter's manga blocks
  scheduling.
- The durable repair state does not already exclude the chapter (see below).

**One-time per archive pair.** Every decision is keyed by the pair fingerprint
(`LegacyColorRepairFingerprint`: the normalized paths, lengths and UTC last-write ticks of
both archives, SHA-256-hashed) and by `AlgorithmVersion` (currently `1`). A `Completed`
state only excludes the chapter while **both** match; a changed archive (re-ingest,
re-upscale, replacement) or a new algorithm version makes the chapter eligible again.

**Failures back off.** A `Failed` state for the current pair retries after an exponential
delay indexed by the consecutive failure count: 1, 2, 4, 8, 16, 30, 60 minutes (capped).

**No periodic checks.** There is no scanning pass; scheduling is hook-driven. Three hooks
hand chapters to the scheduler, each best-effort:

- the startup metadata backfill (`ChapterUpscaleMetadataBackfillService`), which hands every
  concluded chapter to it;
- the library integrity checker (`LibraryIntegrityChecker`), after its marker-sync decisions;
- ingest adoption (`IngestProcessor`), for already-upscaled chapters adopted into a library.

## Read-only pairing

The analysis opens both archives **read-only** (`ZipFile.OpenRead`) and never modifies a
library file. Page entries come from the shared enumerator (directory entries, unsafe names
and unsupported extensions skipped; natural name order — the same page order the rest of the
pipeline uses). Pairing is conservative: the two archives must describe the same pages
under the same names in the same order, with one image format each and no nested entry
paths. Concretely, the pair must satisfy all of:

- no nested entry paths in either archive;
- a single image format per archive (`.jpg` and `.jpeg` count as one format);
- no duplicate page stems within an archive;
- equal page counts;
- stems equal (case-insensitive) at every index.

Any violation fails the pairing outright — a guessed pairing would attribute the wrong
source page to an upscaled one — and the chapter is not repaired.

## Decoded-pixel evidence

Suspect detection re-measures both sides of a pair with the shipped grayscale detector on
**decoded pixels** — file names, marker hints and provisional model hints are deliberately
not trusted. A page is **suspect** when the source page is confidently grayscale (its score
is clearly past the detection threshold) while the upscaled page carries real chroma.
Borderline cases are recorded as `Unknown` (`SourceGrayscaleBorderline`), never guessed:

- a source score inside the borderline margin of the threshold → `Unknown`;
- an upscaled page that is itself grayscale → `Clean`;
- an unreadable `upscaler.json` marker in the upscaled archive fails the analysis (the
  marker backfill retries that chapter instead).

## Deterministic geometry inference

For each suspect page the inference re-derives the settings the legacy run applied, or
refuses (`LegacyColorRepairSettingsInference`):

- **Scale candidates**: the legacy marker root's `scalingFactor` when it is a valid 1..4
  (the marker root is authoritative), otherwise the full 1x..4x enumeration.
- **Quality is never estimated from encoded bits.** Its provenance, in order:
  1. the marker root's quality, when 1..100 (`MarkerRoot`);
  2. the chapter's upscaler profile quality, when 1..100 (`ChapterProfile`);
  3. the output format's default — `png` 100, jpg/webp/avif 95 (`FormatDefault`).
- **Geometry**: every candidate combination (scale, max-dimension constraint,
  smart-downscale option) is run through the C# preprocessing math
  (`ImageResizeService`), which predicts the output dimensions; a candidate is accepted only
  when the prediction matches the actual upscaled page within **1 px on both axes**.
- **Smart downscale and max dimension are C# feature candidates, not verified claims about
  the legacy tool**: the candidate sets come from the current configuration (thresholds
  15.0/config/5.0/30.0, factors 0.75/config/0.5, plus disabled) and "no constraint" for the
  max dimension. Nothing beyond the current deterministic math is asserted (see Limitations).
- **Chapter-wide identical settings**: every suspect page must infer the same settings.
  Zero suspect pages → nothing to repair. Ambiguous inference (several candidates match one
  page) or mixed inference (pages disagree) → `SuspectSettingsUnknown` and no repair.
- If the configured upscaler does not implement `IPreprocessingOverrideUpscaler`, inferred
  pages are downgraded to `Unknown` rather than repaired with settings it cannot reproduce.

## Durable state

Migration `AddLegacyColorRoutingRepairState` (SQLite and PostgreSQL) adds two tables; both
cascade-delete with their chapter.

**`ChapterLegacyColorRepairStates`** — one row per chapter (`ChapterId` primary key):

- `Status`: `Unknown = 0` (no decision recorded; also the fallback for undefined stored
  numbers), `Claimed = 1`, `AnalysisComplete = 2`, `Completed = 3`, `Failed = 4` — stored as
  a non-null int, `Unknown` is a meaningful value.
- `AlgorithmVersion`, `ArchiveFingerprint` (the pair the decision was made against),
  `ClaimToken` + `ClaimExpiresUtc` (a 30-minute lease without heartbeat: a worker that dies
  mid-analysis leaves the claim behind, and once it expires another pass may reclaim the
  chapter), `LastAttemptUtc`, `FailureCount`, `LastFailureMessage`, a summary string and
  timestamps.

**`ChapterLegacyColorRepairPages`** — one row per analyzed page, keyed by chapter and the
page's zero-based position:

- `Outcome`: `Unknown = 0`, `Clean = 1`, `SuspectSettingsInferred = 2`,
  `SuspectSettingsUnknown = 3`, `Queued = 4`, `Repaired = 5`, `Failed = 6` — stored as a
  non-null int.
- `QualityProvenance` (`Unknown`/`MarkerRoot`/`ChapterProfile`/`FormatDefault`), the
  inferred scale/format and dimensions, and the source/output entry names.
- `ScaleFactor` and `CompressionFormat` follow the `ChapterPageUpscale` rule: DB `NULL`
  means unknown (see [Enum storage and sparsity](PER_PAGE_UPSCALE_METADATA.md#enum-storage-and-sparsity)).

`AnalysisComplete` is the crash-recovery state: the orchestrator reconciles it by rebuilding
the forced payload from the persisted page rows (or completing the state when no suspect
pages remain), so a worker that dies between analysis and enqueueing loses nothing.

## Repair execution

1. The orchestrator (`LegacyColorRoutingRepairService`) re-checks the database, claims the
   chapter under the lease, runs the analyzer and persists the per-page outcomes.
2. It enqueues a `RepairUpscaleTask` carrying the **forced pages** (source/output entry
   names) and the **forced settings** (`ForcedRepairSettings`: scale, format, quality,
   max dimension, smart-downscale fields, the grayscale threshold snapshot the analysis ran
   with, the quality provenance and the pair fingerprint).
3. The inferred profile is **transient and never persisted**:
   `ForcedRepairSettings.ToProfile()` builds a detached `UpscalerProfile` (Id 0, name
   "Legacy color-route repair", MangaJaNai) that must not be saved.
4. The forced payload travels through remote delegation unchanged:
   `RequestUpscaleTask` returns the forced proto profile **without any database profile
   lookup** (the profile row need not exist), and the worker manifest carries the profile
   plus `preprocessing_json` — the preprocessing override the upscaler run applies. The gRPC
   protocol version is unchanged; the payload rides in the existing task/manifest fields.
5. Before merging, the repair re-resolves the forced pages against the real archives
   (`RepairPageSelection`, entry-name pairing) and **revalidates the pair fingerprint** — a
   pair that changed since the repair was queued fails the repair instead of acting on stale
   pages. Stale forced-extension files in the repair temp workspace are cleaned before the
   merge.
6. Merge and publish reuse the existing repair machinery from PR #610: atomic archive
   replacement under the chapter gate, a merged full `upscaler.json` (v2) marker written
   into the staged archive, and the chapter's `ChapterPageUpscales` rows replaced by page
   index after the published archive verifies. A forced repair stamps its transient inferred
   profile on the merged marker.
7. State transitions: queued pages become `Queued`; on success the repaired pages become
   `Repaired` and the chapter state `Completed`; on failure the pages become `Failed` and
   the chapter state `Failed` (feeding the backoff above). These transitions are
   best-effort bookkeeping — a failure recording them never undoes an already-committed
   repair.

The same path runs locally and on remote workers: the worker streams its pages with the
forced profile and preprocessing override, and completion records the legacy repair state
through the same best-effort transitions.

## Limitations

- **Legacy archives only.** Chapters whose sync state already carries per-page detail (v2
  markers, detailed rows) are out of scope, and only the color-route misrendering is
  repaired — other defects (quality, artifacts, wrong dimensions) are not addressed.
- **Smart-downscale / max-dimension cross-version caveat.** The legacy Python converter's
  snapshot is unavailable, and the old Python GUI had no global smart-downscale or
  max-dimension setting; these are therefore only candidates from the current C# feature
  space, and nothing beyond the current deterministic math is asserted. A page whose legacy
  geometry the current math cannot reproduce stays unknown.
- **Unknown settings mean no repair.** Ambiguous or mixed inference
  (`SuspectSettingsUnknown`) leaves the pages untouched; the repair never guesses.
- **Chapter-wide, top-level uniform.** The legacy marker carries a single top-level profile
  and cannot express per-page variation, so a chapter is repaired with one uniform settings
  set or not at all — mixed per-page settings are not repaired.
- **No quality estimation.** Quality comes only from the marker root, the chapter profile or
  the format default — never from encoded bits.
- **Stacked on PR #610.** The repair's merge, marker write and row replacement depend on
  the per-page metadata and repair machinery documented in
  [Per-Page Upscale Metadata](PER_PAGE_UPSCALE_METADATA.md).