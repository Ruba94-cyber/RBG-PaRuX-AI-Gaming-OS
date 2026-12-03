import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/collect-windows-package-evidence.py"
COMMIT = "ac" * 20


class WindowsPackageEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.previous = {"sha256": hashlib.sha256(b"old").hexdigest(), "sizeBytes": 3}
        self.current = self.artifact("windows-msi", "candidate.msi", b"inert MSI")
        self.corporate = self.artifact("corporate-portable", "candidate.zip", b"inert Corporate ZIP")
        self.emit("candidate.json", {"schemaVersion": 1, "sourceCommit": COMMIT, "artifacts": {
            "windows-msi": {"path": "candidate.msi", "receipt": "windows-msi.json"},
            "corporate-portable": {"path": "candidate.zip", "receipt": "corporate-portable.json"},
        }})
        common = dict(evidenceVersion=2, currentInput=self.current, status="PASS", uninstall="PASS",
                      statePreservation="PASS", inputRecheck="PASS", privateDiagnostic="must-not-echo")
        self.clean = common | dict(scope="clean-install-and-uninstall", previousInput=None,
                                   cleanInstall="PASS", previousInstall="NOT RUN", upgrade="NOT RUN",
                                   downgradeGuard="NOT RUN")
        self.upgrade = common | dict(scope="upgrade-downgrade-and-uninstall", previousInput=self.previous,
                                     cleanInstall="NOT RUN", previousInstall="PASS", upgrade="PASS",
                                     downgradeGuard="PASS")
        self.offline = dict(schemaVersion=1, runId="20200101T120000Z-" + "f" * 32, status="PASS",
                            scope="synthetic-corpus offline package; clean-machine certification is separate",
                            package={"sha256": self.corporate["sha256"], "manifestSourceCommit": COMMIT},
                            acceptanceFailureCount=0, host={"machineName": "must-not-echo"}, stages={
                                "portable_stage_killrecovery": "PASS", "portable_stage_unicode": "PASS",
                                "portable_stage_readonly": "PASS", "portable_stage_lowmemory": "PASS",
                            })
        self.emit("clean.json", self.clean)
        self.emit("upgrade.json", self.upgrade)
        self.emit("corp.json", self.offline)

    def emit(self, name, content):
        (self.root / name).write_text(json.dumps(content), encoding="utf-8-sig")

    def artifact(self, kind, name, data):
        (self.root / name).write_bytes(data)
        measured = {"sizeBytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        self.emit(kind + ".json", measured | dict(schemaVersion=1, kind=kind, fileName=name, sourceCommit=COMMIT))
        return measured

    def run_collector(self, names=True, baseline=True, **changes):
        arguments = [sys.executable, str(SCRIPT), str(self.root / "candidate.json")]
        if names:
            for flag, default in (("msi-clean", "clean.json"), ("msi-upgrade", "upgrade.json"), ("corporate", "corp.json")):
                arguments.extend(["--" + flag, changes.get(flag, default)])
        if baseline:
            arguments.extend(["--previous-msi-sha256", self.previous["sha256"],
                              "--previous-msi-size-bytes", str(self.previous["sizeBytes"])])
        if "cutoff" in changes:
            arguments.extend(["--corporate-not-before-utc", changes["cutoff"]])
        result = subprocess.run(arguments, capture_output=True, check=False, text=True, timeout=10)
        self.assertNotIn(str(self.root), result.stdout)
        self.assertNotIn("must-not-echo", result.stdout)
        self.assertEqual("", result.stderr)
        return result.returncode, json.loads(result.stdout)

    def test_actual_inventory_two_windows_artifacts_and_three_reports_match_without_certifying_release(self):
        code, report = self.run_collector(cutoff="2019-12-31T00:00:00Z")
        self.assertEqual(0, code)
        self.assertEqual("REPORTS MATCHED", report["collectionStatus"])
        self.assertEqual({"PASS"}, {result["status"] for result in report["lanes"].values()})
        self.assertEqual("NOT RECORDED BY MSI HARNESS", report["lanes"]["msiClean"]["timestampEvidence"])
        self.assertEqual("NOT VERIFIED", report["outsideScope"]["cleanOfflineCorporateHost"])
        self.assertEqual("NOT EVALUATED", report["outsideScope"]["releaseReadiness"])

    def test_absent_reports_do_not_pass_and_upgrade_needs_independent_previous_identity(self):
        code, report = self.run_collector(names=False)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["collectionStatus"])
        self.assertEqual({"NOT RUN"}, {result["status"] for result in report["lanes"].values()})
        code, report = self.run_collector(baseline=False)
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["lanes"]["msiUpgrade"]["status"])

    def test_same_report_reuse_and_failed_msi_checks_are_not_pooled(self):
        code, report = self.run_collector(**{"msi-upgrade": "clean.json"})
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiUpgrade"]["status"])
        self.emit("clean.json", self.clean | {"statePreservation": "UNCONFIRMED"})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])

    def test_stale_candidate_bytes_and_old_bound_msi_report_cannot_pass(self):
        (self.root / "candidate.msi").write_bytes(b"other bytes")
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("BLOCKED", report["lanes"]["msiClean"]["status"])
        self.assertEqual("BLOCKED", report["lanes"]["msiUpgrade"]["status"])
        self.artifact("windows-msi", "candidate.msi", b"new inert candidate")
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])

    def test_old_wrong_commit_and_stage_incomplete_corporate_reports_do_not_pass(self):
        code, report = self.run_collector(cutoff="2020-01-02T00:00:00Z")
        self.assertEqual(1, code)
        self.assertEqual("DECLARED BUT STALE", report["lanes"]["corporateSyntheticPackage"]["timestampEvidence"])
        self.emit("corp.json", self.offline | {"package": self.offline["package"] | {"manifestSourceCommit": "ff" * 20}})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])
        self.emit("corp.json", self.offline | {"stages": {"portable_stage_killrecovery": "PASS"}})
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["corporateSyntheticPackage"]["status"])

    def test_missing_selected_report_and_duplicate_properties_do_not_pass_or_echo(self):
        code, report = self.run_collector(**{"msi-clean": "missing.json"})
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])
        clean = (self.root / "clean.json").read_text(encoding="utf-8-sig")
        (self.root / "clean.json").write_text('{"status":"must-not-echo",' + clean[1:], encoding="utf-8")
        code, report = self.run_collector()
        self.assertEqual(1, code)
        self.assertEqual("FAIL", report["lanes"]["msiClean"]["status"])


if __name__ == "__main__":
    unittest.main()
