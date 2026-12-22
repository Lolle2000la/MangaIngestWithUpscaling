# Library Index, Scan & Gate Architecture

Status of the library-index/scan simplification line (Phase 1–4a plus the deferred-consolidation
waves: unified scan/epoch views, batched integrity snapshots, delta-based `WithEntries` retirement,
staged split/repair/merge/revert/metadata packing, and operation-workspace reuse across upscaled
merge, rename/title apply, image-filter and ingest-sweep flows). Claims are pinned by code or tests.

## Path resolution: build-scoped memoization

`PhysicalPathResolver` resolves symlinks in every path component. The context-scoped overloads
(`TryResolvePhysicalPath(path, context, ...)`, `GetGateKeys(path, context)`) memoize resolved
directory prefixes in a `PathResolutionContext` created per operation: a build over many entries
in the same directories costs **O(distinct directories + entries)** filesystem probes instead of
O(entries × depth). Failed resolutions are cached fail-closed. Contexts are never shared across
operations unless a caller passes one explicitly, and there is no static/global context cache —
a guard (`LibraryIndexAndGateArchitectureGuardTests`) fails on a static
`ConcurrentDictionary`/`PathResolutionContext` field and pins per-instance memoization. The live
diagnostics (`ComponentProbeCount`, `DirectoryResolutionCount`) prove the bound in tests.

Test observability uses an `AsyncLocal` probe scope (`BeginGateKeyResolutionProbe`) recording once
per `GetGateKeys` invocation, so tests pin exact probe counts without racing shared state.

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
- **`WithEntries`** — full rebuild from an explicit entry list; production call sites are pinned
  to an exact allowlist by `LibraryIndexAndGateArchitectureGuardTests` (3 calls): `MangaMerger.cs`
  (2) is the intentional structural seed (same-library union of two growing entry lists) and the
  fresh-snapshot loader (committed post-move list replacing the DB-derived set wholesale), both
  once per operation; `LibraryScanCache.cs` (1) is the intentional epoch-load whole-set physical
  path re-resolution (cached baseline re-resolved under the held epoch load, **no DB re-query**)
  because no per-chapter delta can re-resolve every physical identity (symlink-alias safety). Any
  new call site fails the guard until justified in the code comment and here.

## LibraryIndexWorkspace: operation-scoped slot reuse

`LibraryIndexWorkspace` is an operation-scoped, explicitly passed holder of validated snapshots —
one slot per library/role key, no ambient/static state. `GetOrLoadAsync` reuses a stored snapshot
only after it validates as complete, non-stale, version-current and root-covering under the held
gate; otherwise it reloads fresh (fail-closed) and hands the slot out as an O(1) `Clone`.
`SettleAsync` verifies under one short held validation batch that the only version advance since
capture is the expected publication (exactly +1 per expected gate key, unchanged elsewhere),
refreshes the baseline and folds in O(changed chapter) deltas; any deviation drops the slot.

Migrated hot flows (each load-count pinned; full index loads reduced to one per library per
operation):

- **MangaLibraryMover**: slots seeded from validated preflight snapshots; committed moves settle
  both slots under one batch over the union of both libraries' configured roots.
- **MangaMerger** (non-upscaled per-chapter and upscaled title paths): source/target slots seeded
  from pre-transaction entry lists; directory creation, metadata rewrite and committed moves
  settle against the merge commit's single publication. The upscaled path
  (`ApplyUpscaledTitleInWorkspaceAsync`) builds the protected-original snapshot from the
  workspace — an O(1) `Combine` of both slots for cross-library merges, preserving the source
  library roots without reloading either — holds one batch for the involved libraries' configured
  roots while `ApplyMangaTitleToUpscaledAsync` runs, publishes that batch's single version
  explicitly, then settles both slots against it (empty delta; only the upscaled archive moved;
  any deviation fails closed and drops the slot).
- **Title apply / `UpscaledChapterFileHelper` supplied-snapshot reuse**: `ApplyMangaTitleToUpscaledAsync`
  accepts the caller's held library batch (forwards it instead of acquiring a fresh one; marks the
  batch after the row save so the caller's single publication covers it) and reuses a validated
  supplied snapshot. `UpscaledChapterFileHelper.BuildReusingFreshLoader` wraps the fresh loader so
  a supplied protected snapshot that still validates under the held gate is reused (zero DB
  loads); stale/incomplete/uncovered snapshots fall through to the fresh loader (fail-closed).
  `ResolveMutationIndexAsync` also skips its fresh load when the supplied snapshot validates.
