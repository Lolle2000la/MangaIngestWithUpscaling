# Library Index, Scan & Gate Architecture

Status of the library-index/scan simplification line (Phase 1–4a). Every claim below is pinned by
code or tests in this repository; residuals are listed at the end.

## Path resolution: build-scoped memoization

`PhysicalPathResolver` resolves symlinks in every path component. The context-scoped overloads
(`TryResolvePhysicalPath(path, context, ...)`, `GetGateKeys(path, context)`) memoize resolved
directory prefixes in a `PathResolutionContext` created per operation: a build over many entries
in the same directories costs **O(distinct directories + entries)** filesystem probes instead of
O(entries × depth). Failed resolutions are cached fail-closed. Contexts are never shared across
operations unless a caller passes one explicitly, and there is no static/global context cache —
an architecture guard (`LibraryIndexAndGateArchitectureGuardTests`) fails on a static
`ConcurrentDictionary`/`PathResolutionContext` field and pins that two instances memoize
independently. The live diagnostics (`ComponentProbeCount`, `DirectoryResolutionCount`) prove the
bound in tests; the dead process-global counters from Phase 1 were removed.

Test observability uses an `AsyncLocal` probe scope (`BeginGateKeyResolutionProbe`): every
`GetGateKeys` invocation records once into the current scope, so tests pin exact probe counts per
operation without racing concurrent flows through shared state.

## OriginalArchiveIndex: immutable snapshot + stamp

`OriginalArchiveIndex` is an immutable library-wide conflict index carrying a
`LibraryMutationStamp` (per-gate-key versions captured at load). Key operations:

- **`Clone()`** — O(1) sharing copy: entry storage (or composite children), stamp, counters and
  materialized entries are shared; staleness is copied but never resurrected. Boundary
  invalidation of the clone never poisons the stored snapshot.
- **`Combine(first, second)`** — O(1) composite: validates both children fail-closed (complete,
  non-stale, versioned, root-covering, no conflicting shared-key versions), then serves their
  entries lazily as a deduplicated union. `Entries` materializes on demand; every evaluation walks
  the children in order. No path resolutions or index building at combine time.
- **Delta helpers** — `TryReplaceChapterEntries`, `TryAddChapterPaths`, `TryMoveChapterPath`,
  `TryRemoveChapterPath` apply O(changed chapter) updates without rebuilding the whole index;
  they refuse (null) on stale snapshots, missing metadata or unresolvable paths.
- **Restamp** — `WithStamp` / `RefreshMutationVersionBaseline` produce sharing copies with a fresh
  stamp after a published mutation, so an under-gate snapshot stays current without re-indexing.
- **`WithEntries`** — full rebuild from an explicit entry list. Kept only where no delta or
  composite has identical semantics (see Residuals).

## LibraryIndexWorkspace: operation-scoped slot reuse

`LibraryIndexWorkspace` is an operation-scoped, explicitly passed holder of validated snapshots —
one slot per library/role key, no ambient/static state. `GetOrLoadAsync` reuses a stored snapshot
only after it validates as complete, non-stale, version-current and root-covering under the held
gate; otherwise it reloads fresh (fail-closed) and hands the slot out as an O(1) `Clone`.
`SettleAsync` verifies under one short held validation batch that the only version advance since
capture is the expected publication (exactly +1 per expected gate key, unchanged elsewhere),
refreshes the baseline and folds in O(changed chapter) deltas; any deviation drops the slot.

Migrated hot flows (full index loads reduced to one per library per operation on the non-upscaled
paths, pinned by load-count tests); exceptions below:

- **MangaLibraryMover** chapter moves: slots seeded from validated preflight snapshots; after each
  committed move both slots settle under one validation batch over the union of both libraries'
  configured roots.
- **MangaMerger** hot per-chapter flows: source/target slots seeded from pre-transaction
  entry lists; directory creation, metadata rewrite and committed moves settle the affected slots
  against the merge commit's single publication — load-count tests pin one full load per library
  across non-upscaled multi-chapter merges. After an upscaled-title application
  (`ApplyMangaTitleToUpscaledAsync`) publishes new versions the workspace slots are stale and the
  next chapter acquisition drops/reloads fail-closed; full loader reuse on upscaled-chapter
  merges is deferred.
- **UpscaledChapterFileHelper**: pre-boundary clone swap replaces the `WithEntries(Entries)`
  rebuild after a verified duplicate delete; `ResolveMutationIndexAsync` skips the fresh load when
  the supplied protected snapshot already validates under the held batch.
- **Rename/Apply title**: the rename preflight hands its validated snapshot to
  `ApplyMangaTitleToUpscaledAsync`, which skips the cross-library source reload/`Combine` when the
  supplied index already covers the source roots. The upscaled move session still receives and
  invokes a fresh loader under its gate (`MangaMetadataChanger` → `UpscaledChapterFileHelper`), so
  full loader reuse for that session is deferred.
- **Repair**: repair flows reuse their pre-flight protected-original index for the merge session
  instead of a second full load (re-validate under the gate; reload fresh if the supplied snapshot
  no longer validates).
- **Merge/revert**: revert drops/appends chapter entries through delta helpers; low-risk restamp
  sites try `RefreshMutationVersionBaseline` first and fall back to the unchanged `FromEntries`
  rebuild.

