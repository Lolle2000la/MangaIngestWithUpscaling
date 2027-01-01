#!/usr/bin/env python3
"""Advisory report: failing tests (TRX) vs the PR impact prediction (shadow mode).

Companion to scripts/ci/test_impact.py (the predictor) and the impact-report
job in .github/workflows/dotnet.yml. Given the prediction JSON and the TRX
test-result artifacts of the failed test jobs, it reports which failing tests
the prediction *would have skipped* — would-be false negatives of a future
test filter — and which ones a filter would still have run.

This is advisory only: the prediction never filters or skips tests in CI, and
this script must never fail a build because of a false negative. Missing or
invalid inputs (no prediction artifact, no TRX files, malformed JSON/XML)
degrade to an "unavailable" report with exit status 0; only internal errors
(e.g. an unwritable summary file) exit non-zero. When TRX files exist but
record zero failing results, the report says so explicitly: this job only
runs after a failed test job, so the missing failures mean the job failed
before producing test results or its artifacts are missing — not an all-clear.

Failing outcomes: a UnitTestResult with outcome Failed, Error or Timeout is
treated as failing. Passed, NotExecuted (skipped), Inconclusive, Blocked and
any other outcome are not.

Test FQNs: TestDefinitions/UnitTest/TestMethod's className + "." + name is the
canonical FQN. When no definition matches a failing result (or the result
carries no testId), the testName attribute is used with any xUnit v3
theory-argument suffix (``Method(arg: value)``) stripped, so it lines up with
the predictor's method FQNs. TRX elements live in the
http://microsoft.com/schemas/VisualStudio/TeamTest/2010 namespace; matching on
local names keeps namespaced and non-namespaced TRX both working.

Usage:
    python3 scripts/ci/impact_report.py \
        --prediction impact-prediction.json \
        --trx-dir test-results \
        --summary "$GITHUB_STEP_SUMMARY"
"""

from __future__ import annotations

import argparse
import json
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

# UnitTestResult outcomes that count as a failing test. NotExecuted means the
# test was skipped (filter/traits), not that it failed; every other outcome
# outside this set (Passed, Inconclusive, Blocked, ...) is not a failure.
FAILING_OUTCOMES: frozenset[str] = frozenset({"Failed", "Error", "Timeout"})

# Cap for the would-have-skipped list in the report; the rest is "+N more".
LIST_CAP = 50


def _local_name(tag: str) -> str:
    """Strip an optional ``{namespace}`` prefix from an element tag."""
    return tag.rsplit("}", 1)[-1]


def find_trx_files(trx_dir: str) -> list[Path]:
    """All ``*.trx`` files under trx_dir, recursively (artifact downloads
    extract into per-artifact subdirectories), sorted for deterministic output."""
    root = Path(trx_dir)
    if not root.is_dir():
        return []
    return sorted(path for path in root.rglob("*.trx") if path.is_file())


def strip_theory_args(fqn: str) -> str:
    """``Namespace.Class.Method(arg: value)`` -> ``Namespace.Class.Method``."""
    cut = fqn.find("(")
    return fqn[:cut] if cut >= 0 else fqn


def parse_trx(path: Path) -> tuple[set[str], list[str]]:
    """Deduplicated failing-test FQNs in one TRX file, plus parse warnings.

    A malformed file yields a warning and an empty set rather than an error:
    one bad artifact must not swallow the failures recorded in the others.
    """
    try:
        root = ET.parse(path).getroot()
    except (OSError, ET.ParseError) as error:
        return set(), [f"{path.name}: cannot parse ({error}); skipped"]

    definitions: dict[str, str] = {}
    for element in root.iter():
        if _local_name(element.tag) != "UnitTest":
            continue
        test_id = element.get("id")
        method = next((child for child in element if _local_name(child.tag) == "TestMethod"), None)
        if test_id and method is not None:
            class_name, name = method.get("className"), method.get("name")
            if class_name and name:
                definitions[test_id] = f"{class_name}.{name}"

    failures: set[str] = set()
    warnings: list[str] = []
    for element in root.iter():
        if _local_name(element.tag) != "UnitTestResult":
            continue
        if (element.get("outcome") or "") not in FAILING_OUTCOMES:
            continue
        fqn = definitions.get(element.get("testId") or "")
        if fqn is None:
            test_name = element.get("testName")
            if not test_name:
                warnings.append(f"{path.name}: failing result without testId or testName; skipped")
                continue
            fqn = strip_theory_args(test_name)
        failures.add(fqn)
    return failures, warnings


def load_prediction(path: str) -> tuple[dict | None, str | None]:
    """(prediction, None) on success, (None, reason) on any failure.

    Invalid JSON or a wrong shape is an advisory "unavailable" condition, not
    an internal error: the report degrades to a TRX-only summary.
    """
    try:
        data = json.loads(Path(path).read_text(encoding="utf-8"))
    except OSError as error:
        return None, f"cannot read {path}: {error}"
    except json.JSONDecodeError as error:
        return None, f"invalid JSON in {path}: {error}"
    if not isinstance(data, dict) or not isinstance(data.get("projects"), dict):
        return None, f"{path} is not an impact prediction (expected an object with a 'projects' map)"
    return data, None


