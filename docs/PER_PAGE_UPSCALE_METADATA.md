# Per-Page Upscale Metadata

Every upscaled page of a chapter carries durable metadata: which model produced it (and from which
file), the real inference dimensions, the preprocessing decisions taken for it, the side and the
time that produced it, and the encoding snapshot used for the page. This document describes the two
storage locations, the marker schema, the worker protocol extension, the write-path coverage and
the startup backfill. The JSON Schema for the marker is [`upscaler.schema.json`](upscaler.schema.json).

## Two storage locations, one source of truth

| Location | Shape | Role |
|---|---|---|
| Embedded `upscaler.json` marker inside the upscaled CBZ | One document per archive; `pages` array of per-page records | **Source of truth** for what the file contains. Portable: travels with the archive. |
| `ChapterPageUpscales` rows (plus the `UpscaleModelFiles` lookup and the `ChapterUpscaleSyncStates` backfill state) | One row per page position of a chapter | **Queryable mirror** of the marker, synchronized by the write flows and by the startup backfill. |

The relationship is strictly one-directional: write flows write both locations atomically *after*
the archive commit, and the database never implies a different marker than the one in the archive.
If the two ever diverge (an archive swapped or repaired out-of-band), the archive/marker wins and
the next sync pass rebuilds the rows from it.

## Tables and entities

- **`ChapterPageUpscales`** (`ChapterPageUpscale`): composite primary key `(ChapterId, PageIndex)`,
  one row per page position; the `ChapterId` foreign key cascades on chapter delete. All columns
  beyond the key are nullable — DB `NULL` is the canonical "unknown". There is **no per-row model
  file name string**; file names live in the lookup table below.
- **`UpscaleModelFiles`** (`UpscaleModelFile`): normalized model file names, shared across all
  chapters. `Id` plus `FileName` (required, max 255 characters, unique index). Every captured page
  with a known file name — including known shipped models — gets a row; lookup rows are shared,
  referenced through the nullable `ModelFileId` foreign key with `DeleteBehavior.Restrict`, and are
  **never cascade-deleted with chapters** (a model file name outlives every chapter that
  referenced it). Names longer than 255 characters are ignored, not truncated. A unique-index race
  between concurrent writers is retried by reusing the winner's row.
- **`ChapterUpscaleSyncStates`** (`ChapterUpscaleSyncState`): one row per chapter
  (`ChapterId` primary key, cascades on chapter delete). Records the archive fingerprint the state
  was read from (`ArchiveLength`, `ArchiveLastWriteUtc` in UTC, compared at microsecond precision
  because PostgreSQL truncates sub-microsecond ticks), the `Status`, the `LastAttemptUtc`, and the
  `FailureCount` / `LastFailureMessage` of repeated unreadable attempts (messages truncated to
  1000 characters).

`ChapterUpscaleSyncStatus`: `Unknown = 0`, `Synced = 1`, `LegacyMarker = 2`, `NoMarker = 3`,
`Unreadable = 4`.

## Adjacent state: legacy color-route repair

