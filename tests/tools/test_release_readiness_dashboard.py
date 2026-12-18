from pathlib import Path
import hashlib
import json
import subprocess
import sys
import tempfile
import runpy
import unittest

ROOT = Path(__file__).resolve().parents[2]
TOOL = runpy.run_path(str(ROOT / "tools" / "release-readiness-dashboard.py"))
evaluate_raw = TOOL["evaluate"]
GATES = TOOL["GATES"]
SHA = "1" * 40


def coverage_fixture(covered=9, total=10):
    return (
        f'<coverage branches-covered="{covered}" branches-valid="{total}">'
        '<packages><package name="Fixture"><classes><class name="Core" filename="Core.cs">'
        '<methods><method name="Check" signature="()"><lines>'
        f'<line number="1" hits="1" branch="True" condition-coverage="90% ({covered}/{total})"/>'
        '</lines></method></methods></class></classes></package></packages></coverage>'
    ).encode()



def complete():
    return {
        "scopeFrozen": True,
        "candidateCommit": SHA,
        "criticalBranchCoverage": {"commit": SHA, "covered": 9, "total": 10, "evidence": "coverage report",
                                   "reportSha256": hashlib.sha256(coverage_fixture()).hexdigest()},
        "checks": [
            {"id": gate, "gate": gate, "status": "PASS", "commit": SHA, "evidence": "test report"}
            for gate in GATES
        ],
    }


def scope_for_fixture(ledger):
    return {"scopeVersion": 1, "checks": [
        {"id": row["id"], "gate": row["gate"], **(
            {"excludedReason": row["reason"]} if row.get("status") == "NOT APPLICABLE" and row.get("reason") else {})}
        for row in ledger["checks"]
    ]}


def branch_scope(total=10):
    return {"scopeVersion": 1, "candidateCommit": SHA,
            "classes": [{"package": "Fixture", "class": "Core", "file": "Core.cs", "branches": total}]}


def evaluate(ledger):
    catalog = scope_for_fixture(ledger)
    record = ledger.get("criticalBranchCoverage")
    if record and type(record.get("covered")) is int and type(record.get("total")) is int:
        raw = coverage_fixture(record["covered"], record["total"])
        return evaluate_raw({**ledger, "criticalBranchCoverage": {**record, "reportSha256": hashlib.sha256(raw).hexdigest()}},
                            catalog, raw, branch_scope(record["total"]))
    return evaluate_raw(ledger, catalog)


