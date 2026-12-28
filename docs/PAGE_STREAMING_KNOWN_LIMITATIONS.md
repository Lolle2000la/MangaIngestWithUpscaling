# Page streaming — known limitations and investigation leads

This page records behaviour that is known, deliberately scoped, or only safe under an assumption.
None of it is known to corrupt data today, but each item lists the symptom to watch for, where the
relevant code lives, and the direction a fix should take, so a future failure can be traced back to
its cause quickly.

The page-streaming design itself is described in [REMOTE_WORKER.md](REMOTE_WORKER.md).

## Durable resume and the semi-durable spool

- **Where:** `PageSpoolStore`, `PageSpoolAttempt`, `PageSpoolJournal`, `PageSpoolManifest` and
  `PageSpoolLocks` (`Shared/Services/Upscaling/Spool`), the server's `PageStreamSpool` (stable task
  key `server-{taskId}`), the local whole-CBZ path in `OnnxUpscaleEngine` (task key
  `chapter-{chapterId}` supplied by `UpscaleTask`, falling back to a hash of the normalized
  source/destination paths), and the page-streaming contract in `protos/upscaling-dist.proto`.
- **Current behaviour:** the spool is **semi-durable** and shared by the server's page-streaming
  spool and the local whole-CBZ engine. A dropped worker, a transient failure, a cancelled task or a
  server restart adopts the committed pages of a matching attempt and resumes at the first missing
  page instead of re-streaming the whole chapter.
  - **Layout** under `UpscalerConfig.SpoolDirectory` (default
    `{temp}/mangaingestwithupscaling/page_spool`):
    - `{sanitizedTaskKey}/attempt-{utcTicks}-{guid}/manifest.json` — schema version 1 plus the
      task key/id, attempt id, created time, `identity`, `engine_identity`,
      `pipeline_fingerprint`, `source_fingerprint` (strong SHA-256 content hash of the source
      archive), `destination_identity`, optional source path and the page descriptors.
    - `pages/page_{index:D8}.bin` — committed page bytes.
    - `journal.jsonl` — append-only commit records (`index`, `file`, `length`, SHA-256, UTC time);
      the **journal record is the sole commit point**.
    - `STATE` — `Active`, `Interrupted`, `Committed`, `Published`, `Abandoned` or `Quarantined`.
    - `attempt.lock` — held for the whole life of an open attempt; the spool root also has a
      `.page-spool.lock` used only for short structural critical sections (listing, renames).
    - Task keys are stable and sanitized to one path component: safe keys become `k-{taskKey}` and
      unsafe keys become `h-{sha256}`, so neither form can collide with the reserved `.` /
      `deleting-` / `quarantine-` / `attempt-` prefixes or with each other; a restarted process
      finds the same task directory.
  - **Commit and adoption:** a page is written to a unique temp file, flushed to disk, renamed into
    place and only then recorded in the journal (append + flush). On adoption complete journal lines
    are first parsed structurally (known manifest page, expected file name, plausible length and
    SHA-256 format). A partial trailing line is ignored; the first malformed middle line ends trust
    so nothing after it is trusted. The last structurally valid record per page index is
    authoritative and supersedes earlier records for that index (a replaced page does not
    invalidate itself through its old record); superseded records need no file check. Each
    authoritative record is then validated against its page file (existence, exact length, SHA-256):
    an unsatisfied record drops only that page and every other valid page remains reusable. When
    the journal is not already canonical (malformed/partial line, superseded record or dropped
    page) it is rewritten atomically with only the valid authoritative records so later appends
    start clean. Pages whose file vanished are re-encoded. Re-uploading byte-identical bytes is
    idempotent.
  - **States and identity:** an attempt whose source/pipeline/engine/destination identity or page
    set no longer matches is not reused — a new attempt is created beside the old one and the old
    one is marked `Abandoned` for TTL/LRU cleanup. Opening reads the tiny `STATE` file first and
    skips an attempt already in a terminal adoption state (`Abandoned`, `Published`, `Quarantined`)
    without parsing its manifest or probing its lock, so a corrupt or newer-schema manifest on an
    already-terminal attempt is left for sweep/prune rather than quarantined again. A **non-terminal**
    attempt with a corrupt manifest or a newer schema version is quarantined after taking the
    attempt lock (renamed `quarantine-*` and its `STATE` marked `Quarantined`) and never adopted;
    the lock is re-checked against `STATE` under the probe so an attempt that became terminal in the
    meantime is left untouched (never overwriting `Published`), and the probe is disposed before the
    directory rename (Windows refuses to rename a directory with an open file inside it). The sweep
    reclaims a quarantine directory once it is older than the retention. Opening pre-scans the task
    directory's `STATE` files and, only when terminal attempts exceed the retained cap, selects and
    measures a bounded prune batch **outside** the root lock; the locked scan reuses those pre-scanned
    states (newly appeared directories are read under the lock) and the prune revalidates each
    selected attempt under a non-writing probe before renaming. Creating a fresh attempt prunes
    unlocked terminal attempts for the same task key beyond a small retained cap (8, newest first;
    internal policy constant), renaming at most 16 of the oldest excess per open (so a large backlog
    never pins the root lock; each later fresh open prunes at most 16 more of the oldest excess,
    while the sweep only reclaims aged, over-limit, quarantine or `deleting-*` entries — a fresh
    under-limit backlog is not swept, so clearing a very large one needs repeated fresh opens):
    `Active`/`Interrupted`/`Committed`, missing/unreadable `STATE` (which reads as `Active`), locked
    attempts and non-attempt names (including a `quarantine-*` or other sibling) are never touched.
    The rename and its precomputed byte subtraction happen atomically under the root lock, before a
    concurrent sweep can reconcile a snapshot that excludes the renamed `deleting-*` directory;
    recursive deletes run outside the lock and do not adjust accounting again (a crash leaves the
    `deleting-*` directory for a later sweep). The approximate total is clamped at zero on negative
    deltas, so a store that never counted those bytes cannot go negative. The probe never creates a
    missing `attempt.lock` or writes/fsyncs an existing one, so fresh quarantine/attempt directories
    keep their mtimes; real ownership acquisition still creates and stamps the file. This bounds
    task-key growth under repeated identity churn. A matching attempt locked by another owner is
    **contention, not corruption**: it is surfaced (`PageSpoolContentionException`), never deleted,
    quarantined or competed against.
  - **Shutdown and publish:** graceful shutdown marks every open attempt `Interrupted` and releases
    its locks, leaving the directories on disk (no spool-root deletion). A successful publish marks
    the attempt `Published` and leaves it for cleanup. Cancellation and transient failures stay
    resumable as `Interrupted`; deterministic terminal failures mark the attempt `Abandoned`.
  - **Crash vs. power loss:** page files, manifest, state and journal use
    `Flush(flushToDisk: true)`. Process-crash recovery is the guaranteed contract: a crash leaves at
    most an orphan temp file or a torn journal tail, both reclaimed on the next adoption or sweep.
    Portable .NET APIs do not guarantee that directory-entry/rename metadata is durable across
    **power loss**, so a power loss can lose a recently committed page or journal directory entry
    even though the file bytes were flushed; adoption detects the missing/mismatched entry and
    re-encodes that page.
