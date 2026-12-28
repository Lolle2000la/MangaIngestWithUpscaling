# Per-Page Upscale Metadata

Every upscaled page of a chapter carries durable metadata: which model produced it (and from which
file), the real inference dimensions, the preprocessing decisions taken for it, the side and the
time that produced it, and the encoding snapshot used for the page. This document describes the two
storage locations, the strict marker schema and its v1/v2 policy, the worker protocol extension,
the write-path coverage and the startup backfill. The JSON Schema for the marker is
[`upscaler.schema.json`](upscaler.schema.json).

## Two storage locations, one source of truth

| Location | Shape | Role |
|---|---|---|
| Embedded `upscaler.json` marker inside the upscaled CBZ | One document per archive: a strict schema-2 per-page document (nested `pages` array, root `modelsUsed`/`grayscaleDetectionThreshold`), or the legacy schema-1 five-field profile marker | **Source of truth** for what the file contains. Portable: travels with the archive. |
| `ChapterPageUpscales` rows (plus the `UpscaleModelFiles` lookup and the `ChapterUpscaleSyncStates` backfill state) | One row per page position of a chapter | **Queryable mirror** of the marker, synchronized by the write flows and by the startup backfill. |

The relationship is strictly one-directional: write flows write both locations atomically *after*
the archive commit, and the database never implies a different marker than the one in the archive.
If the two ever diverge (an archive swapped or repaired out-of-band), the archive/marker wins and
the next sync pass rebuilds the rows from it.

## Tables and entities

- **`ChapterPageUpscales`** (`ChapterPageUpscale`): composite primary key `(ChapterId, PageIndex)`,
  one row per page position; the `ChapterId` foreign key cascades on chapter delete. All columns
  beyond the key are nullable — DB `NULL` is the canonical "unknown". There is **no per-row model
  file name string** and no JSON column; model identity is resolved through the two model columns
  below:
  - a **known shipped model** row has `Model` set to the frozen `UpscaleModel` enum value and
    `ModelFileId` pointing at that model's canonical file-name row;
  - a **custom/unknown model file** row has `Model = NULL` and `ModelFileId` pointing at its
    lookup row (the file name is the only identity);
  - a degraded/historical row without a model has both NULL.
