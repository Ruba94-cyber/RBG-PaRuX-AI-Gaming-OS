#!/usr/bin/env python3
"""Exercise the built verifier offline with dummy files; no signing keys or MSI execution.

Usage: python tests/tools/check_release_verifier_cli.py dotnet <path-to-PaRuX.ReleaseVerifier.dll>
"""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


class OfflineReleaseVerifierTests(unittest.TestCase):
    def invoke(self, envelope, *extra, version="1.2.3", commit="ab" * 20, report_format="json"):
        args = [*COMMAND, "--msi", str(envelope.parent / "private-fixture.msi"), "--envelope", str(envelope),
                "--version", version, "--source-commit", commit, "--format", report_format, *extra]
        return subprocess.run(args, capture_output=True, text=True, check=False, timeout=15)

    def check_stage(self, payload, expected, **options):
        with tempfile.TemporaryDirectory() as root:
            envelope = Path(root) / "private-envelope.json"
            if payload is not None:
                envelope.write_bytes(payload)
            result = self.invoke(envelope, **options)
            self.assertEqual(1, result.returncode)
            self.assertNotIn(root, result.stdout + result.stderr)
            self.assertEqual("", result.stderr)
            self.assertEqual({"schemaVersion": 1, "scope": "signed update envelope and MSI byte identity only",
                              "status": "FAIL", "stage": expected}, json.loads(result.stdout))

    def test_missing_envelope_does_not_disclose_path(self):
        self.check_stage(None, "read-envelope")

    def test_oversized_envelope_is_refused_at_the_read(self):
        self.check_stage(b"x" * (128 * 1024 + 1), "read-envelope")

    def test_invalid_utf8_is_refused_at_the_read(self):
        self.check_stage(b"\xfe", "read-envelope")

    def test_unsigned_envelope_is_not_reported_as_verified(self):
        self.check_stage(b"{}", "verify-envelope")

    def test_utf8_bom_can_be_read_but_does_not_waive_signature(self):
        self.check_stage(b"\xef\xbb\xbf{}", "verify-envelope")

    def test_invalid_release_intent_is_refused_before_reading(self):
        self.check_stage(None, "arguments", version="1.2.03")
        self.check_stage(None, "arguments", commit="ab" * 19)

    def test_unknown_or_repeated_options_fail_before_reading(self):
        with tempfile.TemporaryDirectory() as root:
            envelope = Path(root) / "private-envelope.json"
            for extra, message in ((("--wrong", "value"), "Unrecognized release-verifier option"),
                                   (("--VERSION", "1.2.4"), "Duplicate release-verifier option --version")):
                with self.subTest(extra=extra):
                    result = self.invoke(envelope, *extra, report_format="text")
                    self.assertEqual(1, result.returncode)
                    self.assertIn(message, result.stderr)
                    self.assertNotIn(root, result.stdout + result.stderr)


if __name__ == "__main__":
    COMMAND = sys.argv[1:]
    if not COMMAND:
        sys.exit(__doc__)
    unittest.main(argv=[sys.argv[0]])
