# Library Index, Scan & Gate Architecture

Status of the library-index/scan simplification line (Phase 1–4a plus the deferred-consolidation
waves: unified scan/epoch views, batched integrity snapshots with an atomic conditional row-update
guard, delta-based `WithEntries` retirement, staged split/repair/merge/revert/metadata/classic
restore/ingest source-preparation packing, created-directory cleanup across every rollback/recovery
path and sibling/old journals, operation-workspace reuse across upscaled merge, rename/title apply,
image-filter, ingest-sweep and pending ingest-part deletion, opt-in validated-snapshot session
reuse, and coherent scan stamp capture/retry). Claims are pinned by code or tests.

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
- **Rename task, repair and validated-snapshot opt-in**: `LibraryMutationSession.TryAcquireAsync(
  reuseValidatedSnapshot: true)` and the synchronous `Acquire(..., reuseValidatedSnapshot: true)`
  short-circuit to the supplied snapshot only when it still validates under the held gate
  (complete, non-stale, version-current and root-covering) *and* its captured
  `MutationStamp.RootSet` exactly equals the required root set; a snapshot captured for a wider or
  different root set reloads through the supplied loader (so configuration changes such as a
  cleared library root keep fail-closed loader semantics), as do stale, incomplete, unversioned or
  uncovered snapshots. Exact-root equality is enforced on both the supplied and the
  loader-returned snapshot: a wider supplied snapshot with no loader, or a loader returning a
  snapshot for a different root set, fails closed (async returns null and releases the gate;
  `Acquire` throws `InvalidOperationException`). The non-blocking synchronous `TryAcquire` has no
  reuse opt-in and is unchanged. `RenameUpscaledChaptersSeriesTask`, the `UpscaleTask`
  publish path, `UpscaledChapterFileHelper.ReconcileCommittedUpscaledOutputAsync` (no-held-batch
  path), `ChapterProcessingService`'s no-held move path with a supplied snapshot,
  `RepairService.MergeRepairResults` (direct `Acquire(..., reuseValidatedSnapshot: true)` with its
  preflight protected-original snapshot and loader), and `ChapterMergeCoordinator`
  (`EnsureFreshProtectedOriginalsAsync` and `TryAcquireMergeMutationSessionAsync`) opt in; other
  callers default to always invoking their loader. `LoadFreshUnderHeldGateAsync` itself
  exact-validates both its supplied and reloaded snapshot for every caller and fails closed
  otherwise, whether or not that caller opted in (see Residuals).
- **Workspace loader adapters**: `LibraryIndexWorkspace.CreateFreshLoaderAdapter` routes a session
  or boundary fresh loader through the validated slot (zero DB load when the stored snapshot
  still validates under the held gate, otherwise a fail-closed fresh reload), and callers settle
  the slot against the expected +1 publication. Besides the title/apply, ingest and image-filter
  flows it now backs `MangaLibraryMover` target-directory ensure and empty source-directory
  cleanup, `MangaMerger` empty-directory cleanup, and
  `IngestProcessor.DeletePendingIngestPartFilesAsync` (which unions the library's configured
  roots with the pending deletions' ingest roots and reuses/settles a dedicated pending-deletion
  slot keyed by that union root set instead of a direct per-batch `LoadForLibraryAsync`).
- **Image-filter batch**: `ApplyImageFiltersTask` shares one operation-scoped
  `LibraryIndexWorkspace` + slot across the batch; each chapter still owns its own batch, mark and
  single version publication, reuses the settled snapshot under its held gate and settles the
  workspace against that exact +1 publication. Worker concurrency is bounded (`min(CPU, 8)`); the
  full library index loads once per batch.
