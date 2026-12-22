# Remote Worker Configuration

The remote worker is a separate application that can be run on a different machine to offload the resource-intensive task of image upscaling from the main application. This allows you to run the main application on a lower-power machine and have a dedicated, more powerful machine for processing.

## How it Works

The remote worker communicates with the main application over gRPC. The main application sends upscaling tasks to the remote worker, which then executes them and sends the results back.

## Configuration

The remote worker is configured via the `appsettings.json` file located in the `MangaIngestWithUpscaling.RemoteWorker` directory.

The important configuration sections are:

```json
{
  "WorkerConfig": {
    "ApiKey": "YOUR_API_KEY",
    "ApiUrl": "https://your-main-app-url:port"
  }
}
```

- `WorkerConfig:ApiKey`: This is the secret key used to authenticate with the main application's API. You can find the API key in the main application's UI under **`https://your-main-app-url:port/Account/Manage/ApiKeys`**.
- `WorkerConfig:ApiUrl`: This is the URL of the main application's API. HTTPS is strongly recommended; an `http://` URL works too (gRPC h2c) as a deliberate choice for a trusted LAN, and the worker logs a startup warning that the API key then travels in cleartext. If you are running the remote worker on a different machine, you will need to change this to the IP address or hostname of the machine running the main application.

In addition, you can use environment variables to override the settings in `appsettings.json`. The environment variable names are prefixed with `Ingest_`, for example, `Ingest_WorkerConfig__ApiKey` and `Ingest_WorkerConfig__ApiUrl`. Configuring the upscaling is done in exactly the same way as in the server. 

The worker also has its own [quiet hours](./QUIET_HOURS.md): a `QuietHours` section stops it from
requesting new upscale tasks during a local-wall-clock schedule (a daily window, or several windows
with per-weekday `Days`, read in `TimeZone` when that is set) while a task it is already streaming
finishes normally. Each worker configures this independently of the server, and the server's own
quiet hours never prevent this worker from fetching.

## Communication

The remote worker communicates with the main application over gRPC, which requires HTTP/2. HTTPS is strongly recommended: modern reverse proxies, when configured for HTTPS, will typically use HTTP/2 automatically for clients that support it, so ensure your reverse proxy hosting the main application has HTTPS and HTTP/2 enabled. A plain `http://` URL is also accepted (gRPC h2c), but the worker logs a startup warning that the API key travels in cleartext on such a connection — reserve it for a trusted LAN.

## Page streaming

Upscaling a chapter is streamed **page by page**. The worker fetches only the source pages the server is still missing, feeds them to the local upscaler as they arrive, and uploads each upscaled page as soon as it is written. The server spools the pages and assembles the final CBZ, so a dropped connection resumes at the first missing page instead of re-downloading and re-upscaling the whole chapter. Page streaming is the only transfer mode: whole-CBZ transfers are no longer supported by the worker or the server API, so **the worker and server must be upgraded together**. To make that explicit, the worker and server exchange an incrementing **protocol version** on connect (see `UpscalingProtocolVersion`): the server rejects a worker whose version is outside its supported range, the worker rejects a server whose version is outside its own, and a worker too old to send a version is rejected on connect rather than left to fail with `Unimplemented` on every task. A skewed `Unimplemented` response is treated as transient rather than a task failure.

The same `CheckConnection` handshake carries additive optional capability bit flags (`UpscalingCapabilities`: `DurableSpool`, `AttemptBoundUploads`, `SessionMetrics`), each side intersecting with what it supports; the protocol version stays 3 and the range-overlap check remains the compatibility guard. A peer that advertises none (`0`) is legacy: a new worker talking to an old server keeps the legacy wire shape (empty attempt id and sequential streaming), and a new server accepts an empty attempt id from an old worker and keeps its legacy path. When `SessionMetrics` is negotiated, the manifest's optional `spool_committed_bytes` (the attempt's committed total, including resumed pages) and `spool_max_task_bytes` (the per-task hard budget) let the worker log the session's byte accounting, fail terminally before fetching when the budget is already exhausted, and refuse before uploading a page whose actual output size would exceed the budget (these are spool byte figures, not ONNX Runtime session statistics).

Committed pages live in a **semi-durable, journalled spool** under the server's `UpscalerConfig.SpoolDirectory` (default `{temp}/mangaingestwithupscaling/page_spool`), in a stable sanitized task-key directory (safe logical key `server-{taskId}` stored as `k-server-{taskId}`, unsafe keys hashed as `h-{sha256}`) and an `attempt-{utcTicks}-{guid}` subdirectory holding the manifest, journal, state, attempt lock and `pages/page_*.bin` files. The journal record is the sole commit point: a page is flushed to disk, renamed into place, and only then journalled. The next manifest adopts a matching attempt — including after a server restart — and resumes at the first missing page; an attempt whose source/pipeline/engine identity or page set changed gets a fresh attempt beside the abandoned one. On adoption the last structurally valid journal record per page is authoritative; a superseded record for a replaced page does not invalidate it, and a page whose file is missing/mismatched is dropped without discarding other valid pages. The manifest's attempt id is echoed on every page and detection upload; a stale or conflicting attempt is rejected non-terminally (the worker requests a new manifest), and byte-identical duplicate uploads are idempotent. The spool is swept at startup and hourly: stale `Interrupted`/`Abandoned`/`Committed`/`Published`/unlocked-`Active` attempts older than 24 h are removed (locked active attempts are never reclaimed), and a soft process-wide limit (`SpoolSoftLimitBytes`, default 16 GiB, `0` disables) evicts idle attempts oldest-touched first down to 80% of the limit — active locked attempts are never evicted, and if the spool stays over target new work is refused (`Unavailable`, retry). Graceful shutdown marks open attempts `Interrupted` and releases their locks; a successful publish marks the attempt `Published` and leaves it for TTL/LRU cleanup. The durability contract is process-crash recovery: file bytes and journal records are flushed to disk, but portable .NET APIs do not guarantee directory-entry/rename durability across power loss (see [Page streaming limitations](PAGE_STREAMING_KNOWN_LIMITATIONS.md)).

