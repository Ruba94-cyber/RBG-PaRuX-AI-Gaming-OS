import hashlib
import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
import zipfile


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/inspect-signed-android-apk.py"
SPEC = importlib.util.spec_from_file_location("inspect_signed_android_apk", SCRIPT)
INSPECTOR = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(INSPECTOR)

SOURCE = "1" * 40
CERT = "a" * 64
VERIFIES = f"Verifies\nNumber of signers: 1\nSigner #1 certificate SHA-256 digest: {CERT}\n"
BADGING = ("package: name='com.parux.android' versionCode='33' versionName='4.10.0'\n"
           "sdkVersion:'26'\ntargetSdkVersion:'35'\n")


class SignedAndroidEvidenceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.apk = self.root / "signed-test-artifact.apk"
        with zipfile.ZipFile(self.apk, "w") as archive:
            archive.writestr("AndroidManifest.xml", b"fixture, not an actual Android manifest")
            archive.writestr("classes.dex", SOURCE.encode("ascii"))
        self.content = self.apk.read_bytes()
        self.expected = dict(sha256=hashlib.sha256(self.content).hexdigest(),
                             signerCertificateSha256=CERT, sourceCommit=SOURCE,
                             package="com.parux.android", versionName="4.10.0",
                             versionCode=33, minSdk=26, targetSdk=35)
        self.tools = self.root / "build-tools"
        (self.tools / "lib").mkdir(parents=True)
        for file in (self.tools / ("aapt.exe" if os.name == "nt" else "aapt"), self.tools / "lib" / "apksigner.jar"):
            file.touch()
        self.java = self.root / "java"
        self.java.touch()
        self.commands = []

    def inspect(self, signer=VERIFIES, badging=BADGING, signer_code=0, **changes):
        def run(args):
            self.commands.append(args)
            snapshot = Path(args[-1])
            self.assertNotEqual(snapshot, self.apk)
            self.assertEqual(self.content, snapshot.read_bytes())
            if "verify" in args:
                return subprocess.CompletedProcess(args, signer_code, signer, "")
            return subprocess.CompletedProcess(args, 0, badging, "")
        return INSPECTOR.inspect(self.apk, self.expected | changes, build_tools=self.tools, java=self.java, run=run)

    def test_artifact_only_report_uses_same_private_snapshot_without_touching_original(self):
        out = self.inspect(signer=VERIFIES.replace(CERT, CERT.upper()))
        self.assertEqual("apksigner-verified", out["signature"])
        self.assertEqual(CERT, out["signerCertificateSha256"])
        self.assertEqual(self.expected["sha256"], out["sha256"])
        self.assertEqual("NOT RUN", out["pairedDeviceAcceptance"])
        self.assertIn("marker present", out["sourceEvidence"])
        self.assertNotIn("receipt", out)
        self.assertEqual(2, len(self.commands))
        self.assertEqual(["verify", "--verbose", "--print-certs"], self.commands[0][-4:-1])
        self.assertEqual(self.commands[0][-1], self.commands[1][-1])
        self.assertFalse(Path(self.commands[0][-1]).exists())
        self.assertEqual(self.content, self.apk.read_bytes())

    def test_wrong_artifact_or_unrelated_source_never_invokes_tools(self):
        for expected in (dict(sha256="2" * 64), dict(sourceCommit="3" * 40)):
            with self.subTest(expected=expected), self.assertRaises(ValueError):
                self.inspect(**expected)
        self.assertEqual([], self.commands)

    def test_wrong_ambiguous_or_unverified_signer_fails(self):
        for signer, code in ((VERIFIES.replace(CERT, "b" * 64), 0),
                             (VERIFIES.replace("signers: 1", "signers: 2"), 0),
                             (VERIFIES + f"Signer #2 certificate SHA-256 digest: {CERT}\n", 0),
                             (VERIFIES + f"Signer #1 certificate SHA-256 digest: {CERT}\n", 0),
                             (VERIFIES.replace("Verifies", "DOES NOT VERIFY"), 0),
                             (VERIFIES, 1)):
            with self.subTest(signer=signer, code=code), self.assertRaises(ValueError):
                self.inspect(signer=signer, signer_code=code)

    def test_signed_metadata_matches_every_explicit_expected_value(self):
        for expected in (dict(package="other.app"), dict(versionCode=34), dict(versionName="4.11.0"),
                         dict(minSdk=27), dict(targetSdk=36)):
            with self.subTest(expected=expected), self.assertRaises(ValueError):
                self.inspect(**expected)
        with self.assertRaisesRegex(ValueError, "ambiguous"):
            self.inspect(badging=BADGING + "targetSdkVersion:'36'\n")

    def test_optional_launcher_matches_one_exact_report_line_and_does_not_imply_launch(self):
        activity = "com.parux.android.MainActivity"
        line = f"launchable-activity: name='{activity}'  label='' icon=''\n"
        self.assertNotIn("launchableActivity", self.inspect(badging=BADGING + line))
        result = self.inspect(badging=BADGING + line, launchableActivity=activity)
        self.assertEqual(activity, result["launchableActivity"])
        self.assertEqual("NOT RUN", result["pairedDeviceAcceptance"])

    def test_expected_launcher_refuses_missing_malformed_other_or_multiple_report_lines(self):
        activity = "com.parux.android.MainActivity"
        line = f"launchable-activity: name='{activity}'  label='' icon=''\n"
        for entries in ("", line + line, line + line.replace("MainActivity", "OtherActivity"),
                        line.replace("MainActivity", "mainActivity"), line.replace("name=", "label="),
                        " " + line, line.replace("'  label=", "'extra label=")):
            with self.subTest(entries=entries), self.assertRaisesRegex(ValueError, "launchable activity"):
                self.inspect(badging=BADGING + entries, launchableActivity=activity)
        previous_commands = list(self.commands)
        with self.assertRaisesRegex(ValueError, "fully qualified"):
            self.inspect(launchableActivity=".MainActivity")
        self.assertEqual(previous_commands, self.commands)

    def test_changed_original_or_snapshot_and_tool_timeout_fail_closed(self):
        for modify_original in (False, True):
            with self.subTest(modify_original=modify_original):
                self.apk.write_bytes(self.content)
                def mutate(args):
                    if "verify" in args:
                        target = self.apk if modify_original else Path(args[-1])
                        target.write_bytes(self.content + b"different")
                        return subprocess.CompletedProcess(args, 0, VERIFIES, "")
                    return subprocess.CompletedProcess(args, 0, BADGING, "")
                with self.assertRaisesRegex(ValueError, "changed"):
                    INSPECTOR.inspect(self.apk, self.expected, build_tools=self.tools, java=self.java, run=mutate)
        self.apk.write_bytes(self.content)
        def stall(args):
            raise subprocess.TimeoutExpired(args, 45)
        with self.assertRaises(subprocess.TimeoutExpired):
            INSPECTOR.inspect(self.apk, self.expected, build_tools=self.tools, java=self.java, run=stall)

    def test_missing_local_tool_is_not_an_artifact_pass(self):
        self.java.unlink()
        with self.assertRaisesRegex(ValueError, "trusted local"):
            self.inspect()
        self.assertEqual([], self.commands)


if __name__ == "__main__":
    unittest.main()
