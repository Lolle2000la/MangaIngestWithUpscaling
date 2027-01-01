#!/usr/bin/env python3
"""Unit tests for scripts/ci/test_impact.py (the advisory test-impact predictor).

Run with: python3 scripts/ci/test_test_impact.py

Pinned here:
  * the JSON/Markdown output contract the CI `changes` job and the advisory
    `impact-report` job consume (schema, per-project totals, fallbacks,
    advisory wording, sorted FQNs);
  * diff parsing (hunk headers, added/removed lines, add/delete/rename and
    ``--no-renames`` shapes, BOM-tagged lines — generated EF migrations in
    this repo carry a UTF-8 BOM);
  * C# declaration parsing (kinds, namespaces, type chains, base lists,
    test attributes Fact/Theory incl. namespaced forms);
  * selection semantics (closure depth, ambiguity and closure caps, and the
    file-class policies: test files, test helpers, razor, razor.css, resx,
    csproj, docs/CI, unknown types, Program.cs startup wiring).

End-to-end cases run the real CLI (``test_impact.main``) against throwaway
git repositories in temporary directories. Project discovery in test_impact
is the hard-coded PROJ_DIRS table (directory prefixes — csproj files are
never parsed), so fixtures use the real project names and directory layout.
Most fixtures add ``Filler.cs``: the closure cap is 60% of all declarations,
and tiny repos would trip it accidentally and widen the prediction.
"""

from __future__ import annotations

import contextlib
import io
import json
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

SCRIPT_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SCRIPT_DIR))

import test_impact  # noqa: E402

SHARED_DIR = "src/MangaIngestWithUpscaling.Shared"
MAIN_DIR = "src/MangaIngestWithUpscaling"
TESTS_DIR = "test/MangaIngestWithUpscaling.Tests"
TESTS_UI_DIR = "test/MangaIngestWithUpscaling.Tests.UI"
TESTS_PROJ = "MangaIngestWithUpscaling.Tests"

CSPROJ = (
    '<Project Sdk="Microsoft.NET.Sdk">\n'
    "  <PropertyGroup>\n"
    "    <TargetFramework>net10.0</TargetFramework>\n"
    "  </PropertyGroup>\n"
    "</Project>\n"
)

# Unreferenced filler declarations: keep affected-declaration counts well
# below the closure cap (60% of all declarations) in small fixtures.
FILLER_CS = """namespace MangaIngestWithUpscaling.Shared;

public class Filler
{
    public int F1(int v) { return v; }
    public int F2(int v) { return v; }
    public int F3(int v) { return v; }
    public int F4(int v) { return v; }
    public int F5(int v) { return v; }
    public int F6(int v) { return v; }
    public int F7(int v) { return v; }
    public int F8(int v) { return v; }
}
"""


def hasher_cs(body: str = "return value * 2;") -> str:
    return (
        "namespace MangaIngestWithUpscaling.Shared;\n"
        "\n"
        "public class Hasher\n"
        "{\n"
        "    // compute the hash\n"
        "    public int ComputeHash(int value)\n"
        "    {\n"
        "        %s\n"
        "    }\n"
        "}\n" % body
    )


HASHER_TESTS_CS = """using MangaIngestWithUpscaling.Shared;
using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class HasherTests
{
    [Fact]
    public void ComputeHash_DoublesValue()
    {
        var hasher = new Hasher();
        Assert.Equal(4, hasher.ComputeHash(2));
    }

    [Fact]
    public void UnrelatedTest()
    {
        Assert.Equal(1, 1);
    }
}
"""

GREETER_CS = """using System;

namespace MangaIngestWithUpscaling.Shared;

public class Greeter
{
    // greet people
    public string Hello(string name)
    {
        return "Hello " + name;
    }
}
"""

GREETER_TESTS_CS = """using MangaIngestWithUpscaling.Shared;
using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class GreeterTests
{
    [Fact]
    public void Greets()
    {
        Assert.Equal("Hello x", new Greeter().Hello("x"));
    }
}
"""


def method_name(selected_fqn: str) -> str:
    """Last identifier of a selected_methods entry, spelling-agnostic.

    The predictor emits dot FQNs (``Namespace.Class.Method``); its internal
    test_key uses ``Namespace.Class::Method``. Selection tests pin *which*
    tests are selected, and pin the exact spelling separately in
    CliEndToEndTests.test_end_to_end_selected_fqn_format.
    """
    return selected_fqn.split("::")[-1].split(".")[-1]


class RepoTestCase(unittest.TestCase):
    """A throwaway git repo laid out like the real repo (PROJ_DIRS names)."""

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="test-impact-fixture-")
        self.addCleanup(self._tmp.cleanup)
        self.root = Path(self._tmp.name)
        self.repo = self.root / "repo"
        self.repo.mkdir()
        self.out_dir = self.root / "out"
        self.out_dir.mkdir()
        self._run_number = 0
        self.git("init", "-q")
        self.git("config", "user.name", "CI Test")
        self.git("config", "user.email", "ci@example.com")
        # The developer machine and CI may configure commit signing globally;
        # throwaway repos must not depend on a signing agent.
        self.git("config", "commit.gpgsign", "false")
        self.git("config", "tag.gpgsign", "false")

    def git(self, *args: str) -> str:
        proc = subprocess.run(
            ["git", "-C", str(self.repo), *args], capture_output=True, text=True, timeout=30
        )
        self.assertEqual(proc.returncode, 0, "git %s failed: %s" % (" ".join(args), proc.stderr))
        return proc.stdout.strip()

    def write(self, rel: str, text: str) -> None:
        path = self.repo / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def commit(self, message: str) -> str:
        self.git("add", "-A")
        self.git("commit", "-qm", message)
        return self.git("rev-parse", "HEAD")

    def predict(self, base: str, head: str, *extra_args: str) -> tuple[dict, str]:
        """Run the real CLI in-process; returns (JSON payload, summary text)."""
        self._run_number += 1
        out_json = self.out_dir / ("prediction-%d.json" % self._run_number)
        out_md = self.out_dir / ("summary-%d.md" % self._run_number)
        args = [
            "--repo", str(self.repo),
            "--base", base,
            "--head", head,
            "--output", str(out_json),
            "--summary", str(out_md),
            "--workers", "1",
            *extra_args,
        ]
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            rc = test_impact.main(args)
        self.assertEqual(rc, 0, stdout.getvalue())
        return json.loads(out_json.read_text(encoding="utf-8")), out_md.read_text(encoding="utf-8")

    def selected_names(self, payload: dict, project: str = TESTS_PROJ) -> list[str]:
        return sorted(method_name(m) for m in payload["projects"][project]["selected_methods"])

