from pathlib import Path
import runpy
import unittest

ROOT = Path(__file__).resolve().parents[2]
TOOL = runpy.run_path(str(ROOT / "tools" / "release-readiness-dashboard.py"))
evaluate = TOOL["evaluate"]
GATES = TOOL["GATES"]
SHA = "1" * 40


def complete():
    return {
        "scopeFrozen": True,
        "candidateCommit": SHA,
        "criticalBranchCoverage": {"commit": SHA, "covered": 9, "total": 10, "evidence": "coverage report"},
        "checks": [
            {"id": gate, "gate": gate, "status": "PASS", "commit": SHA, "evidence": "test report"}
            for gate in GATES
        ],
    }


class ReadinessDashboardTests(unittest.TestCase):
    def test_all_passing_checks_cannot_replace_critical_branch_evidence(self):
        ledger = complete()
        del ledger["criticalBranchCoverage"]
        result = evaluate(ledger)
        self.assertEqual(result["criticalBranchCoverage"]["status"], "NOT RUN")
        self.assertEqual(result["unverifiedGates"], ["mandatory_tests"])
        self.assertEqual(result["releaseReadiness"], "NOT READY")
        self.assertEqual(result["gates"]["mandatory_tests"]["executionPercent"], 100)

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
            {"id": "failed", "gate": "mandatory_tests", "status": "FAIL"},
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