- **Symptom to watch for:** a chapter that restarts from the beginning after a server restart or a
  retry usually means the identity/pipeline/source fingerprint changed (new attempt), the old attempt
  was locked by another owner (contention surfaced as a retry), or the spool directory is not on the
  same volume/path the previous process used. A corrupt or newer-schema attempt is quarantined,
  logged once, and never adopted.

### Crash matrix

| Event | What survives | What the next open does |
|---|---|---|
| Worker disconnect / transient failure | committed pages + journal (flushed) | adopts the attempt, resumes the missing pages |
| Process crash mid-page | completed pages; at most an orphan temp page or a torn journal tail | cleans orphan temps, rewrites the journal clean, re-fetches that page |
| Graceful shutdown | committed pages | attempt marked `Interrupted`, locks released, directory left for adoption or sweep |
| Successful publish | final archive; attempt marked `Published` | directory left for TTL/LRU cleanup |
| Power loss | flushed file bytes may survive; directory-entry/rename durability not guaranteed | journal validation drops unvalidated entries and re-encodes those pages |
| Source/pipeline/engine/schema change | nothing mixed | new attempt created; old one abandoned or quarantined |

## Spool cleanup, soft limit and single-replica locks (Finding 3)

- **Where:** `PageSpoolStore.Sweep`/`EnsureReconciled`, `PageSpoolSweepService`, and
  `UpscalerConfig.SpoolSoftLimitBytes` / `MaxSpoolBytesPerTask` / `SpoolDirectory`.