class CliEndToEndTests(RepoTestCase):
    """The real CLI against a tiny repo: schema, selection, summary, exit codes."""

    def build_standard_pair(self) -> str:
        """Baseline: Shared/Hasher.cs + Tests/HasherTests.cs referencing it."""
        self.write(f"{SHARED_DIR}/MangaIngestWithUpscaling.Shared.csproj", CSPROJ)
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Hasher.cs", hasher_cs())
        self.write(f"{TESTS_DIR}/MangaIngestWithUpscaling.Tests.csproj", CSPROJ)
        self.write(f"{TESTS_DIR}/HasherTests.cs", HASHER_TESTS_CS)
        return self.commit("baseline")

    def change_hasher_body(self) -> str:
        self.write(f"{SHARED_DIR}/Hasher.cs", hasher_cs("return value * 3;"))
        return self.commit("change method body")

    def test_end_to_end_schema_and_metadata(self) -> None:
        base = self.build_standard_pair()
        head = self.change_hasher_body()
        payload, _ = self.predict(base, head)

        self.assertEqual(
            set(payload),
            {"version", "base", "head", "projects", "totals", "fallbacks",
             "changed_file_count", "duration_ms"},
        )
        self.assertEqual(payload["version"], 1)
        self.assertEqual(payload["base"], base)
        self.assertEqual(payload["head"], head)
        # Every test project appears, in the stable TEST_PROJECTS order.
        self.assertEqual(list(payload["projects"]), list(test_impact.TEST_PROJECTS))
        total_selected = 0
        total_all = 0
        for info in payload["projects"].values():
            self.assertEqual(set(info), {"total_methods", "selected_count", "selected_methods"})
            self.assertIsInstance(info["total_methods"], int)
            self.assertEqual(info["selected_count"], len(info["selected_methods"]))
            self.assertEqual(info["selected_methods"], sorted(info["selected_methods"]))
            total_selected += info["selected_count"]
            total_all += info["total_methods"]
        self.assertEqual(payload["totals"], {"total_methods": total_all,
                                             "selected_methods": total_selected})
        self.assertEqual(payload["totals"]["total_methods"], 2)  # both HasherTests methods
        self.assertEqual(payload["changed_file_count"], 1)
        self.assertEqual(payload["fallbacks"], [])
        self.assertIsInstance(payload["duration_ms"], int)
        self.assertGreaterEqual(payload["duration_ms"], 0)

    def test_end_to_end_selected_fqn_format(self) -> None:
        # The changed method body is referenced by ComputeHash_DoublesValue;
        # UnrelatedTest must stay out. The FQN spelling is the one documented
        # in the module docstring and consumed by impact_report.py's TRX
        # comparison (className + "." + name).
        base = self.build_standard_pair()
        head = self.change_hasher_body()
        payload, _ = self.predict(base, head)
        info = payload["projects"][TESTS_PROJ]
        self.assertEqual(info["selected_count"], 1)
        self.assertNotIn("UnrelatedTest", "".join(info["selected_methods"]))
        expected = "MangaIngestWithUpscaling.Tests.HasherTests.ComputeHash_DoublesValue"
        self.assertEqual(
            info["selected_methods"], [expected],
            "selected_methods entries must be 'Namespace.Class.Method' FQNs "
            "(module docstring schema; impact_report.py compares them against "
            "TRX className + '.' + name)",
        )
        self.assertEqual(info["selected_methods"], sorted(info["selected_methods"]))

    def test_end_to_end_summary_content(self) -> None:
        base = self.build_standard_pair()
        head = self.change_hasher_body()
        payload, summary = self.predict(base, head)

        self.assertIn("advisory", summary)
        self.assertIn("no tests are skipped", summary)
        self.assertIn("- base: `%s`" % base, summary)
        self.assertIn("- head: `%s`" % head, summary)
        self.assertIn("- changed files: 1", summary)
        # Project row and TOTAL row match the JSON.
        self.assertIn("| MangaIngestWithUpscaling.Tests | 1 | 2 | 50.0% |", summary)
        match = re.search(
            r"\| \*\*TOTAL\*\* \| \*\*(\d+)\*\* \| \*\*(\d+)\*\* \| \*\*([\d.]+)%\*\* \|", summary
        )
        self.assertIsNotNone(match, summary)
        self.assertEqual(int(match.group(1)), payload["totals"]["selected_methods"])
        self.assertEqual(int(match.group(2)), payload["totals"]["total_methods"])
        self.assertEqual(match.group(3), "50.0")
        self.assertIn("No fallback triggers fired.", summary)

    def test_identical_base_and_head_select_nothing(self) -> None:
        sha = self.build_standard_pair()
        payload, summary = self.predict(sha, sha)
        self.assertEqual(payload["changed_file_count"], 0)
        self.assertEqual(payload["totals"]["selected_methods"], 0)
        self.assertEqual(payload["fallbacks"], [])
        self.assertIn("No fallback triggers fired.", summary)

    def test_missing_repo_exits_nonzero(self) -> None:
        stderr = io.StringIO()
        with contextlib.redirect_stderr(stderr):
            with self.assertRaises(SystemExit) as ctx:
                test_impact.main([
                    "--repo", str(self.root / "no-such-dir"),
                    "--base", "a" * 40, "--head", "b" * 40,
                    "--output", str(self.out_dir / "p.json"),
                ])
        self.assertNotEqual(ctx.exception.code, 0)

    def test_cli_entrypoint_exits_zero(self) -> None:
        # CI invokes the script directly, not main(): pin the __main__ path.
        base = self.build_standard_pair()
        head = self.change_hasher_body()
        out_json = self.out_dir / "cli.json"
        proc = subprocess.run(
            [sys.executable, str(SCRIPT_DIR / "test_impact.py"),
             "--repo", str(self.repo), "--base", base, "--head", head,
             "--output", str(out_json), "--workers", "1"],
            capture_output=True, text=True, timeout=60,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("advisory/shadow mode", proc.stdout)
        payload = json.loads(out_json.read_text(encoding="utf-8"))
        self.assertEqual(payload["base"], base)
        self.assertEqual(payload["changed_file_count"], 1)


class DiffParsingTests(unittest.TestCase):
    """parse_diff: hunk headers, line buckets, file statuses, BOM tolerance."""

    def test_hunk_headers_and_added_removed_lines(self) -> None:
        diff = (
            "diff --git a/src/Lib/Widget.cs b/src/Lib/Widget.cs\n"
            "index 1111111..2222222 100644\n"
            "--- a/src/Lib/Widget.cs\n"
            "+++ b/src/Lib/Widget.cs\n"
            "@@ -1,3 +1,3 @@\n"
            " using System;\n"
            "-namespace Old;\n"
            "+namespace New;\n"
            "@@ -10,0 +11,2 @@\n"
            "+    // added line\n"
            "+    public int X => 1;\n"
        )
        files = test_impact.parse_diff(diff)
        self.assertEqual(len(files), 1)
        f = files[0]
        self.assertEqual(f.path, "src/Lib/Widget.cs")
        self.assertEqual(f.status, "M")
        self.assertEqual(len(f.hunks), 2)
        h0, h1 = f.hunks
        self.assertEqual((h0.old_start, h0.old_len, h0.new_start, h0.new_len), (1, 3, 1, 3))
        self.assertEqual(h0.removed, ["namespace Old;"])
        self.assertEqual(h0.added, ["namespace New;"])
        # pure-addition hunk: old_len 0, and old_ranges() skips it
        self.assertEqual((h1.old_start, h1.old_len, h1.new_start, h1.new_len), (10, 0, 11, 2))
        self.assertEqual(len(h1.added), 2)
        self.assertEqual(h1.removed, [])
        self.assertEqual(list(f.old_ranges()), [(1, 3)])

    def test_delete_rename_and_no_renames_statuses(self) -> None:
        deleted = (
            "diff --git a/src/Lib/Gone.cs b/src/Lib/Gone.cs\n"
            "deleted file mode 100644\n"
            "index 1111111..0000000\n"
            "--- a/src/Lib/Gone.cs\n"
            "+++ /dev/null\n"
            "@@ -1,2 +0,0 @@\n"
            "-using System;\n"
            "-namespace Old;\n"
        )
        files = test_impact.parse_diff(deleted)
        self.assertEqual(len(files), 1)
        self.assertEqual(files[0].status, "D")
        self.assertEqual(files[0].path, "src/Lib/Gone.cs")
        self.assertIsNone(files[0].old_path)

        renamed = (
            "diff --git a/src/Lib/Old.cs b/src/Lib/New.cs\n"
            "similarity index 90%\n"
            "rename from src/Lib/Old.cs\n"
            "rename to src/Lib/New.cs\n"
            "--- a/src/Lib/Old.cs\n"
            "+++ b/src/Lib/New.cs\n"
            "@@ -1 +1 @@\n"
            "-a\n"
            "+b\n"
        )
        files = test_impact.parse_diff(renamed)
        self.assertEqual(len(files), 1)
        self.assertEqual(files[0].status, "R")
        self.assertEqual(files[0].path, "src/Lib/New.cs")
        self.assertEqual(files[0].old_path, "src/Lib/Old.cs")

        # analyze_commit always diffs with --no-renames: a rename arrives as
        # an add plus a delete, not as status R.
        no_renames = (
            "diff --git a/src/Lib/Old.cs b/src/Lib/Old.cs\n"
            "deleted file mode 100644\n"
            "--- a/src/Lib/Old.cs\n"
            "+++ /dev/null\n"
            "@@ -1 +0,0 @@\n"
            "-a\n"
            "diff --git a/src/Lib/New.cs b/src/Lib/New.cs\n"
            "new file mode 100644\n"
            "--- /dev/null\n"
            "+++ b/src/Lib/New.cs\n"
            "@@ -0,0 +1 @@\n"
            "+b\n"
        )
        files = test_impact.parse_diff(no_renames)
        self.assertEqual([(f.path, f.status) for f in files],
                         [("src/Lib/Old.cs", "D"), ("src/Lib/New.cs", "A")])

    def test_bom_tagged_first_line(self) -> None:
        # Generated files in this repo (EF migrations) carry a UTF-8 BOM; when
        # their first line changes, the diff's content line is BOM-prefixed.
        # parse_diff must keep the raw text, and the classifiers must not let
        # the BOM defeat using-only / comment-only detection.
        diff = (
            "diff --git a/src/Lib/Widget.cs b/src/Lib/Widget.cs\n"
            "@@ -1 +1 @@\n"
            "-\ufeffusing System;\n"
            "+\ufeffusing System.IO;\n"
        )
        files = test_impact.parse_diff(diff)
        self.assertEqual(len(files), 1)
        h = files[0].hunks[0]
        self.assertEqual(h.added, ["\ufeffusing System.IO;"])
        self.assertEqual(h.removed, ["\ufeffusing System;"])
        self.assertTrue(files[0].is_using_only_hunk(h))
        self.assertFalse(files[0].has_preprocessor_change()[0])

        comment_diff = (
            "diff --git a/src/Lib/Widget.cs b/src/Lib/Widget.cs\n"
            "@@ -1 +1 @@\n"
            "-\ufeff// old note\n"
            "+\ufeff// new note\n"
        )
        files = test_impact.parse_diff(comment_diff)
        h = files[0].hunks[0]
        self.assertTrue(test_impact.ChangedFile.is_comment_or_blank_hunk(h))
        self.assertTrue(files[0].is_comment_or_whitespace_only())


class DeclarationParsingTests(unittest.TestCase):
    """parse_cs_source: declaration kinds, namespaces, chains, test attributes."""

    def test_kinds_namespace_chain_and_bases(self) -> None:
        src = """namespace Acme.Widgets;

public interface IWidget
{
    int Size { get; }
}

public class Outer : BaseThing, IDisposable
{
    public const int Limit = 10;
    private string _name = "x";
    public int Prop => 42;
    public string Name { get; set; }
    public int Fast() => 1;

    public Outer()
    {
        _name = "ctor";
    }

    public int Compute(int v)
    {
        return v + 1;
    }
}
"""
        decls, has_top, has_test = test_impact.parse_cs_source(src)
        self.assertFalse(has_top)
        self.assertFalse(has_test)
        kinds = {(d["kind"], d["name"]) for d in decls}
        self.assertIn(("Type", "IWidget"), kinds)
        self.assertIn(("Property", "Size"), kinds)
        self.assertIn(("Type", "Outer"), kinds)
        self.assertIn(("Field", "Limit"), kinds)
        self.assertIn(("Field", "_name"), kinds)
        self.assertIn(("Property", "Prop"), kinds)      # expression-bodied property
        self.assertIn(("Property", "Name"), kinds)      # accessor-block property
        self.assertIn(("Method", "Fast"), kinds)        # expression-bodied method
        self.assertIn(("Ctor", "Outer"), kinds)
        self.assertIn(("Method", "Compute"), kinds)

        outer = next(d for d in decls if d["kind"] == "Type" and d["name"] == "Outer")
        self.assertEqual(outer["ns"], "Acme.Widgets")
        self.assertEqual(outer["base_names"], ["BaseThing", "IDisposable"])
        self.assertEqual(outer["chain"], [])
        compute = next(d for d in decls if d["name"] == "Compute")
        self.assertEqual(compute["chain"], ["Outer"])
        self.assertEqual(compute["ns"], "Acme.Widgets")

    def test_test_attribute_detection(self) -> None:
        src = """namespace Acme.Widgets;

public class Case
{
    [Fact]
    public void PlainFact()
    {
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void TheoryMethod(int v)
    {
    }

    [Xunit.Fact]
    public void NamespacedFact()
    {
    }

    [InlineData(3)]
    public void OnlyInlineData(int v)
    {
    }
}
"""
        decls, _, has_test = test_impact.parse_cs_source(src)
        self.assertTrue(has_test)
        by_name = {d["name"]: d for d in decls if d["kind"] == "Method"}
        for name in ("PlainFact", "TheoryMethod", "NamespacedFact"):
            d = by_name[name]
            self.assertTrue(d["is_test"], name)
            self.assertEqual(d["test_key"], "Acme.Widgets.Case::" + name)
            self.assertEqual(d["test_fqn"], "Acme.Widgets.Case." + name)
        self.assertFalse(by_name["OnlyInlineData"]["is_test"])
        self.assertIsNone(by_name["OnlyInlineData"]["test_key"])

    def test_nested_types_and_enum_members(self) -> None:
        src = """namespace Acme.Widgets;

public class Outer
{
    public class Nested
    {
        [Fact]
        public void NestedTest()
        {
            var o = new Outer();
        }
    }

    public enum Mode
    {
        Alpha,
        Beta = 2
    }
}
"""
        decls, _, _ = test_impact.parse_cs_source(src)
        nested_test = next(d for d in decls if d["name"] == "NestedTest")
        self.assertTrue(nested_test["is_test"])
        self.assertEqual(nested_test["chain"], ["Outer", "Nested"])
        self.assertEqual(nested_test["test_key"], "Acme.Widgets.Outer.Nested::NestedTest")
        nested = next(d for d in decls if d["kind"] == "Type" and d["name"] == "Nested")
        self.assertEqual(nested["chain"], ["Outer"])
        enum_members = [d["name"] for d in decls if d["kind"] == "EnumMember"]
        self.assertEqual(enum_members, ["Alpha", "Beta"])


class HunkMappingTests(RepoTestCase):
    """Diff hunk -> declaration mapping and the fallback widening policies."""

    def test_comment_only_change_selects_nothing(self) -> None:
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS)
        self.write(f"{TESTS_DIR}/GreeterTests.cs", GREETER_TESTS_CS)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS.replace(
            "// greet people", "// greet people nicely"))
        head = self.commit("comment only")
        payload, _ = self.predict(base, head)
        self.assertEqual(payload["changed_file_count"], 1)
        self.assertEqual(payload["fallbacks"], [])
        self.assertEqual(payload["totals"]["selected_methods"], 0)

    def test_using_only_hunk_maps_to_all_file_declarations(self) -> None:
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS)
        self.write(f"{TESTS_DIR}/GreeterTests.cs", GREETER_TESTS_CS)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS.replace(
            "using System;", "using System.IO;"))
        head = self.commit("using only")
        payload, summary = self.predict(base, head)
        # The using change seeds every declaration of the file, so the test
        # referencing Hello is selected even though no hunk mapped to a decl.
        self.assertEqual(self.selected_names(payload), ["Greets"])
        self.assertEqual(
            payload["fallbacks"],
            ["using directives (%s/Greeter.cs) — mapped to all file declarations" % SHARED_DIR],
        )
        self.assertIn("## Fallback triggers", summary)

    def test_preprocessor_change_widens_affected_projects(self) -> None:
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS)
        self.write(f"{TESTS_DIR}/GreeterTests.cs", GREETER_TESTS_CS)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Greeter.cs", "#nullable enable\n" + GREETER_CS)
        head = self.commit("preprocessor")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["preprocessor directive (%s/Greeter.cs: #nullable enable)" % SHARED_DIR],
        )
        # Shared affects every test project; only the Tests fixture has methods.
        self.assertEqual(self.selected_names(payload), ["Greets"])
        for project in test_impact.TEST_PROJECTS:
            info = payload["projects"][project]
            # A broad trigger selects the project's ENTIRE method set.
            self.assertEqual(info["selected_count"], info["total_methods"])

    def test_unmapped_hunk_widens_affected_projects(self) -> None:
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS)
        self.write(f"{TESTS_DIR}/GreeterTests.cs", GREETER_TESTS_CS)
        self.write(f"{SHARED_DIR}/Loose.cs", "int looseValue = 1;\n")
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Loose.cs", "int looseValue = 2;\n")
        head = self.commit("change loose")
        payload, _ = self.predict(base, head)
        self.assertEqual(payload["fallbacks"], [
            "unmapped hunks (%s/Loose.cs)" % SHARED_DIR,
            "no hunks attributed to declarations (%s/Loose.cs)" % SHARED_DIR,
        ])
        self.assertEqual(self.selected_names(payload), ["Greets"])

    def test_deleted_member_maps_from_old_side(self) -> None:
        legacy_cs = """namespace MangaIngestWithUpscaling.Shared;

public class Legacy
{
    public int OldMethod(int value)
    {
        return value - 1;
    }

    public int KeepMethod(int value)
    {
        return value + 1;
    }
}
"""
        legacy_tests = """using MangaIngestWithUpscaling.Shared;
using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class LegacyTests
{
    [Fact]
    public void CallsOld()
    {
        Assert.Equal(0, new Legacy().OldMethod(1));
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Legacy.cs", legacy_cs)
        self.write(f"{TESTS_DIR}/LegacyTests.cs", legacy_tests)
        base = self.commit("baseline")
        # Delete only OldMethod: the old-side mapping must seed it.
        self.write(f"{SHARED_DIR}/Legacy.cs", legacy_cs.replace(
            """    public int OldMethod(int value)
    {
        return value - 1;
    }

