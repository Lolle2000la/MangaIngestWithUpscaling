#!/usr/bin/env python3
"""Unit tests for scripts/ci/slowest_tests.py (stdlib unittest, no pytest).

Run with:
    python3 -m unittest discover -s scripts/ci -p 'test_*.py'
"""

import contextlib
import io
import os
import re
import shutil
import sys
import tempfile
import unittest
from xml.sax.saxutils import escape

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import slowest_tests as st

TRX_NS = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"

HERE = os.path.dirname(os.path.abspath(__file__))
REAL_FIXTURE = os.path.join(HERE, "fixtures", "xunit_v3_sample.trx")


def build_trx(tests, with_result_summary=False):
    """Build a TRX document shaped like real xUnit v3 output.

    Each entry in `tests` is a dict with keys:
      id          - UnitTest id / UnitTestResult testId
      name        - UnitTestResult testName (full xUnit display name)
      outcome     - Passed / Failed / NotExecuted
      duration    - TimeSpan string, e.g. "00:00:01.5000000"
      class_name  - TestMethod className
      method      - TestMethod name
      assembly    - assembly display name; used to build a DLL path for storage/codeBase
      storage     - optional explicit UnitTest storage attribute (overrides assembly)
      code_base   - optional explicit TestMethod codeBase attribute
      no_method   - when True, omit the TestMethod element entirely
    """
    definitions = []
    results = []
    for t in tests:
        dll = f"/build/bin/{t.get('assembly', 'Unknown.Tests')}.dll"
        storage = t.get("storage", dll)
        code_base = t.get("code_base", dll)
        method_xml = ""
        if not t.get("no_method"):
            method_xml = (
                f'<TestMethod codeBase="{escape(code_base)}" '
                f'className="{escape(t.get("class_name", ""))}" '
                f'name="{escape(t.get("method", ""))}" '
                f'adapterTypeName="executor://abc/xunit.v3/4.0.4"/>'
            )
        definitions.append(
            f'<UnitTest id="{t["id"]}" name="{escape(t["name"])}" storage="{escape(storage)}">{method_xml}</UnitTest>'
        )
        results.append(
            f'<UnitTestResult testName="{escape(t["name"])}" outcome="{t["outcome"]}" '
            f'testId="{t["id"]}" duration="{t["duration"]}"/>'
        )
    summary = ""
    if with_result_summary:
        summary = (
            '<ResultSummary outcome="Completed"><Counters '
            f'total="{len(tests)}" executed="{len(tests)}" passed="{len(tests)}"/></ResultSummary>'
        )
    return (
        f'<TestRun id="run-1" runUser="ci" xmlns="{TRX_NS}">'
        f"<TestDefinitions>{''.join(definitions)}</TestDefinitions>"
        f"<Results>{''.join(results)}</Results>"
        f"{summary}"
        "</TestRun>"
    )


def write_trx(directory, filename, content):
    path = os.path.join(directory, filename)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        f.write(content)
    return path


def run_main(*argv):
    """Run slowest_tests.main with stdout captured; returns (exit_code, output)."""
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf):
        code = st.main(list(argv))
    return code, buf.getvalue()


def table_rows(output):
    """Extract (rank, class, test, duration, outcome) tuples from markdown table rows."""
    rows = []
    for line in output.splitlines():
        m = re.match(r"\|\s*(\d+)\s*\|([^|]*)\|([^|]*)\|([^|]*)\|([^|]*)\|$", line)
        if m:
            rows.append(tuple(part.strip() for part in m.groups()))
    return rows


def method_sequence(output):
    return [row[2] for row in table_rows(output)]


