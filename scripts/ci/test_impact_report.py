#!/usr/bin/env python3
"""Unit tests for scripts/ci/impact_report.py.

Run with: python3 scripts/ci/test_impact_report.py

The TRX samples below reproduce the shape of real VSTest/xUnit v3 TRX files
(default xmlns http://microsoft.com/schemas/VisualStudio/TeamTest/2010,
UnitTestResult with testName/outcome/testId attributes, TestDefinitions with
UnitTest/TestMethod className+name, theory-argument suffixes in testName, and
— as in the real artifacts — Results preceding TestDefinitions), so a parser
that only works on hand-made TRX without namespaces or with the opposite
element order fails here. The CLI tests pin the advisory contract the workflow
relies on: graceful exit 0 on missing/invalid inputs, appended (not
overwritten) summaries, the false-negative counts and the 50-item list cap.
"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SCRIPT_DIR))

import impact_report  # noqa: E402

TRX_NS = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"


def run_cli(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, str(SCRIPT_DIR / "impact_report.py"), *args],
        capture_output=True,
        text=True,
        timeout=30,
    )


def make_trx(results: list[tuple[str, str, str]], definitions: list[tuple[str, str, str]] = (), namespaced: bool = True) -> str:
    """A minimal TRX in the real VSTest shape.

    results:     (testId, testName, outcome) triples for UnitTestResult.
    definitions: (id, className, name) triples for TestDefinitions/UnitTest/TestMethod.
    """
    ns_attr = f' xmlns="{TRX_NS}"' if namespaced else ""
    parts = [f'<TestRun id="run-1" name="ci"{ns_attr}>']
    # Real TRX files carry Results before TestDefinitions; the order must not
    # matter to the parser.
    parts.append("  <Results>")
    for test_id, test_name, outcome in results:
        parts.append(
            f'    <UnitTestResult testName="{test_name}" outcome="{outcome}" testType="13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b" '
            f'testListId="8c84fa94-04c1-424b-9868-57a2d4851a1d" testId="{test_id}" executionId="{test_id}" '
            f'computerName="runner" duration="00:00:00.0010000" startTime="2027-01-01T00:00:00Z" endTime="2027-01-01T00:00:01Z" />'
        )
    parts.append("  </Results>")
    if definitions:
        parts.append("  <TestDefinitions>")
        for test_id, class_name, method_name in definitions:
            parts.append(
                f'    <UnitTest id="{test_id}">'
                f'<TestMethod codeBase="/repo/test/bin/MangaIngestWithUpscaling.Tests.dll" className="{class_name}" '
                f'name="{method_name}" adapterTypeName="executor://8396b0f0/xunit.v3/4.0.4" />'
                f"</UnitTest>"
            )
        parts.append("  </TestDefinitions>")
    parts.append("</TestRun>")
    return "\n".join(parts)


def make_prediction(selected_by_project: dict[str, list[str]]) -> dict:
    projects = {
        name: {"total_methods": 100, "selected_count": len(methods), "selected_methods": methods}
        for name, methods in selected_by_project.items()
    }
    return {
        "version": 1,
        "base": "a" * 40,
        "head": "b" * 40,
        "projects": projects,
        "totals": {
            "total_methods": 100 * len(projects),
            "selected_methods": sum(len(methods) for methods in selected_by_project.values()),
        },
        "fallbacks": [],
        "changed_file_count": 1,
        "duration_ms": 5,
    }


class TrxParsingTests(unittest.TestCase):
    """Unit-level TRX parsing against the real artifact shape."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def write_trx(self, name: str, content: str) -> Path:
        path = self.root / name
        path.write_text(content, encoding="utf-8")
        return path

    def test_only_failed_error_timeout_count_as_failing(self) -> None:
        # NotExecuted is a skip, not a failure; Passed/Inconclusive/Blocked are not failures.
        path = self.write_trx(
            "a.trx",
            make_trx(
                [
                    ("t1", "Ns.Cls.Passed", "Passed"),
                    ("t2", "Ns.Cls.Skipped", "NotExecuted"),
                    ("t3", "Ns.Cls.Failed", "Failed"),
                    ("t4", "Ns.Cls.Err", "Error"),
                    ("t5", "Ns.Cls.Timeout", "Timeout"),
                    ("t6", "Ns.Cls.Inconclusive", "Inconclusive"),
                    ("t7", "Ns.Cls.Blocked", "Blocked"),
                ]
            ),
        )
        failures, warnings = impact_report.parse_trx(path)
        self.assertEqual(failures, {"Ns.Cls.Failed", "Ns.Cls.Err", "Ns.Cls.Timeout"})
        self.assertEqual(warnings, [])

    def test_namespaced_trx_fqn_from_test_method_definition(self) -> None:
        # The real TRX namespace plus the canonical className + "." + name FQN.
        path = self.write_trx(
            "b.trx",
            make_trx(
                results=[("tid-1", "MangaIngestWithUpscaling.Tests.Svc.FooTests.Bar_Fails", "Failed")],
                definitions=[("tid-1", "MangaIngestWithUpscaling.Tests.Svc.FooTests", "Bar_Fails")],
            ),
        )
        failures, _ = impact_report.parse_trx(path)
        self.assertEqual(failures, {"MangaIngestWithUpscaling.Tests.Svc.FooTests.Bar_Fails"})

    def test_non_namespaced_trx_also_parsed(self) -> None:
        path = self.write_trx(
            "c.trx",
            make_trx(
                results=[("tid-1", "Ns.Cls.M", "Failed")],
                definitions=[("tid-1", "Ns.Cls", "M")],
                namespaced=False,
            ),
        )
        failures, _ = impact_report.parse_trx(path)
        self.assertEqual(failures, {"Ns.Cls.M"})

    def test_results_before_test_definitions_order_does_not_matter(self) -> None:
        # make_trx already puts Results first (the real-file order); assert the
        # definition lookup still wins over the testName fallback.
        path = self.write_trx(
            "d.trx",
            make_trx(
                results=[("tid-1", "Some.Other.Name(from: x)", "Failed")],
                definitions=[("tid-1", "Ns.Cls", "M")],
            ),
        )
        failures, _ = impact_report.parse_trx(path)
        self.assertEqual(failures, {"Ns.Cls.M"})

    def test_theory_arg_suffix_stripped_from_testname_fallback(self) -> None:
        # No TestDefinitions entry (or an unmatched testId): fall back to
        # testName and strip the xUnit v3 theory-argument suffix.
        path = self.write_trx(
            "e.trx",
            make_trx([("tid-9", "Ns.Cls.TheoryCase(factor: 5)", "Failed")]),
        )
        failures, _ = impact_report.parse_trx(path)
        self.assertEqual(failures, {"Ns.Cls.TheoryCase"})

    def test_duplicate_results_deduplicated(self) -> None:
        # The same testId twice (e.g. a retried execution) yields one FQN.
        path = self.write_trx(
            "f.trx",
            make_trx(
                [("tid-1", "Ns.Cls.M", "Failed"), ("tid-1", "Ns.Cls.M", "Failed")],
                definitions=[("tid-1", "Ns.Cls", "M")],
            ),
        )
        failures, _ = impact_report.parse_trx(path)
        self.assertEqual(failures, {"Ns.Cls.M"})

    def test_malformed_xml_is_a_warning_not_a_crash(self) -> None:
        path = self.write_trx("g.trx", "<TestRun><unclosed>")
        failures, warnings = impact_report.parse_trx(path)
        self.assertEqual(failures, set())
        self.assertEqual(len(warnings), 1)
        self.assertIn("g.trx", warnings[0])

    def test_failing_result_without_identifiers_warns(self) -> None:
        path = self.write_trx("h.trx", make_trx([("", "", "Failed")]))
        failures, warnings = impact_report.parse_trx(path)
        self.assertEqual(failures, set())
        self.assertEqual(len(warnings), 1)
        self.assertIn("h.trx", warnings[0])

    def test_recursive_discovery_finds_nested_artifact_dirs(self) -> None:
        # Artifact downloads extract into per-artifact subdirectories.
        nested = self.root / "test-results" / "test-results-test-pg"
        nested.mkdir(parents=True)
        (nested / "run.trx").write_text(make_trx([("t", "Ns.Cls.M", "Failed")]), encoding="utf-8")
        (self.root / "test-results" / "top.trx").write_text(make_trx([("t2", "Ns.Cls.N", "Failed")]), encoding="utf-8")
        found = impact_report.find_trx_files(str(self.root / "test-results"))
        self.assertEqual([path.name for path in found], ["run.trx", "top.trx"])

    def test_find_trx_files_missing_dir_is_empty(self) -> None:
        self.assertEqual(impact_report.find_trx_files(str(self.root / "nope")), [])


class PredictionTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def test_selected_union_across_projects_deduplicates(self) -> None:
        prediction = make_prediction(
            {
                "MangaIngestWithUpscaling.Tests": ["Ns.Cls.A", "Ns.Cls.B"],
                "MangaIngestWithUpscaling.Tests.UI": ["Ns.Cls.B", "Ns.Cls.C"],
            }
        )
        self.assertEqual(impact_report.selected_union(prediction), {"Ns.Cls.A", "Ns.Cls.B", "Ns.Cls.C"})

    def test_load_prediction_missing_file(self) -> None:
        prediction, error = impact_report.load_prediction(str(self.root / "absent.json"))
        self.assertIsNone(prediction)
        self.assertIsNotNone(error)

    def test_load_prediction_invalid_json(self) -> None:
        path = self.root / "bad.json"
        path.write_text("{not json", encoding="utf-8")
        prediction, error = impact_report.load_prediction(str(path))
        self.assertIsNone(prediction)
        self.assertIn("invalid JSON", error or "")

    def test_load_prediction_wrong_shape(self) -> None:
        path = self.root / "shape.json"
        path.write_text(json.dumps(["not", "an", "object"]), encoding="utf-8")
        prediction, error = impact_report.load_prediction(str(path))
        self.assertIsNone(prediction)
        self.assertIsNotNone(error)

    def test_load_prediction_valid(self) -> None:
        path = self.root / "good.json"
        path.write_text(json.dumps(make_prediction({"P": ["Ns.Cls.M"]})), encoding="utf-8")
        prediction, error = impact_report.load_prediction(str(path))
        self.assertIsNone(error)
        self.assertEqual(impact_report.selected_union(prediction or {}), {"Ns.Cls.M"})


