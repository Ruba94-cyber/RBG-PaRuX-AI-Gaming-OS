from collections import Counter
import csv
import json
from io import StringIO
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
TOOL = ROOT / "tools" / "export-gap-audit.py"
scope = runpy.run_path(str(TOOL))
read_audit = scope["read_audit"]
apply_reconciliations = scope["apply_reconciliations"]


class ExportGapAuditTests(unittest.TestCase):
    def test_historical_rows_do_not_turn_into_acceptance(self):
        output = subprocess.check_output([sys.executable, str(TOOL), "--raw"], text=True)
        rows = list(csv.DictReader(StringIO(output), delimiter="\t"))
        counts = Counter(row["audit_status"] for row in rows)
        self.assertEqual(len(rows), 669)
        self.assertEqual(len({row["id"] for row in rows}), len(rows))
        self.assertEqual(counts["MISSING-CODE"], 127)
        self.assertEqual(counts["MIXED"], 2)
        self.assertEqual({row["current_review"] for row in rows}, {"NOT RECONCILED"})
        self.assertEqual({row["audit_section"] for row in rows}, {"1", "2", "3", "4"})
        self.assertTrue(any("AI|Gaming" in row["item"] for row in rows))

    def test_reconciled_rows_keep_historical_state_and_evidence_separate(self):
        output = subprocess.check_output([sys.executable, str(TOOL)], text=True)
        rows = list(csv.DictReader(StringIO(output), delimiter="\t"))
        checked = [row for row in rows if row["current_review"] != "NOT RECONCILED"]
        self.assertGreaterEqual(len(checked), 6)
        self.assertTrue(any(row["audit_status"] == "MISSING-CODE" and
                            row["current_review"] == "SOURCE VERIFIED" for row in checked))
        self.assertTrue(all(row["review_commit"] and row["next_action"] for row in checked))
        with self.assertRaisesRegex(ValueError, "Unknown or duplicate"):
            apply_reconciliations(rows, [{"id": "unknown"}])

    def test_duplicate_status_key_cannot_hide_a_contradictory_decision(self):
        decisions = json.loads((ROOT / "docs" / "gap-reconciliation.json").read_text(encoding="utf-8"))
        record = decisions[0]
        fake = json.dumps(record).replace('"status": ', '"status": "BLOCKED", "status": ', 1)
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "ledger.json"
            path.write_text(f"[{fake}]", encoding="utf-8")
            result = subprocess.run(
                [sys.executable, str(TOOL), "--reconciliations", str(path), "--summary"],
                capture_output=True, text=True, check=False,
            )
        self.assertEqual(2, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("duplicate JSON property", result.stderr)

    def test_invalid_decision_leaves_all_input_rows_unchanged(self):
        rows = read_audit([
            "## Part 1",
            "| plan line | item | old status | current status | evidence | remaining |",
            "| 12 | Offline start | PARTIAL | MISSING-CODE | none | native test |",
        ])
        decision = {
            "id": rows[0]["id"], "status": "OPEN", "review_commit": "1" * 40,
            "evidence": "Known source presence", "next_action": "Verify managed behavior",
        }
        original = [row.copy() for row in rows]
        with self.assertRaisesRegex(ValueError, "duplicate reconciliation id"):
            apply_reconciliations(rows, [decision, decision])
        self.assertEqual(original, rows)

    def test_summary_warns_before_reporting_counts(self):
        output = subprocess.check_output([sys.executable, str(TOOL), "--summary"], text=True)
        self.assertIn("not deduplicated requirements", output.splitlines()[0])
        self.assertIn("MISSING-CODE: 127", output)

    def test_unknown_audit_status_is_not_silently_discarded(self):
        with self.assertRaisesRegex(ValueError, "Unclassified historical audit row"):
            read_audit([
                "## Part 1",
                "| plan line | item | old status | current status | evidence | remaining |",
                "| 12 | Offline start | PARTIAL | Green-ish | none | native test |",
            ])


if __name__ == "__main__":
    unittest.main()
