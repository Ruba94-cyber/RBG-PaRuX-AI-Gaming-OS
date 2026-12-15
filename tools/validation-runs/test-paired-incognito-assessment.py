#!/usr/bin/env python3
"""Synthetic fixture assessment only. No installed PaRuX or paired devices are used."""

import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import unittest

ASSESSOR = Path(__file__).with_name("assess-paired-incognito.py")
spec = importlib.util.spec_from_file_location("paired_incognito", ASSESSOR)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


def example():
    # An independent spelling of the checklist: the tests must not silently
    # stop checking a mandatory field if it is removed from the assessor.
    return {
        "schema": 1,
        "builds": {"windowsClientSha256": "a" * 64, "androidApkSha256": "b" * 64,
                   "coreSha256": "c" * 64},
        "before": {"authorizedPair": "PASS", "syntheticOnly": "PASS",
                   "ordinaryPhoneToWindows": "PASS", "ordinaryWindowsToPhone": "PASS"},
        "immediate": {"phonePrivateSend": "PASS", "windowsPrivateSend": "PASS",
                      "phonePrivateAbsentOnWindows": "PASS", "windowsPrivateAbsentOnPhone": "PASS"},
        "afterRestart": {"windowsRestarted": "PASS", "androidRestarted": "PASS",
                         "sameAuthorizedPair": "PASS", "ordinaryPhoneToWindows": "PASS",
                         "ordinaryWindowsToPhone": "PASS", "phonePrivateAbsentOnWindows": "PASS",
                         "windowsPrivateAbsentOnPhone": "PASS"},
    }


class AssessmentTests(unittest.TestCase):
    def check(self, data, status, key=None):
        report = module.assess_bytes(json.dumps(data).encode())
        self.assertEqual(status, report["status"])
        self.assertEqual("NOT CERTIFIED", report["nativeAcceptance"])
        if key:
            self.assertIn(key, report["unconfirmed"])
        return report

    def test_complete_manual_record_is_not_native_acceptance(self):
        receipt = example()
        out = self.check(receipt, "MANUAL RECORD COMPLETE")
        self.assertEqual([], out["unconfirmed"])
        self.assertNotIn(receipt["builds"]["windowsClientSha256"], json.dumps(out))

    def test_every_observation_is_required_and_not_run_is_visible(self):
        for phase in ("before", "immediate", "afterRestart"):
            for field in example()[phase]:
                for value in ("NOT RUN", "BLOCKED"):
                    with self.subTest(phase=phase, field=field, value=value):
                        receipt = example()
                        receipt[phase][field] = value
                        self.check(receipt, value, f"{phase}.{field}")
                receipt = example()
                del receipt[phase][field]
                self.check(receipt, "INVALID")

    def test_any_reported_visibility_failure_survives_missing_controls(self):
        for phase in ("immediate", "afterRestart"):
            for field in ("phonePrivateAbsentOnWindows", "windowsPrivateAbsentOnPhone"):
                with self.subTest(phase=phase, field=field):
                    receipt = example()
                    receipt["before"]["ordinaryPhoneToWindows"] = "NOT RUN"
                    receipt["afterRestart"]["sameAuthorizedPair"] = "BLOCKED"
                    receipt[phase][field] = "FAIL"
                    self.check(receipt, "FAIL", f"{phase}.{field}")

    def test_failed_positive_controls_block_without_inventing_a_privacy_failure(self):
        for phase, field in (("before", "ordinaryWindowsToPhone"), ("immediate", "phonePrivateSend"),
                             ("afterRestart", "androidRestarted"), ("afterRestart", "sameAuthorizedPair")):
            with self.subTest(phase=phase, field=field):
                receipt = example()
                receipt[phase][field] = "FAIL"
                self.check(receipt, "BLOCKED", f"{phase}.{field}")

    def test_private_details_invalid_statuses_and_unpinned_builds_are_not_accepted(self):
        for phase, field, value in (
            ("builds", "windowsClientSha256", "0" * 64),
            ("builds", "androidApkSha256", "filename.apk"),
            ("builds", "coreSha256", "a" * 63),
            ("before", "authorizedPair", True),
            ("afterRestart", "windowsRestarted", "pass"),
            ("afterRestart", "sameAuthorizedPair", None),
            ("before", "endpoint", "unrequested-opaque-fixture"),
            ("immediate", "promptText", "unrequested-opaque-fixture"),
            ("afterRestart", "pairingCode", "unrequested-opaque-fixture"),
        ):
            with self.subTest(field=field):
                receipt = example()
                receipt[phase][field] = value
                report = self.check(receipt, "INVALID")
                self.assertNotIn("unrequested-opaque-fixture", json.dumps(report))

    def test_duplicate_alias_oversize_and_malformed_utf8_are_rejected(self):
        raw = json.dumps(example()).encode()
        variants = (raw.replace(b'"schema": 1', b'"schema": 1, "schema": 1'),
                    raw.replace(b'"authorizedPair": "PASS"', b'"authorizedPair": "FAIL", "authorizedPair": "PASS"'),
                    raw.replace(b'"authorizedPair"', b'"AuthorizedPair"'),
                    raw.replace(b'"schema": 1', b'"schema": true'),
                    raw.replace(b'"schema": 1', b'"schema": NaN'),
                    raw + b" " * 4096, raw + b"{}", b"\xff", b"[" * 1100 + b"]" * 1100)
        for payload in variants:
            self.assertEqual("INVALID", module.assess_bytes(payload)["status"])

    def test_cli_exit_status_never_turns_the_assessor_into_a_native_certifier(self):
        for payload, code in ((example(), 0), ({**example(), "schema": 2}, 2),
                              ({**example(), "before": {**example()["before"], "authorizedPair": "BLOCKED"}}, 1)):
            result = subprocess.run([sys.executable, "-B", str(ASSESSOR)], input=json.dumps(payload),
                                    text=True, capture_output=True, check=False)
            self.assertEqual(code, result.returncode)
            self.assertEqual("", result.stderr)
            self.assertEqual("NOT CERTIFIED", json.loads(result.stdout)["nativeAcceptance"])
        refused = subprocess.run([sys.executable, "-B", str(ASSESSOR), "does-not-exist.json"],
                                 text=True, capture_output=True, check=False)
        self.assertEqual(2, refused.returncode)
        self.assertNotIn("does-not-exist.json", refused.stdout)


if __name__ == "__main__":
    unittest.main()