class CliTests(unittest.TestCase):
    """End-to-end CLI behaviour the impact-report job depends on."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.summary = self.root / "summary.md"
        self.trx_dir = self.root / "test-results"
        self.trx_dir.mkdir()

    def write_prediction(self, selected_by_project: dict[str, list[str]], name: str = "prediction.json") -> Path:
        path = self.root / name
        path.write_text(json.dumps(make_prediction(selected_by_project)), encoding="utf-8")
        return path

    def write_trx(self, relpath: str, results: list[tuple[str, str, str]], definitions: list[tuple[str, str, str]] = ()) -> Path:
        path = self.root / relpath
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(make_trx(results, definitions), encoding="utf-8")
        return path

    def test_false_negatives_counts_and_append_to_summary(self) -> None:
        prediction = self.write_prediction({"MangaIngestWithUpscaling.Tests": ["Ns.Cls.InPredicted"]})
        self.write_trx(
            "test-results/test-results-test-pg/run.trx",
            [
                ("t1", "Ns.Cls.InPredicted", "Failed"),  # in the predicted set -> would still have run
                ("t2", "Ns.Cls.Missed1", "Failed"),  # not predicted -> would have been skipped
                ("t3", "Ns.Cls.Missed2", "Failed"),
                ("t4", "Ns.Cls.Passed", "Passed"),  # not a failure
                ("t5", "Ns.Cls.Skipped", "NotExecuted"),  # not a failure
            ],
            definitions=[("t1", "Ns.Cls", "InPredicted"), ("t2", "Ns.Cls", "Missed1"), ("t3", "Ns.Cls", "Missed2")],
        )
        self.summary.write_text("pre-existing content\n", encoding="utf-8")

        result = run_cli("--prediction", str(prediction), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)

        text = self.summary.read_text(encoding="utf-8")
        # Append, not overwrite (GitHub step summaries accumulate).
        self.assertTrue(text.startswith("pre-existing content\n"))
        self.assertIn("ADVISORY ONLY: no tests were skipped by CI", text)
        self.assertIn("Prediction: available", text)
        self.assertIn("2 failing test(s)", text)
        self.assertIn("**Would have skipped 2 failing test(s)**", text)
        self.assertIn("`Ns.Cls.Missed1`", text)
        self.assertIn("`Ns.Cls.Missed2`", text)
        self.assertNotIn("`Ns.Cls.InPredicted`", text)
        self.assertIn("1 failing test(s) were in the predicted set", text)
        # The same report goes to stdout.
        self.assertIn("**Would have skipped 2 failing test(s)**", result.stdout)
        self.assertIn("ADVISORY ONLY", result.stdout)

    def test_multiple_trx_files_union_of_failures(self) -> None:
        prediction = self.write_prediction({"P": []})
        self.write_trx("test-results/test-results-test-sqlite/a.trx", [("t1", "Ns.Cls.A", "Failed")])
        self.write_trx("test-results/test-results-test-pg/b.trx", [("t2", "Ns.Cls.B", "Failed")])
        result = run_cli("--prediction", str(prediction), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        text = self.summary.read_text(encoding="utf-8")
        self.assertIn("2 file(s)", text)
        self.assertIn("2 failing test(s)", text)
        self.assertIn("**Would have skipped 2 failing test(s)**", text)
        self.assertIn("`Ns.Cls.A`", text)
        self.assertIn("`Ns.Cls.B`", text)

    def test_missing_prediction_file_exits_zero_unavailable(self) -> None:
        self.write_trx("test-results/a.trx", [("t1", "Ns.Cls.A", "Failed")])
        result = run_cli("--prediction", str(self.root / "absent.json"), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        text = self.summary.read_text(encoding="utf-8")
        self.assertIn("Prediction: unavailable", text)
        self.assertIn("ADVISORY ONLY", text)
        self.assertNotIn("Would have skipped", text)

    def test_missing_trx_dir_exits_zero_unavailable(self) -> None:
        prediction = self.write_prediction({"P": ["Ns.Cls.A"]})
        result = run_cli("--prediction", str(prediction), "--trx-dir", str(self.root / "absent"), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        text = self.summary.read_text(encoding="utf-8")
        self.assertIn("TRX results: unavailable", text)
        self.assertIn("ADVISORY ONLY", text)
        self.assertNotIn("Would have skipped", text)

    def test_empty_trx_dir_exits_zero_unavailable(self) -> None:
        prediction = self.write_prediction({"P": ["Ns.Cls.A"]})
        result = run_cli("--prediction", str(prediction), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("TRX results: unavailable", self.summary.read_text(encoding="utf-8"))

    def test_invalid_prediction_json_exits_zero_with_warning(self) -> None:
        bad = self.root / "bad.json"
        bad.write_text("{not json", encoding="utf-8")
        self.write_trx("test-results/a.trx", [("t1", "Ns.Cls.A", "Failed")])
        result = run_cli("--prediction", str(bad), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        text = self.summary.read_text(encoding="utf-8")
        self.assertIn("Prediction: unavailable", text)
        self.assertIn("invalid JSON", text)

    def test_zero_failing_results_is_not_reported_as_all_clear(self) -> None:
        # The impact-report job only runs when a test job failed; a TRX set
        # with zero failing results means the job failed before producing
        # test results or its artifacts are missing — never an all-clear.
        prediction = self.write_prediction({"P": []})
        self.write_trx("test-results/a.trx", [("t1", "Ns.Cls.A", "Passed")])
        result = run_cli("--prediction", str(prediction), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        text = self.summary.read_text(encoding="utf-8")
        self.assertIn("0 failing test(s)", text)  # the TRX line still reports the count
        self.assertIn("No failing test results were found", text)
        self.assertNotIn("Would have skipped", text)
        self.assertNotIn("every failing test was in the predicted set", text)

    def test_all_failing_in_predicted_set_keeps_would_have_skipped_wording(self) -> None:
        # With actual failures all inside the predicted set, the original
        # would-have-skipped wording must survive.
        prediction = self.write_prediction({"P": ["Ns.Cls.A"]})
        self.write_trx("test-results/a.trx", [("t1", "Ns.Cls.A", "Failed")])
        result = run_cli("--prediction", str(prediction), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        text = self.summary.read_text(encoding="utf-8")
        self.assertIn("Would have skipped 0 failing test(s)", text)
        self.assertIn("every failing test was in the predicted set", text)
        self.assertNotIn("No failing test results were found", text)

    def test_list_cap_fifty_plus_more(self) -> None:
        prediction = self.write_prediction({"P": []})
        results = [(f"t{i}", f"Ns.Cls.M{i}", "Failed") for i in range(60)]
        self.write_trx("test-results/a.trx", results)
        result = run_cli("--prediction", str(prediction), "--trx-dir", str(self.trx_dir), "--summary", str(self.summary))
        self.assertEqual(result.returncode, 0, result.stderr)
        text = self.summary.read_text(encoding="utf-8")
        self.assertIn("**Would have skipped 60 failing test(s)**", text)
        # Sorted lexicographically the first 50 are M0, M1, M10..M19, ..., M5..M53.
        self.assertIn("`Ns.Cls.M53`", text)  # the 50th item is shown
        self.assertNotIn("`Ns.Cls.M54`", text)  # the 51st is not
        self.assertEqual(text.count("  - `Ns.Cls.M"), 50)
        self.assertIn("+10 more", text)

    def test_unwritable_summary_path_exits_nonzero(self) -> None:
        # An internal error (not an advisory condition): the summary file
        # cannot be written at all.
        prediction = self.write_prediction({"P": []})
        self.write_trx("test-results/a.trx", [("t1", "Ns.Cls.A", "Failed")])
        result = run_cli(
            "--prediction",
            str(prediction),
            "--trx-dir",
            str(self.trx_dir),
            "--summary",
            str(self.root / "no-such-dir" / "summary.md"),
        )
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("cannot write summary", result.stderr)


if __name__ == "__main__":
    unittest.main(verbosity=2)