- **Current behaviour:**
  - A sweep runs at startup (off the startup path) and hourly. It removes stale idle attempts
    (`Interrupted`, `Abandoned`, `Committed` and `Published`, plus unlocked `Active` attempts,
    which are crash leftovers treated as `Interrupted`) older than the retention (24 h default),
    cleans orphan `*.tmp*` files under the attempt's `pages/` directory, reclaims leftover
    `deleting-*` directories after the retention, reclaims old `quarantine-*` directories (a fresh
    or locked one is kept), and removes emptied task-key directories. Locked active attempts are
    never reclaimed. A fresh `Published`/`Committed` attempt stays until the retention or an LRU
    eviction. In-process sweeps are serialized.
  - **Sweep lock footprint:** the global spool root lock is held only for cheap structural work —
    snapshotting the task/attempt directory names, then a short validation/mutation pass, and a
    final empty-task-directory pass. Expensive read-only inspection (page-directory byte totals and
    latest-write times, orphan temp discovery, quarantine/deleting stats) runs outside the lock in a
    separate phase. Before cleaning or renaming an attempt the mutation pass probes its lock without
    writing or creating it (`PageSpoolAttemptLock.TryProbe` — no owner stamp, truncate or fsync;
    real ownership acquisition through `TryAcquire`/`Acquire` still writes the stamp), revalidates
    the cheap `STATE`/journal/`pages` mtime/length sentinels captured during inspection so an
    attempt mutated or adopted concurrently is left alone, deletes orphan temps while the probe is
    held, and disposes the probe before any directory rename. Recursive deletes run outside the root
    lock. `STATE`/manifest reads open with read/write/delete sharing so a concurrent read in one
    sweep does not make a rename fail on Windows (`UnauthorizedAccessException`/unreadable `STATE`
    reads conservatively as `Active`).
  - **Accounting:** the sweep captures its accounting-version baseline while the Phase 1 snapshot
    root lock is still held, so an attempt created and committed just after the snapshot cannot be
    baked into the baseline and overwritten. The sweep reconciles the process-local approximate byte
    total only when no concurrent accounting change happened since that snapshot; otherwise it
    applies just its own deletion delta to the live value, so a concurrent commit or adoption during
    a sweep is never overwritten. Prune subtraction is atomic with the rename under the same root
    lock, so a sweep reconciling before or after the rename cannot double-subtract; negative deltas
    (prune or sweep) are clamped at zero. The reconciled figure is an approximation between sweeps.
  - `SpoolSoftLimitBytes` (default 16 GiB; `0` disables soft-limit cleanup) is a process-wide soft
    ceiling on the bytes held by the whole spool. When the spool is over it, the sweep evicts idle
    attempts (`Interrupted`, `Committed`, `Published`, `Abandoned`) oldest-touched first until it is
    back at the low-water mark of 80% of the limit. Active attempts (locked by another owner) are
    **never** evicted. If one candidate cannot be renamed/deleted the sweep logs the failure once
    and continues with the remaining idle candidates. If every remaining attempt is active and the
    spool is still over the limit, the sweep logs a warning and new attempts are refused
    (`PageSpoolCapacityException`; the server answers gRPC `Unavailable` so the worker retries) — it
    never deletes active work.
  - `MaxSpoolBytesPerTask` (default 8 GiB) remains the per-task hard ceiling; the soft limit is
    process-wide and does not replace it.
  - In-memory approximate byte accounting is reconciled on every sweep; per-attempt commits keep it
    approximately current between sweeps.
  - **Single-replica / advisory-lock assumption:** exclusion relies on advisory `FileShare.None`
    locks on `.page-spool.lock` and `attempt.lock`. They are sufficient for the supported
    single-replica deployment (one server process on one host) and must not be treated as a
    cross-host distributed lock. Multi-replica deployment is still **unsupported** (see below).
- **Symptom to watch for:** a container whose `/tmp` is a tmpfs (RAM-backed) can still exhaust host
  memory when the spool is large, even within the soft limit; set `SpoolDirectory` to a real disk
  volume. A chapter repeatedly returning `Unavailable` while the spool is over target means every
  remaining attempt is active and the limit needs raising or the disk/volume needs checking.

## Local whole-CBZ spool, grouping and observed feedback

- **Where:** `OnnxUpscaleEngine.RewriteCbzAsync`, `PageGroupingPlanner`,
  `PagePlanBuilder` and `PagePlanTracker` (`Shared/Services/Upscaling/Spool`).
