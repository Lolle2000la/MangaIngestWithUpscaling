#!/usr/bin/env python3
"""Unit tests for scripts/ci/changed_areas.py.

Run with: python3 scripts/ci/test_changed_areas.py

Every rule in changed_areas.RULES is pinned here by asserting the exact set
of true outputs for a representative path, so a rule that drifts (wrong job
set, wrong precedence) fails instead of silently skipping CI work. The CLI
tests cover the file formats and failure modes the workflow relies on.
"""

from __future__ import annotations

import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SCRIPT_DIR))

import changed_areas  # noqa: E402

ALL_KEYS = list(changed_areas.OUTPUT_KEYS)


def true_keys(outputs: dict[str, bool]) -> frozenset[str]:
    return frozenset(key for key, value in outputs.items() if value)


def run_cli(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, str(SCRIPT_DIR / "changed_areas.py"), *args],
        capture_output=True,
        text=True,
        timeout=30,
    )


def parse_output_file(path: Path) -> list[tuple[str, str]]:
    lines = path.read_text(encoding="utf-8").splitlines()
    return [tuple(line.split("=", 1)) for line in lines]


class RuleTests(unittest.TestCase):
    """One assertion per rule: the exact expected true-set for a representative path."""

    def assertRule(self, path: str, expected: frozenset[str]) -> None:
        self.assertEqual(true_keys(changed_areas.classify_paths([path])), expected)

    # --- Exact-path rules ---

    def test_app_dockerfile_triggers_compose_only(self) -> None:
        # Ordering: the exact rule must beat the src/MangaIngestWithUpscaling/**
        # directory rule, otherwise app/arm64/tests would run for a Compose-only change.
        self.assertRule(
            "src/MangaIngestWithUpscaling/Dockerfile",
            frozenset({"containers_compose"}),
        )

    def test_worker_dockerfile(self) -> None:
        self.assertRule(
            "src/MangaIngestWithUpscaling.RemoteWorker/Dockerfile",
            frozenset({"containers_worker"}),
        )

    def test_root_dockerfile(self) -> None:
        self.assertRule(
            "Dockerfile",
            frozenset({"containers_app", "containers_arm64"}),
        )

    def test_worker_cuda_dockerfile_exact_beats_directory_rule(self) -> None:
        # Ordering: the exact rule must beat src/MangaIngestWithUpscaling.RemoteWorker/**,
        # and must over-include test_sqlite/test_shared (Shared.Tests reads both CUDA
        # Dockerfiles at runtime; containers-compose verifies their base tags).
        self.assertRule(
            "src/MangaIngestWithUpscaling.RemoteWorker/cuda.Dockerfile",
            frozenset({"containers_compose", "containers_worker", "test_sqlite", "test_shared"}),
        )

    def test_root_cuda_dockerfile(self) -> None:
        self.assertRule(
            "cuda.Dockerfile",
            frozenset({"containers_compose", "test_sqlite", "test_shared"}),
        )

    def test_protos_beat_app_directory_rule(self) -> None:
        # Ordering: protos/** must beat src/MangaIngestWithUpscaling/**, and the
        # proto rule deliberately excludes test_shared.
        self.assertRule(
            "src/MangaIngestWithUpscaling/protos/page.proto",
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
        )

    def test_structural_image_fixtures_beat_shared_tests_directory_rule(self) -> None:
        # The fixture is compiled into the main Tests project, so it pulls in
        # test_sqlite/test_pg/test_pg_ui in addition to test_shared.
        self.assertRule(
            "test/MangaIngestWithUpscaling.Shared.Tests/Testing/StructuralImageFixtures.cs",
            frozenset({"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
        )

    def test_real_image_assets_beat_shared_tests_directory_rule(self) -> None:
        self.assertRule(
            "test/MangaIngestWithUpscaling.Shared.Tests/TestAssets/RealImages/sample.png",
            frozenset({"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
        )

    def test_editorconfig(self) -> None:
        self.assertRule(
            ".editorconfig",
            frozenset({"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
        )

    def test_csharpierrc(self) -> None:
        self.assertRule(".csharpierrc.json", frozenset({"format"}))

    def test_dotnet_tools(self) -> None:
        self.assertRule(".config/dotnet-tools.json", frozenset({"format"}))

    def test_solution(self) -> None:
        self.assertRule(
            "MangaIngestWithUpscaling.sln",
            frozenset({"test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
        )

    def test_compose_dcproj(self) -> None:
        self.assertRule("docker-compose.dcproj", frozenset({"test_sqlite"}))

    def test_dockerignore(self) -> None:
        self.assertRule(
            ".dockerignore",
            frozenset({"containers_app", "containers_arm64", "containers_worker", "containers_compose"}),
        )

    def test_env(self) -> None:
        self.assertRule(".env", frozenset({"containers_compose"}))

    def test_compose_files(self) -> None:
        for name in ("docker-compose.yml", "docker-compose.override.yml", "docker-compose.cpu-only.yml"):
            with self.subTest(name=name):
                self.assertRule(name, frozenset({"containers_compose"}))

    def test_global_json_runs_everything(self) -> None:
        self.assertRule("global.json", frozenset(ALL_KEYS))

    # --- Directory rules ---

    def test_src_app_directory(self) -> None:
        self.assertRule(
            "src/MangaIngestWithUpscaling/Services/Foo.cs",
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
        )

    def test_src_app_directory_does_not_leak_into_sibling_projects(self) -> None:
        # The directory prefix match must not treat Shared/Data/RemoteWorker as
        # children of the app directory (the trailing slash in the pattern is what
        # prevents that).
        for path, expected in [
            (
                "src/MangaIngestWithUpscaling.Shared/Models/Page.cs",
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
                "src/MangaIngestWithUpscaling.Data/ApplicationDbContext.cs",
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
                "src/MangaIngestWithUpscaling.Data.Sqlite/Migrations/x.cs",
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
                "src/MangaIngestWithUpscaling.Data.Postgres/Migrations/x.cs",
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
                "src/MangaIngestWithUpscaling.RemoteWorker/Worker.cs",
                frozenset({"format", "test_sqlite", "test_pg", "test_pg_ui", "containers_worker"}),
            ),
        ]:
            with self.subTest(path=path):
                self.assertRule(path, expected)

    def test_migrator_directory(self) -> None:
        self.assertRule(
            "tools/MangaIngestWithUpscaling.DbMigrator/Program.cs",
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
        )

    def test_test_directories(self) -> None:
        for path, expected in [
            ("test/MangaIngestWithUpscaling.Tests/Services/FooTests.cs", frozenset({"format", "test_sqlite", "test_pg", "test_pg_ui"})),
            ("test/MangaIngestWithUpscaling.Tests.UI/Components/FooTests.cs", frozenset({"format", "test_sqlite", "test_pg_ui"})),
            ("test/MangaIngestWithUpscaling.Shared.Tests/Services/FooTests.cs", frozenset({"format", "test_sqlite", "test_shared"})),
            ("test/MangaIngestWithUpscaling.RemoteWorker.Tests/WorkerTests.cs", frozenset({"format", "test_sqlite"})),
        ]:
            with self.subTest(path=path):
                self.assertRule(path, expected)

    def test_test_directory_does_not_leak_into_sibling_test_projects(self) -> None:
        # test/MangaIngestWithUpscaling.Tests/** must not swallow the .UI and
        # Shared.Tests siblings.
        self.assertEqual(
            true_keys(changed_areas.classify_paths(["test/MangaIngestWithUpscaling.Tests.UI/Components/FooTests.cs"])),
            frozenset({"format", "test_sqlite", "test_pg_ui"}),
        )
        self.assertEqual(
            true_keys(changed_areas.classify_paths(["test/MangaIngestWithUpscaling.Shared.Tests/Services/FooTests.cs"])),
            frozenset({"format", "test_sqlite", "test_shared"}),
        )

    def test_native_submodule_exact_and_nested(self) -> None:
        expected = frozenset({"test_sqlite", "test_shared"})
        self.assertRule("native/av1gpu", expected)
        self.assertRule("native/av1gpu/wrapper/avifgpu.h", expected)
        self.assertRule("native/av1gpu/deep/nested/dir/file.c", expected)

    # --- Safe ignores ---

    SAFE_IGNORE_PATHS = [
        "docs/guide.md",
        "docs/nested/deeper/notes.md",
        "README.md",
        "AGENTS.md",
        "LICENSE.txt",
        ".github/actionlint.yaml",
        ".github/copilot-instructions.md",
        ".github/workflows/release.yml",
        ".vscode/settings.json",
        ".run/something.run.xml",
        ".gitignore",
        "renovate.json",
        "dotnet-install.sh",
        "run-dev.sh",
        "launchSettings.json",
        "development.runsettings",
        "scripts/create-dual-migration.sh",
        "scripts/ci/changed_areas.py",
        "scripts/ci/whatever_new.py",
    ]

    def test_safe_ignore_paths_trigger_nothing(self) -> None:
        for path in self.SAFE_IGNORE_PATHS:
            with self.subTest(path=path):
                self.assertRule(path, frozenset())

    def test_empty_path_list_triggers_nothing(self) -> None:
        self.assertEqual(true_keys(changed_areas.classify_paths([])), frozenset())

    def test_gating_workflow_definitions_run_every_job(self) -> None:
        # The workflows that define the gated jobs must run every job when they
        # change, so the workflow edit itself is exercised; they are exact rules
        # ahead of the ".github/**" safe-ignore, unlike other .github/ paths.
        for path in (".github/workflows/dotnet.yml", ".github/workflows/dotnet-main.yml"):
            with self.subTest(path=path):
                self.assertRule(path, frozenset(ALL_KEYS))

    # --- Unknown paths: closed-world fail-safe ---

    def test_unknown_root_path_runs_everything(self) -> None:
        self.assertRule("mystery-file.bin", frozenset(ALL_KEYS))

    def test_unknown_nested_path_runs_everything(self) -> None:
        self.assertRule("some/unseen/directory/file.cs", frozenset(ALL_KEYS))

    def test_near_miss_of_a_known_prefix_is_unknown(self) -> None:
        # e.g. a typo'd project directory must not be treated as "safe".
        self.assertRule("src/MangaIngestWithUpscalingX/Foo.cs", frozenset(ALL_KEYS))

    # --- Mixed lists ---

    def test_mixed_safe_and_known_yields_known_outputs_only(self) -> None:
        outputs = changed_areas.classify_paths(["README.md", ".editorconfig"])
        self.assertEqual(
            true_keys(outputs),
            frozenset({"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"}),
        )

    def test_mixed_safe_and_unknown_runs_everything(self) -> None:
        self.assertEqual(true_keys(changed_areas.classify_paths(["README.md", "mystery.bin"])), frozenset(ALL_KEYS))

    def test_mixed_known_paths_union(self) -> None:
        outputs = changed_areas.classify_paths(
            [
                "src/MangaIngestWithUpscaling/Dockerfile",  # compose only
                "src/MangaIngestWithUpscaling.RemoteWorker/Dockerfile",  # worker only
            ]
        )
        self.assertEqual(true_keys(outputs), frozenset({"containers_compose", "containers_worker"}))

    # --- Structural invariants ---

    def test_always_returns_all_nine_keys(self) -> None:
        for paths in ([], ["README.md"], ["mystery.bin"], ["src/MangaIngestWithUpscaling/Foo.cs"]):
            with self.subTest(paths=paths):
                self.assertEqual(sorted(changed_areas.classify_paths(paths)), sorted(ALL_KEYS))

    def test_rule_patterns_have_no_glob_stars(self) -> None:
        # The matcher only supports exact paths and "<prefix>/**"; anything else
        # (e.g. "*.cs" or "src/*/x") would silently never match.
        for pattern, _ in changed_areas.RULES:
            with self.subTest(pattern=pattern):
                if pattern.endswith("/**"):
                    self.assertNotIn("*", pattern[: -len("/**")], f"glob star inside prefix of {pattern!r}")
                else:
                    self.assertNotIn("*", pattern, f"glob star in exact pattern {pattern!r}")


class CliTests(unittest.TestCase):
    """End-to-end CLI behaviour the workflow depends on."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def write_changed(self, *paths: str, trailing_nul: bool = True) -> Path:
        changed = self.root / "changed-files.z"
        data = "".join(path + "\0" for path in paths)
        if not trailing_nul and paths:
            data = data[:-1]
        changed.write_bytes(data.encode("utf-8"))
        return changed

    def output_file(self) -> Path:
        return self.root / "github_output.txt"

    def test_all_mode_writes_every_key_true(self) -> None:
        result = run_cli("--all", "--github-output", str(self.output_file()))
        self.assertEqual(result.returncode, 0, result.stderr)
        pairs = parse_output_file(self.output_file())
        self.assertEqual([key for key, _ in pairs], ALL_KEYS)
        self.assertEqual({value for _, value in pairs}, {"true"})

    def test_changed_files_with_trailing_nul(self) -> None:
        changed = self.write_changed("README.md", ".editorconfig")
        result = run_cli("--changed-files", str(changed), "--github-output", str(self.output_file()))
        self.assertEqual(result.returncode, 0, result.stderr)
        pairs = parse_output_file(self.output_file())
        self.assertEqual([key for key, _ in pairs], ALL_KEYS)
        self.assertEqual(
            {key for key, value in pairs if value == "true"},
            {"format", "test_sqlite", "test_shared", "test_pg", "test_pg_ui"},
        )

    def test_changed_files_without_trailing_nul(self) -> None:
        changed = self.write_changed("docker-compose.yml", trailing_nul=False)
        result = run_cli("--changed-files", str(changed), "--github-output", str(self.output_file()))
        self.assertEqual(result.returncode, 0, result.stderr)
        pairs = parse_output_file(self.output_file())
        self.assertEqual({key for key, value in pairs if value == "true"}, {"containers_compose"})

    def test_empty_file_means_no_changes_all_false(self) -> None:
        changed = self.root / "empty.z"
        changed.write_bytes(b"")
        result = run_cli("--changed-files", str(changed), "--github-output", str(self.output_file()))
        self.assertEqual(result.returncode, 0, result.stderr)
        pairs = parse_output_file(self.output_file())
        self.assertEqual([key for key, _ in pairs], ALL_KEYS)
        self.assertEqual({value for _, value in pairs}, {"false"})

    def test_undecodable_path_does_not_crash(self) -> None:
        changed = self.root / "binary.z"
        changed.write_bytes(b"some/\xff\xfe\x80path\0README.md\0")
        result = run_cli("--changed-files", str(changed), "--github-output", str(self.output_file()))
        self.assertEqual(result.returncode, 0, result.stderr)
        pairs = parse_output_file(self.output_file())
        # The undecodable path is unknown, so the closed-world rule wins.
        self.assertEqual({value for _, value in pairs}, {"true"})

    def test_missing_changed_files_exits_nonzero(self) -> None:
        result = run_cli("--changed-files", str(self.root / "does-not-exist.z"), "--github-output", str(self.output_file()))
        self.assertNotEqual(result.returncode, 0)

    def test_missing_github_output_exits_nonzero(self) -> None:
        changed = self.write_changed("README.md")
        missing_dir = self.root / "no-such-dir" / "output.txt"
        result = run_cli("--changed-files", str(changed), "--github-output", str(missing_dir))
        self.assertNotEqual(result.returncode, 0)

    def test_output_is_appended_not_truncated(self) -> None:
        changed = self.write_changed("README.md")
        output = self.output_file()
        output.write_text("pre-existing=line\n", encoding="utf-8")
        result = run_cli("--changed-files", str(changed), "--github-output", str(output))
        self.assertEqual(result.returncode, 0, result.stderr)
        lines = output.read_text(encoding="utf-8").splitlines()
        self.assertEqual(lines[0], "pre-existing=line")
        self.assertEqual([line.split("=", 1)[0] for line in lines[1:]], ALL_KEYS)

    def test_bad_args_exit_nonzero(self) -> None:
        # No mode selected.
        self.assertNotEqual(run_cli("--github-output", str(self.output_file())).returncode, 0)
        # Both modes at once.
        self.assertNotEqual(run_cli("--all", "--changed-files", "x", "--github-output", str(self.output_file())).returncode, 0)
        # Missing --github-output.
        self.assertNotEqual(run_cli("--all").returncode, 0)

    def test_summary_prints_path_count_and_outputs(self) -> None:
        changed = self.write_changed("README.md", ".editorconfig")
        result = run_cli("--changed-files", str(changed), "--github-output", str(self.output_file()))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("changed files: 2", result.stdout)
        self.assertIn("outputs:", result.stdout)
        self.assertIn("format=true", result.stdout)


REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS_DIR = REPO_ROOT / ".github" / "workflows"

# Job-level keys sit at a 2-space indent under the top-level `jobs:` key; job
# names are lower-case/digit/dash per the GitHub Actions schema.
JOB_KEY_RE = re.compile(r"^  ([a-z0-9-]+):\s*$")
NEEDS_RE = re.compile(r"^    needs:\s*(\S+)\s*$", re.MULTILINE)
# Inline-array form of the same key, e.g. ``needs: [changes, test-sqlite]``.
NEEDS_ARRAY_RE = re.compile(r"^    needs:\s*\[([^\]]*)\]\s*$", re.MULTILINE)
JOB_IF_RE = re.compile(r"^    if:\s*(.+)$", re.MULTILINE)
OUTPUT_REF_RE = re.compile(r"needs\.changes\.outputs\.([A-Za-z0-9_]+)")
# Any ``needs.<job>.outputs.<key>`` reference — used to pin that an advisory
# job's condition never reads a classifier output (which would gate it).
ANY_OUTPUTS_REF_RE = re.compile(r"needs\.[A-Za-z0-9_-]+\.outputs\.[A-Za-z0-9_]+")


def parse_workflow_jobs(text: str) -> dict[str, str]:
    """Split a workflow's ``jobs:`` section into {job name: block text}.

    A job block runs from its 2-space-indented key line to the next job key (or
    end of file). Pure line/regex parsing on purpose: PyYAML is not guaranteed
    on the GitHub runner, and the contract this pins is textual anyway.
    """
    lines = text.splitlines()
    if "jobs:" not in lines:
        raise AssertionError("workflow has no top-level 'jobs:' key")
    jobs: dict[str, list[str]] = {}
    current: str | None = None
    in_jobs = False
    for line in lines:
        if not in_jobs:
            if line == "jobs:":
                in_jobs = True
            continue
        match = JOB_KEY_RE.match(line)
        if match:
            current = match.group(1)
            jobs.setdefault(current, [])
        elif current is not None:
            jobs[current].append(line)
    return {name: "\n".join(block) for name, block in jobs.items()}


def load_workflow(name: str) -> dict[str, str]:
    return parse_workflow_jobs((WORKFLOWS_DIR / name).read_text(encoding="utf-8"))


def parse_job_outputs(block: str) -> list[tuple[str, str]]:
    """The (key, value) pairs under a job's 4-space ``outputs:`` key."""
    pairs: list[tuple[str, str]] = []
    in_outputs = False
    for line in block.splitlines():
        if not in_outputs:
            if re.match(r"^    outputs:\s*$", line):
                in_outputs = True
            continue
        match = re.match(r"^      ([a-z0-9_]+):\s*(.*)$", line)
        if match:
            pairs.append((match.group(1), match.group(2).strip()))
        elif line.strip():
            break  # first non-blank content that is not an output ends the mapping
    return pairs


def parse_job_needs(block: str) -> list[str]:
    """The dependencies declared by a job's ``needs:`` key.

    Handles all three forms GitHub Actions accepts — a single token
    (``needs: changes``), an inline array (``needs: [a, b]``) and block-style
    list items on the following lines — plus no ``needs:`` at all. A job block
    declares at most one job-level needs key. Block style must parse too: a
    needs list rewritten in that form would otherwise read as "no
    dependencies", silently weakening the invariant that no job depends on an
    advisory job.
    """
    lines = block.splitlines()
    for i, line in enumerate(lines):
        match = NEEDS_RE.match(line)
        if match:
            return [match.group(1)]
        match = NEEDS_ARRAY_RE.match(line)
        if match:
            return [dep.strip() for dep in match.group(1).split(",") if dep.strip()]
        if re.fullmatch(r"    needs:\s*", line):
            deps: list[str] = []
            for cont in lines[i + 1:]:
                item = re.match(r"^      - (\S+)\s*$", cont)
                if item:
                    deps.append(item.group(1))
                elif cont.strip():
                    break  # first non-blank content that is not a list item ends the sequence
            return deps
    return []


def parse_job_steps(block: str) -> list[list[str]]:
    """The steps of a job block: one list of lines per ``- `` entry under ``steps:``."""
    steps: list[list[str]] = []
    in_steps = False
    for line in block.splitlines():
        if line == "    steps:":
            in_steps = True
        elif in_steps and re.match(r"^      - ", line):
            steps.append([line])
        elif in_steps and steps and line.startswith("      ") and line.strip():
            steps[-1].append(line)
    return steps


class ParseJobNeedsTests(unittest.TestCase):
    """parse_job_needs must handle every ``needs:`` form GitHub Actions accepts.

    The advisory-job invariant ("no job depends on impact-report") is only as
    strong as this parser: if a needs list were rewritten in block style and
    the parser returned [], the invariant test would silently pass.
    """

    def test_single_token_form(self) -> None:
        self.assertEqual(parse_job_needs("    needs: changes\n"), ["changes"])

    def test_inline_array_form(self) -> None:
        self.assertEqual(
            parse_job_needs("    needs: [changes, test-sqlite, test-pg]\n"),
            ["changes", "test-sqlite", "test-pg"],
        )

    def test_block_style_form(self) -> None:
        block = (
            "    needs:\n"
            "      - changes\n"
            "      - impact-report\n"
            "    runs-on: ubuntu-latest\n"
            "    if: always()\n"
        )
        self.assertEqual(parse_job_needs(block), ["changes", "impact-report"])

    def test_absent_needs_returns_empty(self) -> None:
        self.assertEqual(parse_job_needs("    runs-on: ubuntu-latest\n    if: always()\n"), [])


class WorkflowContractTests(unittest.TestCase):
    """Pin the textual contract between the workflows and the classifier.

    Stdlib only (no PyYAML): reads .github/workflows/dotnet.yml and
    dotnet-main.yml relative to the repo root and checks that every gated job
    is wired to exactly one known classifier output, and that the deliberate
    ungated jobs (advisory shadow mode) can never gate anything.
    """

    # dotnet.yml: gated job -> the changes output its `if:` must reference.
    PR_JOB_TO_OUTPUT = {
        "format": "format",
        "test-sqlite": "test_sqlite",
        "test-pg": "test_pg",
        "test-pg-ui": "test_pg_ui",
        "containers-app": "containers_app",
        "containers-worker": "containers_worker",
        "containers-compose": "containers_compose",
        "containers-arm64": "containers_arm64",
    }

    # dotnet.yml: jobs that deliberately run regardless of the classifier
    # outputs (advisory shadow mode). Pinned explicitly so an arbitrary new
    # ungated job cannot slip in unnoticed; their own contract is pinned by
    # test_advisory_job_cannot_gate_and_stays_advisory.
    PR_ADVISORY_JOBS = {"impact-report"}

    # dotnet-main.yml: the container cache warmers are gated; the test jobs are
    # the unconditional full post-merge gate.
    MAIN_GATED_JOBS = {
        "containers-app": "containers_app",
        "containers-worker": "containers_worker",
        "containers-compose": "containers_compose",
        "containers-arm64": "containers_arm64",
    }
    MAIN_UNCONDITIONAL_JOBS = ("test-shared", "test-sqlite", "test-pg", "test-pg-ui")

    def test_changes_jobs_declare_exactly_the_classifier_outputs(self) -> None:
        for name in ("dotnet.yml", "dotnet-main.yml"):
            with self.subTest(workflow=name):
                jobs = load_workflow(name)
                pairs = parse_job_outputs(jobs["changes"])
                self.assertEqual(len(pairs), len(ALL_KEYS))
                self.assertEqual(sorted(key for key, _ in pairs), sorted(ALL_KEYS))
                for key, value in pairs:
                    self.assertEqual(value, f"${{{{ steps.classify.outputs.{key} }}}}")

    def test_every_pr_job_needs_changes_and_gates_on_its_own_output(self) -> None:
        jobs = load_workflow("dotnet.yml")
        self.assertEqual(
            set(jobs) - {"changes"},
            set(self.PR_JOB_TO_OUTPUT) | self.PR_ADVISORY_JOBS,
        )
        for job, key in self.PR_JOB_TO_OUTPUT.items():
            with self.subTest(job=job):
                block = jobs[job]
                self.assertEqual(NEEDS_RE.findall(block), ["changes"])
                if_lines = JOB_IF_RE.findall(block)
                self.assertEqual(len(if_lines), 1, f"{job} must have exactly one job-level if:")
                self.assertEqual(set(OUTPUT_REF_RE.findall(if_lines[0])), {key})

    def test_advisory_job_cannot_gate_and_stays_advisory(self) -> None:
        # The advisory shadow-mode job must never become a gate: nothing may
        # depend on it, its condition must not read classifier outputs, and a
        # broken advisory input must leave its conclusion green.
        jobs = load_workflow("dotnet.yml")
        for job in self.PR_ADVISORY_JOBS:
            block = jobs[job]

            for name in ("dotnet.yml", "dotnet-main.yml"):
                for other_name, other in load_workflow(name).items():
                    if other_name == job:
                        continue
                    with self.subTest(workflow=name, job=other_name):
                        self.assertNotIn(job, parse_job_needs(other), f"{other_name} must not depend on {job}")

            if_lines = JOB_IF_RE.findall(block)
            self.assertEqual(len(if_lines), 1, f"{job} must have exactly one job-level if:")
            # Gating on a classifier output would silently turn it into a gated
            # job; it may reference test-job results, never outputs.
            self.assertEqual(ANY_OUTPUTS_REF_RE.findall(if_lines[0]), [], f"{job} must not gate on classifier outputs")
            for test_job in ("test-sqlite", "test-pg", "test-pg-ui"):
                self.assertIn(f"needs.{test_job}.result == 'failure'", if_lines[0])

            # The job's comment promises every step is continue-on-error, so a
            # checkout, artifact or script failure cannot fail CI on an
            # otherwise-green PR: pin that for every step, including the bare
            # checkout (which the loop used to skip).
            steps = parse_job_steps(block)
            self.assertTrue(steps, f"{job} must have steps")
            for step in steps:
                with self.subTest(step=step[0].strip()):
                    self.assertTrue(
                        any(re.fullmatch(r"\s*continue-on-error:\s*true\s*", line) for line in step),
                        f"{job}: every step must carry continue-on-error: true:\n" + "\n".join(step),
                    )

    def test_changes_prediction_and_upload_steps_stay_advisory(self) -> None:
        # The shadow-mode predictor and its artifact upload must never be able
        # to fail the changes job on an otherwise-green PR: the prediction
        # step is continue-on-error with a step-level timeout bounded below the
        # job timeout (a hang cannot consume the whole job), and the upload is
        # continue-on-error too (a transient upload failure must not mark CI
        # failed).
        jobs = load_workflow("dotnet.yml")
        steps = parse_job_steps(jobs["changes"])

        # Match the invocation, not a comment that merely mentions the script:
        # parse_job_steps attaches inter-step comments to the preceding step.
        predict_call = re.compile(r"\bpython3 scripts/ci/test_impact\.py\b")
        prediction = [s for s in steps if any(predict_call.search(line) for line in s)]
        self.assertEqual(len(prediction), 1, "exactly one step may invoke scripts/ci/test_impact.py")
        for pattern, what in [
            (r"\s*continue-on-error:\s*true\s*", "continue-on-error: true"),
            (r"\s*timeout-minutes:\s*\d+\s*", "a step-level timeout-minutes"),
        ]:
            with self.subTest(setting=what):
                self.assertTrue(
                    any(re.fullmatch(pattern, line) for line in prediction[0]),
                    f"prediction step must carry {what}:\n" + "\n".join(prediction[0]),
                )

        uploads = [
            s
            for s in steps
            if any("actions/upload-artifact" in line for line in s)
            and any("name: impact-prediction" in line for line in s)
        ]
        self.assertEqual(len(uploads), 1, "exactly one step may upload the impact-prediction artifact")
        with self.subTest(step="upload impact prediction artifact"):
            self.assertTrue(
                any(re.fullmatch(r"\s*continue-on-error:\s*true\s*", line) for line in uploads[0]),
                "upload step must carry continue-on-error: true:\n" + "\n".join(uploads[0]),
            )

    def test_no_job_passes_a_test_filtering_flag(self) -> None:
        # Shadow mode must never filter tests. The only permitted test flag in
        # dotnet.yml is --filter-not-trait (it excludes the long-running
        # Download category — a superset exclusion, never a selection). Any
        # other --filter form (--filter-class/-method/-namespace/-display-name/
        # -query/-uid, or a bare --filter) could select a subset and silently
        # skip tests, which would break the advisory-only contract.
        text = (WORKFLOWS_DIR / "dotnet.yml").read_text(encoding="utf-8")
        tokens = re.findall(r"--filter[-A-Za-z0-9_]*", text)
        self.assertTrue(tokens, "expected the --filter-not-trait Download exclusion in dotnet.yml")
        for token in tokens:
            with self.subTest(token=token):
                self.assertEqual(
                    token,
                    "--filter-not-trait",
                    f"{token!r} could skip tests; shadow mode must never filter",
                )

    def test_main_test_jobs_are_unconditional(self) -> None:
        jobs = load_workflow("dotnet-main.yml")
        self.assertEqual(set(jobs) - {"changes"}, set(self.MAIN_GATED_JOBS) | set(self.MAIN_UNCONDITIONAL_JOBS))
        for job in self.MAIN_UNCONDITIONAL_JOBS:
            with self.subTest(job=job):
                self.assertEqual(NEEDS_RE.findall(jobs[job]), [], f"{job} must not depend on changes")

    def test_main_container_jobs_need_changes_and_gate_on_their_own_output(self) -> None:
        jobs = load_workflow("dotnet-main.yml")
        for job, key in self.MAIN_GATED_JOBS.items():
            with self.subTest(job=job):
                block = jobs[job]
                self.assertEqual(NEEDS_RE.findall(block), ["changes"])
                if_lines = JOB_IF_RE.findall(block)
                self.assertEqual(len(if_lines), 1, f"{job} must have exactly one job-level if:")
                self.assertEqual(set(OUTPUT_REF_RE.findall(if_lines[0])), {key})

    def test_gated_if_lines_only_reference_known_outputs(self) -> None:
        # A misspelled or renamed output key in any gated `if:` must fail here
        # rather than silently disabling a job (an unknown key compares !=
        # 'false', so GitHub would run it — but only by accident).
        for name in ("dotnet.yml", "dotnet-main.yml"):
            jobs = load_workflow(name)
            for job, block in jobs.items():
                if job == "changes":
                    continue
                for if_line in JOB_IF_RE.findall(block):
                    for referenced in OUTPUT_REF_RE.findall(if_line):
                        with self.subTest(workflow=name, job=job, key=referenced):
                            self.assertIn(referenced, ALL_KEYS)


if __name__ == "__main__":
    unittest.main(verbosity=2)
