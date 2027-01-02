#!/usr/bin/env python3
"""Print a compact summary of the slowest tests from TRX result files.

`dotnet test --results-directory <dir> --report-xunit-trx` drops one TRX file per
test assembly into <dir>. This script walks a results directory (or explicit file
paths), joins each `UnitTestResult` back to its `UnitTest`/`TestMethod` definition
(by `testId`) to recover the class name and assembly, and prints — per assembly —
the totals and the N slowest tests as a compact markdown block, ready to append to
`$GITHUB_STEP_SUMMARY`.

Deliberately non-fatal: a missing/empty directory or an unreadable/malformed TRX
produces a short note and the script still exits 0, so the CI step that runs it can
never fail the job. Output is capped well below the ~1 MB GitHub step-summary limit.

Usage:
    python3 scripts/ci/slowest_tests.py <results-dir> [more dirs or .trx files] \
        [--top N] [--format markdown|plain]

Stdlib only; no third-party dependencies.
"""

import argparse
import os
import sys
import xml.etree.ElementTree as ET
from xml.sax.saxutils import escape

# GitHub caps a step summary at ~1 MB; stay comfortably below it.
MAX_OUTPUT_CHARS = 900_000

DEFAULT_TOP = 25


class TrxError(Exception):
    """A TRX file could not be read or parsed; reported as a note, never fatal."""


def parse_duration(text):
    """Parse a .NET TimeSpan duration ('[-][d.]hh:mm:ss[.fffffff]') into seconds.

    Returns None when the value is missing or malformed; callers treat that as 0.
    """
    if not text:
        return None
    s = text.strip()
    if not s:
        return None
    negative = s.startswith("-")
    if negative:
        s = s[1:]
    days = 0
    head, sep, rest = s.partition(".")
    # A "." starts the day prefix only when the part before it has no ":" — in
    # "hh:mm:ss.fffffff" the part before the "." contains a ":", so this never eats
    # the fractional seconds.
    if sep and ":" not in head:
        try:
            days = int(head)
        except ValueError:
            return None
        s = rest
    parts = s.split(":")
    if len(parts) != 3:
        return None
    try:
        hours, minutes, seconds = (float(p) for p in parts)
    except ValueError:
        return None
    total = days * 86400.0 + hours * 3600.0 + minutes * 60.0 + seconds
    return -total if negative else total


def format_duration(seconds):
    """Human-readable duration: milliseconds below 1 s, seconds above."""
    if seconds is None:
        return "?"
    ms = seconds * 1000.0
    if ms < 1000.0:
        return f"{ms:.1f} ms"
    return f"{seconds:.2f} s"


def normalize_outcome(outcome):
    """Map a TRX outcome onto passed/failed/skipped/other.

    xUnit v3 reports skipped tests as `NotExecuted`.
    """
    o = (outcome or "").strip().lower()
    if o == "passed":
        return "passed"
    if o == "failed":
        return "failed"
    if o in ("notexecuted", "skipped"):
        return "skipped"
    return "other"


def _local_name(tag):
    if isinstance(tag, str) and "}" in tag:
        return tag.rsplit("}", 1)[1]
    return tag


def _assembly_from_path(path):
    """Assembly display name from a DLL path (the TRX `storage`/`codeBase` value)."""
    if not path:
        return None
    name = os.path.basename(path.replace("\\", "/"))
    stem = name[:-4] if name.lower().endswith(".dll") else name
    return stem or None


def _flatten(value):
    """Collapse line breaks and tabs so a value stays on one line/cell."""
    text = "" if value is None else str(value)
    return text.replace("\r\n", " ").replace("\r", " ").replace("\n", " ").replace("\t", " ")


def escape_markdown_cell(value):
    """Render a value safely inside a markdown table cell.

    A bare `|` would split the row into extra columns and a newline would end the
    row, so both are neutralised; `<`/`>`/`&` are entity-escaped as before.
    """
    return escape(_flatten(value)).replace("|", "\\|")


