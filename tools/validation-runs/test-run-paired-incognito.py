#!/usr/bin/env python3
"""Offline synthetic fixtures for the physical operator's guided workflow."""

import contextlib
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest
import zipfile
from unittest.mock import patch

RUNNER = Path(__file__).with_name("run-paired-incognito.py")
spec = importlib.util.spec_from_file_location("guided", RUNNER)
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)


def record():
    receipt = runner.assessor.blank_template()
    receipt["builds"] = {name: digit * 64 for name, digit in zip(receipt["builds"], "abc")}
    return receipt


def ask_all(archive_answer="no", replacements=None):
    replacements = replacements or {}

    def ask(prompt):
        for phrase, answer in replacements.items():
            if phrase in prompt:
                return answer
        return archive_answer if "[yes/no]" in prompt else "p"
    return ask


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.markers = runner.generate_markers()
        self.receipt = record()
        self.local_prompts = []

    def drive(self, ask, inspect=None):
        runner.run_observations(self.receipt, self.markers, ask, self.local_prompts.append, inspect)
        return runner.assessor.assess(self.receipt)

    def test_complete_metadata_record_only_with_explicit_archive_confirmation(self):
        calls = []

        def inspect(markers):
            calls.append(markers)
            return runner.inspector.result((True, True), (False, False))

        self.assertEqual(self.drive(ask_all("yes"), inspect)["status"], "MANUAL RECORD COMPLETE")
        self.assertEqual(calls, [tuple(self.markers[field] for field in runner.inspector.FIELDS)])
        encoded = json.dumps(self.receipt) + json.dumps(runner.assessor.assess(self.receipt))
        self.assertTrue(all(marker not in encoded for marker in self.markers.values()))
        self.assertEqual(runner.assessor.assess(self.receipt)["nativeAcceptance"], "NOT CERTIFIED")

    def test_archive_path_not_read_without_separate_confirmation(self):
        self.assertEqual(self.drive(ask_all("yes, but no"), lambda _: self.fail("Opened archive"))["status"], "BLOCKED")
        self.assertEqual(self.receipt["portableBackup"]["authorizedPortableExport"], "BLOCKED")
        self.assertEqual(self.receipt["portableBackup"]["phonePrivateAbsentFromArchive"], "NOT RUN")

    def test_no_archive_is_not_native_pass(self):
        self.assertEqual(self.drive(ask_all())["status"], "NOT RUN")
        self.assertEqual(self.receipt["immediate"]["phonePrivateAbsentOnWindows"], "PASS")

    def test_private_visibility_failure_is_preserved_when_control_unavailable(self):
        self.assertEqual(self.drive(ask_all(replacements={
            "new ordinary phone": "b", "BOTH phone private markers absent": "f"}))["status"], "FAIL")

    def test_broken_control_blocks_only_its_relevant_absence(self):
        self.drive(ask_all(replacements={"new ordinary phone": "b", "new post-restart ordinary phone": "b"}))
        for phase in ("immediate", "afterRestart"):
            self.assertEqual(self.receipt[phase]["phonePrivateAbsentOnWindows"], "BLOCKED")
            self.assertEqual(self.receipt[phase]["windowsPrivateAbsentOnPhone"], "PASS")

    def test_missing_follow_up_or_unverified_restart_blocks_absence(self):
        self.drive(ask_all(replacements={"phone's same private chat": "n", "both restarts": "b"}))
        self.assertEqual(self.receipt["immediate"]["phonePrivateAbsentOnWindows"], "BLOCKED")
        self.assertEqual(self.receipt["afterRestart"]["windowsPrivateAbsentOnPhone"], "BLOCKED")

    def test_post_restart_controls_use_distinct_markers_only_after_pair_confirmation(self):
        order = []

        def observe(line):
            order.append(line)

        def ask(prompt):
            observe(prompt)
            return "p"

        runner.run_observations(self.receipt, self.markers, ask, observe)
        confirmed = next(i for i, line in enumerate(order) if "both restarts" in line)
        self.assertEqual(len(set(self.markers.values())), 8)
        for marker, label, question in runner.RESTART_CONTROLS.values():
            emitted = order.index(f"{label}: {self.markers[marker]}")
            self.assertLess(confirmed, emitted)
            self.assertEqual(order[emitted + 1], question + " [p/f/b/n/q] ")
        self.assertEqual(self.receipt["afterRestart"]["ordinaryPhoneToWindows"], "PASS")
        self.assertEqual(self.receipt["afterRestart"]["ordinaryWindowsToPhone"], "PASS")
        self.assertNotIn(self.markers["restartOrdinaryPhone"], json.dumps(self.receipt))

    def test_successful_before_restart_controls_cannot_credit_new_ones(self):
        self.drive(ask_all(replacements={"new post-restart ordinary phone": "n"}))
        self.assertEqual(self.receipt["before"]["ordinaryPhoneToWindows"], "PASS")
        self.assertEqual(self.receipt["afterRestart"]["ordinaryPhoneToWindows"], "NOT RUN")
        self.assertEqual(self.receipt["afterRestart"]["phonePrivateAbsentOnWindows"], "BLOCKED")
        self.assertEqual(self.receipt["afterRestart"]["windowsPrivateAbsentOnPhone"], "PASS")

    def test_unconfirmed_restart_withholds_fresh_markers_but_reports_observed_leak(self):
        report = self.drive(ask_all(replacements={
            "both restarts": "b", "originating phone's history": "f"}))
        for marker, _, _ in runner.RESTART_CONTROLS.values():
            self.assertNotIn(self.markers[marker], "\n".join(self.local_prompts))
        self.assertEqual(self.receipt["afterRestart"]["ordinaryPhoneToWindows"], "BLOCKED")
        self.assertEqual(self.receipt["afterRestart"]["ordinaryWindowsToPhone"], "BLOCKED")
        self.assertEqual(report["status"], "FAIL")

    def test_pair_refusal_stops_before_measuring(self):
        self.drive(ask_all(replacements={"owner-authorized": "b"}))
        self.assertEqual(self.receipt["before"]["syntheticOnly"], "NOT RUN")
        self.assertEqual(self.receipt["immediate"]["phonePrivateSend"], "NOT RUN")

    def test_quit_or_end_of_input_preserves_unrun_outcomes(self):
        for stop in ("q", EOFError()):
            with self.subTest(stop=stop):
                self.receipt = record()

                def ask(prompt):
                    if "new ordinary phone turn" in prompt:
                        if isinstance(stop, EOFError):
                            raise stop
                        return stop
                    return "p"

                self.assertEqual(self.drive(ask)["status"], "NOT RUN")
                self.assertEqual(self.receipt["before"]["authorizedPair"], "PASS")
                self.assertEqual(self.receipt["before"]["ordinaryPhoneToWindows"], "NOT RUN")

    def test_invalid_freeform_answer_does_not_enter_metadata(self):
        private_input = "SYNTHETIC FORBIDDEN FREEFORM VALUE"
        self.drive(ask_all(replacements={"phone send": private_input}))
        self.assertNotIn(private_input, json.dumps(self.receipt) + "\n".join(self.local_prompts))
        self.assertEqual(self.receipt["immediate"]["phonePrivateSend"], "NOT RUN")

    def test_unavailable_existing_inspector_records_blocked_archive(self):
        def blocked(_):
            raise OSError("Unprintable local archive path")
        checked = self.drive(ask_all("yes"), blocked)
        self.assertEqual(checked["status"], "BLOCKED")
        self.assertEqual(self.receipt["portableBackup"]["authorizedPortableExport"], "PASS")
        self.assertNotIn("Unprintable", json.dumps(self.receipt) + json.dumps(checked))

    def test_actual_synthetic_sqlite_archive_feeds_the_existing_assessor(self):
        for leaked in (False, True):
            with self.subTest(leaked=leaked), tempfile.TemporaryDirectory() as root:
                self.receipt = record()
                path = Path(root, "fixture.zip")
                db = sqlite3.connect(":memory:")
                try:
                    db.execute("CREATE TABLE conversations(title TEXT, document_json TEXT)")
                    for field in ("ordinaryPhone", "ordinaryWindows", *("privatePhoneFollowUp",) * leaked):
                        db.execute("INSERT INTO conversations VALUES (?, ?)", ("synthetic", json.dumps(self.markers[field])))
                    with zipfile.ZipFile(path, "w") as archive:
                        archive.writestr("conversations.db", db.serialize())
                finally:
                    db.close()
                checked = self.drive(ask_all("yes"), lambda markers: runner.inspector.inspect(path, markers))
                self.assertEqual(checked["status"], "FAIL" if leaked else "MANUAL RECORD COMPLETE")
                self.assertEqual(self.receipt["portableBackup"]["phonePrivateAbsentFromArchive"], "FAIL" if leaked else "PASS")
                self.assertNotIn(str(path), json.dumps(self.receipt) + json.dumps(checked))

    def test_artifact_hash_and_new_path_validation(self):
        with tempfile.TemporaryDirectory() as root:
            data = Path(root, "synthetic.bin")
            data.write_bytes(b"synthetic reviewed payload")
            self.assertEqual(runner.reviewed_digest(runner.ordinary_local_path(str(data))),
                             hashlib.sha256(data.read_bytes()).hexdigest())
            self.assertEqual(runner.ordinary_local_path(str(Path(root, "new.json")), must_exist=False),
                             Path(root, "new.json"))
            for path, exists in ((str(data), False), ("//not-contacted/share", True)):
                with self.assertRaises(runner.InvalidLocalArgument):
                    runner.ordinary_local_path(path, must_exist=exists)
            with self.assertRaises(runner.InvalidLocalArgument):
                runner.reviewed_digest(Path(root))

    def test_no_terminal_exits_before_artifact_or_archive_io(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out), patch.object(runner.sys.stdin, "isatty", return_value=False),                patch.object(runner, "ordinary_local_path", side_effect=AssertionError("Path touched")):
            code = runner.main(["--windows-client", "not read", "--android-apk", "not read", "--core", "not read",
                                "--receipt", "not written", "--inspect-synthetic-archive", "not read"])
        self.assertEqual(code, 1)
        self.assertEqual(json.loads(out.getvalue())["status"], "NOT RUN")

    def test_unknown_cli_value_is_not_echoed(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = runner.main(["--not-a-real-argument", "PRIVATE PAYLOAD"])
        self.assertEqual(code, 2)
        self.assertNotIn("PRIVATE PAYLOAD", out.getvalue())


if __name__ == "__main__":
    unittest.main()
