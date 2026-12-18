#!/usr/bin/env python3
"""Exercise only isolated synthetic SQLite/ZIP fixtures and the real CLI."""
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest
import warnings
import zipfile

CLI = Path(__file__).with_name("inspect-synthetic-incognito-archive.py")
FIELDS = ("ordinaryPhone", "ordinaryWindows", "privatePhone", "privatePhoneFollowUp",
          "privateWindows", "privateWindowsFollowUp")
MARKERS = {key: f"PARUX-TEST-{i:032X}" for i, key in enumerate(FIELDS, 1)}
BLOCKED = {field: "BLOCKED" for field in ("ordinaryPhoneIncludedInArchive",
           "ordinaryWindowsIncludedInArchive", "phonePrivateAbsentFromArchive",
           "windowsPrivateAbsentFromArchive")}


class AuthorizedSyntheticArchiveInspection(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.archive = self.root / "private-fixture.zip"

    def fixture(self, rows=(), extra=(), wrong_type=False):
        db = sqlite3.connect(":memory:")
        try:
            if wrong_type:
                db.execute("CREATE VIEW conversations AS SELECT 'fixture' title, '{}' document_json")
            else:
                db.execute("CREATE TABLE conversations(id TEXT PRIMARY KEY, title TEXT NOT NULL, document_json TEXT NOT NULL)")
                for i, (title, document) in enumerate(rows):
                    db.execute("INSERT INTO conversations VALUES (?, ?, ?)", (str(i), title, document))
            blob = db.serialize()
        finally:
            db.close()
        with zipfile.ZipFile(self.archive, "w", zipfile.ZIP_DEFLATED) as archive:
            archive.writestr("conversations.db", blob)
            for name in extra:
                with warnings.catch_warnings():
                    warnings.simplefilter("ignore", UserWarning)
                    archive.writestr(name, blob)

    def cli(self, markers=MARKERS, *, authorized=True, malformed=None):
        args = [sys.executable, str(CLI)]
        if authorized:
            args += ["--authorized-synthetic-archive", str(self.archive)]
        result = subprocess.run(args, input=malformed or json.dumps(markers), text=True, capture_output=True)
        self.assertIn(result.returncode, {0, 1}, result.stderr)
        self.assertEqual("", result.stderr)
        self.assertNotIn(str(self.archive), result.stdout)
        for marker in MARKERS.values():
            self.assertNotIn(marker, result.stdout)
        return result.returncode, json.loads(result.stdout)

    def test_exact_controls_and_no_private_turns(self):
        self.fixture([(MARKERS["ordinaryPhone"], "{}"), ("", json.dumps([MARKERS["ordinaryWindows"]]))])
        self.assertEqual((0, dict.fromkeys(BLOCKED, "PASS")), self.cli())

    def test_missing_positive_control_cannot_prove_absence(self):
        self.fixture([(MARKERS["ordinaryPhone"], "{}")])
        self.assertEqual((1, BLOCKED | {"ordinaryPhoneIncludedInArchive": "PASS"}), self.cli())

    def test_private_main_or_follow_up_fails_even_without_controls(self):
        for private, field in ((k, "phonePrivateAbsentFromArchive") for k in FIELDS[2:4]):
            with self.subTest(private=private):
                self.fixture([("", json.dumps([MARKERS[private]]))])
                self.assertEqual((1, BLOCKED | {field: "FAIL"}), self.cli())
        for private in FIELDS[4:]:
            with self.subTest(private=private):
                self.fixture([(MARKERS[private], "{}")])
                self.assertEqual((1, BLOCKED | {"windowsPrivateAbsentFromArchive": "FAIL"}), self.cli())

    def test_refuses_alias_duplicate_sidecar_and_view(self):
        for name in ("conversations.db", "CONVERSATIONS.DB", "conversations.db-wal"):
            with self.subTest(name=name):
                self.fixture(extra=[name])
                self.assertEqual((1, BLOCKED), self.cli())
        self.fixture(wrong_type=True)
        self.assertEqual((1, BLOCKED), self.cli())

    def test_authorization_and_strict_synthetic_markers(self):
        self.fixture([(MARKERS["ordinaryPhone"], json.dumps([MARKERS["ordinaryWindows"]]))])
        self.assertEqual((1, BLOCKED), self.cli(authorized=False))
        self.assertEqual((1, BLOCKED), self.cli(MARKERS | {"privatePhone": MARKERS["ordinaryPhone"]}))
        self.assertEqual((1, BLOCKED), self.cli(MARKERS | {"privatePhone": "raw-fixture-sample"}))
        duplicate = json.dumps(MARKERS)[:-1] + ",\"ordinaryPhone\":\"" + MARKERS["ordinaryPhone"] + "\"}"
        self.assertEqual((1, BLOCKED), self.cli(malformed=duplicate))

    def test_unavailable_or_non_sqlite_archive_is_not_a_pass(self):
        self.assertEqual((1, BLOCKED), self.cli())
        with zipfile.ZipFile(self.archive, "w") as archive:
            archive.writestr("conversations.db", "not a database")
        self.assertEqual((1, BLOCKED), self.cli())


if __name__ == "__main__":
    unittest.main()