""", ""))
        head = self.commit("delete member")
        payload, _ = self.predict(base, head)
        self.assertEqual(self.selected_names(payload), ["CallsOld"])

    def test_transitive_reference_depth_limit(self) -> None:
        # Test -> FarMethod -> MidMethod -> NearMethod; changing NearMethod is
        # two reference hops below the test. Default depth (1) must not reach
        # it; --max-depth 2 must.
        chain_cs = """namespace MangaIngestWithUpscaling.Shared;

public class NearType
{
    public int NearMethod(int v) { return v + 1; }
}

public class MidType
{
    public int MidMethod(int v) { return new NearType().NearMethod(v) + 1; }
}

public class FarType
{
    public int FarMethod(int v) { return new MidType().MidMethod(v) + 1; }
}
"""
        chain_tests = """using MangaIngestWithUpscaling.Shared;
using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class ChainTests
{
    [Fact]
    public void CallsFar()
    {
        Assert.Equal(1, new FarType().FarMethod(0));
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Chain.cs", chain_cs)
        self.write(f"{TESTS_DIR}/ChainTests.cs", chain_tests)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Chain.cs", chain_cs.replace("return v + 1;", "return v + 2;"))
        head = self.commit("change NearMethod")

        payload, _ = self.predict(base, head)
        self.assertEqual(payload["projects"][TESTS_PROJ]["selected_methods"], [])
        self.assertEqual(payload["fallbacks"], [])

        payload, _ = self.predict(base, head, "--max-depth", "2")
        self.assertEqual(self.selected_names(payload), ["CallsFar"])

    def test_ambiguous_name_index_cap_skips_seed(self) -> None:
        # 'Shared' is referenced by 4 declarations; --max-index 1 makes every
        # seed too ambiguous to propagate, so nothing is selected.
        amb_cs = """namespace MangaIngestWithUpscaling.Shared;

public class Amb
{
    public int Shared(int v) { return v; }
}
"""
        amb_tests = """using MangaIngestWithUpscaling.Shared;
using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class AmbTestsA
{
    [Fact]
    public void UsesSharedA()
    {
        Assert.Equal(1, new Amb().Shared(1));
    }
}

public class AmbTestsB
{
    [Fact]
    public void UsesSharedB()
    {
        Assert.Equal(1, new Amb().Shared(1));
    }
}
"""
        self.write(f"{SHARED_DIR}/Amb.cs", amb_cs)
        self.write(f"{TESTS_DIR}/AmbTests.cs", amb_tests)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Amb.cs", amb_cs.replace("return v;", "return v + 1;"))
        head = self.commit("change Shared")

        payload, _ = self.predict(base, head)
        self.assertEqual(self.selected_names(payload), ["UsesSharedA", "UsesSharedB"])

        payload, _ = self.predict(base, head, "--max-index", "1")
        self.assertEqual(payload["projects"][TESTS_PROJ]["selected_methods"], [])
        self.assertEqual(payload["fallbacks"], [])

    def test_closure_cap_widens_project_closures(self) -> None:
        # 7 test methods reference the seed -> affected declarations exceed
        # the 60% closure cap (12 declarations here, cap 7); the closure must
        # widen to the project closures instead of silently truncating.
        hub_cs = """namespace MangaIngestWithUpscaling.Shared;

public class Hub
{
    public int HubMethod(int v) { return v; }
}
"""
        many_tests = """using MangaIngestWithUpscaling.Shared;
using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class ManyTests
{
%s
}
""" % "\n".join("""    [Fact]
    public void UsesHub%d()
    {
        Assert.Equal(1, new Hub().HubMethod(%d));
    }""" % (i, i) for i in range(1, 8))
        ui_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests.UI;

public class UiTests
{
    [Fact]
    public void UiOnly()
    {
        Assert.Equal(1, 1);
    }
}
"""
        # No Filler here: the cap must trip, and Filler would raise it.
        self.write(f"{SHARED_DIR}/Hub.cs", hub_cs)
        self.write(f"{TESTS_DIR}/ManyTests.cs", many_tests)
        self.write(f"{TESTS_UI_DIR}/UiTests.cs", ui_tests)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Hub.cs", hub_cs.replace("return v;", "return v + 1;"))
        head = self.commit("change HubMethod")
        payload, _ = self.predict(base, head)

        self.assertEqual(len(payload["fallbacks"]), 1)
        self.assertTrue(payload["fallbacks"][0].startswith("closure cap exceeded"),
                        payload["fallbacks"])
        self.assertEqual(self.selected_names(payload),
                         ["UsesHub%d" % i for i in range(1, 8)])
        # Widening reached Tests.UI even though nothing there references Hub.
        self.assertEqual(self.selected_names(payload, "MangaIngestWithUpscaling.Tests.UI"),
                         ["UiOnly"])


class FileClassPolicyTests(RepoTestCase):
    """Per-file-class selection policies (test files, helpers, razor, resx,
    csproj, docs, unknown types, Program.cs startup wiring)."""

    def test_changed_test_file_selects_all_its_test_methods(self) -> None:
        base = self._build_standard_pair()
        self.write(f"{TESTS_DIR}/HasherTests.cs", HASHER_TESTS_CS.replace(
            "Assert.Equal(1, 1);", "Assert.Equal(2, 2);"))
        head = self.commit("change test body")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["changed test file (%s/HasherTests.cs)" % TESTS_DIR],
        )
        # Changing a test file must select ALL of its test methods, not just
        # those reachable by name closure (the file's own method names are
        # self-identifiers, excluded from the ref index).
        self.assertEqual(
            self.selected_names(payload),
            ["ComputeHash_DoublesValue", "UnrelatedTest"],
        )

    def _build_standard_pair(self) -> str:
        self.write(f"{SHARED_DIR}/MangaIngestWithUpscaling.Shared.csproj", CSPROJ)
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Hasher.cs", hasher_cs())
        self.write(f"{TESTS_DIR}/MangaIngestWithUpscaling.Tests.csproj", CSPROJ)
        self.write(f"{TESTS_DIR}/HasherTests.cs", HASHER_TESTS_CS)
        return self.commit("baseline")

    def test_test_helper_file_uses_declaration_closure(self) -> None:
        helper_cs = """namespace MangaIngestWithUpscaling.Tests;

public static class TestHelpers
{
    public static int Twice(int value) { return value * 2; }
}
"""
        use_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class UseTests
{
    [Fact]
    public void UsesHelper()
    {
        Assert.Equal(4, TestHelpers.Twice(2));
    }
}
"""
        no_ref_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class NoRefTests
{
    [Fact]
    public void NoRef()
    {
        Assert.Equal(1, 1);
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{TESTS_DIR}/TestHelpers.cs", helper_cs)
        self.write(f"{TESTS_DIR}/UseTests.cs", use_tests)
        self.write(f"{TESTS_DIR}/NoRefTests.cs", no_ref_tests)
        base = self.commit("baseline")

        # A helper file WITHOUT test methods: closure from its declarations,
        # not the whole suite.
        self.write(f"{TESTS_DIR}/TestHelpers.cs",
                   helper_cs.replace("return value * 2;", "return value * 3;"))
        head = self.commit("change helper")
        payload, _ = self.predict(base, head)
        self.assertEqual(payload["fallbacks"],
                         ["test helper mapping (%s/TestHelpers.cs)" % TESTS_DIR])
        self.assertEqual(self.selected_names(payload), ["UsesHelper"])

        # ... unless the helper uses tricky features: then the project widens.
        self.write(f"{TESTS_DIR}/TestHelpers.cs", helper_cs.replace(
            "return value * 2;", "return value * 3;") + """
public class DbFixture
{
    public int Value { get; set; }
}

public class DbCollection : IClassFixture<DbFixture>
{
}
""")
        head = self.commit("tricky helper")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["test infrastructure with tricky features (%s/TestHelpers.cs)" % TESTS_DIR],
        )
        # Broad widening selects NoRef too — the discriminator vs closure.
        self.assertEqual(self.selected_names(payload), ["NoRef", "UsesHelper"])

    def test_razor_and_razor_css_map_to_component(self) -> None:
        counter_razor = """<h1>Counter</h1>

<p>Count: @count</p>

@code {
    private int count = 0;
}
"""
        counter_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class CounterTests
{
    [Fact]
    public void ComponentExists()
    {
        var c = new Counter();
        Assert.NotNull(c);
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{MAIN_DIR}/Components/Counter.razor", counter_razor)
        self.write(f"{MAIN_DIR}/Components/Counter.razor.css", "p { color: red; }\n")
        self.write(f"{TESTS_DIR}/CounterTests.cs", counter_tests)
        base = self.commit("baseline")

        self.write(f"{MAIN_DIR}/Components/Counter.razor", counter_razor.replace(
            "<p>Count: @count</p>", "<p>Count: @count (updated)</p>"))
        head = self.commit("change razor")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["razor component mapping (%s/Components/Counter.razor -> Counter)" % MAIN_DIR],
        )
        self.assertEqual(self.selected_names(payload), ["ComponentExists"])

        self.write(f"{MAIN_DIR}/Components/Counter.razor.css", "p { color: blue; }\n")
        head2 = self.commit("change razor.css")
        # Base is the razor commit so the diff isolates the .css change.
        payload, _ = self.predict(head, head2)
        self.assertEqual(
            payload["fallbacks"],
            ["razor.css -> component (%s/Components/Counter.razor.css -> Counter)" % MAIN_DIR],
        )
        self.assertEqual(self.selected_names(payload), ["ComponentExists"])

    def test_resx_keys_and_component_seed(self) -> None:
        resx = """<?xml version="1.0" encoding="utf-8"?>
<root>
  <data name="HelloWorld"><value>Hello</value></data>
  <data name="GoodbyeMessage"><value>Bye</value></data>
</root>
"""
        resx_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class ResxTests
{
    [Fact]
    public void KeyExists()
    {
        Assert.Contains("HelloWorld", new[] { "HelloWorld" });
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Resources/Strings.resx", resx)
        self.write(f"{TESTS_DIR}/ResxTests.cs", resx_tests)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Resources/Strings.resx",
                   resx.replace("<value>Hello</value>", "<value>Hi</value>"))
        head = self.commit("change resx")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["resx keys/component (%s/Resources/Strings.resx: 2 keys, component Strings)"
             % SHARED_DIR],
        )
        # The test asserts the key as a string literal -> selected via seeds.
        self.assertEqual(self.selected_names(payload), ["KeyExists"])

    def test_csproj_change_widens_dependent_test_projects(self) -> None:
        some_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class SomeTests
{
    [Fact]
    public void One()
    {
        Assert.Equal(1, 1);
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/MangaIngestWithUpscaling.Shared.csproj", CSPROJ)
        self.write(f"{TESTS_DIR}/SomeTests.cs", some_tests)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/MangaIngestWithUpscaling.Shared.csproj",
                   CSPROJ.replace("  </PropertyGroup>",
                                  "    <Nullable>enable</Nullable>\n  </PropertyGroup>"))
        head = self.commit("change csproj")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["project file (%s/MangaIngestWithUpscaling.Shared.csproj)" % SHARED_DIR],
        )
        # Shared feeds all four test projects; only Tests has fixture methods.
        self.assertEqual(self.selected_names(payload), ["One"])
        for project in test_impact.TEST_PROJECTS:
            info = payload["projects"][project]
            self.assertEqual(info["selected_count"], info["total_methods"])

    def test_docs_ci_and_scripts_select_nothing(self) -> None:
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{TESTS_DIR}/SomeTests.cs", """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class SomeTests
{
    [Fact]
    public void One() { Assert.Equal(1, 1); }
}
""")
        self.write("docs/guide.md", "# guide\n")
        self.write(".github/workflows/other.yml", "name: other\n")
        self.write("README.md", "readme\n")
        # The skip policy must also cover this repo's own CI scripts: a change
        # under scripts/ selects nothing (the predictor never inspects them).
        self.write("scripts/ci/some_helper.py", "print('v1')\n")
        base = self.commit("baseline")
        self.write("docs/guide.md", "# guide v2\n")
        self.write(".github/workflows/other.yml", "name: other v2\n")
        self.write("README.md", "readme v2\n")
        self.write("scripts/ci/some_helper.py", "print('v2')\n")
        head = self.commit("docs only")
        payload, summary = self.predict(base, head)
        self.assertEqual(payload["changed_file_count"], 4)
        self.assertEqual(payload["totals"]["selected_methods"], 0)
        self.assertEqual(payload["fallbacks"], [])
        self.assertIn("No fallback triggers fired.", summary)

    def test_global_policy_files_select_everything_in_every_project(self) -> None:
        # global_all fail-safe: .editorconfig/.sln/test_data changes and an
        # unknown file outside any project select ALL tests in ALL projects.
        some_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class SomeTests
{
    [Fact]
    public void One() { Assert.Equal(1, 1); }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{TESTS_DIR}/SomeTests.cs", some_tests)
        self.write(".editorconfig", "root = true\n")
        self.write("MangaIngestWithUpscaling.sln", "Microsoft Visual Studio Solution\n")
        self.write("test_data/sample.txt", "data\n")
        self.write("loose.xyz", "outside any project\n")
        base = self.commit("baseline")

        def assert_all_selected(payload, expected_trigger):
            self.assertEqual(payload["fallbacks"], [expected_trigger])
            for project in test_impact.TEST_PROJECTS:
                info = payload["projects"][project]
                self.assertEqual(info["selected_count"], info["total_methods"], project)
            self.assertEqual(self.selected_names(payload), ["One"])

        prev = base
        for rel, new_text in (
            (".editorconfig", "root = false\n"),
            ("MangaIngestWithUpscaling.sln", "other solution content\n"),
            ("test_data/sample.txt", "data v2\n"),
            ("loose.xyz", "outside any project v2\n"),
        ):
            self.write(rel, new_text)
            head = self.commit("change " + rel)
            payload, _ = self.predict(prev, head)
            trigger = ("unmapped file type (%s)" % rel if rel == "loose.xyz"
                       else "global policy (%s)" % rel)
            assert_all_selected(payload, trigger)
            prev = head

    def test_unknown_file_type_widens_project(self) -> None:
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{TESTS_DIR}/SomeTests.cs", """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class SomeTests
{
    [Fact]
    public void One() { Assert.Equal(1, 1); }
}
""")
        self.write(f"{SHARED_DIR}/assets/blob.bin", "payload\n")
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/assets/blob.bin", "payload v2\n")
        head = self.commit("change unknown file")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["unmapped file type (%s/assets/blob.bin)" % SHARED_DIR],
        )
        self.assertEqual(self.selected_names(payload), ["One"])

    def test_program_cs_startup_wiring(self) -> None:
        program_cs = """using MangaIngestWithUpscaling.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddScoped<IWidgetService, WidgetService>();
var app = builder.Build();
app.Run();

public interface IWidgetService
{
    int Count { get; }
}

public class WidgetService : IWidgetService
{
    public int Count => 1;
}
"""
        startup_tests = """using Microsoft.AspNetCore.Mvc.Testing;
using MangaIngestWithUpscaling.Shared;
using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class StartupTests
{
    [Fact]
    public void HostBoots()
    {
        var factory = new WebApplicationFactory<object>();
        Assert.NotNull(factory);
    }

    [Fact]
    public void WidgetRegistered()
    {
        IWidgetService svc = new WidgetService();
        Assert.Equal(1, svc.Count);
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{MAIN_DIR}/Program.cs", program_cs)
        self.write(f"{TESTS_DIR}/StartupTests.cs", startup_tests)
        base = self.commit("baseline")
        self.write(f"{MAIN_DIR}/Program.cs", program_cs.replace(
            "public int Count => 1;", "public int Count => 2;"))
        head = self.commit("change Program.cs")
        payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["startup wiring, file-scoped (%s/Program.cs)" % MAIN_DIR],
        )
        # HostBoots is boot-sensitive (references WebApplicationFactory);
        # WidgetRegistered is selected via the DI-registered service type.
        self.assertEqual(self.selected_names(payload), ["HostBoots", "WidgetRegistered"])


class ParseFailureTests(RepoTestCase):
    """A C# file the lightweight parser cannot handle must widen the
    prediction (broad trigger) — never silently under-select."""

    @staticmethod
    def _tokenize_raising_on(marker: str):
        """mock.patch: tokenize that raises on sources containing `marker`.

        The raised error is converted to CsParseError by parse_cs_source,
        exercising the real failure path (inventory + analysis).
        """
        real_tokenize = test_impact.tokenize

        def fake_tokenize(text, offset=0):
            if marker in text:
                raise RuntimeError("simulated parse failure")
            return real_tokenize(text, offset=offset)

        return mock.patch.object(test_impact, "tokenize", fake_tokenize)

    def test_unparseable_changed_test_file_widens_instead_of_helper_path(self) -> None:
        other_tests = """using Xunit;

namespace MangaIngestWithUpscaling.Tests;

public class OtherTests
{
    [Fact]
    public void OtherMethod()
    {
        Assert.Equal(1, 1);
    }
}
"""
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        self.write(f"{SHARED_DIR}/Hasher.cs", hasher_cs())
        self.write(f"{TESTS_DIR}/HasherTests.cs", HASHER_TESTS_CS)
        self.write(f"{TESTS_DIR}/OtherTests.cs", other_tests)
        base = self.commit("baseline")
        # The new-side content carries the marker: the inventory AND the
        # analysis both fail to parse this changed test file.
        self.write(f"{TESTS_DIR}/HasherTests.cs",
                   HASHER_TESTS_CS.replace("Assert.Equal(1, 1);",
                                           "Assert.Equal(1, 1); // PARSE-BREAK"))
        head = self.commit("unparseable test file")
        with self._tokenize_raising_on("PARSE-BREAK"):
            payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["unparseable C# file (%s/HasherTests.cs)" % TESTS_DIR],
        )
        # Widening: the project's ENTIRE known method set is selected
        # (OtherMethod; the unparseable file's own methods are unknown to
        # the inventory). The test-helper path with empty seeds — what a
        # silent parse failure used to take — would select nothing.
        self.assertEqual(self.selected_names(payload), ["OtherMethod"])
        info = payload["projects"][TESTS_PROJ]
        self.assertEqual(info["selected_count"], info["total_methods"])

    def test_unparseable_old_side_of_modified_file_widens(self) -> None:
        self.write(f"{SHARED_DIR}/Filler.cs", FILLER_CS)
        # The old (base) side carries the marker; the removed line is code,
        # so the comment-only early exit does not fire.
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS.replace(
            "// greet people", "// greet people\n// PARSE-BREAK"))
        self.write(f"{TESTS_DIR}/GreeterTests.cs", GREETER_TESTS_CS)
        base = self.commit("baseline")
        self.write(f"{SHARED_DIR}/Greeter.cs", GREETER_CS.replace(
            'return "Hello " + name;', 'return "Hello " + name + "!";'))
        head = self.commit("modify method body")
        with self._tokenize_raising_on("PARSE-BREAK"):
            payload, _ = self.predict(base, head)
        self.assertEqual(
            payload["fallbacks"],
            ["unparseable C# file (%s/Greeter.cs)" % SHARED_DIR],
        )
        # broad widening: every test project affected by Shared; Greets is
        # the only project method in the fixture.
        self.assertEqual(self.selected_names(payload), ["Greets"])
        for project in test_impact.TEST_PROJECTS:
            info = payload["projects"][project]
            self.assertEqual(info["selected_count"], info["total_methods"], project)


if __name__ == "__main__":
    unittest.main(verbosity=2)
