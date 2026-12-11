from datetime import datetime, timezone
import importlib.util
import json
import os
import runpy
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/check-msi-lifecycle-evidence.py"
SPEC = importlib.util.spec_from_file_location("check_msi_lifecycle_evidence", SCRIPT)
CHECKER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(CHECKER)


class CheckMsiLifecycleEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.current = {"sha256": "a" * 64, "sizeBytes": 21}
        self.previous = {"sha256": "b" * 64, "sizeBytes": 22}
        base = {
            "evidenceVersion": 5, "status": "PASS", "uninstall": "PASS",
            "startedUtc": "2020-01-01T10:00:00Z", "completedUtc": "2020-01-01T10:01:00Z",
            "statePreservation": "PASS", "rebootCheck": "PASS", "inputRecheck": "PASS", "currentInput": dict(self.current),
        }
        self.clean = base | {
            "runId": "20200101T100000Z-" + "1" * 32,
            "scope": "clean-install-and-uninstall", "previousInput": None, "upgradePair": None, "cleanInstall": "PASS",
            "previousInstall": "NOT RUN", "upgrade": "NOT RUN", "downgradeGuard": "NOT RUN",
        }
        self.upgrade = base | {
            "runId": "20200101T100000Z-" + "2" * 32,
            "scope": "upgrade-downgrade-and-uninstall", "previousInput": dict(self.previous),
            "upgradePair": {"currentProductVersion": "4.10.1", "previousProductVersion": "4.10.0",
                            "upgradeCode": "{f69dacac-90ba-435d-9990-872ace68b543}"},
            "cleanInstall": "NOT RUN", "previousInstall": "PASS", "upgrade": "PASS", "downgradeGuard": "PASS",
        }

    def evaluate(self):
        return CHECKER.evaluate(self.current, self.previous, self.clean, self.upgrade)

    def test_exact_distinct_complete_lanes(self):
        self.assertEqual(self.evaluate()["status"], "PASS")

    def test_old_schema_with_no_timestamps_is_historical(self):
        self.clean = {key: value for key, value in (self.clean | {"evidenceVersion": 4}).items()
                      if key not in {"runId", "startedUtc", "completedUtc"}}
        self.assertIn("clean: missing or unsupported MSI evidence schema", self.evaluate()["failures"])

    def test_invalid_freshness_or_ambiguous_time_is_refused(self):
        for changes in (
            {"completedUtc": None}, {"startedUtc": "2020-01-01T10:00:00+00:00"},
            {"completedUtc": "2020-01-01T09:59:59Z"},
            {"completedUtc": "9999-12-31T23:59:59Z"},
            {"runId": "20200101T100001Z-" + "1" * 32},
            {"runId": "20200101T100000Z-" + "0" * 32},
            {"startedUtc": "2020-02-31T10:00:00Z"},
        ):
            with self.subTest(changes=changes):
                self.assertEqual("FAIL", CHECKER.evaluate(self.current, self.previous, self.clean | changes, self.upgrade)["status"])

    def test_optional_cutoff_uses_start_not_completion_and_accepts_exact_boundary(self):
        start = datetime(2020, 1, 1, 10, tzinfo=timezone.utc)
        self.assertEqual("PASS", CHECKER.evaluate(self.current, self.previous, self.clean, self.upgrade, start)["status"])
        result = CHECKER.evaluate(self.current, self.previous, self.clean, self.upgrade, start.replace(second=1))
        self.assertEqual("FAIL", result["status"])
        self.assertEqual(2, sum("before the requested evidence cutoff" in error for error in result["failures"]))

    def test_same_run_uuid_refused_even_with_different_times_and_scope(self):
        self.upgrade.update(startedUtc="2020-01-01T10:01:00Z", completedUtc="2020-01-01T10:09:00Z",
                            runId="20200101T100100Z-" + "1" * 32)
        self.assertIn("clean and upgrade must be separate MSI runs", self.evaluate()["failures"])

    def test_missing_or_contradictory_upgrade_metadata_is_not_credited(self):
        pair = {"currentProductVersion": "4.10.1", "previousProductVersion": "4.10.0",
                "upgradeCode": "{f69dacac-90ba-435d-9990-872ace68b543}"}
        for invalid in (
            None, {}, pair | {"currentProductVersion": "4.10.0"},
            pair | {"currentProductVersion": "4.9.9"}, pair | {"currentProductVersion": "4.10.1.1"},
            pair | {"currentProductVersion": "256.0.0"}, pair | {"currentProductVersion": "4.10.65536"},
            pair | {"currentProductVersion": 4101}, pair | {"upgradeCode": "{00000000-0000-0000-0000-000000000000}"},
            pair | {"upgradeCode": "invalid"},
        ):
            with self.subTest(invalid=invalid):
                self.upgrade["upgradePair"] = invalid
                self.assertEqual(self.evaluate()["status"], "FAIL")

    def test_clean_report_cannot_carry_upgrade_metadata(self):
        self.clean["upgradePair"] = self.upgrade.get("upgradePair", {"unexpected": True})
        self.assertEqual(self.evaluate()["status"], "FAIL")

    def test_reboot_pending_or_unobserved_never_passes(self):
        for report, lane in ((self.clean, "clean"), (self.upgrade, "upgrade")):
            for reboot in ("FAIL", "NOT RUN", None):
                with self.subTest(lane=lane, reboot=reboot):
                    report["rebootCheck"] = reboot
                    self.assertIn(f"{lane}: rebootCheck must report PASS", self.evaluate()["failures"])
            report["rebootCheck"] = "PASS"

    def test_version_three_was_not_bound_to_upgrade_preflight(self):
        self.upgrade["evidenceVersion"] = 3
        self.assertIn("upgrade: missing or unsupported MSI evidence schema", self.evaluate()["failures"])

    def test_version_two_without_reboot_gate_cannot_pass(self):
        self.clean["evidenceVersion"] = 2
        del self.clean["rebootCheck"]
        self.assertIn("clean: missing or unsupported MSI evidence schema", self.evaluate()["failures"])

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

    def run_cli(self, clean, upgrade, *, baseline=None, mixed=False):
        arguments = [sys.executable, str(SCRIPT), "--clean-report", str(clean), "--upgrade-report", str(upgrade),
                     "--current-sha256", self.current["sha256"], "--current-size-bytes", str(self.current["sizeBytes"])]
        if baseline is not None:
            arguments.extend(["--msi-baseline", baseline])
        if baseline is None or mixed:
            arguments.extend(["--previous-sha256", self.previous["sha256"],
                              "--previous-size-bytes", str(self.previous["sizeBytes"])])
        return subprocess.run(arguments, capture_output=True, text=True, check=False)

    def test_historical_baseline_requires_its_exact_declared_image_and_previous_product_version(self):
        pinned = {"sha256": "96fe09b88d5f8849d36d999f1bb956b838469e0391630b9905240b5881b54a3a",
                  "sizeBytes": 966209536}
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8")
            for title, identity, version, expected in (
                ("exact", pinned, "4.10.0", "PASS"),
                ("wrong digest", pinned | {"sha256": "b" * 64}, "4.10.0", "FAIL"),
                ("wrong size", pinned | {"sizeBytes": 966209535}, "4.10.0", "FAIL"),
                ("wrong version for these bytes", pinned, "4.9.9", "FAIL"),
            ):
                with self.subTest(title=title):
                    report = self.upgrade | {"previousInput": identity,
                        "upgradePair": self.upgrade["upgradePair"] | {"previousProductVersion": version}}
                    upgrade.write_text(json.dumps(report), encoding="utf-8")
                    result = self.run_cli(clean, upgrade, baseline="v4.10.0")
                    self.assertEqual(0 if expected == "PASS" else 1, result.returncode, result.stderr)
                    payload = json.loads(result.stdout)
                    self.assertEqual(expected, payload["status"])
                    self.assertEqual("v4.10.0", payload["requestedPreviousMsiBaseline"])
                    self.assertNotIn(str(upgrade), result.stdout)
            self.assertEqual(2, self.run_cli(clean, upgrade, baseline="v4.10.0", mixed=True).returncode)

    def test_bom_report_accepted_by_cli(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8-sig")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            result = self.run_cli(clean, upgrade)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(json.loads(result.stdout)["status"], "PASS")

    def test_cli_rejects_duplicate_verdict_and_oversized_report(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            original = json.dumps(self.clean)
            cases = (
                (original.replace('"status": "PASS"', '"status": "FAIL", "status": "PASS"', 1), "duplicate"),
                (original + " " * (128 * 1024), "oversized"),
            )
            for payload, expected in cases:
                with self.subTest(expected=expected):
                    clean.write_text(payload, encoding="utf-8")
                    result = self.run_cli(clean, upgrade)
                    self.assertEqual(2, result.returncode)
                    self.assertEqual("", result.stdout)
                    self.assertIn(expected, result.stderr)

    def test_cli_rejects_linked_summary(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            link = Path(root) / "linked.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            try:
                link.symlink_to(clean)
            except (OSError, NotImplementedError):
                self.skipTest("symlink fixture not supported")
            result = self.run_cli(link, upgrade)
        self.assertEqual(2, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("linked", result.stderr)

    def test_cli_will_not_reuse_one_physical_report(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8")
            result = self.run_cli(clean, clean)
        self.assertEqual(2, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("distinct report files", result.stderr)

    def evaluate_files_after_upgrade_read(self, clean, upgrade, mutation, *, hide_clean_metadata_changes=False):
        reader = runpy.run_path(str(SCRIPT.with_name("inventory-pre-signing-candidate.py")))
        measure = reader["measure"]
        clean_stamp = None

        def read(path, bound, collect=False):
            nonlocal clean_stamp
            size, digest, stamp, raw = measure(path, bound, collect)
            if path == clean and collect:
                clean_stamp = stamp
            if path == upgrade and collect:
                mutation()
            if path == clean and not collect and hide_clean_metadata_changes:
                # The fixture models Windows stat retaining inode, size and times
                # across a same-length rewrite with its write timestamp restored.
                stamp = clean_stamp
            return size, digest, stamp, raw

        with patch.object(CHECKER.runpy, "run_path", return_value=reader | {"measure": read}):
            return CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade)

    def test_standalone_rechecks_exact_report_bytes_even_when_metadata_matches(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean) + " ", encoding="utf-8")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            old = clean.stat()

            def rewrite():
                raw = clean.read_bytes()
                clean.write_bytes(raw[:-1] + b"\n")  # Same parsed content and length, different read witness.
                os.utime(clean, ns=(old.st_atime_ns, old.st_mtime_ns))

            result = self.evaluate_files_after_upgrade_read(clean, upgrade, rewrite, hide_clean_metadata_changes=True)
        self.assertEqual("FAIL", result["status"])
        self.assertEqual(["clean: report changed before evidence validation completed"], result["failures"])

    def test_standalone_fails_when_a_read_report_is_removed_before_completion(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            result = self.evaluate_files_after_upgrade_read(clean, upgrade, upgrade.unlink)
        self.assertEqual("FAIL", result["status"])
        self.assertEqual(["upgrade: report changed before evidence validation completed"], result["failures"])

    def test_standalone_refuses_a_rewritten_same_inode_even_with_distinct_report_paths(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8")
            try:
                os.link(clean, upgrade)
            except (OSError, NotImplementedError):
                self.skipTest("hardlink fixture not supported")

            reader = runpy.run_path(str(SCRIPT.with_name("inventory-pre-signing-candidate.py")))
            measure = reader["measure"]

            def rewritten(path, bound, collect=False):
                if path == upgrade and collect:
                    upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
                return measure(path, bound, collect)

            with patch.object(CHECKER.runpy, "run_path", return_value=reader | {"measure": rewritten}):
                with self.assertRaisesRegex(ValueError, "distinct report files"):
                    CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade)


if __name__ == "__main__":
    unittest.main()