Within the worker, `PageLookahead` (default 12) bounds the fetch/preprocess window: the worker requests one window of missing pages via `GetPages`, reuses the final dimensions and grayscale that preprocessing already learned for each page (falling back to a header-only read — dimensions without decoding pixels, grayscale definitive only when the header says so — when preprocessing is disabled or produced no metadata), groups pages by their provisional plan key, yields them to the local engine in the planned order, and only then requests the next window. The plan key, header-only fallback reader, provisional model hint and plan state are shared with the local whole-CBZ engine (`PagePlanBuilder`, `PagePlanTracker`, `PageImageHeaderReader`, `ProvisionalModelHintResolver` in `MangaIngestWithUpscaling.Shared/Services/Upscaling/Spool`), so the two paths cannot drift; the local engine still differs in treating every header-only read as low confidence and in feeding observed-session feedback back into its plan. `PageGrouping=false`, `PageLookahead=1`, or an old server that does not advertise durable spool support (manifest `DurableSpool` flag or negotiated `DurableSpool` capability) keeps the legacy single `GetPages` stream in manifest order. There is no server-issued scheduling control plane; a failure or cancellation stops further windows. The plan is per window and is not re-planned after an observed mismatch (the worker does not report an observed session key back); the local engine's session cache still keys each page correctly. Preprocessing options are server-owned and sent in the manifest (`preprocessing_json`); the worker preprocesses each fetched page accordingly and reuses the metadata from that decode for grouping.

A transient transport failure (the server being briefly unreachable, or a request deadline) does **not** fail the task: the worker stops sending keep-alives and the server requeues the chapter with its spool intact, so the worker resumes at the first missing page — provided the re-dispatch reaches the same replica (a requeue is a fresh delegation; see the replica-affinity note below). The same non-terminal **restart** applies when the chapter's content, profile or engine changed mid-stream, when a request hits a replica without the spool, when a requested page is no longer in the source archive, when an attempt id is stale/conflicting, or when the local storage fails (a full disk or a flaky mount) — the spool is preserved in every one of those cases. Only a deterministic failure — for example a corrupt source archive or an invalid request — is reported as a task failure, which clears the spool. A page the engine cannot upscale fails the chapter rather than being replaced with its source bytes (the whole-CBZ path fails the chapter the same way).

Every worker computes an opaque **engine identity** from its upscaler models, resolved accelerator backend, and build (and detector model, for split detection) and sends it with the manifest and with each uploaded page. The server records the identity the chapter is spooled with: a manifest from a different engine **resets** the spool to the current identity so the chapter restarts cleanly on the new engine, and a page produced by a different engine is rejected. A chapter therefore cannot be assembled from pages produced by different models, backends or builds. Preprocessing is server-owned and folded into the server-computed content identity instead, so it is deliberately not part of the worker's engine identity. (The upscaler models are fingerprinted by relative path, size and a 64 KiB sample from the head, middle and tail of each file, so a same-size weight swap that diverges past the first window is still detected; the cross-device exclusion of the selected GPU is best-effort.)

The worker's local session cache is fed advisory next-use hints from the engine (cleared at chapter end) and is not controlled by the server. Preloading is optional and off by default (`Upscaler:PreloadSessions`): on CUDA with an effective cache capacity above 1 it may build one upcoming session at a time, outside the cache lock, only when a free or evictable unhinted slot exists — never evicting hinted or leased sessions — gated by measured VRAM slack (skipped when the estimate is unknown or insufficient), cancellable, and never delaying a foreground acquire. See [Upscaling Memory Model](UPSCALING_MEMORY_MODEL.md).

Because the spool's session state and advisory locks are local to the server replica that owns the task, **all of a chapter's page RPCs must reach the same server instance**: the manifest, the page fetches and the page uploads have to share one replica. Durable resume covers a restart of that same server (same spool directory); a different replica has no session for the chapter and rejects the upload non-terminally. Do not put page streaming behind a load balancer that spreads individual RPCs across replicas — that makes a chapter never complete. Keep each worker pinned to one replica (sticky sessions, a direct connection, or a single-replica deployment).

## Running the Remote Worker

To run the remote worker:

1.  Ensure you have the .NET runtime installed on the machine that will run the worker.
2.  Build the `MangaIngestWithUpscaling.RemoteWorker` project.
3.  Copy the build output to the machine where you want to run the worker.
4.  Modify the `appsettings.json` file with the correct `ApiKey` and `ApiUrl`.
5.  Run the `MangaIngestWithUpscaling.RemoteWorker` executable.

The remote worker will then connect to the main application and be ready to receive upscaling tasks.

There are prebuilt binaries available in AppImage format for Linux and a Windows executable. You can find these in the GitHub Release assets.

The universal worker image ships only the CPU and WebGPU execution providers, so an NVIDIA GPU in that image falls back to WebGPU (or CPU); use the CUDA worker image to get the NVIDIA providers (see [GPU Backend Configuration & Docker Flavors](./GPU_BACKEND_CONFIGURATION.md)). The **Velopack/release worker builds** (the AppImage and Windows executable above) are published the same way — `velopack-release.yml` does not pass `-p:OnnxRuntimeFlavor=Cuda` — so they also ship CPU + WebGPU only. A CUDA host running one of those uses WebGPU; use the CUDA image when you need the NVIDIA providers.

Note that you need to configure the remote worker either with a `appsettings.json` file in the same directory as the executable or by using environment variables as described above.