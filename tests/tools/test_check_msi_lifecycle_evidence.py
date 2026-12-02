import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/check-msi-lifecycle-evidence.py"
SPEC = importlib.util.spec_from_file_location("check_msi_lifecycle_evidence", SCRIPT)
CHECKER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(CHECKER)


class CheckMsiLifecycleEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.current = {"sha256": "a" * 64, "sizeBytes": 21}
        self.previous = {"sha256": "b" * 64, "sizeBytes": 22}
        base = {
            "evidenceVersion": 2, "status": "PASS", "uninstall": "PASS",
            "statePreservation": "PASS", "inputRecheck": "PASS", "currentInput": dict(self.current),
        }
        self.clean = base | {
            "scope": "clean-install-and-uninstall", "previousInput": None, "cleanInstall": "PASS",
            "previousInstall": "NOT RUN", "upgrade": "NOT RUN", "downgradeGuard": "NOT RUN",
        }
        self.upgrade = base | {
            "scope": "upgrade-downgrade-and-uninstall", "previousInput": dict(self.previous),
            "cleanInstall": "NOT RUN", "previousInstall": "PASS", "upgrade": "PASS", "downgradeGuard": "PASS",
        }

    def evaluate(self):
        return CHECKER.evaluate(self.current, self.previous, self.clean, self.upgrade)

    def test_exact_distinct_complete_lanes(self):
        self.assertEqual(self.evaluate()["status"], "PASS")

    def test_missing_downgrade_does_not_pass(self):
        self.upgrade["downgradeGuard"] = "NOT RUN"
        self.assertIn("upgrade: downgradeGuard must report PASS", self.evaluate()["failures"])

    def test_passing_report_from_other_candidate_does_not_pass(self):
        self.clean["currentInput"] = {"sha256": "c" * 64, "sizeBytes": self.current["sizeBytes"]}
        self.assertIn("clean: tested candidate MSI bytes do not match", self.evaluate()["failures"])

    def test_missing_clean_install_does_not_pass_even_with_good_upgrade(self):
        self.clean["cleanInstall"] = "NOT RUN"
        self.assertIn("clean: cleanInstall must report PASS", self.evaluate()["failures"])

    def test_upgrade_with_unknown_previous_installer_does_not_pass(self):
        self.upgrade["previousInput"] = None
        self.assertIn("upgrade: tested previous MSI bytes do not match", self.evaluate()["failures"])

    def test_unrechecked_or_mutated_installer_does_not_pass(self):
        self.upgrade["inputRecheck"] = "FAIL"
        self.assertIn("upgrade: inputRecheck must report PASS", self.evaluate()["failures"])

    def test_cannot_reuse_same_report_for_both_roles(self):
        self.upgrade = self.clean
        self.assertEqual(self.evaluate()["status"], "FAIL")

    def test_same_candidate_used_for_upgrade_rejected(self):
        self.previous = self.current
        with self.assertRaises(ValueError):
            self.evaluate()

    def test_bom_report_accepted_by_cli(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8-sig")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            result = subprocess.run(
                [sys.executable, str(SCRIPT), "--clean-report", str(clean), "--upgrade-report", str(upgrade),
                 "--current-sha256", self.current["sha256"], "--current-size-bytes", str(self.current["sizeBytes"]),
                 "--previous-sha256", self.previous["sha256"], "--previous-size-bytes", str(self.previous["sizeBytes"])],
                capture_output=True, text=True, check=True,
            )
        self.assertEqual(json.loads(result.stdout)["status"], "PASS")


if __name__ == "__main__":
    unittest.main()
