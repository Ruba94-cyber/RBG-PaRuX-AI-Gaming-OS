import importlib.util
import os
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location("parux_shards", Path(__file__).with_name("run.py"))
shards = importlib.util.module_from_spec(spec)
spec.loader.exec_module(shards)

A = "PaRuX.Server.Tests.A"
B = "PaRuX.Server.Tests.B"
M = A + ".Theory"
S = A + ".Native"
ASM = Path("/fixture/PaRuX.Server.Tests.dll")
PREFIX = f"Test run for {ASM} (.NETCoreApp,Version=v10.0)\n{shards.HEADER}\n"


def listing(*cases):
    return PREFIX + "".join("    " + case + "\n" for case in cases)


def trx(path, rows, summary="Completed", false_counts=False, omit_reason=False, bad_scope=False):
    ns = "{" + shards.NS["t"] + "}"
    root = ET.Element(ns + "TestRun")
    definitions = ET.SubElement(root, ns + "TestDefinitions")
    results = ET.SubElement(root, ns + "Results")
    for index, (display, status) in enumerate(rows):
        entry = ET.SubElement(definitions, ns + "UnitTest", name=display, id=f"row-{index}")
        cls, sep, method = shards.display_method(display).rpartition(".")
        ET.SubElement(entry, ns + "TestMethod", className=cls, name=method,
            codeBase="/Wrong.dll" if bad_scope else str(ASM), adapterTypeName="executor://xunit/VsTestRunner3/netcore/")
        row = ET.SubElement(results, ns + "UnitTestResult", testId=f"row-{index}", executionId=f"exec-{index}",
                            testName=display, outcome=status)
        if status == "NotExecuted" and not omit_reason:
            output = ET.SubElement(row, ns + "Output")
            ei = ET.SubElement(output, ns + "ErrorInfo")
            ET.SubElement(ei, ns + "Message").text = "Requires Windows shell-link COM."
    summary = ET.SubElement(root, ns + "ResultSummary", outcome=summary)
    states = shards.Counter(state for _, state in rows)
    counters = dict.fromkeys(("total", "executed", "passed", "failed", "error", "timeout", "aborted",
        "inconclusive", "passedButRunAborted", "notRunnable", "notExecuted", "disconnected", "warning",
        "completed", "inProgress", "pending"), "0")
    counters.update(total=str(len(rows) + false_counts), executed=str(states["Passed"] + states["Failed"]),
                    passed=str(states["Passed"]), failed=str(states["Failed"]))
    ET.SubElement(summary, ns + "Counters", counters)
    path.write_bytes(ET.tostring(root, encoding="utf-8"))


class ShardEvidence(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.file = Path(self.temp.name) / "result.trx"

    def test_planning_stable_by_whole_class_and_exact_filter_excludes_display_symbols(self):
        displays = [B + ".First", M + '(arg: "a|b")', M + '(arg: "a|b")', S]
        one = shards.discovery(listing(*displays))
        two = shards.discovery(listing(*reversed(displays)))
        self.assertEqual(one.total(), 4)
        plan, classes = shards.make_plan(one, 2)
        self.assertEqual(shards.make_plan(two, 2)[0], plan)
        self.assertEqual(plan, [[A], [B]])
        self.assertEqual(shards.test_filter(classes[A]), f"FullyQualifiedName={S}|FullyQualifiedName={M}")

    def test_actual_global_class_and_unicode_next_line_theory_display_shapes(self):
        globally_named = "CodingAgentActionJsonCharacterizationTests.Parser(row: 1)"
        next_line = M + '(row: "a\u0085b")'
        found = shards.discovery(listing(globally_named, next_line))
        self.assertEqual(found.total(), 2)
        self.assertEqual(shards.test_filter(found),
                         f"FullyQualifiedName=CodingAgentActionJsonCharacterizationTests.Parser|FullyQualifiedName={M}")

    def test_unknown_and_malformed_discovery_lines_are_rejected(self):
        for value in [PREFIX, "unexpected output", listing(M) + "fatal: testhost exited",
                      listing("Other.Namespace.Foreign.Method"), listing(M + " unrecognized custom label")]:
            with self.subTest(value=value), self.assertRaises(ValueError):
                shards.discovery(value)

    def test_requires_all_rows_and_explicit_native_skip_reason(self):
        expected = shards.discovery(listing(M, S))
        trx(self.file, [(M, "Passed"), (S, "NotExecuted")])
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertEqual(result["passed"], 1)
        self.assertEqual(result["explicit_skips"], [{"test": S, "reason": "Requires Windows shell-link COM."}])
        self.assertEqual(result["missing"], [])
        self.assertFalse(result["abort"])

    def test_rejects_silent_skip_and_forged_scope_or_counts(self):
        for kwargs in ({"omit_reason": True}, {"bad_scope": True}, {"false_counts": True}):
            with self.subTest(kwargs=kwargs), self.assertRaises(ValueError):
                trx(self.file, [(S, "NotExecuted")], **kwargs)
                shards.inspect_trx(self.file, shards.discovery(listing(S)), ASM)

    def test_partial_and_duplicate_observations_remain_visible(self):
        row = M + "(one: 1)"
        expected = shards.discovery(listing(row, row, S))
        trx(self.file, [(row, "Passed")], summary="Aborted")
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertTrue(result["abort"])
        self.assertCountEqual(result["missing"], [row, S])
        trx(self.file, [(row, "Passed"), (S, "Passed"), (B + ".Second", "Passed")])
        result = shards.inspect_trx(self.file, expected, ASM)
        self.assertEqual(result["missing"], [row])
        self.assertEqual(result["unexpected"], [B + ".Second"])

    def test_failed_case_is_not_pass_and_skipped_counts_do_not_hide_it(self):
        trx(self.file, [(M, "Failed"), (S, "NotExecuted")], summary="Failed")
        result = shards.inspect_trx(self.file, shards.discovery(listing(S, M)), ASM)
        self.assertEqual(result["failed"], 1)
        self.assertEqual(result["passed"], 0)

    def test_isolation_uses_allowlisted_environment_only(self):
        os.environ["PARUX_LIVE_OPT_IN_SENTINEL"] = "reject"
        os.environ["OPENAI_API_KEY"] = "inert-synthetic-value"
        self.addCleanup(os.environ.pop, "PARUX_LIVE_OPT_IN_SENTINEL", None)
        self.addCleanup(os.environ.pop, "OPENAI_API_KEY", None)
        root = Path(self.temp.name)
        env = shards.harness_env(Path("/software/dotnet"), root)
        self.assertFalse(any(key in env for key in ("PARUX_LIVE_OPT_IN_SENTINEL", "OPENAI_API_KEY")))
        for key in ("HOME", "XDG_DATA_HOME", "TMPDIR", "PARUX_DATA_ROOT"):
            self.assertEqual(Path(env[key]).parent, root)

    def test_process_receives_and_records_natural_exit_and_stdout(self):
        root = Path(self.temp.name)
        result = shards.process(["/usr/bin/printf", "inert output"], root, {}, root / "exit.log", 1)
        self.assertEqual(result, {"exit": 0, "abort": None})
        self.assertEqual((root / "exit.log").read_text(), "inert output")

    def test_timeout_marks_process_aborted_and_keeps_log(self):
        root = Path(self.temp.name)
        result = shards.process(["/usr/bin/sleep", "1"], root, {}, root / "sleep.log", 0.02)
        self.assertEqual(result, {"exit": None, "abort": "time bound exceeded"})
        self.assertTrue((root / "sleep.log").is_file())


if __name__ == "__main__":
    unittest.main()