- **Rename task opt-in**: `RenameUpscaledChaptersSeriesTask` passes
  `LibraryMutationSession.TryAcquireAsync(reuseValidatedSnapshot: true)`, so its pre-flight
  snapshot that validates under the held gate is reused without invoking the loader; a stale,
  incomplete, unversioned or uncovered snapshot still reloads through the supplied loader. The
  opt-in is per call (other callers default to always invoking their loader, see Residuals).
- **Image-filter batch**: `ApplyImageFiltersTask` shares one operation-scoped
  `LibraryIndexWorkspace` + slot across the batch; each chapter still owns its own batch, mark and
  single version publication, reuses the settled snapshot under its held gate and settles the
  workspace against that exact +1 publication. Worker concurrency is bounded (`min(CPU, 8)`); the
  full library index loads once per batch.
- **Ingest sweep**: `IngestProcessor.ProcessAsync` creates one explicitly-passed workspace per
  sweep; every configured-root session routes through a wrapper whose acquisition reuses the
  settled snapshot under the held gate (fresh loader when empty or stale) and whose disposal
  publishes the marked version while the gate is still held, then settles against that exact +1
  publication. The shared snapshot covers the steps within a work unit (placement, source prep,
  upscaled staging, duplicate cleanup, pageless rejection, directory ensure, recovery moves), but
  it is not one load for the whole sweep: the slot is dropped after each committed per-series
  (work-unit) chapter-graph save (`IngestProcessor.cs:1635`), so subsequent series/work units and
  the post-loop empty-directory cleanup (`IngestProcessor.cs:1703`) load through the fresh loader
  instead of the pre-save snapshot. An unexpected version advance or failed settlement drops the
  slot and the next acquisition reloads fail-closed.
- **Repair**: repair flows reuse their pre-flight protected-original index for the merge session
  instead of a second full load (re-validate under the gate; reload fresh when stale).
- **Merge/revert**: revert drops/appends chapter entries through delta helpers only — the retired
  `WithEntries` fallbacks (replaced-chapter removal, pending-part visibility, reload-with-pending)
  throw before any destructive write. The recovery guard drops restored rows' chapters with
  per-chapter `TryReplaceChapterEntries` deltas (refusal fails closed); `MangaLibraryMover` folds
  moved targets with `TryAddChapterPaths`. Low-risk restamp sites try
  `RefreshMutationVersionBaseline` first.

## Integrity scan: shared directory index, probe-free journal cache, single-open inspection

- **Shared per-root `LibraryDirectoryIndex`**: one enumeration per root backs both the scan-side
  filename search and the mutation commit epoch, with unified move/delete/create delta semantics
  (the legacy duplicate epoch-side filename state is gone; guard-pinned).
- **Shared root-map dirty-state preservation**: an epoch reload or poison calls `Invalidate()` on a
  cache-backed shared root map instead of resetting it, so dirty state recorded by an unguarded
  write is preserved fail-closed across an epoch boundary; only a transient cache-less epoch resets
  its private index. `LibraryScanCacheEpochViewTests` pins poison/reload keeping dirty state and
  build counts.
- **Epoch derives from `CachedOriginalArchiveIndex`**: the mutation commit epoch derives its
  original-archive view from the scan cache's `CachedOriginalArchiveIndex` instead of building a
  second index per library scan — one database build per library backs both views
  (`LibraryScanCacheEpochViewTests` pins one index build per scan). The epoch reuses the cached
  baseline when it validates under the held gate, loads it through the scan-cached library graph
  when it is first built, and re-resolves the baseline's entry paths against the current
  filesystem under the held epoch load (the one intentional `WithEntries` call — no DB re-query)
  so a filesystem change that did not advance the mutation version cannot leave guards on stale
  physical identities. The cached library graph, per-series titles and candidate-ownership title
  snapshots are stamped with the mutation versions they were built under; whenever a cached
  baseline is rejected because the mutation version advanced — or a populated source cache's
  captured versions no longer match, including before the first baseline exists — the load drops
  those three source caches and rebuilds the index from a fresh direct graph/title query (no
  preloaded graph, stamp captured before the graph query) so pre-mutation canonical titles can
  never be stamped current; same-data reuse keeps the cached graph. The cached baseline is
  invalidated only on a real load failure or version/coverage mismatch, never when the epoch
  loads the same data.