def selected_union(prediction: dict) -> set[str]:
    """Union of selected_methods across all projects (case-sensitive)."""
    selected: set[str] = set()
    for project in prediction["projects"].values():
        if not isinstance(project, dict):
            continue
        methods = project.get("selected_methods")
        if isinstance(methods, list):
            selected.update(method for method in methods if isinstance(method, str))
    return selected


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Advisory report: compare failing tests (TRX) against the PR impact prediction.",
    )
    parser.add_argument(
        "--prediction",
        metavar="FILE",
        help="impact-prediction.json from scripts/ci/test_impact.py (missing/invalid: reported as unavailable, exit 0)",
    )
    parser.add_argument(
        "--trx-dir",
        metavar="DIR",
        help="directory with the downloaded TRX artifacts, searched recursively (missing/empty: reported as unavailable, exit 0)",
    )
    parser.add_argument(
        "--summary",
        metavar="FILE",
        help="Markdown file to append the report to (e.g. $GITHUB_STEP_SUMMARY); the report is also printed to stdout",
    )
    args = parser.parse_args(argv)

    lines: list[str] = [
        "### PR impact prediction report (advisory)",
        "",
        "**ADVISORY ONLY: no tests were skipped by CI — the prediction never filters or gates anything.**",
        "",
    ]

    # --- prediction ---
    prediction: dict | None = None
    selected: set[str] = set()
    if args.prediction:
        prediction, prediction_error = load_prediction(args.prediction)
    else:
        prediction, prediction_error = None, "no --prediction argument"
    if prediction is not None:
        totals = prediction.get("totals") if isinstance(prediction.get("totals"), dict) else {}
        selected = selected_union(prediction)
        lines.append(
            f"- Prediction: available — {prediction.get('base') or '?'} → {prediction.get('head') or '?'}; "
            f"{totals.get('selected_methods', '?')} of {totals.get('total_methods', '?')} methods selected; "
            f"{len(prediction['projects'])} project(s), {len(selected)} distinct selected method FQN(s)"
        )
    else:
        lines.append(f"- Prediction: unavailable ({prediction_error})")

    # --- TRX results ---
    failing: set[str] = set()
    trx_warnings: list[str] = []
    trx_available = False
    if not args.trx_dir:
        lines.append("- TRX results: unavailable (no --trx-dir argument)")
    elif not Path(args.trx_dir).is_dir():
        lines.append(f"- TRX results: unavailable ({args.trx_dir} is not a directory)")
    else:
        trx_files = find_trx_files(args.trx_dir)
        if trx_files:
            for trx in trx_files:
                file_failures, warnings = parse_trx(trx)
                failing |= file_failures
                trx_warnings.extend(warnings)
            lines.append(
                f"- TRX results: {len(trx_files)} file(s) under {args.trx_dir}; "
                f"{len(failing)} failing test(s) (outcomes: Failed/Error/Timeout)"
            )
            trx_available = True
        else:
            lines.append(f"- TRX results: unavailable (no *.trx files under {args.trx_dir})")

    # --- comparison ---
    if prediction is not None and trx_available:
        lines.append("")
        if not failing:
            # This report only runs after a test job failed, so zero recorded
            # failures means the job died before producing test results or its
            # TRX artifacts are missing — not that everything passed.
            lines.append(
                "- No failing test results were found in the downloaded TRX file(s). "
                "The failed job may have failed before producing test results, or its "
                "TRX artifacts may be missing; nothing here validates the prediction."
            )
        else:
            would_have_skipped = sorted(failing - selected)
            still_run = failing & selected
            if would_have_skipped:
                lines.append(f"- **Would have skipped {len(would_have_skipped)} failing test(s)** (would-be false negatives):")
                lines.extend(f"  - `{fqn}`" for fqn in would_have_skipped[:LIST_CAP])
                if len(would_have_skipped) > LIST_CAP:
                    lines.append(f"  - +{len(would_have_skipped) - LIST_CAP} more")
            else:
                lines.append("- Would have skipped 0 failing test(s) — every failing test was in the predicted set.")
            lines.append(f"- {len(still_run)} failing test(s) were in the predicted set (a filter would still have run them).")

    if trx_warnings:
        lines.append("")
        lines.extend(f"- warning: {warning}" for warning in trx_warnings)

    report = "\n".join(lines)
    print(report)
    if args.summary:
        try:
            with open(args.summary, "a", encoding="utf-8") as handle:
                handle.write(report + "\n")
        except OSError as error:
            print(f"error: cannot write summary file {args.summary!r}: {error}", file=sys.stderr)
            return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