- **Current behaviour:** only encoded output pages are spooled. The preprocessing temp CBZ,
  decode/extract scratch files and source snapshots remain ephemeral; the final archive is still
  assembled into a sibling temp file next to the destination and published atomically.
- **Grouping:** metadata for the plan is collected during the preprocessing decode (no second full
  decode); where that is unavailable the planner falls back to the shared header-only reader
  (`PageImageHeaderReader`) with dimensions and an unknown grayscale flag and low confidence (the
  local engine deliberately keeps every header-only read low confidence; the streamed worker trusts
  a definitive one-band/`Bw`/`Grey16` header). Pages are grouped by the provisional plan key built
  by the shared `PagePlanBuilder` (grayscale/mode, dimensions, scale, output format/backend/precision,
  model hint from the shared provisional-hint resolver). Groups execute in first-occurrence order and
  keep original index order within a group; low-confidence pages stay sequential/singletons, and when
  no group is reused the planner falls back to sequential order. Output pages always keep the
  original index order and names. `PagePlanTracker` owns the plan order, the processed set, and the
  observed-session feedback: when an observed session key disagrees with the planned model hint, the
  remaining pages are replanned; `PageGrouping` disables grouping. The local planner plans the entire
  chapter in one plan and ignores `PageLookahead`, which bounds only the streamed worker's lookahead
  window. The spool source fingerprint is the
  full SHA-256 of the raw source when the source path (or the run's private snapshot) is readable
  — including when a validated prefetch input is used — and only falls back to
  `prefetch|{length}|{ContentSampleHash}` when that raw source file is unavailable.

## Worker lookahead, grouping and capability handshake

- **Where:** `PageStreamClient.FetchPlannedPagesAsync`, `PagePlanBuilder`, `PagePlanTracker`,
  `PageImageHeaderReader`, `ProvisionalModelHintResolver`, `UpscalingCapabilities` and
  `ServerCapabilities`.
- **Lookahead and grouping:** `PageLookahead` (default 12) bounds how many pages ahead the worker
  fetches and preprocesses as one window. Within each window pages are grouped by their provisional
  plan key and yielded to the local engine in the planned order; the next window is only requested
  after the consumer pulls past the last page of the current one. Metadata comes from the
  preprocessing decode already performed for each page (final dimensions and grayscale); where
  preprocessing is disabled or produced no metadata the worker falls back to the shared header-only
  reader (`PageImageHeaderReader`, dimensions without decoding pixels, grayscale definitive only when
  the header says one band / Bw / Grey16; anything else is low-confidence and stays a singleton).
  The key and order are built with the same `PagePlanBuilder`/`PagePlanTracker` and
  `ProvisionalModelHintResolver` as the local engine, so equal metadata/context produce equal keys.
  The worker plan context uses the resolved backend (`IOnnxSessionFactory.GetEffectiveBackend()`)
  and `ResolveUseFp16(resolvedBackend)` exactly like the local planner when the injected session
  factory is available (production registers/injects `IOnnxSessionFactory`), and the canonical
  extension token from `MangaJaNaiWorkerClient.ToExtension` (e.g. `.webp`, not the enum name
  `Webp`), so equal backend/precision/format produce equal plan keys on both paths. Without a
  factory (used only in tests) it falls back to the configured backend and `UseFp16 ?? false`
  without probing host GPU/Vulkan capability.
  `PageGrouping=false`, `PageLookahead=1`, or an old server that does not advertise durable spool
  support (manifest `DurableSpool` flag or negotiated capability) keeps the legacy single `GetPages`
  stream in manifest order. There is no server-issued scheduling control plane; a failure or
  cancellation stops further windows. The worker's plan is per window and is not re-planned after an
  observed mismatch (the worker does not report an observed engine session key back); the shared
  `PagePlanTracker` supports that feedback if it is ever propagated, and the engine's own session
  cache still keys the next page correctly.
- **Attempt id and compatibility:** the manifest carries an attempt id, which the worker echoes on
  every page and detection upload. A stale/conflicting attempt id is rejected non-terminally
  (`Retry`, request a new manifest); duplicate uploads that are byte-identical are idempotent. The
  capability handshake is additive on `CheckConnection` (`UpscalingCapabilities`: `DurableSpool`,
  `AttemptBoundUploads`, `SessionMetrics`, `PageUpscaleMetadata`) with the protocol version at 4 (`RequestUpscaleTask` was retired in favor of `RequestUpscaleTaskWithHint`)
  and range-overlap compatibility: an old server (0 capabilities) with a new worker keeps the legacy
  empty attempt id and sequential streaming; a new server accepts an empty attempt id from an old
  worker and keeps the legacy path.
- **Per-page upscale metadata:** when `PageUpscaleMetadata` is negotiated, the worker attaches the
  page's execution metadata (model, dimensions, preprocessing decisions, completion time) to the
  **final chunk of each page upload only** — a page whose upload is truncated never commits metadata
  for bytes the server never received. The server treats the worker as a peer, not a trusted source:
  every field is sanitized rather than validated (an undefined model number, a non-positive
  dimension or a non-finite smart-downscale factor degrades to "unknown" instead of failing the
  upload), the page index always comes from the chunk itself, and the execution side is always the
  worker. The record is journaled with the spooled page (a replacement commit replaces it, a
  byte-identical duplicate keeps the existing one; the journal's flat per-page shape is unchanged),
  so assembly after a resume or adoption keeps the journalled metadata. A metadata-complete,
  archive-aligned streamed run writes the strict schema-2 per-page `upscaler.json` marker into the
  assembled archive. Pages without metadata — a legacy worker, or the capability not negotiated —
  get a degraded record (index, worker side, completion time) in the per-page rows, and degraded
  pages (or a non-aligning page set) produce a legacy profile-only v1 marker rather than a partial
  schema-2 marker; the rows are persisted only after
  the publish/mark succeeds and are a projection the marker sync can rebuild. See
  [Per-page upscale metadata](PER_PAGE_UPSCALE_METADATA.md) for the marker schema, the database
  mirror and the startup backfill.
- **Session metrics:** when `SessionMetrics` is negotiated, a manifest carries the optional
  `spool_committed_bytes` (the attempt's committed total, including pages adopted by a resumed
  manifest) and `spool_max_task_bytes` (the server's resolved per-task hard budget). The worker logs
  committed/max/remaining once per manifest, fails terminally before fetching if the committed total
  already reached the budget while pages remain, and before uploading a page refuses terminally when
  its actual output size plus the committed total (discounting a replaced page) would exceed the
  budget, so it never sends bytes the server would reject. A legacy server, an unnegotiated
  capability, or a missing/non-positive field keeps the previous behaviour (server-side rejection).
  These are spool byte-accounting figures, not ONNX Runtime session statistics.

## Worker upload backlog (Finding 5) — fixed

`PageStreamClient` now bounds the in-flight upload backlog with a semaphore (`UploadBacklogLimit`)
acquired in the page-done callback and released after each upload, so a fast GPU on a slow link
pauses the worker instead of accumulating a whole extra copy of the chapter on disk. Temp usage is
O(backlog), not O(chapter).

## Manifest deadline vs. inline assembly (Finding 10)

- **Where:** `PageStreamClient.ManifestDeadline` / `UpscalerConfig.ManifestTimeout` and the
  manifest-complete branch in `UpscalingDistributionService.Pages` (which assembles the CBZ inline
  before replying).
- **Current behaviour:** the deadline is configurable (`ManifestTimeout`, default 10 minutes). The
  manifest normally returns immediately, but when a chapter is already fully spooled the server
  assembles the final CBZ inside the call; a chapter large enough to exceed the configured deadline
  on slow storage still gets a transient `DeadlineExceeded`, so the worker requeues and the assembly
  is retried (and can eventually fail the chapter).
- **Symptom to watch for:** a large already-spooled chapter repeatedly re-streaming or failing with
  deadline errors, with assembly log lines spanning more than `ManifestTimeout`.
- **Direction:** separate "the chapter is complete" from "the CBZ has been assembled": answer the
  manifest immediately and finalize asynchronously (the worker returns and the server completes the
  task), so the deadline stops covering the assembly at all.

## Preprocessing failure classification (Finding 12) — fixed

`ImageResizeService` now surfaces infrastructure faults (missing/mis-versioned libvips) instead of
swallowing them, keeps the original only for a page it cannot decode, and exposes `VerifyReady`
(probed at worker startup) so a broken worker fails fast. Preprocessing is also server-owned: the
effective options are folded into the server-computed content identity (see the H2 note below), so
a change resets the spool and the worker's engine identity no longer varies with its local config.

## Permanently unreadable repair source consumes the retry budget — fixed

`DistributedUpscaleTaskProcessor` now counts consecutive transient preparation failures per repair
task (`transientPreparationFailures`). A source that reports `PageDifferenceResult.ReadFailed` is
still re-offered on the same 10 s interval, but the streak is incremented on each deferral and the
task is failed once it reaches its `RetryFor` budget, so a permanently unreadable source can no
longer defer for ever. A readable source and every terminal exit clear the streak. The counter is
process-local, matching the repair state beside it and the supported single-replica deployment.

## Residual medium items

- **Permanent local I/O faults burn a chapter per retry (M6).** `ClassifyStreamingFailure` maps every
  `IOException`/`UnauthorizedAccessException` to transient, so a read-only or full worker filesystem
  re-fetches and re-upscales the missing pages up to the restart cap. Direction: distinguish
  `DiskFull`/read-only (terminal) from truly transient I/O (the errno is platform-specific, so this
  needs care).
- **Equal size+mtime source edit can loop (M7).** `Assemble` restarts when the archive changed, but
  `ResolvePageContextAsync` caches descriptors keyed on size+mtime, so a content change preserving
  both never invalidates the cache and the restart repeats to the cap. Direction: fold a cheap
  content signal (or the source's inode/ctime) into the cache key.

## Smaller known items

- `SplitDetectionLayout.Root` is mutable public process-global state that redirects the detector
  paths and the detector identity hash; make it internal/injected so tests can run in parallel.
- `UpscalingDistributionService.Pages` allocates per page in a couple of upload paths and encodes
  detection JSON twice.
- A repair whose missing-page set became empty between preparation and delegation restarts
  (Unavailable) rather than completing, so it can cycle up to the restart cap.
- `RequestTaskRequest.prefetch` / `RequestUpscaleTaskWithHint` are now a no-op hint logged at Debug.
- The engine identity samples three 64 KiB windows per model file, so a same-size weight change
  confined between the windows is not detected.
- Cross-instance mutual exclusion for a chapter is process-local (see `TaskQueue.AcquireChapterGateAsync`);
  a multi-replica deployment needs a DB-level conditional claim. **Single-replica is the supported
  deployment today**: the queue is in-memory, the chapter gate and `PageContextCache` are
  process-local, and the spool's advisory file locks are not a cross-host distributed lock, so a
  multi-replica deployment can run conflicting chapter tasks. Treat multi-replica as unsupported
  until a DB-level conditional claim (or equivalent) replaces the gate.
- `IPageSpoolStore` returns the mutable concrete `PageStreamSession` and omits `Remove`/`SweepStale`,
  so it is a test seam rather than a distributed abstraction. The spool itself is durable across
  restarts but still bound to one replica. Direction: return an opaque handle plus an immutable
  snapshot and move budget/gate access behind store methods (or rename it to say "single-replica").
- `AtomicFileReplacement` documents a "sibling temp" invariant but does not enforce it; a temp on
  another volume silently degrades the move to a copy.
- `ImageResizeService` format conversion writes new-extension bytes and moves them over the original
  path, so the extension no longer matches the content (only safe because the engine sniffs magic
  bytes).
- Metadata handling uses case-sensitive `.cbz` checks and treats a missing `.cbz` as "no differences"
  (both repair paths now guard `File.Exists` on the source before analysing, so a missing original
  fails terminally instead of rebuilding an empty archive).
- `ArchiveEntryNameGuard.IsSafeEntryName` rejects absolute and Windows drive-absolute (`C:\`, `C:/`) entry
  names but deliberately keeps a drive-relative `C:evil.jpg` or an NTFS alternate-data-stream
  `page.jpg:evil`, because a colon is legal on Linux and rejecting it silently dropped legitimate
  pages. The server never extracts by entry name; a third-party Windows extractor reading a produced
  CBZ could resolve such a name outside the target directory.
- `IPageSpoolStore.WritePageAsync`/`CommitPage` are public but production-unused (test-only), and
  `TryCommitPage`'s `size = 0` default is a budget footgun.
- The streaming inactivity allowance keeps a documented 15-minute floor that the local whole-CBZ
  path does not have, so the two paths kill a wedged engine on different schedules.
- An identity-raced manifest can pair new descriptors with the old identity while the old session is
  still `Assembling`; it self-heals via a `GetPages` `FailedPrecondition` at the cost of extra
  restart round-trips.
- Detection stem-collision handling and detection-upload exception classification are inconsistent
  with the upscale path (both preserve the spool, so safe).
- Optional observed session metrics (`UpscalingCapabilities.SessionMetrics`) are implemented as
  manifest spool byte accounting (`spool_committed_bytes`/`spool_max_task_bytes`); the worker logs
  them and fails fast on an over-budget upload. The local engine's observed-session feedback is still
  not propagated back to the streamed worker planner, so that path does not replan on a mismatch.
- On host shutdown the in-process upscale worker terminates gracefully via `CancellationToken`.

## Architecture follow-ups (still open)

- Extract a `PageContextResolver` (identity/descriptor/DB/archive work) out of the ~1900-line RPC
  partial and return a result type instead of null-means-transient.
- Decompose `PageStreamClient` (fetch stream / upload queue / progress reporter / work directory) and
  `PageStreamSpool` (session registry / page writer / zip assembler / sweeper).
- A single `TaskQueue.TryBeginChapterTaskAsync(task, onDefer)` owning gate + conflict check + claim
  (the conflict rule itself is now handled by `UnifiedTaskScheduler` / hierarchical entity locks).
- A real engine-fingerprint seam (`IEngineFingerprint`/`IRuntimeInfo`) instead of the static
  `EngineIdentity`; the engine constant and backend are now hashed, but the seam would make them injectable and testable.

## Architecture follow-ups

The page-streaming work rested on duplicated discipline that has largely been extracted. The
remaining items are deliberately deferred.

Done:
1. **`PageManifestBuilder`.** The descriptor builders and identity computers moved out of the RPC
   service into `PageManifestBuilder`. (A `PageIdentity` value object is still a possible refinement.)
2. **One restart/retry taxonomy.** `PageStreamDisposition` + `PageStreamRejections` and a single
   shared `PageStreamRestartException`; the wire `terminal` bool is mapped in one place.
3. **`IPageSpoolStore`.** The store seam exists and states the single-replica constraint once; the
   concrete `PageStreamSpool` is the durable-across-restarts, single-replica implementation.
4. **`AtomicFileReplacement`.** The "build a sibling temp → atomic move → sweep stale temps" pattern
   is single-sourced for split apply and the streamed-chapter assembly (the repair assembly now uses
   it too).
5. **`RemoteTaskProcessor` lifecycle seam.** `ITaskClaimSource`, `KeepAlivePump` and
   `SoftFailureTracker` make the loop testable without live gRPC.
6. **One finalize pipeline.** `PageStreamFinalizer` owns the complete→assemble→finalize ladder for
   the two upload handlers and the manifest-complete branch.
7. **Typed engine identity + one profile mapper.** Assessed and left as-is. The profile is mapped in
   two places (`ToProtoProfile` on the server, `GetProfileFromResponse` on the worker), but they are
   inverses that *fail loudly* on divergence — the server maps an unknown enum to `Unspecified` and
   the worker throws on `Unspecified` — so the "must agree" hazard is limited. A contract test
   (`UpscalerProfileWireMappingTests`) now drives the server mapper through real protobuf bytes into
   the worker mapper for every format, scale and method; the mappers remain intentionally separate
   because their generated protobuf types live in separate assemblies (sharing them would need
   compiling the proto once with `GrpcServices="Both"`, pulling the ASP.NET Core gRPC server stack
   into Shared and removing the cross-assembly wire-compatibility guard the integration tests
   rely on). A typed identity value object would be a modest readability win at broad churn. Not
   worth the coupling here.
8. **Shared preprocessing fingerprint and JSON contract.** The preprocessing fingerprint material
   moved into `ImagePreprocessingFingerprint` (used by both the server streamed manifest identity and
   the local whole-CBZ pipeline) and `SharedJsonContext` now owns `ImagePreprocessingOptions` for
   both server serialization and worker deserialization (`WorkerJsonContext` removed). A non-empty
   malformed `preprocessing_json` now fails the task loudly instead of silently preprocessing under
   the worker's own config; an empty/missing field still falls back for legacy servers.
9. **Shared archive page selection and output naming.** `ArchivePageEnumerator` owns the
   supported/safe/unique/natural-order entry selection, folder-preserving extension replacement and
   `stem_1.ext` collision disambiguation used by the server's upscale/detection manifests and the
   local whole-CBZ planner. Repair keeps its own flat-stem, case-insensitive semantics.

The timeout floor and failure classifications remain deliberately separate; they were not unified
here.