class DurationParsingTests(unittest.TestCase):
    def test_parses_timespan_formats(self):
        # Catches a duration parser that mis-handles the fractional part, the day
        # prefix, or the missing-fraction case.
        self.assertAlmostEqual(st.parse_duration("00:00:00.0930000"), 0.093)
        self.assertAlmostEqual(st.parse_duration("00:00:09.3810000"), 9.381)
        self.assertEqual(st.parse_duration("00:00:02"), 2.0)
        self.assertAlmostEqual(
            st.parse_duration("1.02:03:04.5000000"), 86400.0 + 2 * 3600 + 3 * 60 + 4.5
        )

    def test_rejects_malformed_values(self):
        for bad in (None, "", "   ", "abc", "00:00", "1:2:3:4", "xx:00:00.0", "0:0:0:0.1"):
            self.assertIsNone(st.parse_duration(bad), bad)

    def test_format_duration_units(self):
        self.assertEqual(st.format_duration(0.093), "93.0 ms")
        self.assertEqual(st.format_duration(0.9999), "999.9 ms")
        self.assertEqual(st.format_duration(9.381), "9.38 s")
        self.assertEqual(st.format_duration(None), "?")


class OutcomeTests(unittest.TestCase):
    def test_normalize_outcome(self):
        # xUnit v3 reports skipped tests as NotExecuted; a mapper that forgets this
        # would hide skips in the totals.
        self.assertEqual(st.normalize_outcome("Passed"), "passed")
        self.assertEqual(st.normalize_outcome("Failed"), "failed")
        self.assertEqual(st.normalize_outcome("NotExecuted"), "skipped")
        self.assertEqual(st.normalize_outcome("Skipped"), "skipped")
        self.assertEqual(st.normalize_outcome(None), "other")
        self.assertEqual(st.normalize_outcome("Timeout"), "other")


class RankingAndTotalsTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, ignore_errors=True)
        tests = [
            {"id": "t1", "name": "A.Tests.C.Slow", "outcome": "Passed", "duration": "00:00:03.0000000",
             "class_name": "A.Tests.C", "method": "Slow", "assembly": "A.Tests"},
            {"id": "t2", "name": "A.Tests.C.Fast", "outcome": "Passed", "duration": "00:00:00.2500000",
             "class_name": "A.Tests.C", "method": "Fast", "assembly": "A.Tests"},
            {"id": "t3", "name": "A.Tests.C.Medium", "outcome": "Passed", "duration": "00:00:01.5000000",
             "class_name": "A.Tests.C", "method": "Medium", "assembly": "A.Tests"},
        ]
        write_trx(self.dir, "a.trx", build_trx(tests))

    def test_ranking_is_descending_and_totals_sum(self):
        code, out = run_main(self.dir, "--top", "10")
        self.assertEqual(code, 0)
        self.assertEqual(
            method_sequence(out), ["Slow", "Medium", "Fast"]
        )  # catches an ascending or unsorted ranking
        rows = table_rows(out)
        self.assertEqual(rows[0][3], "3.00 s")
        self.assertEqual(rows[1][3], "1.50 s")
        self.assertEqual(rows[2][3], "250.0 ms")
        # 3.0 + 1.5 + 0.25 = 4.75 s total, 3 tests
        self.assertIn("3 tests, 4.75 s total, 0 failed, 0 skipped", out)

    def test_top_truncation_note(self):
        code, out = run_main(self.dir, "--top", "2")
        self.assertEqual(code, 0)
        self.assertEqual(len(table_rows(out)), 2)
        self.assertIn("1 faster tests not shown", out)

    def test_failed_and_skipped_counted(self):
        tests = [
            {"id": "f1", "name": "A.Tests.C.Fails", "outcome": "Failed", "duration": "00:00:01.0000000",
             "class_name": "A.Tests.C", "method": "Fails", "assembly": "A.Tests"},
            {"id": "s1", "name": "A.Tests.C.Skipped", "outcome": "NotExecuted", "duration": "00:00:00.0000000",
             "class_name": "A.Tests.C", "method": "Skipped", "assembly": "A.Tests"},
            {"id": "p1", "name": "A.Tests.C.Passes", "outcome": "Passed", "duration": "00:00:00.5000000",
             "class_name": "A.Tests.C", "method": "Passes", "assembly": "A.Tests"},
        ]
        path = write_trx(self.dir, "nested/outcomes.trx", build_trx(tests))
        code, out = run_main(path)
        self.assertEqual(code, 0)
        self.assertIn("3 tests, 1.50 s total, 1 failed, 1 skipped", out)
        outcomes = {row[2]: row[4] for row in table_rows(out)}
        self.assertEqual(outcomes, {"Fails": "failed", "Passes": "passed", "Skipped": "skipped"})


class GroupingTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, ignore_errors=True)

    def test_grouping_by_assembly_across_files(self):
        # File 1 carries two assemblies, file 2 a third: grouping must follow the
        # TRX storage/codeBase, not the file it came from.
        file1 = [
            {"id": "b1", "name": "B.Tests.X.Slow", "outcome": "Passed", "duration": "00:00:02.0000000",
             "class_name": "B.Tests.X", "method": "Slow", "assembly": "B.Tests"},
            {"id": "c1", "name": "C.Tests.Y.Fast", "outcome": "Passed", "duration": "00:00:00.1000000",
             "class_name": "C.Tests.Y", "method": "Fast", "assembly": "C.Tests"},
        ]
        file2 = [
            {"id": "b2", "name": "B.Tests.X.Medium", "outcome": "Passed", "duration": "00:00:01.0000000",
             "class_name": "B.Tests.X", "method": "Medium", "assembly": "B.Tests"},
        ]
        write_trx(self.dir, "one.trx", build_trx(file1))
        write_trx(self.dir, "two.trx", build_trx(file2))
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        # Assemblies ordered by total duration: B.Tests (3 s) before C.Tests (0.1 s).
        headers = [line for line in out.splitlines() if line.startswith("## ")]
        self.assertEqual(len(headers), 2)
        self.assertIn("B.Tests", headers[0])
        self.assertIn("C.Tests", headers[1])
        self.assertIn("2 tests, 3.00 s total", headers[0])
        self.assertIn("1 tests, 100.0 ms total", headers[1])
        self.assertIn("2 assembl", out)  # "2 assemblies"

    def test_same_assembly_in_two_files_merges(self):
        rec = {"id": None, "name": "A.Tests.C.T", "outcome": "Passed", "duration": "00:00:01.0000000",
               "class_name": "A.Tests.C", "method": "T", "assembly": "A.Tests"}
        f1 = dict(rec, id="x1")
        f2 = dict(rec, id="x2")
        write_trx(self.dir, "run1/a.trx", build_trx([f1]))
        write_trx(self.dir, "run2/a.trx", build_trx([f2]))
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        headers = [line for line in out.splitlines() if line.startswith("## ")]
        self.assertEqual(len(headers), 1)
        self.assertIn("2 tests, 2.00 s total", headers[0])

    def test_explicit_file_path_accepted(self):
        tests = [{"id": "t", "name": "A.Tests.C.T", "outcome": "Passed", "duration": "00:00:01.0000000",
                  "class_name": "A.Tests.C", "method": "T", "assembly": "A.Tests"}]
        path = write_trx(self.dir, "explicit.trx", build_trx(tests))
        code, out = run_main(path)
        self.assertEqual(code, 0)
        self.assertIn("A.Tests", out)


class ExtractionTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, ignore_errors=True)

    def test_class_and_method_from_test_method_and_params(self):
        tests = [
            {"id": "t1", "name": "Ns.Cls.Do_Thing(arg: 1)", "outcome": "Passed",
             "duration": "00:00:01.0000000", "class_name": "Ns.Cls", "method": "Do_Thing",
             "assembly": "T.Tests"},
        ]
        write_trx(self.dir, "a.trx", build_trx(tests))
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        row = table_rows(out)[0]
        self.assertEqual(row[1], "Ns.Cls")
        self.assertEqual(row[2], "Do_Thing(arg: 1)")  # theory parameters stay visible

    def test_fallback_without_test_method(self):
        # Some TRX writers omit TestMethod; the class/method must still come from the
        # testName instead of collapsing to "?".
        tests = [
            {"id": "t1", "name": "Ns.Other.Class.Method_Name", "outcome": "Passed",
             "duration": "00:00:01.0000000", "assembly": "T.Tests", "no_method": True},
        ]
        write_trx(self.dir, "a.trx", build_trx(tests))
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        row = table_rows(out)[0]
        self.assertEqual(row[1], "Ns.Other.Class")
        self.assertEqual(row[2], "Method_Name")

    def test_codebase_fallback_when_storage_missing(self):
        tests = [
            {"id": "t1", "name": "Ns.C.T", "outcome": "Passed", "duration": "00:00:01.0000000",
             "class_name": "Ns.C", "method": "T", "storage": "",
             "code_base": "/some/where/FromCodeBase.Tests.dll"},
        ]
        write_trx(self.dir, "a.trx", build_trx(tests))
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        self.assertIn("## FromCodeBase.Tests", out)


class DeduplicationTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, ignore_errors=True)

    def test_same_test_id_keeps_slowest_attempt(self):
        # A retried test reported twice under one testId must count once, with the
        # slowest attempt's duration.
        tests = [
            {"id": "same", "name": "A.Tests.C.T", "outcome": "Failed", "duration": "00:00:00.5000000",
             "class_name": "A.Tests.C", "method": "T", "assembly": "A.Tests"},
            {"id": "same", "name": "A.Tests.C.T", "outcome": "Passed", "duration": "00:00:02.0000000",
             "class_name": "A.Tests.C", "method": "T", "assembly": "A.Tests"},
        ]
        write_trx(self.dir, "a.trx", build_trx(tests))
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        self.assertIn("1 tests, 2.00 s total", out)
        self.assertEqual(len(table_rows(out)), 1)

    def test_distinct_theory_rows_sharing_a_name_stay_separate(self):
        # Regression: xUnit theory rows can share an identical testName (e.g. two
        # argument values rendering the same display name) while carrying distinct
        # testIds. Deduping by name would silently drop real test executions.
        tests = [
            {"id": "row-1", "name": "A.Tests.C.T(value: Auto)", "outcome": "Passed",
             "duration": "00:00:01.0000000", "class_name": "A.Tests.C", "method": "T",
             "assembly": "A.Tests"},
            {"id": "row-2", "name": "A.Tests.C.T(value: Auto)", "outcome": "Passed",
             "duration": "00:00:03.0000000", "class_name": "A.Tests.C", "method": "T",
             "assembly": "A.Tests"},
        ]
        write_trx(self.dir, "a.trx", build_trx(tests))
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        self.assertIn("2 tests, 4.00 s total", out)


class NonFatalTests(unittest.TestCase):
    def test_missing_directory_is_non_fatal(self):
        code, out = run_main("/nonexistent/results/dir")
        self.assertEqual(code, 0)
        self.assertIn("note:", out)

    def test_empty_directory_is_non_fatal(self):
        with tempfile.TemporaryDirectory() as d:
            code, out = run_main(d)
        self.assertEqual(code, 0)
        self.assertIn("no TRX files found", out)

    def test_malformed_file_is_skipped_with_note(self):
        with tempfile.TemporaryDirectory() as d:
            write_trx(d, "broken.trx", "<TestRun><Results>not closed")
            code, out = run_main(d)
        self.assertEqual(code, 0)
        self.assertIn("note: skipped", out)
        self.assertIn("broken.trx", out)

    def test_valid_file_still_summarised_alongside_broken(self):
        with tempfile.TemporaryDirectory() as d:
            write_trx(d, "broken.trx", "this is not xml at all")
            tests = [{"id": "t", "name": "A.Tests.C.T", "outcome": "Passed",
                      "duration": "00:00:01.0000000", "class_name": "A.Tests.C",
                      "method": "T", "assembly": "A.Tests"}]
            write_trx(d, "good.trx", build_trx(tests))
            code, out = run_main(d)
        self.assertEqual(code, 0)
        self.assertIn("A.Tests", out)
        self.assertIn("note: skipped", out)


