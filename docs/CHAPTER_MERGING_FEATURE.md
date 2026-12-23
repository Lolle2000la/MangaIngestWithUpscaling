# Chapter Part Merging Feature

## Overview
This feature allows automatic merging of chapter parts (e.g., Chapter 22.1, 22.2, 22.3) into single chapters (Chapter 22) during manga ingestion. The feature is configurable at both library and series levels and includes full revert capability.

## Configuration

### Library Level
- Navigate to Library settings in the web interface
- Check "Merge Chapter Parts" to enable merging for all series in the library
- This setting applies to all manga series unless overridden at the series level

### Series Level  
- Individual manga series can override the library setting
- Series-level setting takes precedence over library setting
- Allows fine-grained control per manga series

## How It Works

### Chapter Detection  
- Uses regex pattern to identify chapter parts: `(\d+(?:\.\d+)*)`
- Groups chapters with the same base number (e.g., 22.1, 22.2, 22.3 all belong to Chapter 22)
- **Supports flexible consecutive sequences**:
  - Can start with base number: `22 → 22.1 → 22.2`
  - Can start with .1: `22.1 → 22.2 → 22.3`
  - Special case base + .2: `22 → 22.2`
  - Special case can continue: `22 → 22.2 → 22.3 → 22.4`
- **Prevents merging of non-consecutive or special chapters**: Won't merge gaps like `22.1, 22.3` or special chapters like `5, 5.5`