class Record:
    __slots__ = ("assembly", "class_name", "method", "duration", "outcome", "raw_outcome")

    def __init__(self, assembly, class_name, method, duration, outcome, raw_outcome=""):
        self.assembly = assembly
        self.class_name = class_name
        self.method = method
        self.duration = duration
        self.outcome = outcome
        self.raw_outcome = raw_outcome

    @property
    def outcome_label(self):
        """Display form of the outcome.

        Outcomes outside passed/failed/skipped keep their raw TRX name (error,
        timeout, aborted, inconclusive, …) so the table shows what happened even
        though they are counted together as `other`.
        """
        if self.outcome == "other" and self.raw_outcome:
            return self.raw_outcome.lower()
        return self.outcome


def extract_records(path):
    """Parse one TRX file into ([(key, Record), ...]), where key dedupes retries.

    Raises TrxError when the file is unreadable or malformed.
    """
    try:
        root = ET.parse(path).getroot()
    except ET.ParseError as exc:
        raise TrxError(f"malformed XML: {exc}") from exc
    except OSError as exc:
        raise TrxError(f"unreadable: {exc}") from exc

    # UnitTest definitions live under TestDefinitions and carry the metadata the
    # results lack: className/codeBase on TestMethod, the assembly path on `storage`.
    definitions = {}
    for element in root.iter():
        if _local_name(element.tag) != "UnitTest":
            continue
        test_id = element.get("id")
        if not test_id:
            continue
        class_name = method_name = code_base = None
        for child in element:
            if _local_name(child.tag) == "TestMethod":
                class_name = child.get("className")
                method_name = child.get("name")
                code_base = child.get("codeBase")
                break
        definitions[test_id] = (
            class_name,
            method_name,
            _assembly_from_path(element.get("storage") or code_base),
        )

    records = []
    for element in root.iter():
        if _local_name(element.tag) != "UnitTestResult":
            continue
        test_name = element.get("testName") or ""
        test_id = element.get("testId")
        definition = definitions.get(test_id) if test_id else None
        class_name, method_name, assembly = definition if definition else (None, None, None)

        # The testName is the xUnit display name and may carry the theory parameters.
        base, params = test_name, ""
        if "(" in base:
            head, _, tail = base.partition("(")
            base, params = head, "(" + tail
        if not class_name and "." in base:
            class_name = base.rpartition(".")[0]
        if not method_name and base:
            method_name = base.rpartition(".")[2]
        display = method_name or test_name
        if params and display and "(" not in display:
            display += params

        duration = parse_duration(element.get("duration"))
        raw_outcome = (element.get("outcome") or "").strip()
        record = Record(
            assembly or "unknown",
            class_name,
            display,
            duration if duration is not None else 0.0,
            normalize_outcome(raw_outcome),
            raw_outcome,
        )
        # Key on testId (the per-execution identity in xUnit TRX) so retries of one
        # test merge, while distinct theory rows that happen to share a display name
        # stay separate; testName is only the fallback when testId is missing.
        key = (record.assembly, test_id or test_name or "")
        records.append((key, record))
    return records


def collect_records(inputs):
    """Expand directories/files, parse every TRX, and group the records by assembly.

    Prints a short note for any input that could not be used (missing path, empty
    directory, malformed TRX) instead of failing. Returns groups, which maps an
    assembly name to {key: Record}. TRX elements are matched by local name, so a
    file written without the standard TRX namespace still parses.
    """
    files = []
    for path in inputs:
        if os.path.isdir(path):
            found = sorted(
                p
                for p in _walk_files(path)
                if p.lower().endswith(".trx")
            )
            if not found:
                print(f"note: no TRX files found under {path}")
            files.extend(found)
        elif os.path.isfile(path):
            files.append(path)
        else:
            print(f"note: path does not exist: {path}")

    groups = {}
    for path in files:
        try:
            records = extract_records(path)
        except TrxError as exc:
            print(f"note: skipped {path}: {exc}")
            continue
        for key, record in records:
            existing = groups.setdefault(record.assembly, {}).get(key)
            # Keep the slowest attempt when the same test shows up more than once.
            if existing is None or record.duration > existing.duration:
                groups[record.assembly][key] = record
    return groups


