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
        "schema": 3,
        "builds": {"windowsClientSha256": "a" * 64, "androidApkSha256": "b" * 64,
                   "coreSha256": "c" * 64},
        "before": {"authorizedPair": "PASS", "syntheticOnly": "PASS",
                   "ordinaryPhoneToWindows": "PASS", "ordinaryWindowsToPhone": "PASS"},
        "immediate": {"phonePrivateSend": "PASS", "windowsPrivateSend": "PASS",
                      "phonePrivateAbsentOnWindows": "PASS", "windowsPrivateAbsentOnPhone": "PASS",
                      "phonePrivateFollowUp": "PASS", "windowsPrivateFollowUp": "PASS"},
        "afterRestart": {"windowsRestarted": "PASS", "androidRestarted": "PASS",
                         "sameAuthorizedPair": "PASS", "ordinaryPhoneToWindows": "PASS",
                         "ordinaryWindowsToPhone": "PASS", "phonePrivateAbsentOnWindows": "PASS",
                         "windowsPrivateAbsentOnPhone": "PASS", "phonePrivateAbsentOnPhone": "PASS",
                         "windowsPrivateAbsentOnWindows": "PASS"},
        "refusedRoute": {"phoneRefusedWithoutOrdinaryFallback": "PASS",
                         "windowsRefusedWithoutOrdinaryFallback": "PASS"},
        "portableBackup": {"authorizedPortableExport": "PASS",
                           "ordinaryPhoneIncludedInArchive": "PASS",
                           "ordinaryWindowsIncludedInArchive": "PASS",
                           "phonePrivateAbsentFromArchive": "PASS",
                           "windowsPrivateAbsentFromArchive": "PASS"},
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

    def test_v4_binds_exact_stack_shape_and_distinguishes_legacy_apphost_evidence(self):
        old = example()
        self.assertEqual("LEGACY APPHOST AND APK DIGESTS ONLY",
                         self.check(old, "MANUAL RECORD COMPLETE")["localArtifactEvidence"])
        receipt = example()
        receipt["schema"] = 4
        self.check(receipt, "INVALID")
        supplements = ("windowsClientAssemblySha256", "windowsClientDepsSha256", "windowsClientRuntimeConfigSha256",
                       "coreAssemblySha256", "coreDepsSha256", "coreRuntimeConfigSha256")
        receipt["builds"].update({field: "f" * 64 for field in supplements})
        checked = self.check(receipt, "MANUAL RECORD COMPLETE")
        self.assertEqual("V4 LOCAL STACK DIGESTS RECORDED", checked["localArtifactEvidence"])
        self.assertNotIn("f" * 64, json.dumps(checked))
        for field in supplements:
            with self.subTest(field=field):
                value = receipt["builds"].pop(field)
                self.check(receipt, "INVALID")
                receipt["builds"][field] = value
        receipt["schema"] = 3
        self.check(receipt, "INVALID")

    def test_every_observation_is_required_and_not_run_is_visible(self):
        for phase in ("before", "immediate", "afterRestart", "refusedRoute", "portableBackup"):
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
            fields = ["phonePrivateAbsentOnWindows", "windowsPrivateAbsentOnPhone"]
            if phase == "afterRestart":
                fields += ["phonePrivateAbsentOnPhone", "windowsPrivateAbsentOnWindows"]
            for field in fields:
                with self.subTest(phase=phase, field=field):
                    receipt = example()
                    receipt["before"]["ordinaryPhoneToWindows"] = "NOT RUN"
                    receipt["afterRestart"]["sameAuthorizedPair"] = "BLOCKED"
                    receipt[phase][field] = "FAIL"
                    self.check(receipt, "FAIL", f"{phase}.{field}")

    def test_reported_ordinary_fallback_survives_blocked_controls(self):
        for field in ("phoneRefusedWithoutOrdinaryFallback", "windowsRefusedWithoutOrdinaryFallback"):
            with self.subTest(field=field):
                receipt = example()
                receipt["before"]["ordinaryPhoneToWindows"] = "BLOCKED"
                receipt["refusedRoute"][field] = "FAIL"
                report = self.check(receipt, "FAIL", f"refusedRoute.{field}")
                self.assertIn("ordinary route", report["reason"])

    def test_legacy_record_stays_actionable_without_certifying_new_checks(self):
        receipt = example()
        receipt["schema"] = 1
        del receipt["refusedRoute"]
        del receipt["portableBackup"]
        for field in ("phonePrivateFollowUp", "windowsPrivateFollowUp"):
            del receipt["immediate"][field]
        for field in ("phonePrivateAbsentOnPhone", "windowsPrivateAbsentOnWindows"):
            del receipt["afterRestart"][field]
        report = self.check(receipt, "NOT RUN")
        self.assertEqual(["immediate.phonePrivateFollowUp", "immediate.windowsPrivateFollowUp",
                          "afterRestart.phonePrivateAbsentOnPhone", "afterRestart.windowsPrivateAbsentOnWindows",
                          "refusedRoute.phoneRefusedWithoutOrdinaryFallback",
                          "refusedRoute.windowsRefusedWithoutOrdinaryFallback",
                          "portableBackup.authorizedPortableExport",
                          "portableBackup.ordinaryPhoneIncludedInArchive",
                          "portableBackup.ordinaryWindowsIncludedInArchive",
                          "portableBackup.phonePrivateAbsentFromArchive",
                          "portableBackup.windowsPrivateAbsentFromArchive"], report["unconfirmed"])
        receipt["afterRestart"]["windowsPrivateAbsentOnPhone"] = "FAIL"
        self.check(receipt, "FAIL", "afterRestart.windowsPrivateAbsentOnPhone")
        receipt["immediate"]["phonePrivateFollowUp"] = "PASS"
        self.check(receipt, "INVALID")

    def test_v2_preserves_prior_failures_but_does_not_cover_export(self):
        receipt = example()
        receipt["schema"] = 2
        del receipt["portableBackup"]
        report = self.check(receipt, "NOT RUN")
        self.assertEqual([f"portableBackup.{field}" for field in example()["portableBackup"]],
                         report["unconfirmed"])
        receipt["refusedRoute"]["windowsRefusedWithoutOrdinaryFallback"] = "FAIL"
        self.check(receipt, "FAIL", "refusedRoute.windowsRefusedWithoutOrdinaryFallback")
        receipt["portableBackup"] = example()["portableBackup"]
        self.check(receipt, "INVALID")

    def test_private_export_visibility_fails_even_without_the_ordinary_archive_controls(self):
        for field in ("phonePrivateAbsentFromArchive", "windowsPrivateAbsentFromArchive"):
            with self.subTest(field=field):
                receipt = example()
                receipt["portableBackup"]["authorizedPortableExport"] = "NOT RUN"
                receipt["portableBackup"]["ordinaryPhoneIncludedInArchive"] = "BLOCKED"
                receipt["portableBackup"]["ordinaryWindowsIncludedInArchive"] = "FAIL"
                receipt["portableBackup"][field] = "FAIL"
                report = self.check(receipt, "FAIL", f"portableBackup.{field}")
                self.assertIn("portable archive", report["reason"])

    def test_documented_example_is_valid_without_claiming_an_observation(self):
        readme = ASSESSOR.with_name("README.md").read_text(encoding="utf-8")
        sample = readme.split("Schema example only, with synthetic build IDs and no observed results:", 1)[1]
        example_record = json.loads(sample.split("```json\n", 1)[1].split("```", 1)[0])
        self.assertEqual(len([outcome for phase in ("before", "immediate", "afterRestart", "refusedRoute", "portableBackup")
                              for outcome in example_record[phase].values() if outcome == "NOT RUN"]), 26)
        self.check(example_record, "NOT RUN")

    def test_failed_positive_controls_block_without_inventing_a_privacy_failure(self):
        for phase, field in (("before", "ordinaryWindowsToPhone"), ("immediate", "phonePrivateSend"),
                             ("immediate", "phonePrivateFollowUp"), ("immediate", "windowsPrivateFollowUp"),
                             ("afterRestart", "androidRestarted"), ("afterRestart", "sameAuthorizedPair"),
                             ("portableBackup", "authorizedPortableExport"),
                             ("portableBackup", "ordinaryPhoneIncludedInArchive"),
                             ("portableBackup", "ordinaryWindowsIncludedInArchive")):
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
            ("portableBackup", "archivePath", "unrequested-opaque-fixture"),
            ("portableBackup", "archiveContent", "unrequested-opaque-fixture"),
        ):
            with self.subTest(field=field):
                receipt = example()
                receipt[phase][field] = value
                report = self.check(receipt, "INVALID")
                self.assertNotIn("unrequested-opaque-fixture", json.dumps(report))

    def test_duplicate_alias_oversize_and_malformed_utf8_are_rejected(self):
        raw = json.dumps(example()).encode()
        variants = (raw.replace(b'"schema": 3', b'"schema": 3, "schema": 3'),
                    raw.replace(b'"authorizedPair": "PASS"', b'"authorizedPair": "FAIL", "authorizedPair": "PASS"'),
                    raw.replace(b'"authorizedPair"', b'"AuthorizedPair"'),
                    raw.replace(b'"schema": 3', b'"schema": true'),
                    raw.replace(b'"schema": 3', b'"schema": NaN'),
                    raw + b" " * 4096, raw + b"{}", b"\xff", b"[" * 1100 + b"]" * 1100)
        for payload in variants:
            self.assertEqual("INVALID", module.assess_bytes(payload)["status"])

    def test_cli_template_is_current_complete_and_never_prepopulates_evidence(self):
        template = subprocess.run([sys.executable, "-B", str(ASSESSOR), "--template"],
                                  input="UNREQUESTED-STANDARD-INPUT", text=True,
                                  capture_output=True, check=False)
        self.assertEqual(0, template.returncode)
        self.assertEqual("", template.stderr)
        self.assertNotIn("UNREQUESTED-STANDARD-INPUT", template.stdout)
        expected = example()
        expected["schema"] = 4
        expected["builds"] = dict.fromkeys((*expected["builds"], "windowsClientAssemblySha256",
            "windowsClientDepsSha256", "windowsClientRuntimeConfigSha256", "coreAssemblySha256",
            "coreDepsSha256", "coreRuntimeConfigSha256"), "")
        for phase in ("before", "immediate", "afterRestart", "refusedRoute", "portableBackup"):
            expected[phase] = dict.fromkeys(expected[phase], "NOT RUN")
        self.assertEqual(expected, json.loads(template.stdout))
        self.assertEqual("INVALID", module.assess_bytes(template.stdout.encode())["status"])

        record = json.loads(template.stdout)
        record["builds"] = dict.fromkeys(expected["builds"], "a" * 64)
        report = self.check(record, "NOT RUN")
        self.assertEqual(26, len(report["unconfirmed"]))
        self.assertEqual("NOT CERTIFIED", report["nativeAcceptance"])

    def test_template_accepts_no_other_arguments(self):
        report = subprocess.run([sys.executable, "-B", str(ASSESSOR), "--template", "unexpected"],
                                text=True, capture_output=True, check=False)
        self.assertEqual(2, report.returncode)
        self.assertEqual("INVALID", json.loads(report.stdout)["status"])
        self.assertNotIn("unexpected", report.stdout)

    def test_cli_exit_status_never_turns_the_assessor_into_a_native_certifier(self):
        no_export = example()
        no_export["portableBackup"]["authorizedPortableExport"] = "NOT RUN"
        visible = example()
        visible["portableBackup"]["phonePrivateAbsentFromArchive"] = "FAIL"
        visible["portableBackup"]["ordinaryPhoneIncludedInArchive"] = "BLOCKED"
        legacy = example()
        legacy["schema"] = 2
        del legacy["portableBackup"]
        for payload, code, status in (
            (example(), 0, "MANUAL RECORD COMPLETE"),
            ({**example(), "schema": 4}, 2, "INVALID"),
            (no_export, 1, "NOT RUN"), (visible, 1, "FAIL"), (legacy, 1, "NOT RUN")
        ):
            result = subprocess.run([sys.executable, "-B", str(ASSESSOR)], input=json.dumps(payload),
                                    text=True, capture_output=True, check=False)
            self.assertEqual(code, result.returncode)
            self.assertEqual("", result.stderr)
            report = json.loads(result.stdout)
            self.assertEqual(status, report["status"])
            self.assertEqual("NOT CERTIFIED", report["nativeAcceptance"])
        refused = subprocess.run([sys.executable, "-B", str(ASSESSOR), "does-not-exist.json"],
                                 text=True, capture_output=True, check=False)
        self.assertEqual(2, refused.returncode)
        self.assertNotIn("does-not-exist.json", refused.stdout)


if __name__ == "__main__":
    unittest.main()