- **Ingest sweep**: `IngestProcessor.ProcessAsync` creates one explicitly-passed workspace per
  sweep; every configured-root session routes through a wrapper whose acquisition reuses the
  settled snapshot under the held gate (fresh loader when empty or stale) and whose disposal
  publishes the marked version while the gate is still held, then settles against that exact +1
  publication. The shared snapshot covers the steps within a work unit (placement, staged source
  prep, upscaled staging, duplicate cleanup, pageless rejection, directory ensure, recovery
  moves), but it is not one load for the whole sweep: the slot is dropped after each committed
  per-series (work-unit) chapter-graph save, so subsequent series/work units and the post-loop
  empty-directory cleanup load through the fresh loader instead of the pre-save snapshot. The
  pending ingest-part deletion batch (`DeletePendingIngestPartFilesAsync`) routes through the same
  workspace over the union of configured library roots and pending ingest roots, reusing and
  settling a dedicated pending-deletion workspace slot keyed by that union root set so normal
  configured-root sessions keep their own slot and settle cleanly. An unexpected version advance
  or failed settlement drops the slot and the next acquisition reloads fail-closed.
- **Repair**: `RepairService.MergeRepairResults` acquires its library session with
  `reuseValidatedSnapshot: true` directly (replacing its custom coverage-only loader): a valid
  exact-root preflight snapshot costs zero loader calls and zero extra index loads in the merge,
  while a stale, wider, incomplete, unversioned or uncovered snapshot reloads once under the held
  gate if a loader is supplied, and the reloaded snapshot must also be exact-root; no loader or an
  invalid loaded snapshot fails closed. `LocalChapterRepairExecutor` and
  `DistributedUpscaleTaskProcessor` repair completion/preparation merge reuse the preflight
  snapshot through this path (tests pin exactly one index load across
  `RepairUpscaleTask.ProcessAsync` and zero extra loader/SQL selects for an exact-root snapshot).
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
  physical identities. The cached baseline is invalidated only on a real load failure or
  version/coverage mismatch, never when the epoch loads the same data.
- **Coherent freshness and stamp capture**: `LibraryScanCache.LoadOriginalArchiveIndexAsync`
  captures one baseline mutation stamp before judging any source cache; a populated library graph,
  owned-series-title or candidate-ownership snapshot whose captured versions no longer match that
  baseline — or a forced refresh after a source cache was dropped — drops all three and rebuilds
  directly from a fresh graph/title query. Otherwise the library graph is read together with the
  stamp captured before that graph query (`GetLibraryGraphWithStampAsync`), and the index is built
  with that supplied stamp rather than recapturing a stamp after the graph read, so pre-mutation
  canonical titles can never be paired with a newer baseline; same-data reuse keeps the cached
  graph. A post-build current-version check (`RejectBuiltIndexIfMutationAdvanced`) drops the
  source caches and marks the index stale when the paired stamp advanced while the index was
  being built. `CachedOriginalArchiveIndex` refuses to publish a load whose stamp advanced or
  whose generation was invalidated while it ran, retries with a source refresh bounded by
  `MaxReloadAttempts` (3), and on exhaustion returns the stale-marked index so callers fail
  closed instead of trusting old titles.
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
- **Batched chapter snapshots + atomic conditional row update**: both integrity scan entry
  points preload the chapter graph as immutable `AsNoTracking` snapshots in bounded 128-id batches
  instead of a tracked load per chapter. Each parallel worker keeps its own fresh context, used
  only for its own queries and validated writes; before persisting a row mutation its tracked
  copy is detached and `PersistChapterMutationsAsync` issues one conditional `ExecuteUpdateAsync`
  predicate over `Id`/`MangaId`/`FileName`/`RelativePath`/`IsUpscaled`/`UpscalerProfileId`
  matching the guard (`ChapterRowGuard`)'s last committed state, with a no-op validation when no
  guarded field changes; `ModifiedAt` is not a guard field and is set only on a successful write
  unless timestamp updates are skipped (`SkipTimestampUpdates`). A zero-row update
  or missing validated row fails closed through the existing epoch-poison/error path (the log
  distinguishes a removed row from a changed one), so a concurrent writer changing the row after
  preload or between persists is never overwritten. The guard validates against the last
  committed state — it starts at the preload snapshot and advances to the values this worker
  committed via `Commit(chapter)` — so later writes by the same worker still validate against the
  state they last saw.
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
  journal record also records staging-created destination directories; cleanup runs after every
  rollback recovery (see the created-directory cleanup bullet below).