class RealShapedFixtureTests(unittest.TestCase):
    def test_realistic_trx_end_to_end(self):
        # Mirrors a real xUnit v3 TRX: ResultSummary counters, storage attribute,
        # adapterTypeName, parameterised testName, seven-digit TimeSpan durations.
        tests = [
            {"id": "a8516d2f-a4dd-4537-8b17-08031468fdf9",
             "name": "MangaIngestWithUpscaling.Tests.Services.X.SlowTests.Slow_One",
             "outcome": "Passed", "duration": "00:00:09.3810000",
             "class_name": "MangaIngestWithUpscaling.Tests.Services.X.SlowTests",
             "method": "Slow_One", "assembly": "MangaIngestWithUpscaling.Tests"},
            {"id": "15b5ebeb-2a46-44d3-9376-13a3f33e57f2",
             "name": "MangaIngestWithUpscaling.Tests.Services.X.SlowTests.Skipped_One",
             "outcome": "NotExecuted", "duration": "00:00:00.0000000",
             "class_name": "MangaIngestWithUpscaling.Tests.Services.X.SlowTests",
             "method": "Skipped_One", "assembly": "MangaIngestWithUpscaling.Tests"},
            {"id": "c1848b7c-cd43-4786-ba78-ae79f1528d66",
             "name": "MangaIngestWithUpscaling.Tests.Services.X.SlowTests.Failing_WithParam(true)",
             "outcome": "Failed", "duration": "00:00:01.1230000",
             "class_name": "MangaIngestWithUpscaling.Tests.Services.X.SlowTests",
             "method": "Failing_WithParam", "assembly": "MangaIngestWithUpscaling.Tests"},
        ]
        with tempfile.TemporaryDirectory() as d:
            write_trx(
                os.path.join(d, "job"),
                "luca_host_2027-01-01_20_05_57.256319.trx",
                build_trx(tests, with_result_summary=True),
            )
            code, out = run_main(os.path.join(d, "job"), "--top", "25")
        self.assertEqual(code, 0)
        self.assertIn("## MangaIngestWithUpscaling.Tests — 3 tests", out)
        self.assertIn("10.50 s total", out)  # 9.381 + 1.123 + 0
        self.assertIn("1 failed, 1 skipped", out)
        rows = table_rows(out)
        self.assertEqual([r[2] for r in rows], ["Slow_One", "Failing_WithParam(true)", "Skipped_One"])
        self.assertEqual(rows[1][3], "1.12 s")
        self.assertEqual(rows[2][4], "skipped")