- **Probe-free journal cache**: `LibraryScanCache` resolves each root's gate keys once per scan and
  reuses the cached journal enumeration only while the root's published mutation version is
  unchanged. No journal lookup re-probes gate keys (`GetMutationVersions` is absent from the scan
  cache and orphan-scan journal path — guard-tested).
- **Single-open inspection + shared parsing**: `LibraryArchiveInspector` answers the healthy
  integrity questions (extension preflight, page-set comparison, ComicInfo) from one archive open
  — a healthy chapter costs two opens instead of four; tests pin the budget and a guard pins the
  single `OpenReadAsync`. Its page predicate and ComicInfo parse are the shared
  `MetadataHandlingService` helpers (`IsChapterPageEntry`, `ReadComicInfoMetadata`), so integrity
  and metadata readers cannot drift apart (`LibraryArchiveInspectorTests` pins the parity).
- **Batched chapter snapshots + row-validation refusal**: both integrity scan entry points
  preload the chapter graph as immutable `AsNoTracking` snapshots in bounded 128-id batches
  instead of a tracked load per chapter. Each parallel worker keeps its own fresh context, used
  only for its own queries and validated writes; before persisting a row mutation the worker
  re-loads the row fresh (detaching any previously tracked copy) and checks it against the guard
  (`ChapterRowGuard`). The guard validates against the last committed state — it starts at the
  preload snapshot and advances to the values this worker committed via `Commit(chapter)` — so a
  row changed after preload or between persists is preserved and the refusal fails closed through
  the existing epoch-poison/error path.
- **Bounded recognition parallelism**: `ChapterInIngestRecognitionService` defaults to
  `min(CPU count, 8)`; the degree is constructor-configurable.

## Phase 4a: gate hold times and staging

- **Split (private staging)**: `SplitApplicationService` stages extraction/splitting/repack as a
  sibling temp under the chapter gate + permit only (no library gate held), then acquires the
  library session briefly to re-approve the original path, re-probe the source fingerprint and
  mark/commit/publish. A source rewritten between staging and publishing fails closed without a
  version bump; cancellation during staging reclaims the private temp root and sibling temp without
  touching the archive. It publishes right after the archive commit while the library gate is
  still held, then releases the replacement, chapter gate/permit and library session *before*
  enqueuing the repair task and calling `OnSplitsAppliedAsync`. Session disposal remains the
  publication fallback for failures before the commit.
- **Repair merge (private staging)**: `RepairService.MergeRepairResults` stages the repaired ZIP as
  a sibling temp under the chapter gate + permit only, then acquires the library session,
  re-acquires the chapter gate, re-probes the destination fingerprint, and keeps the existing
  backup/commit/verify/publish-on-dispose behavior. A destination rewritten between staging and
  publishing fails closed.
- **Image filter (batch cleanup + shared workspace)**: all matched images per archive are removed
  through batch helpers — one scratch copy, ZIP rewrite and atomic publish per archive instead of
  one per image; scope validation before/after the chapter gate, per-name logs and `FilteredCount`
  are preserved. With no matches the flow returns before any gate/batch; with matches the batch is
  marked before removal, so a concurrent-vanish race keeps the existing publication semantics. The
  batch shares one operation-scoped workspace snapshot (bounded concurrency, settled per chapter).
- **Metadata staging (owned batch)**: when `EnsureSeriesMetadataAsync` owns the library batch, the
  read/diff and sibling-copy/ZIP staging run under the chapter path gate only; the batch is then
  acquired for a short revalidate/publish/readback window. A pre-publish fingerprint recheck fails
  closed if the target changed; cancellation reclaims the temp without touching the target or the
  version. The under-gate revalidation uses the fresh originals loader to reload when a
  publication landed between staging and publish, and publishes exactly one version for a
  committed rewrite. A loose `ComicInfo.xml` is rewritten in place (never staged); held-batch
  callers keep the inline behavior. Lock order remains library → chapter → permit.