The one-time legacy color-route repair keeps its own durable state next to these tables —
`ChapterLegacyColorRepairStates` (one row per chapter) and `ChapterLegacyColorRepairPages`
(one row per analyzed page, keyed by the page's zero-based position), both cascade-deleted
with the chapter and added by the `AddLegacyColorRoutingRepairState` migration on both
providers. They record the analysis/repair outcomes for chapters whose color routing was
never captured, and the repair's merge consumes the entry names and row machinery documented
here. See [Legacy Color-Route Repair](LEGACY_COLOR_ROUTING_REPAIR.md).

## Enum storage and sparsity

Every enum variant carries an explicit numeric value and the numbering is frozen — **never renumber
or insert**, because stored markers and rows reference these numbers. `Unknown = 0` in C# and JSON
for the per-page enums.

- **`Model`** (`UpscaleModel`), **`ExecutionSide`** (`UpscaleExecutionSide`: 0 Unknown, 1 Server,
  2 Worker) and **`ScaleFactor`** (0 Unknown, 1..4 = 1x..4x) store their `Unknown`/undefined value
  as DB `NULL`, **never as 0**, via EF converters in `ApplicationDbContext`; DB `NULL` (and an
  undefined stored number) reads back as `null` → `Unknown` without throwing.
- **`CompressionFormat`** is the one per-page enum **without an `Unknown` member**: `Avif = 0` is a
  defined value and is stored as 0, never confused with "unknown". Only DB `NULL` (or an undefined
  number outside 0..3) means unknown.
- **`ChapterUpscaleSyncStatus`** is the opposite case: `Unknown = 0` is a meaningful stored status,
  persisted as a non-null int (never `NULL`).
- The JSON marker always writes **numeric** enums. Its tolerant converters map unknown numeric
  values, numeric strings and member-name spellings to `Unknown`/`null` without throwing (see
  `UpscalerMarkerJson.cs`). The marker always includes `modelFileName` for every page (null when
  not provided), while the DB stores file names only through the `UpscaleModelFiles` lookup.

## Marker schema and backward compatibility

The marker is the exact zip entry `upscaler.json` (compared case-sensitively; duplicate entries
make the archive unreadable). Root rules (strict validator, `UpscalerJsonHandlingService`):

- The **legacy five fields are required**: `name` (non-blank string), `upscalerMethod` (defined
  numeric or string enum spelling), `scalingFactor` (integer >= 1), `compressionFormat` (defined
  numeric 0..3 or string spelling), `quality` (integer >= 0). A legacy marker carrying exactly
  these remains valid forever.
- `schemaVersion`: integer or null; **absent = legacy marker**. Current full per-page writes stamp
  `2`. Any integer — including a future version's number — is accepted on read and preserved, never
  rejected.
- `pages`: a JSON array; **absent** on legacy markers — a present-but-null `pages` is an error
  like any other non-array, so only absence means legacy. A non-array value makes the marker
  **unreadable**.
- **Unknown root and page fields are preserved** (`JsonExtensionData`), so a read/write round-trip
  never drops fields this build does not know. Page fields additionally ride the shared
  `PageUpscaleMetadata` record's extension-data carrier, so they survive a round-trip through the
  spool journal, a merged marker or a repair work archive as well.

Page-entry policy in `PageUpscaleListJsonConverter`:

- An entry that fails to parse, or lacks a valid non-negative integer `pageIndex`, is **dropped** —
  a malformed page never makes the marker unreadable.
- A repeated `pageIndex` keeps its **first** valid occurrence; surviving entries are **sorted** by
  `pageIndex`.
- A **profile-only** update (no page set) reads the marker, merges and rewrites it, preserving
  `pages`, `schemaVersion` and unknown root/page fields. A **full page-set** write replaces the
  `pages` array wholesale (duplicate page indexes drop keeping the first, sorted) and preserves
  unknown root fields.

Old readers ignore the new fields (the legacy five still validate); new readers accept legacy
markers. The full schema, including every page field's tolerant read spellings, is
[`upscaler.schema.json`](upscaler.schema.json).

## What execution capture records

For every page the pipeline that ran it records:

- The **actual model** that produced the page — including after a fallback/provider demotion — and
  the **base name of the model file** that ran (`modelFileName`, included for known models too, for
  forward readability).
- The **actual inference dimensions**: decoded original size, the size handed to the engine after
  preprocessing, and the final upscaled size.
- **Grayscale routing** (`isGrayscale`) and the **preprocessing decisions**: the configured max
  dimension, whether one was selected, whether the resize actually applied to this page, and the
  smart-downscale factor applied.
- The profile's **scale factor** for the page.
- A per-page **encoding snapshot**: the `CompressionFormat` and `Quality` of the profile actually
  used for that page.
- The **pairing names**: `sourceEntryName` / `outputEntryName` — the normalized relative archive
  entry names of the source and produced pages, carrying format-conversion renames and collision
  suffixes (`pageIndex` remains the ordering key).
- An informational **upscaler version** from the process that ran the page
  (`EngineIdentity.BuildVersion()`), the **execution side** (`Server` vs `Worker`, stamped from the
  path that actually ran the page), and the **UTC timestamp** of completion.

This capture runs on both the local whole-CBZ engine and the streamed worker assembly path.

## Worker protocol and capabilities

- The proto adds an additive `PageUpscaleMetadata` message, carried as **optional field 9** on
  `UploadPageChunk` and sent **only on a page's final chunk** — a truncated upload never commits
  metadata for bytes the server never received.
- The feature is gated by the capability bit **`UpscalingCapabilities.PageUpscaleMetadata = 8`**,
  negotiated on the `CheckConnection` handshake like the other additive bits. The **protocol
  version is unchanged**.
- The spool journal stores the per-page metadata with the committed page, so a **resume or
  adoption** still writes the full marker.
- **Old worker / new server:** a page reported without metadata gets a degraded record
  (`ExecutionSide = Worker`, the server's completion time, entry names from the manifest; model,
  version, dimensions and encoding unknown/null).
- **Old server / new worker:** the field is omitted and the upload still succeeds (the legacy wire
  shape is kept).
- The **server is the sole marker and DB writer**; the worker never writes the marker or the rows.
  Every field the worker reports is sanitized, not trusted: an undefined model number or a
  non-positive dimension degrades to "unknown" instead of failing the upload.

## Write-path coverage

| Path | Marker / rows behavior |
|---|---|
| Local whole-CBZ upscale | Full capture per page; marker written with the archive, rows persisted after the commit. |
| Streamed server assembly | Same, from the spooled pages' journalled metadata. |
| Local/remote repair | Untouched old pages retain their records; repaired pages get new ones; extra rows for pages no longer present are dropped; rows reindexed. |
| Chapter merge / extend / rebuild | Reindexed to the merged chapter's `D4` output names; source names and encoding snapshot preserved. |
| Revert (restore) | Old merged metadata sliced per restored part; rows reindexed. |
| Image filtering | Removed pages dropped; surviving pages remapped; a legacy marker upgraded to a full write. |
| Ingest of an already-upscaled archive | Marker synced into rows **without rewriting the archive**. |
| Integrity transitions | Sync on mark-upscaled / orphan / extension fix; cleared on unmark / invalid delete; deleting a chapter's upscaled archive (the chapter row survives) also clears its rows; moves preserve rows. |
| Splits | Rewrite the original only; the repair remaps the upscaled rows later. |
| CbzConverter | Preserves the marker; the extension fix remaps a schema-2 marker's page entry names to follow the entry renames it makes (a legacy, missing or unreadable marker, and names no entry was renamed for, stay verbatim). |

Unchanged legacy paths: the legacy non-journaled upscaled merge addition path keeps its existing
marker handling, and a pure extension rename preserves indices because the natural stem order is
unchanged.

## Backfill semantics

A startup hosted service (`ChapterUpscaleMetadataBackfillHostedService`) runs one resumable pass
after migrations — it yields first so a large library never delays startup or the UI:

- Processes every `IsUpscaled` chapter in id order, in **bounded batches**
  (`ChapterUpscaleBackfill:BatchSize`, default 50), **cancellation-aware** and **idempotent**:
  per-chapter state is committed as it goes, so an interrupted or cancelled pass resumes where it
  stopped.
- **Skips chapters with an active task**: `UpscaleTask`/`RepairUpscaleTask` (via `IChapterTask`)
  and every manga referenced by a pending/processing `MergeMangaTask`. (File-only merge journals
  are *not* scanned — a limitation; see below.)
- For each remaining chapter: a **missing or changed archive fingerprint** triggers a read-only
  marker read (`IChapterUpscaleSyncService`):
  - **Marker with pages** → rows replaced exactly after the records are **reconciled against the
    archive's image entries** (natural order, **no decoding**): every record whose `pageIndex` is
    within the entry count gets its `outputEntryName` refreshed to the archive's actual entry name
    — the archive is the authority on what it carries, so a stale marker output name (e.g. after a
    failed filter rewrite) cannot survive the sync — and a record whose `pageIndex` is beyond the
    entry count describes a page the archive no longer carries: it is **dropped** (counted and
    logged) instead of being resurrected. The `sourceEntryName` keeps the marker's value when
    present (the upscaled archive attests the output, not the source); a missing one is completed
    best-effort with the same entry name. When the archive cannot be enumerated at all, the marker
    records stand as they are — the sync stays tolerant and never fails on the enumeration itself.
    Status `Synced`.
  - **Legacy marker without `pages`** → one row per image entry enumerated from the archive
    (natural order, **no decoding**): `ScaleFactor` taken from the root `scalingFactor` when it is
    a valid 1..4, else `Unknown`; entry names filled in; dims/model/encoding/version/side/timestamp
    left unknown/null; status `LegacyMarker`. An archive that cannot be enumerated here becomes
    `Unreadable` (the row set is defined by the archive's entries) instead of a guessed empty set.
  - **Readable archive without a marker** → rows cleared; status `NoMarker`.
  - **Unreadable/corrupt/missing archive** → existing rows left untouched; status `Unreadable`
    with an incremented failure count and message; retries back off exponentially
    (1, 2, 4, 8, 16, 30, 60 minutes, capped).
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

- **Legacy archives recover only what the marker contains**: a legacy marker yields rows with
  `Unknown` dims/model/encoding/version/side/timestamp; a no-marker archive yields no rows at all.
- **Old workers degrade**: pages without the capability get degraded records (see above).
- **Old servers ignore the metadata**; uploads still succeed.
- New fields/types are marked `Unknown` for data captured before they existed — there is no
  retroactive reconstruction beyond the legacy-marker enumeration above.
- The legacy color-route repair consumes `sourceEntryName`/`outputEntryName` for targeted
  replacement (forced pages are keyed by entry name); see
  [Legacy Color-Route Repair](LEGACY_COLOR_ROUTING_REPAIR.md). Other repair and inference
  follow-up work has not yet acted on them.
- The legacy non-journaled upscaled merge addition path is unchanged, and **file-only merge
  journals are not scanned by the backfill**: the backfill's active-task skip and its chapter
  enumeration come from database tasks and chapter rows only, so merge state that exists solely in
  a journal file gets no special handling from the backfill.
- The marker schema is documented in [`upscaler.schema.json`](upscaler.schema.json); readers treat
  it descriptively and tolerate more than the schema's written shapes (numeric enums, tolerant
  spellings, preserved unknown fields).