class ReadinessDashboardTests(unittest.TestCase):
    def run_ledger_cli(self, content, catalog=None, expected_hash=None, coverage=coverage_fixture(),
                       include_branch_scope=True, branch_scope_hash=None, extra_args=()):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "ledger.json"
            path.write_text(content, encoding="utf-8")
            command = [sys.executable, str(ROOT / "tools" / "release-readiness-dashboard.py"), str(path)]
            if catalog is not None:
                scope = Path(tmp) / "scope.json"
                raw = json.dumps(catalog).encode("utf-8")
                scope.write_bytes(raw)
                command.extend(["--scope-catalog", str(scope), "--scope-sha256",
                                expected_hash or hashlib.sha256(raw).hexdigest()])
            if coverage is not None:
                report = Path(tmp) / "coverage.xml"
                report.write_bytes(coverage)
                command.extend(["--critical-coverage-report", str(report)])
                if include_branch_scope:
                    branch = Path(tmp) / "branches.json"
                    scope_bytes = json.dumps(branch_scope()).encode("utf-8")
                    branch.write_bytes(scope_bytes)
                    command.extend(["--critical-coverage-scope", str(branch), "--critical-coverage-scope-sha256",
                                    branch_scope_hash or hashlib.sha256(scope_bytes).hexdigest()])
            return subprocess.run([*command, *extra_args], capture_output=True, text=True, check=False)

    def test_candidate_cannot_reach_readiness_using_repeated_method_line_counts(self):
        ledger = complete()
        original = coverage_fixture()
        replacement = (
            b'<line number="1" hits="1" branch="True" condition-coverage="100% (8/8)"/>'
            b'<line number="1" hits="1" branch="True" condition-coverage="50% (1/2)"/>'
        )
        changed = original.replace(
            b'<line number="1" hits="1" branch="True" condition-coverage="90% (9/10)"/>', replacement
        )
        self.assertNotEqual(original, changed)
        ledger["criticalBranchCoverage"]["reportSha256"] = hashlib.sha256(changed).hexdigest()
        result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger), coverage=changed)
        self.assertEqual(2, result.returncode, result.stdout)
        self.assertIn("method line identity", result.stderr)
        self.assertEqual("", result.stdout)

    def throttled_example(self):
        time = "2026-12-09T08:13:14.1234567Z"
        return {"schemaVersion": 1, "kind": "server-throttled-diagnostic", "sourceCommit": SHA,
                "cleanSource": True, "startedUtc": time, "updatedUtc": time, "completedUtc": None,
                "status": "IN_PROGRESS", "stage": "results", "nativeHardwareAcceptance": "NOT RUN",
                "batches": [
                    {"name": "A", "expectedMethods": 2, "status": "PASS", "reused": True,
                     "passed": 3, "skipped": 0, "total": 3},
                    {"name": "B", "expectedMethods": 2, "status": "PASS_WITH_SKIPS", "reused": False,
                     "passed": 2, "skipped": 1, "total": 3},
                    {"name": "other-namespaces", "expectedMethods": 3, "status": "RUNNING", "reused": False,
                     "passed": None, "skipped": None, "total": None},
                    {"name": "Y", "expectedMethods": 1, "status": "NOT RUN", "reused": False,
                     "passed": None, "skipped": None, "total": None},
                ]}

    def test_throttled_cli_reports_distinct_methods_results_skips_and_reuse_without_release_credit(self):
        ledger = {"scopeFrozen": False, "candidateCommit": SHA, "checks": []}
        report = self.throttled_example()
        with tempfile.TemporaryDirectory() as root:
            ledger_path, report_path = Path(root) / "ledger.json", Path(root) / "summary.json"
            ledger_path.write_text(json.dumps(ledger), encoding="utf-8")
            report_path.write_text(json.dumps(report), encoding="utf-8")
            result = subprocess.run(
                [sys.executable, str(ROOT / "tools" / "release-readiness-dashboard.py"), str(ledger_path),
                 "--throttled-summary", str(report_path)], capture_output=True, text=True, check=False)
        self.assertEqual(1, result.returncode, result.stderr)
        dashboard = json.loads(result.stdout)
        self.assertEqual("NOT READY", dashboard["releaseReadiness"])
        summary = dashboard["windowsThrottledDiagnostic"]
        self.assertEqual("NOT RUN", summary["nativeHardwareAcceptance"])
        self.assertTrue(summary["matchesCandidateCommit"])
        self.assertEqual(8, summary["expectedMethods"])
        self.assertEqual(1, summary["batchStates"]["RUNNING"])
        self.assertEqual(1, summary["batchStates"]["NOT RUN"])
        self.assertEqual({"batches": 1, "passedResults": 2, "skippedResults": 1},
                         summary["reportedResults"]["fresh"])
        self.assertEqual({"batches": 1, "passedResults": 3, "skippedResults": 0},
                         summary["reportedResults"]["reused"])
        old = TOOL["throttled_diagnostic"](report, "2" * 40)
        self.assertFalse(old["matchesCandidateCommit"])

    def test_foreground_child_invocation_is_accepted_without_publishing_identity_or_receiving_credit(self):
        ledger = {"scopeFrozen": False, "candidateCommit": SHA, "checks": []}
        bare = self.throttled_example()
        marker = "ab" * 16
        wrapped = {**bare, "invocationId": marker}
        with tempfile.TemporaryDirectory() as root:
            ledger_path, report_path = Path(root) / "ledger.json", Path(root) / "summary.json"
            ledger_path.write_text(json.dumps(ledger), encoding="utf-8")
            report_path.write_text(json.dumps(wrapped), encoding="utf-8")
            outcome = subprocess.run(
                [sys.executable, str(ROOT / "tools" / "release-readiness-dashboard.py"), str(ledger_path),
                 "--throttled-summary", str(report_path)], capture_output=True, text=True, check=False)
        self.assertEqual(1, outcome.returncode, outcome.stderr)
        self.assertNotIn(marker, outcome.stdout)
        self.assertNotIn(marker, outcome.stderr)
        dashboard = json.loads(outcome.stdout)
        self.assertEqual("NOT READY", dashboard["releaseReadiness"])
        self.assertEqual(TOOL["throttled_diagnostic"](bare, SHA), dashboard["windowsThrottledDiagnostic"])
        self.assertEqual("NOT RUN", dashboard["windowsThrottledDiagnostic"]["nativeHardwareAcceptance"])

    def test_throttled_invocation_rejects_noncanonical_values_and_spelling(self):
        for name, value in (("invocationId", None), ("invocationId", 1),
                            ("invocationId", "a" * 31), ("invocationId", "a" * 33),
                            ("invocationId", "A" * 32), ("invocationId", "a" * 32 + "\n"),
                            ("InvocationId", "a" * 32)):
            with self.subTest(name=name, value=value), self.assertRaises(ValueError):
                TOOL["throttled_diagnostic"]({**self.throttled_example(), name: value}, SHA)

    def test_throttled_diagnostic_refuses_fabricated_passing_and_hardware_claims(self):
        for corruption in ("terminal", "hardware", "chronology", "duplicate", "dirtyReuse", "unfinishedCounts"):
            with self.subTest(corruption=corruption):
                report = self.throttled_example()
                if corruption == "terminal":
                    report.update(status="PASS", completedUtc=report["updatedUtc"])
                elif corruption == "hardware":
                    report.update(nativeHardwareAcceptance="PASS")
                elif corruption == "chronology":
                    report.update(updatedUtc="2026-12-09T08:13:14.1234566Z")
                elif corruption == "duplicate":
                    report["batches"].append(report["batches"][0])
                elif corruption == "dirtyReuse":
                    report.update(cleanSource=False)
                else:
                    report["batches"][-1].update(passed=1, skipped=0, total=1)
                with self.assertRaises(ValueError):
                    TOOL["throttled_diagnostic"](report, SHA)

    def test_explain_cli_lists_pending_ids_without_evidence_and_preserves_every_default_field(self):
        ledger = complete()
        original = next(row for row in ledger["checks"] if row["gate"] == "gaming")
        original.update(status="FAIL", id="gpu-loss", evidence="private evidence path marker")
        ledger["checks"].extend([
            {"id": "tv-cold", "gate": "gaming", "status": "NOT RUN"},
            {"id": "controller", "gate": "gaming", "status": "NOT RUN"},
            {"id": "tv-recovery", "gate": "gaming", "status": "BLOCKED"},
            {"id": "out-of-scope-game", "gate": "gaming", "status": "NOT APPLICABLE",
             "reason": "unrelated scope"},
        ])
        catalog = scope_for_fixture(ledger)
        normal = self.run_ledger_cli(json.dumps(ledger), catalog)
        explained = self.run_ledger_cli(json.dumps(ledger), catalog, extra_args=("--explain",))
        self.assertEqual((1, 1), (normal.returncode, explained.returncode), explained.stderr)
        output = json.loads(explained.stdout)
        details = output.pop("readinessDetails")
        self.assertEqual(json.loads(normal.stdout), output)
        self.assertEqual([], details["globalBlockers"])
        self.assertEqual({"gaming": {
            "pendingChecks": {"FAIL": ["gpu-loss"], "BLOCKED": ["tv-recovery"],
                              "NOT RUN": ["controller", "tv-cold"]},
            "gateBlockers": [],
        }}, details["unverifiedGates"])
        self.assertNotIn("private evidence path marker", explained.stdout)
        self.assertNotIn("out-of-scope-game", explained.stdout)

    def test_explain_lists_structural_barriers_separately_from_test_results(self):
        ledger = {"scopeFrozen": False, "candidateCommit": None, "checks": []}
        details = evaluate_raw(ledger, explain=True)["readinessDetails"]
        self.assertEqual(["SCOPE_NOT_FROZEN", "CANDIDATE_COMMIT_NOT_SET"], details["globalBlockers"])
        self.assertEqual({"FAIL": [], "BLOCKED": [], "NOT RUN": []},
                         details["unverifiedGates"]["mandatory_tests"]["pendingChecks"])
        self.assertEqual(["NO_ELIGIBLE_CHECKS", "CRITICAL_BRANCH_COVERAGE_NOT_RUN"],
                         details["unverifiedGates"]["mandatory_tests"]["gateBlockers"])

        ledger = complete()
        blocked = evaluate_raw(ledger, scope_for_fixture(ledger), explain=True)
        self.assertEqual(["CRITICAL_BRANCH_COVERAGE_BLOCKED"],
                         blocked["readinessDetails"]["unverifiedGates"]["mandatory_tests"]["gateBlockers"])
        self.assertEqual(100.0, blocked["gates"]["mandatory_tests"]["completionPercent"])
        self.assertFalse(blocked["gates"]["mandatory_tests"]["verified"])

        failed_report = coverage_fixture(8, 10)
        ledger["criticalBranchCoverage"].update(covered=8, reportSha256=hashlib.sha256(failed_report).hexdigest())
        failed = evaluate_raw(ledger, scope_for_fixture(ledger), failed_report, branch_scope(), explain=True)
        self.assertEqual(["CRITICAL_BRANCH_COVERAGE_FAIL"],
                         failed["readinessDetails"]["unverifiedGates"]["mandatory_tests"]["gateBlockers"])

    def test_frozen_ledger_cannot_certify_itself_without_catalog(self):
        result = self.run_ledger_cli(json.dumps(complete()))
        self.assertEqual(2, result.returncode)
        self.assertIn("reviewed scope", result.stderr)

    def test_frozen_scope_refuses_missing_reclassified_or_unapproved_excluded_checks(self):
        ledger = complete()
        ledger["checks"].append({"id": "native-install", "gate": "mandatory_tests", "status": "BLOCKED"})
        catalog = scope_for_fixture(ledger)
        self.assertEqual("NOT READY", evaluate_raw(ledger, catalog)["releaseReadiness"])
        for changed in (
            ledger["checks"][:-1],
            ledger["checks"][:-1] + [{"id": "native-install", "gate": "packaging", "status": "BLOCKED"}],
            ledger["checks"][:-1] + [{"id": "native-install", "gate": "mandatory_tests",
                                      "status": "NOT APPLICABLE", "reason": "Not on this host"}],
        ):
            with self.subTest(changed=changed[-1]), self.assertRaisesRegex(ValueError, "reviewed scope"):
                evaluate_raw({**ledger, "checks": changed}, catalog)

    def test_cli_checks_exact_catalog_hash_and_reports_the_approved_digest(self):
        ledger = complete()
        catalog = scope_for_fixture(ledger)
        encoded = json.dumps(ledger)
        expected = hashlib.sha256(json.dumps(catalog).encode("utf-8")).hexdigest()
        result = self.run_ledger_cli(encoded, catalog, expected)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(expected, json.loads(result.stdout)["reviewedScopeSha256"])
        self.assertEqual("MATCHED METHOD COUNTS", json.loads(result.stdout)["criticalBranchCoverage"]["branchDetails"])
        changed = {**catalog, "checks": list(reversed(catalog["checks"]))}
        result = self.run_ledger_cli(encoded, changed, expected)
        self.assertEqual(2, result.returncode)
        self.assertIn("SHA-256 does not match", result.stderr)

    def test_cli_requires_reviewed_class_scope_even_with_original_report(self):
        ledger = complete()
        result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger), include_branch_scope=False)
        self.assertEqual(1, result.returncode, result.stderr)
        verdict = json.loads(result.stdout)
        self.assertEqual("NOT READY", verdict["releaseReadiness"])
        self.assertEqual("NOT SUPPLIED", verdict["criticalBranchCoverage"]["scopeBinding"])

    def test_cli_refuses_changed_branch_scope_bytes(self):
        ledger = complete()
        result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger), branch_scope_hash="0" * 64)
        self.assertEqual(2, result.returncode)
        self.assertIn("SHA-256 does not match", result.stderr)

    def test_equivalent_counts_from_other_class_or_file_are_not_candidate_evidence(self):
        ledger = complete()
        for source, other in [(b'name="Fixture"', b'name="Another"'), (b'name="Core"', b'name="Different"'),
                              (b'filename="Core.cs"', b'filename="Different.cs"')]:
            data = coverage_fixture().replace(source, other)
            ledger["criticalBranchCoverage"]["reportSha256"] = hashlib.sha256(data).hexdigest()
            with self.subTest(source=source), self.assertRaisesRegex(ValueError, "classes or denominators"):
                evaluate_raw(ledger, scope_for_fixture(ledger), data, branch_scope())

    def test_candidate_scope_cannot_drop_classes_or_change_per_class_denominators(self):
        ledger = complete()
        row = branch_scope()["classes"][0]
        other = {**row, "class": "Additional", "branches": 1}
        for rows, reason in [
            ([{**row, "branches": 9}, other], "classes or denominators"),
            ([{**row, "branches": 11}], "classes or denominators"),
            ([row, row], "duplicate"),
        ]:
            with self.subTest(rows=rows), self.assertRaisesRegex(ValueError, reason):
                evaluate_raw(ledger, scope_for_fixture(ledger), coverage_fixture(), {**branch_scope(), "classes": rows})
        with self.assertRaisesRegex(ValueError, "candidate commit"):
            evaluate_raw(ledger, scope_for_fixture(ledger), coverage_fixture(),
                         {**branch_scope(), "candidateCommit": "2" * 40})

    def test_cli_missing_original_report_blocks_candidate_coverage(self):
        ledger = complete()
        result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger), coverage=None)
        self.assertEqual(1, result.returncode, result.stderr)
        verdict = json.loads(result.stdout)
        self.assertEqual("NOT READY", verdict["releaseReadiness"])
        self.assertEqual("BLOCKED", verdict["criticalBranchCoverage"]["status"])
        self.assertFalse(verdict["gates"]["mandatory_tests"]["verified"])

    def test_cli_same_counts_in_different_bytes_are_not_the_bound_report(self):
        ledger = complete()
        result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger), coverage=coverage_fixture() + b"\n")
        self.assertEqual(2, result.returncode, result.stderr)
        self.assertIn("coverage report SHA-256 does not match", result.stderr)

    def test_report_hash_does_not_override_branch_counts_or_xml_validation(self):
        ledger = complete()
        for data, problem in ((coverage_fixture(8, 10), "branch counts"), (b"<unfinished>", "invalid Cobertura")):
            with self.subTest(problem=problem):
                ledger["criticalBranchCoverage"]["reportSha256"] = hashlib.sha256(data).hexdigest()
                result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger), coverage=data)
                self.assertEqual(2, result.returncode)
                self.assertIn(problem, result.stderr)

    def test_candidate_rejects_summary_only_xml_even_when_hash_and_counts_match(self):
        ledger = complete()
        data = b'<coverage branches-covered="9" branches-valid="10"/>'
        ledger["criticalBranchCoverage"]["reportSha256"] = hashlib.sha256(data).hexdigest()
        result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger), coverage=data)
        self.assertEqual(2, result.returncode, result.stdout)
        self.assertIn("method-level branch counts", result.stderr)

    def test_an_original_report_without_candidate_binding_cannot_be_credited(self):
        ledger = complete()
        ledger["criticalBranchCoverage"] = None
        result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger))
        self.assertEqual(2, result.returncode)
        self.assertIn("without a candidate coverage record", result.stderr)

    def test_cli_rejects_shadowed_top_level_scope_and_nested_verdict(self):
        raw = json.dumps(complete())
        shadowed_scope = raw.replace('"scopeFrozen": true', '"scopeFrozen": false, "scopeFrozen": true', 1)
        shadowed_verdict = raw.replace('"status": "PASS"', '"status": "FAIL", "status": "PASS"', 1)
        for text in (shadowed_scope, shadowed_verdict):
            with self.subTest(text=text):
                result = self.run_ledger_cli(text)
                self.assertEqual(2, result.returncode)
                self.assertEqual("", result.stdout)
                self.assertIn("duplicate JSON property", result.stderr)

    def test_cli_rejects_nonfinite_values_and_unusable_text(self):
        raw = json.dumps(complete())
        for malformed, message in (
            (raw[:-1] + ', "extra": NaN}', "non-finite JSON number"),
            (raw.replace("coverage report", r"\udc00"), "Unicode"),
            (raw[:-1] + ', "extra": 1e999}', "non-finite JSON number"),
            ("[" * 70 + "null" + "]" * 70, "JSON nesting"),
        ):
            with self.subTest(message=message):
                result = self.run_ledger_cli(malformed)
                self.assertEqual(2, result.returncode)
                self.assertEqual("", result.stdout)
                self.assertIn(message, result.stderr)

    def test_cli_bounds_byte_count_and_ignores_braces_inside_valid_strings(self):
        ledger = complete()
        ledger["checks"][0]["evidence"] = 'quoted " slash \\ ' + '{[' * 70
        self.assertEqual(0, self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger)).returncode)
        result = self.run_ledger_cli(json.dumps(ledger) + " " * TOOL["MAX_LEDGER_BYTES"])
        self.assertEqual(2, result.returncode)
        self.assertIn("byte limit", result.stderr)

    def test_cli_keeps_incomplete_distinct_from_invalid_and_ready(self):
        for frozen, expected in ((True, 0), (False, 1)):
            ledger = complete()
            ledger["scopeFrozen"] = frozen
            result = self.run_ledger_cli(json.dumps(ledger), scope_for_fixture(ledger) if frozen else None)
            self.assertEqual(expected, result.returncode)
            self.assertEqual(frozen, json.loads(result.stdout)["scopeFrozen"])

    def test_all_passing_checks_cannot_replace_critical_branch_evidence(self):
        ledger = complete()
        del ledger["criticalBranchCoverage"]
        result = evaluate(ledger)
        self.assertEqual(result["criticalBranchCoverage"]["status"], "NOT RUN")
        self.assertEqual(result["unverifiedGates"], ["mandatory_tests"])
        self.assertEqual(result["releaseReadiness"], "NOT READY")
        self.assertEqual(result["gates"]["mandatory_tests"]["executionPercent"], 100)

    def test_diagnostics_do_not_fill_candidate_evidence_even_at_the_same_revision(self):
        ledger = complete()
        ledger["criticalBranchCoverage"] = None
        ledger["linuxDiagnostics"] = {
            "criticalBranchCoverage": {"commit": SHA, "covered": 10, "total": 10, "evidence": "Linux coverage"},
            "broadRun": {"commit": SHA, "discovered": 10, "passed": 10, "failed": 0, "skipped": 0, "evidence": "Linux tests"},
        }
        result = evaluate(ledger)
        self.assertEqual("NOT READY", result["releaseReadiness"])
        self.assertEqual("NOT RUN", result["criticalBranchCoverage"]["status"])
        self.assertEqual("PASS", result["linuxDiagnostics"]["criticalBranchCoverage"]["status"])
        self.assertEqual("PASS", result["linuxDiagnostics"]["broadRun"]["status"])
        self.assertFalse(result["gates"]["mandatory_tests"]["verified"])

    def test_diagnostic_counts_keep_skips_failures_and_missing_rows_separate(self):
        ledger = complete()
        row = {"commit": "2" * 40, "discovered": 10, "passed": 8, "failed": 1, "skipped": 0, "evidence": "older Linux tests"}
        ledger["linuxDiagnostics"] = {"broadRun": row}
        report = evaluate(ledger)["linuxDiagnostics"]["broadRun"]
        self.assertEqual(("INCOMPLETE", 1), (report["status"], report["unaccounted"]))
        row["skipped"] = 1
        self.assertEqual("FAIL", evaluate(ledger)["linuxDiagnostics"]["broadRun"]["status"])
        row.update(failed=0, skipped=2)
        report = evaluate(ledger)["linuxDiagnostics"]["broadRun"]
        self.assertEqual(("PASS WITH EXPLICIT SKIPS", 8, 2), (report["status"], report["passed"], report["skipped"]))
        self.assertIn("READY FOR SIGNING", evaluate(ledger)["releaseReadiness"])

    def test_invalid_diagnostic_is_refused_not_relabelled(self):
        ledger = complete()
        receipt = {"commit": SHA, "discovered": 10, "passed": 8, "failed": 1, "skipped": 1, "evidence": "Linux tests"}
        for invalid in ({"failed": True}, {"passed": 9}, {"discovered": 0},
                        {"commit": SHA[:8]}, {"evidence": " "}):
            with self.subTest(invalid=invalid):
                ledger["linuxDiagnostics"] = {"broadRun": {**receipt, **invalid}}
                with self.assertRaises(ValueError):
                    evaluate(ledger)

    def test_rounded_up_percentage_does_not_pass_below_ninety(self):
        ledger = complete()
        ledger["criticalBranchCoverage"].update(covered=89996, total=100000)
        result = evaluate(ledger)
        self.assertEqual(result["criticalBranchCoverage"]["percent"], 89.99)
        self.assertEqual(result["criticalBranchCoverage"]["status"], "FAIL")
        self.assertEqual(result["releaseReadiness"], "NOT READY")
        ledger["criticalBranchCoverage"]["covered"] = 90000
        self.assertEqual(evaluate(ledger)["criticalBranchCoverage"]["status"], "PASS")
        self.assertIn("READY FOR SIGNING", evaluate(ledger)["releaseReadiness"])

    def test_critical_branch_evidence_requires_same_candidate_and_valid_counts(self):
        ledger = complete()
        record = ledger["criticalBranchCoverage"]
        record["commit"] = "2" * 40
        with self.assertRaisesRegex(ValueError, "evidence for the candidate"):
            evaluate(ledger)
        record["commit"] = SHA
        for covered, total in [(True, 1), (-1, 10), (11, 10), (0, 0), (9, False)]:
            with self.subTest(covered=covered, total=total):
                record.update(covered=covered, total=total)
                with self.assertRaisesRegex(ValueError, "integer branch counts"):
                    evaluate(ledger)

    def test_failed_checks_require_evidence_from_the_same_candidate_before_counting(self):
        for gate in ("mandatory_tests", "packaging"):
            ledger = complete()
            row = {"id": "observed-failure", "gate": gate, "status": "FAIL",
                   "commit": SHA, "evidence": "failure receipt"}
            ledger["checks"].append(row)
            catalog = scope_for_fixture(ledger)
            for invalid in ({"commit": None}, {"commit": "2" * 40}, {"evidence": " "}, {"evidence": None}):
                with self.subTest(gate=gate, invalid=invalid):
                    ledger["checks"][-1] = {**row, **invalid}
                    result = self.run_ledger_cli(json.dumps(ledger), catalog)
                    self.assertEqual(2, result.returncode)
                    self.assertEqual("", result.stdout)
                    self.assertIn("no evidence for the candidate", result.stderr)
            ledger["checks"][-1] = row
            result = self.run_ledger_cli(json.dumps(ledger), catalog)
            self.assertEqual(1, result.returncode)
            gate_report = json.loads(result.stdout)["gates"][gate]
            self.assertEqual(2, gate_report["executed"])
            self.assertEqual(1, gate_report["failed"])
            self.assertFalse(gate_report["verified"])

    def test_candidate_cannot_be_ready_with_mandatory_tests_unexecuted(self):
        ledger = complete()
        ledger["checks"].append({"id": "native-only", "gate": "mandatory_tests", "status": "BLOCKED"})
        result = evaluate(ledger)
        self.assertEqual(result["releaseReadiness"], "NOT READY")
        self.assertEqual(result["gates"]["mandatory_tests"]["executionPercent"], 50)
        self.assertEqual(result["gates"]["mandatory_tests"]["passRateAmongExecutedPercent"], 100)
        self.assertEqual(result["unverifiedGates"], ["mandatory_tests"])
        self.assertEqual(result["releaseReadinessPercent"], 91.67)

    def test_matching_full_evidence_and_frozen_scope_are_both_required(self):
        ledger = complete()
        ready = evaluate(ledger)
        self.assertIn("READY FOR SIGNING", ready["releaseReadiness"])
        self.assertEqual(ready["releaseReadinessPercent"], 100.0)
        self.assertEqual(ready["unverifiedGates"], [])
        ledger["scopeFrozen"] = False
        result = evaluate(ledger)
        self.assertIsNone(result["gates"]["requirements"]["completionPercent"])
        self.assertIsNone(result["releaseReadinessPercent"])

    def test_frozen_scope_without_a_candidate_never_produces_a_release_percentage(self):
        result = evaluate({"scopeFrozen": True, "candidateCommit": None, "checks": []})
        self.assertIsNone(result["releaseReadinessPercent"])
        self.assertEqual(result["unverifiedGates"], list(GATES))
        self.assertEqual(result["releaseReadiness"], "NOT READY")

    def test_mismatched_sha_and_duplicate_ids_rejected(self):
        ledger = complete()
        ledger["checks"][0]["commit"] = "2" * 40
        with self.assertRaisesRegex(ValueError, "no evidence for the candidate"):
            evaluate(ledger)
        ledger = complete()
        ledger["checks"].append(dict(ledger["checks"][0]))
        with self.assertRaisesRegex(ValueError, "duplicate"):
            evaluate(ledger)

    def test_all_not_applicable_cannot_certify_gate(self):
        ledger = complete()
        ledger["checks"][0] = {"id": "requirements", "gate": "requirements", "status": "NOT APPLICABLE"}
        with self.assertRaisesRegex(ValueError, "must have a reason"):
            evaluate(ledger)
        ledger["checks"][0]["reason"] = "Unrelated target platform"
        self.assertEqual(evaluate(ledger)["releaseReadiness"], "NOT READY")

    def test_nearly_complete_totals_cannot_round_up_to_a_completed_gate(self):
        ledger = complete()
        ledger["checks"].extend(
            {"id": f"case-{case}", "gate": "mandatory_tests",
             "status": "PASS", "commit": SHA, "evidence": "test report"}
            for case in range(20_000)
        )
        ledger["checks"].extend([
            {"id": "not-run", "gate": "mandatory_tests", "status": "NOT RUN"},
            {"id": "failed", "gate": "mandatory_tests", "status": "FAIL",
             "commit": SHA, "evidence": "failure receipt"},
        ])
        result = evaluate(ledger)
        mandatory = result["gates"]["mandatory_tests"]
        self.assertEqual(mandatory["executionPercent"], 99.99)
        self.assertEqual(mandatory["passRateAmongExecutedPercent"], 99.99)
        self.assertLess(mandatory["completionPercent"], 100)
        self.assertFalse(mandatory["verified"])
        self.assertEqual(result["releaseReadiness"], "NOT READY")


if __name__ == "__main__":
    unittest.main()