### Merging Process
1. **Planning**: Groups parts by base number, validates consecutive sequences and computes a plan (new merge, extend existing merged chapter, or rebuild when parts are added out of order). Planning/UI pre-plans probe only merge-capable candidates (shared-base groups with at least two parsed parts, existing merged bases, ingest candidate bases) with a light archive probe (existence, ZIP page entries and ComicInfo metadata); they never hash archives or decompress page payloads.
2. **Journaled Publish**: A held library mutation session validates the plan against the fresh original-archive index, strict-probes only the actionable/selected candidate inputs and target facts under that session, rejecting structurally invalid archives before any journal, target or database change, and writes a durable sibling merge journal. For plans that build upscaled content (`MergeUpscaledParts`/`RebuildUpscaledParts`), strict facts are requested for every expected upscaled source and upscaled target path, including paths that are absent at planning: absent upscaled source facts are propagated and an upscaled source that was absent at planning and appears before the writer is refused ("appeared after planning") rather than accepted unvalidated, while one that remains absent still downgrades to clear-and-requeue as before. An absent upscaled target's facts are not propagated as non-null expected-target fields (no expected pre-hash/page facts), so the writer keeps its "no validated expected target" guard active: an upscaled target that is already present when the writer preflights is refused as a pre-existing upscaled target without validated planning facts, and one that appears after writer preflight is refused by the post-build expected-absent target check ("appeared after planning"); a legitimately absent new upscaled target is still created. Plans that clear upscaled state and requeue a full upscale (`ClearUpscaledAndRequeue`) do not strict-validate the structure/content of outdated upscaled targets/sources: they proceed even when those archives are corrupt, missing or changed as of the snapshot, and clean up the outdated upscaled archives after commit; the writer still captures one immutable presence/symlink/hash snapshot of the outdated upscaled target before the journal and consumed-file build (never strict-validating the archive), and an entry that appears, disappears, changes or becomes a symbolic link after that capture is refused before update-phase/backup/publish. Those clear plans still guard the paths (resolved under the allowed roots, rejecting path escapes and symbolic-link mutations/consumption) but do not require a readable valid archive before deleting or replacing it. The exclusive chapter write gate and mutation permit cover all merge source paths (normal and upscaled member sources, target-row source and additional consumed ingest sources) alongside the target and upscaled target, so an in-process rewrite of a source serialises with the merge; the role→path enumeration behind that gate is shared with the planning probe (`ChapterMergeArchiveRoleResolver`), so gate and probe cannot drift into different views of which archives a plan touches. Under the held session the writer strict-validates sources/targets and compares recomputed source/target hashes and page facts — including the pre-existing upscaled target archive and upscaled member sources for upscaled-building plans — against the planning facts before writing the journal, backup or target. It then re-verifies every member source immediately before opening it for copy (hash always; page names/count only when the matching bytes are not already covered by a trusted strict preflight validation), re-verifies that source hash after its pages are copied (and again after the first source's ComicInfo copy), re-verifies the existing target hash after staging, and verifies the upscaled target against the one immutable snapshot captured at writer preflight (build plans) or before the journal and consumed-file build (clear/downgrade plans) — presence, symlink state and hash must still match — before any update-phase/backup/publish, and finally re-verifies every copied member source hash once more immediately before updating the journal or backing up; a source/target or upscaled source/upscaled target content swap after planning (including between writer preflight and copy), a pre-existing unvalidated upscaled target on a build-upscaled plan, or any mismatch fails closed with no target/backup/database changes and removes the pre-publish journal/staging temp. Resulting part hashes and member-source consumed-file hashes are the actual bytes verified in preflight and confirmed unchanged through the copy rechecks. Target-row and additional consumed candidates are hashed when the consumed-file list is built for the journal (the target-row source is usually also a member source and passes through those copy rechecks, while additional consumed candidates are never copied), and every recorded consumed-file hash is re-validated by the recovery guard before post-commit deletion, which leaves a changed or unhashed file in place. For `ClearUpscaledAndRequeue` plans the normal member sources are still copied and rechecked, but outdated upscaled target/source paths skip strict validation and pre-publish hash rechecks; they are only path/symlink guarded, hashed for the journal consumed list, and deleted after commit only if that recorded hash still matches. The writer then stages the merged archive beside its target, moves any pre-existing target to a durable backup, publishes atomically, and revalidates staged and published archives.
3. **Database Commit**: The chapter graph and `MergedChapterInfo` are saved in one transaction; the journal operation id recorded in the resulting original parts is the committed-merge witness. Only after the commit are backups, staging temps and consumed part files deleted through the recovery mutation guard.
4. **Stored Paths & Targets**: Output paths derive from the stored relative paths of the chapter rows. A merge either targets a new chapter, extends/rebuilds an existing merged chapter, or merges into an existing base chapter in place (base chapter + parts, where the base part keeps the target archive's own path).
5. **Additions & Latest Protection**: Parts can be appended to an existing merged chapter; additions/rebuilds of an already-merged chapter are not blocked by the latest-chapter rule, and out-of-order additions trigger a full rebuild in chapter-number/page-range order. Only new merge groups follow the latest-chapter exclusion and retroactive merging rules below.
6. **Metadata Preservation**: Stores original part metadata, page ranges, content hashes and operation ids for revert capability.

### Page Ordering
- Uses natural string sorting algorithm for correct page order within each part
- Handles both numeric (1, 2, 10) and alphanumeric (1a, 1b, 2) sequences  
- Pages are **concatenated** by part: all pages from Chapter 22.1, then all pages from Chapter 22.2, etc.
- Within each part, pages are sorted naturally by filename

## Database Schema

### New Tables
- **MergedChapterInfos**: Tracks merged chapters for revert capability
  - Links to original Chapter record
  - Stores JSON of original chapter parts (title, file path, page count)
  - Records merge timestamp

`OriginalChapterPart` JSON fields are additive: `OriginalRelativePath`, `OriginalChapterId`, `ContentHash` and `OperationId` are serialized in the existing JSON column without an EF migration. Legacy records with null hashes/fields remain readable and are handled as legacy comparison evidence.

### New Columns
- **Libraries.MergeChapterParts**: Boolean flag for library-level setting
- **MangaSeries.MergeChapterParts**: Nullable boolean for series-level override

## Revert Capability

### Automatic Tracking
- All merge operations are automatically tracked in the database
- Original chapter metadata is preserved in JSON format
- Includes original titles, file paths, and page counts

### Revert Process
- The `ChapterPartMerger.RestoreChapterPartsAsync()` method restores merged chapters into individual CBZ files and recreates the original chapter rows in the same database transaction.
- **Classic restore staging**: `ChapterPartMerger.RestoreChapterPartsAsync` stages every restored part archive into a private sibling temp under the chapter gate/permit only (capturing the merged-archive snapshot, target pre-states and the after-staging hook), then releases the chapter scopes, acquires its library session and re-acquires the chapter gate/permit under the held gate to revalidate the merged snapshot, targets, staged facts and protected originals, mark once, and publish ordinary parts then the base-in-place replacement last. Publish rollback removes only verified published parts, staging temps are always cleaned, and the owned session publishes its version while releasing the gate; a swap between staging and publishing fails closed with no target change. `ChapterMergeRevertService` staging tracks and cleans created directories under the library's normal and upscaled roots (`[NotUpscaledLibraryPath, UpscaledLibraryPath]`), recording only directories it actually creates (never pre-existing empty ones). The legacy unguarded path stages then publishes under the chapter gate only (no library session or version publication); its unguarded `RestoreChapterPartsAsync` staging overload is production-live for revert staging (not dead).
- **Base-in-place revert**: When the base part has the merged archive's own filename, the merged archive is moved to a durable sibling backup and the restored base part takes the target path; the journal records `RestoredInPlacePartHash` (and `UpscaledRestoredInPlacePartHash` for upscaled content).
- **Journals & Retry**: A revert writes a durable journal before any destructive write. A committed revert deletes the merged row and inserts the restored rows; the revert commit witness requires the merged chapter row to be absent plus the exact set of expected restored rows (expected file name and relative path, same manga/library, created at or after the journal creation time, none carrying a `MergedChapterInfo`), and an incomplete/ambiguous witness is `Unknown` so files and journal stay untouched. Forward recovery verifies restored part hashes and coverage before cleaning backups, and removes the journal only after cleanup succeeds. A failed revert can be retried; pending recovery runs before a new revert.
- **Legacy page metadata**: Stored parts with empty `PageNames` remain supported (restored page names are generated from the canonical page index/extension). Revert orders stored parts by their page ranges (`StartPageIndex..EndPageIndex`), so legacy out-of-order stored chapter numbers still restore pages in page-range order. Out-of-order additions to an existing merged chapter are rebuilt in sorted order rather than extended in place.
- **Upscaled consistency**: Upscaled merged archives and restored upscaled parts follow the same journal/backup/restore rules. `upscaler.json` is written into restored upscaled parts pre-commit (under the held session and protected-original guard), then their final hashes (each `RestoredUpscaledParts` entry and `UpscaledRestoredInPlacePartHash`) are recomputed and recorded in the journal before the database save, so backup deletion and forward recovery verify the final persisted bytes. Only pre-existing individual upscaled parts (not newly restored by the revert) receive post-commit metadata writes. Missing or unverifiable upscaled parts preserve the archive and their task/metadata work is recorded as post-commit recovery actions.
- **Fail-closed recovery and journals**: A journal moves through `Prepared`, `TargetBackedUp`, `Published`, `DbCommitted`, `Cleanup` and `Completed` phases; recovery decisions are computed from the durable record fingerprints, observed file contents and database witness, not from the phase alone. The database witness is tri-state: `NotCommitted` (proven by a fresh database context, rolls back), `Committed` (proven, rolls forward) or `Unknown` (no independent witness, reports `NeedsAttention` and leaves the journal and files untouched). Malformed/foreign journals are left untouched and reported as `NeedsAttention`; a journal that disappeared is `LeftUntouched`. Recovery applies only verified guarded actions: it may delete a published target, restore a backup, clean staging/backups/consumed files or invoke required post-commit work. If a guard refuses an action, a later action fails, a required post-commit handler is unavailable/fails, or cleanup cannot complete, the outcome is `NeedsAttention` and the journal is retained for retry; earlier verified cleanup actions may already have been applied, so `NeedsAttention` means "needs operator attention", not "nothing was changed". Every file mutation is revalidated against a fresh original-archive index under the held library mutation gate; root identity, backup/staging sibling naming, restored-part evidence and configured-root ingest evidence are checked fail-closed, and cleanup only removes the journal once no action/post-commit error remains. An unresolved `NeedsAttention` journal also makes library/manga/chapter integrity scans and orphan scans fail closed for that scope before any legacy cleanup, chapter repair, missing-row commit or orphan adoption; startup recovery reports `NeedsAttention` and leaves the journal and files untouched.
- **Created-directory cleanup**: when allowed roots are supplied, `CreateDirectoryTracked` confines recording to directories it actually creates that are strictly under those supplied allowed roots (a pre-existing empty directory is never recorded or removed); passing `null` keeps the historical unfiltered recording, which only the unguarded classic `ChapterPartMerger` merge path does because it has no library root in scope (production-dead/test compatibility). Guarded merge staging and `ChapterMergeRevertService` staging pass their known library roots (`ChapterMergeRevertService` passes `[NotUpscaledLibraryPath, UpscaledLibraryPath]`). Staging-created destination directories are recorded in the journal (journaled merge) or cleaned by the staging phase itself (revert staging, which does not populate journal `CreatedDirectories`) and cleaned after journal removal on every rollback recovery — including pre-publish and cancellation failures — and a retry after a crash between target deletion and journal removal runs the same cleanup. A `NeedsAttention` pre-publish rollback whose publish phase never started safely removes the journal and then runs that cleanup too. Batch/offline recovery retains the rolled-back records and runs the shared cleanup after every sibling journal has recovered, reclaiming shared staging-created directories in the same batch once all siblings roll back; the coordinator propagates the union of staging-created directories to sibling staged writes/journals before publishing, and disposes unpublished staged temps before rollback recovery so they cannot mask an empty directory. Removal is empty-only, non-recursive, deepest-first and bounded to the recorded/supplied allowed roots, rejecting invalid/relative/volume roots, symlinks and non-empty directories; old schema-2 journals without `CreatedDirectories` are a safe no-op. Cross-run residual: if the creator journal is recovered/deleted in an earlier batch while a sibling journal remains, a later sibling-only recovery (for example an old journal without `CreatedDirectories`) leaves the shared created directory retained (documented and pinned by a test).

## Important Notes

### Latest Chapter Exclusion
- **New merge groups only**: The latest-chapter rule excludes creating a *new* merge group whose base is the latest chapter in the series (no known chapter has a greater base). It does not block additions or rebuilds of an existing merged chapter: appending a new part to an already-merged base still extends/rebuilds it even when that base is latest. Manual/UI flows can opt in to including latest chapters (`IncludeLatestChapters` / the confirmation dialog); the planner itself only applies the exclusion when that option is false.
- **Retroactive merging**: When new chapters are ingested, previously unmerged parts are checked and a new merge group is formed once its base is no longer the latest. A group that stays latest remains unmerged.
- Example: If Chapter 23.1 and 23.2 are the latest parts, their new merge group is not created until Chapter 24+ is ingested, at which point Chapter 23 parts will be merged automatically. If Chapter 23 is already an existing merged chapter, a later 23.3 addition to that merged base is still allowed.

### Library Mutation Gate Tradeoff
- **Accepted tradeoff**: merge/revert writers hold the library-wide `LibraryMutationSession` across validation, journal write, backup, publish, database save and cleanup (with exclusive chapter write gates covering the target and every merge source path) so the journal, versioned original-archive index, protected-original state and database/delete state stay atomic and recoverable through commit and rollback. Expensive archive staging/packing runs **outside** the library gate under the chapter write gate/permit only — journaled merge staging, revert restored-part staging, classic `ChapterPartMerger` merge/restore two-phase staging, metadata staging and ingest source preparation — then the flow acquires the held library session and revalidates before marking/publishing: snapshot/stamp currency and root coverage, protected originals, fingerprints, page sets, source/target snapshots and staged facts are rechecked under the reacquired gate, and any swap or mismatch fails closed with no journal, backup, target, database row or mutation-version change (a refusal never bumps the version). Journal writes, backups, atomic publishes, database commit and cleanup remain under the held session. This is an accepted tradeoff, not an oversight; any future optimization that moves more work outside the gate must revalidate and retry under the held gate before journal/publish/commit.

### Archive Fingerprint Threat Boundary
- **Sampled probe flows (metadata staging, split apply, repair merge, ingest source preparation)**: `ArchiveMutationBoundary.TryProbeReadableArchive`, `SplitApplicationService.TryProbeSourceArchive`, `RepairService.TryProbeRepairTarget` and `IngestProcessor.CaptureIngestSourceProbe`/`TryReadIngestFileProbe` use the archive probe fingerprint: file length + last-write/creation timestamps + the SHA-256 of a head+tail sample (first 4 KiB and last 4 KiB, ≤ 8 KiB total). No full-file hash is computed for these flows or claimed for them.
- **Full-file hash flows (journaled merge, revert, classic merge/restore, recovery guard/post-commit recovery)**: these compute full-file SHA-256 content hashes (`ContentHash.ComputeSha256HexAsync`) plus page/symlink/structural facts for sources, targets and staged/consumed archives, so they do not share the sampled head/tail blind spot.
- **Cooperative in-process contract**: For the sampled probe flows, another cooperative writer, scan or mutation must change the length, a timestamp or bytes within the sampled head/tail to be detected. Neither mechanism is a cryptographic integrity/authenticity guarantee or adversarial tamper detection, and neither detects cross-process advances beyond the mutation-version stamp model.
- **Deliberate blind spot (sampled probe only)**: A same-length, same-timestamp change to bytes outside the sampled head/tail is intentionally outside the sampled probe's cooperative contract and can go undetected in those flows; the full-file-hash merge/revert/classic/recovery flows do not share that blind spot.

### File Format Support
- Currently supports CBZ (Comic Book ZIP) format
- Maintains image quality and metadata during merge operations
- Preserves original file structure within archives
- **Shared image extension policy**: page discovery in merge, add-parts and archive validation uses one predicate (`ImageConstants.IsSupportedImageFileName`). Supported page extensions are `.jpg`, `.jpeg`, `.png`, `.webp`, `.bmp`, `.tif`, `.tiff` and `.avif`; `.tif`/`.tiff` are accepted consistently, while `.gif` is deliberately rejected because the strict validator/magic detector does not support it.
- **Strict structural validation**: merge sources and pre-existing targets, including upscaled member sources and pre-existing upscaled targets when the plan builds upscaled content (`MergeUpscaledParts`/`RebuildUpscaledParts`), must pass `ChapterArchiveValidator.TryValidateAllUsablePages` before publication (supported non-empty, CRC-valid, structurally framed pages and at least one usable page). Planning uses the light probe, so a structurally invalid candidate may still appear in a light plan; execution re-probes only actionable/selected inputs and targets strictly under the held session, including upscaled target/source archives for upscaled-building plans, and refuses before journal/target/database changes, preserving all inputs. For upscaled-building plans, strict facts are collected for every expected upscaled source and target path, including absent ones, so an absent upscaled source that appears after planning is refused instead of being accepted unvalidated; an absent upscaled target is not passed to the writer as non-null expected-target facts, so an upscaled target already present at writer preflight is refused by the "no validated planning facts" guard, one that appears after writer preflight is refused by the post-build expected-absent check, while an absent target stays absent for a legitimate new upscaled merge and an absent upscaled source still downgrades to clear-and-requeue when it remains absent. `ClearUpscaledAndRequeue` plans do not strict-validate the structure/content of outdated upscaled archives and clear/delete/requeue them even if corrupt, missing or changed as of the pre-publish snapshot, but their paths are still resolved, gated and path/symlink guarded, and they skip the pre-publish expected-facts hash rechecks for those outdated upscaled archives while recording their consumed-file hashes from the immutable snapshot and re-validating them before post-commit deletion; an outdated upscaled target that appears, disappears, changes or becomes a symbolic link after the snapshot is still refused before update-phase/backup/publish. Under the held session and with all merge source paths (normal + upscaled member sources, target-row source and additional consumed ingest sources) covered by the exclusive chapter write gate and mutation permit alongside the targets, the writer re-verifies each member source hash before opening it for copy (repeating the strict page validation only when the matching bytes are not already covered by a trusted preflight validation), re-hashes it after the copy (including after the first source's ComicInfo copy), re-verifies the old target hash after staging and verifies the upscaled target against the one immutable snapshot captured at preflight or before the journal build — on build, downgrade and clear plans alike — before backup/publish, and re-verifies all copied member sources once more before updating the journal/backup/publish; any post-planning content swap (including between writer preflight and copy) or mismatch fails closed, rolls back pre-publish journal/staging without target/backup/database changes, and records the verified actual bytes for resulting parts/member consumed files, with target-row/additional consumed candidates hashed at journal build and revalidated when consumed. The journaled writer validates staged and published archives again.

### Integration Points
- Integrated into the main ingestion pipeline (`IngestProcessor`)
- Works with existing upscaling workflow
- Compatible with all existing metadata handling

## Usage Examples

### Example 1: Standard Consecutive Parts Starting with .1
```
Before: Chapter 22.1.cbz, Chapter 22.2.cbz, Chapter 22.3.cbz
After:  Chapter 22.cbz (contains all pages from parts)
```

### Example 2: Sequence Starting with Base Number
```
Before: Chapter 22.cbz, Chapter 22.1.cbz, Chapter 22.2.cbz
After:  Chapter 22.cbz (merged, contains pages from all three)
```

### Example 3: Special Case (Base + .2)
```
Before: Chapter 22.cbz, Chapter 22.2.cbz
After:  Chapter 22.cbz (merged, contains pages from both)
```

### Example 4: Special Case Continuing as Regular Sequence
```
Before: Chapter 22.cbz, Chapter 22.2.cbz, Chapter 22.3.cbz, Chapter 22.4.cbz
After:  Chapter 22.cbz (merged, contains all pages in order)
```

### Example 5: Mixed Chapters (Some Merge, Some Don't)
```
Before: Chapter 21.cbz, Chapter 22.1.cbz, Chapter 22.2.cbz, Chapter 23.5.cbz, Chapter 24.cbz
After:  Chapter 21.cbz, Chapter 22.cbz, Chapter 23.5.cbz, Chapter 24.cbz
Result: Only 22.1 and 22.2 merged (consecutive), 23.5 remains separate (special chapter)
```

### Example 6: Non-Consecutive Parts (No Merge)
```
Before: Chapter 22.1.cbz, Chapter 22.3.cbz (missing 22.2)
After:  Chapter 22.1.cbz, Chapter 22.3.cbz (unchanged - not consecutive)
```

### Example 3: Latest Chapter Protection & Retroactive Merging
```
Initial state: Chapter 20.cbz, Chapter 21.1.cbz, Chapter 21.2.cbz
Result: No merging occurs (Chapter 21.2 is the latest)

After Chapter 22.1 is ingested:
Result: Chapter 21.1 and 21.2 are automatically merged into Chapter 21.cbz
Final state: Chapter 20.cbz, Chapter 21.cbz, Chapter 22.1.cbz

After Chapter 23.cbz is ingested:
Result: Chapter 22.1 remains unmerged (only 1 part), but now Chapter 22.1 could be merged if Chapter 22.2 appears later
```

## Technical Implementation

### EF Core ValueComparer
- The `OriginalParts` property uses a strongly-typed `List<OriginalChapterPart>` with JSON conversion
- EF Core ValueComparer is configured to properly detect changes in the collection
- Includes proper `Equals()` and `GetHashCode()` implementations for change tracking

### Key Classes
- **ChapterMergeCoordinator**: Drives planner-driven journaled merge flows, merges in place or into existing merged chapters, and coordinates rename/ingest integration.
- **ChapterMergePlanner / ChapterMergeSnapshotBuilder**: Pure planning over chapter rows/merged metadata; handles new merges, additions, out-of-order rebuilds and base+part targets.
- **ChapterMergeJournal / ChapterMergeJournaledWriter**: Durable journal schema, process-wide pending-journal cache, and atomic staged publish with backup + journal lifecycle.
- **ChapterMergeJournalRecovery / ChapterMergePendingRecovery**: Crash recovery, database-commit witness, rollback/roll-forward actions and pending-journal discovery (startup, rename, move, integrity scan). Volume roots and malformed/forged journal paths are never scanned or trusted. Under-gate recovery retries with combined roots when fresh journals add configured ingest roots (bounded).
- **ChapterMergeRecoveryMutationGuard**: Shared fail-closed gate for every recovery delete/move/write: root identity (normal vs upscaled, configured additional/ingest roots only), staging temp naming/sibling binding, restore evidence and configured-root ingest evidence.
- **ChapterPartMerger**: Merge/revert part extraction and restore with protected-original and path-identity validation.
- **ChapterMergeRevertService**: Journaled revert including in-place base part replacement and post-commit cleanup.
- **MergedChapterInfo**: Entity tracking merge operations.
- **NaturalStringComparer**: Ensures proper page ordering.

### Related Integration Rules
- **Orphan scan**: A stray merged output with sibling part rows is not adopted as a plain chapter; ordinary orphans are still adopted. A target that exists without a chapter row and has a pending merge journal is reported as an orphan conflict/needs-recovery instead of being overwritten.
- **Rename integration**: Chapter/path renames recover pending merge/revert journals first and respect stored relative paths and protected originals. Rename, library-move and chapter-metadata edits use a shallow, directory-scoped journal probe (only the library root, the affected series/chapter directories and rename target directories); when it finds a journal it runs full library recovery, otherwise unrelated deep journals are left for startup/integrity recovery.
- **Pending journal discovery & cache**: merge/ingest execution and library-scoped recovery recover all pending journals under the configured library roots (plus recorded additional ingest roots) under the held library mutation session before planning. Pending-journal probes and recovery enumeration cache their per-root/per-directory result keyed by the journal invalidation epoch and the affected directory/path generation; journal writes, updates and deletes advance the generation of the immediate parent directory and containing registered roots, then incrementally patch still-valid cached root and directory-scope entries, so the root cache survives repeated merge journals without a full-tree walk per merge and unrelated roots keep their cached answer. Coordinator pre-probes (`HasPendingJournals`/`HasPendingJournalInDirectoryScopes`) may use that cache without forcing; library-scoped recovery (`RecoverLibraryAsync`) forces a fresh scan both for its pre-gate root choice and again under the held gate, and when a coordinator pre-probe indicated pending journals its under-gate recovery also forces a fresh scan (when it indicated none, the non-forcing under-gate enumeration reuses that cached result unless an app-mediated journal write/delete advanced/patched the cache). Because a coordinator pre-probe can reuse a cached empty result, a raw external crash journal in a live process may be missed by that cached probe until a forced recovery/startup/integrity scan rediscovers it. Startup/integrity full scans force a fresh scan so raw external crash journals are discovered. A journal discovered under the gate whose recorded additional root is not covered by the acquired session causes both library-scoped recovery and coordinator recovery to retry with the combined union of roots (bounded attempts, currently 4) and otherwise fail closed for attention, preserving the journal and files.
- **Root rules**: Configured library roots and ingest roots are normalized and deduplicated by proven directory identity. Invalid paths and filesystem/volume roots are rejected everywhere (library roots, ingest roots, journal roots) and never scanned for journals. A configured ingest root fails closed when it is equal to or physically aliases either library root, or its identity cannot be verified (same path, possible alias, or unknown); distinct ingest roots, including directories nested under a library root, are accepted. Library roots that resolve equal/aliased or unavailable fail closed for mutation and recovery. Journal `AdditionalRoots` are trusted only when they match a configured ingest path, and symlinked directories escaping a root are never traversed or mutated (a contained symlinked directory resolving strictly inside the resolved root is followed only within that root, and journal files that are symbolic links are skipped).
- **Legacy unguarded branch**: The production DI registers the guarded `ChapterPartMerger`; the coordinator's legacy unguarded branch (including the old `AddPartsToExistingMergedChapterAsync` path and legacy `MergeChaptersAsync`/`MergeSelectedChaptersAsync` fallbacks when no guarded merger is injected) is retained only for compatibility, is not journaled/crash-safe, and its classic coordinator entry points/`IngestProcessor` legacy blocks/classic unguarded `ChapterPartMerger` merge wrappers are explicitly commented `COMPATIBILITY-ONLY (production-dead)`. The unguarded `ChapterPartMerger.RestoreChapterPartsAsync` staging overload is production-live for revert staging (not dead). Production and tests use the guarded planner-driven journaled flows.

### Consecutive Part Validation
- **AreConsecutiveChapterParts()**: Validates chapter sequences with flexible rules
- **Flexible starting points**: Sequences can begin with base number (22) or first decimal part (22.1)
- **Base number rules**: If present, base number must be first and can be followed by .1 or .2
- **Consecutive requirements**: After the starting point, all parts must increment by exactly 0.1
- **Special case handling**: `22 → 22.2` is valid and can continue as `22 → 22.2 → 22.3 → 22.4`
- **Gap detection**: Rejects sequences with missing parts (e.g., `22.1, 22.3` missing `22.2`)
- **Invariant-culture parsing**: Chapter number parsing and formatting use `CultureInfo.InvariantCulture` (`ChapterNumberHelper.TryParseChapterNumber`/`FormatChapterNumber`), so `5.1` is always five-point-one even under comma-decimal UI cultures (`de-DE` etc.) rather than being read as 51. Comparisons use the 0.001m decimal tolerance.
- **Special chapter protection**: Prevents merging non-standard decimals (e.g., `5, 5.5` where `5.5` is an extra chapter); a chapter part must be a single decimal digit > 0 after the base (e.g., `2.3`, not `2.0` or `2.10`).

### Service Registration
```csharp
builder.Services.RegisterScoped<IChapterPartMerger, ChapterPartMerger>();
```

### Configuration Integration
- Library settings UI updated with merge checkbox
- Database migrations applied for new schema
- Full integration with existing ingestion pipeline

## Migration Information
- Migration: `20250724195008_AddChapterMerging`
- Database: SQLite with JSON column support
- Compatibility: Works with existing PostgreSQL configurations
- The additive `OriginalChapterPart` JSON fields (`OriginalRelativePath`, `OriginalChapterId`, `ContentHash`, `OperationId`) require **no EF migration**; legacy `OriginalParts` rows without them remain readable.

This feature provides a robust solution for managing manga chapter parts while maintaining full data integrity and revert capabilities.
