# MangaIngestWithUpscaling Development Instructions

**ALWAYS** reference these instructions first and fallback to search or bash commands only when you encounter unexpected information that does not match the info here.

## Overview

MangaIngestWithUpscaling is a **Blazor-based web application** designed to **ingest, process, and automatically upscale manga images**. The project consists of three main components:
- **Main Web Application** (MangaIngestWithUpscaling): Blazor server with MudBlazor UI
- **Shared Library** (MangaIngestWithUpscaling.Shared): Common services and models
- **Remote Worker** (MangaIngestWithUpscaling.RemoteWorker): Standalone upscaling worker for distributed processing

## Working Effectively

### Prerequisites
- .NET 10.0 SDK (REQUIRED - .NET 9/8 will not work)

### Bootstrap, Build, and Test the Repository

The repository has one git submodule, `native/av1gpu` (the native CUDA wrapper source, also published at
<https://github.com/Lolle2000la/MangaIngestWithUpscaling.AvifGpu>). The CUDA Dockerfiles no longer compile
it: they download a pinned prebuilt `libavifgpu.so` release asset instead. A fresh clone still needs
`git submodule update --init --recursive` before running tests, because `AvifGpuSelectionTests` reads
`native/av1gpu/wrapper/avifgpu.h`; the CI workflows that run the Shared.Tests suite (`dotnet.yml`,
`dotnet-main.yml`) check it out with `submodules: recursive`.

**CRITICAL TIMING EXPECTATIONS:**
- **NEVER CANCEL** any build or dependency installation commands
- **Build commands may take 30+ seconds** - always set timeout to 120+ seconds

```bash
# 1. Install .NET 10.0 SDK (if not installed). dotnet-install.sh is tracked in this repository, so
#    run it from the checkout instead of downloading it again.
chmod +x dotnet-install.sh
./dotnet-install.sh --channel 10.0 --install-dir ~/.dotnet
export PATH="$HOME/.dotnet:$PATH"

# 2. Restore dependencies (~24 seconds - NEVER CANCEL)
dotnet restore MangaIngestWithUpscaling.sln
# Build takes ~24s. Set timeout to 120+ seconds.

# 3. Build the solution (~23 seconds - NEVER CANCEL)  
dotnet build --no-restore MangaIngestWithUpscaling.sln
# Build takes ~23s. Set timeout to 120+ seconds.

# 4. Build Remote Worker separately (~1 second)
dotnet build --no-restore src/MangaIngestWithUpscaling.RemoteWorker
```

### Run the Applications

**Main Web Application (Development Mode):**
```bash
# ALWAYS use RemoteOnly mode for development to run upscaling on the remote worker
export Ingest_Upscaler__RemoteOnly=true
dotnet run --project src/MangaIngestWithUpscaling
# Application starts on: http://localhost:5091 and https://localhost:7211
# NEVER CANCEL during startup - may take 30-60 seconds for database setup
```

**Remote Worker:**
```bash
dotnet run --project src/MangaIngestWithUpscaling.RemoteWorker
# Requires configuration in appsettings.json with ApiKey and ApiUrl
```

**Alternative Configuration (for local ML functionality):**
```bash
# Enable local ONNX upscaling
export Ingest_Upscaler__UseCPU=true
export Ingest_Upscaler__RemoteOnly=false
dotnet run --project src/MangaIngestWithUpscaling
```

**NVIDIA GPU (CUDA):**

The ONNX Runtime flavour is a *build-time* property, not a runtime setting. The default build ships the
CPU runtime plus the WebGPU execution provider and no CUDA provider at all, so an NVIDIA host running it
falls back to WebGPU and logs `CUDA execution provider is not enabled in this build`. Select CUDA by
passing the property to the build:

```bash
dotnet run --project src/MangaIngestWithUpscaling -p:OnnxRuntimeFlavor=Cuda
```

`OnnxRuntimeFlavor` is an ordinary MSBuild property, so MSBuild's own rules apply: it can also come from
the environment (`OnnxRuntimeFlavor=Cuda dotnet run …`), and the csproj default only fills it in when
nothing else has. A **launch profile cannot set it**: `launchSettings.json` has no MSBuild-property
field, and its `environmentVariables` reach the launched process rather than the build that precedes it
(measured — a profile set the variable for the app while the build still resolved `Cpu`). The
`https (CUDA)` and `http (CUDA)` profiles therefore set `PreferredGpuBackend=CUDA` for the app and carry
`OnnxRuntimeFlavor=Cuda` as the hint for a build environment that already has it; the build itself still
needs the property from the command line or the environment. In an IDE that builds without that
environment the reliable route is the IDE's own global MSBuild properties — in Rider that is
*Settings → Build, Execution, Deployment → Toolset and Build → MSBuild global properties* — set to
`OnnxRuntimeFlavor=Cuda`, which then applies to every build of the solution on that machine.

Prefer CUDA on an NVIDIA card rather than relying on WebGPU: the WebGPU EP works there, but the split
detector's per-window cost is far above the figure the AMD measurement left behind — a 2048-row window
of the shipped model grew the process by 2724 MiB on WebGPU and 2040 MiB on CUDA on an RTX 5070 Ti,
against ~0.373 MiB per row from a page pass on an RX 9070 XT. On a 16 GB card a batch of four such
windows exhausts it, and on WebGPU that failure arrives as a Dawn consequence message rather than as an
allocation error.

## Validation

### ALWAYS run through these validation steps after making changes:

1. **Build Validation:**
   ```bash
   dotnet build --no-restore -t:Rebuild MangaIngestWithUpscaling.sln /warnaserror
   # Must complete without errors in ~23 seconds
   ```
   `-t:Rebuild` is what makes this check mean anything. An incremental build skips the projects it
   considers up to date and does not re-emit their diagnostics, so a warning-as-error that CI catches
   passes locally. That is not hypothetical: an xUnit analyzer rule (`xUnit1051` — a `Wait`/`Join`
   overload that accepts a `CancellationToken` and was not given
   `TestContext.Current.CancellationToken`) passed a local incremental build, passed again in the
   incremental solution build that followed it, and failed the CI build. A `-t:Rebuild` reports it
   immediately.

2. **Format Code:**
   ```bash
   dotnet csharpier format src/ test/ tools/ # Or even just the modified files
   # Only ever commit formatted code
   ```

3. **Application Startup Test:**
   ```bash
   export Ingest_Upscaler__RemoteOnly=true
dotnet run --project src/MangaIngestWithUpscaling
   # Should start and show: "Now listening on: http://localhost:5091"
   ```

4. **Web Interface Test:**
   - Navigate to http://localhost:5091
   - Should see login page with navigation menu
   - Should be able to register new user account

5. **Remote Worker Build Test:**
   ```bash
   dotnet build --no-restore src/MangaIngestWithUpscaling.RemoteWorker
   # Should complete in ~1 second
   ```

6. **Test Suite (If you make logic or backend changes, or add features):**
   - **ALWAYS build and run tests if applicable and valuable for your changes.**
   - All test projects have "Tests" in their name.
   - To run all tests in the solution:
     ```bash
     dotnet test --solution MangaIngestWithUpscaling.sln --filter-not-trait Category=Download
     ```
     Don't run download tests unless you have a specific reason. They can take very long.
   - To also run the main test project against PostgreSQL (Testcontainers, Docker required):
     ```bash
     TEST_DB_PROVIDER=postgres dotnet test test/MangaIngestWithUpscaling.Tests/MangaIngestWithUpscaling.Tests.csproj --filter-not-trait Category=Download
     ```
   - To also run the UI test project against PostgreSQL (see [UI tests](#ui-tests-bunit)):
     ```bash
     TEST_DB_PROVIDER=postgres dotnet test test/MangaIngestWithUpscaling.Tests.UI/MangaIngestWithUpscaling.Tests.UI.csproj --filter-not-trait Category=Download
     ```
   - If you add new features or make changes that affect logic, consider writing new or updating existing tests.
   - Ensure tests pass before PR or merge.
   - Unless specified differently, tests should be written using xUnit v3, NSubstitute, and bUnit if testing Blazor components.

## UI tests (bUnit)

`MangaIngestWithUpscaling.Tests.UI` runs against SQLite by default and against PostgreSQL with
`TEST_DB_PROVIDER=postgres`. Each test class registers one `ApplicationDbContext` as a singleton so
the bUnit renderer and the test method share it.

**Known issue: the PostgreSQL pass can hang intermittently.** The run stops after the first skipped
test with no further output. A captured dump shows the test class's disposal blocked in
`DbContext.DisposeAsync` → `RelationalConnection.ResetStateAsync` → `NpgsqlConnection.CloseAsync` →
`NpgsqlDataReader.Close`, waiting for a PostgreSQL backend message: the shared context still has a
query in flight when the test disposes it. SQLite never hits this because closing its connection is
local and synchronous.

- Reproduces only on the PostgreSQL pass, and more readily on a low-core machine (~1 in 4 on CI,
  rarer on a fast one). Running the main PostgreSQL pass immediately before the UI pass, pinned to
  4 CPUs (`taskset -c 0-3`), reproduces it quickly.
- Diagnose by collecting a dump of the **test host** (not the `dotnet test` CLI) while it is stuck:
  ```bash
  dotnet-dump collect -p <host-pid> -o hang.dmp
  dotnet-dump analyze hang.dmp -c "dumpasync" -c "clrstack -all" -c "exit"
  ```
  The host process is
  `test/MangaIngestWithUpscaling.Tests.UI/bin/Debug/net10.0/MangaIngestWithUpscaling.Tests.UI`.
- Fixed in `TestDatabaseHelper.TestDbContext.DisposeAsync` by dropping the database **before**
  disposing the context: the drop terminates the context's backend connection, so the context close
  cannot block on the in-flight reader. Sharing one `DbContext` between the renderer and the test is
  still the underlying design smell — a per-operation context would remove the race entirely — but
  the drop-order change is sufficient and much smaller. Moving the teardown onto the thread pool does
  **not** address it; that was tried and the hang came back.

## Commenting Guidelines

- Write comments where they add real value: explain **why** (the intent, rationale, or non-obvious behavior), not **what** (which is clear from the code itself).
- **Avoid comments that restate the code.** For example, `// increment i by 1` for `i++` is unnecessary.
- Use XML documentation comments (`///`) for public methods, classes, and APIs to clarify purpose, expected usage, and edge cases.
- Add inline comments for complex logic, workarounds, or critical decisions that aren’t obvious from the code.
- **Remove or avoid autogenerated comments** that simply repeat code structure or parameter names.
- Prefer clarity in code over excessive explanation in comments—well-named variables, methods, and classes reduce the need for comments.
- **Keep comments up to date** as code changes; outdated comments are worse than none.

## Localization Guidelines

- **Location**: All resource files (`.resx`) MUST be placed in the `Resources` directory within the respective project (e.g., `src/MangaIngestWithUpscaling/Resources`, `src/MangaIngestWithUpscaling.Shared/Resources`).
- **Structure**: The directory structure within `Resources` MUST mirror the source structure precisely (e.g., `Components/Account/Pages/Manage/ApiKeys.razor` -> `Resources/Components/Account/Pages/Manage/ApiKeys.en-US.resx`).
- **Naming**: ALWAYS use full ISO culture codes (e.g., `en-US`, `de-DE`, `ja-JP`). NEVER use 2-letter language codes (e.g., `de`, `ja`).
- **File Format**: Ensure all `.resx` files use the standard .NET XML header structure.
- **Cleanup**: Never leave `.resx` files in the source directories alongside the code files.

## Entity Conventions

- **Automatic timestamps**: Entities whose `CreatedAt`/`ModifiedAt` should be managed by `ApplicationDbContext.UpdateTimestamps` must implement `IHasCreatedAt` / `IHasModifiedAt` (`src/MangaIngestWithUpscaling.Shared/Data/Abstractions`). Entities whose timestamps are set manually must **not** implement them.
- **Library configuration**: Child entities of a `Library` that represent configuration (ingest paths, filter rules, rename rules) implement `ILibraryConfiguration` so that adding, updating or deleting one bumps the owning `Library.ModifiedAt`.

## Blazor + EF Core

- Never enumerate a `DbSet`/`IQueryable` directly in a render tree (e.g.
  `@foreach (var library in DbContext.Libraries)`). That runs a synchronous query during render, and
  on PostgreSQL it collides with any other query in flight on the same scoped `ApplicationDbContext`
  ("A second operation was started on this context instance before a previous operation completed").
  Materialize the data first in `OnInitializedAsync`/`OnParametersSetAsync` (or an async `MudTable`
  `ServerData`) and render from the result. `MudSelect` dropdowns are the usual offender.
- Never run a synchronous EF query from a property read in markup (e.g.
  `UserManager.Users.Any()`); compute it in an async lifecycle method instead.
- Never render a child editor that queries or mutates data while the parent's async load is still in
  flight on the circuit-scoped `ApplicationDbContext`; gate the child behind a loading state until
  the load completes, and pass loaded reference data (e.g. upscaler profiles) as parameters (or use
  a short-lived context instead of the scoped one).

## Logging schema

- The `Logs` table is **not** managed by EF migrations; the `Log` entity (`src/MangaIngestWithUpscaling.Data/LogModel/Log.cs`) is the source of truth for its shape.
- Adding, renaming or changing the nullability of a `Log` property requires updating `PostgresLogging.CreateTableSql`. For SQLite the table is created by the external `Serilog.Sinks.SQLite` sink; a guard test (`SqliteLoggingSinkTests`) pins the sink schema to the model.
- Log timestamps are stored in **UTC** on both providers; the SQLite sink is configured with `storeTimestampInUtc: true` so the UI can render them in the browser's time zone.
- The migrator copies tables and resets PostgreSQL sequences from hand-maintained lists in `DataMigrator`; update them when entities change. `MigratorTableCoverageTests` fails until they match the EF model.

## Project Structure

### Key Directories
```
/
├── src/
│   ├── MangaIngestWithUpscaling/          # Main Blazor web application
│   ├── MangaIngestWithUpscaling.Shared/   # Shared library (models, services)
│   ├── MangaIngestWithUpscaling.Data/     # EF Core entities, DbContexts, task queries
│   ├── MangaIngestWithUpscaling.Data.Sqlite/   # SQLite migrations
│   ├── MangaIngestWithUpscaling.Data.Postgres/ # PostgreSQL migrations
│   └── MangaIngestWithUpscaling.RemoteWorker/ # Remote upscaling worker
├── test/
│   ├── MangaIngestWithUpscaling.Tests/    # Unit tests for main app (dual-provider)
│   ├── MangaIngestWithUpscaling.Shared.Tests/ # Unit tests for shared lib
│   ├── MangaIngestWithUpscaling.RemoteWorker.Tests/ # Unit tests for worker
│   └── MangaIngestWithUpscaling.Tests.UI/ # UI tests
├── tools/
│   └── MangaIngestWithUpscaling.DbMigrator/ # SQLite <-> PostgreSQL data migration CLI
├── docs/                              # Documentation
└── .github/workflows/                 # CI/CD pipelines
```

### Important Files
- `MangaIngestWithUpscaling.sln` - Main solution file
- `.editorconfig` - Code formatting rules (comprehensive C# styling)
- `appsettings.json` - Application configuration
- `docker-compose.yml` - Container deployment configuration

## Configuration

### Development Configuration (appsettings.json)
```json
{
  "Upscaler": {
    "UseFp16": true,
    "UseCPU": false,
    "SelectedDeviceIndex": 1,
    "RemoteOnly": false,  // Set to true for development
    "PreferredGpuBackend": "Auto"
  }
}
```

### Local secrets (worker API key)

`WorkerConfig:ApiKey` is a per-developer secret and is deliberately **not** tracked in
`src/MangaIngestWithUpscaling.RemoteWorker/appsettings.Development.json`. Set it once with:

```bash
dotnet user-secrets set "WorkerConfig:ApiKey" "<key>" --project src/MangaIngestWithUpscaling.RemoteWorker
```

User secrets are read in Development only and are never deployed, so a standalone container (the
main deployment) is configured through `Ingest_WorkerConfig__ApiKey` or a mounted `appsettings.json`
instead — `Ingest_`-prefixed environment variables are already registered and need no code change.

### Environment Variables (for development)
- `Ingest_Upscaler__RemoteOnly=true` - Run the upscaling on the remote worker instead of locally
- `Ingest_Upscaler__UseCPU=true` - Force CPU backend
- `Ingest_DatabaseProvider=Postgres` - Select the database backend (`Sqlite` is the default; also accepts `sqlite3`, `postgres`, `postgresql`, `npgsql`; an unknown value fails startup instead of silently falling back)
- `Ingest_ConnectionStrings__DefaultConnection` - SQLite database path (SQLite only)
- `Ingest_ConnectionStrings__PostgresConnection=Host=…;Database=…;Username=…;Password=…` - Required when `Ingest_DatabaseProvider=Postgres`
- `Ingest_ConnectionStrings__LoggingConnection` - SQLite logs file (SQLite only; on PostgreSQL the logs live in the application database)

## Common Tasks

### Building Different Components
```bash
# Full solution build
dotnet build MangaIngestWithUpscaling.sln

# Individual projects
dotnet build src/MangaIngestWithUpscaling/
dotnet build src/MangaIngestWithUpscaling.RemoteWorker/
dotnet build src/MangaIngestWithUpscaling.Shared/
```

### Code Formatting
```bash
# Check formatting without changes
dotnet csharpier check src/ test/ tools/

# Apply formatting fixes
dotnet csharpier format src/ test/ tools/
```

### Database Operations
The application supports SQLite (default) and PostgreSQL with Entity Framework Core. Migrations are applied automatically on startup. See [Database Providers](./docs/DATABASE_PROVIDERS.md) for configuration and the SQLite ⇄ PostgreSQL migration tool.

Each provider owns its migrations in a separate assembly (`MangaIngestWithUpscaling.Data.Sqlite` / `MangaIngestWithUpscaling.Data.Postgres`). Scaffold a schema change for both providers with:

```bash
./scripts/create-dual-migration.sh <Name>
```

To verify a single provider's model and snapshot agree:

```bash
dotnet ef migrations has-pending-model-changes --project src/MangaIngestWithUpscaling.Data.Sqlite --startup-project src/MangaIngestWithUpscaling.Data.Sqlite --context ApplicationDbContext
dotnet ef migrations has-pending-model-changes --project src/MangaIngestWithUpscaling.Data.Postgres --startup-project src/MangaIngestWithUpscaling.Data.Postgres --context ApplicationDbContext
```

- Review generated migrations before committing. Data backfills must run **before** a column is dropped (see `AddMultipleIngestPaths`), and migrations that transform data should get a regression test that migrates to the previous migration, seeds old-schema data, then migrates forward (see `AddMultipleIngestPathsMigrationTests`).
- Data-backfill migrations must use provider-specific SQL (SQLite's `json_each` vs PostgreSQL's `jsonb_array_elements_text`).
- An "EF tools version is older than the runtime" warning is expected and harmless.

### Testing Scenarios

**After making changes, ALWAYS test these scenarios:**

1. **Fresh Build Test:**
   ```bash
   git clean -xdf # Cleans all untracked files including bin/ and obj/ folders
dotnet restore && dotnet build
   ```

2. **Application Startup:**
   ```bash
   export Ingest_Upscaler__RemoteOnly=true
dotnet run --project src/MangaIngestWithUpscaling
   # Wait for "Now listening on:" message
   ```

3. **User Registration Flow:**
   - Go to http://localhost:5091
   - Click "Register as a new user"
   - Create account and verify login works

4. **Remote Worker Communication:**
   - Build and run both main app and remote worker
   - Verify gRPC communication (requires API key setup)

5. **Test Suite (If you made relevant code changes):**
   - Run tests using:
     ```bash
     dotnet test --solution MangaIngestWithUpscaling.sln --filter-not-trait Category=Download
     ```
   - Add or update tests if your change introduces or modifies features/logic.

### Fast local test loop

Build once, then keep rerunning tests without paying for the build:

```bash
dotnet build MangaIngestWithUpscaling.sln
dotnet test --no-build --solution MangaIngestWithUpscaling.sln --filter-not-trait Category=Download
```

- `dotnet test --solution` runs the four test projects concurrently (wall time is the slowest
  project), so there is no need to launch projects in separate shells.
- For one class while iterating, use the xUnit v3 / Microsoft.Testing.Platform `--filter-class`
  option together with `--no-build`:
  ```bash
  dotnet test --no-build --project test/MangaIngestWithUpscaling.Tests/MangaIngestWithUpscaling.Tests.csproj --filter-class "MangaIngestWithUpscaling.Tests.Services.Analysis.SplitApplicationServiceTests"
  ```
  Prefix the command with `TEST_DB_PROVIDER=postgres` to run the same class against the
  Testcontainers PostgreSQL server; the first database test in a process starts the container,
  and the rest of the process shares it.
- Measured on a 32-core dev box: a no-op solution build is ~3 s; touching a `.cs` in the app is
  ~6–7 s, in `Shared` ~4 s, in a test project ~9 s. `-p:RunAnalyzers=false` saves only ~1 s and
  leaves `/warnaserror` blind to analyzer diagnostics, so don't use it as the default.
- Test databases are cloned from a schema template (see below), and the throwaway PostgreSQL
  container skips `initdb`'s fsync pass; avoid reintroducing per-test schema setup or durability
  work.

## Troubleshooting

### Common Issues and Solutions

**Build timeout issues:**
- Always set timeouts to 120+ seconds for builds
- Never cancel long-running operations

**Database migration errors:**
- Application creates SQLite databases automatically
- Check file permissions in working directory
- Migrations applied automatically on startup

### Performance Expectations
- **Restore**: ~24 seconds (NEVER CANCEL)
- **Build**: ~23 seconds (NEVER CANCEL) 
- **Remote Worker Build**: ~1 second
- **Application Startup**: ~10-30 seconds
- **First Run with ML**: Models downloaded automatically on first start (~30-60s)

## CI/CD Information

The project uses GitHub Actions for continuous integration:
- `.github/workflows/dotnet.yml` - Build validation for PRs, fanned out into the `format`, `test-sqlite`, `test-pg` and `test-pg-ui` test jobs plus the Docker image jobs (`containers-app`, `containers-worker`, `containers-compose`, `containers-arm64`). Each job restores and builds only what it runs (build artifacts are not uploaded between jobs) and NuGet packages are cached through `actions/setup-dotnet`. A first `changes` job classifies the PR's changed paths and gates every other job on them — with the exception of the workflow definition files themselves, which are never skipped (see below).
- `.github/workflows/dotnet-main.yml` - Main branch builds, using the same parallel layout (`test-shared`, `test-sqlite`, `test-pg`, `test-pg-ui`). `.github/workflows/remote-worker-main.yml` stays a single build job.
- `.github/workflows/*-release.yml` - Release builds

PR job gating is path-based: the `changes` job classifies the diff with
`scripts/ci/changed_areas.py` (a closed-world rule list — unrecognized paths force all jobs to run) and
each gated job runs only when its output is not explicitly `false` — the advisory `impact-report` job
below is the exception, keying off test-job results, never classifier outputs; a classifier failure or
missing output fails open and runs everything. `dotnet-main.yml` gates only the four `containers-*` cache warmers the
same way — its test jobs stay the unconditional full post-merge gate. The workflow definition files
(`.github/workflows/dotnet.yml`, `.github/workflows/dotnet-main.yml`) are deliberately not skipped:
the classifier maps them to all outputs so a workflow edit runs every job, while other `.github/`
metadata (actionlint config, copilot instructions, other workflows) is ignored. The classifier's own
unit tests (`scripts/ci/test_changed_areas.py`) run inside the `changes` job; when adding projects,
test projects or Dockerfile inputs, update the rules in `scripts/ci/changed_areas.py` and its tests
together.

The `changes` job additionally runs an **advisory** PR-impact prediction in shadow mode:
`scripts/ci/test_impact.py` computes an over-eager set of test methods a future test filter might
select — a fast token heuristic, **not** a gate — appends it to the step summary and uploads it as
the `impact-prediction` artifact. It never filters or skips tests; every test job still runs its full
suite. A final `impact-report` job runs only when a test job failed: the job's download-artifact steps
fetch the prediction and the TRX artifacts, `scripts/ci/impact_report.py` reads them from local paths
and reports which failing tests the prediction would have skipped (would-be false negatives). Its unit
tests (`scripts/ci/test_test_impact.py`,
`scripts/ci/test_impact_report.py`) run in the `changes` job. `dotnet-main.yml` is untouched — main
stays the full post-merge gate. If this prediction is ever turned into a gate, the residual
false-negative modes a mutation audit found must be addressed first. The heuristic carries broadening
policies for migrations/DbContext changes, top-level `Program.cs` startup wiring, `.resx` keys and
test infrastructure, but the audit still observed misses for: EF entity members outside those broad
paths (entities live under `LibraryManagement/`), DI/startup wiring outside `Program.cs`, `.resx` key
renames (old-side keys), test infrastructure used indirectly via constructors/helpers, and
test-class constructor wiring.

**Always ensure your changes pass:**
```bash
dotnet restore MangaIngestWithUpscaling.sln
dotnet build --no-restore -t:Rebuild MangaIngestWithUpscaling.sln /warnaserror
# Run tests if relevant changes are made
dotnet test --solution MangaIngestWithUpscaling.sln --filter-not-trait Category=Download
```

CI (`.github/workflows/dotnet.yml`) runs **three** test passes: unit tests on SQLite, the main test
project against PostgreSQL, and the UI test project against PostgreSQL (the last two via
Testcontainers, so Docker is required). A change that passes locally on SQLite can still fail CI, so
run the two `TEST_DB_PROVIDER=postgres` commands above when your change touches data access.

The PostgreSQL pass starts one `postgres:19` Testcontainers instance per test process with throwaway
durability settings (`fsync`, `synchronous_commit` and `full_page_writes` off, raised
`max_connections`, and `initdb` run with `--no-sync`) and builds a schema template database once per
process. Databases whose first use is a schema-backed `CreateContextAsync()` clone the template; paths
that read `ConnectionString`/`Configure`/`CreateOptions` or pass `ensureSchema: false` create an empty
database, and a later schema request falls back to `EnsureCreated`. The SQLite test database uses the
same scheme with an in-memory template schema copied per test via `SqliteConnection.BackupDatabase`,
falling back to `EnsureCreated` for databases touched before schema creation.

**A test that failed once and passed on a re-run is not automatically flaky, and "flaky" is how a real
race gets left in.** The last one that looked that way was real: the tiler's cancelled path releases a
tile's native output collection from a continuation attached with
`TaskContinuationOptions.ExecuteSynchronously` — a scheduling hint, not a promise — and the unwind path
waited for the decode task but not for that continuation, so on a loaded runner `UpscaleRgb` could
return (and the engine, on the exception, immediately invalidate the session that owns those tensors)
while the collection was still undisposed. Name the interleaving before calling a test flaky, and if
this machine cannot produce it — an idle many-core box runs a pool continuation inline where a loaded
four-core runner queues it — reproduce it deliberately: that one was reproduced by running the page on
a dedicated thread, where the runtime refuses inline execution, and pinned with a test that fails
without the fix.

## Key Dependencies

- **.NET 10.0** - Required runtime and SDK
- **Blazor Server** - Web framework
- **MudBlazor** - UI component library  
- **Entity Framework Core** - Database ORM
- **SQLite / PostgreSQL (Npgsql)** - Supported database engines (SQLite is the default)
- **Testcontainers** - Spins up PostgreSQL for the dual-provider test passes (Docker required)
- **gRPC** - Communication protocol
- **System.CommandLine** - Command-line parsing for the database migrator tool
- **Serilog** - Logging framework
- **Microsoft.ML.OnnxRuntime** - Pure C# ML inference engine (WebGPU — the `:latest` image default, while the app default is `Auto` — CUDA, DirectML, OpenVINO, MIGraphX, CPU)

Remember: **ALWAYS use RemoteOnly mode for development** unless you specifically need to test ML functionality locally.
