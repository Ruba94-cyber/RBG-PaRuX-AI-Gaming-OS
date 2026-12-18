from datetime import datetime, timezone
import hashlib
import importlib.util
import json
import os
import runpy
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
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

    def test_checker_family_matches_the_wix_installer_contract(self):
        package = SCRIPT.parents[2] / "installer/PaRuX.Setup/Package.wxs"
        expected = ET.parse(package).getroot().find(".//{*}Package").attrib["UpgradeCode"]
        self.assertEqual(expected.lower(), getattr(CHECKER, "PARUX_UPGRADE_CODE", None))

    def test_standalone_refuses_another_family_or_noncanonical_versions(self):
        declared = self.upgrade["upgradePair"]
        for changes in (
            {"upgradeCode": "{f69dacac-90ba-435d-9990-872ace68b544}"},
            {"currentProductVersion": "4.10.01"},
            {"currentProductVersion": "04.10.1"},
            {"previousProductVersion": "4.010.0"},
        ):
            with self.subTest(changes=changes):
                upgrade = self.upgrade | {"upgradePair": declared | changes}
                result = CHECKER.evaluate(self.current, self.previous, self.clean, upgrade)
                self.assertEqual("FAIL", result["status"])
                self.assertIn("upgrade: MSI upgrade pair declaration is missing or inconsistent", result["failures"])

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

    def run_cli(self, clean, upgrade, *, baseline=None, mixed=False, repair=None, repair_lane=None, product_version=None):
        arguments = [sys.executable, str(SCRIPT), "--clean-report", str(clean), "--upgrade-report", str(upgrade),
                     "--current-sha256", self.current["sha256"], "--current-size-bytes", str(self.current["sizeBytes"])]
        if baseline is not None:
            arguments.extend(["--msi-baseline", baseline])
        if baseline is None or mixed:
            arguments.extend(["--previous-sha256", self.previous["sha256"],
                              "--previous-size-bytes", str(self.previous["sizeBytes"])])
        if repair is not None:
            arguments.extend(["--repair-report", str(repair)])
        if repair_lane is not None:
            arguments.extend(["--repair-lane", repair_lane])
        if product_version is not None:
            arguments.extend(["--candidate-msi-product-version", product_version])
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

    def test_cli_binds_upgrade_candidate_product_version_to_release_intent(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            for version, code in (("4.10.1", 0), ("4.10.2", 1), ("4.10.01", 2)):
                with self.subTest(version=version):
                    result = self.run_cli(clean, upgrade, product_version=version)
                    self.assertEqual(code, result.returncode, result.stderr)
                    if code == 2:
                        self.assertIn("expected candidate ProductVersion must be canonical", result.stderr)
                        continue
                    report = json.loads(result.stdout)
                    self.assertEqual(version, report["requestedCandidateMsiProductVersion"])
                    if code:
                        self.assertIn("upgrade: declared candidate ProductVersion differs from the requested version", report["failures"])

    def test_bom_report_accepted_by_cli(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8-sig")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            result = self.run_cli(clean, upgrade)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(json.loads(result.stdout)["status"], "PASS")

    def test_cli_rejects_case_aliases_of_evidence_but_not_unrelated_extensions(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean | {
                "private": {"STATUS": "not evidence", "status": "not evidence either"},
            }), encoding="utf-8")
            for changes, expected in (
                ({"Status": "FAIL"}, "FAIL"),
                ({"CLEANINSTALL": "PASS"}, "FAIL"),
                ({"currentInput": self.current | {"SHA256": "e" * 64}}, "FAIL"),
                ({"previousInput": self.previous | {"SizeBytes": 1}}, "FAIL"),
                ({"upgradePair": self.upgrade["upgradePair"] | {"CurrentProductVersion": "4.9.9"}}, "FAIL"),
                ({"Detail": {"SHA256": "not evidence"}, "detail": {}}, "PASS"),
            ):
                with self.subTest(changes=changes):
                    upgrade.write_text(json.dumps(self.upgrade | changes), encoding="utf-8")
                    result = self.run_cli(clean, upgrade)
                    self.assertEqual(0 if expected == "PASS" else 1, result.returncode, result.stderr)
                    payload = json.loads(result.stdout)
                    self.assertEqual(expected, payload["status"])
                    if expected == "FAIL":
                        self.assertEqual(["upgrade: MSI evidence field spelling is ambiguous or noncanonical"],
                                         payload["failures"])
                    self.assertNotIn(str(upgrade), result.stdout)

    def test_repair_alias_cannot_certify_any_of_its_exact_byte_observations(self):
        with tempfile.TemporaryDirectory() as root:
            clean, upgrade, repair, valid = self.repair_files(root)
            for changes, expected in (
                ({"Status": "FAIL"}, "FAIL"),
                ({"candidateInput": valid["candidateInput"] | {"SHA256": "e" * 64}}, "FAIL"),
                ({"lifecycleReport": valid["lifecycleReport"] | {"SizeBytes": 1}}, "FAIL"),
                ({"restoredFile": valid["restoredFile"] | {"SizeBytes": -1}}, "FAIL"),
                ({"Extra": {"SHA256": "not evidence"}, "extra": {}}, "PASS"),
            ):
                with self.subTest(changes=changes):
                    repair.write_text(json.dumps(valid | changes), encoding="utf-8")
                    result = self.run_cli(clean, upgrade, repair=repair, repair_lane="clean")
                    self.assertEqual(0 if expected == "PASS" else 1, result.returncode, result.stderr)
                    observation = json.loads(result.stdout)["repairObservation"]
                    self.assertEqual(expected, observation["status"])
                    if expected == "FAIL":
                        self.assertEqual(["repair evidence field spelling is ambiguous or noncanonical"],
                                         observation["failures"])
                        self.assertNotIn("reportSha256", observation)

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

    def test_cli_names_missing_lane_without_disclosing_the_local_report_path(self):
        with tempfile.TemporaryDirectory() as root:
            clean = Path(root) / "clean.json"
            upgrade = Path(root) / "upgrade.json"
            clean.write_text(json.dumps(self.clean), encoding="utf-8")
            upgrade.write_text(json.dumps(self.upgrade), encoding="utf-8")
            missing = Path(root) / "private-report-placeholder.json"

            for lane, clean_input, upgrade_input, options in (
                ("clean", missing, upgrade, {}),
                ("upgrade", clean, missing, {}),
                ("repair", clean, upgrade, {"repair": missing, "repair_lane": "clean"}),
            ):
                with self.subTest(lane=lane):
                    result = self.run_cli(clean_input, upgrade_input, **options)
                    self.assertEqual(2, result.returncode)
                    self.assertEqual("", result.stdout)
                    self.assertIn(f"{lane}: report is missing or unreadable", result.stderr)
                    self.assertNotIn(str(root), result.stderr)
                    self.assertNotIn(missing.name, result.stderr)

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


    def repair_files(self, root, lane="clean"):
        clean, upgrade, repair = (Path(root) / name for name in ("clean.json", "upgrade.json", "repair.json"))
        for path, lifecycle in ((clean, self.clean), (upgrade, self.upgrade)):
            body = lifecycle | {"repairBeforeFile": {"sha256": "c" * 64, "sizeBytes": 12}}
            path.write_text(json.dumps(body) + " ", encoding="utf-8-sig")
        source, lifecycle = (clean, self.clean) if lane == "clean" else (upgrade, self.upgrade)
        raw = source.read_bytes()
        observation = {"observationVersion": 2, "status": "PASS", "runId": lifecycle["runId"],
                       "candidateInput": self.current, "probe": "missing-installed-cli",
                       "restoredFile": {"sha256": "c" * 64, "sizeBytes": 12},
                       "lifecycleReport": {"sha256": hashlib.sha256(raw).hexdigest(), "sizeBytes": len(raw)}}
        repair.write_text(json.dumps(observation) + " ", encoding="utf-8-sig")
        return clean, upgrade, repair, observation

    def test_repair_requires_same_before_and_after_cli_bytes_even_when_exact_report_binding_matches(self):
        with tempfile.TemporaryDirectory() as root:
            clean, upgrade, repair, observation = self.repair_files(root)
            for replacement in ({"sha256": "d" * 64, "sizeBytes": 12},
                                {"sha256": "c" * 64, "sizeBytes": 13}):
                with self.subTest(replacement=replacement):
                    repair.write_text(json.dumps(observation | {"restoredFile": replacement}), encoding="utf-8-sig")
                    result = CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade,
                                                           repair_path=repair, repair_lane="clean")
                    self.assertEqual("FAIL", result["repairObservation"]["status"])
            for fields in ({}, {"RepairBeforeFile": observation["restoredFile"]},
                           {"repairBeforeFile": observation["restoredFile"] | {"SizeBytes": 12}}):
                with self.subTest(fields=fields):
                    clean.write_text(json.dumps(self.clean | fields), encoding="utf-8-sig")
                    raw = clean.read_bytes()
                    repair.write_text(json.dumps(observation | {
                        "lifecycleReport": {"sha256": hashlib.sha256(raw).hexdigest(), "sizeBytes": len(raw)},
                    }), encoding="utf-8-sig")
                    self.assertEqual("PASS", CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade)["status"])
                    result = CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade,
                                                           repair_path=repair, repair_lane="clean")
                    self.assertEqual("FAIL", result["repairObservation"]["status"])
                    self.assertIn("repair not verified", result["repairObservation"]["failures"][0])

    def test_optional_repair_declaration_binds_either_exact_lane_and_reports_witnesses(self):
        for lane in ("clean", "upgrade"):
            with self.subTest(lane=lane), tempfile.TemporaryDirectory() as root:
                clean, upgrade, repair, observation = self.repair_files(root, lane)
                result = self.run_cli(clean, upgrade, repair=repair, repair_lane=lane)
                self.assertEqual(0, result.returncode, result.stderr)
                summary = json.loads(result.stdout)["repairObservation"]
                self.assertEqual("PASS", summary["status"])
                self.assertEqual(lane, summary["lane"])
                self.assertEqual(observation["lifecycleReport"]["sha256"], summary["lifecycleReportSha256"])
                self.assertEqual(hashlib.sha256(repair.read_bytes()).hexdigest(), summary["reportSha256"])
                self.assertNotIn(str(repair), result.stdout)

    def test_old_call_demands_no_repair_sidecar_and_grants_no_repair_observation(self):
        with tempfile.TemporaryDirectory() as root:
            clean, upgrade, _, _ = self.repair_files(root)
            result = self.run_cli(clean, upgrade)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertNotIn("repairObservation", json.loads(result.stdout))

    def test_sidecar_and_lane_must_be_explicit_and_cannot_reuse_summary_file(self):
        with tempfile.TemporaryDirectory() as root:
            clean, upgrade, repair, _ = self.repair_files(root)
            for args in ({"repair": repair}, {"repair_lane": "clean"}, {"repair": clean, "repair_lane": "clean"}):
                result = self.run_cli(clean, upgrade, **args)
                self.assertEqual(2, result.returncode, result.stderr)
                self.assertEqual("", result.stdout)
            repair.unlink()
            try:
                os.link(clean, repair)
            except (OSError, NotImplementedError):
                self.skipTest("hardlink fixture not supported")
            result = self.run_cli(clean, upgrade, repair=repair, repair_lane="clean")
            self.assertEqual(2, result.returncode, result.stderr)
            self.assertIn("distinct report files", result.stderr)

    def test_repair_rejects_mismatched_declarations_and_reports_no_witnesses(self):
        with tempfile.TemporaryDirectory() as root:
            clean, upgrade, repair, valid = self.repair_files(root)
            for changes, expected in (
                ({"observationVersion": 1}, "unsupported repair observation schema"),
                ({"observationVersion": True}, "unsupported repair observation schema"),
                ({"status": "FAIL"}, "repair status"),
                ({"runId": self.upgrade["runId"]}, "repair runId"),
                ({"probe": "present-installed-cli"}, "repair probe"),
                ({"candidateInput": self.previous}, "exact candidate MSI"),
                ({"candidateInput": self.current | {"sizeBytes": self.current["sizeBytes"] + 1}}, "exact candidate MSI"),
                ({"restoredFile": None}, "restored CLI bytes"),
                ({"restoredFile": {"sha256": "c" * 64, "sizeBytes": True}}, "restored CLI bytes"),
                ({"lifecycleReport": valid["lifecycleReport"] | {"sizeBytes": 1}}, "exact lifecycle report bytes"),
                ({"lifecycleReport": valid["lifecycleReport"] | {"sha256": "f" * 64}}, "exact lifecycle report bytes"),
            ):
                with self.subTest(changes=changes):
                    repair.write_text(json.dumps(valid | changes), encoding="utf-8")
                    result = CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade,
                                                           repair_path=repair, repair_lane="clean")
                    self.assertEqual("FAIL", result["status"])
                    self.assertEqual("FAIL", result["repairObservation"]["status"])
                    self.assertTrue(any(expected in failure for failure in result["repairObservation"]["failures"]))
                    self.assertNotIn("reportSha256", result["repairObservation"])

    def test_repair_is_not_credited_when_the_explicit_lane_is_wrong(self):
        with tempfile.TemporaryDirectory() as root:
            clean, upgrade, repair, _ = self.repair_files(root)
            result = self.run_cli(clean, upgrade, repair=repair, repair_lane="upgrade")
            self.assertEqual(1, result.returncode, result.stderr)
            summary = json.loads(result.stdout)["repairObservation"]
            self.assertEqual("FAIL", summary["status"])
            self.assertIn("repair observation does not match the exact lifecycle report bytes", summary["failures"])

    def test_reformatting_a_valid_lifecycle_summary_retires_the_sidecar(self):
        with tempfile.TemporaryDirectory() as root:
            clean, upgrade, repair, _ = self.repair_files(root)
            clean.write_text(json.dumps(self.clean, indent=2), encoding="utf-8")
            self.assertEqual(0, self.run_cli(clean, upgrade).returncode)
            result = self.run_cli(clean, upgrade, repair=repair, repair_lane="clean")
            self.assertEqual(1, result.returncode, result.stderr)
            self.assertIn("exact lifecycle report bytes", result.stdout)

    def test_failed_or_stale_lifecycle_report_does_not_authorize_repair(self):
        with tempfile.TemporaryDirectory() as root:
            for condition in ("failed", "stale"):
                with self.subTest(condition=condition):
                    original_status = self.clean["status"]
                    self.clean["status"] = "FAIL" if condition == "failed" else "PASS"
                    clean, upgrade, repair, _ = self.repair_files(root)
                    self.clean["status"] = original_status
                    cutoff = datetime(2020, 1, 2, tzinfo=timezone.utc) if condition == "stale" else None
                    result = CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade, cutoff,
                                                           repair_path=repair, repair_lane="clean")
                    self.assertEqual(["passing lifecycle evidence is required for repair consistency"],
                                     result["repairObservation"]["failures"])

    def test_later_report_read_cannot_leave_an_earlier_replaced_summary_credited(self):
        for changed, later in (("clean", "upgrade"), ("upgrade", "repair")):
            with self.subTest(changed=changed, later=later), tempfile.TemporaryDirectory() as root:
                clean, upgrade, repair, _ = self.repair_files(root)
                reports = {"clean": clean, "upgrade": upgrade, "repair": repair}
                target = reports[changed]
                replacement = target.with_name("replacement.json")
                replacement.write_bytes(target.read_bytes())
                reader = runpy.run_path(str(SCRIPT.with_name("inventory-pre-signing-candidate.py")))
                measure = reader["measure"]

                def read(path, bound, collect=False):
                    result = measure(path, bound, collect)
                    if path == reports[later] and not collect:
                        replacement.replace(target)
                    return result

                with patch.object(CHECKER.runpy, "run_path", return_value=reader | {"measure": read}):
                    result = CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade,
                                                           repair_path=repair, repair_lane="clean")
                self.assertEqual("FAIL", result["status"])
                self.assertIn(f"{changed}: report changed before evidence validation completed", result["failures"])
                self.assertEqual("FAIL", result["repairObservation"]["status"])
                self.assertNotIn("reportSha256", result["repairObservation"])

    def test_second_read_refuses_byte_drift_in_summary_and_sidecar_even_with_same_metadata(self):
        for changed in ("clean", "repair"):
            with self.subTest(changed=changed), tempfile.TemporaryDirectory() as root:
                clean, upgrade, repair, _ = self.repair_files(root)
                target = clean if changed == "clean" else repair
                reader = runpy.run_path(str(SCRIPT.with_name("inventory-pre-signing-candidate.py")))
                measure = reader["measure"]
                first_stamp = None

                def read(path, bound, collect=False):
                    nonlocal first_stamp
                    if path == target and not collect:
                        raw = target.read_bytes()
                        target.write_bytes(raw[:-1] + b"\n")
                    size, digest, stamp, raw = measure(path, bound, collect)
                    if path == target and collect:
                        first_stamp = stamp
                    return size, digest, first_stamp if path == target else stamp, raw

                with patch.object(CHECKER.runpy, "run_path", return_value=reader | {"measure": read}):
                    result = CHECKER.evaluate_report_files(self.current, self.previous, clean, upgrade,
                                                           repair_path=repair, repair_lane="clean")
                self.assertEqual("FAIL", result["status"])
                self.assertNotIn("reportSha256", result["repairObservation"])



if __name__ == "__main__":
    unittest.main()