class CommittedRealTrxFixtureTests(unittest.TestCase):
    """Pin the parser against a fixture trimmed from a real xUnit v3 TRX run.

    `build_trx()` below encodes this script's assumptions about the TRX shape; only a
    real producer's file can catch an assumption that does not match xUnit v3 (a
    different attribute, nesting or outcome spelling).
    """

    def test_real_fixture_parses_into_exact_records(self):
        records = st.extract_records(REAL_FIXTURE)
        assembly = "MangaIngestWithUpscaling.Tests.UI"
        expected = [
            # (testId, class, display name, duration seconds, outcome)
            ("2d08cdba-6967-48f8-8a6a-06a6aee013d3",
             "MangaIngestWithUpscaling.Tests.UI.DeleteDialogsTests",
             "DeleteMangasDialog_DeclaresNonDismissibleDefaultOptionsAndCancelStillCloses",
             5.37, "passed"),
            ("5c669603-514b-4832-8ba0-bf25c7a6c674",
             "MangaIngestWithUpscaling.Tests.UI.MangasRenameTests",
             'Mangas_RowRename_TitleCollisionPromptRunsOutsideCircuitGateAndKeepsPersistedState'
             '(collisionResolution: Cancelled, expectedMessage: "Rename cancelled", expectedSeverity: Warning)',
             0.244, "passed"),
            ("b5469c71-4c8d-49f7-bf4a-d68bc364026b",
             "MangaIngestWithUpscaling.Tests.UI.BackgroundTaskQueue.TaskQueuesMangaGroupingUiTests",
             "PendingJobs_ConsumerBoostAppliesAtLowWaterAndHighWater"
             "(spoolBytes: 950, expectConsumerFirst: True)",
             0.05, "passed"),
            ("cc8584b3-0fb7-4207-92e7-2bf7e1a29ac2",
             "MangaIngestWithUpscaling.Tests.UI.BackgroundTaskQueue.TaskQueuesMangaGroupingUiTests",
             "PendingJobs_ConsumerBoostAppliesAtLowWaterAndHighWater"
             "(spoolBytes: 800, expectConsumerFirst: True)",
             0.063, "passed"),
            ("46afd9ab-8e66-4d61-93fe-79efb1f0f4df",
             "MangaIngestWithUpscaling.Tests.UI.Libraries.SimpleComponentTests",
             "Libraries_ShouldRenderEmptyState",
             0.0, "skipped"),
        ]
        self.assertEqual(len(records), len(expected))
        for (key, record), (test_id, class_name, method, duration, outcome) in zip(records, expected):
            with self.subTest(test_id=test_id):
                self.assertEqual(key, (assembly, test_id))
                self.assertEqual(record.assembly, assembly)
                self.assertEqual(record.class_name, class_name)
                self.assertEqual(record.method, method)
                self.assertAlmostEqual(record.duration, duration, places=6)
                self.assertEqual(record.outcome, outcome)

    def test_real_fixture_summary_totals_and_ranking(self):
        code, out = run_main(REAL_FIXTURE, "--top", "25")
        self.assertEqual(code, 0)
        # 5.370 + 0.244 + 0.063 + 0.050 + 0.000 = 5.727 s
        self.assertIn(
            "## MangaIngestWithUpscaling.Tests.UI — 5 tests, 5.73 s total, "
            "0 failed, 1 skipped, 0 other",
            out,
        )
        rows = table_rows(out)
        self.assertEqual(
            [(r[0], r[3], r[4]) for r in rows],
            [
                ("1", "5.37 s", "passed"),
                ("2", "244.0 ms", "passed"),
                ("3", "63.0 ms", "passed"),
                ("4", "50.0 ms", "passed"),
                ("5", "0.0 ms", "skipped"),
            ],
        )
        # Theory rows sharing a method keep their parameters in the display name.
        self.assertEqual(rows[2][2], rows[3][2].replace("950", "800"))

    def test_real_fixture_parses_the_not_executed_output_block(self):
        # The skipped test carries <Output><StdOut>…</StdOut></Output>; the parser must
        # still read that UnitTestResult (a child element, not a self-closing one).
        records = st.extract_records(REAL_FIXTURE)
        key, record = records[-1]
        self.assertEqual(key[1], "46afd9ab-8e66-4d61-93fe-79efb1f0f4df")
        self.assertEqual(record.outcome, "skipped")
        self.assertEqual(record.outcome_label, "skipped")


class MarkdownEscapingTests(unittest.TestCase):
    def test_pipes_and_line_breaks_cannot_break_the_table(self):
        # A theory parameter carrying `|` or a line break must stay inside its cell;
        # unescaped, `|` adds columns and a newline splits the row in the rendered
        # $GITHUB_STEP_SUMMARY table. XML character references keep the newline/tab
        # through the XML parser (literal ones would be normalised to spaces).
        trx = (
            f'<TestRun xmlns="{TRX_NS}"><TestDefinitions>'
            '<UnitTest id="e1" name="Ns.Cl|ass.Theory(param: &quot;a|b&quot;)" '
            'storage="/b/Escaping.Tests.dll">'
            '<TestMethod codeBase="/b/Escaping.Tests.dll" className="Ns.Cl|ass" name="Theory"/>'
            "</UnitTest></TestDefinitions><Results>"
            '<UnitTestResult testName="Ns.Cl|ass.Theory(param: &quot;a|b&quot;)&#10;'
            'second&#9;line" testId="e1" outcome="Passed" duration="00:00:01.0000000"/>'
            "</Results></TestRun>"
        )
        with tempfile.TemporaryDirectory() as d:
            path = write_trx(d, "escaping.trx", trx)
            code, out = run_main(path)
        self.assertEqual(code, 0)
        self.assertIn(
            '| 1 | Ns.Cl\\|ass | Theory(param: "a\\|b") second line | 1.00 s | passed |',
            out.splitlines(),
        )
        # No raw newline survived from the test name into a table row.
        self.assertEqual([l for l in out.splitlines() if "second" in l], [
            '| 1 | Ns.Cl\\|ass | Theory(param: "a\\|b") second line | 1.00 s | passed |'
        ])


class OtherOutcomeTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, ignore_errors=True)
        tests = [
            {"id": "o1", "name": "A.Tests.C.Errs", "outcome": "Error",
             "duration": "00:00:01.0000000", "class_name": "A.Tests.C", "method": "Errs",
             "assembly": "A.Tests"},
            {"id": "o2", "name": "A.Tests.C.Slows", "outcome": "Timeout",
             "duration": "00:00:01.0000000", "class_name": "A.Tests.C", "method": "Slows",
             "assembly": "A.Tests"},
            {"id": "o3", "name": "A.Tests.C.Aborts", "outcome": "Aborted",
             "duration": "00:00:01.0000000", "class_name": "A.Tests.C", "method": "Aborts",
             "assembly": "A.Tests"},
            {"id": "o4", "name": "A.Tests.C.Inconclusive_One", "outcome": "Inconclusive",
             "duration": "00:00:01.0000000", "class_name": "A.Tests.C",
             "method": "Inconclusive_One", "assembly": "A.Tests"},
            {"id": "o5", "name": "A.Tests.C.Passes", "outcome": "Passed",
             "duration": "00:00:01.0000000", "class_name": "A.Tests.C", "method": "Passes",
             "assembly": "A.Tests"},
        ]
        write_trx(self.dir, "other.trx", build_trx(tests))

    def test_other_outcomes_are_counted_in_the_markdown_header(self):
        # Catches outcomes outside Passed/Failed/NotExecuted disappearing from the
        # totals: an `Error` must not be reported only as "0 failed".
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        self.assertIn("5 tests, 5.00 s total, 0 failed, 0 skipped, 4 other", out)

    def test_other_outcomes_keep_their_raw_label_in_the_table(self):
        code, out = run_main(self.dir)
        self.assertEqual(code, 0)
        labels = {row[2]: row[4] for row in table_rows(out)}
        self.assertEqual(
            labels,
            {
                "Aborts": "aborted",
                "Errs": "error",
                "Inconclusive_One": "inconclusive",
                "Passes": "passed",
                "Slows": "timeout",
            },
        )

    def test_other_outcomes_are_counted_in_the_plain_header(self):
        code, out = run_main(self.dir, "--format", "plain")
        self.assertEqual(code, 0)
        self.assertTrue(
            out.startswith("== A.Tests: 5 tests, 5.000s, 0 failed, 0 skipped, 4 other")
        )
        self.assertIn("\terror", out)


class PlainFormatTests(unittest.TestCase):
    def test_plain_format_is_tab_separated(self):
        with tempfile.TemporaryDirectory() as d:
            tests = [{"id": "t", "name": "A.Tests.C.T", "outcome": "Passed",
                      "duration": "00:00:01.5000000", "class_name": "A.Tests.C",
                      "method": "T", "assembly": "A.Tests"}]
            write_trx(d, "a.trx", build_trx(tests))
            code, out = run_main(d, "--format", "plain")
        self.assertEqual(code, 0)
        self.assertTrue(out.startswith("== A.Tests: 1 tests, 1.500s, 0 failed, 0 skipped"))
        self.assertEqual(out.splitlines()[1], "1\tA.Tests.C\tT\t1500.0ms\tpassed")


if __name__ == "__main__":
    unittest.main()
