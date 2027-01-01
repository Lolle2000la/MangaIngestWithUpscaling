#!/usr/bin/env python3
"""Classify which CI jobs a change touches, from a list of changed file paths.

The classifier is deliberately *closed-world*: any path that no rule
recognizes forces **all** jobs to run. A wrong "skip" hides a failing job
(a false green), which is far worse than a redundant run, so the default on
uncertainty is to run everything. Only the explicit safe-ignore rule (docs,
CI metadata, editor helpers, ...) may turn jobs off.

Rules are ordered and first-match-wins: exact-path rules for files with a
special meaning (Dockerfiles, compose files, the solution, ...) come before
the directory-prefix rules, so e.g. ``src/MangaIngestWithUpscaling/Dockerfile``
triggers only the Compose image job instead of the whole app directory rule.
Directory patterns end in ``/**`` and match the prefix itself plus anything
below it (no fnmatch ``*`` semantics).

Maintenance: when the project graph changes — a new project directory, a new
Dockerfile or Compose file, a new test project — update ``RULES`` below *and*
``test_changed_areas.py`` in the same change. The unit tests pin the expected
job set for every rule, so a stale rule fails CI in the ``changes`` job rather
than silently skipping work.

Usage:
    python3 scripts/ci/changed_areas.py --changed-files <file> --github-output <file>
        <file> holds NUL-separated repo-relative paths (``git diff -z`` output;
        a trailing NUL is fine). Zero paths means "nothing changed" and all
        outputs are false.

    python3 scripts/ci/changed_areas.py --all --github-output <file>
        Writes every output as ``true`` — used for unsupported events or
        missing/zero SHAs, where the change set cannot be determined.

All nine output keys are always written, exactly once, in ``OUTPUT_KEYS``
order, as ``key=true`` / ``key=false`` lines appended to the GitHub Actions
output file. Exit status is non-zero on internal errors (bad arguments,
unreadable input, unwritable output); the workflow treats a classifier
failure as "run everything".
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

# The nine job-gating outputs, in the order they must be written.
OUTPUT_KEYS: tuple[str, ...] = (
    "format",
    "test_sqlite",
    "test_pg",
    "test_pg_ui",
    "test_shared",
    "containers_app",
    "containers_arm64",
    "containers_worker",
    "containers_compose",
)

ALL_OUTPUTS = frozenset(OUTPUT_KEYS)

# (pattern, outputs) pairs, applied first-match-wins over the ordered list.
# A pattern ending in "/**" matches `path == prefix` or `path.startswith(prefix + "/")`;
# any other pattern must match the path exactly.
RULES: list[tuple[str, frozenset[str]]] = [
    # --- Exact-path rules for files whose meaning is not their directory. ---
    # These must come before the directory rules below so a Dockerfile under a
    # project directory does not also trigger that project's full job set.
    #
    # The Compose image is built from the app Dockerfile, so only that image's
    # job needs rebuilding when it changes.
    ("src/MangaIngestWithUpscaling/Dockerfile", frozenset({"containers_compose"})),
    ("src/MangaIngestWithUpscaling.RemoteWorker/Dockerfile", frozenset({"containers_worker"})),
    # The root Dockerfile is the amd64 + arm64 application image.
    ("Dockerfile", frozenset({"containers_app", "containers_arm64"})),
    # The worker CUDA Dockerfile over-includes test_sqlite/test_shared on purpose:
    # Shared.Tests reads both CUDA Dockerfiles at runtime (tag resolution), and
    # the containers-compose job verifies their base tags resolve.
    (
        "src/MangaIngestWithUpscaling.RemoteWorker/cuda.Dockerfile",
        frozenset({"containers_compose", "containers_worker", "test_sqlite", "test_shared"}),
    ),
    ("cuda.Dockerfile", frozenset({"containers_compose", "test_sqlite", "test_shared"})),
    # gRPC protos are compiled into the app, the worker and (via the generated
    # clients) the test projects; test_shared does not reference them.
    (
        "src/MangaIngestWithUpscaling/protos/**",
        frozenset(
            {
                "format",
                "test_sqlite",
                "test_pg",
                "test_pg_ui",
                "containers_app",
                "containers_arm64",
                "containers_worker",
                "containers_compose",
            }
        ),
    ),
    # StructuralImageFixtures.cs is compiled into the main Tests project, and
    # TestAssets/RealImages content is linked into it as well.
    (
        "test/MangaIngestWithUpscaling.Shared.Tests/Testing/StructuralImageFixtures.cs",
        frozenset({"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
    ),
    (
        "test/MangaIngestWithUpscaling.Shared.Tests/TestAssets/RealImages/**",
        frozenset({"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
    ),
    # Forward-looking: .editorconfig does not exist in the repo yet, but if one
    # is added it would be consumed by formatting and every C# test job, so run
    # those the moment it appears. Tool pins and the solution itself are already
    # consumed by formatting and every C# test job.
    (
        ".editorconfig",
        frozenset({"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
    ),
    (".csharpierrc.json", frozenset({"format"})),
    (".config/dotnet-tools.json", frozenset({"format"})),
    ("MangaIngestWithUpscaling.sln", frozenset({"test_sqlite", "test_shared", "test_pg", "test_pg_ui"})),
    # docker-compose.dcproj is what `docker compose` picks up for the Compose image.
    ("docker-compose.dcproj", frozenset({"test_sqlite"})),
    (
        ".dockerignore",
        frozenset({"containers_app", "containers_arm64", "containers_worker", "containers_compose"}),
    ),
    (".env", frozenset({"containers_compose"})),
    ("docker-compose.yml", frozenset({"containers_compose"})),
    ("docker-compose.override.yml", frozenset({"containers_compose"})),
    ("docker-compose.cpu-only.yml", frozenset({"containers_compose"})),
    # The SDK/toolchain pin affects every build and image.
    ("global.json", ALL_OUTPUTS),
    # --- Directory rules, most specific first. ---
    (
        "src/MangaIngestWithUpscaling/**",
        frozenset(
            {
                "format",
                "test_sqlite",
                "test_pg",
                "test_pg_ui",
                "containers_app",
                "containers_arm64",
                "containers_compose",
            }
        ),
    ),
    (
        "src/MangaIngestWithUpscaling.Shared/**",
        frozenset(
            {
                "format",
                "test_sqlite",
                "test_shared",
                "test_pg",
                "test_pg_ui",
                "containers_app",
                "containers_arm64",
                "containers_compose",
                "containers_worker",
            }
        ),
    ),
    (
        "src/MangaIngestWithUpscaling.Data/**",
        frozenset(
            {
                "format",
                "test_sqlite",
                "test_pg",
                "test_pg_ui",
                "containers_app",
                "containers_arm64",
                "containers_compose",
            }
        ),
    ),
    (
        "src/MangaIngestWithUpscaling.Data.Sqlite/**",
        frozenset(
            {
                "format",
                "test_sqlite",
                "test_pg",
                "test_pg_ui",
                "containers_app",
                "containers_arm64",
                "containers_compose",
            }
        ),
    ),
    (
        "src/MangaIngestWithUpscaling.Data.Postgres/**",
        frozenset(
            {
                "format",
                "test_sqlite",
                "test_pg",
                "test_pg_ui",
                "containers_app",
                "containers_arm64",
                "containers_compose",
            }
        ),
    ),
    ("src/MangaIngestWithUpscaling.RemoteWorker/**", frozenset({"format", "test_sqlite", "test_pg", "test_pg_ui", "containers_worker"})),
    (
        "tools/MangaIngestWithUpscaling.DbMigrator/**",
        frozenset(
            {
                "format",
                "test_sqlite",
                "test_pg",
                "test_pg_ui",
                "containers_app",
                "containers_arm64",
                "containers_compose",
            }
        ),
    ),
    ("test/MangaIngestWithUpscaling.Tests/**", frozenset({"format", "test_sqlite", "test_pg", "test_pg_ui"})),
    ("test/MangaIngestWithUpscaling.Tests.UI/**", frozenset({"format", "test_sqlite", "test_pg_ui"})),
    ("test/MangaIngestWithUpscaling.Shared.Tests/**", frozenset({"format", "test_sqlite", "test_shared"})),
    ("test/MangaIngestWithUpscaling.RemoteWorker.Tests/**", frozenset({"format", "test_sqlite"})),
    # Only AvifGpuSelectionTests — in Shared.Tests — reads
    # native/av1gpu/wrapper/avifgpu.h; the main Tests project does not.
    # test_shared is the direct job; test_sqlite is included because the PR
    # solution run also executes Shared.Tests.
    ("native/av1gpu", frozenset({"test_sqlite", "test_shared"})),
    ("native/av1gpu/**", frozenset({"test_sqlite", "test_shared"})),
    # --- Workflow definitions that gate jobs themselves ---
    # Editing the workflows that define the gated jobs must run them all so the
    # workflow edit is exercised. These exact rules must stay ahead of the
    # ".github/**" safe-ignore below.
    (".github/workflows/dotnet.yml", ALL_OUTPUTS),
    (".github/workflows/dotnet-main.yml", ALL_OUTPUTS),
    # --- Safe ignores: provably nothing in CI reads these. Deliberately excludes
    # the two workflow definition files above, which map to ALL_OUTPUTS; every
    # other .github/ path (actionlint config, copilot instructions, other
    # workflows such as the release ones) is ignored. ---
    ("docs/**", frozenset()),
    ("README.md", frozenset()),
    ("AGENTS.md", frozenset()),
    ("LICENSE.txt", frozenset()),
    (".github/**", frozenset()),
    (".vscode/**", frozenset()),
    (".run/**", frozenset()),
    (".gitignore", frozenset()),
    ("renovate.json", frozenset()),
    ("dotnet-install.sh", frozenset()),
    ("run-dev.sh", frozenset()),
    ("launchSettings.json", frozenset()),
    ("development.runsettings", frozenset()),
    ("scripts/create-dual-migration.sh", frozenset()),
    ("scripts/ci/**", frozenset()),
    # Anything else is unknown: the closed-world fallback in classify_paths()
    # turns every job on. There is deliberately no "catch-all safe" rule here.
]


def _matches(pattern: str, path: str) -> bool:
    """Simple exact-path / directory-prefix match; no glob ``*`` semantics."""
    if pattern.endswith("/**"):
        prefix = pattern[: -len("/**")]
        return path == prefix or path.startswith(prefix + "/")
    return path == pattern


def classify_paths(paths: list[str]) -> dict[str, bool]:
    """Map a list of repo-relative paths to the nine job-gating outputs.

    First matching rule wins per path; the results are unioned across paths.
    A path that matches no rule is unknown and forces every output true.
    """
    outputs = {key: False for key in OUTPUT_KEYS}
    for path in paths:
        matched = False
        for pattern, rule_outputs in RULES:
            if _matches(pattern, path):
                matched = True
                for key in rule_outputs:
                    outputs[key] = True
                break
        if not matched:
            # Closed-world fail-safe: an unrecognized path may affect anything.
            return {key: True for key in OUTPUT_KEYS}
    return outputs


def read_changed_files(path: str) -> list[str]:
    """Read a NUL-separated path list (``git diff -z`` output).

    Undecodable bytes are preserved via surrogateescape so an odd filename
    cannot crash the classifier; a trailing NUL (or an empty file) simply
    yields zero paths.
    """
    with open(path, "rb") as handle:
        raw = handle.read()
    return [part for part in raw.decode("utf-8", errors="surrogateescape").split("\0") if part]


def write_github_output(path: str, outputs: dict[str, bool]) -> None:
    """Append all nine keys, in OUTPUT_KEYS order, to the Actions output file."""
    with open(path, "a", encoding="utf-8") as handle:
        for key in OUTPUT_KEYS:
            handle.write(f"{key}={'true' if outputs[key] else 'false'}\n")


def _summarize(paths: list[str] | None, outputs: dict[str, bool]) -> None:
    lines: list[str] = []
    if paths is None:
        lines.append("mode: --all (no path list)")
    else:
        lines.append(f"changed files: {len(paths)}")
        for path in paths:
            hit = [key for key, on in classify_paths([path]).items() if on]
            lines.append(f"  {path} -> {', '.join(hit) if hit else '(none)'}")
    lines.append("outputs: " + " ".join(f"{key}={'true' if outputs[key] else 'false'}" for key in OUTPUT_KEYS))
    summary = "\n".join(lines)
    try:
        sys.stdout.reconfigure(errors="backslashreplace")  # type: ignore[union-attr]
    except Exception:
        pass
    print(summary)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Classify changed paths into CI job-gating outputs.",
    )
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument(
        "--all",
        action="store_true",
        help="write every output as true (unsupported events / undeterminable change set)",
    )
    mode.add_argument(
        "--changed-files",
        metavar="FILE",
        help="file with NUL-separated repo-relative paths (git diff -z output)",
    )
    parser.add_argument(
        "--github-output",
        required=True,
        metavar="FILE",
        help="GitHub Actions output file to append key=value lines to",
    )
    args = parser.parse_args(argv)

    paths: list[str] | None = None
    if args.all:
        outputs = {key: True for key in OUTPUT_KEYS}
    else:
        try:
            paths = read_changed_files(args.changed_files)
        except OSError as error:
            print(f"error: cannot read changed-files file {args.changed_files!r}: {error}", file=sys.stderr)
            return 1
        outputs = classify_paths(paths)

    try:
        write_github_output(args.github_output, outputs)
    except OSError as error:
        print(f"error: cannot write GitHub Actions output {args.github_output!r}: {error}", file=sys.stderr)
        return 1

    _summarize(paths, outputs)
    return 0


if __name__ == "__main__":
    sys.exit(main())