## Integrity scan: shared directory index, probe-free journal cache, single-open inspection

- **Shared per-root `LibraryDirectoryIndex`**: one enumeration per root backs both the scan-side
  filename search and the mutation commit epoch, with unified move/delete/create delta semantics.
  The legacy duplicate epoch-side filename state is gone; a guard test pins the single map.
- **Probe-free journal cache**: `LibraryScanCache` resolves each root's gate keys once per scan and
  reuses the cached journal enumeration only while the root's published mutation version is
  unchanged. No journal lookup re-probes gate keys (`GetMutationVersions` is absent from the scan
  cache and the orphan-scan journal path — guard-tested).
- **Single-open inspection**: `LibraryArchiveInspector` answers the healthy integrity questions
  (extension preflight, page-set comparison, ComicInfo) from one archive open. A healthy chapter
  costs two opens (one original, one upscaled) instead of four; `LibraryIntegrityCheckerTests`
  pins the budget.
- **Bounded recognition parallelism**: `ChapterInIngestRecognitionService` defaults to
  `min(CPU count, 8)` and accepts a configurable degree of parallelism via its constructor.

## Phase 4a: gate hold times and staging

- **Split**: `SplitApplicationService` publishes the mutation version right after the archive
  commit while the library gate is still held, then releases the replacement, chapter gate/permit
  and library session *before* enqueuing the repair task and calling `OnSplitsAppliedAsync`, so a
  slow queue or coordinator can no longer hold the library gate. Session disposal remains the
  publication fallback for failures before the commit.
- **Image filter**: all matched images per archive are removed through batch helpers — one
  scratch copy, ZIP rewrite and atomic publish per archive instead of one per image. Scope
  validation before/after the chapter gate, per-name logs and `FilteredCount` counting are
  preserved. With no matched images (`imagesToRemove` empty) the flow returns before any
  gate/batch; with matches the batch is marked before removal as before, so a concurrent-vanish
  race still follows the existing publication semantics.
- **Metadata staging (owned batch)**: when `EnsureSeriesMetadataAsync` owns the library batch, the
  read/diff and the sibling-copy/ZIP staging run under the chapter path gate only; the batch is
  then acquired for a short revalidate/publish/readback window. Staged publishes are guarded by a
  pre-publish fingerprint recheck that fails closed if the target changed; cancellation reclaims
  the temp without touching the target or the version. Held-batch callers keep the inline
  behavior. The library gate → chapter gate → permit lock order is preserved (staging holds only
  the chapter gate; publication holds library → chapter → permit).

## Invariants preserved

- Fail-closed stamp/root coverage everywhere: an unversioned, stale, incomplete or uncovered
  snapshot refuses mutation; workspace slots drop instead of serving unvalidated snapshots.
- Lock order library gate → chapter path gate → permit, unchanged by staging and gate splits.
- Version publication per batch/journal/merge/recovery unchanged: one publication per committed
  mutation, settlement verifies exactly that advance.
- Bounds: O(distinct directories + entries) probes per build, O(1) clone/combine, O(changed
  chapter) deltas, one full index load per library per operation on the migrated non-upscaled
  paths, bounded recognition parallelism. Guard tests pin the architecture invariants; load-count
  and open-count tests pin the runtime budgets.

## Residuals / deferred

- **Merge/revert packing still runs under the gate**: staging (946f4dac) covers owned-batch
  metadata rewrites only; chapter-part packing itself is not staged.
- **IngestProcessor placement, repair and split private staging deferred**: those flows keep their
  existing under-gate behavior; only the owned-batch metadata path stages.
- **MangaMerger metadata-ensure publication observability**: settlement is implemented (b0a93e27:
  a metadata rewrite settles the source root — and the target slot for a same-library merge —
  under one validation batch; a failed ensure settles with no expected publication; deviation
  fails closed and logs a warning). Deeper publication-level observability beyond the settle
  warning was not added.
- **ChapterMerge per-delete/classic reloads**: `ChapterProcessingService` move-validation paths
  still use the classic full `LoadOriginalIndex`; per-delete index refresh unification is deferred.
- **Duplicate original-index views (scan-cached vs epoch) unification deferred**: the filename
  maps are unified, but the scan-cached index and the epoch's own view are not one instance.
- **Integrity chapter batch row loading deferred**: chapter rows are still loaded per chapter
  rather than batched for the commit protocol.
- **Sampled fingerprint, not full-file**: the staged-publish recheck hashes head+tail (≤ 8 KiB)
  plus length and timestamps; a same-length, same-timestamp mid-file change could slip through.
- **Legacy `WithEntries` fallbacks remain** where no delta/composite has identical semantics:
  the MangaLibraryMover rollback loader concat (reloaded entries + entries moved so far), the
  MangaMerger same-library seed and fresh-snapshot loader (explicit entry-list rebuilds), the
  revert service's delta-refusal fallbacks, and the recovery guard's chapter-wide removal filter.
- **PG/CI notes**: guard tests are provider-independent (pure source reads); the dual-provider
  passes (SQLite + PostgreSQL via Testcontainers) run in CI — a change passing locally on SQLite
  can still fail the PostgreSQL passes.