- **Classic `ChapterPartMerger.MergeChapterPartsAsync` staging**: with a `MergePublishGuard` the
  merged archive is packed into a private sibling temp under the chapter path gate only, then
  validated and published under its own library session (no library gate without a guard).
  Source/target swap or a target appearing during staging fails closed with zero
  target/journal/backup/DB/version change; failure or cancellation reclaims the staging temp.
- **Classic restore staging (`ChapterPartMerger.RestoreChapterPartsAsync`)**: Phase A acquires
  the chapter gate/permit only, builds every restored part archive into a sibling temp, snapshots
  the merged archive (symlink/hash/pages) and each target's pre-state, fires the after-staging
  hook, then releases the chapter scopes. Phase B acquires the library session with no chapter
  gate held, re-acquires the chapter gate/permit, revalidates the merged snapshot, target
  pre-states, staged facts and protected originals, marks once, and publishes ordinary restored
  parts then the base-in-place replacement last (through the replacement callback). A pre-publish
  swap/refusal leaves targets and version unchanged; rollback on publish failure removes only
  verified published parts and staging temps are cleaned in `finally`; the owned session publishes
  its version on disposal. The legacy no-guard path stages all parts then publishes them under
  the chapter gate only (no library session, no version publication).
- **Ingest source-preparation staging**: when the target archive lies strictly inside a configured
  library root, `IngestProcessor.StageAndPublishIngestSourceAsync` routes folder→CBZ conversion,
  normal/upscaled metadata writes (`TryStageComicInfoWriteAsync`) and normal/upscaled image
  extension fixes through staging under the chapter gate/permit only: it captures a target probe
  pre-state, builds a verified sibling-temp rewrite (hook after staging), and returns `NoChange`
  without acquiring the library session when the staged helper reports no change. Phase B
  acquires the library session, re-acquires the chapter gate/permit, evaluates the
  protected-original index, re-probes the target, and refuses fail-closed ("changed between
  staging and publishing") if it moved before marking, publishing and reading back; the staged
  temp is disposed on every refusal/cancellation path and the session/workspace publishes and
  settles exactly one version per changed preparation. Normal placement, upscaled
  publish/duplicate cleanup/recovery, pageless rejection, directory ensure/empty-dir cleanup and
  the inside-library upscaled image-filter staging remain under their existing held sessions.
- **Created-directory cleanup (all rollback paths)**: when allowed roots are supplied,
  `CreateDirectoryTracked` confines recording to directories it actually creates that are strictly
  under those supplied allowed roots (a pre-existing empty directory is never recorded); passing
  `null` keeps the historical unfiltered recording, which only the unguarded classic
  `ChapterPartMerger` merge path does because it has no library root in scope (documented in code;
  production-dead/test compatibility). `StagedWrite.Dispose` and the `StageAsync`
  catch pass the journal/library roots, guarded `ChapterPartMerger` merge staging passes its known
  library roots, and `ChapterMergeRevertService.StageRevertAsync` passes
  `[NotUpscaledLibraryPath, UpscaledLibraryPath]` to tracking and cleanup. The journaled writer records destination directories
  it created and the coordinator propagates the union of staging-created directories to every
  sibling staged write/journal before publish. Cleanup runs after journal removal on every
  rollback recovery, including pre-publish/cancel failures and a `NeedsAttention` pre-publish
  manual journal delete when no publish started; a crash between target deletion and journal
  removal is cleaned on retry, and the coordinator disposes unpublished staged temp writes before
  rollback recovery so their temps cannot mask an empty directory. Batch/offline recovery retains
  the rolled-back records and runs the shared cleanup after every sibling journal has recovered,
  reclaiming shared staging-created directories in the same batch once all siblings roll back.
  Removal is empty-only, non-recursive, deepest-first and rejects relative/invalid/volume roots,
  symlinks and pre-existing non-empty directories; journal cleanup filters to the journal's
  recorded library roots, old schema-2 journals without `CreatedDirectories` are a safe no-op, and
  revert journals do not populate `CreatedDirectories` (revert staging directories are cleaned by
  the staging phase itself under its allowed roots). Cross-run residual: when the creator journal
  is recovered/deleted in an earlier batch while a sibling journal remains, later sibling-only
  recovery (for example an old journal without `CreatedDirectories`) cannot reclaim the shared
  created directory; this is documented in the journal-recovery XML comment and pinned by a test.
- **Revert restored-part staging**: `ChapterMergeRevertService` packs every restored part archive
  into private sibling temps under the chapter write gate only before acquiring the library
  session. Under-gate validation proves staged facts, protected originals and output snapshots
  unchanged, then publishes through the existing journal phases (`Prepared` → `TargetBackedUp` →
  `Published` → `DbCommitted`), rollback and recovery; a refusal leaves no journal, backup,
  target, DB row or version change, and cancellation/faults reclaim the staged temps. Created
  staging directories are tracked and removed only when still empty (non-recursive), so a
  partial/concurrent file in a created directory is preserved.
- **Read-only protection preflight (shared read lease, optimistic load)**: read-only callers
  (`LocalChapterUpscaleExecutor`, `LocalChapterRepairExecutor`, `DistributedUpscaleTaskProcessor`
  `GetTaskForWorkerAsync`/repair completion/preparation, `UpscalingDistributionService.Pages`
  assembly, and the planning preflight of `MangaLibraryMover` and `MangaMerger`) load and evaluate the original-archive
  index outside any library gate through `OriginalArchiveProtectionPreflight.EvaluateAsync` /
  `EvaluateManyAsync`, then hold only a brief shared read lease
  (`LibraryArchiveMutationGate.AcquireReadAsync`) to revalidate every loaded index against the
  current mutation stamp before accepting it. `MangaLibraryMover` and `MangaMerger` no longer
  hold an exclusive planning batch across index loads or evaluation: both reload their tracked
  manga/chapter/library rows, path resolution, root validation and filesystem existence probes
  on each attempt, and `MangaMerger` attributes a multi-library failure per library (a failed
  primary library refuses the merge; a failed source library skips only that source's mangas
  and retries for the remaining libraries, preserving files and rows). A publication during the
  load, refresh or evaluation advances the stamp and triggers a bounded (`MaxLoadAttempts = 3`)
  retry; each attempt reloads the tracked chapter/manga/library rows from the database through the
  shared `OriginalArchiveProtectionPreflight.ReloadChapterGraphAsync` helper, which follows the
  refreshed `Chapter.MangaId` and `Manga.LibraryId` foreign keys, refreshes the current Manga and
  Library navigations (and alternative titles) without leaving tracked rows Modified, and
  recomputes paths, root/identity checks and protection decisions from the refreshed rows so a
  rename, merge or library move that completed while waiting behind a writer cannot leave stale
  caller paths or library roots. Resolve callbacks reload the chapter/manga/library rows in two
  phases on every attempt: before the index load and again after the index load/pre-validation
  (before evaluation), so a mutation committed between the first refresh and the index stamp
  capture cannot leave tracked rows stale while the loaded index/stamp already observes it.
  Evaluate callbacks use the second-phase refreshed rows. In the single-library form, a second
  resolve returning null fails closed as unavailable; a changed library id or configured-root set
  invalidates the index and retries bounded, failing closed with the canonical stale reason on
  exhaustion. In the multi-library form, a null or empty second resolve is treated like a changed
  library id set or a changed configured-root set per id: every index is invalidated and the full
  attempt is retried bounded, failing closed with the canonical stale reason and per-library
  failure entries for the previous library ids on exhaustion. Post-validation also reloads every
  tracked library and verifies
  its configured roots still equal the root set used to load and validate the index; a root-set
  edit (which need not publish a mutation version) invalidates the index and retries bounded,
  failing closed with the canonical stale reason on exhaustion. `MangaLibraryMover` also re-runs
  its source/target/library root alias-equality validation inside the retryable preflight
  evaluation (structured refusal, logged once by the outer flow), so a root edit made while a
  preflight retry is in flight cannot let the move proceed with equal/aliased roots.
  Post-validation is cancelled cleanly if the read lease is
  queued behind a writer and the token is cancelled; cancellation removes the queued waiter and
  releases its gate references. A cancellation observed while finalizing a page-streamed chapter
  is treated as a retryable transient failure (spool kept, task not failed) rather than a terminal
  task failure.
  On exhaustion the canonical `LibraryMutationStamp.StaleLibraryMutationReason` (not a generic
  unavailable reason, and also mapped from an index invalidated by an in-callback evaluation)
  propagates to caller decisions, logs and exceptions. Readers share each gate key
  concurrently, writers remain exclusive, and a writer queued behind active readers prevents
  later readers from overtaking it (readers queued ahead of a writer are granted as a batch).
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
version is bumped. Two archive-integrity mechanisms are used, with different blind spots:

- **Sampled probe (metadata staging, split apply, repair merge, ingest source preparation)**:
  `ArchiveMutationBoundary.TryProbeReadableArchive`, `SplitApplicationService.TryProbeSourceArchive`,
  `RepairService.TryProbeRepairTarget` and `IngestProcessor.CaptureIngestSourceProbe` /
  `TryReadIngestFileProbe` compare file length, last-write/creation timestamps and the SHA-256 of
  a head+tail sample (first 4 KiB and last 4 KiB, ≤ 8 KiB total). The contract is cooperative
  in-process mutation detection: a cooperative writer, scan or mutation must change the length, a
  timestamp or bytes within the sampled head/tail. A same-length, same-timestamp change confined
  to the middle of the file outside the sampled head/tail can go undetected in these flows; no
  full-file hash is computed for them or claimed.
- **Full-file SHA-256 content hashes (journaled merge, revert, classic merge/restore, recovery
  guard and post-commit recovery)**: these flows compute full-file SHA-256 hashes
  (`ContentHash.ComputeSha256HexAsync`) plus page/symlink/structural facts for sources, targets and
  staged/consumed archives, so they do not share the sampled mid-file blind spot. A full hash is
  still not a cryptographic integrity/authenticity guarantee and not adversarial tamper detection,
  and cross-process advances remain outside the mutation-version stamp model.

The planning session is released before packing, so another mutator can interleave and its version
advance is refused by the under-gate validation. Classic `ChapterPartMerger` merge and restore flows
stage under the chapter gate only and revalidate under their own library session before publish
(the legacy no-guard path has no library session or version publication).

## Invariants preserved

- Fail-closed stamp/root coverage everywhere: an unversioned, stale, incomplete or uncovered
  snapshot refuses mutation; workspace slots drop instead of serving unvalidated snapshots.
- Exact-root fail-closed reuse: opt-in reuse accepts only complete/current/covering snapshots whose
  `MutationStamp.RootSet` exactly equals the required roots; a wider/mismatched supplied snapshot
  with no loader, or a loader returning a wider/mismatched snapshot, fails closed (async
  null + releases the gate; `Acquire` throws); sync `TryAcquire` has no reuse opt-in and is
  unchanged.
- Repair reuse load bound: a valid exact-root preflight snapshot costs zero loader calls/extra
  index loads in the merge; stale/wider/incomplete/unversioned/uncovered snapshots reload once
  under the held gate when a loader is supplied and the reloaded snapshot must also be exact-root;
  no loader or an invalid loaded snapshot fails closed.
- Created-directory confinement: when allowed roots are supplied, only directories actually created
  and strictly under the supplied allowed roots are recorded; cleanup is empty-only, non-recursive and
  never removes pre-existing empty directories or the roots/ancestors themselves. (The
  production-dead classic unguarded `ChapterPartMerger` path passes `null` and keeps unfiltered
  historical recording.)
- Lock order library gate → chapter path gate → permit, unchanged by staging and gate splits.
- Version publication per batch/journal/merge/recovery unchanged: one publication per committed
  mutation, settlement verifies exactly that advance.
- Bounds: O(distinct directories + entries) probes per build, O(1) clone/combine, O(changed
  chapter) deltas, one full index load per library per operation on the migrated flows (merge
  including upscaled, rename/title apply, image-filter batch, ingest sweep, mover, split, repair),
  bounded recognition/worker parallelism. Guard tests pin the architecture invariants; load-count
  and open-count tests pin the runtime budgets.

## Residuals / deferred

- **Ingest residual**: no additional `IngestProcessor` staging was applied because the named
  subflows are pinned and semantically unsafe to move without changing batch/version/publication
  behavior. Precise residual per site:
  - Original placement: duplicate path/DB checks run under the held session, and image-filter
    rewrite + merge-info cleanup share the single held session/batch (tests pin one placement
    version and a shared batch); splitting would change batch/version semantics.
  - Upscaled publish: the staging move destination is inside the upscaled library root, and it
    stays under its existing held staging batch/staging-publish-cleanup sequence because moving it
    outside the gate is deferred to avoid changing the currently pinned staging/version sequence
    and semantics. It is not semantically impossible — ingest source preparation already writes
    sibling temps inside library/upscaled roots outside the library gate (`IngestProcessor`
    staging; `TempSiblingPath` temps under those roots) — so it could be a future candidate (stage a
    sibling temp under the appropriate write gate/allowed root, then acquire the library session
    and revalidate/fingerprint/publish atomically) if version/publication semantics are revisited.
    Staging batch/publish/duplicate cleanup remain separate gated batches/versions pinned by tests.
  - Duplicate ingest-source cleanup and pending part deletion: expensive hash prechecks already
    run outside; under-gate re-verify + quarantine/delete is safety-critical (pending deletion is
    a production-dead legacy branch).
  - Inside-library upscaled image filter: scan/rewrite runs under the held session in
    `IngestProcessor`; `ImageFilterService` has no staged mode for in-root archives and tests pin
    the rewrite under the held session.
  - Empty ingest-subfolder cleanup: overlaps the library tree and runs recursive empty-dir pruning
    under the held session; candidate precomputation is possible but saves little versus the
    under-gate index load and was not done.
  - Pageless rejection / recovery staged-source moves / legacy conflict cleanup / legacy merge
    output-dir ensure: the gated operation is an atomic rename or a production-dead legacy branch.
  Only source-preparation writes (`StageAndPublishIngestSourceAsync`: folder→CBZ, normal/upscaled
  metadata, extension fix) and pending ingest-part-file deletion were migrated to
  staging/workspace reuse. `StageAndPublishIngestSourceAsync`'s inline fallback runs only when
  converter/metadata staging returns null (production implementations return a staged temp for
  normal folder/metadata/extension cases; test/minimal implementations may hit the fallback);
  `IngestMutationGateTests` already pin gate-unheld staging, swap refusal, cancellation/temp
  cleanup, no-op and exact versions.
- **Classic legacy branches**: the non-guarded `ChapterMergeCoordinator` classic entry
  points/conditional reloads and the legacy unguarded `IngestProcessor` ingest-merge branch remain
  production-dead compatibility paths (DI always registers the guarded `ChapterPartMerger`) and
  are explicitly commented `COMPATIBILITY-ONLY (production-dead)` at the six classic coordinator
  guarded entry points, the `IngestProcessor` legacy unguarded
  work-unit/ingestMergeOriginals/merge blocks, and the classic unguarded `ChapterPartMerger` merge
  wrappers. Unreferenced private helpers (`ComputeFileHash`, `IsReadableArchiveFile`,
  `TryRestoreBackup`) were removed from `ChapterMergeCoordinator`, and the unused
  `validateArchive` parameter/`guardedMerger` local were removed from
  `ChapterMergeRevertService` (`ArchiveMutationBoundary`'s `TryRestoreBackup` is untouched).
  `ChapterPartMerger`'s unguarded `RestoreChapterPartsAsync` staging overload is not dead — it is
  production-live for revert staging. `EnsureFreshProtectedOriginalsAsync` and
  `TryAcquireMergeMutationSessionAsync` use exact-root validated under-gate snapshot reuse;
  `LoadFreshUnderHeldGateAsync` itself exact-validates both its supplied and its reloaded snapshot
  for every caller (whether or not that caller opted into session reuse) and fails closed
  otherwise.
- **Initial/preflight `snapshot: null` sessions with no reusable snapshot**: `MangaMetadataChanger`,
  `SplitApplicationService` and `ChapterDeletion` still perform one fresh load per operation;
  forced-fresh recovery loaders (`PendingRecovery`, `RecoveryMutationGuard`, journal acquisition)
  remain fresh by design.
- **Opt-in reuse root-set exactness**: reused snapshots from the opt-in paths must have been
  captured for exactly the caller's required root set; a wider/different-root snapshot (for
  example after a library root was cleared) is reloaded fail-closed when a loader is supplied, and
  a wider supplied snapshot without a loader, or a loader returning a wider/different-root
  snapshot, fails closed (async returns null and releases the gate; `Acquire` throws
  `InvalidOperationException`). The non-blocking sync `TryAcquire` has no reuse opt-in and is
  unchanged.
- **Other `TryAcquireAsync` callers and remaining reloads**: `RepairUpscaleTask` and
  `DistributedUpscaleTaskProcessor` repair merge now reuse the preflight snapshot through
  `RepairService.MergeRepairResults`'s exact-root `Acquire(..., reuseValidatedSnapshot: true)`
  path (one index load across `RepairUpscaleTask.ProcessAsync`, pinned by tests).
  `UpscalingDistributionService.Pages` has no `reuseValidatedSnapshot` opt-in: its
  `ClassifyExistingTargetAsync` classifier (~1548) and publish `FreshOriginalsLoader` (~1665)
  perform fresh loads because the staging batch publishes before the boundary publish and the
  boundary invokes the loader; its Pages reconcile already uses validated-snapshot reuse, and a
  single held-batch restructure for Pages is deferred. Still separate/unavoidable loads: the
  post-merge `ApplyMangaTitleToUpscaledAsync` performs its own load because the merge published a
  version and invalidated the snapshot (the pre-merge snapshot is unsafe);
  `DistributedUpscaleTaskProcessor` `GetTaskForWorkerAsync` handoff and preparation preflight
  loads (via `UnifiedTaskScheduler`) are required and run opportunistically outside the library gate (see the read-only
  protection preflight bullet above); DTP/`LocalChapterRepairExecutor` post-merge metadata reuse is unsafe.
- **MangaMerger metadata-ensure observability**: settlement exists (a rewrite settles the source
  root — and the target slot for a same-library merge — under one batch; failed ensures expect no
  publication; deviation fails closed and logs a warning); no deeper publication-level
  observability beyond that settle warning.
- **Sampled probe vs full-file hash boundary**: the staged-publish / under-gate revalidation probe
  for metadata staging, split apply, repair merge and ingest source preparation
  (`ArchiveMutationBoundary.TryProbeReadableArchive`, `SplitApplicationService.TryProbeSourceArchive`,
  `RepairService.TryProbeRepairTarget`, `IngestProcessor.CaptureIngestSourceProbe` /
  `TryReadIngestFileProbe`) compares file length, last-write/creation timestamps and the SHA-256 of a
  head+tail sample (first 4 KiB and last 4 KiB, ≤ 8 KiB total); no full-file hash is computed for
  those flows or claimed for them. It is cooperative in-process mutation detection only, and a
  same-length, same-timestamp mid-file change outside the sampled head/tail can go undetected there.
  Journaled merge, revert, classic merge/restore and the recovery guard/post-commit recovery instead
  compute full-file SHA-256 content hashes (`ContentHash.ComputeSha256HexAsync`) plus
  page/symlink/structural facts for sources, targets and staged/consumed archives, so they do not
  share that sampled mid-file blind spot. Neither mechanism is a cryptographic integrity/authenticity
  guarantee or adversarial tamper detection, and cross-process advances remain outside the
  mutation-version stamp model.
- **Created-directory cleanup residuals**: old journals written before `CreatedDirectories` existed
  carry no directory list and cannot clean staging-created directories (a safe no-op). Revert
  journals do not populate `CreatedDirectories` (revert staging cleans its own directories under
  its allowed roots). Cross-run residual: if the creator journal is recovered/deleted in an earlier
  batch while a sibling journal remains, later sibling-only recovery (for example an old journal
  without `CreatedDirectories`) cannot reclaim the shared created directory (documented in the
  journal-recovery XML comment and pinned by a test). A crafted legacy journal's listed
  pre-existing empty directories are not distinguishable from staging-created ones, though
  `CreateDirectoryTracked` itself only records directories it actually created; pre-existing
  empty directories are preserved. When allowed roots are supplied, cleanup is empty-only,
  non-recursive, deepest-first and strictly under the recorded or supplied allowed roots; guarded
  `ChapterPartMerger` merge and `ChapterMergeRevertService` staging now pass their known library
  roots, while the unguarded classic `ChapterPartMerger` merge path has no library root in scope and
  passes `null` (production-dead/test compatibility), still rejecting relative/invalid/volume roots
  and symlinks.
- **Cross-process mutation-version advances**: advances from another process remain outside the
  in-memory coordinator generation model (existing design assumption); scan stamp coherence and
  retry cover same-process publishers.
- **PG/CI notes**: guard tests are provider-independent (pure source reads); CI runs the
  dual-provider passes (SQLite + PostgreSQL via Testcontainers), so a change passing locally on
  SQLite can still fail the PostgreSQL passes. Any local PostgreSQL run is a separate validation
  whose results are not claimed here.

## Original-path generation split & singleton archive-index cache

`LibraryMutationCoordinator` maintains two monotonic per-gate-key generation dictionaries under the
same `Sync` lock:

- **`Generations`** — advances on every publication (`OriginalArchivePaths` and `NonOriginalOnly`),
  preserving full mutation visibility for scan source caches, `LibraryIndexWorkspace.SettleAsync`,
  and existing callers.
- **`OriginalPathGenerations`** — advances only when a publication has scope
  `LibraryMutationScope.OriginalArchivePaths` (the fail-closed default for `Publish(rootSet)` and
  parameterless `MarkMutationStarting()`).

`LibraryMutationBatch.MarkNonOriginalMutationStarting()` (or
`MarkMutationStarting(LibraryMutationScope.NonOriginalOnly)`) opts in strictly for mutations that
cannot alter any original archive path, series title, chapter row path, or library root mapping
(for example staging/publishing strictly under `UpscaledLibraryPath` via
`ArchivePublishRequest.MutationScope`, or updating only `IsUpscaled`/`UpscalerProfileId`). If any
call on the same batch marks `OriginalArchivePaths`, that scope wins and advances both maps.
`LibraryMutationStamp` captures both maps atomically under `Sync`, and `OriginalArchiveIndex`
validates against `OriginalPathGenerations` (falling back to `Generations` for manually
constructed 2-arg stamps so they remain fail-closed). `OriginalArchiveIndex.Combine` merges
`OriginalPathGenerations`, returning an original-path-only stamp when only `Generations` diverged
due to a concurrent non-original write.

`IOriginalArchiveIndexCache` / `OriginalArchiveIndexCache` is a DI-registered singleton holding at
most one immutable `OriginalArchiveIndex` snapshot per `library.Id` (never storing
`PathResolutionContext` or database contexts). Hits matching the exact `LibraryRootSet` and current
`OriginalPathGenerations` return an isolated O(1) `Clone()` with zero DB queries and zero entry
path resolutions; concurrent misses share one in-flight load per library, and incomplete, stale,
root-mismatched, or concurrently invalidated loads are never cached. `OriginalArchiveProtectionPreflight`
and the high-frequency upscale, repair, rename, split, and deletion callers route through this
cache while keeping every existing validation and shared-read-lease invariant intact.