def _walk_files(root_dir):
    for dirpath, _dirnames, filenames in os.walk(root_dir):
        for filename in filenames:
            yield os.path.join(dirpath, filename)


def _ranked_assemblies(groups):
    """Assemblies sorted by total test duration (descending), name as tie-break."""
    return sorted(
        groups,
        key=lambda a: (-sum(r.duration for r in groups[a].values()), a),
    )


def _ranked_records(records):
    return sorted(records.values(), key=lambda r: (-r.duration, r.class_name or "", r.method or ""))


def _outcome_counts(records):
    """Count failed/skipped/other outcomes (`passed` is implied by the test count)."""
    counts = {"failed": 0, "skipped": 0, "other": 0}
    for record in records.values():
        if record.outcome in counts:
            counts[record.outcome] += 1
    return counts


def render_markdown(groups, top):
    lines = ["# Slowest tests (from TRX)", ""]
    total_tests = sum(len(r) for r in groups.values())
    lines.append(f"{len(groups)} assembl{'y' if len(groups) == 1 else 'ies'}, {total_tests} tests.")
    lines.append("")
    for assembly in _ranked_assemblies(groups):
        records = groups[assembly]
        total = sum(r.duration for r in records.values())
        counts = _outcome_counts(records)
        lines.append(
            f"## {assembly} — {len(records)} tests, {format_duration(total)} total, "
            f"{counts['failed']} failed, {counts['skipped']} skipped, {counts['other']} other"
        )
        lines.append("")
        lines.append("| # | Class | Test | Duration | Outcome |")
        lines.append("|--:|---|---|--:|---|")
        ranked = _ranked_records(records)
        for i, r in enumerate(ranked[:top], 1):
            lines.append(
                f"| {i} | {escape_markdown_cell(r.class_name or '?')} "
                f"| {escape_markdown_cell(r.method or '?')} "
                f"| {format_duration(r.duration)} | {escape_markdown_cell(r.outcome_label)} |"
            )
        if len(ranked) > top:
            lines.append("")
            lines.append(
                f"_… {len(ranked) - top} faster tests not shown (top {top} slowest listed; "
                "use `--top` to change)._"
            )
        lines.append("")
    text = "\n".join(lines)
    if len(text) > MAX_OUTPUT_CHARS:
        text = (
            text[:MAX_OUTPUT_CHARS].rstrip()
            + "\n\n_output truncated to stay under the GitHub step-summary limit._\n"
        )
    return text


def render_plain(groups, top):
    lines = []
    for assembly in _ranked_assemblies(groups):
        records = groups[assembly]
        total = sum(r.duration for r in records.values())
        counts = _outcome_counts(records)
        lines.append(
            f"== {assembly}: {len(records)} tests, {total:.3f}s, "
            f"{counts['failed']} failed, {counts['skipped']} skipped, {counts['other']} other"
        )
        for i, r in enumerate(_ranked_records(records)[:top], 1):
            lines.append(
                f"{i}\t{_flatten(r.class_name or '?')}\t{_flatten(r.method or '?')}"
                f"\t{r.duration * 1000.0:.1f}ms\t{r.outcome_label}"
            )
    return "\n".join(lines)


def main(argv=None):
    parser = argparse.ArgumentParser(
        description="Summarise the slowest tests from TRX result files (non-fatal; always exits 0)."
    )
    parser.add_argument(
        "paths",
        nargs="+",
        help="results directories and/or explicit .trx file paths",
    )
    parser.add_argument(
        "--top",
        type=int,
        default=DEFAULT_TOP,
        help=f"how many slowest tests to list per assembly (default {DEFAULT_TOP})",
    )
    parser.add_argument(
        "--format",
        choices=("markdown", "plain"),
        default="markdown",
        help="output format (default markdown)",
    )
    args = parser.parse_args(argv)
    top = max(1, args.top)

    try:
        groups = collect_records(args.paths)
        if groups:
            text = render_markdown(groups, top) if args.format == "markdown" else render_plain(groups, top)
            print(text)
        else:
            print("note: no test results to summarise")
    except Exception as exc:  # noqa: BLE001 — a CI summary must never fail the run
        print(f"note: slowest-test summary failed: {exc}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