- **Journaled merge staging**: `ChapterMergeCoordinator` releases the planning session before
  packing. `ChapterMergeJournaledWriter.StageAsync` packs merged archives at private sibling temps
  and computes page/hash facts plus the **prepared journal record** under the chapter write gate
  only (no library gate; no journal, backup or target written). The publish phase reacquires the
  library session: the reuse fast path validates the released session's immutable snapshot against
  the new batch's versions (no second full index load when unchanged and journal-free); stale,
  incomplete, uncovered or journal-pending libraries fall back to full under-gate acquisition with
  pending-journal recovery. Under the gates it revalidates snapshot, targets and sources, then
  marks, writes the journal, backs up and publishes; failures roll the journal back and dispose
  unpublished staged temps (publish failure preserves the journal for recovery). The prepared
  journal record also records staging-created destination directories; after recovery deletes a
  rolled-back published target it removes those directories only when still empty (deepest-first,
  non-recursive, strictly under the journal's library roots), so a rollback does not leave an
  unversioned empty series/destination directory behind while a successful publish keeps it.
- **Classic `ChapterPartMerger.MergeChapterPartsAsync` staging**: with a `MergePublishGuard` the
  merged archive is packed into a private sibling temp under the chapter path gate only, then
  validated and published under its own library session (no library gate without a guard).
  Source/target swap or a target appearing during staging fails closed with zero
  target/journal/backup/DB/version change; failure or cancellation reclaims the staging temp. The
  `RestoreChapterPartsAsync` restore path is intentionally left at base — inline under its
  caller-held batch (or owned session), no staging outside the library gate.
- **Revert restored-part staging**: `ChapterMergeRevertService` packs every restored part archive
  into private sibling temps under the chapter write gate only before acquiring the library
  session. Under-gate validation proves staged facts, protected originals and output snapshots
  unchanged, then publishes through the existing journal phases (`Prepared` → `TargetBackedUp` →
  `Published` → `DbCommitted`), rollback and recovery; a refusal leaves no journal, backup,
  target, DB row or version change, and cancellation/faults reclaim the staged temps. Created
  staging directories are tracked and removed only when still empty (non-recursive), so a
  partial/concurrent file in a created directory is preserved.
- **Hardening tests**: shared `MetadataHandlingService` page/ComicInfo parsing used by
  `LibraryArchiveInspector` with parity tests; exact +1 version assertions; Phase C stale-reload
  (publication hooked between staging and publish → fresh loader reload under gate, fail closed);
  loose and nested `ComicInfo.xml` cases in both services; `CbzCleanupHelpersTests` batch/single
  parity.

### Merging feature gate tradeoff

Packing/staging runs outside the library gate under the chapter gate only, trading a long
library-gate hold for throughput (merge/revert copies and ZIP writes would otherwise serialise
every mutator). Conflict safety comes from under-gate revalidation before any journal, backup or
target write: fingerprints/hashes, page sets, source/target snapshots and protected originals are
rechecked under the reacquired gate and a mismatch fails closed — nothing is written and no
version is bumped. The archive fingerprint is the file length, last-write/creation timestamps and
the SHA-256 of a head+tail sample (first 4 KiB and last 4 KiB, ≤ 8 KiB total). The contract is
cooperative in-process mutation detection: a cooperative writer, scan or mutation must change the
length, a timestamp or bytes within the sampled head/tail. It is not a cryptographic
integrity/authenticity guarantee, not adversarial tamper detection, and not cross-process detection
beyond the mutation-version stamp model; a same-length, same-timestamp change confined to the middle
of the file outside the sampled head/tail is intentionally outside the cooperative contract and can
go undetected. No full-file hash is computed or claimed. The planning session is released before
packing, so another mutator
can interleave and its version advance is refused by the under-gate validation. The classic
`ChapterPartMerger` restore path remains on its caller-held protocol (or own session) and is
outside this tradeoff.

## Invariants preserved

- Fail-closed stamp/root coverage everywhere: an unversioned, stale, incomplete or uncovered
  snapshot refuses mutation; workspace slots drop instead of serving unvalidated snapshots.
- Lock order library gate → chapter path gate → permit, unchanged by staging and gate splits.
- Version publication per batch/journal/merge/recovery unchanged: one publication per committed
  mutation, settlement verifies exactly that advance.
- Bounds: O(distinct directories + entries) probes per build, O(1) clone/combine, O(changed
  chapter) deltas, one full index load per library per operation on the migrated flows (merge
  including upscaled, rename/title apply, image-filter batch, ingest sweep, mover, split, repair),
  bounded recognition/worker parallelism. Guard tests pin the architecture invariants; load-count
  and open-count tests pin the runtime budgets.

## Residuals / deferred

- **Classic restore path packing protocol**: `ChapterPartMerger.RestoreChapterPartsAsync` still
  packs inline under the caller-held library batch (or own owned session); moving it outside the
  gate is deferred.
- **IngestProcessor expensive source-prep writes**: workspace reuse removed repeated index loads,
  but source-prep writes (folder → CBZ, metadata rewrite, extension fix) and the other ingest
  mutations still run under the library gate and version per step; staging them is deferred.
- **Direct loader paths**: classic (non-planner) `ChapterMergeCoordinator` merge entry points and
  its conditional reload helpers still call `OriginalArchiveIndex.LoadForLibraryAsync` directly;
  `IngestProcessor.DeletePendingIngestPartFilesAsync` acquires with `snapshot: null` (fresh load
  per pending-deletion batch); `ChapterProcessingService` move validation still uses the classic
  full `LoadOriginalIndex`.
- **Other `TryAcquireAsync` callers opt out**: `reuseValidatedSnapshot` defaults to `false` and
  their loaders still run; only `RenameUpscaledChaptersSeriesTask` opts in, while
  `UpscaledChapterFileHelper`/`MangaMerger` reuse through validated-snapshot wrappers/workspace
  slots.
- **MangaMerger metadata-ensure observability**: settlement exists (a rewrite settles the source
  root — and the target slot for a same-library merge — under one batch; failed ensures expect no
  publication; deviation fails closed and logs a warning); no deeper publication-level
  observability beyond that settle warning.
- **Sampled fingerprint, not full-file**: staged-publish / under-gate revalidation (metadata
  staging, split apply, repair merge, journaled merge, revert, classic merge) compares file length,
  last-write/creation timestamps and the SHA-256 of a head+tail sample (first 4 KiB and last 4 KiB,
  ≤ 8 KiB total). This is cooperative in-process mutation detection only — not a cryptographic
  integrity/authenticity guarantee, not adversarial tamper detection, and not cross-process
  detection beyond the mutation-version stamp model. A same-length, same-timestamp mid-file change
  outside the sampled head/tail can go undetected; no full-file hash protection is claimed or
  implemented (a full hash is deliberately not required).
- **`UpscaledChapterFileHelper` Recover/Reconcile path**: `ReconcileCommittedUpscaledOutputAsync`
  and its recovery callers still load/reload originals through the supplied loader rather than an
  operation workspace snapshot; unchanged.
- **Row-guard reload → UPDATE race**: the guarded integrity persist re-loads the row fresh and
  validates it before saving, but there is no database concurrency token between that fresh reload
  and the `UPDATE`. A concurrent writer that changes the row inside that single persist step
  remains outside the guard and can be overwritten; a concurrency token or conditional update is
  deferred.
- **Created-directory rollback cleanup scope**: journal-recorded created-directory cleanup after a
  rollback is best-effort and only removes empty directories strictly under the journal's library
  roots; non-empty directories (for example a concurrent writer's file) and pre-existing
  directories are preserved. Journals written before `CreatedDirectories` existed contain no
  directory list, so offline rollback from an older journal cannot clean empty staging-created
  directories. Revert staging cleanup is likewise non-recursive and empty-only. Within one
  coordinator batch, only the operation whose staging actually created a shared series directory
  records it; if that journal rolls back before a sibling journal's target in the same directory
  is deleted, the now-empty directory can remain until the last target is gone.
- **PG/CI notes**: guard tests are provider-independent (pure source reads); CI runs the
  dual-provider passes (SQLite + PostgreSQL via Testcontainers), so a change passing locally on
  SQLite can still fail the PostgreSQL passes. Any local PostgreSQL run is a separate validation
  whose results are not claimed here.