- **`UpscaleModelFiles`** (`UpscaleModelFile`): normalized model identities, shared across all
  chapters. It has `Id`, a nullable `Model` enum, and `FileName` (`Model` is set only for known
  shipped rows and is `null` for custom/unknown rows). Known shipped rows associate an explicit `UpscaleModel` value with a deterministic
  `Id` equal to the enum value (1..64), carry the canonical shipped file name, and are unique both
  by `FileName` and by `Model`. Custom/unknown rows are lookup-only: `Model` is NULL and `Id` is
  >= 1,000,000 (the same id space a schema-2 marker's `modelsUsed` keys use); the IDs are assigned
  once and shared. `FileName` is required, max 255 characters, uniquely indexed. Page rows
  reference the lookup through the nullable `ModelFileId` foreign key with `DeleteBehavior.Restrict`,
  and lookup rows are **never cascade-deleted with chapters** (a model file name outlives every
  chapter that referenced it). Names longer than 255 characters are ignored, not truncated. A
  unique-index race between concurrent writers is retried by reusing the winner's row.
- **`ChapterUpscaleSyncStates`** (`ChapterUpscaleSyncState`): one row per chapter
  (`ChapterId` primary key, cascades on chapter delete). Records the archive fingerprint the state
  was read from (`ArchiveLength`, `ArchiveLastWriteUtc` in UTC, compared at microsecond precision
  because PostgreSQL truncates sub-microsecond ticks), the `Status`, the `LastAttemptUtc`, and the
  `FailureCount` / `LastFailureMessage` of repeated unreadable attempts (messages truncated to
  1000 characters).

`ChapterUpscaleSyncStatus`: `Unknown = 0`, `Synced = 1`, `LegacyMarker = 2`, `NoMarker = 3`,
`Unreadable = 4`.

## Enum storage and sparsity

Every enum variant carries an explicit numeric value and the numbering is frozen — **never renumber
or insert**, because stored markers and rows reference these numbers. `Unknown = 0` in C# and JSON
for the per-page enums.

- **`Model`** (`UpscaleModel`) is the shipped model enum (1..64; `Unknown = 0`). In a schema-2
  marker the model identity is the `modelsUsed` integer key: a known shipped model uses its frozen
  enum value 1..64, and a custom/unknown model file uses its lookup id >= 1,000,000 (the
  `IUpscaleModelFileLookup` resolves custom file names to those ids; an unresolved custom model
  fails the marker write before the archive is modified). In the DB, `Model` is stored for known
  shipped rows and is DB `NULL` for custom/unknown rows, where `ModelFileId` carries the identity.
- **`ExecutionSide`** (`UpscaleExecutionSide`: 0 Unknown, 1 Server, 2 Worker) and **`ScaleFactor`**
  (0 Unknown, 1..4 = 1x..4x) store their `Unknown`/undefined value as DB `NULL`, **never as 0**,
  via EF converters in `ApplicationDbContext`; DB `NULL` (and an undefined stored number) reads
  back as `null` → `Unknown` without throwing.
- **`CompressionFormat`** is the one per-page enum **without an `Unknown` member**: `Avif = 0` is a
  defined value and is stored as 0, never confused with "unknown". Only DB `NULL` (or an undefined
  number outside 0..3) means unknown.
- **`ChapterUpscaleSyncStatus`** is the opposite case: `Unknown = 0` is a meaningful stored status,
  persisted as a non-null int (never `NULL`).
- The marker writes its **numbers as numbers** (`upscalerMethod`, root `compressionFormat`,
  `scalingFactor`, quality, model ids, encoding snapshot, overrides) and its execution side as the
  readable string `"server"`/`"worker"` in schema 2. Reads are strict for schema 2 and tolerant where
  documented (case-insensitive `executionSide`; legacy-root enum string spellings; v1/v2 numeric
  spellings as described in the schema and `UpscalerMarkerJson.cs`). Unknown fields are tolerated
  rather than rejected, but preservation depends on their level: root and top-level page fields are
  preserved through rewrites, while nested fields are only tolerated on read (see below).

## Marker schema and strict v1/v2 policy

The marker is the exact zip entry `upscaler.json` (compared case-sensitively; duplicate entries
make the archive unreadable). Two marker shapes are supported:

### Legacy schema 1 (v1)

- Exactly the **five root profile fields are required**: `name` (non-blank string),
  `upscalerMethod` (defined numeric or string enum spelling, 0 = MangaJaNai), `scalingFactor`
  (integer >= 1), `compressionFormat` (defined numeric 0..3 or string spelling),
  `quality` (integer >= 0).
- `schemaVersion` is absent (or null, tolerated as absent) or explicit `1`. A legacy marker must
  **not** contain `pages`, `modelsUsed` or `grayscaleDetectionThreshold`; any of them makes it
  unreadable.
- A valid legacy marker stays valid forever. **No retroactive upgrade**: backfill and reads never
  rewrite it, profile-only updates keep it at v1 with exactly the same five-field shape, and a
  partial/incomplete full rewrite leaves it untouched. Only a full metadata-complete, archive-aligned
  rewrite of every page emits strict schema 2 (preserving unknown root fields).

### Strict schema 2 (v2)

`schemaVersion = 2` selects the strict nested per-page shape. Root required fields are the five
profile fields plus `schemaVersion: 2`, a finite `grayscaleDetectionThreshold`, the `modelsUsed`
object and the ordered `pages` array. The shape is documented in
[`upscaler.schema.json`](upscaler.schema.json); the key rules are:

- **Root:** `scalingFactor` is 1..4 for v2; `grayscaleDetectionThreshold` is the shared run
  threshold from `UpscalerConfig.GrayscaleDetectionThreshold` (default 12.0) with no per-page
  override. `modelsUsed` is keyed by canonical decimal model id strings: known shipped ids 1..64
  require the defined shipped model and its canonical shipped `fileName`; custom ids >= 1000000
  require a base `fileName` that does not map to a shipped model; ids 65..999999 (reserved), <= 0
  and duplicate ids are invalid. Each value object requires a non-blank base `fileName` (no
  directory separators); additional properties are tolerated on read but not carried through a full
  rewrite.
- **`pages`:** order is the page index (there is no `pageIndex` field). Every page object is
  required to have `fileName`, `upscalerConfig`, `dimensions`, `upscaledAt` (ISO UTC) and `isColor`.
  - `fileName` is the canonical relative archive/entry path **without extension** (forward slashes,
    no leading `/` or `./`, no backslash or empty/`.`/`..` segments, no trailing slash; folders and
    `_1`-style collision suffixes retained). It is unique across the pages.
  - `rawSourceFileName` is an optional canonical relative path **with extension**. It is emitted
    whenever the normalized source path with extension differs from the normalized output entry
    path (format conversion changing the extension, a renamed stem, a collision suffix, a different
    folder or relative path) **or** the source extensions are mixed across the chapter's pages; it
    is omitted when the source path equals the output path and the source extensions are uniform.
    When absent on read, the source is completed from the aligned output archive entry.
  - `upscalerConfig` requires a non-blank `upscalerVersion`, `executionSide` (`"server"` or
    `"worker"`, read case-insensitively, written lowercase) and `model` (an integer id present in
    `modelsUsed`). Optional overrides `upscalerMethod` (0), `scalingFactor` (1..4),
    `compressionFormat` (0..3) and `quality` (>= 0) are accepted on read as profile overrides:
    `scalingFactor` maps to the page's scale factor; `compressionFormat` and `quality` are accepted
    as profile configuration overrides but are **not** aliased into the actual output encoding
    snapshot (the actual encoding comes solely from the top-level page `encoding` or is inherited
    from the root). The writer emits `scalingFactor` only when it differs from the root and does
    **not** fill the other overrides; it emits the actual encoding in the top-level `encoding`
    object only when it differs from the root.
  - `dimensions` requires positive `original` and `final` width/height objects and an optional
    positive `preprocessed` pair.
  - `preprocessing` is present only when preprocessing occurred and must contain at least one of
    `maxDimension` (positive integer), `maxDimensionApplied` (boolean; `true` requires
    `maxDimension`) or `smartDownscale` (number in (0, 1)).
  - `encoding` is present only when the actual page encoding differs from the root profile, and is
    a complete snapshot: both `compressionFormat` (0..3) and `quality` (>= 0) are required when the
    object is present.
- **Strict and all-or-nothing:** a v2 marker is strict, requires all pages to be complete, and is
  consistent with the archive entries: when read from an archive, the page count and every
  extension-less `fileName` stem must match the archive's ordered image entries one-for-one. Any
  malformed or partial v2 marker — bad model ids or `modelsUsed`, a missing page field, duplicate
  page file names, a wrong archive page count or stem, a non-UTC timestamp, an incomplete
  `encoding`/`preprocessing` — is **Unreadable**. No page is ever dropped or fabricated.
- **Unknown fields:** unknown fields are tolerated for forward compatibility, but preservation is
  per level. Unknown **root** fields are preserved on a full rewrite — cloned from a valid existing
  marker, including when an existing v2 marker's pages no longer align with a changed archive page
  set as long as the root five profile fields are valid. Unknown **top-level page** fields ride in
  `PageUpscaleMetadata.ExtensionData` (filtered against the known page property names when written)
  and survive a full rewrite. Unknown fields **nested** inside `modelsUsed`, `upscalerConfig`,
  `preprocessing`, `dimensions` or `encoding` are tolerated on read (captured in the marker DTO
  extension data) but are **not** carried through a full rewrite. Unknown JSON is not stored in the
  database rows. Profile-only updates preserve the entire existing marker content, including all
  unknown fields at every level.

### Schema versions and write policy

- A non-integer `schemaVersion` or any integer other than 1 or 2 is **Unreadable** (message names
  the unsupported version). A **future schema version (> 2)** is therefore rejected for page reads.
- **Profile-only updates** (no page set) preserve the exact existing marker version and content:
  when the existing exact `upscaler.json` entry is a JSON object with valid legacy five-field root
  values, only those five root fields are replaced in place; `schemaVersion`, `pages`,
  `modelsUsed`, the threshold, unknown root/page/nested fields survive semantically verbatim. A v1
  marker stays v1; a v2 or future-version marker stays v2/future. Without a valid existing marker,
  the legacy five-field profile JSON is written.
- **Schema 2 is only written for metadata-complete, archive-aligned archives**: a new upscale or
  fully-produced archive where every page has authoritative metadata (contiguous page indices
  0..n-1, complete profile/page fields, resolvable known or custom models) **and** the page list
  aligns one-for-one with the archive's ordered image entries (`ArchivePageEnumerator
  .SelectOrderedImageEntries`): the same page count, order and extension-less `fileName` stem at
  every index. The write replaces the page set wholesale and preserves unknown root fields from a
  valid existing marker (including from a stale v2 marker whose pages no longer align with the
  archive, as long as its root five profile fields are valid).
- **Partial, malformed or non-aligning full writes never produce partial v2.** If a full page-set
  write is incomplete (for example a degraded repair, merge, filter or revert of a legacy v1
  chapter whose old pages lack full metadata) or the pages do not align with the archive's ordered
  image entries (a changed page count, order or extension-less stem):
  - a valid existing v1 marker entry is left **completely untouched** (no delete/create; its
    content is unchanged), while the DB rows are still synced/updated where applicable;
  - otherwise (no valid v1 marker, or the existing marker is a valid v2 marker) the write falls back
    to the legacy profile-only v1 marker — so an incomplete or misaligned rewrite of a v2 chapter
    downgrades to the legacy five-field profile marker, never to partial or invalid v2;
  - a custom model file that cannot be resolved to a valid custom id fails with an error before the
    marker is modified.
- When any write occurs, all exact-named `upscaler.json` entries are deleted and a single marker is
  created. The spool journal's flat per-page JSON shape (`PageUpscaleJsonDto`) is unchanged; it is
  distinct from the marker's nested schema-2 DTOs.

## What execution capture records

For every page the pipeline that ran it records:

- The **actual model** that produced the page — including after a fallback/provider demotion —
  identified by its `UpscaleModel` enum value (1..64) or, for custom/unknown model files, its
  lookup id (>= 1,000,000), plus the base model file name resolved through `modelsUsed`/the lookup.
- The **actual inference dimensions**: decoded original size, the size handed to the engine after
  preprocessing, and the final upscaled size.
- **Grayscale routing** (`isColor` / `isGrayscale`), with the detection threshold recorded once at
  the root from config; schema 2 has no per-page threshold override.
- The **preprocessing decisions** (only when preprocessing occurred): the configured max
  dimension, whether the resize actually applied to this page, and the smart-downscale factor
  applied.
- The profile's **scale factor** for the page (overridden in `upscalerConfig` only when it differs
  from the root; on read, `upscalerConfig.scalingFactor` maps to the page's scale factor).
- A per-page **encoding snapshot**: the actual `CompressionFormat` and `Quality` used for that page,
  emitted in the page's `encoding` object only when it differs from the root profile.
- The **entry identity**: `fileName` is the extension-less relative archive path of the produced
  page (folders and collision suffixes retained); `rawSourceFileName` (the normalized source path
  **with extension**) is emitted whenever it differs from the normalized output entry path (a
  format conversion changing the extension, a renamed stem, a collision suffix, or a different
  folder or relative path) or when the chapter's source extensions are mixed. It is omitted when
  the source path equals the output path and the source extensions are uniform; on read, an absent
  `rawSourceFileName` is completed from the aligned output archive entry.
- An informational **upscaler version** from the process that ran the page
  (`EngineIdentity.BuildVersion()`), the **execution side** (`server` vs `worker`, stamped from the
  path that actually ran the page), and the **UTC timestamp** of completion.

This capture runs on both the local whole-CBZ engine and the streamed worker assembly path.

## Worker protocol and capabilities

- The proto adds an additive `PageUpscaleMetadata` message, carried as **optional field 9** on
  `UploadPageChunk` and sent **only on a page's final chunk** — a truncated upload never commits
  metadata for bytes the server never received.
- The feature is gated by the capability bit **`UpscalingCapabilities.PageUpscaleMetadata = 8`**,
  negotiated on the `CheckConnection` handshake like the other additive bits. The **protocol
  version is unchanged**.
- The spool journal stores the per-page metadata with the committed page (its flat journal shape is
  unchanged), so a **resume or adoption** keeps the journalled metadata for assembly.
- **Metadata-complete streamed runs** (every page has metadata) write the strict schema-2 marker
  into the assembled archive before publishing, and persist the per-page rows after the chapter's
  upscaled mark is committed. **Degraded pages** — a page the worker reported no metadata for, or
  any page when the capability is not negotiated or comes from an old worker — still get degraded
  records in the DB (page index, worker side, completion time, entry names from the manifest; model,
  version, dimensions and encoding unknown/null), but the marker write is the legacy profile-only
  v1 marker, never a partial v2.
- **Old worker / new server:** uploads succeed; missing page metadata degrades as above and the
  assembled archive receives the legacy v1 profile marker.
- **Old server / new worker:** the field is omitted and the upload still succeeds (the legacy wire
  shape is kept).
- The **server is the sole marker and DB writer**; the worker never writes the marker or the rows.
  Every field the worker reports is sanitized, not trusted: an undefined model number or a
  non-positive dimension degrades to "unknown" instead of failing the upload.

## Write-path coverage

| Path | Marker / rows behavior |
|---|---|
| Local whole-CBZ upscale | Full capture per page; metadata-complete archives get the strict schema-2 marker written with the archive; rows persisted after the commit. |
| Streamed server assembly | Same, from the spooled pages' journalled metadata; metadata-complete runs write v2, degraded pages fall back to the legacy v1 profile marker. |
| Local/remote repair | Untouched old pages retain their records; repaired pages get new ones; extra rows for pages no longer present are dropped; rows reindexed. A partial/incomplete rewrite of a legacy v1 chapter leaves its valid v1 marker unchanged (rows still updated); a full metadata-complete rewrite emits schema 2 (preserving unknown root fields), and a complete v2 rewrite stays v2. |
| Chapter merge / extend / rebuild | Reindexed to the merged chapter's `D4` output names; source names and encoding snapshot preserved. A partial/incomplete rewrite leaves a valid legacy v1 marker unchanged; a full metadata-complete write emits schema 2 (preserving unknown root fields), and a complete v2 rewrite stays v2. |
| Revert (restore) | Old merged metadata sliced per restored part; rows reindexed. A partial/incomplete rewrite leaves a valid legacy v1 marker unchanged; a full metadata-complete write emits schema 2 (preserving unknown root fields), and a complete v2 rewrite stays v2. |
| Image filtering | Removed pages dropped; surviving pages remapped. A partial/incomplete rewrite leaves a valid legacy v1 marker unchanged (rows still synced/updated); a full metadata-complete rewrite emits schema 2 (preserving unknown root fields), and a metadata-complete v2 rewrite stays v2. |
| Ingest of an already-upscaled archive | Marker read-only synced into rows **without rewriting the archive**. |
| Integrity transitions | Sync on mark-upscaled / orphan / extension fix; cleared on unmark / invalid delete; deleting a chapter's upscaled archive (the chapter row survives) also clears its rows; moves preserve rows. |
| Splits | Rewrite the original only; the repair remaps the upscaled rows later. |
| CbzConverter | Preserves the marker verbatim (all versions and unknown fields). The extension fix needs no marker remap: schema-2 `fileName` is extension-less (and `rawSourceFileName` belongs to the source archive), so the marker stays unchanged across the entry-extension rewrite. |

Profile-only updates preserve the marker's version and content. Unchanged legacy paths: the legacy
non-journaled upscaled merge addition path keeps its existing marker handling, and a pure extension
rename preserves indices because the natural stem order is unchanged.

## Backfill semantics

A startup hosted service (`ChapterUpscaleMetadataBackfillHostedService`) runs one resumable pass
after migrations — it yields first so a large library never delays startup or the UI:

- Processes every `IsUpscaled` chapter in id order, in **bounded batches**
  (`ChapterUpscaleBackfill:BatchSize`, default 50), **cancellation-aware** and **idempotent**:
  per-chapter state is committed as it goes, so an interrupted or cancelled pass resumes where it
  stopped. The persistence layer detaches per-chapter entities it tracks, so the EF change tracker
  stays bounded across chapters (incremental cost is linear in chapters).
- **Skips chapters with an active task**: `UpscaleTask`/`RepairUpscaleTask` (via `IChapterTask`)
  and every manga referenced by a pending/processing `MergeMangaTask`. (File-only merge journals
  are *not* scanned — a limitation; see below.)
- For each remaining chapter: a **missing or changed archive fingerprint** triggers a read-only
  marker read (`IChapterUpscaleSyncService`):
  - **Schema-2 marker** → rows replaced exactly from its aligned pages; status `Synced`. The strict
    reader already validated the marker and its one-for-one alignment with the archive's ordered
    image entries, so a mismatched, malformed or partial v2 marker is never silently truncated.
  - **Legacy v1 marker without `pages`** → one row per image entry enumerated from the archive
    (natural order, **no decoding**): `ScaleFactor` taken from the root `scalingFactor` when it is
    a valid 1..4, else `Unknown`; entry names filled in; dims/model/encoding/version/side/timestamp
    left unknown/null; status `LegacyMarker`. An archive that cannot be enumerated here becomes
    `Unreadable` (the row set is defined by the archive's entries) instead of a guessed empty set.
    The backfill is read-only and never retroactively rewrites the legacy marker.
  - **Readable archive without a marker** → rows cleared; status `NoMarker`.
  - **Unreadable/corrupt/missing archive, or a strict v2 mismatch** → existing rows left untouched;
    status `Unreadable` with an incremented failure count and message; retries back off
    exponentially (1, 2, 4, 8, 16, 30, 60 minutes, capped).
  - **Archive changed between the fingerprint capture and the read** (`Stale`) → **no DB change**;
    the caller retries against the new content.
- A chapter whose stored fingerprint matches the file and whose status is settled (`Synced`,
  `LegacyMarker`, `NoMarker`, or `Unreadable` still inside its backoff window) is **skipped
  without reopening the archive** — there is no recurring full marker scan of healthy chapters.
- Concurrent chapter deletion is cascade-safe (the sync service checks the chapter exists; a
  deleted chapter is a no-op, `ChapterNotFound`).
- The normal write flows set the sync state to `Synced` with the archive's fingerprint in the same
  atomic step as their rows, so the backfill skips chapters they just wrote.

## Limitations

- **Legacy archives recover only what the marker contains**: a legacy v1 marker yields rows with
  `Unknown` dims/model/encoding/version/side/timestamp (only the root scale factor and entry names
  are recovered); a no-marker archive yields no rows at all. Reads and backfill never retroactively
  rewrite or upgrade the v1 marker; only a later full metadata-complete, archive-aligned rewrite
  emits schema 2 (preserving unknown root fields).
- **Old workers degrade**: pages without metadata get degraded records and the archive receives the
  legacy v1 profile-only marker, not a partial schema-2 marker.
- **Old servers ignore the metadata**; uploads still succeed.
- **Future schema versions (> 2) are unsupported for page reads** (Unreadable); profile-only updates
  still preserve the existing content and version.
- **The database rows have no JSON and no unknown per-page fields**: only the typed columns (model
  identity through the enum/lookup) are mirrored. Unknown fields live only in the archive marker:
  root and top-level page fields survive full rewrites (the latter via the in-memory
  `PageUpscaleMetadata.ExtensionData`), while unknown nested fields in `modelsUsed`,
  `upscalerConfig`, `preprocessing`, `dimensions` or `encoding` are tolerated on read only and are
  not carried through a full rewrite.
- New fields/types are marked `Unknown` for data captured before they existed — there is no
  retroactive reconstruction beyond the legacy-marker enumeration above.
- Repair and inference follow-up work will consume the page entry identity (`fileName` /
  `rawSourceFileName`) for targeted replacement; until then they are recorded but not yet acted on.
- The legacy non-journaled upscaled merge addition path is unchanged, and **file-only merge
  journals are not scanned by the backfill**: the backfill's active-task skip and its chapter
  enumeration come from database tasks and chapter rows only, so merge state that exists solely in
  a journal file gets no special handling from the backfill.
- The marker schema is documented in [`upscaler.schema.json`](upscaler.schema.json); the reader
  validates v1/v2 strictly and tolerates unknown fields rather than rejecting them. Unknown root
  fields and unknown top-level page fields survive full rewrites; unknown nested fields are
  tolerated on read but not carried through a full rewrite (profile-only updates preserve the
  entire existing marker content).
